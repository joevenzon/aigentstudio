using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class AgentTests
    {
        private static (Session Session, Turn Turn) NewTurn(string text = "Run")
        {
            var session = Sessions.Create();
            var turn = Turn.Create(text);
            session.Turns.Add(turn);
            return (session, turn);
        }

        private static JsonObject Call(string id, string name = "tool", string arguments = "{}") =>
            new JsonObject { ["type"] = "function_call", ["call_id"] = id, ["name"] = name, ["arguments"] = arguments };

        private static ModelReply Reply(params JsonObject[] items) => new ModelReply { Items = items.ToList() };

        private static Task Run(Session session, Turn turn, IModelClient model, IToolRegistry tools, int max = 5, CancellationToken cancellation = default,
            Action<bool>? onChange = null, long limit = ToolResults.DefaultMaxChars, Func<long>? now = null) =>
            Agent.RunAsync(session, turn, model, tools, max, cancellation, onChange ?? (_ => { }), limit, now);

        [Fact]
        public async Task ToolTextLimitsReachTheWireSavedContextAndDisplayWhileKeepingImagesAndStatus()
        {
            foreach (var withImage in new[] { false, true })
            {
                var images = withImage ? new List<ImageInput> { new ImageInput { Id = "image", Name = "pixel", DataUrl = TestData.Png } } : new List<ImageInput>();
                var (session, turn) = NewTurn();
                var requests = 0;
                var model = new FakeModel(input =>
                {
                    if (requests++ == 0) return Reply(Call("limited"));

                    // The second request sees the truncated output in history and on the wire.
                    var output = input.First(item => Json.Str(item, "type") == "function_call_output")["output"]!;
                    var text = withImage ? output[0]!["text"]!.GetValue<string>() : output.GetValue<string>();
                    Assert.StartsWith("abc\n\n[Tool result truncated:", text);
                    Assert.Contains("3 characters omitted", text);
                    if (withImage) Assert.Equal(TestData.Png, output[1]!["image_url"]!.GetValue<string>());
                    var wire = Api.ChatRequestBody(TestData.Request(), input, new ToolDefinition[0])["messages"]!.AsArray().First(m => Json.Str((JsonObject)m!, "role") == "tool")!;
                    Assert.Contains("Tool result truncated", Json.Str((JsonObject)wire, "content"));
                    return Reply(TestData.OutputMessage("Done"));
                });

                await Run(session, turn, model, new FakeTools((_, _, _) => Task.FromResult(new ToolResult { Text = "abcdef", Images = images, IsError = true })), 2, limit: 3);
                Assert.Equal("complete", turn.Status);
                var part = turn.Parts.Single(p => p.Kind == "tool");
                Assert.Contains("Tool result truncated", part.Result);
                Assert.Equal("error", part.Status);
                Assert.Equal(images.Count, part.Images!.Count);
            }
        }

        [Fact]
        public async Task DefaultTextLimitAppliesAndZeroDisablesIt()
        {
            var text = new string('x', ToolResults.DefaultMaxChars + 1);
            foreach (var limit in new long[] { ToolResults.DefaultMaxChars, 0 })
            {
                var (session, turn) = NewTurn();
                var requests = 0;
                var model = new FakeModel(_ => requests++ > 0 ? Reply(TestData.OutputMessage("Done")) : Reply(Call("default")));
                await Run(session, turn, model, new FakeTools((_, _, _) => Task.FromResult(new ToolResult { Text = text })), 2, limit: limit);
                var output = turn.Context.First(item => Json.Str(item, "type") == "function_call_output")["output"]!.GetValue<string>();
                if (limit == 0) Assert.Equal(text, output);
                else Assert.Contains("Tool result truncated", output);
            }
        }

        [Fact]
        public async Task ThrownToolErrorsRespectTheLimitAndAllowRecovery()
        {
            var (session, turn) = NewTurn();
            var requests = 0;
            var model = new FakeModel(_ => requests++ > 0 ? Reply(TestData.OutputMessage("Recovered")) : Reply(Call("error")));
            await Run(session, turn, model, new FakeTools((_, _, _) => throw new InvalidOperationException("Large error details")), 2, limit: 12);
            Assert.StartsWith("Tool error: \n\n[Tool result truncated:", turn.Context.First(item => Json.Str(item, "type") == "function_call_output")["output"]!.GetValue<string>());
            Assert.Equal("complete", turn.Status);
        }

        [Fact]
        public async Task AssistantTimestampsRecordTheFirstResponseAndStayFixed()
        {
            foreach (var mode in new[] { "stream", "reply", "error" })
            {
                long now = 1000;
                var session = Sessions.Create();
                var turn = Turn.Create("Hello");
                turn.CreatedAt = Turn.Iso(1000);
                session.Turns.Add(turn);
                var model = new FakeModel((_, _, onDelta) =>
                {
                    now = 2000;
                    if (mode == "error") throw new InvalidOperationException("Model failed");
                    if (mode == "stream")
                    {
                        onDelta(new ModelDelta { Kind = "reasoning", Key = "r", Text = "Thinking" });
                        now = 3000;
                        onDelta(new ModelDelta { Kind = "text", Key = "text", Text = "Hello" });
                    }
                    return Task.FromResult(Reply(TestData.OutputMessage("Hello")));
                });
                await Run(session, turn, model, FakeTools.Unexpected(), 1, now: () => now);
                Assert.Equal(Turn.Iso(2000), turn.AssistantCreatedAt);
            }
        }

        [Fact]
        public async Task ReasoningTimingStopsAtItsStreamBoundaryAndToolTimingExcludesQueuedTime()
        {
            long now = 1000;
            var (session, turn) = NewTurn();
            int requests = 0, calls = 0;
            var model = new FakeModel((_, _, onDelta) =>
            {
                if (requests++ > 0) return Task.FromResult(Reply(TestData.OutputMessage("Done")));
                now = 2000; onDelta(new ModelDelta { Kind = "reasoning", Key = "rs", Text = "Plan" });
                now = 8000; onDelta(new ModelDelta { Kind = "reasoning", Key = "rs", Done = true });
                now = 15000; onDelta(new ModelDelta { Kind = "text", Key = "answer", Text = "Using tools." });
                now = 20000;
                return Task.FromResult(Reply(TestData.Obj("""{"type":"reasoning","id":"rs","content":[{"text":"Plan"}]}"""), TestData.OutputMessage("Using tools."), Call("1"), Call("2")));
            });
            var tools = new FakeTools((_, _, observer) =>
            {
                observer?.Dispatched?.Invoke();
                var parts = turn.Parts.Where(p => p.Kind == "tool").ToList();
                if (calls++ == 0) { Assert.Equal("queued", parts[1].Status); Assert.Null(parts[1].StartedAt); }
                now += 6000;
                return Task.FromResult(new ToolResult { Text = "OK" });
            });

            await Run(session, turn, model, tools, 3, now: () => now);
            var reasoning = turn.Parts.Single(p => p.Kind == "reasoning");
            Assert.Equal((2000L, 8000L), (reasoning.StartedAt!.Value, reasoning.EndedAt!.Value));
            Assert.Equal(new[] { (20000L, 26000L), (26000L, 32000L) }, turn.Parts.Where(p => p.Kind == "tool").Select(p => (p.StartedAt!.Value, p.EndedAt!.Value)));
        }

        [Fact]
        public async Task InterruptedThinkingFreezesItsElapsedTime()
        {
            long now = 1000;
            var (session, turn) = NewTurn();
            using var stop = new CancellationTokenSource();
            var model = new FakeModel((_, _, onDelta) =>
            {
                onDelta(new ModelDelta { Kind = "reasoning", Key = "r", Text = "Plan" });
                now = 7000;
                stop.Cancel();
                throw new OperationCanceledException();
            });
            await Run(session, turn, model, FakeTools.Unexpected(), 1, stop.Token, now: () => now);
            var part = turn.Parts.Single(p => p.Kind == "reasoning");
            Assert.Equal((1000L, 7000L, "stopped"), (part.StartedAt!.Value, part.EndedAt!.Value, turn.Status));
            Assert.Equal("Generation stopped.", turn.Parts.Last().Text);
        }

        [Fact]
        public async Task RunsToolsReplaysReasoningAccumulatesUsageAndStopsOnFinalText()
        {
            var (session, turn) = NewTurn("Use MCP");
            var inputs = new List<List<JsonObject>>();
            int requests = 0, calls = 0, checkpoints = 0;
            var replies = new[]
            {
                new ModelReply { Items = { TestData.Obj("""{"type":"reasoning","id":"rs","encrypted_content":"state","summary":[{"text":"Plan"}]}"""), Call("c1", "mcp", """{"value":2}""") },
                    Usage = new Usage { Input = 10, Output = 3, Reasoning = 2, Total = 13 } },
                new ModelReply { Items = { TestData.OutputMessage("Done") }, Usage = new Usage { Input = 20, Output = 4, Reasoning = 1, Cached = 5, Total = 24 } },
            };
            var model = new FakeModel((input, tools, onDelta) =>
            {
                inputs.Add(input.Select(i => Json.CloneObject(i)).ToList());
                Assert.Single(tools);
                onDelta(new ModelDelta { Kind = "text", Text = "partial", Key = "0" });
                return Task.FromResult(replies[requests++]);
            });
            var registry = new FakeTools((name, args, _) =>
            {
                Assert.Equal("mcp", name);
                Assert.Equal(2, args["value"]!.GetValue<int>());
                calls++;
                return Task.FromResult(new ToolResult { Text = "4" });
            }, new ToolDefinition { Name = "mcp", Description = "MCP tool" });

            await Run(session, turn, model, registry, onChange: checkpoint => { if (checkpoint) checkpoints++; });
            Assert.Equal((1, 2, "complete", 37L, (long?)3), (calls, requests, turn.Status, turn.Usage.Total, turn.Usage.Reasoning));
            Assert.Equal("state", Json.Str(inputs[1][1], "encrypted_content"));
            Assert.Equal("4", inputs[1].Last()["output"]!.GetValue<string>());
            Assert.True(checkpoints >= 3);
            Assert.DoesNotContain(turn.Parts, p => p.Text == "partial");
        }

        [Fact]
        public async Task CancellationReturnsOutputsForEveryPendingCallWithoutRunningLaterTools()
        {
            var (session, turn) = NewTurn();
            using var stop = new CancellationTokenSource();
            var calls = 0;
            var model = new FakeModel(_ => Reply(Call("1", "mcp"), Call("2", "mcp")));
            await Run(session, turn, model, new FakeTools((_, _, _) => { calls++; stop.Cancel(); throw new InvalidOperationException("Aborted"); }), 5, stop.Token);
            Assert.Equal(("stopped", 1), (turn.Status, calls));
            var outputs = turn.Context.Where(item => Json.Str(item, "type") == "function_call_output").ToList();
            Assert.Equal(new[] { "1", "2" }, outputs.Select(item => Json.Str(item, "call_id")));
            Assert.All(outputs, item => Assert.NotNull(Json.Str(item, "output")));
        }

        [Fact]
        public async Task MalformedArgumentsAndUnknownToolsBecomeToolErrors()
        {
            var (session, turn) = NewTurn();
            int requests = 0, calls = 0;
            var model = new FakeModel(_ => requests++ == 0 ? Reply(Call("x", "unknown", "bad json")) : Reply(TestData.OutputMessage("Recovered")));
            await Run(session, turn, model, new FakeTools((_, _, _) => { calls++; throw new InvalidOperationException("Unknown"); }));
            Assert.Equal((0, "complete"), (calls, turn.Status));
            Assert.Contains("Tool error", Json.Str(turn.Context.First(item => Json.Str(item, "type") == "function_call_output"), "output"));
        }

        [Fact]
        public async Task IterationLimitStopsRunawayLoopsWhileKeepingPairedOutputs()
        {
            var (session, turn) = NewTurn();
            var requests = 0;
            var model = new FakeModel(_ => Reply(Call($"c{requests++}", "mcp")));
            await Run(session, turn, model, new FakeTools((_, _, _) => Task.FromResult(new ToolResult { Text = "ok" })), 2);
            Assert.Equal((2, "error", 4), (requests, turn.Status, turn.Context.Count));
        }

        [Fact]
        public async Task CheckpointToolCallsArePairedBeforeExecutionAndMultimodalResultsSurviveReplay()
        {
            var (session, turn) = NewTurn();
            var requests = 0;
            var model = new FakeModel(input =>
            {
                if (requests++ > 0)
                {
                    var output = input.First(item => Json.Str(item, "type") == "function_call_output")["output"]!;
                    Assert.Equal(("input_image", TestData.Png), (output[1]!["type"]!.GetValue<string>(), output[1]!["image_url"]!.GetValue<string>()));
                    return Reply(TestData.OutputMessage("Image understood"));
                }
                return new ModelReply { Items = { Call("image", "image") }, Usage = new Usage { Input = 1, Output = 1, Total = 2, Reasoning = 0 } };
            });
            var tools = new FakeTools((_, _, _) => Task.FromResult(new ToolResult { Text = "Pixel", Images = { new ImageInput { Id = "image", Name = "pixel", DataUrl = TestData.Png } } }));

            await Run(session, turn, model, tools, onChange: checkpoint =>
            {
                if (!checkpoint) return;
                var calls = turn.Context.Where(item => Json.Str(item, "type") == "function_call");
                Assert.All(calls, call => Assert.Contains(turn.Context, item => Json.Str(item, "type") == "function_call_output" && Json.Str(item, "call_id") == Json.Str(call, "call_id")));
            });
            Assert.Equal(("complete", 2L), (turn.Status, turn.Usage.Total));
            Assert.Null(turn.LastUsage);
        }

        [Fact]
        public async Task IncompleteToolCallsAreNeverRunButStayPaired()
        {
            var (session, turn) = NewTurn();
            var calls = 0;
            var model = new FakeModel(_ => new ModelReply { Items = { Call("incomplete", "tool", "{") }, Incomplete = "max_output_tokens" });
            await Run(session, turn, model, new FakeTools((_, _, _) => { calls++; return Task.FromResult(new ToolResult()); }));
            Assert.Equal(("error", 0, 2), (turn.Status, calls, turn.Context.Count));
        }

        [Fact]
        public async Task TurnActivityTracksWaitingTextToolWritingAndReviewThenClears()
        {
            var (session, turn) = NewTurn("Edit");
            var seen = new List<string>();
            void Record(bool _)
            {
                var activity = turn.Activity;
                if (activity == null) return;
                var label = activity.Kind == "review" ? $"review:{activity.ToolName}:{activity.OutputChars}"
                    : $"model:{(activity.RespondingAt == null ? "waiting" : activity.ToolKey != null ? $"tool:{activity.ToolName}:{activity.ToolChars}" : $"text:{activity.OutputChars}")}";
                if (seen.LastOrDefault() != label) seen.Add(label);
            }

            var requests = 0;
            var model = new FakeModel((_, _, onDelta) =>
            {
                if (requests++ > 0) return Task.FromResult(Reply(TestData.OutputMessage("Done")));
                onDelta(new ModelDelta { Kind = "text", Key = "text", Text = "Hi" });
                onDelta(new ModelDelta { Kind = "tool", Key = "0", Name = "edit", Text = "" });
                onDelta(new ModelDelta { Kind = "tool", Key = "0", Text = """{"a":1}""" });
                return Task.FromResult(Reply(Call("c", "edit", """{"a":1}""")));
            });
            var tools = new FakeTools((_, _, observer) =>
            {
                observer?.Reviewing?.Invoke(new StreamProgress { OutputChars = 0 });
                observer?.Reviewing?.Invoke(new StreamProgress { RespondingAt = 1, OutputChars = 12 });
                observer?.Reviewing?.Invoke(null);
                return Task.FromResult(new ToolResult { Text = "ok" });
            });

            await Run(session, turn, model, tools, 3, onChange: Record);
            Assert.Equal(new[] { "model:waiting", "model:text:2", "model:tool:edit:0", "model:tool:edit:7", "review:edit:0", "review:edit:12", "model:waiting" }, seen);
            Assert.Equal("complete", turn.Status);
            Assert.Null(turn.Activity);
        }

        [Fact]
        public void ToolResultTruncationKeepsShortTextAndNeverSplitsSurrogatePairs()
        {
            foreach (var (text, limit) in new[] { ("", 5), ("short", 10), ("exact", 5), ("unlimited", 0) }) Assert.Equal(text, ToolResults.Truncate(text, limit));
            Assert.Equal("abc\n\n[Tool result truncated: showing 3 of 6 characters; 3 characters omitted. Request a smaller or more specific result if needed.]", ToolResults.Truncate("abcdef", 3));
            var cut = ToolResults.Truncate("a😀b", 2);
            Assert.StartsWith("a\n\n[Tool result truncated:", cut);
            Assert.Contains("showing 1 of 4 characters; 3 characters omitted", cut);
        }
    }
}
