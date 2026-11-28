using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class ReasoningTests
    {
        [Fact]
        public void ReasoningUsesPlaintextWhenTheSummaryIsMissingAndNeverRevealsEncryptedData()
        {
            Assert.Equal(("Full reasoning", "raw"), Reasoning.Display(TestData.Obj("""{"type":"reasoning","summary":[],"content":[{"type":"reasoning_text","text":"Full reasoning"}]}""")));
            Assert.Equal(("Summary", "summary"), Reasoning.Display(TestData.Obj("""{"type":"reasoning","summary":[{"text":"Summary"}],"content":[{"text":"Full reasoning"}]}""")));
            Assert.Equal(("First\nSecond", "raw"), Reasoning.Display(TestData.Obj("""{"type":"reasoning","summary":null,"content":[{"type":"reasoning_text","text":"First"},{"type":"reasoning_text","text":"Second"}]}""")));
            Assert.Null(Reasoning.Display(TestData.Obj("""{"type":"reasoning","summary":[],"encrypted_content":"opaque-secret"}""")));
        }

        [Fact]
        public async Task ReasoningStreamedByCompatibleServersSurvivesEmptyOrAbsentCompletedItems()
        {
            foreach (var items in new[] { new[] { TestData.Obj("""{"id":"rs","type":"reasoning","summary":[]}"""), TestData.OutputMessage("Answer") }, new[] { TestData.OutputMessage("Answer") } })
            {
                var session = Sessions.Create();
                var turn = Turn.Create("Question");
                session.Turns.Add(turn);
                var model = new FakeModel((_, _, onDelta) =>
                {
                    onDelta(new ModelDelta { Kind = "reasoning", Key = "rs", ReasoningSource = "raw", Text = "Streamed thinking" });
                    return Task.FromResult(new ModelReply { Items = items.ToList() });
                });
                await Agent.RunAsync(session, turn, model, FakeTools.Unexpected(), 1, CancellationToken.None, _ => { });
                var part = turn.Parts.Single(p => p.Kind == "reasoning");
                Assert.Equal(("Streamed thinking", "raw"), (part.Text, part.ReasoningSource));
            }
        }

        [Fact]
        public async Task ChatCompletionsStreamedReasoningRendersOnceAndKeepsTheLiveId()
        {
            var session = Sessions.Create();
            var turn = Turn.Create("Question");
            session.Turns.Add(turn);
            var streamedIds = new List<string>();
            var http = TestData.Http(_ => Task.FromResult(TestData.Sse(new object[]
            {
                TestData.Obj("""{"choices":[{"index":0,"delta":{"reasoning_content":"Work through "}}]}"""),
                TestData.Obj("""{"choices":[{"index":0,"delta":{"reasoning_content":"the problem."}}]}"""),
                TestData.Obj("""{"choices":[{"index":0,"delta":{"content":"The answer."},"finish_reason":"stop"}]}"""),
            })));

            await Agent.RunAsync(session, turn, new ChatCompletionsClient(TestData.Request(), "", http), FakeTools.Unexpected(), 1, CancellationToken.None,
                checkpoint => { if (!checkpoint && turn.Parts.FirstOrDefault(p => p.Kind == "reasoning") is Part part) streamedIds.Add(part.Id); });
            var reasoning = turn.Parts.Single(p => p.Kind == "reasoning");
            Assert.Equal(("Work through the problem.", "raw"), (reasoning.Text, reasoning.ReasoningSource));
            Assert.Equal(streamedIds[0], reasoning.Id);
            Assert.Equal("The answer.", turn.Parts.Single(p => p.Kind == "text").Text);
            Assert.Equal("complete", turn.Status);
        }

        [Fact]
        public async Task NonstreamingChatCompletionsExposesRawReasoning()
        {
            var http = TestData.Http(_ => Task.FromResult(TestData.JsonResponse(TestData.Obj("""{"choices":[{"message":{"content":"Answer","reasoning_content":"","reasoning":"Local reasoning"},"finish_reason":"stop"}]}"""))));
            var session = Sessions.Create();
            var turn = Turn.Create("Question");
            session.Turns.Add(turn);
            await Agent.RunAsync(session, turn, new ChatCompletionsClient(TestData.Request(), "", http), FakeTools.Unexpected(), 1, CancellationToken.None, _ => { });
            var part = turn.Parts.Single(p => p.Kind == "reasoning");
            Assert.Equal(("Local reasoning", "raw"), (part.Text, part.ReasoningSource));
        }

        [Fact]
        public async Task ReopeningOldChatsRecoversRawReasoningWhileOpaqueReasoningStaysUnavailable()
        {
            var directory = TestData.TempDirectory();
            try
            {
                var session = Sessions.Create();
                var turn = Turn.Create("Question");
                turn.Status = "complete";
                session.Turns.Add(turn);
                turn.Context = new List<JsonObject>
                {
                    TestData.Obj("""{"type":"reasoning","id":"rs_plain","summary":[],"content":[{"type":"reasoning_text","text":"Previously hidden"}]}"""),
                    TestData.Obj("""{"type":"reasoning","id":"rs_opaque","summary":[],"encrypted_content":"opaque"}"""),
                };
                turn.Parts = new[] { "plain", "opaque" }.Select(id => new Part { Id = id, Kind = "reasoning", Text = "The model used reasoning but did not expose a summary." }).ToList();

                var store = new SessionStore(directory);
                await store.SaveAsync(session);
                var parts = (await store.LoadAsync(session.Id)).Turns[0].Parts;
                Assert.Equal("Previously hidden", parts[0].Text);
                Assert.Equal(Reasoning.NoReasoningText, parts[1].Text);
            }
            finally { Directory.Delete(directory, true); }
        }
    }
}
