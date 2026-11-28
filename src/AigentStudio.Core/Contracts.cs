using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>An image attached to a user message or returned by a tool, stored as a data URL.</summary>
    public sealed class ImageInput
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string DataUrl { get; set; } = "";
    }

    /// <summary>
    /// Token counts reported by a provider. <see cref="Reasoning"/> is null when any contributing report did not
    /// include reasoning tokens, so an unknown count never looks like zero.
    /// </summary>
    public sealed class Usage
    {
        public long Input { get; set; }
        public long Output { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public long? Reasoning { get; set; }

        public long Cached { get; set; }
        public long Total { get; set; }

        /// <summary>Returns a usage with every count at zero, including reasoning.</summary>
        public static Usage Zero() => new Usage { Reasoning = 0 };

        /// <summary>Returns the sum of two usages; reasoning stays unknown if either side is unknown.</summary>
        public static Usage Add(Usage a, Usage b) => new Usage
        {
            Input = a.Input + b.Input,
            Output = a.Output + b.Output,
            Reasoning = a.Reasoning == null || b.Reasoning == null ? null : a.Reasoning + b.Reasoning,
            Cached = a.Cached + b.Cached,
            Total = a.Total + b.Total,
        };
    }

    /// <summary>Authorization details recorded on a tool part: how it was approved and the policy trace.</summary>
    public sealed class PartPermission
    {
        public string Method { get; set; } = "";
        public List<RuleTrace> Trace { get; set; } = new List<RuleTrace>();
        public JsonObject? Review { get; set; }
    }

    /// <summary>
    /// One displayed piece of an assistant reply. <see cref="Kind"/> is <c>text</c>, <c>error</c>,
    /// <c>reasoning</c>, or <c>tool</c>; fields that do not apply to a kind stay null. Times are Unix
    /// milliseconds. Tool <see cref="Status"/> values: queued, awaiting_approval, running, done, error,
    /// cancelled, denied, rejected.
    /// </summary>
    public sealed class Part
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "text";
        public string? Text { get; set; }
        public string? ReasoningSource { get; set; }
        public long? StartedAt { get; set; }
        public long? EndedAt { get; set; }
        public string? Name { get; set; }
        public string? Arguments { get; set; }
        public string? Result { get; set; }
        public List<ImageInput>? Images { get; set; }
        public string? Status { get; set; }
        public long? WaitingStartedAt { get; set; }
        public long? WaitingMs { get; set; }
        public PartPermission? Permission { get; set; }

        public static Part TextPart(string text) => new Part { Id = NewId(), Kind = "text", Text = text };
        public static Part Error(string text) => new Part { Id = NewId(), Kind = "error", Text = text };

        /// <summary>Returns a new random lowercase GUID string, the identifier format used throughout chat files.</summary>
        public static string NewId() => Guid.NewGuid().ToString();
    }

    /// <summary>
    /// What a running turn is waiting on, so the chat can show more than a generic indicator. <c>model</c> covers one
    /// model request, including tool calls being streamed; <c>review</c> covers one reviewer request. Null while tools
    /// run or the turn is idle. <see cref="RespondingAt"/> is set when the first output arrives.
    /// </summary>
    public sealed class TurnActivity
    {
        public string Kind { get; set; } = "model";
        public long StartedAt { get; set; }
        public long? RespondingAt { get; set; }
        public long OutputChars { get; set; }
        public string? ToolKey { get; set; }
        public string? ToolName { get; set; }
        public long ToolChars { get; set; }
    }

    /// <summary>Records the routing and effort used for a turn, without credentials.</summary>
    public sealed class TurnModelConfig
    {
        public string ProfileId { get; set; } = "";
        public string ProfileName { get; set; } = "";
        public string CredentialId { get; set; } = "";
        public string EndpointUrl { get; set; } = "";
        public string ApiMode { get; set; } = ApiModes.ChatCompletions;
        public string Model { get; set; } = "";
        public string ReasoningEffort { get; set; } = "off";
    }

    /// <summary>Describes a selectable tool without provider schemas or connection credentials.</summary>
    public sealed class ToolOption
    {
        public string Name { get; set; } = "";
        public string Label { get; set; } = "";
        public string Group { get; set; } = "";
        public string Description { get; set; } = "";
    }

    /// <summary>
    /// One user message and the assistant work it caused. <see cref="Context"/> holds the provider-neutral wire
    /// items (Responses API item shapes, with provider fields kept for replay); <see cref="Parts"/> is the display.
    /// <see cref="Status"/> is running, complete, stopped, or error. <see cref="EnabledTools"/> null means all tools.
    /// </summary>
    public sealed class Turn
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public List<ImageInput> Images { get; set; } = new List<ImageInput>();
        public string CreatedAt { get; set; } = "";
        public string? AssistantCreatedAt { get; set; }
        public List<string>? EnabledTools { get; set; }
        public List<ToolOption>? AvailableTools { get; set; }
        public TurnModelConfig? ModelConfig { get; set; }
        public List<Part> Parts { get; set; } = new List<Part>();
        public List<JsonObject> Context { get; set; } = new List<JsonObject>();
        public Usage Usage { get; set; } = Usage.Zero();
        public Usage? LastUsage { get; set; }
        public string Status { get; set; } = "running";
        public TurnActivity? Activity { get; set; }

        /// <summary>Creates a running turn for a new user message.</summary>
        public static Turn Create(string text, List<ImageInput>? images = null) => new Turn
        {
            Id = Part.NewId(),
            Text = text,
            Images = images ?? new List<ImageInput>(),
            CreatedAt = Iso(DateTimeOffset.UtcNow),
        };

        /// <summary>Formats a time as an ISO 8601 UTC string with milliseconds, like JavaScript's toISOString.</summary>
        public static string Iso(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>Formats Unix milliseconds as an ISO 8601 UTC string.</summary>
        public static string Iso(long unixMs) => Iso(DateTimeOffset.FromUnixTimeMilliseconds(unixMs));
    }

    /// <summary>A snapshot of the workspace instruction file, so a chat replays the same project guidance.</summary>
    public sealed class WorkspaceInstructions
    {
        public string Path { get; set; } = "";
        public string Text { get; set; } = "";
    }

    /// <summary>Identifies the chat and user message that a forked chat was created from.</summary>
    public sealed class ForkedFrom
    {
        public string SessionId { get; set; } = "";
        public string TurnId { get; set; } = "";
    }

    /// <summary>
    /// A persisted chat. <see cref="Workspace"/> is the workspace root the chat was started in (absent without a
    /// workspace). <see cref="ReasoningEfforts"/> maps profile IDs to the effort chosen for this chat.
    /// </summary>
    public sealed class Session
    {
        public int Version { get; set; } = 1;
        public string Id { get; set; } = "";
        public string Title { get; set; } = "New chat";
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public List<Turn> Turns { get; set; } = new List<Turn>();
        public ForkedFrom? ForkedFrom { get; set; }
        public WorkspaceInstructions? WorkspaceInstructions { get; set; }
        public string? Workspace { get; set; }
        public string? FileChangesWorkspace { get; set; }
        public string? ModelProfileId { get; set; }
        public Dictionary<string, string>? ReasoningEfforts { get; set; }

        /// <summary>Returns the sum of all turns' usage.</summary>
        public Usage TotalUsage() => Turns.Aggregate(Usage.Zero(), (usage, turn) => Usage.Add(usage, turn.Usage));
    }

    /// <summary>A function tool offered to the model: name, description, and JSON Schema parameters.</summary>
    public sealed class ToolDefinition
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public JsonObject Parameters { get; set; } = new JsonObject();
    }

    /// <summary>
    /// The result of one tool call. <see cref="Outcome"/> is set for local permission outcomes
    /// (permission_denied, permission_rejected, permission_cancelled). <see cref="Summary"/> is host-owned
    /// completion metadata kept in addition to the bounded output text.
    /// </summary>
    public sealed class ToolResult
    {
        public string Text { get; set; } = "";
        public List<ImageInput> Images { get; set; } = new List<ImageInput>();
        public bool IsError { get; set; }
        public string? Outcome { get; set; }
        public string? Summary { get; set; }
    }

    /// <summary>
    /// Callbacks a registry uses to report a call's progress to the agent loop: approval waits, dispatch,
    /// the authorization decision, and reviewer progress (null when the review ends). Callbacks change chat state, so
    /// registries must invoke them on the caller's context: no <c>ConfigureAwait(false)</c> on any await that a
    /// callback follows.
    /// </summary>
    public sealed class CallObserver
    {
        public Action<bool>? Waiting { get; set; }
        public Action? Dispatched { get; set; }
        public Action<PartPermission>? Decision { get; set; }
        public Action<StreamProgress?>? Reviewing { get; set; }
    }

    /// <summary>Streaming progress of a reply: when output began and how many characters arrived.</summary>
    public sealed class StreamProgress
    {
        public long? RespondingAt { get; set; }
        public long OutputChars { get; set; }
    }

    /// <summary>
    /// The tools available to one turn. <see cref="CallAsync"/> must honor cancellation and report expected
    /// failures as error results; it may throw <see cref="PermissionException"/> for local permission outcomes.
    /// </summary>
    public interface IToolRegistry
    {
        IReadOnlyList<ToolDefinition> Definitions { get; }
        IReadOnlyList<ToolOption> Catalog { get; }
        Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null);
    }

    /// <summary>A registry with no tools, for chats or turns where every tool is unavailable.</summary>
    public sealed class EmptyToolRegistry : IToolRegistry
    {
        public IReadOnlyList<ToolDefinition> Definitions { get; } = new ToolDefinition[0];
        public IReadOnlyList<ToolOption> Catalog { get; } = new ToolOption[0];
        public Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null) =>
            throw new InvalidOperationException($"Unknown tool: {name}");
    }

    /// <summary>A tool call that did not run because of a local permission outcome (denied, rejected, or cancelled).</summary>
    public sealed class PermissionException : Exception
    {
        public string Outcome { get; }
        public PermissionException(string outcome, string message) : base(message) { Outcome = outcome; }
    }

    /// <summary>
    /// A streamed fragment of model output. <see cref="Kind"/> is text, reasoning, or tool. Tool deltas carry
    /// partial call arguments and, once known, the tool name. <see cref="Done"/> marks the end of a reasoning stream.
    /// </summary>
    public sealed class ModelDelta
    {
        public string Kind { get; set; } = "text";
        public string Text { get; set; } = "";
        public string Key { get; set; } = "";
        public string? ReasoningSource { get; set; }
        public bool Done { get; set; }
        public string? Name { get; set; }
    }

    /// <summary>A completed model reply: wire items, usage, and a reason when the provider stopped early.</summary>
    public sealed class ModelReply
    {
        public List<JsonObject> Items { get; set; } = new List<JsonObject>();
        public Usage? Usage { get; set; }
        public string? Incomplete { get; set; }
    }

    /// <summary>
    /// Sends one model request. Implementations stream deltas through <paramref name="onDelta"/> on the calling
    /// context and throw on transport, protocol, or provider errors. The agent loop depends only on this interface,
    /// so another API format can be added without changing it.
    /// </summary>
    public interface IModelClient
    {
        Task<ModelReply> RespondAsync(IReadOnlyList<JsonObject> input, IReadOnlyList<ToolDefinition> tools,
            CancellationToken cancellation, Action<ModelDelta> onDelta);
    }

    /// <summary>The two supported provider API formats.</summary>
    public static class ApiModes
    {
        public const string Responses = "responses";
        public const string ChatCompletions = "chatCompletions";
    }

    /// <summary>Builds the provider-neutral wire items that make up model history.</summary>
    public static class Conversation
    {
        /// <summary>Builds a user message item with text and image content.</summary>
        public static JsonObject UserItem(string text, IEnumerable<ImageInput> images)
        {
            var content = new JsonArray();
            if (text.Length > 0) content.Add(new JsonObject { ["type"] = "input_text", ["text"] = text });
            foreach (var image in images) content.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = image.DataUrl, ["detail"] = "auto" });
            return new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = content };
        }

        /// <summary>
        /// Builds model history: the chat's saved workspace instructions first (as user context), then each turn's
        /// user message followed by its wire items. <paramref name="contextFor"/> can adapt each turn's items.
        /// </summary>
        public static List<JsonObject> Context(Session session, Func<Turn, IEnumerable<JsonObject>>? contextFor = null)
        {
            var items = new List<JsonObject>();
            var instructions = session.WorkspaceInstructions;
            if (instructions != null) items.Add(UserItem($"Workspace instructions ({instructions.Path}):\n\n{instructions.Text}", new ImageInput[0]));

            foreach (var turn in session.Turns)
            {
                items.Add(UserItem(turn.Text, turn.Images));
                items.AddRange(contextFor?.Invoke(turn) ?? turn.Context);
            }

            return items;
        }
    }
}
