using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>Approval modes of a chat.</summary>
    public static class PermissionModes
    {
        public const string Normal = "normal";
        public const string Auto = "auto";
        public const string Always = "always";

        public static bool IsValid(string? mode) => mode == Normal || mode == Auto || mode == Always;
    }

    /// <summary>
    /// Where a tool comes from. <see cref="Kind"/> is <c>builtin</c> (with <see cref="Id"/> such as <c>files</c>)
    /// or <c>mcp</c>. <see cref="Context"/> describes the execution context shown on approval cards.
    /// </summary>
    public sealed class ToolSource
    {
        public string Kind { get; set; } = "builtin";
        public string Id { get; set; } = "";
        public JsonObject? Context { get; set; }

        /// <summary>The key of this source in <see cref="AuthorizationState.Sources"/>.</summary>
        public static string Key(ToolSource? source, string serverId) => source?.Kind == "builtin" ? $"@builtin:{source.Id}" : serverId;
    }

    /// <summary>
    /// One tool call to authorize. The arguments must be the snapshot that will be dispatched, so the decision and
    /// the call see identical data. The fingerprints bind grants to the source configuration and the tool schema.
    /// <see cref="Description"/> and <see cref="InputSchema"/> describe the tool to the Auto reviewer.
    /// </summary>
    public sealed class ToolRequest
    {
        public ToolSource? Source { get; set; }
        public string ServerId { get; set; } = "";
        public string ToolName { get; set; } = "";
        public string ServerFingerprint { get; set; } = "";
        public string SchemaFingerprint { get; set; } = "";
        public JsonObject Arguments { get; set; } = new JsonObject();
        public string Description { get; set; } = "";
        public JsonObject? InputSchema { get; set; }
    }

    /// <summary>
    /// The current authorization inputs. <see cref="Sources"/> maps each available tool source (see
    /// <see cref="ToolSource.Key"/>) to its configuration fingerprint; a missing or different fingerprint cancels
    /// calls from that source. <see cref="Revision"/> identifies the policy.
    /// </summary>
    public sealed class AuthorizationState
    {
        public string Revision { get; set; } = "";
        public string Workspace { get; set; } = "";
        public PermissionEngine Engine { get; set; } = new PermissionEngine(JsonValue.Create("ask"));
        public Dictionary<string, string> Sources { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>
    /// A pending decision shown to the user. <see cref="Kind"/> is <c>tool</c> (Allow once, Allow for this chat,
    /// Reject), <c>repeat</c> (Continue once, Stop turn), or <c>server</c> (accept MCP server startup with
    /// <c>once</c>, or Reject); a server card's <see cref="Arguments"/> describe the server. <see cref="Review"/> holds the Auto reviewer's result
    /// (<c>{assessment: {risk, explanation}}</c>) or why it is unavailable (<c>{error}</c>).
    /// </summary>
    public sealed class ApprovalCard
    {
        public string Id { get; set; } = "";
        public string ChatId { get; set; } = "";
        public string TurnId { get; set; } = "";
        public string Kind { get; set; } = "tool";
        public string ServerId { get; set; } = "";
        public string? ToolName { get; set; }
        public JsonObject Arguments { get; set; } = new JsonObject();
        public List<RuleTrace>? Trace { get; set; }
        public JsonObject? Review { get; set; }
        public ToolSource? Source { get; set; }
        public string Scope { get; set; } = "";
        public long CreatedAt { get; set; }

        /// <summary>Returns the card for the UI, adding a copy of the arguments with likely secrets redacted.</summary>
        public JsonObject ToJson()
        {
            var json = (JsonObject)Json.ToNode(this)!;
            json["redactedArguments"] = Approvals.Redact(Arguments);
            return json;
        }
    }

    /// <summary>A decision to run a call. <see cref="Check"/> must be called again just before dispatch.</summary>
    public interface IAuthorization
    {
        /// <summary>Throws <see cref="PermissionException"/> or <see cref="OperationCanceledException"/> when the decision no longer holds.</summary>
        void Check();
    }

    /// <summary>Authorizes the tool calls of one turn.</summary>
    public interface IToolAuthorizer
    {
        /// <summary>
        /// Decides a call, waiting for the user when needed. Throws <see cref="PermissionException"/> for denied,
        /// rejected, or cancelled outcomes and <see cref="OperationCanceledException"/> when the token is cancelled.
        /// </summary>
        Task<IAuthorization> AuthorizeAsync(ToolRequest request, CancellationToken cancellation, CallObserver? observer = null);
    }

    /// <summary>Approval helpers shared by the manager and the UI messages.</summary>
    public static class Approvals
    {
        /// <summary>Built-in file tools that only inspect the confined workspace.</summary>
        public static readonly HashSet<string> ReadOnlyFileTools = new HashSet<string> { "read", "grep", "find", "ls" };

        private static readonly Regex SecretKey = new Regex("password|secret|token|authorization|api[-_]?key|cookie|private[-_]?key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Returns a copy with the values of likely secret keys (password, token, ...) replaced by <c>[redacted]</c>, at any depth.</summary>
        public static JsonNode? Redact(JsonNode? value)
        {
            if (value is JsonArray array) return new JsonArray(array.Select(Redact).ToArray());
            if (value is not JsonObject obj) return value?.DeepClone();

            var copy = new JsonObject();
            foreach (var pair in obj) copy[pair.Key] = SecretKey.IsMatch(pair.Key) ? "[redacted]" : Redact(pair.Value);
            return copy;
        }

        /// <summary>
        /// Returns true when a request may skip the prompt as read-only use: a confined built-in file tool that only
        /// reads, where the only <c>ask</c> comes from a bare policy or the <c>*</c> selector. A specific selector
        /// that asks still prompts, so users can opt individual read-only tools back into approval.
        /// </summary>
        public static bool ReadOnlyByDefault(ToolRequest request, Evaluation evaluation)
        {
            if (request.Source?.Kind != "builtin" || request.Source.Id != "files" || !ReadOnlyFileTools.Contains(request.ToolName)) return false;
            return evaluation.Action == "ask" && evaluation.Trace.All(entry => entry.Action != "ask" || entry.Selector == null || entry.Selector == "*");
        }
    }

    /// <summary>
    /// Owns approval state for the IDE session: pending cards, exact per-chat grants, per-chat modes, running Auto
    /// reviews, the repeat guard, and the accepted MCP server configurations. Only the accepted configurations are
    /// saved (through <c>saveAccepted</c>), so a reload starts with no grants. Thread-safe. <c>publish</c> is called
    /// with all pending cards whenever they change (under the manager's lock, so it must not block); <c>stopTurn</c>
    /// is called when the user stops a turn from a repeat card.
    /// </summary>
    public sealed class ApprovalManager : IDisposable
    {
        private readonly object gate = new object();
        private readonly Func<AuthorizationState> state;
        private readonly Action<IReadOnlyList<ApprovalCard>> publish;
        private readonly Action<string, string> stopTurn;
        private readonly List<Pending> pending = new List<Pending>();
        private readonly Dictionary<string, Grant> grants = new Dictionary<string, Grant>();
        private readonly Dictionary<string, string> modes = new Dictionary<string, string>();
        private readonly Dictionary<string, RepeatGuard> repeats = new Dictionary<string, RepeatGuard>();
        private readonly Dictionary<string, int> chatEpochs = new Dictionary<string, int>();
        private readonly List<ActiveReview> reviews = new List<ActiveReview>();
        private readonly HashSet<string> accepted = new HashSet<string>();
        private readonly Action<IReadOnlyList<string>> saveAccepted;
        private int epoch;

        private sealed class Pending
        {
            public ApprovalCard Card = new ApprovalCard();
            public TaskCompletionSource<string> Reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>An exact grant: the same request in the same chat, workspace, and policy revision.</summary>
        public sealed class Grant
        {
            public string ChatId { get; set; } = "";
            public string ServerId { get; set; } = "";
            public string ToolName { get; set; } = "";
            public JsonObject Arguments { get; set; } = new JsonObject();
        }

        private sealed class RepeatGuard
        {
            public string Key = "";
            public int Count;
        }

        /// <summary>
        /// A running Auto review. Cancelling it with a <see cref="Reason"/> ends the call; cancelling it without one
        /// (a change) makes the call evaluate again. The token source is not disposed, because it holds no timer.
        /// </summary>
        private sealed class ActiveReview
        {
            public string ChatId = "";
            public readonly CancellationTokenSource Cancel = new CancellationTokenSource();
            public PermissionException? Reason;
        }

        /// <summary>
        /// Creates the manager. <paramref name="accepted"/> holds the MCP server fingerprints accepted earlier;
        /// <paramref name="saveAccepted"/> stores the full set whenever it grows (called under the lock).
        /// </summary>
        public ApprovalManager(Func<AuthorizationState> state, Action<IReadOnlyList<ApprovalCard>> publish, Action<string, string> stopTurn,
            IEnumerable<string>? accepted = null, Action<IReadOnlyList<string>>? saveAccepted = null)
        {
            this.state = state;
            this.publish = publish;
            this.stopTurn = stopTurn;
            this.saveAccepted = saveAccepted ?? (_ => { });
            foreach (var fingerprint in accepted ?? new string[0]) this.accepted.Add(fingerprint);
        }

        /// <summary>
        /// Accepts MCP server configurations without a card, for configurations the user entered in the settings
        /// page. <paramref name="fingerprints"/> come from <see cref="McpServers.Fingerprint"/>.
        /// </summary>
        public void AcceptServers(IEnumerable<string> fingerprints)
        {
            lock (gate)
            {
                var added = false;
                foreach (var fingerprint in fingerprints) added |= accepted.Add(fingerprint);
                if (added) saveAccepted(accepted.ToList());
            }
        }

        private bool IsAccepted(string fingerprint)
        {
            lock (gate) return accepted.Contains(fingerprint);
        }

        /// <summary>All pending cards, oldest first.</summary>
        public IReadOnlyList<ApprovalCard> Cards
        {
            get { lock (gate) return pending.Select(item => item.Card).ToList(); }
        }

        /// <summary>Returns a chat's mode, or the default when the chat has none.</summary>
        public string Mode(string chatId, string defaultMode)
        {
            lock (gate) return modes.TryGetValue(chatId, out var mode) ? mode : defaultMode;
        }

        /// <summary>Changes a chat's mode and re-evaluates its pending decisions. Other chats are not affected.</summary>
        public void SetMode(string chatId, string mode)
        {
            if (!PermissionModes.IsValid(mode)) throw new ArgumentException("Invalid permission mode.");
            lock (gate)
            {
                modes[chatId] = mode;
                InvalidateChat(chatId);
            }
        }

        /// <summary>
        /// Invalidates every earlier decision after a policy, workspace, or configuration change: pending cards are
        /// re-evaluated and authorizations not yet dispatched fail their check. Grants are cleared unless asked not to.
        /// </summary>
        public void Invalidate(bool clearGrants = true)
        {
            lock (gate)
            {
                epoch++;
                CancelReviews(_ => true, null);
                if (clearGrants) grants.Clear();
                foreach (var item in pending.ToList()) Finish(item, "changed");
            }
        }

        /// <summary>Removes a chat's grants and re-evaluates its pending decisions.</summary>
        public void Revoke(string chatId)
        {
            lock (gate)
            {
                foreach (var key in grants.Where(pair => pair.Value.ChatId == chatId).Select(pair => pair.Key).ToList()) grants.Remove(key);
                InvalidateChat(chatId);
            }
        }

        /// <summary>Cancels a chat's pending decisions and forgets its grants, mode, and repeat guards.</summary>
        public void CloseChat(string chatId)
        {
            lock (gate)
            {
                // Cancel first: a generic invalidation would wake the waits to ask again.
                foreach (var item in pending.Where(item => item.Card.ChatId == chatId).ToList()) Finish(item, "cancelled");
                CancelReviews(review => review.ChatId == chatId, new PermissionException("permission_cancelled", "Chat was closed."));
                Revoke(chatId);
                modes.Remove(chatId);
                foreach (var key in repeats.Keys.Where(key => key.StartsWith(chatId + "\0", StringComparison.Ordinal)).ToList()) repeats.Remove(key);
            }
        }

        /// <summary>Returns a chat's exact grants.</summary>
        public IReadOnlyList<Grant> ListGrants(string chatId)
        {
            lock (gate) return grants.Values.Where(grant => grant.ChatId == chatId).ToList();
        }

        /// <summary>Cancels every pending decision and forgets all grants and modes.</summary>
        public void Dispose()
        {
            lock (gate)
            {
                CancelReviews(_ => true, new PermissionException("permission_cancelled", "Approval service was stopped."));
                foreach (var item in pending.ToList()) Finish(item, "cancelled");
                grants.Clear();
                modes.Clear();
            }
        }

        /// <summary>
        /// Answers a card from the UI. Returns false (and changes nothing) for an unknown or finished card, a card of
        /// another chat, or a decision the card does not offer.
        /// </summary>
        public bool Reply(string chatId, string? id, string? decision)
        {
            lock (gate)
            {
                var item = pending.FirstOrDefault(p => p.Card.Id == id);
                if (item == null || item.Card.ChatId != chatId) return false;
                var valid = item.Card.Kind == "tool" ? new[] { "once", "chat", "reject" }
                    : item.Card.Kind == "server" ? new[] { "once", "reject" } : new[] { "continue", "stop" };
                if (decision == null || !valid.Contains(decision)) return false;
                Finish(item, decision);
                return true;
            }
        }

        /// <summary>
        /// Returns the authorizer for one turn. A new turn resets the repeat guard; grants from earlier turns of
        /// the chat stay valid. <paramref name="defaultMode"/> supplies the user's default mode. In Auto mode,
        /// <paramref name="reviewer"/> assesses calls that would otherwise ask; without one, Auto asks the user.
        /// <paramref name="promptRisk"/> names the lowest risk that is handed to the user: <c>medium</c> (the default)
        /// approves only low risk, and <c>high</c> also approves medium risk.
        /// </summary>
        public IServerAuthorizer ForTurn(string chatId, string turnId, Func<string> defaultMode, ToolReviewer? reviewer = null, Func<string>? promptRisk = null)
        {
            var scope = $"{chatId}\0{turnId}";
            lock (gate) repeats[scope] = new RepeatGuard();
            return new TurnAuthorizer(this, chatId, turnId, scope, state().Workspace, defaultMode, reviewer, promptRisk);
        }

        // Called under the lock.
        private void InvalidateChat(string chatId)
        {
            chatEpochs[chatId] = (chatEpochs.TryGetValue(chatId, out var value) ? value : 0) + 1;
            CancelReviews(review => review.ChatId == chatId, null);
            foreach (var item in pending.Where(item => item.Card.ChatId == chatId).ToList()) Finish(item, "changed");
        }

        // Called under the lock. A reason ends the reviewed call; without one the call evaluates again.
        private void CancelReviews(Func<ActiveReview, bool> which, PermissionException? reason)
        {
            foreach (var review in reviews.Where(which).ToList())
            {
                review.Reason ??= reason;
                review.Cancel.Cancel();
            }
        }

        private string Revision(string chatId)
        {
            lock (gate) return $"{epoch}:{(chatEpochs.TryGetValue(chatId, out var value) ? value : 0)}";
        }

        // Called under the lock. Removing the card first makes every later reply to it fail.
        private void Finish(Pending item, string reply)
        {
            if (!pending.Remove(item)) return;
            publish(pending.Select(p => p.Card).ToList());
            item.Reply.TrySetResult(reply);
        }

        /// <summary>Shows a card and waits for its reply: a decision, <c>changed</c>, or <c>cancelled</c> (token cancelled).</summary>
        private async Task<string> WaitAsync(ApprovalCard card, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            card.Id = Part.NewId();
            card.CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var item = new Pending { Card = card };
            lock (gate)
            {
                pending.Add(item);
                publish(pending.Select(p => p.Card).ToList());
            }

            using (cancellation.Register(() => { lock (gate) Finish(item, "cancelled"); }))
            {
                return await item.Reply.Task;
            }
        }

        /// <summary>The authorizer of one turn; see <see cref="ForTurn"/>.</summary>
        private sealed class TurnAuthorizer : IServerAuthorizer
        {
            private static readonly string[] FileTools = { "read", "edit", "write", "grep", "find", "ls" };
            private readonly ApprovalManager owner;
            private readonly string chatId, turnId, scope, initialWorkspace;
            private readonly Func<string> defaultMode;
            private readonly ToolReviewer? reviewer;
            private readonly Func<string>? promptRisk;

            public TurnAuthorizer(ApprovalManager owner, string chatId, string turnId, string scope, string workspace, Func<string> defaultMode, ToolReviewer? reviewer, Func<string>? promptRisk)
            {
                this.owner = owner;
                this.chatId = chatId;
                this.turnId = turnId;
                this.scope = scope;
                initialWorkspace = workspace;
                this.defaultMode = defaultMode;
                this.reviewer = reviewer;
                this.promptRisk = promptRisk;
            }

            /// <summary>Returns the current state, or throws when the workspace or the call's source configuration changed.</summary>
            private AuthorizationState Verify(ToolRequest request) => Verify(request.Source, request.ServerId, request.ServerFingerprint);

            private AuthorizationState Verify(ToolSource? source, string serverId, string serverFingerprint)
            {
                var current = owner.state();
                if (source?.Kind == "builtin" && serverId != "@builtin") throw new PermissionException("permission_denied", "Unknown built-in source.");
                if (current.Workspace != initialWorkspace || !current.Sources.TryGetValue(ToolSource.Key(source, serverId), out var fingerprint) || fingerprint != serverFingerprint)
                {
                    throw new PermissionException("permission_cancelled", "Workspace or tool source configuration changed. Start a new turn.");
                }

                return current;
            }

            public void CheckServer(string serverId, string fingerprint)
            {
                Verify(null, serverId, fingerprint);
                if (!owner.IsAccepted(fingerprint)) throw new PermissionException("permission_denied", "Server configuration has not been accepted.");
            }

            public async Task AcceptServerAsync(string serverId, string fingerprint, JsonObject display, CancellationToken cancellation)
            {
                // A server whose tools are all denied is never started.
                var current = Verify(null, serverId, fingerprint);
                if (current.Engine.DeniesAllTools(serverId))
                {
                    throw new PermissionException("permission_denied", "All tools on this server are denied; startup skipped. Disable the server to prohibit startup independently of tool policy.");
                }

                // A new or changed configuration needs the user's acceptance, which is remembered for the workspace.
                if (!owner.IsAccepted(fingerprint))
                {
                    var epoch = owner.Revision(chatId);
                    var answer = await owner.WaitAsync(new ApprovalCard
                    {
                        ChatId = chatId, TurnId = turnId, Kind = "server", ServerId = serverId, Arguments = Json.CloneObject(display),
                        Scope = "Accept this server configuration for this workspace. Server startup can execute code or send credentials.",
                    }, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    Verify(null, serverId, fingerprint);
                    if (epoch != owner.Revision(chatId) || answer == "changed" || answer == "cancelled") throw new PermissionException("permission_cancelled", "Server acceptance was invalidated. Start a new turn.");
                    if (answer != "once") throw new PermissionException("permission_rejected", "Server startup was rejected.");
                    owner.AcceptServers(new[] { fingerprint });
                }

                CheckServer(serverId, fingerprint);
            }

            public async Task<IAuthorization> AuthorizeAsync(ToolRequest request, CancellationToken cancellation, CallObserver? observer = null)
            {
                if (request.Source?.Kind == "builtin" && (request.Source.Id == "files" ? !FileTools.Contains(request.ToolName) : request.Source.Id == "bash" && request.ToolName != "bash"))
                {
                    throw new PermissionException("permission_denied", "Unknown built-in tool.");
                }

                var initial = Verify(request);
                if (request.Source?.Kind != "builtin" && !owner.IsAccepted(request.ServerFingerprint)) throw new PermissionException("permission_denied", "Server configuration has not been accepted.");

                // Repeat guard: before a third identical consecutive call, ask whether to continue. Nothing bypasses it.
                var key = Json.RequestHash(new JsonObject { ["server"] = request.ServerId, ["tool"] = request.ToolName, ["arguments"] = request.Arguments.DeepClone() });
                RepeatGuard repeat;
                lock (owner.gate)
                {
                    repeat = owner.repeats.TryGetValue(scope, out var existing) ? existing : owner.repeats[scope] = new RepeatGuard();
                    repeat.Count = repeat.Key == key ? repeat.Count + 1 : 1;
                    repeat.Key = key;
                }

                while (repeat.Count >= 3)
                {
                    Verify(request);
                    observer?.Waiting?.Invoke(true);
                    var answer = await owner.WaitAsync(Card("repeat", request, "Three consecutive identical attempts. Continue once only satisfies the repeat guard."), cancellation);
                    observer?.Waiting?.Invoke(false);
                    if (answer == "changed") continue;
                    if (answer != "continue")
                    {
                        owner.stopTurn(chatId, turnId);
                        throw new PermissionException("permission_cancelled", "Repeated tool calls stopped.");
                    }

                    lock (owner.gate) repeat.Count = 0;
                }

                // Evaluate until a decision holds. Changes while waiting re-run the evaluation with a fresh card.
                while (true)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var current = Verify(request);
                    var evaluation = current.Engine.Evaluate(request.ServerId, request.ToolName, request.Arguments);
                    if (evaluation.Action == "deny")
                    {
                        observer?.Decision?.Invoke(new PartPermission { Method = "deny", Trace = evaluation.Trace });
                        throw new PermissionException("permission_denied", "The effective permission policy denies this request.");
                    }

                    // Policy, read-only use, an exact grant, or ALWAYS may decide without asking.
                    var epoch = owner.Revision(chatId);
                    var grantKey = GrantKey(request, initial.Workspace, current.Revision);
                    var mode = owner.Mode(chatId, defaultMode());
                    bool granted;
                    lock (owner.gate) granted = owner.grants.ContainsKey(grantKey);
                    var method = evaluation.Action == "allow" ? "policy"
                        : Approvals.ReadOnlyByDefault(request, evaluation) ? "read-only"
                        : granted ? "chat"
                        : mode == PermissionModes.Always ? "always" : "";

                    // Auto mode asks the reviewer first; low risk, and medium risk if the user allows it, approves the call.
                    JsonObject? review = null;
                    if (method.Length == 0 && mode == PermissionModes.Auto)
                    {
                        review = await ReviewAsync(request, cancellation, observer);
                        var afterReview = Verify(request);
                        if (epoch != owner.Revision(chatId) || current.Revision != afterReview.Revision) continue;
                        observer?.Decision?.Invoke(new PartPermission { Method = "review", Trace = evaluation.Trace, Review = review });
                        var risk = Json.Str(review["assessment"] as JsonObject, "risk");
                        if (risk == "low" || (risk == "med" && promptRisk?.Invoke() == "high")) method = "auto";
                    }

                    // Ask the user, showing the reviewer's result when there is one.
                    if (method.Length == 0)
                    {
                        var card = Card("tool", request, "Same source/tool, execution context, and exact canonical JSON arguments for this chat; no path or command patterns.");
                        card.Trace = evaluation.Trace;
                        card.Review = (JsonObject?)Json.Clone(review);

                        observer?.Waiting?.Invoke(true);
                        var answer = await owner.WaitAsync(card, cancellation);
                        observer?.Waiting?.Invoke(false);
                        cancellation.ThrowIfCancellationRequested();
                        var after = Verify(request);
                        if (answer == "cancelled") throw new PermissionException("permission_cancelled", "Approval was cancelled.");
                        if (epoch != owner.Revision(chatId) || current.Revision != after.Revision || answer == "changed") continue;
                        if (answer == "reject")
                        {
                            observer?.Decision?.Invoke(new PartPermission { Method = "reject", Trace = evaluation.Trace, Review = review });
                            throw new PermissionException("permission_rejected", "The user rejected this request.");
                        }

                        method = answer;
                        if (answer == "chat")
                        {
                            lock (owner.gate) owner.grants[grantKey] = new Grant { ChatId = chatId, ServerId = request.ServerId, ToolName = request.ToolName, Arguments = (JsonObject)request.Arguments.DeepClone() };
                        }
                    }

                    observer?.Decision?.Invoke(new PartPermission { Method = method, Trace = evaluation.Trace, Review = review });
                    return new Authorization(() => CheckDispatch(request, cancellation, epoch, current.Revision));
                }
            }

            /// <summary>
            /// Runs the Auto reviewer for a call and returns <c>{assessment}</c> or, for any failure, <c>{error}</c>.
            /// The call shows as awaiting approval meanwhile. A reviewer that ignores cancellation cannot delay the
            /// turn: cancellation ends the wait at once. Throws when the turn is cancelled or the chat closed.
            /// </summary>
            private async Task<JsonObject> ReviewAsync(ToolRequest request, CancellationToken cancellation, CallObserver? observer)
            {
                observer?.Waiting?.Invoke(true);
                observer?.Reviewing?.Invoke(new StreamProgress());
                var active = new ActiveReview { ChatId = chatId };
                lock (owner.gate) owner.reviews.Add(active);

                JsonObject review;
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, active.Cancel.Token))
                {
                    try
                    {
                        if (reviewer == null) throw new InvalidOperationException("Configure a reviewer model in Settings to use Auto approval.");
                        var assessment = await WhenCancelled(reviewer(request, linked.Token, progress =>
                        {
                            if (!linked.IsCancellationRequested) observer?.Reviewing?.Invoke(progress);
                        }), linked.Token);

                        // Check the result again: a reviewer may return anything.
                        review = new JsonObject { ["assessment"] = Json.ToNode(Reviewer.ParseAssessment(Json.ToNode(assessment))) };
                    }
                    catch (Exception error)
                    {
                        review = new JsonObject { ["error"] = Errors.Text(error) };
                    }
                    finally
                    {
                        lock (owner.gate) owner.reviews.Remove(active);
                        observer?.Reviewing?.Invoke(null);
                        observer?.Waiting?.Invoke(false);
                    }
                }

                cancellation.ThrowIfCancellationRequested();
                if (active.Reason != null) throw active.Reason;
                return review;
            }

            /// <summary>Awaits a task, but throws <see cref="OperationCanceledException"/> as soon as the token is cancelled.</summary>
            private static async Task<T> WhenCancelled<T>(Task<T> task, CancellationToken cancellation)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellation.Register(() => cancelled.TrySetResult(true)))
                {
                    if (await Task.WhenAny(task, cancelled.Task) == task) return await task;
                }

                // Observe the abandoned task's failure so it is not reported as unobserved.
                _ = task.ContinueWith(abandoned => _ = abandoned.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new OperationCanceledException(cancellation);
            }

            /// <summary>Confirms just before dispatch that nothing invalidated the decision.</summary>
            private void CheckDispatch(ToolRequest request, CancellationToken cancellation, string epoch, string revision)
            {
                cancellation.ThrowIfCancellationRequested();
                var latest = Verify(request);
                if (latest.Engine.Evaluate(request.ServerId, request.ToolName, request.Arguments).Action == "deny") throw new PermissionException("permission_denied", "Policy now denies this request.");
                if (epoch != owner.Revision(chatId) || revision != latest.Revision) throw new PermissionException("permission_cancelled", "Authorization changed before dispatch. Request a new decision.");
            }

            private ApprovalCard Card(string kind, ToolRequest request, string scope) => new ApprovalCard
            {
                ChatId = chatId, TurnId = turnId, Kind = kind, ServerId = request.ServerId, ToolName = request.ToolName,
                Arguments = (JsonObject)request.Arguments.DeepClone(), Source = request.Source, Scope = scope,
            };

            /// <summary>Hashes everything a grant is bound to: chat, workspace, policy revision, source, tool, schema, and canonical arguments.</summary>
            private string GrantKey(ToolRequest request, string workspace, string revision) => Json.RequestHash(new JsonObject
            {
                ["chatId"] = chatId, ["workspace"] = workspace, ["revision"] = revision, ["source"] = Json.ToNode(request.Source),
                ["serverId"] = request.ServerId, ["toolName"] = request.ToolName, ["serverFingerprint"] = request.ServerFingerprint,
                ["schemaFingerprint"] = request.SchemaFingerprint, ["arguments"] = request.Arguments.DeepClone(),
            });
        }

        private sealed class Authorization : IAuthorization
        {
            private readonly Action check;
            public Authorization(Action check) { this.check = check; }
            public void Check() => check();
        }
    }
}
