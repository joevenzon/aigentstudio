using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class ChatHostTests : IDisposable
    {
        private readonly string directory = TestData.TempDirectory();
        private readonly List<JsonObject> messages = new List<JsonObject>();
        private readonly List<(ChatRequestSettings Settings, string Key)> requests = new List<(ChatRequestSettings, string)>();
        private Func<IReadOnlyList<JsonObject>, CancellationToken, Action<ModelDelta>, Task<ModelReply>> answer =
            (_, _, _) => Task.FromResult(new ModelReply { Items = { TestData.OutputMessage("Done") } });

        /// <summary>Collects posted messages; the workspace can be changed by the test.</summary>
        private sealed class FakeEnvironment : IChatEnvironment
        {
            private readonly ChatHostTests owner;
            public FakeEnvironment(ChatHostTests owner) { this.owner = owner; }
            public string? WorkspaceRoot { get; set; }
            public List<string> Opened { get; } = new List<string>();
            public void Post(JsonObject message) { lock (owner.messages) owner.messages.Add(Json.CloneObject(message)); }
            public void OpenExternal(string url) => Opened.Add(url);
            public void OpenFile(string path, int? line = null, int? endLine = null, int? column = null) => Opened.Add(line == null ? path : $"{path}:{line}:{endLine}:{column}");
            public EditorSelection? Selection { get; set; }
            public Task<EditorSelection?> GetEditorSelectionAsync() => Task.FromResult(Selection);
            public List<(string Original, string Current)> Diffs { get; } = new List<(string, string)>();
            public void OpenDiff(string originalPath, string currentPath, string title) => Diffs.Add((originalPath, currentPath));
        }

        private sealed class ScriptedModel : IModelClient
        {
            private readonly ChatHostTests owner;
            public ScriptedModel(ChatHostTests owner) { this.owner = owner; }
            public Task<ModelReply> RespondAsync(IReadOnlyList<JsonObject> input, IReadOnlyList<ToolDefinition> tools, CancellationToken cancellation, Action<ModelDelta> onDelta) =>
                owner.answer(input, cancellation, onDelta);
        }

        /// <summary>Creates a host. <paramref name="http"/> answers the Auto reviewer's requests.</summary>
        private (ChatHost Host, FakeEnvironment Env) Create(string? workspace = null, HttpClient? http = null)
        {
            var env = new FakeEnvironment(this) { WorkspaceRoot = workspace };
            Func<byte[], byte[]> same = bytes => bytes;
            var host = new ChatHost(env, new ChatHostOptions
            {
                DataDirectory = Path.Combine(directory, "local"),
                Settings = new SettingsStore(Path.Combine(directory, "roaming", "settings.json")),
                Credentials = new CredentialStore(Path.Combine(directory, "local", "credentials.dat"), same, same),
                Http = http ?? new HttpClient(),
                Version = "test",
                ClientFactory = (settings, key) => { lock (requests) requests.Add((settings, key)); return new ScriptedModel(this); },
            });
            return (host, env);
        }

        private JsonObject State() { lock (messages) return messages.Last(m => Json.Str(m, "type") == "state"); }

        private int Count() { lock (messages) return messages.Count; }

        private async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 500; i++)
            {
                if (condition()) return;
                await Task.Delay(10);
            }
            throw new TimeoutException("The host did not reach the expected state.");
        }

        private static string Message(string type, object fields)
        {
            var json = (JsonObject)JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(fields))!;
            json["type"] = type;
            return json.ToJsonString();
        }

        public void Dispose() => Directory.Delete(directory, true);

        [Fact]
        public async Task SendingRunsATurnSavesItAndRestoresTheChatForTheWorkspace()
        {
            var workspace = Path.Combine(directory, "project");
            Directory.CreateDirectory(workspace);
            File.WriteAllText(Path.Combine(workspace, "AGENTS.md"), "Use SVN.");
            var (host, _) = Create(workspace);

            // The first request creates a chat with the instruction snapshot.
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;
            Assert.Equal("Use SVN.", State()["session"]!["workspaceInstructions"]!["text"]!.GetValue<string>());

            // A turn streams, completes, and is titled by its first message.
            IReadOnlyList<JsonObject>? input = null;
            answer = (items, _, onDelta) => { input = items; onDelta(new ModelDelta { Kind = "text", Key = "text", Text = "Hel" }); return Task.FromResult(new ModelReply { Items = { TestData.OutputMessage("Hello") } }); };
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "  Say\nhello  " }));
            await Until(() => State()["running"]!.GetValue<bool>() == false && State()["session"]!["turns"]!.AsArray().Count == 1);
            var turn = State()["session"]!["turns"]![0]!;
            Assert.Equal("complete", turn["status"]!.GetValue<string>());
            Assert.Null(turn["context"]);
            Assert.Equal("Say hello", State()["session"]!["title"]!.GetValue<string>());
            Assert.Contains("Use SVN.", input![0]["content"]![0]!["text"]!.GetValue<string>());
            Assert.Equal("", requests.Single().Key);

            // A new host restores the same chat for the workspace, from disk.
            var (again, _) = Create(workspace);
            await again.ReceiveAsync(Message("ready", new { }));
            Assert.Equal(chatId, Json.Str((JsonObject)State()["session"]!, "id"));
            Assert.Equal("Hello", State()["session"]!["turns"]![0]!["parts"]!.AsArray().Last()!["text"]!.GetValue<string>());

            // Another workspace gets its own chat.
            var (other, otherEnv) = Create(null);
            await other.ReceiveAsync(Message("ready", new { }));
            Assert.NotEqual(chatId, Json.Str((JsonObject)State()["session"]!, "id"));
            otherEnv.WorkspaceRoot = workspace.ToUpperInvariant();
            await other.WorkspaceChangedAsync();
            Assert.Equal(chatId, Json.Str((JsonObject)State()["session"]!, "id"));
        }

        [Fact]
        public async Task FileToolCallsWaitForApprovalFromTheUiAndThenRun()
        {
            var workspace = Path.Combine(directory, "project");
            Directory.CreateDirectory(workspace);
            var (host, env) = Create(workspace);
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;
            Assert.True(State()["fileTools"]!.GetValue<bool>());
            Assert.Empty(State()["fileChanges"]!.AsArray());
            Assert.Equal("normal", Json.Str(State(), "permissionMode"));

            // The model writes a file, then answers once it sees the result.
            var call = new JsonObject { ["type"] = "function_call", ["call_id"] = "call_1", ["name"] = "write", ["arguments"] = "{\"path\":\"out.txt\",\"content\":\"hi\"}" };
            answer = (items, _, _) => Task.FromResult(items.Any(item => Json.Str(item, "type") == "function_call_output")
                ? new ModelReply { Items = { TestData.OutputMessage("Written") } } : new ModelReply { Items = { call } });
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Write it" }));

            // The card reaches the UI and nothing is written until the chat's reply allows the call.
            JsonObject Card() { lock (messages) return (JsonObject)messages.Last(m => Json.Str(m, "type") == "approvals")["cards"]![0]!; }
            await Until(() => { lock (messages) return messages.Any(m => Json.Str(m, "type") == "approvals" && m["cards"]!.AsArray().Count == 1); });
            Assert.Equal("write", Json.Str(Card(), "toolName"));
            Assert.False(File.Exists(Path.Combine(workspace, "out.txt")));
            await host.ReceiveAsync(Message("approvalReply", new { sessionId = chatId, id = Json.Str(Card(), "id"), decision = "once" }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]![0]!["status"]!.GetValue<string>() == "complete");

            Assert.Equal("hi", File.ReadAllText(Path.Combine(workspace, "out.txt")));
            var tool = State()["session"]!["turns"]![0]!["parts"]!.AsArray().First(part => Json.Str((JsonObject)part!, "kind") == "tool")!;
            Assert.Equal(("done", "once"), (Json.Str((JsonObject)tool, "status"), Json.Str((JsonObject)tool["permission"]!, "method")));

            // The new file is listed, and its diff compares against a read-only empty original.
            var change = (JsonObject)State()["fileChanges"]![0]!;
            Assert.Equal(("out.txt", 1, 0), (Json.Str(change, "path"), change["added"]!.GetValue<int>(), change["removed"]!.GetValue<int>()));
            Assert.Equal(workspace, Json.Str((JsonObject)State()["session"]!, "fileChangesWorkspace"));
            await host.ReceiveAsync(Message("openFileDiff", new { sessionId = chatId, id = Json.Str(change, "id") }));
            var (original, current) = Assert.Single(env.Diffs);
            Assert.Equal(("out.txt", 0L, true), (Path.GetFileName(original), new FileInfo(original).Length, new FileInfo(original).IsReadOnly));
            Assert.Equal(Path.Combine(workspace, "out.txt"), current, ignoreCase: true);

            // Unknown IDs are refused.
            await host.ReceiveAsync(Message("openFileDiff", new { sessionId = chatId, id = "../../secret" }));
            Assert.Single(env.Diffs);
            File.SetAttributes(original, FileAttributes.Normal);
            Directory.Delete(Path.Combine(Path.GetTempPath(), "Aigent Studio", "originals", chatId), true);
        }

        [Fact]
        public async Task AutoModeAsksTheReviewerAndSwitchingAToolOffCancelsItsPendingCall()
        {
            var workspace = Path.Combine(directory, "project");
            Directory.CreateDirectory(workspace);

            // The first review rates the call low; the second never answers.
            var reviewBodies = new List<string>();
            var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var http = TestData.Http(async request =>
            {
                var body = await request.Content!.ReadAsStringAsync();
                lock (reviewBodies) reviewBodies.Add(body);
                if (reviewBodies.Count > 1) return await held.Task;
                var assessment = "{\"risk\":\"low\",\"explanation\":\"Writes the requested file.\"}";
                return TestData.JsonResponse(new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = "stop", ["message"] = new JsonObject { ["content"] = assessment } }) });
            });
            var (host, _) = Create(workspace, http);
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;
            Assert.Contains(State()["toolCatalog"]!.AsArray(), tool => Json.Str((JsonObject)tool!, "name") == "write");
            await host.ReceiveAsync(Message("permissionMode", new { sessionId = chatId, mode = "auto" }));

            // Each turn writes once, then answers.
            var call = new JsonObject { ["type"] = "function_call", ["call_id"] = "call_1", ["name"] = "write", ["arguments"] = "{\"path\":\"out.txt\",\"content\":\"hi\"}" };
            answer = (items, _, _) => Task.FromResult(Json.Str(items.Last(), "type") == "function_call_output"
                ? new ModelReply { Items = { TestData.OutputMessage("Finished") } } : new ModelReply { Items = { Json.CloneObject(call) } });

            // A low rating runs the call without a card, and the turn records its tool selection.
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Write it", enabledTools = new[] { "write", "read" } }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]!.AsArray().Count == 1);
            var turn = State()["session"]!["turns"]![0]!;
            Assert.Equal("[\"write\",\"read\"]", turn["enabledTools"]!.ToJsonString());
            Assert.Contains(turn["availableTools"]!.AsArray(), tool => Json.Str((JsonObject)tool!, "name") == "grep");
            var tool = (JsonObject)turn["parts"]!.AsArray().First(part => Json.Str((JsonObject)part!, "kind") == "tool")!;
            Assert.Equal(("done", "auto"), (Json.Str(tool, "status"), Json.Str((JsonObject)tool["permission"]!, "method")));
            Assert.Equal("low", Json.Str(tool["permission"]!["review"]!["assessment"] as JsonObject, "risk"));
            Assert.Equal("hi", File.ReadAllText(Path.Combine(workspace, "out.txt")));
            Assert.Contains("Write it", reviewBodies[0]);

            // Switching the tool off during the next review cancels that call; the turn continues.
            call["arguments"] = "{\"path\":\"out.txt\",\"content\":\"changed\"}";
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Change it" }));
            await Until(() => { lock (reviewBodies) return reviewBodies.Count == 2; });
            var turnId = Json.Str((JsonObject)State()["session"]!["turns"]![1]!, "id");
            await host.ReceiveAsync(Message("turnTools", new { sessionId = chatId, turnId, enabledTools = new[] { "read" } }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]!.AsArray().Count == 2);

            turn = State()["session"]!["turns"]![1]!;
            Assert.Equal(("complete", "[\"read\"]"), (Json.Str((JsonObject)turn, "status"), turn["enabledTools"]!.ToJsonString()));
            tool = (JsonObject)turn["parts"]!.AsArray().First(part => Json.Str((JsonObject)part!, "kind") == "tool")!;
            Assert.Equal("cancelled", Json.Str(tool, "status"));
            Assert.Contains("switched off", Json.Str(tool, "result"));
            Assert.Equal("hi", File.ReadAllText(Path.Combine(workspace, "out.txt")));
            held.SetResult(TestData.JsonResponse(new JsonObject()));
        }

        [Fact]
        public async Task ForkAndEditStartsAChatWithEarlierHistoryAPrefilledDraftAndItsOwnFileChanges()
        {
            var workspace = Path.Combine(directory, "project");
            Directory.CreateDirectory(workspace);
            var (host, _) = Create(workspace);
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;
            await host.ReceiveAsync(Message("permissionMode", new { sessionId = chatId, mode = PermissionModes.Always }));

            // "Write it" writes a file, then answers; any other message is answered directly.
            var call = new JsonObject { ["type"] = "function_call", ["call_id"] = "call_1", ["name"] = "write", ["arguments"] = "{\"path\":\"out.txt\",\"content\":\"hi\"}" };
            answer = (items, _, _) => Task.FromResult(Json.Str(items.Last(), "type") != "function_call_output" && Json.Str(items.Last()["content"]![0] as JsonObject, "text") == "Write it"
                ? new ModelReply { Items = { Json.CloneObject(call) } } : new ModelReply { Items = { TestData.OutputMessage("Done") } });

            // The first turn changes a file with a tool selection; the second sends an image with all tools.
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Write it", enabledTools = new[] { "write", "read" } }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]!.AsArray().Count == 1);
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Look again", images = new[] { new { id = "i1", name = "pixel.png", dataUrl = TestData.Png } } }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]!.AsArray().Count == 2);
            Assert.Single(State()["fileChanges"]!.AsArray());

            // Forking before the second message selects a saved chat with only the first turn.
            var secondId = Json.Str((JsonObject)State()["session"]!["turns"]![1]!, "id");
            await host.ReceiveAsync(Message("fork", new { sessionId = chatId, turnId = secondId }));
            var fork = (JsonObject)State()["session"]!;
            var forkId = Json.Str(fork, "id")!;
            Assert.NotEqual(chatId, forkId);
            Assert.Equal((chatId, secondId), (Json.Str((JsonObject)fork["forkedFrom"]!, "sessionId"), Json.Str((JsonObject)fork["forkedFrom"]!, "turnId")));
            Assert.Single(fork["turns"]!.AsArray());
            Assert.Contains(State()["sessions"]!.AsArray(), summary => Json.Str((JsonObject)summary!, "id") == forkId);

            // Its draft holds the message's text, image, and tool selection (null for all tools).
            JsonObject draft;
            lock (messages) draft = messages.Last(m => Json.Str(m, "type") == "draft");
            Assert.Equal((forkId, "Look again", "i1"), (Json.Str(draft, "sessionId"), Json.Str(draft, "text"), Json.Str(draft["images"]![0] as JsonObject, "id")));
            Assert.True(draft.ContainsKey("enabledTools"));
            Assert.Null(draft["enabledTools"]);

            // The fork starts its own changed-files history; the source keeps its change.
            Assert.Empty(State()["fileChanges"]!.AsArray());
            Assert.Null(Json.Str(fork, "fileChangesWorkspace"));
            await host.ReceiveAsync(Message("openSession", new { id = chatId }));
            Assert.Single(State()["fileChanges"]!.AsArray());

            // Forking an unknown message is refused with a notice.
            await host.ReceiveAsync(Message("fork", new { sessionId = chatId, turnId = "missing" }));
            Assert.Contains("not found", Json.Str(messages.Last(), "text"));
            Assert.Equal(chatId, Json.Str((JsonObject)State()["session"]!, "id"));
        }

        [Fact]
        public async Task McpServersStartAfterAcceptanceAndTheirToolsRunInTurns()
        {
            // A server added in settings.json, whose tools the policy allows.
            var fixture = System.Text.Json.JsonSerializer.Serialize(Path.Combine(AppContext.BaseDirectory, "mcp-fixture-server.ps1"));
            Directory.CreateDirectory(Path.Combine(directory, "roaming"));
            File.WriteAllText(Path.Combine(directory, "roaming", "settings.json"),
                $"{{\"permission\":{{\"*\":\"ask\",\"fixture/*\":\"allow\"}},\"mcpServers\":{{\"fixture\":{{\"command\":\"powershell\",\"args\":[\"-NoProfile\",\"-NonInteractive\",\"-ExecutionPolicy\",\"Bypass\",\"-File\",{fixture}]}}}}}}");
            var (host, _) = Create(null);
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;
            Assert.True(State()["mcpAvailable"]!.GetValue<bool>());

            // The model calls the server's echo tool, then answers once it sees the result.
            var alias = McpServers.ToolAlias("fixture", "echo");
            var call = new JsonObject { ["type"] = "function_call", ["call_id"] = "call_1", ["name"] = alias, ["arguments"] = "{\"value\":\"hi\"}" };
            answer = (items, _, _) => Task.FromResult(items.Any(item => Json.Str(item, "type") == "function_call_output" && Json.Str(item, "call_id") == "call_1")
                ? new ModelReply { Items = { TestData.OutputMessage("Echoed") } } : new ModelReply { Items = { call } });
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Echo" }));

            // The startup card shows the launch; accepting it starts the server.
            JsonArray Cards() { lock (messages) return messages.Last(m => Json.Str(m, "type") == "approvals")["cards"]!.AsArray(); }
            await Until(() => { lock (messages) return messages.Any(m => Json.Str(m, "type") == "approvals") && Cards().Count == 1; });
            var card = (JsonObject)Cards()[0]!;
            Assert.Equal(("server", "powershell"), (Json.Str(card, "kind"), Json.Str((JsonObject)card["arguments"]!, "command")));
            await host.ReceiveAsync(Message("approvalReply", new { sessionId = chatId, id = Json.Str(card, "id"), decision = "once" }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]![0]!["status"]!.GetValue<string>() == "complete");

            var turn = State()["session"]!["turns"]![0]!;
            var tool = (JsonObject)turn["parts"]!.AsArray().First(part => Json.Str((JsonObject)part!, "kind") == "tool")!;
            Assert.Equal(("done", "hi", "policy"), (Json.Str(tool, "status"), Json.Str(tool, "result"), Json.Str((JsonObject)tool["permission"]!, "method")));
            Assert.Contains(turn["availableTools"]!.AsArray(), option => Json.Str((JsonObject)option!, "name") == alias);
            Assert.Equal("2 tools ready", Json.Str((JsonObject)State()["serverStatus"]!, "fixture"));
            Assert.Contains(State()["toolCatalog"]!.AsArray(), option => Json.Str((JsonObject)option!, "group") == "MCP / fixture");
            Assert.True(File.Exists(Path.Combine(directory, "local", "mcp-accepted.json")));

            // A turn limited to built-in tools does not start the server.
            answer = (_, _, _) => Task.FromResult(new ModelReply { Items = { TestData.OutputMessage("Done") } });
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "No MCP", enabledTools = new[] { "read" } }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]!.AsArray().Count == 2);
            Assert.Empty(State()["serverStatus"]!.AsObject());

            // Secrets are stored by name, and only names reach the UI.
            await host.ReceiveAsync(Message("setMcpSecret", new { name = "token", value = "secret-value" }));
            Assert.Equal("[\"token\"]", State()["mcpSecrets"]!.ToJsonString());
            lock (messages) Assert.DoesNotContain(messages, m => m.ToJsonString().Contains("secret-value"));
            await host.ShutdownAsync();
        }

        [Fact]
        public async Task ChatsWithoutAWorkspaceOrWithAnInvalidPolicyHaveNoTools()
        {
            var (host, env) = Create(null);
            await host.ReceiveAsync(Message("ready", new { }));
            Assert.False(State()["fileTools"]!.GetValue<bool>());

            // A workspace enables the tools; an invalid policy disables them again.
            var workspace = Path.Combine(directory, "project");
            Directory.CreateDirectory(workspace);
            env.WorkspaceRoot = workspace;
            await host.WorkspaceChangedAsync();
            Assert.True(State()["fileTools"]!.GetValue<bool>());
            Directory.CreateDirectory(Path.Combine(directory, "roaming"));
            File.WriteAllText(Path.Combine(directory, "roaming", "settings.json"), "{\"permission\":{\"bad selector\":\"allow\"}}");
            await host.SettingsChangedAsync();
            Assert.False(State()["fileTools"]!.GetValue<bool>());
            Assert.NotNull(Json.Str(State(), "permissionDiagnostics"));
        }

        [Fact]
        public async Task KeysAreBoundToEndpointsAndModelChoicesStayPerChat()
        {
            var (host, _) = Create();
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;

            // Add a second profile, select it for this chat, and save its key.
            var settings = (JsonObject)State()["settings"]!;
            var second = Json.CloneObject((JsonObject)settings["modelProfiles"]![0]!);
            second["id"] = "second"; second["name"] = "Second"; second["credentialId"] = "second"; second["endpointUrl"] = "https://second.test/v1";
            second["supportedReasoningEfforts"] = new JsonArray("low", "high"); second["reasoningEffort"] = "low";
            ((JsonArray)settings["modelProfiles"]!).Add(second);
            await host.ReceiveAsync(Message("saveSettings", new { settings, revision = 1 }));
            Assert.Contains(messages, m => Json.Str(m, "type") == "settingsSaved");
            await host.ReceiveAsync(Message("modelSelection", new { sessionId = chatId, profileId = "second", effort = "high" }));
            Assert.Equal(("second", "high"), (Json.Str(State(), "activeProfileId"), Json.Str(State(), "activeEffort")));
            await host.ReceiveAsync(Message("setApiKey", new { profileId = "second", value = "second-key" }));
            Assert.True(State()["profileKeys"]!["second"]!.GetValue<bool>());
            Assert.False(State()["profileKeys"]!["default"]!.GetValue<bool>());
            Assert.DoesNotContain(messages, m => m.ToJsonString().Contains("second-key"));

            // Unsupported efforts and unknown profiles are rejected with a notice.
            await host.ReceiveAsync(Message("modelSelection", new { sessionId = chatId, profileId = "second", effort = "max" }));
            Assert.Contains("supported", Json.Str(messages.Last(), "text"));

            // The turn uses the chat's profile, effort, and key.
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Hi" }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]!.AsArray().Count == 1);
            Assert.Equal(("second", "high", "second-key"), (requests[0].Settings.Profile.Id, requests[0].Settings.ReasoningEffort, requests[0].Key));
            Assert.Equal("second", State()["session"]!["turns"]![0]!["modelConfig"]!["profileId"]!.GetValue<string>());

            // Moving the endpoint means the saved key no longer applies.
            second["endpointUrl"] = "https://changed.test/v1";
            await host.ReceiveAsync(Message("saveSettings", new { settings, revision = 2 }));
            Assert.False(State()["profileKeys"]!["second"]!.GetValue<bool>());
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Again" }));
            await Until(() => !State()["running"]!.GetValue<bool>() && State()["session"]!["turns"]!.AsArray().Count == 2);
            Assert.Equal("", requests[1].Key);

            // Invalid settings are refused and reported to the form.
            settings["maxIterations"] = 0;
            await host.ReceiveAsync(Message("saveSettings", new { settings, revision = 3 }));
            Assert.Equal("settingsSaveFailed", Json.Str(messages.Last(), "type"));
        }

        [Fact]
        public async Task StopCancelsARunningTurnAndBusyChatsRefuseChanges()
        {
            var (host, _) = Create();
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;

            // The model waits until it is cancelled.
            answer = async (_, cancellation, _) => { await Task.Delay(Timeout.Infinite, cancellation); return new ModelReply(); };
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Wait" }));
            Assert.True(State()["running"]!.GetValue<bool>());

            // While running, settings and model changes are refused.
            await host.ReceiveAsync(Message("modelSelection", new { sessionId = chatId, profileId = "default" }));
            Assert.Contains("Stop this chat", Json.Str(messages.Last(), "text"));
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Again" }));
            Assert.Contains("Stop this chat", Json.Str(messages.Last(), "text"));

            await host.ReceiveAsync(Message("stop", new { sessionId = chatId }));
            await Until(() => !State()["running"]!.GetValue<bool>());
            var turn = State()["session"]!["turns"]![0]!;
            Assert.Equal("stopped", turn["status"]!.GetValue<string>());
            Assert.Equal("Generation stopped.", turn["parts"]!.AsArray().Last()!["text"]!.GetValue<string>());
        }

        [Fact]
        public async Task ChatsRunInTheBackgroundAndHistoryCanRenameCloseAndDeleteThem()
        {
            var (host, _) = Create();
            await host.ReceiveAsync(Message("ready", new { }));
            var first = Json.Str((JsonObject)State()["session"]!, "id")!;
            JsonObject Summary(string id) { lock (messages) return (JsonObject)messages.Last(m => m["sessions"] != null)["sessions"]!.AsArray().First(s => Json.Str((JsonObject)s!, "id") == id)!; }

            // The first chat keeps running while a second chat is created and selected.
            var release = new TaskCompletionSource<bool>();
            answer = async (_, _, _) => { await release.Task; return new ModelReply { Items = { TestData.OutputMessage("Later") } }; };
            await host.ReceiveAsync(Message("send", new { sessionId = first, text = "Slow" }));
            await host.ReceiveAsync(Message("newChat", new { }));
            var second = Json.Str((JsonObject)State()["session"]!, "id")!;
            Assert.NotEqual(first, second);
            Assert.True(Summary(first)["running"]!.GetValue<bool>());
            Assert.Equal("Waiting for model", Json.Str(Summary(first), "activityText"));

            // Running chats cannot be deleted; their reply finishes in the background and is unread.
            await host.ReceiveAsync(Message("deleteSession", new { id = first }));
            Assert.Contains("Stop this chat", Json.Str(messages.Last(), "text"));
            release.SetResult(true);
            await Until(() => !Summary(first)["running"]!.GetValue<bool>());
            Assert.True(Summary(first)["unread"]!.GetValue<bool>());
            await host.ReceiveAsync(Message("openSession", new { id = first }));
            Assert.Equal(first, Json.Str((JsonObject)State()["session"]!, "id"));
            Assert.False(Summary(first)["unread"]!.GetValue<bool>());

            // Rename trims the title; closing the selected chat keeps it in history and starts a new chat.
            await host.ReceiveAsync(Message("renameSession", new { sessionId = first, title = "  Renamed  " }));
            Assert.Equal("Renamed", Json.Str(Summary(first), "title"));
            await host.ReceiveAsync(Message("closeChat", new { sessionId = first }));
            Assert.NotEqual(first, Json.Str((JsonObject)State()["session"]!, "id"));
            Assert.Equal("Renamed", Json.Str(Summary(first), "title"));

            // Deleting removes the chat file and its changed-files folder.
            var changes = Path.Combine(directory, "local", "changes", first);
            Directory.CreateDirectory(changes);
            File.WriteAllText(Path.Combine(changes, "manifest.json"), "{}");
            await host.ReceiveAsync(Message("deleteSession", new { id = first }));
            Assert.Contains(messages, m => Json.Str(m, "type") == "chatDeleted" && Json.Str(m, "sessionId") == first);
            Assert.False(File.Exists(Path.Combine(directory, "local", "sessions", first + ".json")));
            Assert.False(Directory.Exists(changes));
            Assert.DoesNotContain(State()["sessions"]!.AsArray(), s => Json.Str((JsonObject)s!, "id") == first);
            Assert.Contains(State()["sessions"]!.AsArray(), s => Json.Str((JsonObject)s!, "id") == second);
        }

        [Fact]
        public async Task ResponsesProfilesAndUnsafeLinksAreRefusedWithoutAddingTurns()
        {
            var (host, env) = Create();
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;
            var settings = (JsonObject)State()["settings"]!;
            settings["modelProfiles"]![0]!["apiMode"] = ApiModes.Responses;
            await host.ReceiveAsync(Message("saveSettings", new { settings, revision = 1 }));

            // Requests need a real client factory to hit the Responses check.
            var real = new ChatHost(env, new ChatHostOptions
            {
                DataDirectory = Path.Combine(directory, "local"), Settings = new SettingsStore(Path.Combine(directory, "roaming", "settings.json")),
                Credentials = new CredentialStore(Path.Combine(directory, "local", "credentials.dat"), b => b, b => b), Http = new HttpClient(), Version = "test",
            });
            await real.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Hi" }));
            Assert.Contains("Responses API format is not available", Json.Str(messages.Last(), "text"));
            await real.ReceiveAsync(Message("ready", new { }));
            Assert.Empty(State()["session"]!["turns"]!.AsArray());

            await host.ReceiveAsync(Message("openLink", new { url = "javascript:alert(1)" }));
            await host.ReceiveAsync(Message("openLink", new { url = "https://example.test/" }));
            Assert.Equal(new[] { "https://example.test/" }, env.Opened);
        }
    
        [Fact]
        public async Task ImageOnlyMessagesAreSentAndInvalidImagesAreRefused()
        {
            var (host, _) = Create();
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;

            // A message with a forged image type is refused with a notice and adds no turn.
            var forged = "data:image/jpeg;base64," + TestData.Png.Split(',')[1];
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "Look", images = new[] { new { name = "x", dataUrl = forged } } }));
            Assert.Contains("does not match", Json.Str(messages.Last(), "text"));
            await host.ReceiveAsync(Message("ready", new { }));
            Assert.Empty(State()["session"]!["turns"]!.AsArray());

            // An image without text is a message; the chat is titled by the image name and the model gets the image.
            IReadOnlyList<JsonObject>? input = null;
            answer = (items, _, _) => { input = items; return Task.FromResult(new ModelReply { Items = { TestData.OutputMessage("A pixel") } }); };
            await host.ReceiveAsync(Message("send", new { sessionId = chatId, text = "", images = new[] { new { id = "i1", name = "pixel.png", dataUrl = TestData.Png } } }));
            await Until(() => State()["running"]!.GetValue<bool>() == false && State()["session"]!["turns"]!.AsArray().Count == 1);
            Assert.Equal("pixel.png", State()["session"]!["title"]!.GetValue<string>());
            Assert.Equal("i1", State()["session"]!["turns"]![0]!["images"]![0]!["id"]!.GetValue<string>());
            Assert.Equal(TestData.Png, input!.Last()["content"]![0]!["image_url"]!.GetValue<string>());
        }

        [Fact]
        public async Task FileLinksOpenExistingFilesAndSelectionsBecomeReferences()
        {
            var workspace = Path.Combine(directory, "project");
            Directory.CreateDirectory(Path.Combine(workspace, "src"));
            File.WriteAllText(Path.Combine(workspace, "src", "a.cs"), "class A {}");
            var (host, env) = Create(workspace);
            await host.ReceiveAsync(Message("ready", new { }));
            var chatId = Json.Str((JsonObject)State()["session"]!, "id")!;

            // A relative link opens the workspace file at its line range; a missing file or bad line is a notice.
            await host.ReceiveAsync(Message("openFile", new { path = "src/a.cs", line = 3, endLine = 5 }));
            Assert.Equal($"{Path.Combine(workspace, "src", "a.cs")}:3:5:", env.Opened.Single());
            await host.ReceiveAsync(Message("openFile", new { path = "src/missing.cs" }));
            Assert.Contains("File not found", Json.Str(messages.Last(), "text"));
            await host.ReceiveAsync(Message("openFile", new { path = "src/a.cs", line = 0 }));
            await host.ReceiveAsync(Message("openFile", new { path = "https://example.test/a.cs" }));
            Assert.Single(env.Opened);

            // The add menu gets a workspace-relative reference to the active editor's selection.
            env.Selection = new EditorSelection { Path = Path.Combine(workspace, "src", "a.cs"), StartLine = 2, EndLine = 4 };
            await host.ReceiveAsync(Message("activeFileRequest", new { sessionId = chatId, requestId = "1" }));
            var reply = messages.Last();
            Assert.Equal(("activeFile", "1", "@src/a.cs:2-4", "a.cs"), (Json.Str(reply, "type"), Json.Str(reply, "requestId"), Json.Str(reply, "text"), Json.Str(reply, "name")));

            // Without an active editor, it explains what to do.
            env.Selection = null;
            await host.ReceiveAsync(Message("activeFileRequest", new { sessionId = chatId, requestId = "2" }));
            Assert.Contains("Open a file", Json.Str(messages.Last(), "unavailable"));
        }
    }
}
