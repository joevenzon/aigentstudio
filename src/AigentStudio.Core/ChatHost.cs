using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>
    /// The IDE services the chat host needs. Implementations must be thread-safe: <see cref="Post"/> may be called
    /// from any thread and must deliver messages to the UI in call order.
    /// </summary>
    public interface IChatEnvironment
    {
        /// <summary>Sends a message to the chat UI. Messages sent while no UI exists may be dropped.</summary>
        void Post(JsonObject message);

        /// <summary>The workspace root (solution directory or open folder), or null when none is open.</summary>
        string? WorkspaceRoot { get; }

        /// <summary>Opens a checked http, https, or mailto link outside the IDE.</summary>
        void OpenExternal(string url);

        /// <summary>
        /// Opens a file in the IDE editor. With a 1-based <paramref name="line"/>, the caret moves there (to
        /// <paramref name="column"/> when given), and lines up to <paramref name="endLine"/> are selected.
        /// </summary>
        void OpenFile(string path, int? line = null, int? endLine = null, int? column = null);

        /// <summary>Returns the active editor's file and selected lines, or null when no file editor is active.</summary>
        Task<EditorSelection?> GetEditorSelectionAsync();

        /// <summary>Opens the IDE's diff window with a read-only original on the left and the live file on the right.</summary>
        void OpenDiff(string originalPath, string currentPath, string title);
    }

    /// <summary>Everything the chat host stores or calls, gathered so tests can supply fakes.</summary>
    public sealed class ChatHostOptions
    {
        /// <summary>Folder for chats and per-workspace state (the local application data folder).</summary>
        public string DataDirectory { get; set; } = "";
        public SettingsStore Settings { get; set; } = null!;
        public CredentialStore Credentials { get; set; } = null!;
        public HttpClient Http { get; set; } = null!;
        public string Version { get; set; } = "";

        /// <summary>Creates the model client for a turn; defaults to <see cref="Api.CreateClient"/>.</summary>
        public Func<ChatRequestSettings, string, IModelClient>? ClientFactory { get; set; }

        /// <summary>The ripgrep executable for the grep and find tools; a bare name is looked up on PATH.</summary>
        public string RipgrepPath { get; set; } = "rg";
    }

    /// <summary>
    /// The chat backend behind the UI. It owns the open chats, runs their turns, saves them, and answers UI messages.
    /// All of its work runs one step at a time on a private exclusive scheduler, so chat state is never touched by
    /// two threads at once; model streams and file I/O still run without blocking the IDE. Public methods may be
    /// called from any thread and complete when the work is done. Errors in UI requests are reported to the UI as
    /// notices instead of being thrown.
    /// </summary>
    public sealed class ChatHost : IDisposable
    {
        private const int UpdateDelayMs = 120;
        private readonly TaskScheduler scheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        private readonly IChatEnvironment env;
        private readonly ChatHostOptions options;
        private readonly SessionStore store;
        private readonly string workspaceStatePath;
        private readonly Dictionary<string, ChatRuntime> chats = new Dictionary<string, ChatRuntime>();

        // Saved chats that are not open, for the history list; loaded once, then kept in step with closes and deletes.
        private readonly Dictionary<string, SessionSummary> history = new Dictionary<string, SessionSummary>();
        private readonly ApprovalManager approvals;
        private readonly BashSessions shells;
        private AuthorizationState authorization = new AuthorizationState();
        private BashAvailability bash = new BashAvailability();

        // The valid MCP server entries of the settings, and the MCP tools last listed, for the draft's tool picker.
        private List<McpServerConfig> mcpServers = new List<McpServerConfig>();
        private List<ToolOption> mcpCatalog = new List<ToolOption>();
        private string defaultPermissionMode = PermissionModes.Normal;
        private string? configurationKey;
        private Session? selected;
        private bool initialized;
        private bool closing;

        // Settings that only change display or the default mode for new chats; changing them keeps grants.
        private static readonly string[] PreservingSettings = { "permissionMode", "expandDetails", "collapseDetailsOnComplete", "showOtherWorkspaceChats" };

        /// <summary>A loaded chat and its running generation, independent of which chat is selected.</summary>
        private sealed class ChatRuntime
        {
            public Session Session = null!;
            public CancellationTokenSource? Controller;
            public Task? Run;

            /// <summary>The running turn's tools, so the tool picker can change their selection.</summary>
            public SelectedToolRegistry? Tools;
            public bool UpdatePending;
            public string? LastSaveError;

            /// <summary>The chat's changed-files tracker, created on first use for its workspace.</summary>
            public FileChanges? Changes;
            public string? LastChangesError;

            /// <summary>True when the chat changed while another chat was selected.</summary>
            public bool Unread;

            /// <summary>Each MCP server's status in the latest turn or tool discovery, keyed by server name.</summary>
            public Dictionary<string, string> ServerStatus = new Dictionary<string, string>();

            /// <summary>Cancels the chat's running MCP tool discovery, if any.</summary>
            public CancellationTokenSource? Discovery;

            /// <summary>The running turn's current stage (part and status), when it started, and a one-line preview.</summary>
            public string? ActivityKey;
            public long ActivityStartedAt;
            public string? ActivityText;
        }

        public ChatHost(IChatEnvironment env, ChatHostOptions options)
        {
            this.env = env;
            this.options = options;
            store = new SessionStore(Path.Combine(options.DataDirectory, "sessions"));
            workspaceStatePath = Path.Combine(options.DataDirectory, "workspaces.json");

            // Approval cards go to the UI as they change; a repeat card's Stop cancels the turn it came from. Accepted
            // MCP server configurations are kept in the data folder.
            var acceptedPath = Path.Combine(options.DataDirectory, "mcp-accepted.json");
            approvals = new ApprovalManager(() => authorization,
                cards => Post(new JsonObject { ["type"] = "approvals", ["cards"] = new JsonArray(cards.Select(card => (JsonNode)card.ToJson()).ToArray()) }),
                (chatId, turnId) => _ = Run(() =>
                {
                    if (chats.TryGetValue(chatId, out var chat) && chat.Session.Turns.LastOrDefault()?.Id == turnId) chat.Controller?.Cancel();
                    return Task.CompletedTask;
                }),
                ReadAccepted(acceptedPath),
                fingerprints =>
                {
                    try { AtomicFile.WriteAllText(acceptedPath, Json.StringArray(fingerprints).ToJsonString(Json.Indented)); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    {
                        Notice($"Could not save the accepted MCP servers; they will be asked about again next time: {error.Message}", true);
                    }
                });

            // Each chat's shell reports lost state to that chat.
            shells = new BashSessions((chatId, text) => Notice(text, false, chatId));
            RefreshAuthorization();
        }

        /// <summary>Reads the accepted MCP server fingerprints. A missing or damaged file accepts nothing.</summary>
        private static List<string> ReadAccepted(string path)
        {
            try
            {
                if (!File.Exists(path) || Json.Parse(File.ReadAllText(path)) is not JsonArray array) return new List<string>();
                return array.Where(item => Json.IsString(item, out _)).Select(item => item!.GetValue<string>()).ToList();
            }
            catch (Exception error) when (error is IOException || error is System.Text.Json.JsonException || error is UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }

        // ----- Entry points (any thread) -----

        /// <summary>Handles one JSON message from the chat UI.</summary>
        public Task ReceiveAsync(string json) => Run(async () =>
        {
            JsonObject? message = null;
            try
            {
                message = Json.Parse(json) as JsonObject;
                if (message != null) await HandleAsync(message);
            }
            catch (Exception error)
            {
                // Settings saves report to the form; everything else becomes a notice for its chat.
                if (Json.Str(message, "type") == "saveSettings") Post(new JsonObject { ["type"] = "settingsSaveFailed", ["revision"] = Json.Clone(message!["revision"]), ["text"] = Errors.Text(error) });
                else Notice(Errors.Text(error), true, Json.Str(message, "sessionId"));
            }
        });

        /// <summary>Creates and selects a new chat (the New Chat command).</summary>
        public Task NewChatAsync() => Run(CreateChatAsync);

        /// <summary>Shows the settings page, optionally focusing <c>apiKey</c> or <c>reviewerKey</c>.</summary>
        public Task ShowSettingsAsync(string? focus = null) => Run(() =>
        {
            Post(new JsonObject { ["type"] = "showSettings", ["focus"] = focus });
            return Task.CompletedTask;
        });

        /// <summary>Selects the new workspace's last chat, or a new chat, after a solution or folder opens or closes.</summary>
        public Task WorkspaceChangedAsync() => Run(async () =>
        {
            RefreshAuthorization();
            if (!initialized) return;
            if (await RestoreLastChatAsync()) await SendStateAsync();
            else await CreateChatAsync();
        });

        /// <summary>Republishes state after the settings file changed outside the UI.</summary>
        public Task SettingsChangedAsync() => Run(() =>
        {
            RefreshAuthorization();
            return SendStateAsync();
        });

        /// <summary>Discards the selected chat's Bash shell and its state (the Reset Terminal command).</summary>
        public Task ResetTerminalAsync() => Run(async () =>
        {
            await EnsureInitializedAsync();
            ResetTerminal(selected!.Id);
        });

        /// <summary>Stops every running turn and waits (briefly) for them to save.</summary>
        public async Task ShutdownAsync()
        {
            var runs = await Run(() =>
            {
                closing = true;
                foreach (var chat in chats.Values) { chat.Controller?.Cancel(); chat.Discovery?.Cancel(); }
                approvals.Dispose();
                shells.Dispose();
                return Task.FromResult(chats.Values.Select(chat => chat.Run).Where(run => run != null).Cast<Task>().ToArray());
            });
            await Task.WhenAny(Task.WhenAll(runs), Task.Delay(5000));
        }

        public void Dispose()
        {
            closing = true;
            foreach (var chat in chats.Values.ToList()) { chat.Controller?.Cancel(); chat.Discovery?.Cancel(); }
            approvals.Dispose();
            shells.Dispose();
        }

        private Task Run(Func<Task> action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.DenyChildAttach, scheduler).Unwrap();

        private Task<T> Run<T>(Func<Task<T>> action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.DenyChildAttach, scheduler).Unwrap();

        // ----- Startup and selection -----

        /// <summary>Loads the workspace's last chat, or creates one, the first time any request arrives.</summary>
        private async Task EnsureInitializedAsync()
        {
            if (initialized) return;
            initialized = true;
            RefreshAuthorization();

            // The history list starts from the saved chats; open chats are added to it as they are listed.
            try
            {
                foreach (var summary in await store.ListAsync()) history[summary.Id] = summary;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                Notice($"Could not list saved chats: {Errors.Text(error)}", true);
            }

            if (!await RestoreLastChatAsync()) await CreateChatAsync(sendState: false);
        }

        /// <summary>Selects the last chat used in the current workspace. Returns false when it is missing or unreadable.</summary>
        private async Task<bool> RestoreLastChatAsync()
        {
            var last = ReadWorkspaceState().TryGetValue(WorkspaceKey(), out var id) ? id : null;
            if (last == null) return false;
            try
            {
                await SelectChatAsync(last, sendState: false);
                return true;
            }
            catch (Exception error) when (error is IOException || error is ArgumentException || error is System.Text.Json.JsonException || error is InvalidDataException)
            {
                return false;
            }
        }

        /// <summary>Selects a chat, loading it if it is not open. An open chat is reused, so a running turn is kept.</summary>
        private async Task SelectChatAsync(string id, bool sendState = true)
        {
            if (!chats.TryGetValue(id, out var chat))
            {
                var session = await store.LoadAsync(id);
                var bindProfile = session.ModelProfileId == null;
                chat = Remember(session);

                // Bind older chats once, so a later change of the default profile cannot move them.
                if (bindProfile) await PersistAsync(chat);
            }

            selected = chat.Session;
            chat.Unread = false;
            WriteWorkspaceState(WorkspaceKey(), id);
            if (sendState) await SendStateAsync();
        }

        /// <summary>Registers an open chat, binding it to the default profile when it has none. It starts in the default approval mode.</summary>
        private ChatRuntime Remember(Session session)
        {
            session.ModelProfileId ??= options.Settings.Read().Settings.DefaultProfileId;
            approvals.SetMode(session.Id, defaultPermissionMode);
            var chat = new ChatRuntime { Session = session };
            chats[session.Id] = chat;
            return chat;
        }

        /// <summary>Creates, saves, and selects a chat that snapshots the workspace's agents.md, then clears the draft.</summary>
        private async Task CreateChatAsync() => await CreateChatAsync(sendState: true);

        private async Task CreateChatAsync(bool sendState)
        {
            initialized = true;
            var session = Sessions.Create();
            session.Workspace = env.WorkspaceRoot;
            string? warning = null;
            try { session.WorkspaceInstructions = Instructions.Read(env.WorkspaceRoot); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                // Chat stays available; unreadable project guidance is reported.
                warning = $"Could not load workspace agents.md: {error.Message}";
            }

            var chat = Remember(session);
            await PersistAsync(chat);
            await SelectChatAsync(session.Id, sendState);
            Post(new JsonObject { ["type"] = "draft", ["sessionId"] = session.Id, ["text"] = "", ["images"] = new JsonArray() });
            if (warning != null) Notice(warning, true, session.Id);
        }

        private string WorkspaceKey() => env.WorkspaceRoot == null ? "" : Sessions.NormalizeWorkspace(env.WorkspaceRoot);

        /// <summary>Reads the map of workspace key to last selected chat. A missing or damaged file is empty.</summary>
        private Dictionary<string, string> ReadWorkspaceState()
        {
            try
            {
                if (!File.Exists(workspaceStatePath) || Json.Parse(File.ReadAllText(workspaceStatePath)) is not JsonObject obj) return new Dictionary<string, string>();
                return obj.Where(pair => Json.IsString(pair.Value, out _)).ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<string>());
            }
            catch (Exception error) when (error is IOException || error is System.Text.Json.JsonException || error is UnauthorizedAccessException)
            {
                return new Dictionary<string, string>();
            }
        }

        private void WriteWorkspaceState(string key, string id)
        {
            var state = ReadWorkspaceState();
            if (state.TryGetValue(key, out var current) && current == id) return;
            state[key] = id;
            var json = new JsonObject();
            foreach (var pair in state) json[pair.Key] = pair.Value;
            try { AtomicFile.WriteAllText(workspaceStatePath, json.ToJsonString(Json.Indented)); }
            catch (IOException) { /* Losing the last-chat hint only means a new chat opens next time. */ }
        }

        // ----- UI messages -----

        private async Task HandleAsync(JsonObject message)
        {
            var type = Json.Str(message, "type");
            if (type == null || closing) return;
            await EnsureInitializedAsync();

            // Explicit chat IDs keep delayed controls attached to the chat they came from.
            var chatId = Json.Str(message, "sessionId") ?? selected!.Id;
            switch (type)
            {
                case "ready":
                    await SendStateAsync();
                    break;

                case "stop":
                    if (chats.TryGetValue(chatId, out var running)) { running.Controller?.Cancel(); running.Discovery?.Cancel(); }
                    break;

                case "discoverTools":
                    await DiscoverToolsAsync(chatId);
                    break;

                case "send":
                    await SendAsync(chatId, Json.Str(message, "text") ?? "", Images.Validate(message["images"]), ToolSelection.Validate(message["enabledTools"]));
                    break;

                case "turnTools":
                    await SetTurnToolsAsync(chatId, Json.Str(message, "turnId"), ToolSelection.Validate(message["enabledTools"]));
                    break;

                case "modelSelection":
                    await SelectModelAsync(chatId, Json.Str(message, "profileId"), Json.Str(message, "effort"));
                    break;

                case "newChat":
                    await CreateChatAsync();
                    break;

                case "openSession":
                    await SelectChatAsync(Json.Str(message, "id") ?? throw new InvalidOperationException("Chat not found."));
                    break;

                case "fork":
                    await ForkChatAsync(chatId, Json.Str(message, "turnId"));
                    break;

                case "renameSession":
                    await RenameChatAsync(chatId, Json.Str(message, "title"));
                    break;

                case "closeChat":
                    await CloseChatAsync(chatId);
                    break;

                case "deleteSession":
                    await DeleteChatAsync(Json.Str(message, "id"));
                    break;

                case "approvalReply":
                    approvals.Reply(chatId, Json.Str(message, "id"), Json.Str(message, "decision"));
                    break;

                case "permissionMode":
                    // The choice applies to this chat only; the default for new chats is a setting.
                    var mode = Json.Str(message, "mode");
                    if (!PermissionModes.IsValid(mode) || !chats.ContainsKey(chatId)) break;
                    approvals.SetMode(chatId, mode!);
                    await SendStateAsync();
                    break;

                case "saveSettings":
                    // MCP servers entered on the settings page count as accepted for the current workspace.
                    AssertIdle();
                    var saved = options.Settings.Save(message["settings"] as JsonObject ?? throw new ConfigurationException("Invalid settings."));
                    approvals.AcceptServers(McpServers.Validate(saved.McpServers).Select(server => McpServers.Fingerprint(server, env.WorkspaceRoot)));
                    RefreshAuthorization();
                    await SendStateAsync();
                    Post(new JsonObject { ["type"] = "settingsSaved", ["revision"] = Json.Clone(message["revision"]) });
                    break;

                case "displayPreferences":
                    // These only affect rendering, so they save even while chats run.
                    options.Settings.SaveDisplayPreferences(message["preferences"] as JsonObject ?? throw new ConfigurationException("Invalid display preferences."));
                    RefreshAuthorization();
                    await SendStateAsync();
                    break;

                case "setApiKey":
                    await SetApiKeyAsync(Json.Str(message, "profileId"), Json.Str(message, "value"));
                    break;

                case "setReviewerApiKey":
                    AssertIdle();
                    options.Credentials.Set(ReviewerSecretKey(SettingsRules.Reviewer(options.Settings.Read().Settings).EndpointUrl), Json.Str(message, "value"));
                    await SendStateAsync();
                    Notice(string.IsNullOrWhiteSpace(Json.Str(message, "value")) ? "Reviewer API key removed." : "Reviewer API key saved securely.");
                    break;

                case "setMcpSecret":
                    SetMcpSecret(Json.Str(message, "name"), Json.Str(message, "value"));
                    await SendStateAsync();
                    break;

                case "openLink":
                    env.OpenExternal(Links.SafeLinkUrl(Json.Str(message, "url")) ?? throw new InvalidOperationException("Only HTTP, HTTPS, and email links can be opened."));
                    break;

                case "openFile":
                    OpenFileReference(message);
                    break;

                case "activeFileRequest":
                    await SendActiveFileAsync(Json.Str(message, "requestId"));
                    break;

                case "openSettingsFile":
                    if (!File.Exists(options.Settings.Path)) options.Settings.Save(options.Settings.Read().Settings.ToJson());
                    env.OpenFile(options.Settings.Path);
                    break;

                case "openFileDiff":
                    OpenFileDiff(chatId, Json.Str(message, "id"));
                    break;

                case "resetTerminal":
                    ResetTerminal(chatId);
                    break;
            }
        }

        /// <summary>
        /// Opens a clicked file link. The UI's path, line, end line, and column are checked again, and only the exact
        /// path is looked up. Throws with a message for the user when the reference is invalid or the file is missing.
        /// </summary>
        private void OpenFileReference(JsonObject message)
        {
            // Lines and columns must be positive whole numbers, and a column or an end line needs a line.
            int? Number(string key)
            {
                if (message[key] == null) return null;
                if (!Json.IsSafeInteger(message[key], out var value) || value < 1 || value > int.MaxValue) throw new InvalidOperationException("File lines and columns must be positive integers.");
                return (int)value;
            }

            var line = Number("line");
            var endLine = Number("endLine");
            var column = Number("column");
            if (line == null && (endLine != null || column != null)) throw new InvalidOperationException("A column or end line requires a line number.");
            if (endLine < line) throw new InvalidOperationException("A line range cannot end before it starts.");

            env.OpenFile(FileLinks.Resolve(env.WorkspaceRoot, Json.Str(message, "path")), line, endLine, column);
        }

        /// <summary>
        /// Answers the composer's add menu with a reference to the active editor's file and selected lines, or with why
        /// there is none. The UI inserts the reference itself, and matches the reply to its request by ID.
        /// </summary>
        private async Task SendActiveFileAsync(string? requestId)
        {
            if (requestId == null) return;
            var selection = await env.GetEditorSelectionAsync();
            var reply = new JsonObject { ["type"] = "activeFile", ["requestId"] = requestId };
            if (selection == null || string.IsNullOrEmpty(selection.Path)) reply["unavailable"] = "Open a file in the editor first.";
            else
            {
                reply["text"] = FileLinks.Format(selection, env.WorkspaceRoot);
                reply["name"] = Path.GetFileName(selection.Path);
            }

            Post(reply);
        }

        /// <summary>Discards a chat's shell. A running Bash call ends as closed; the next call starts a fresh shell.</summary>
        private void ResetTerminal(string chatId)
        {
            if (!shells.Reset(chatId)) Notice("This chat has no Bash shell. The first authorized Bash call starts one.", false, chatId);
        }

        // ----- History: fork, rename, close, delete -----

        /// <summary>
        /// Forks a chat before one of its user messages (Fork &amp; edit): saves and selects a new chat with the earlier
        /// turns, then fills its draft with that message's text, images, and tool selection (null for all tools). The
        /// fork starts with no grants, no shell, and its own changed-files history. Refused while the source runs.
        /// </summary>
        private async Task ForkChatAsync(string chatId, string? turnId)
        {
            if (!chats.TryGetValue(chatId, out var source) || source.Controller != null) throw new InvalidOperationException("Wait for this chat to finish before forking it.");
            var (session, draft) = Sessions.Fork(source.Session, turnId ?? "");

            // Save and select the fork before its draft arrives, so the draft lands in the new chat.
            var chat = Remember(session);
            await PersistAsync(chat);
            await SelectChatAsync(session.Id);
            Post(new JsonObject
            {
                ["type"] = "draft", ["sessionId"] = session.Id, ["text"] = draft.Text,
                ["images"] = Json.ToNode(draft.Images), ["enabledTools"] = draft.EnabledTools == null ? null : Json.StringArray(draft.EnabledTools),
            });
        }

        /// <summary>Renames an open chat. A blank title is ignored; titles are trimmed and limited to 120 characters.</summary>
        private async Task RenameChatAsync(string chatId, string? title)
        {
            if (!chats.TryGetValue(chatId, out var chat)) throw new InvalidOperationException("Chat is no longer open.");
            title = title?.Trim();
            if (string.IsNullOrEmpty(title)) return;

            chat.Session.Title = title!.Length > 120 ? title.Substring(0, 120) : title;
            await PersistAsync(chat);
            await SendStateAsync();
        }

        /// <summary>
        /// Closes an open chat: stops its turn, discards its shell, approvals, and grants, saves it, and unloads it.
        /// The chat stays in history. Closing the selected chat starts a new one.
        /// </summary>
        private async Task CloseChatAsync(string chatId)
        {
            if (!chats.TryGetValue(chatId, out var chat)) return;

            // Stop everything the chat owns, then wait for its turn to save its stopped state.
            chat.Controller?.Cancel();
            chat.Discovery?.Cancel();
            shells.Reset(chatId);
            approvals.CloseChat(chatId);
            if (chat.Run != null) await chat.Run.ContinueWith(_ => { }, scheduler);
            await PersistAsync(chat);

            // Unload it; the saved file keeps it listed.
            chats.Remove(chatId);
            history[chatId] = SessionSummary.From(chat.Session);
            if (selected?.Id == chatId) await CreateChatAsync();
            else await SendStateAsync();
        }

        /// <summary>
        /// Deletes a chat's file, its changed-files originals, and its diff copies, and forgets it. Running chats are
        /// refused. Deleting the selected chat starts a new one. Folders that cannot be removed are reported; the
        /// chat is still deleted.
        /// </summary>
        private async Task DeleteChatAsync(string? id)
        {
            if (id == null || (!chats.ContainsKey(id) && !history.ContainsKey(id))) throw new InvalidOperationException("Chat not found.");
            if (chats.TryGetValue(id, out var open) && open.Controller != null) throw new InvalidOperationException("Stop this chat before deleting it.");

            // Remove the chat file first, so a failure leaves the chat intact.
            await store.DeleteAsync(id);
            approvals.CloseChat(id);
            shells.Reset(id);
            chats.Remove(id);
            history.Remove(id);
            Post(new JsonObject { ["type"] = "chatDeleted", ["sessionId"] = id });

            // Saved originals and the read-only copies opened in diff windows.
            foreach (var folder in new[] { Path.Combine(options.DataDirectory, "changes", id), Path.Combine(Path.GetTempPath(), "Aigent Studio", "originals", id) })
            {
                try { DeleteFolder(folder); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    Notice($"Chat deleted, but {folder} could not be removed: {error.Message}", true);
                }
            }

            if (selected?.Id == id) await CreateChatAsync();
            else await SendStateAsync();
        }

        /// <summary>Deletes a folder and everything in it, including read-only files. A missing folder is ignored.</summary>
        private static void DeleteFolder(string path)
        {
            if (!Directory.Exists(path)) return;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, true);
        }

        /// <summary>
        /// Lists open and saved chats for the history pane, newest update first, with live state for open chats. When
        /// chats from other workspaces are hidden, the selected chat, running chats, and chats whose workspace is
        /// unknown stay listed. Pending approvals are not included; the UI has the cards.
        /// </summary>
        private JsonArray Summaries()
        {
            var all = new Dictionary<string, SessionSummary>(history);
            foreach (var chat in chats.Values) all[chat.Session.Id] = SessionSummary.From(chat.Session);

            // Optionally keep only the current workspace's chats.
            var showOthers = options.Settings.Read().Settings.ShowOtherWorkspaceChats;
            var current = env.WorkspaceRoot;
            bool Listed(SessionSummary summary) =>
                showOthers || summary.Workspace == null || summary.Id == selected?.Id
                || (chats.TryGetValue(summary.Id, out var open) && open.Controller != null)
                || (current != null && Sessions.SameWorkspace(summary.Workspace, current));

            var list = new JsonArray();
            foreach (var summary in all.Values.Where(Listed).OrderByDescending(summary => summary.UpdatedAt, StringComparer.Ordinal))
            {
                chats.TryGetValue(summary.Id, out var chat);
                var running = chat?.Controller != null;
                list.Add(new JsonObject
                {
                    ["id"] = summary.Id, ["title"] = summary.Title, ["updatedAt"] = summary.UpdatedAt, ["workspace"] = summary.Workspace,
                    ["running"] = running, ["unread"] = chat?.Unread ?? false,
                    ["stepStartedAt"] = running ? chat!.ActivityStartedAt : (long?)null,
                    ["activityText"] = running ? chat!.ActivityText : null,
                });
            }

            return list;
        }

        /// <summary>Sends the history list and whether any chat runs, so background chats show live status.</summary>
        private void PublishActivity() =>
            Post(new JsonObject { ["type"] = "chatActivity", ["sessions"] = Summaries(), ["anyRunning"] = AnyRunning() });

        /// <summary>
        /// Records the running turn's current stage for the history pane: the tool that runs or waits for approval,
        /// else the latest other part. The stage's start time resets only when the stage changes. The preview is the
        /// last 200 characters of its output, on one line.
        /// </summary>
        private static void UpdateActivity(ChatRuntime chat)
        {
            var turn = chat.Session.Turns.LastOrDefault();
            if (turn == null) return;

            // Queued tools must not hide the tool that runs or waits for approval.
            var parts = Enumerable.Reverse(turn.Parts).ToList();
            var part = parts.FirstOrDefault(p => p.Kind == "tool" && (p.Status == "running" || p.Status == "awaiting_approval"))
                ?? parts.FirstOrDefault(p => p.Kind != "tool" || p.Status != "queued") ?? parts.FirstOrDefault();
            var key = $"{turn.Id}:{part?.Id ?? "waiting"}:{(part?.Kind == "tool" ? part.Status : "")}";
            var text = part?.Kind == "tool" ? (string.IsNullOrEmpty(part.Result) ? $"{part.Name}: {part.Arguments}" : part.Result!)
                : string.IsNullOrEmpty(part?.Text) ? "Waiting for model" : part!.Text!;

            if (chat.ActivityKey != key) chat.ActivityStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            chat.ActivityKey = key;
            chat.ActivityText = Regex.Replace(text.Length > 200 ? text.Substring(text.Length - 200) : text, @"\s+", " ").Trim();
        }

        // ----- Changed files -----

        /// <summary>
        /// Returns the chat's changed-files tracker, creating it for the workspace of the chat's first change (or the
        /// current workspace when it has none yet). Returns null when there is no workspace. Throws when the saved
        /// list cannot be loaded.
        /// </summary>
        private FileChanges? ChangesFor(ChatRuntime chat)
        {
            var workspace = chat.Session.FileChangesWorkspace ?? env.WorkspaceRoot;
            if (workspace == null) return null;
            if (chat.Changes != null && chat.Changes.Workspace == workspace) return chat.Changes;

            // A completed write records the workspace on the chat and refreshes the list in the UI.
            chat.Changes = new FileChanges(workspace, Path.Combine(options.DataDirectory, "changes", chat.Session.Id), () => _ = Run(async () =>
            {
                if (chat.Session.FileChangesWorkspace == null)
                {
                    chat.Session.FileChangesWorkspace = workspace;
                    await PersistAsync(chat).ContinueWith(_ => { }, scheduler);
                }

                Post(new JsonObject { ["type"] = "fileChanges", ["sessionId"] = chat.Session.Id, ["files"] = FileChangesState(chat) });
            }));
            return chat.Changes;
        }

        /// <summary>Returns the chat's changed files for the UI. A failure is reported once and shows an empty list.</summary>
        private JsonArray FileChangesState(ChatRuntime chat)
        {
            try
            {
                var list = ChangesFor(chat)?.List() ?? new List<FileChange>();
                chat.LastChangesError = null;
                return new JsonArray(list.Select(change => (JsonNode)change.ToJson()).ToArray());
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                var text = $"Could not load chat file changes: {Errors.Text(error)}";
                if (text != chat.LastChangesError) Notice(text, true, chat.Session.Id);
                chat.LastChangesError = text;
                return new JsonArray();
            }
        }

        /// <summary>
        /// Opens the IDE diff of a changed file against its chat original. The original is copied to a read-only
        /// temporary file named like the target, so the diff window shows the right file type. Throws for an ID the
        /// chat does not track or a file that no longer exists.
        /// </summary>
        private void OpenFileDiff(string chatId, string? id)
        {
            if (id == null || !chats.TryGetValue(chatId, out var chat) || ChangesFor(chat) is not FileChanges changes) return;
            var target = changes.Target(id);
            var name = Path.GetFileName(target);

            // Saved originals never change, so an existing copy is reused.
            var copy = Path.Combine(Path.GetTempPath(), "Aigent Studio", "originals", chatId, id, name);
            if (!File.Exists(copy))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.WriteAllBytes(copy, changes.Original(id));
                File.SetAttributes(copy, FileAttributes.ReadOnly);
            }

            env.OpenDiff(copy, target, $"{name} (Chat original ↔ Current)");
        }

        /// <summary>
        /// Starts a turn: captures the chat's model settings and tools, saves the user message with its checked images
        /// and tool selection (null for all tools), and runs the agent in the background. Messages without text or
        /// images are ignored. Throws when the chat is busy or the profile cannot be used.
        /// </summary>
        private async Task SendAsync(string chatId, string text, List<ImageInput> images, List<string>? enabledTools)
        {
            if (!chats.TryGetValue(chatId, out var chat)) throw new InvalidOperationException("Chat is no longer open.");
            if (chat.Controller != null) throw new InvalidOperationException("Stop this chat’s current generation before sending another message.");
            if (chat.Discovery != null) throw new InvalidOperationException("Wait for MCP tool discovery to finish, or stop it, before sending.");
            if (text.Length > 1000000) throw new InvalidOperationException("Message is too long.");
            if (text.Trim().Length == 0 && images.Count == 0) return;

            // Capture the route, key, and limits for the whole turn.
            var session = chat.Session;
            var request = Profiles.ForChat(options.Settings.Read().Settings, session);
            var apiKey = options.Credentials.Get(Profiles.SecretKey(request.Profile)) ?? "";
            if (apiKey.Length == 0 && new Uri(request.Profile.EndpointUrl).Host == "api.openai.com") throw new InvalidOperationException("Set your OpenAI API key in Settings first.");
            var client = (options.ClientFactory ?? ((settings, key) => Api.CreateClient(settings, key, options.Http)))(request, apiKey);

            // The turn records its tool selection and the tools that were available to choose from.
            var turn = Turn.Create(text, images);
            turn.ModelConfig = Profiles.TurnConfig(request.Profile, request.ReasoningEffort);
            turn.EnabledTools = enabledTools;
            var (tools, mcp) = CreateTools(chat, turn, request);
            turn.AvailableTools = tools.Catalog.ToList();

            // Save the user message before generation starts; undo it when the save fails.
            session.Turns.Add(turn);
            if (session.Turns.Count == 1) session.Title = Title(text.Trim().Length > 0 ? text : images[0].Name);
            try { await PersistAsync(chat); }
            catch
            {
                session.Turns.Remove(turn);
                await tools.CloseAsync();
                throw;
            }

            chat.Controller = new CancellationTokenSource();
            chat.Tools = tools;
            chat.ServerStatus = new Dictionary<string, string>();
            UpdateActivity(chat);
            await SendStateAsync();
            Post(new JsonObject { ["type"] = "draft", ["sessionId"] = session.Id, ["text"] = "", ["images"] = new JsonArray() });
            chat.Run = RunTurnAsync(chat, turn, client, request, tools, mcp);
        }

        /// <summary>
        /// Changes the tool selection of a chat's running turn (from the tool picker). Later model requests see only
        /// the selected tools; pending approvals and running calls of tools switched off are cancelled. Ignored when
        /// the turn is not the chat's running turn.
        /// </summary>
        private async Task SetTurnToolsAsync(string chatId, string? turnId, List<string>? enabledTools)
        {
            if (!chats.TryGetValue(chatId, out var chat) || chat.Tools == null) return;
            var turn = chat.Session.Turns.LastOrDefault();
            if (turn == null || turn.Id != turnId || turn.Status != "running") return;

            turn.EnabledTools = enabledTools;
            chat.Tools.SetSelection(enabledTools);
            await PersistAsync(chat);
            await SendStateAsync();
        }

        /// <summary>
        /// Returns the tools a new turn would get, for the tool picker of the draft: the file tools and Bash when
        /// their sources are available, and the MCP tools listed by the latest turn or discovery of servers that are
        /// still configured.
        /// </summary>
        private List<ToolOption> ToolCatalog()
        {
            var catalog = new List<ToolOption>();
            if (env.WorkspaceRoot != null && authorization.Sources.ContainsKey(FileToolRegistry.SourceKey))
            {
                catalog.AddRange(FileToolRegistry.Options);
                if (bash.Source != null && authorization.Sources.ContainsKey(Bash.SourceKey)) catalog.Add(BashToolRegistry.Option);
            }

            var servers = new HashSet<string>(McpSources().Select(server => $"MCP / {server.Id}"));
            catalog.AddRange(mcpCatalog.Where(tool => servers.Contains(tool.Group)));
            return catalog;
        }

        /// <summary>The enabled MCP servers that tools may come from: valid entries while the permission policy is valid.</summary>
        private List<McpServerConfig> McpSources() => mcpServers.Where(server => server.Enabled && authorization.Sources.ContainsKey(server.Id)).ToList();

        /// <summary>Returns true unless a turn's selection holds only built-in tools, in which case MCP startup is skipped.</summary>
        private static bool UsesMcp(List<string>? enabledTools) =>
            enabledTools == null || enabledTools.Any(name => name != BashToolRegistry.Option.Name && !FileToolRegistry.Options.Any(tool => tool.Name == name));

        /// <summary>Returns a named MCP secret for <c>${secret:NAME}</c> placeholders, or null when it is not stored.</summary>
        private string? McpSecret(string name) => options.Credentials.Get(McpSecretPrefix + name);

        private const string McpSecretPrefix = "aigent.mcp.";

        /// <summary>
        /// Stores or removes (blank value) a named MCP secret. Names use letters, numbers, dots, underscores, and
        /// hyphens. Not allowed while a chat runs, so no starting server sees a half-changed set.
        /// </summary>
        private void SetMcpSecret(string? name, string? value)
        {
            AssertIdle();
            name = name?.Trim();
            if (string.IsNullOrEmpty(name) || !Regex.IsMatch(name, "^[A-Za-z0-9_.-]{1,128}$")) throw new InvalidOperationException("MCP secret names use letters, numbers, dots, underscores, and hyphens.");
            options.Credentials.Set(McpSecretPrefix + name, value);
            Notice(string.IsNullOrWhiteSpace(value) ? $"MCP secret “{name}” removed." : $"MCP secret “{name}” saved securely.");
        }

        /// <summary>Records one MCP server's status for a chat and sends the chat's statuses to the UI.</summary>
        private void SetServerStatus(ChatRuntime chat, string serverId, string status)
        {
            chat.ServerStatus[serverId] = status;
            Post(new JsonObject { ["type"] = "serverStatus", ["sessionId"] = chat.Session.Id, ["serverStatus"] = StringMap(chat.ServerStatus) });
        }

        private static JsonObject StringMap(Dictionary<string, string> map)
        {
            var json = new JsonObject();
            foreach (var pair in map) json[pair.Key] = pair.Value;
            return json;
        }

        /// <summary>
        /// Starts the enabled MCP servers for the draft's tool picker, lists their tools, and stops them again. It uses
        /// the same startup acceptance as a turn, so new servers show their card in this chat. Stop cancels it.
        /// </summary>
        private async Task DiscoverToolsAsync(string chatId)
        {
            if (!chats.TryGetValue(chatId, out var chat)) return;
            if (chat.Controller != null || chat.Discovery != null) throw new InvalidOperationException("Wait for this chat’s current work to finish before discovering MCP tools.");
            var servers = McpSources();
            if (servers.Count == 0)
            {
                Notice(SettingsRules.Authorization(options.Settings.Read().Settings).Error != null ? "Tools are disabled by an invalid permission policy." : "No enabled MCP servers are configured.", false, chatId);
                return;
            }

            // Connect like a turn would, with startup cards attached to this chat.
            using var discovery = chat.Discovery = new CancellationTokenSource();
            chat.ServerStatus = new Dictionary<string, string>();
            var authorizer = approvals.ForTurn(chatId, "tool-discovery", () => defaultPermissionMode);
            var mcp = new McpToolRegistry(servers, options.Settings.Read().Settings.RequestTimeoutSeconds * 1000, McpSecret, env.WorkspaceRoot, authorizer);
            try
            {
                await mcp.ConnectAsync(discovery.Token, (id, status) => SetServerStatus(chat, id, status));
                mcpCatalog = mcp.Catalog.ToList();
            }
            catch (OperationCanceledException)
            {
                SetServerStatus(chat, "discovery", "Tool discovery stopped.");
            }
            finally
            {
                await mcp.CloseAsync();
                chat.Discovery = null;
            }

            await SendStateAsync();
        }

        private static string Title(string text)
        {
            var title = Regex.Replace(text.Trim(), @"\s+", " ");
            return title.Length > 80 ? title.Substring(0, 80) : title;
        }

        /// <summary>
        /// Runs the agent for a turn, then closes its tools, saves the chat, and publishes its final state. The turn's
        /// MCP servers connect first, unless its selection holds only built-in tools.
        /// </summary>
        private async Task RunTurnAsync(ChatRuntime chat, Turn turn, IModelClient client, ChatRequestSettings request, SelectedToolRegistry tools, McpToolRegistry? mcp)
        {
            var controller = chat.Controller!;
            try
            {
                if (mcp != null && UsesMcp(turn.EnabledTools)) await ConnectMcpAsync(chat, turn, mcp, controller.Token);
                await Agent.RunAsync(chat.Session, turn, client, tools, request.MaxIterations, controller.Token,
                    checkpoint => Changed(chat, checkpoint), request.MaxToolResultChars);
            }
            finally
            {
                await tools.CloseAsync();
                await PersistAsync(chat).ContinueWith(_ => { }, scheduler);
                chat.Tools = null;
                chat.Controller = null;
                controller.Dispose();

                // A reply that finished in the background is unread until its chat is selected.
                if (selected?.Id != chat.Session.Id) chat.Unread = true;
                PublishActivity();
                if (selected?.Id == chat.Session.Id) await SendStateAsync();
            }
        }

        /// <summary>
        /// Connects a turn's MCP servers, showing each server's status in the chat, then records the turn's full tool
        /// list and remembers the MCP tools for the picker of later drafts. When the turn is stopped meanwhile, the
        /// agent records the stop.
        /// </summary>
        private async Task ConnectMcpAsync(ChatRuntime chat, Turn turn, McpToolRegistry mcp, CancellationToken cancellation)
        {
            try { await mcp.ConnectAsync(cancellation, (id, status) => SetServerStatus(chat, id, status)); }
            catch (OperationCanceledException) { return; }

            mcpCatalog = mcp.Catalog.ToList();
            turn.AvailableTools = chat.Tools?.Catalog.ToList() ?? turn.AvailableTools;
            await PersistAsync(chat).ContinueWith(_ => { }, scheduler);
            await SendStateAsync();
        }

        /// <summary>
        /// Returns the tools for a turn and its unconnected MCP registry (null without enabled MCP servers). The
        /// workspace file tools and Bash join when their sources are available (a workspace is open, the permission
        /// policy is valid, and for Bash an installation was found); MCP servers do not need a workspace.
        /// One authorizer serves the whole turn, so the repeat guard spans all tools; it keeps the chat's earlier
        /// grants, and in Auto mode asks the reviewer first. File edits are recorded in the chat's changed files; when
        /// its saved list cannot be loaded, the error is reported and edits are not recorded. The tools are limited to
        /// the turn's selection.
        /// </summary>
        private (SelectedToolRegistry Tools, McpToolRegistry? Mcp) CreateTools(ChatRuntime chat, Turn turn, ChatRequestSettings request)
        {
            var workspace = env.WorkspaceRoot;
            var builtins = workspace != null && authorization.Sources.ContainsKey(FileToolRegistry.SourceKey);
            var servers = McpSources();
            if (!builtins && servers.Count == 0) return (new SelectedToolRegistry(new EmptyToolRegistry(), turn.EnabledTools), null);
            var authorizer = approvals.ForTurn(chat.Session.Id, turn.Id, () => defaultPermissionMode,
                (call, cancellation, onProgress) => ReviewAsync(chat.Session, call, cancellation, onProgress),
                () => options.Settings.Read().Settings.ReviewerPromptRisk);
            var timeoutMs = request.RequestTimeoutSeconds * 1000;
            var registries = new List<IToolRegistry>();

            if (builtins)
            {
                // Load the chat's changed-files tracker.
                FileChanges? changes = null;
                try { changes = ChangesFor(chat); }
                catch (Exception error) when (!(error is OutOfMemoryException))
                {
                    Notice($"Could not load chat file changes; this turn's edits will not be listed: {Errors.Text(error)}", true, chat.Session.Id);
                }

                // Bash joins when an installation was found for this workspace.
                registries.Add(new FileToolRegistry(workspace!, authorizer, timeoutMs, options.RipgrepPath, changes));
                if (bash.Source != null && authorization.Sources.ContainsKey(Bash.SourceKey)) registries.Add(new BashToolRegistry(shells, chat.Session.Id, bash.Source, authorizer, timeoutMs));
            }

            // MCP servers connect when the turn starts running.
            var mcp = servers.Count > 0 ? new McpToolRegistry(servers, timeoutMs, McpSecret, workspace, authorizer) : null;
            if (mcp != null) registries.Add(mcp);
            return (new SelectedToolRegistry(new CompositeToolRegistry(registries.ToArray()), turn.EnabledTools), mcp);
        }

        /// <summary>
        /// Asks the Auto reviewer about a call. The reviewer route and keys are read when the review starts: the
        /// separate reviewer key, else the default profile's key when the endpoints match. The reviewer sees the
        /// chat's user requests (text and image counts) and the workspace root.
        /// </summary>
        private async Task<ToolAssessment> ReviewAsync(Session session, ToolRequest call, CancellationToken cancellation, Action<StreamProgress>? onProgress)
        {
            var settings = options.Settings.Read().Settings;
            var route = SettingsRules.Reviewer(settings);
            var main = Profiles.Selected(settings);
            var key = Reviewer.ApiKey(route, main.EndpointUrl, options.Credentials.Get(Profiles.SecretKey(main)) ?? "", options.Credentials.Get(ReviewerSecretKey(route.EndpointUrl)));

            var context = new ReviewContext
            {
                UserRequests = session.Turns.Select(turn => new ReviewRequest { Text = turn.Text, ImageCount = turn.Images.Count }).ToList(),
                Workspace = env.WorkspaceRoot ?? "(no workspace folder)",
            };
            return await Reviewer.ReviewAsync(route, key, context, call, options.Http, cancellation, onProgress);
        }

        /// <summary>
        /// Rebuilds the authorization inputs from the settings file and the workspace, including Bash discovery. Any
        /// change other than display options and the default mode invalidates pending approvals, grants, decisions
        /// not yet dispatched, and every chat's Bash shell.
        /// </summary>
        private void RefreshAuthorization()
        {
            var settings = options.Settings.Read().Settings;
            var (engine, error) = SettingsRules.Authorization(settings);
            var workspace = env.WorkspaceRoot;

            // Built-in tools exist only with a workspace and a valid policy; Bash also needs an installation.
            var sources = new Dictionary<string, string>();
            bash = Bash.Discover(settings.BashEnabled, settings.BashPath, workspace);
            if (workspace != null && error == null)
            {
                sources[FileToolRegistry.SourceKey] = FileToolRegistry.Fingerprint(workspace);
                if (bash.Source != null) sources[Bash.SourceKey] = bash.Source.Fingerprint;
            }

            // Each enabled MCP server is a source bound to its configuration and the workspace. Invalid entries were
            // already reported as settings problems and replaced by no servers.
            try { mcpServers = McpServers.Validate(settings.McpServers); }
            catch (ConfigurationException) { mcpServers = new List<McpServerConfig>(); }
            if (error == null)
            {
                foreach (var server in mcpServers.Where(server => server.Enabled)) sources[server.Id] = McpServers.Fingerprint(server, workspace);
            }

            authorization = new AuthorizationState { Revision = PermissionEngine.PolicyRevision(settings.Permission), Workspace = workspace ?? "", Engine = engine, Sources = sources };
            defaultPermissionMode = settings.PermissionMode;

            // Compare everything that can change what a decision means.
            var key = settings.ToJson();
            foreach (var name in PreservingSettings) key.Remove(name);
            key["workspace"] = workspace;
            var text = key.ToJsonString();
            if (configurationKey != null && text != configurationKey)
            {
                approvals.Invalidate();
                shells.ResetAll();
                mcpCatalog = new List<ToolOption>();
            }

            configurationKey = text;
        }

        /// <summary>
        /// Reacts to agent progress: saves checkpoints, tracks the chat's activity and unread state, and sends the
        /// latest turn and the history list to the UI at most every 120 ms, so fast streams do not flood the UI.
        /// </summary>
        private void Changed(ChatRuntime chat, bool checkpoint)
        {
            if (checkpoint) _ = PersistAsync(chat).ContinueWith(_ => { }, scheduler);
            UpdateActivity(chat);
            if (selected?.Id != chat.Session.Id) chat.Unread = true;
            if (chat.UpdatePending) return;
            chat.UpdatePending = true;
            Task.Delay(UpdateDelayMs).ContinueWith(_ =>
            {
                chat.UpdatePending = false;
                var turn = chat.Session.Turns.LastOrDefault();
                if (turn == null) return;
                Post(new JsonObject
                {
                    ["type"] = "turnUpdate", ["sessionId"] = chat.Session.Id,
                    ["turn"] = new JsonObject
                    {
                        ["id"] = turn.Id, ["parts"] = Json.ToNode(turn.Parts), ["usage"] = Json.ToNode(turn.Usage),
                        ["lastUsage"] = Json.ToNode(turn.LastUsage), ["status"] = turn.Status, ["activity"] = Json.ToNode(turn.Activity),
                    },
                    ["usage"] = Json.ToNode(chat.Session.TotalUsage()),
                });
                PublishActivity();
            }, CancellationToken.None, TaskContinuationOptions.None, scheduler);
        }

        /// <summary>Changes a chat's profile and, optionally, its effort for that profile. Not allowed while it runs.</summary>
        private async Task SelectModelAsync(string chatId, string? profileId, string? effort)
        {
            if (!chats.TryGetValue(chatId, out var chat)) throw new InvalidOperationException("Chat is no longer open.");
            if (chat.Controller != null) throw new InvalidOperationException("Stop this chat’s generation before changing its model or effort.");
            var profile = options.Settings.Read().Settings.ModelProfiles.FirstOrDefault(p => p.Id == profileId) ?? throw new InvalidOperationException("Select an existing model profile.");
            if (effort != null && effort != "off" && !profile.SupportedReasoningEfforts.Contains(effort)) throw new InvalidOperationException("Select an effort supported by this model profile.");

            // The choice belongs to this chat only.
            chat.Session.ModelProfileId = profile.Id;
            if (effort != null)
            {
                chat.Session.ReasoningEfforts ??= new Dictionary<string, string>();
                chat.Session.ReasoningEfforts[profile.Id] = effort;
            }

            await PersistAsync(chat);
            await SendStateAsync();
        }

        /// <summary>Stores or removes (blank value) the API key of a profile, bound to the profile's current endpoint.</summary>
        private async Task SetApiKeyAsync(string? profileId, string? value)
        {
            AssertIdle();
            var settings = options.Settings.Read().Settings;
            var profile = profileId == null ? Profiles.Selected(settings, selected) : settings.ModelProfiles.FirstOrDefault(p => p.Id == profileId);
            if (profile == null) throw new InvalidOperationException("Model profile no longer exists.");
            options.Credentials.Set(Profiles.SecretKey(profile), value);
            await SendStateAsync();
            Notice(string.IsNullOrWhiteSpace(value) ? "API key removed." : "API key saved securely.");
        }

        /// <summary>Returns the credential name of the reviewer key, bound to the reviewer endpoint.</summary>
        public static string ReviewerSecretKey(string endpointUrl) => Profiles.SecretKey("aigent.reviewer.", "reviewer", endpointUrl);

        private bool AnyRunning() => chats.Values.Any(chat => chat.Controller != null);

        private void AssertIdle()
        {
            if (AnyRunning()) throw new InvalidOperationException("Stop all running chats before changing settings or credentials.");
        }

        // ----- Persistence and UI state -----

        /// <summary>Saves a chat with a fresh update time. Reports a save failure once per distinct error, then rethrows.</summary>
        private async Task PersistAsync(ChatRuntime chat)
        {
            chat.Session.UpdatedAt = Turn.Iso(DateTimeOffset.UtcNow);
            try
            {
                await store.SaveAsync(chat.Session);
                chat.LastSaveError = null;
            }
            catch (Exception error)
            {
                var text = $"Could not save chat: {Errors.Text(error)}";
                if (text != chat.LastSaveError) Notice(text, true, chat.Session.Id);
                chat.LastSaveError = text;
                throw;
            }
        }

        /// <summary>Sends the selected chat, settings, and credential presence (never values) to the UI.</summary>
        private Task SendStateAsync()
        {
            if (selected == null || !chats.TryGetValue(selected.Id, out var chat)) return Task.CompletedTask;
            var snapshot = options.Settings.Read();
            var settings = snapshot.Settings;
            var effective = Profiles.ForChat(settings, chat.Session);

            // Credential presence per profile; a damaged credential file reads as "no key".
            var profileKeys = new JsonObject();
            foreach (var profile in settings.ModelProfiles) profileKeys[profile.Id] = HasCredential(() => Profiles.SecretKey(profile));

            // The UI gets the chat without wire items, which can hold opaque provider data.
            var session = (JsonObject)Json.ToNode(chat.Session)!;
            foreach (var turn in session["turns"]!.AsArray()) ((JsonObject)turn!).Remove("context");
            session["usage"] = Json.ToNode(chat.Session.TotalUsage());

            Post(new JsonObject
            {
                ["type"] = "state",
                ["session"] = session,
                ["sessions"] = Summaries(),
                ["settings"] = settings.ToJson(),
                ["settingsProblems"] = Json.StringArray(snapshot.Problems),
                ["settingsPath"] = options.Settings.Path,
                ["permissionDiagnostics"] = SettingsRules.Authorization(settings).Error,
                ["activeProfileId"] = effective.Profile.Id,
                ["activeEffort"] = effective.ReasoningEffort,
                ["profileKeys"] = profileKeys,
                ["apiKeySet"] = profileKeys[effective.Profile.Id]?.GetValue<bool>() ?? false,
                ["reviewerApiKeySet"] = HasCredential(() => ReviewerSecretKey(SettingsRules.Reviewer(settings).EndpointUrl)),
                ["version"] = options.Version,
                ["workspace"] = env.WorkspaceRoot,
                ["fileTools"] = authorization.Sources.ContainsKey(FileToolRegistry.SourceKey),
                ["bashStatus"] = authorization.Sources.ContainsKey(Bash.SourceKey) || bash.Source == null ? bash.Status : "Unavailable: tools are disabled.",
                ["fileChanges"] = FileChangesState(chat),
                ["toolCatalog"] = Json.ToNode(ToolCatalog()),
                ["mcpAvailable"] = McpSources().Count > 0,
                ["serverStatus"] = StringMap(chat.ServerStatus),
                ["discovering"] = chat.Discovery != null,
                ["mcpSecrets"] = Json.StringArray(McpSecretNames()),
                ["approvalCards"] = new JsonArray(approvals.Cards.Select(card => (JsonNode)card.ToJson()).ToArray()),
                ["permissionMode"] = approvals.Mode(chat.Session.Id, defaultPermissionMode),
                ["running"] = chat.Controller != null,
                ["anyRunning"] = AnyRunning(),
            });
            return Task.CompletedTask;
        }

        /// <summary>The names of the stored MCP secrets (never their values); a damaged credential file lists none.</summary>
        private List<string> McpSecretNames()
        {
            try { return options.Credentials.Names(McpSecretPrefix).Select(name => name.Substring(McpSecretPrefix.Length)).ToList(); }
            catch (Exception) { return new List<string>(); }
        }

        private bool HasCredential(Func<string> name)
        {
            try { return options.Credentials.Has(name()); }
            catch (Exception) { return false; }
        }

        private void Notice(string text, bool error = false, string? sessionId = null) =>
            Post(new JsonObject { ["type"] = "notice", ["text"] = text, ["error"] = error, ["sessionId"] = sessionId });

        private void Post(JsonObject message) => env.Post(message);
    }
}
