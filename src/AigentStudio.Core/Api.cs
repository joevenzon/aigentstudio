using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>Request building and response parsing shared by the model API clients.</summary>
    public static class Api
    {
        private static readonly Regex Route = new Regex(@"/(responses|chat/completions)/?$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Returns the request URL for an API format: the base URL with any existing <c>/responses</c> or
        /// <c>/chat/completions</c> route replaced by the route of <paramref name="mode"/>. A URL that already ends with
        /// a route is accepted; the other format is never chosen silently. Throws <see cref="ConfigurationException"/>
        /// for anything but an HTTP(S) URL without embedded credentials.
        /// </summary>
        public static string ApiUrl(string baseUrl, string mode)
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
                || url.UserInfo.Length > 0)
            {
                throw new ConfigurationException("Endpoint must be an HTTP(S) URL without embedded credentials.");
            }

            var builder = new UriBuilder(url);
            var path = Route.Replace(builder.Path, "");
            if (path.EndsWith("/", StringComparison.Ordinal)) path = path.Substring(0, path.Length - 1);
            builder.Path = path + (mode == ApiModes.Responses ? "/responses" : "/chat/completions");
            return builder.Uri.AbsoluteUri;
        }

        /// <summary>Reads a JSON number as a whole count, or null when the value is absent, null, or not a number.</summary>
        private static long? Count(JsonNode? value) => Json.IsNumber(value, out var number) ? (long)number : (long?)null;

        /// <summary>
        /// Converts provider usage (Responses or Chat Completions field names) to <see cref="Usage"/>. Reasoning stays
        /// null unless the provider reported it, so unknown is never shown as zero. Returns null without usage.
        /// </summary>
        public static Usage? NormalizeUsage(JsonObject? raw)
        {
            if (raw == null) return null;
            var input = Count(raw["input_tokens"]) ?? Count(raw["prompt_tokens"]) ?? 0;
            var output = Count(raw["output_tokens"]) ?? Count(raw["completion_tokens"]) ?? 0;
            return new Usage
            {
                Input = input,
                Output = output,
                Total = Count(raw["total_tokens"]) ?? input + output,
                Cached = Count(raw["input_tokens_details"]?["cached_tokens"]) ?? Count(raw["prompt_tokens_details"]?["cached_tokens"]) ?? 0,
                Reasoning = Count(raw["output_tokens_details"]?["reasoning_tokens"]) ?? Count(raw["completion_tokens_details"]?["reasoning_tokens"]),
            };
        }

        /// <summary>
        /// Converts provider-neutral history items to Chat Completions messages. Tool calls join the preceding
        /// assistant message, which also carries saved provider reasoning metadata. Tool outputs become text, because
        /// Chat Completions accepts only text tool output. Images in tool results are replaced in the tool message by
        /// a short note and sent in a user message instead. That user message follows the complete run of tool
        /// messages, because every tool call of an assistant message must be answered before any other message.
        /// </summary>
        public static List<JsonObject> ToChatMessages(IEnumerable<JsonObject> input, string systemPrompt)
        {
            var messages = new List<JsonObject>();
            if (systemPrompt.Length > 0) messages.Add(new JsonObject { ["role"] = "system", ["content"] = systemPrompt });
            JsonObject? assistant = null;

            // Tool names by call ID label forwarded images; pending images wait for the end of the tool message run.
            var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var pendingImages = new List<JsonNode>();

            foreach (var item in input)
            {
                var type = Json.Str(item, "type");
                if (type != "function_call_output") FlushToolImages(messages, pendingImages);

                switch (type)
                {
                    case "message":
                        assistant = AddMessage(messages, item);
                        break;

                    case "function_call":
                        // A tool call without visible text still needs an assistant envelope.
                        if (assistant == null) { assistant = new JsonObject { ["role"] = "assistant", ["content"] = null }; messages.Add(assistant); }
                        if (assistant["tool_calls"] is not JsonArray calls) assistant["tool_calls"] = calls = new JsonArray();
                        calls.Add(new JsonObject
                        {
                            ["id"] = Json.Clone(item["call_id"]), ["type"] = "function",
                            ["function"] = new JsonObject { ["name"] = Json.Clone(item["name"]), ["arguments"] = Json.Clone(item["arguments"]) },
                        });

                        var callId = Json.Str(item, "call_id");
                        if (callId != null) toolNames[callId] = Json.Str(item, "name") ?? "tool";
                        break;

                    case "function_call_output":
                        var outputCallId = Json.Str(item, "call_id") ?? "";
                        var toolName = toolNames.TryGetValue(outputCallId, out var name) ? name : "tool";
                        var text = ToolOutputText(item["output"], toolName, outputCallId, pendingImages);
                        messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = Json.Clone(item["call_id"]), ["content"] = text });
                        assistant = null;
                        break;
                }
            }

            FlushToolImages(messages, pendingImages);
            return messages;
        }

        /// <summary>
        /// Adds the collected tool-result images as one user message and empties <paramref name="pendingImages"/>.
        /// Does nothing when no images are pending.
        /// </summary>
        private static void FlushToolImages(List<JsonObject> messages, List<JsonNode> pendingImages)
        {
            if (pendingImages.Count == 0) return;

            messages.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(pendingImages.ToArray()) });
            pendingImages.Clear();
        }

        /// <summary>Adds a user or assistant message and returns it when it is an assistant message.</summary>
        private static JsonObject? AddMessage(List<JsonObject> messages, JsonObject item)
        {
            var role = Json.Str(item, "role");
            var content = new JsonArray();
            foreach (var part in item["content"] as JsonArray ?? new JsonArray())
            {
                if (part is not JsonObject p) continue;
                var type = Json.Str(p, "type");
                if (type == "input_image") content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = Json.Clone(p["image_url"]), ["detail"] = Json.Str(p, "detail") ?? "auto" } });
                else if (type == "refusal") content.Add(new JsonObject { ["type"] = "text", ["text"] = Json.Clone(p["refusal"]) });
                else content.Add(new JsonObject { ["type"] = "text", ["text"] = Json.Str(p, "text") ?? "" });
            }

            if (role != "assistant")
            {
                messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
                return null;
            }

            // Assistant text is sent as one string, with saved provider metadata such as reasoning_content.
            var assistant = new JsonObject { ["role"] = "assistant", ["content"] = string.Concat(content.Select(c => Json.Str((JsonObject)c!, "text") ?? "")) };
            if (item["_chat"] is JsonObject metadata) foreach (var pair in metadata) assistant[pair.Key] = Json.Clone(pair.Value);
            messages.Add(assistant);
            return assistant;
        }

        /// <summary>
        /// Returns the text content of a tool result for a Chat Completions tool message. Text parts are joined with
        /// line breaks. Each image part is replaced by a note in the text, and a label plus the image itself is
        /// appended to <paramref name="pendingImages"/> for the user message that follows the tool messages.
        /// </summary>
        private static string ToolOutputText(JsonNode? output, string toolName, string callId, List<JsonNode> pendingImages)
        {
            if (Json.IsString(output, out var text)) return text;

            var lines = new List<string>();
            foreach (var part in output as JsonArray ?? new JsonArray())
            {
                if (part is not JsonObject p) continue;

                // Text parts stay in the tool message.
                if (Json.Str(p, "type") != "input_image")
                {
                    lines.Add(Json.Str(p, "text") ?? "");
                    continue;
                }

                // Image parts move to the following user message, labeled with the tool call they came from.
                lines.Add("[Image attached in the following user message.]");
                pendingImages.Add(new JsonObject { ["type"] = "text", ["text"] = $"Image returned by the {toolName} tool (call {callId}):" });
                pendingImages.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = Json.Clone(p["image_url"]), ["detail"] = Json.Str(p, "detail") ?? "auto" },
                });
            }

            return string.Join("\n", lines);
        }

        /// <summary>Builds a streaming Chat Completions request body for one turn's settings, history, and tools.</summary>
        public static JsonObject ChatRequestBody(ChatRequestSettings settings, IEnumerable<JsonObject> input, IReadOnlyList<ToolDefinition> tools)
        {
            var body = new JsonObject { ["model"] = settings.Profile.Model, ["stream"] = true };
            if (settings.Profile.Temperature != null) body["temperature"] = settings.Profile.Temperature;
            body["messages"] = new JsonArray(ToChatMessages(input, settings.SystemPrompt).Cast<JsonNode?>().ToArray());
            body["stream_options"] = new JsonObject { ["include_usage"] = true };

            if (tools.Count > 0)
            {
                body["tools"] = new JsonArray(tools.Select(tool => (JsonNode?)new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description, ["parameters"] = Json.Clone(tool.Parameters) },
                }).ToArray());
            }

            if (settings.ReasoningEffort != "off") body["reasoning_effort"] = settings.ReasoningEffort;
            return body;
        }

        /// <summary>
        /// Creates the client for a profile's API format. Throws <see cref="ConfigurationException"/> for the Responses
        /// format, which is not available yet.
        /// </summary>
        public static IModelClient CreateClient(ChatRequestSettings settings, string apiKey, HttpClient http)
        {
            if (settings.Profile.ApiMode == ApiModes.Responses)
            {
                throw new ConfigurationException($"The Responses API format is not available yet. Edit the profile \"{settings.Profile.Name}\" in Settings to use Chat Completions.");
            }

            return new ChatCompletionsClient(settings, apiKey, http);
        }
    }

    /// <summary>
    /// Reads Server-Sent Events from a byte stream and returns each event's data. It handles UTF-8 split across reads,
    /// CR, LF, and CRLF line ends (including a CRLF split between reads), multi-line data, comments, a leading byte
    /// order mark, and a final event without a blank line. Throws when one event exceeds 32 MiB.
    /// </summary>
    public sealed class SseReader
    {
        private readonly Stream stream;
        private readonly Decoder decoder = new UTF8Encoding(false).GetDecoder();
        private readonly byte[] bytes = new byte[16384];
        private readonly char[] chars = new char[16384 + 4];
        private readonly StringBuilder buffer = new StringBuilder();
        private readonly List<string> data = new List<string>();
        private readonly Queue<string> ready = new Queue<string>();
        private bool first = true;
        private bool done;

        public SseReader(Stream stream) { this.stream = stream; }

        /// <summary>Returns the next event's data, or null at the end of the stream.</summary>
        public async Task<string?> ReadAsync(CancellationToken cancellation)
        {
            while (ready.Count == 0 && !done)
            {
                // Decode the next read; at the end, flush the decoder and any unterminated line.
                var read = await stream.ReadAsync(bytes, 0, bytes.Length, cancellation);
                var count = decoder.GetChars(bytes, 0, read, chars, 0, read == 0);
                buffer.Append(chars, 0, count);
                done = read == 0;
                SplitLines();
                if (buffer.Length > 32 * 1024 * 1024) throw new InvalidDataException("The API sent an oversized SSE event.");
            }

            return ready.Count > 0 ? ready.Dequeue() : null;
        }

        private void SplitLines()
        {
            var text = buffer.ToString();
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '\r' && text[i] != '\n') continue;

                // A CR at the end of a read may be the first half of a CRLF.
                if (text[i] == '\r' && i == text.Length - 1 && !done) break;
                Line(text.Substring(start, i - start));
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                start = i + 1;
            }

            buffer.Clear().Append(text, start, text.Length - start);
            if (!done) return;

            // End of stream: dispatch whatever remains.
            if (buffer.Length > 0) Line(buffer.ToString());
            buffer.Clear();
            if (data.Count > 0) Dispatch();
        }

        private void Line(string value)
        {
            if (first) { value = value.TrimStart('﻿'); first = false; }
            if (value.Length == 0) { if (data.Count > 0) Dispatch(); return; }
            if (value.StartsWith("data:", StringComparison.Ordinal)) data.Add(value.Length > 5 && value[5] == ' ' ? value.Substring(6) : value.Substring(5));
        }

        private void Dispatch()
        {
            ready.Enqueue(string.Join("\n", data));
            data.Clear();
        }
    }

    /// <summary>
    /// Chat Completions client for OpenAI-compatible providers (including llama.cpp). It streams text, plaintext
    /// reasoning (<c>reasoning_content</c> or <c>reasoning</c>), and tool-call fragments, and also accepts a
    /// nonstreaming JSON reply. Without an API key no Authorization header is sent. The request timeout covers the
    /// whole request, including the stream.
    /// </summary>
    public sealed class ChatCompletionsClient : IModelClient
    {
        private readonly ChatRequestSettings settings;
        private readonly string apiKey;
        private readonly HttpClient http;

        public ChatCompletionsClient(ChatRequestSettings settings, string apiKey, HttpClient http)
        {
            this.settings = settings;
            this.apiKey = apiKey;
            this.http = http;
        }

        public async Task<ModelReply> RespondAsync(IReadOnlyList<JsonObject> input, IReadOnlyList<ToolDefinition> tools,
            CancellationToken cancellation, Action<ModelDelta> onDelta)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.RequestTimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
            try
            {
                return await SendAsync(input, tools, linked.Token, onDelta);
            }
            catch (Exception error) when (linked.IsCancellationRequested && !(error is ApiException))
            {
                // Distinguish the user's Stop from the request timeout; both abort the transfer.
                cancellation.ThrowIfCancellationRequested();
                throw new TimeoutException($"The API request timed out after {settings.RequestTimeoutSeconds} seconds.");
            }
        }

        private async Task<ModelReply> SendAsync(IReadOnlyList<JsonObject> input, IReadOnlyList<ToolDefinition> tools,
            CancellationToken token, Action<ModelDelta> onDelta)
        {
            // Send the request and wait only for the headers, so the body can stream.
            var body = Api.ChatRequestBody(settings, input, tools).ToJsonString();
            using var request = new HttpRequestMessage(HttpMethod.Post, Api.ApiUrl(settings.Profile.EndpointUrl, ApiModes.ChatCompletions))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (apiKey.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            // Disposing the response is what reliably aborts a pending read on .NET Framework.
            using var abort = token.Register(() => response.Dispose());

            if (!response.IsSuccessStatusCode) throw await ErrorAsync(response);

            // Compatible servers may answer with plain JSON even when streaming was requested.
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (mediaType.Contains("application/json"))
            {
                var raw = Json.Parse(await response.Content.ReadAsStringAsync()) as JsonObject ?? new JsonObject();
                if (raw["error"] is JsonNode error) throw new ApiException(Json.Str(error as JsonObject, "message") ?? "API error");
                var choice = (raw["choices"] as JsonArray)?.FirstOrDefault() as JsonObject;
                if (choice?["message"] is not JsonObject message) throw new ApiException("Endpoint did not return a Chat Completions response.");
                return ChatReply(message, raw["usage"] as JsonObject, Json.Str(choice, "finish_reason") ?? "stop");
            }

            using var stream = await response.Content.ReadAsStreamAsync();
            return await StreamAsync(new SseReader(stream), token, onDelta);
        }

        /// <summary>Builds an error from a failed response: the provider's error message, or the start of the body.</summary>
        private static async Task<ApiException> ErrorAsync(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            var message = text.Length > 2000 ? text.Substring(0, 2000) : text;
            try { message = Json.Str(Json.Parse(text)?["error"] as JsonObject, "message") ?? message; }
            catch (JsonException) { }
            return new ApiException($"API {(int)response.StatusCode}: {message}");
        }

        private static async Task<ModelReply> StreamAsync(SseReader reader, CancellationToken token, Action<ModelDelta> onDelta)
        {
            var message = new JsonObject { ["content"] = "" };
            var calls = new SortedDictionary<int, (string Id, string Name, string Arguments)>();
            JsonObject? usage = null;
            string? finish = null;

            while (await reader.ReadAsync(token) is string data)
            {
                if (data == "[DONE]") break;
                if (Json.Parse(data) is not JsonObject evt) continue;
                if (evt["error"] is JsonNode error) throw new ApiException(Json.Str(error as JsonObject, "message") ?? "API error");
                if (evt["usage"] is JsonObject reported) usage = reported;

                // Only the first choice is used.
                var choices = evt["choices"] as JsonArray;
                var choice = choices?.OfType<JsonObject>().FirstOrDefault(c => Json.IsNumber(c["index"], out var i) && i == 0) ?? choices?.FirstOrDefault() as JsonObject;
                if (choice == null) continue;
                if (Json.Str(choice, "finish_reason") is string reason) finish = reason;
                var delta = choice["delta"] as JsonObject ?? new JsonObject();

                // Plaintext reasoning, in either field name.
                foreach (var field in new[] { "reasoning_content", "reasoning" })
                {
                    if (!Json.IsString(delta[field], out var reasoning)) continue;
                    message[field] = (Json.Str(message, field) ?? "") + reasoning;
                    onDelta(new ModelDelta { Kind = "reasoning", Text = reasoning, Key = "reasoning", ReasoningSource = "raw" });
                }

                // Visible text and refusals.
                if (Json.Str(delta, "content") is string content && content.Length > 0)
                {
                    message["content"] = Json.Str(message, "content") + content;
                    onDelta(new ModelDelta { Kind = "text", Text = content, Key = "text" });
                }

                if (Json.Str(delta, "refusal") is string refusal && refusal.Length > 0)
                {
                    message["refusal"] = (Json.Str(message, "refusal") ?? "") + refusal;
                    onDelta(new ModelDelta { Kind = "text", Text = refusal, Key = "refusal" });
                }

                // Reasoning ends when tool calls start or the choice finishes.
                var toolCalls = delta["tool_calls"] as JsonArray;
                if ((toolCalls?.Count ?? 0) > 0 || choice["finish_reason"] is JsonValue) onDelta(new ModelDelta { Kind = "reasoning", Key = "reasoning", Done = true });
                if (delta["reasoning_details"] is JsonArray details)
                {
                    if (message["reasoning_details"] is not JsonArray saved) message["reasoning_details"] = saved = new JsonArray();
                    foreach (var detail in details) saved.Add(Json.Clone(detail));
                }

                // Tool calls arrive as fragments keyed by index; every field concatenates.
                foreach (var call in toolCalls?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                {
                    var index = Json.IsNumber(call["index"], out var number) ? (int)number : 0;
                    calls.TryGetValue(index, out var current);
                    var function = call["function"] as JsonObject;
                    var arguments = Json.Str(function, "arguments") ?? "";
                    current = ((current.Id ?? "") + (Json.Str(call, "id") ?? ""), (current.Name ?? "") + (Json.Str(function, "name") ?? ""), (current.Arguments ?? "") + arguments);
                    calls[index] = current;
                    onDelta(new ModelDelta { Kind = "tool", Text = arguments, Key = index.ToString(), Name = current.Name.Length > 0 ? current.Name : null });
                }
            }

            if (finish == null) throw new ApiException("The API stream ended before completing the response.");
            message["tool_calls"] = new JsonArray(calls.Values.Select(call => (JsonNode?)new JsonObject
            {
                ["id"] = call.Id, ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.Arguments },
            }).ToArray());
            return ChatReply(message, usage, finish);
        }

        /// <summary>
        /// Converts a completed Chat Completions message to wire items: a reasoning item for plaintext reasoning, one
        /// assistant message (kept even for tool-only replies, so provider reasoning metadata survives in <c>_chat</c>),
        /// and one function call per tool call. Throws for a tool call without an ID or name.
        /// </summary>
        public static ModelReply ChatReply(JsonObject message, JsonObject? usage, string finish)
        {
            var items = new List<JsonObject>();
            var reasoning = Json.Str(message, "reasoning_content") is string rc && rc.Length > 0 ? rc : Json.Str(message, "reasoning");
            if (!string.IsNullOrEmpty(reasoning))
            {
                items.Add(new JsonObject
                {
                    ["type"] = "reasoning", ["summary"] = new JsonArray(),
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "reasoning_text", ["text"] = reasoning }),
                });
            }

            // The assistant envelope with its visible content and saved provider metadata.
            var content = new JsonArray();
            if (Json.Str(message, "content") is string text && text.Length > 0) content.Add(new JsonObject { ["type"] = "output_text", ["text"] = text, ["annotations"] = new JsonArray() });
            if (Json.Str(message, "refusal") is string refusal && refusal.Length > 0) content.Add(new JsonObject { ["type"] = "refusal", ["refusal"] = refusal });
            var assistant = new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = content };
            var metadata = new JsonObject();
            foreach (var key in new[] { "reasoning_content", "reasoning", "reasoning_details" })
            {
                if (message[key] != null) metadata[key] = Json.Clone(message[key]);
            }
            if (metadata.Count > 0) assistant["_chat"] = metadata;
            items.Add(assistant);

            // One function call item per tool call.
            foreach (var call in (message["tool_calls"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
            {
                var function = call["function"] as JsonObject;
                var id = Json.Str(call, "id");
                var name = Json.Str(function, "name");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) throw new ApiException("Provider returned an invalid tool call.");
                var arguments = Json.Str(function, "arguments");
                items.Add(new JsonObject { ["type"] = "function_call", ["call_id"] = id, ["name"] = name, ["arguments"] = string.IsNullOrEmpty(arguments) ? "{}" : arguments });
            }

            return new ModelReply
            {
                Items = items,
                Usage = Api.NormalizeUsage(usage),
                Incomplete = finish == "length" || finish == "content_filter" ? $"Response stopped: {finish}" : null,
            };
        }
    }

    /// <summary>A provider or protocol error reported by a model API.</summary>
    public sealed class ApiException : Exception
    {
        public ApiException(string message) : base(message) { }
    }
}
