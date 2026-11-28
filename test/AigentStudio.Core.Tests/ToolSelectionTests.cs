using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    /// <summary>Per-turn tool selection, ported from the reference tool-selection tests.</summary>
    public class ToolSelectionTests
    {
        /// <summary>
        /// Three tools behind one registry. Calls are recorded; a call to a name in <see cref="Hold"/> waits until its
        /// token is cancelled.
        /// </summary>
        private sealed class Tools : IToolRegistry
        {
            public readonly List<string> Calls = new List<string>();
            public readonly Dictionary<string, CancellationToken> Tokens = new Dictionary<string, CancellationToken>();
            public readonly HashSet<string> Hold = new HashSet<string>();

            public IReadOnlyList<ToolDefinition> Definitions { get; } = new[] { "bash", "server_read", "server_write" }.Select(name => new ToolDefinition { Name = name, Description = name }).ToList();
            public IReadOnlyList<ToolOption> Catalog => Definitions.Select(tool => new ToolOption { Name = tool.Name, Label = tool.Name, Group = "Tools" }).ToList();

            public async Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null)
            {
                lock (Calls) { Calls.Add(name); Tokens[name] = cancellation; }
                if (Hold.Contains(name)) await Task.Delay(Timeout.Infinite, cancellation);
                return new ToolResult { Text = "OK" };
            }
        }

        private static async Task Outcome(string expected, Task task)
        {
            var error = await Assert.ThrowsAsync<PermissionException>(() => task);
            Assert.Equal(expected, error.Outcome);
        }

        [Fact]
        public async Task SelectionsValidateDefaultToAllAndRefuseSwitchedOffToolsBeforeTheyRun()
        {
            Assert.Null(ToolSelection.Validate(null));
            Assert.Equal(new[] { "bash" }, ToolSelection.Validate(JsonNode.Parse("[\"bash\",\"bash\"]")));
            foreach (var value in new[] { "false", "{}", "\"bash\"", "[null]", "[\"bad/name\"]", "[\"\"]", "[" + string.Join(",", Enumerable.Repeat("\"bash\"", 10001)) + "]" })
            {
                Assert.Throws<ArgumentException>(() => ToolSelection.Validate(JsonNode.Parse(value)));
            }

            var tools = new Tools();
            var selection = new SelectedToolRegistry(tools);
            Assert.Equal(3, selection.Definitions.Count);

            // Only selected tools are offered and run.
            selection.SetSelection(new[] { "bash", "server_read" });
            Assert.Equal(new[] { "bash", "server_read" }, selection.Definitions.Select(tool => tool.Name));
            await selection.CallAsync("server_read", new JsonObject(), CancellationToken.None);
            await Outcome("permission_denied", selection.CallAsync("server_write", new JsonObject(), CancellationToken.None));
            await Outcome("permission_denied", selection.CallAsync("unknown", new JsonObject(), CancellationToken.None));
            Assert.Equal(new[] { "server_read" }, tools.Calls);

            // An empty selection offers nothing, but the catalog still lists every tool.
            selection.SetSelection(new string[0]);
            Assert.Empty(selection.Definitions);
            Assert.Equal(3, selection.Catalog.Count);
            await Outcome("permission_denied", selection.CallAsync("bash", new JsonObject(), CancellationToken.None));
        }

        [Fact]
        public async Task SwitchingAToolOffCancelsItsCallButNotOtherToolsOrTheTurn()
        {
            var tools = new Tools { Hold = { "bash" } };
            var selection = new SelectedToolRegistry(tools);
            var running = selection.CallAsync("bash", new JsonObject(), CancellationToken.None);
            await selection.CallAsync("server_read", new JsonObject(), CancellationToken.None);

            selection.SetSelection(new[] { "server_read" });
            await Outcome("permission_cancelled", running);
            Assert.True(tools.Tokens["bash"].IsCancellationRequested);
            Assert.False(tools.Tokens["server_read"].IsCancellationRequested);

            // Clearing the selection enables everything again.
            selection.SetSelection(null);
            Assert.Equal(3, selection.Definitions.Count);
        }

        [Fact]
        public async Task TheAgentRefusesExcludedCallsAndSendsTheUpdatedToolsWithLaterRequests()
        {
            var tools = new Tools();
            var session = Sessions.Create();
            var turn = Turn.Create("Read only");
            session.Turns.Add(turn);
            var selected = new SelectedToolRegistry(tools, new[] { "server_read" });
            var requests = 0;

            var model = new FakeModel((input, definitions, _) =>
            {
                Assert.Equal(requests == 0 ? new[] { "server_read" } : new string[0], definitions.Select(tool => tool.Name));
                if (requests++ > 0)
                {
                    Assert.Contains("permission_denied", Json.Str(input.First(item => Json.Str(item, "type") == "function_call_output"), "output"));
                    return Task.FromResult(new ModelReply { Items = { TestData.OutputMessage("Done") } });
                }

                // The selection changes while the model writes a call to a tool that is now off.
                selected.SetSelection(new string[0]);
                return Task.FromResult(new ModelReply { Items = { TestData.Obj("{\"type\":\"function_call\",\"name\":\"server_write\",\"call_id\":\"blocked\",\"arguments\":\"{}\"}") } });
            });

            await Agent.RunAsync(session, turn, model, selected, 2, CancellationToken.None, _ => { });
            Assert.Equal("complete", turn.Status);
            Assert.Empty(tools.Calls);
            Assert.Equal("denied", turn.Parts.First(part => part.Kind == "tool").Status);
        }
    }
}
