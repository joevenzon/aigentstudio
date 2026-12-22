using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    /// <summary>The Auto approval reviewer, ported from the reference reviewer tests (Chat Completions format).</summary>
    public class ReviewerTests
    {
        private static readonly ReviewerRoute Route = new ReviewerRoute { EndpointUrl = "https://reviewer.test/v1", ApiMode = ApiModes.ChatCompletions, Model = "reviewer", TimeoutSeconds = 1 };

        private static readonly ReviewContext Context = new ReviewContext
        {
            UserRequests = { new ReviewRequest { Text = "Fix the bug and test it", ImageCount = 0 } },
            Workspace = "project",
        };

        private const string Assessment = "{\"risk\":\"low\",\"explanation\":\"This reads a project file without changing it.\"}";

        private static ToolRequest Request() => new ToolRequest
        {
            ServerId = "files", ToolName = "test", Arguments = TestData.Obj("{\"command\":\"npm test\"}"),
            ServerFingerprint = "server", SchemaFingerprint = "schema", Description = "Run a command", InputSchema = TestData.Obj("{\"type\":\"object\"}"),
        };

        private static JsonObject Reply(string text, string finish = "stop") =>
            new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = finish, ["message"] = new JsonObject { ["content"] = text } }) };

        private static Task<ToolAssessment> Review(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer, ReviewerRoute? route = null, string key = "",
            ReviewContext? context = null, ToolRequest? request = null, CancellationToken cancellation = default, Action<StreamProgress>? progress = null) =>
            Reviewer.ReviewAsync(route ?? Route, key, context ?? Context, request ?? Request(), TestData.Http(answer), cancellation, progress);

        private static ReviewerRoute With(Action<ReviewerRoute> change)
        {
            var route = new ReviewerRoute { EndpointUrl = Route.EndpointUrl, ApiMode = Route.ApiMode, Model = Route.Model, TimeoutSeconds = Route.TimeoutSeconds };
            change(route);
            return route;
        }

        [Fact]
        public async Task SendsStrictSchemaOutputWithTheExactContextAndItsOwnKey()
        {
            var result = await Review(async message =>
            {
                Assert.EndsWith("/chat/completions", message.RequestUri!.AbsoluteUri);
                Assert.Equal("Bearer separate-key", message.Headers.Authorization!.ToString());
                var body = TestData.Obj(await message.Content!.ReadAsStringAsync());
                Assert.Equal("reviewer", Json.Str(body, "model"));
                Assert.True(body["stream"]!.GetValue<bool>());
                Assert.False(body["store"]!.GetValue<bool>());
                Assert.Null(body["tools"]);

                // The schema allows exactly a risk level and a bounded explanation.
                var format = body["response_format"]!["json_schema"]!;
                Assert.True(format["strict"]!.GetValue<bool>());
                var schema = format["schema"]!;
                Assert.Equal("[\"low\",\"med\",\"high\"]", schema["properties"]!["risk"]!["enum"]!.ToJsonString());
                Assert.Equal(new[] { "risk", "explanation" }, schema["properties"]!.AsObject().Select(pair => pair.Key));
                Assert.Equal(500, schema["properties"]!["explanation"]!["maxLength"]!.GetValue<int>());
                Assert.False(schema["additionalProperties"]!.GetValue<bool>());

                // The instructions carry the intent and supporting-step guidance.
                var prompt = body["messages"]![0]!["content"]!.GetValue<string>();
                Assert.Contains("context of the user's requests", prompt);
                Assert.Contains("pwd, listing project files, and searching or reading code are low-risk supporting steps", prompt);
                Assert.Matches("conflict with explicit restrictions.*at least med", prompt);

                // The input holds the user's requests, the workspace, and the tool call.
                var input = TestData.Obj(body["messages"]![1]!["content"]!.GetValue<string>());
                Assert.Equal("[{\"text\":\"Fix the bug and test it\",\"imageCount\":0}]", input["userRequests"]!.ToJsonString());
                Assert.Equal("{\"command\":\"npm test\"}", input["tool"]!["arguments"]!.ToJsonString());
                Assert.Equal("Run a command", Json.Str(input["tool"] as JsonObject, "description"));
                Assert.Equal("project", Json.Str(input, "workspace"));
                return TestData.JsonResponse(Reply(Assessment));
            }, key: "separate-key");

            Assert.Equal("low", result.Risk);
            Assert.Equal("This reads a project file without changing it.", result.Explanation);
        }

        [Fact]
        public async Task ReasoningEffortIsSentOnlyWhenSet()
        {
            foreach (var effort in new[] { "", "high" })
            {
                await Review(async message =>
                {
                    var body = TestData.Obj(await message.Content!.ReadAsStringAsync());
                    Assert.Equal(effort.Length == 0 ? null : effort, Json.Str(body, "reasoning_effort"));
                    return TestData.JsonResponse(Reply(Assessment));
                }, With(route => route.ReasoningEffort = effort));
            }
        }

        [Fact]
        public async Task TheReviewerSeesTheHostOwnedBashContextAndNoKeyMeansNoAuthorizationHeader()
        {
            var bash = Request();
            bash.ServerId = "@builtin";
            bash.ToolName = "bash";
            bash.Source = new ToolSource { Kind = "builtin", Id = "bash", Context = TestData.Obj("{\"shellPath\":\"C:/Git/bin/bash.exe\",\"currentDirectory\":\"C:/work/src\"}") };

            await Review(async message =>
            {
                Assert.Null(message.Headers.Authorization);
                var body = TestData.Obj(await message.Content!.ReadAsStringAsync());
                var tool = TestData.Obj(body["messages"]![1]!["content"]!.GetValue<string>())["tool"]!;
                Assert.Equal("@builtin", Json.Str(tool as JsonObject, "server"));
                Assert.Equal("C:/work/src", Json.Str(tool["source"]!["context"] as JsonObject, "currentDirectory"));
                return TestData.JsonResponse(Reply(Assessment));
            }, request: bash);
        }

        [Fact]
        public async Task InvalidRefusedIncompleteAndUnconfiguredReviewsFailWithoutAnAssessment()
        {
            // Only an exact two-field object with a known risk and a bounded explanation is accepted.
            foreach (var raw in new[]
            {
                "{\"risk\":\"medium\",\"explanation\":\"x\"}", "{\"risk\":null,\"explanation\":\"x\"}", "{\"risk\":0,\"explanation\":\"x\"}",
                "{\"risk\":\"LOW\",\"explanation\":\"x\"}", "{\"risk\":\"low\",\"explanation\":\"x\",\"extra\":true}", "{\"risk\":\"low\",\"explanation\":\"\"}",
                $"{{\"risk\":\"low\",\"explanation\":\"{new string('x', 501)}\"}}", "{\"risk\":\"low\"}", "{}", "[\"low\"]", "\"low\"", "null",
            })
            {
                Assert.Throws<InvalidOperationException>(() => Reviewer.ParseAssessment(JsonNode.Parse(raw)));
            }

            // Refused, cut-off, non-JSON, and empty-object replies fail.
            var refused = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = "stop", ["message"] = new JsonObject { ["refusal"] = "No" } }) };
            foreach (var body in new[] { refused, Reply(Assessment, "length"), Reply("not json"), Reply("{}") })
            {
                await Assert.ThrowsAnyAsync<Exception>(() => Review(_ => Task.FromResult(TestData.JsonResponse(body))));
            }

            // HTTP errors name the status but not the body.
            var http = await Assert.ThrowsAsync<InvalidOperationException>(() => Review(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("private upstream error") })));
            Assert.Contains("HTTP 400", http.Message);
            Assert.DoesNotContain("private", http.Message);

            // Unconfigured, keyless OpenAI, Responses, and oversized reviews are refused before anything is sent.
            Func<HttpRequestMessage, Task<HttpResponseMessage>> unused = _ => throw new InvalidOperationException("An unconfigured request must not be sent.");
            Assert.Contains("Configure a reviewer", (await Assert.ThrowsAsync<InvalidOperationException>(() => Review(unused, With(r => r.Model = "")))).Message);
            Assert.Contains("API key", (await Assert.ThrowsAsync<InvalidOperationException>(() => Review(unused, With(r => r.EndpointUrl = "https://api.openai.com/v1")))).Message);
            Assert.Contains("Responses", (await Assert.ThrowsAsync<InvalidOperationException>(() => Review(unused, With(r => r.ApiMode = ApiModes.Responses)))).Message);
            var large = new ReviewContext { UserRequests = { new ReviewRequest { Text = new string('a', 200001) } }, Workspace = "project" };
            Assert.Contains("too large", (await Assert.ThrowsAsync<InvalidOperationException>(() => Review(unused, context: large))).Message);
        }

        [Fact]
        public async Task TimeoutAndCancellationAbortTheRequestAndKeysNeverCrossEndpoints()
        {
            var handler = new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>((_, token) => Task.Delay(Timeout.Infinite, token).ContinueWith<HttpResponseMessage>(_ => throw new OperationCanceledException(token)));

            // The fake handler sees the request token, so both the timeout and the caller's cancellation end the wait.
            var http = new HttpClient(new CancellableHandler(handler));
            await Assert.ThrowsAsync<TimeoutException>(() => Reviewer.ReviewAsync(Route, "", Context, Request(), http, CancellationToken.None));
            using var controller = new CancellationTokenSource();
            var pending = Reviewer.ReviewAsync(With(r => r.TimeoutSeconds = 30), "", Context, Request(), http, controller.Token);
            controller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

            // The main key is reused only for the same normalized endpoint; a separate key always wins.
            Assert.Equal("", Reviewer.ApiKey(Route, "https://main.test/v1", "main-secret", null));
            Assert.Equal("main-secret", Reviewer.ApiKey(Route, "https://reviewer.test/v1/chat/completions", "main-secret", null));
            Assert.Equal("", Reviewer.ApiKey(Route, "https://reviewer.test/v2", "main-secret", null));
            Assert.Equal("separate-secret", Reviewer.ApiKey(Route, Route.EndpointUrl, "main-secret", "separate-secret"));
        }

        [Fact]
        public async Task StreamedRepliesReportProgressAndFailClosedWhenTheStreamEndsEarly()
        {
            var half = Assessment.Length / 2;
            var events = new object[]
            {
                new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["content"] = Assessment.Substring(0, half) } }) },
                new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["content"] = Assessment.Substring(half) }, ["finish_reason"] = "stop" }) },
                "[DONE]",
            };

            var progress = new List<StreamProgress>();
            var result = await Review(_ => Task.FromResult(TestData.Sse(events)), progress: progress.Add);
            Assert.Equal("low", result.Risk);
            Assert.Equal(new long[] { half, Assessment.Length }, progress.Select(update => update.OutputChars));
            Assert.All(progress, update => Assert.NotNull(update.RespondingAt));

            // A stream cut off before its finish reason never yields an assessment.
            var cut = await Assert.ThrowsAsync<InvalidOperationException>(() => Review(_ => Task.FromResult(TestData.Sse(events.Take(1)))));
            Assert.Contains("incomplete", cut.Message);
        }

        /// <summary>An HTTP handler that passes the request's cancellation token to the test.</summary>
        private sealed class CancellableHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer;
            public CancellableHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) { this.answer = answer; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request, cancellationToken);
        }
    }
}
