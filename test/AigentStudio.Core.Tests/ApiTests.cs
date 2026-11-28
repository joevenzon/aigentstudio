using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class ApiTests
    {
        private static Task<ModelReply> Respond(HttpClient http, Action<ModelDelta>? onDelta = null, ChatRequestSettings? settings = null) =>
            new ChatCompletionsClient(settings ?? TestData.Request(), "", http).RespondAsync(new JsonObject[0], new ToolDefinition[0], CancellationToken.None, onDelta ?? (_ => { }));

        [Fact]
        public void MissingReasoningUsageStaysUnknownWhileReportedCountsIncludingZeroStayExact()
        {
            Assert.Null(Api.NormalizeUsage(null));
            foreach (var (raw, detailsKey) in new[] { ("""{"input_tokens":20,"output_tokens":8}""", "output_tokens_details"), ("""{"prompt_tokens":20,"completion_tokens":8}""", "completion_tokens_details") })
            {
                var missing = Api.NormalizeUsage(TestData.Obj(raw))!;
                Assert.Equal((20L, 8L, 28L, 0L, (long?)null), (missing.Input, missing.Output, missing.Total, missing.Cached, missing.Reasoning));

                var withNull = TestData.Obj(raw);
                withNull[detailsKey] = new JsonObject { ["reasoning_tokens"] = null };
                Assert.Null(Api.NormalizeUsage(withNull)!.Reasoning);

                foreach (var reasoning in new[] { 0, 5 })
                {
                    var reported = TestData.Obj(raw);
                    reported[detailsKey] = new JsonObject { ["reasoning_tokens"] = reasoning };
                    var usage = Api.NormalizeUsage(reported)!;
                    Assert.Equal(reasoning, usage.Reasoning);
                    Assert.Equal(reasoning, Usage.Add(Usage.Zero(), usage).Reasoning);
                    foreach (var total in new[] { Usage.Add(missing, usage), Usage.Add(usage, missing) })
                    {
                        Assert.Null(total.Reasoning);
                        Assert.Equal(56, total.Total);
                    }
                }
            }
        }

        [Fact]
        public void EndpointUrlsAppendOrReplaceTheRouteAndRejectNonHttpOrCredentials()
        {
            Assert.Equal("http://localhost:1234/v1/responses", Api.ApiUrl("http://localhost:1234/v1/chat/completions", ApiModes.Responses));
            Assert.Equal("http://localhost:1234/v1/chat/completions", Api.ApiUrl("http://localhost:1234/v1/", ApiModes.ChatCompletions));
            Assert.Equal("https://example.test/v1/chat/completions", Api.ApiUrl("https://example.test/v1/responses/", ApiModes.ChatCompletions));
            Assert.Equal("http://localhost:8080/chat/completions", Api.ApiUrl("http://localhost:8080", ApiModes.ChatCompletions));
            foreach (var invalid in new[] { "file:///bad", "https://user:pass@example.test/v1", "not a url", "" })
            {
                Assert.Throws<ConfigurationException>(() => Api.ApiUrl(invalid, ApiModes.ChatCompletions));
            }
        }

        [Fact]
        public async Task StreamedAndJsonRepliesKeepUnknownReasoningUsageAndThinkingText()
        {
            var message = TestData.Obj("""{"reasoning_content":"Think","content":"Answer"}""");
            var usage = TestData.Obj("""{"prompt_tokens":20,"completion_tokens":8}""");
            foreach (var streaming in new[] { false, true })
            {
                var http = TestData.Http(_ => Task.FromResult(streaming
                    ? TestData.Sse(new object[] { new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = Json.Clone(message), ["finish_reason"] = "stop" }) }, new JsonObject { ["choices"] = new JsonArray(), ["usage"] = Json.Clone(usage) }, "[DONE]" })
                    : TestData.JsonResponse(new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = Json.Clone(message), ["finish_reason"] = "stop" }), ["usage"] = Json.Clone(usage) })));
                var reply = await Respond(http);
                Assert.Null(reply.Usage!.Reasoning);
                Assert.Equal(28, reply.Usage.Total);
                Assert.Contains(reply.Items, item => Json.Str(item, "type") == "reasoning");
            }
        }

        [Fact]
        public async Task ChatCompletionsAssemblesFragmentedToolCallsAndKeepsExposedReasoningMetadata()
        {
            string? authorization = "unset";
            JsonObject? body = null;
            var http = TestData.Http(async request =>
            {
                authorization = request.Headers.Authorization?.ToString();
                body = TestData.Obj(await request.Content!.ReadAsStringAsync());
                Assert.Equal("https://example.test/v1/chat/completions", request.RequestUri!.ToString());
                return TestData.Sse(new object[]
                {
                    TestData.Obj("""{"choices":[{"index":0,"delta":{"reasoning_content":"Consider ","content":"I will ","tool_calls":[{"index":0,"id":"call_123","function":{"name":"lookup","arguments":"{\"q\":"}}]}}]}"""),
                    TestData.Obj("""{"choices":[{"index":0,"delta":{"reasoning_content":"lookup.","content":"look.","tool_calls":[{"index":0,"function":{"arguments":"\"hi\"}"}}]},"finish_reason":"tool_calls"}]}"""),
                    TestData.Obj("""{"choices":[],"usage":{"prompt_tokens":20,"completion_tokens":8,"total_tokens":28,"completion_tokens_details":{"reasoning_tokens":3}}}"""),
                    "[DONE]",
                });
            });

            var reply = await Respond(http);

            // No key means no Authorization header; effort and streaming usage are requested.
            Assert.Null(authorization);
            Assert.Equal("medium", body!["reasoning_effort"]!.GetValue<string>());
            Assert.True(body["stream_options"]!["include_usage"]!.GetValue<bool>());
            Assert.Null(body["temperature"]);

            var call = reply.Items.Single(item => Json.Str(item, "type") == "function_call");
            Assert.Equal("""{"q":"hi"}""", Json.Str(call, "arguments"));
            Assert.Equal("call_123", Json.Str(call, "call_id"));
            var messages = Api.ToChatMessages(reply.Items.Append(TestData.Obj("""{"type":"function_call_output","call_id":"call_123","output":"result"}""")), "system");
            Assert.Equal("Consider lookup.", Json.Str(messages[1], "reasoning_content"));
            Assert.Equal("I will look.", Json.Str(messages[1], "content"));
            Assert.Equal("tool", Json.Str(messages[2], "role"));
            Assert.Equal((28L, (long?)3), (reply.Usage!.Total, reply.Usage.Reasoning));
        }

        [Fact]
        public async Task AnApiKeyIsSentAsABearerToken()
        {
            string? authorization = null;
            var http = TestData.Http(request =>
            {
                authorization = request.Headers.Authorization?.ToString();
                return Task.FromResult(TestData.Sse(new object[] { TestData.Obj("""{"choices":[{"index":0,"delta":{"content":"Hi"},"finish_reason":"stop"}]}""") }));
            });
            await new ChatCompletionsClient(TestData.Request(), "test-key", http).RespondAsync(new JsonObject[0], new ToolDefinition[0], CancellationToken.None, _ => { });
            Assert.Equal("Bearer test-key", authorization);
        }

        [Fact]
        public void MultipleToolResultsMapBackToOneAssistantEnvelope()
        {
            var items = new[]
            {
                TestData.Obj("""{"type":"message","role":"assistant","content":[]}"""),
                TestData.Obj("""{"type":"function_call","call_id":"1","name":"a","arguments":"{}"}"""),
                TestData.Obj("""{"type":"function_call","call_id":"2","name":"b","arguments":"{}"}"""),
                TestData.Obj("""{"type":"function_call_output","call_id":"1","output":"one"}"""),
                TestData.Obj("""{"type":"function_call_output","call_id":"2","output":"two"}"""),
            };
            var messages = Api.ToChatMessages(items, "");
            Assert.Equal(3, messages.Count);
            Assert.Equal(2, ((JsonArray)messages[0]["tool_calls"]!).Count);
            Assert.Equal(new[] { "1", "2" }, messages.Skip(1).Select(m => Json.Str(m, "tool_call_id")));
        }

        [Fact]
        public void ImagesAndToolsUseTheChatShape()
        {
            var input = new[] { TestData.Obj($$"""{"type":"message","role":"user","content":[{"type":"input_text","text":"What?"},{"type":"input_image","image_url":"{{TestData.Png}}","detail":"auto"}]}""") };
            var tools = new[] { new ToolDefinition { Name = "mcp_example", Description = "MCP", Parameters = TestData.Obj("""{"type":"object","properties":{}}""") } };
            var settings = TestData.Request();
            settings.Profile.Temperature = 0.2;
            var body = Api.ChatRequestBody(settings, input, tools);
            Assert.Equal(TestData.Png, body["messages"]![1]!["content"]![1]!["image_url"]!["url"]!.GetValue<string>());
            Assert.Equal("mcp_example", body["tools"]![0]!["function"]!["name"]!.GetValue<string>());
            Assert.Equal(0.2, body["temperature"]!.GetValue<double>());
        }

        [Fact]
        public void ToolImagesFollowAllToolMessagesInAUserMessage()
        {
            var items = new[]
            {
                TestData.Obj("""{"type":"function_call","call_id":"1","name":"read","arguments":"{}"}"""),
                TestData.Obj("""{"type":"function_call","call_id":"2","name":"list","arguments":"{}"}"""),
                TestData.Obj("""{"type":"function_call_output","call_id":"1","output":[{"type":"input_text","text":"Text"},{"type":"input_image","image_url":"x","detail":"high"}]}"""),
                TestData.Obj("""{"type":"function_call_output","call_id":"2","output":"two"}"""),
                TestData.Obj("""{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Seen"}]}"""),
            };
            var messages = Api.ToChatMessages(items, "");

            // The assistant envelope is answered by both tool messages before the image message.
            Assert.Equal(new[] { "assistant", "tool", "tool", "user", "assistant" }, messages.Select(m => Json.Str(m, "role")));
            Assert.Equal("Text\n[Image attached in the following user message.]", Json.Str(messages[1], "content"));
            Assert.Equal("two", Json.Str(messages[2], "content"));

            // The user message labels the image with its tool call and keeps the requested detail.
            var content = (JsonArray)messages[3]["content"]!;
            Assert.Equal("Image returned by the read tool (call 1):", content[0]!["text"]!.GetValue<string>());
            Assert.Equal("x", content[1]!["image_url"]!["url"]!.GetValue<string>());
            Assert.Equal("high", content[1]!["image_url"]!["detail"]!.GetValue<string>());

            // A history that ends with tool images still sends them.
            Assert.Equal("user", Json.Str(Api.ToChatMessages(items.Take(4), "").Last(), "role"));
        }

        [Fact]
        public async Task TruncatedStreamsApiErrorsAndIncompleteResponsesDoNotSilentlyPass()
        {
            var truncated = TestData.Http(_ => Task.FromResult(TestData.Sse(new object[] { TestData.Obj("""{"choices":[{"index":0,"delta":{"content":"partial"}}]}""") })));
            Assert.Contains("before completing", (await Assert.ThrowsAsync<ApiException>(() => Respond(truncated))).Message);

            var error = TestData.Http(_ => Task.FromResult(TestData.JsonResponse(TestData.Obj("""{"error":{"message":"bad model"}}"""), HttpStatusCode.BadRequest)));
            Assert.Equal("API 400: bad model", (await Assert.ThrowsAsync<ApiException>(() => Respond(error))).Message);

            var incomplete = TestData.Http(_ => Task.FromResult(TestData.Sse(new object[] { TestData.Obj("""{"choices":[{"index":0,"delta":{"content":"cut"},"finish_reason":"length"}]}""") })));
            Assert.Equal("Response stopped: length", (await Respond(incomplete)).Incomplete);

            Assert.Throws<ConfigurationException>(() => Api.CreateClient(TestData.Request(new ModelProfile { ApiMode = ApiModes.Responses, Name = "R" }), "", new HttpClient()));
        }

        [Fact]
        public async Task RequestsTimeOutWithAClearMessageAndStopCancels()
        {
            var settings = TestData.Request();
            settings.RequestTimeoutSeconds = 1;
            var hanging = TestData.Http(async _ => { await Task.Delay(Timeout.Infinite, new CancellationTokenSource(5000).Token); return new HttpResponseMessage(); });
            Assert.Contains("timed out after 1 seconds", (await Assert.ThrowsAsync<TimeoutException>(() => Respond(hanging, settings: settings))).Message);

            using var stop = new CancellationTokenSource(100);
            var slow = TestData.Http(async _ => { await Task.Delay(Timeout.Infinite, stop.Token); return new HttpResponseMessage(); });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new ChatCompletionsClient(TestData.Request(), "", slow).RespondAsync(new JsonObject[0], new ToolDefinition[0], stop.Token, _ => { }));
        }

        [Fact]
        public async Task SseHandlesCrLfSplitAcrossChunksCommentsMultilineDataAndUnterminatedFinalData()
        {
            var bytes = Encoding.UTF8.GetBytes("\uFEFF: heartbeat\r\ndata: first\r\ndata: second\r\n\r\ndata: 🌍 last");
            var reader = new SseReader(new ChunkedStream(bytes, 1));
            var events = new List<string>();
            while (await reader.ReadAsync(CancellationToken.None) is string data) events.Add(data);
            Assert.Equal(new[] { "first\nsecond", "🌍 last" }, events);
        }

        [Fact]
        public async Task StreamedToolCallNamesAndArgumentFragmentsAreReportedForProgress()
        {
            var deltas = new List<ModelDelta>();
            var http = TestData.Http(_ => Task.FromResult(TestData.Sse(new object[]
            {
                TestData.Obj("""{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"ed","arguments":""}}]}}]}"""),
                TestData.Obj("""{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"name":"it","arguments":"{\"path\":"}}]}}]}"""),
                TestData.Obj("""{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"a\"}"}}]},"finish_reason":"tool_calls"}]}"""),
                "[DONE]",
            })));
            await Respond(http, deltas.Add);

            var tools = deltas.Where(d => d.Kind == "tool").ToList();
            Assert.Equal("""{"path":"a"}""", string.Concat(tools.Select(d => d.Text)));
            Assert.Single(tools.Select(d => d.Key).Distinct());
            Assert.Equal("edit", tools.Last(d => d.Name != null).Name);
        }

        [Fact]
        public void LinksAllowOnlyWebAndEmail()
        {
            Assert.Equal("https://example.test/a?b=1", Links.SafeLinkUrl("https://example.test/a?b=1"));
            Assert.NotNull(Links.SafeLinkUrl("mailto:someone@example.test"));
            foreach (var bad in new[] { "javascript:alert(1)", "file:///c:/x", "https://exa mple.test", "relative/path", null, "mailto:" })
            {
                Assert.Null(Links.SafeLinkUrl(bad));
            }
        }
    }
}
