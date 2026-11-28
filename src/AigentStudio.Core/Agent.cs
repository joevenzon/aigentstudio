using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>Formats exceptions for display.</summary>
    public static class Errors
    {
        /// <summary>
        /// Returns an exception's message. For connection failures the inner causes are appended, because the outer
        /// message ("An error occurred while sending the request.") does not say what went wrong.
        /// </summary>
        public static string Text(Exception error)
        {
            if (error is AggregateException aggregate && aggregate.InnerExceptions.Count == 1) error = aggregate.InnerExceptions[0];
            if (error is not HttpRequestException) return error.Message;

            var messages = new List<string>();
            for (Exception? current = error; current != null; current = current.InnerException)
            {
                if (!messages.Contains(current.Message)) messages.Add(current.Message);
            }

            return string.Join(" ", messages);
        }
    }

    /// <summary>
    /// Runs one turn of the agent loop: request a model reply, run the tool calls it asks for, and repeat until the
    /// model answers without tools, the iteration limit is reached, or the turn is cancelled. Every recorded tool call
    /// gets a paired output before it runs, so each checkpoint (and a crash at any point) leaves replayable history.
    /// </summary>
    public static class Agent
    {
        /// <summary>
        /// Runs the turn and never throws: failures and cancellation end the turn with an error part and status
        /// <c>error</c> or <c>stopped</c>. <paramref name="onChange"/> is called after every change; its argument is
        /// true when the change is a checkpoint worth saving and false for streaming progress. <paramref name="now"/>
        /// supplies Unix milliseconds (for tests).
        /// </summary>
        public static async Task RunAsync(Session session, Turn turn, IModelClient client, IToolRegistry registry, int maxIterations,
            CancellationToken cancellation, Action<bool> onChange, long maxToolResultChars = ToolResults.DefaultMaxChars, Func<long>? now = null)
        {
            now ??= () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try
            {
                for (var iteration = 0; iteration < maxIterations; iteration++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var reply = await RequestAsync(session, turn, client, registry, cancellation, onChange, now);
                    var calls = RecordReply(turn, reply, onChange);
                    if (reply.Incomplete != null)
                    {
                        foreach (var call in calls) { call.Part.Status = "cancelled"; call.Part.Result = "Not executed because the model response was incomplete."; }
                        throw new ApiException(reply.Incomplete);
                    }

                    foreach (var call in calls) await RunToolAsync(turn, call, registry, cancellation, onChange, maxToolResultChars, now);
                    cancellation.ThrowIfCancellationRequested();
                    if (calls.Count == 0)
                    {
                        turn.Status = "complete";
                        onChange(true);
                        return;
                    }
                }

                throw new InvalidOperationException($"Stopped after {maxIterations} model requests. Increase the iteration limit or send a follow-up to continue.");
            }
            catch (Exception error)
            {
                // End the turn, freezing any open reasoning timer.
                turn.Activity = null;
                turn.AssistantCreatedAt ??= Turn.Iso(now());
                foreach (var part in turn.Parts.Where(part => part.Kind == "reasoning" && part.StartedAt != null && part.EndedAt == null)) part.EndedAt = now();
                turn.Status = cancellation.IsCancellationRequested ? "stopped" : "error";
                turn.Parts.Add(Part.Error(cancellation.IsCancellationRequested ? "Generation stopped." : Errors.Text(error)));
                onChange(true);
            }
        }

        /// <summary>A tool call from a reply, with its display part and its reserved output item.</summary>
        private sealed class PendingCall
        {
            public JsonObject Item = new JsonObject();
            public Part Part = new Part();
            public JsonObject Output = new JsonObject();
        }

        /// <summary>
        /// Sends one model request and streams its output into live parts. When the reply completes, the live parts
        /// are replaced with parts built from the canonical reply items, keeping the live IDs and timings.
        /// </summary>
        private static async Task<ModelReply> RequestAsync(Session session, Turn turn, IModelClient client, IToolRegistry registry,
            CancellationToken cancellation, Action<bool> onChange, Func<long> now)
        {
            var requestStartedAt = now();
            var streamed = new List<KeyValuePair<string, Part>>();
            Part? Live(string key) => streamed.FirstOrDefault(pair => pair.Key == key).Value;

            // Ends live reasoning timers: all of them, or only those of one stream key.
            void FinishReasoning(string? key = null)
            {
                foreach (var pair in streamed)
                {
                    if (pair.Value.Kind == "reasoning" && pair.Value.EndedAt == null && (key == null || pair.Key.StartsWith($"reasoning:{key}:", StringComparison.Ordinal))) pair.Value.EndedAt = now();
                }
            }

            // Adapt older turns to this turn's route without changing their saved provider output.
            var input = turn.ModelConfig != null
                ? Conversation.Context(session, previous => Profiles.PortableContext(previous.Context, previous.ModelConfig, turn.ModelConfig))
                : Conversation.Context(session);

            // The request shows as waiting until the first output, then counts streamed characters.
            var activity = new TurnActivity { Kind = "model", StartedAt = requestStartedAt };
            turn.Activity = activity;
            onChange(false);

            var reply = await client.RespondAsync(input, registry.Definitions, cancellation, delta =>
            {
                // Tool call fragments only update progress; the completed reply records the call itself.
                if (delta.Kind == "tool")
                {
                    activity.RespondingAt ??= now();
                    if (activity.ToolKey != delta.Key) { activity.ToolKey = delta.Key; activity.ToolName = null; activity.ToolChars = 0; }
                    if (delta.Name != null) activity.ToolName = delta.Name;
                    activity.ToolChars += delta.Text.Length;
                    activity.OutputChars += delta.Text.Length;
                    onChange(false);
                    return;
                }

                if (delta.Done) { FinishReasoning(delta.Key); onChange(false); return; }
                if (delta.Text.Length == 0) return;

                // Text and reasoning stream into one live part per stream key.
                activity.RespondingAt ??= now();
                activity.OutputChars += delta.Text.Length;
                activity.ToolKey = activity.ToolName = null;
                turn.AssistantCreatedAt ??= Turn.Iso(now());
                var key = $"{delta.Kind}:{delta.Key}" + (delta.Kind == "reasoning" ? $":{delta.ReasoningSource ?? "raw"}" : "");
                var part = Live(key);
                if (delta.Kind == "text" || part == null) FinishReasoning();
                if (part == null)
                {
                    part = delta.Kind == "reasoning" ? new Part { Id = Part.NewId(), Kind = "reasoning", Text = "", StartedAt = now() } : new Part { Id = Part.NewId(), Kind = "text", Text = "" };
                    streamed.Add(new KeyValuePair<string, Part>(key, part));
                    turn.Parts.Add(part);
                }

                if (part.Kind == "reasoning") part.ReasoningSource = delta.ReasoningSource ?? "raw";
                part.Text += delta.Text;
                onChange(false);
            });

            FinishReasoning();
            turn.Activity = null;
            turn.AssistantCreatedAt ??= Turn.Iso(now());
            var requestEndedAt = now();

            // Replace live fragments with parts from the completed items, in model output order.
            var liveIds = new HashSet<string>(streamed.Select(pair => pair.Value.Id));
            turn.Parts.RemoveAll(part => liveIds.Contains(part.Id));
            var completed = new List<Part>();
            var consumed = new HashSet<string>();
            for (var index = 0; index < reply.Items.Count; index++)
            {
                var item = reply.Items[index];
                var itemId = Json.Str(item, "id");
                var type = Json.Str(item, "type");

                if (type == "message")
                {
                    var text = string.Concat((item["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(part => Json.Str(part, "text") ?? Json.Str(part, "refusal") ?? ""));
                    if (text.Length == 0) continue;
                    var id = Live($"text:{index}")?.Id ?? (itemId != null ? Live($"text:{itemId}")?.Id : null) ?? Live("text:text")?.Id ?? Part.NewId();
                    completed.Add(new Part { Id = id, Kind = "text", Text = text });
                }
                else if (type == "reasoning")
                {
                    completed.Add(CompletedReasoning(item, index, itemId, Live, consumed, requestStartedAt, requestEndedAt));
                }
            }

            // Some compatible servers stream plaintext reasoning but omit it from the completed output.
            var streamedOnly = streamed.Select(pair => pair.Value).Where(part => part.Kind == "reasoning" && !consumed.Contains(part.Id) && (part.Text ?? "").Trim().Length > 0);
            turn.Parts.AddRange(streamedOnly.ToList());
            turn.Parts.AddRange(completed);

            // Usage: the latest report and the running total for the turn.
            turn.LastUsage = reply.Usage;
            if (reply.Usage != null) turn.Usage = Usage.Add(turn.Usage, reply.Usage);
            return reply;
        }

        /// <summary>
        /// Builds the display part for a completed reasoning item. Readable text from the item wins; else the streamed
        /// text is kept. The live part with the same source keeps its ID and timing.
        /// </summary>
        private static Part CompletedReasoning(JsonObject item, int index, string? itemId, Func<string, Part?> live, HashSet<string> consumed, long startedAt, long endedAt)
        {
            var candidates = new List<Part>();
            foreach (var source in new[] { "summary", "raw" })
            {
                foreach (var key in new[] { $"reasoning:{index}:{source}", itemId != null ? $"reasoning:{itemId}:{source}" : null, $"reasoning:reasoning:{source}" })
                {
                    if (key != null && live(key) is Part part && part.Kind == "reasoning") candidates.Add(part);
                }
            }

            var display = Reasoning.Display(item);
            var fallback = candidates.FirstOrDefault(part => (part.Text ?? "").Trim().Length > 0);
            var reasoningSource = display?.Source ?? fallback?.ReasoningSource ?? "unavailable";
            var matching = candidates.FirstOrDefault(part => part.ReasoningSource == reasoningSource);
            var timing = matching ?? fallback;
            foreach (var part in candidates) consumed.Add(part.Id);

            return new Part
            {
                Id = matching?.Id ?? Part.NewId(), Kind = "reasoning", Text = display?.Text ?? fallback?.Text ?? Reasoning.NoReasoningText,
                ReasoningSource = reasoningSource, StartedAt = timing?.StartedAt ?? startedAt, EndedAt = timing?.EndedAt ?? endedAt,
            };
        }

        /// <summary>
        /// Saves the reply items with a placeholder output for every tool call, adds a queued part per call, and
        /// checkpoints. The placeholders keep history valid if the extension stops before the tools finish.
        /// </summary>
        private static List<PendingCall> RecordReply(Turn turn, ModelReply reply, Action<bool> onChange)
        {
            var calls = reply.Items.Where(item => Json.Str(item, "type") == "function_call").Select(item => new PendingCall
            {
                Item = item,
                Output = new JsonObject { ["type"] = "function_call_output", ["call_id"] = Json.Clone(item["call_id"]), ["output"] = "Tool execution was interrupted before a result was recorded." },
                Part = new Part { Id = Part.NewId(), Kind = "tool", Name = Json.Str(item, "name") ?? "", Arguments = Json.Str(item, "arguments") ?? "", Status = "queued" },
            }).ToList();

            turn.Context.AddRange(reply.Items);
            turn.Context.AddRange(calls.Select(call => call.Output));
            turn.Parts.AddRange(calls.Select(call => call.Part));
            onChange(true);
            return calls;
        }

        /// <summary>
        /// Runs one tool call and records its result in the display part and the reserved output. Calls that were
        /// cancelled before they started are not run. Failures become error results so the model can recover.
        /// </summary>
        private static async Task RunToolAsync(Turn turn, PendingCall call, IToolRegistry registry, CancellationToken cancellation,
            Action<bool> onChange, long maxToolResultChars, Func<long> now)
        {
            var part = call.Part;
            if (cancellation.IsCancellationRequested)
            {
                part.Status = "cancelled";
                part.Result = "permission_cancelled: Cancelled before execution.";
                call.Output["output"] = part.Result;
                return;
            }

            // Approval waits are timed separately from execution.
            void FinishWaiting()
            {
                if (part.WaitingStartedAt == null) return;
                part.WaitingMs = (part.WaitingMs ?? 0) + now() - part.WaitingStartedAt.Value;
                part.WaitingStartedAt = null;
            }

            var observer = new CallObserver
            {
                Waiting = waiting =>
                {
                    if (waiting) { part.Status = "awaiting_approval"; part.WaitingStartedAt = now(); }
                    else { FinishWaiting(); part.Status = "queued"; }
                    onChange(true);
                },
                Dispatched = () => { FinishWaiting(); part.Status = "running"; part.StartedAt = now(); onChange(true); },
                Decision = permission => { part.Permission = permission; onChange(true); },
                Reviewing = progress =>
                {
                    turn.Activity = progress == null ? null : new TurnActivity
                    {
                        Kind = "review", ToolName = part.Name,
                        StartedAt = turn.Activity?.Kind == "review" ? turn.Activity.StartedAt : now(),
                        RespondingAt = progress.RespondingAt, OutputChars = progress.OutputChars,
                    };
                    onChange(false);
                },
            };

            try
            {
                if (Json.Parse(part.Arguments ?? "") is not JsonObject args) throw new ArgumentException("Tool arguments must be a JSON object.");
                var result = await registry.CallAsync(part.Name ?? "", args, cancellation, observer);

                // Keep host-owned metadata in full and bound the tool's own text.
                part.Result = (result.Summary != null ? $"{result.Summary}\n\n" : "") + ToolResults.Truncate(result.Text, maxToolResultChars);
                part.Images = result.Images;
                part.Status = cancellation.IsCancellationRequested || result.Outcome == "permission_cancelled" ? "cancelled" : result.IsError ? "error" : "done";
                call.Output["output"] = result.Images.Count == 0 ? (JsonNode)part.Result : ImageOutput(part.Result, result.Images);
            }
            catch (Exception error)
            {
                var permission = error as PermissionException;
                part.Status = cancellation.IsCancellationRequested ? "cancelled"
                    : permission == null ? "error"
                    : permission.Outcome == "permission_denied" ? "denied" : permission.Outcome == "permission_rejected" ? "rejected" : "cancelled";
                var label = permission?.Outcome ?? (cancellation.IsCancellationRequested ? "permission_cancelled" : "Tool error");
                part.Result = ToolResults.Truncate($"{label}: {Errors.Text(error)}", maxToolResultChars);
                call.Output["output"] = part.Result;
            }
            finally
            {
                FinishWaiting();
                turn.Activity = null;
                part.EndedAt = now();
            }

            onChange(true);
        }

        /// <summary>Builds a multimodal tool output: the text (or a placeholder) followed by the images.</summary>
        private static JsonArray ImageOutput(string text, List<ImageInput> images)
        {
            var output = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text.Length > 0 ? text : "Tool returned images." });
            foreach (var image in images) output.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = image.DataUrl, ["detail"] = "auto" });
            return output;
        }
    }
}
