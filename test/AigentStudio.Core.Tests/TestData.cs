using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core.Tests
{
    /// <summary>Shared fixtures: a test profile, sample wire items, and fake HTTP responses.</summary>
    internal static class TestData
    {
        public const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/lXcAAAAASUVORK5CYII=";

        /// <summary>A Chat Completions profile on a test endpoint with medium effort.</summary>
        public static ModelProfile Profile() => new ModelProfile
        {
            Id = "default", Name = "Default", CredentialId = "default", EndpointUrl = "https://example.test/v1",
            ApiMode = ApiModes.ChatCompletions, Model = "test-model", SupportedReasoningEfforts = new List<string> { "medium" },
            ReasoningEffort = "medium", ReasoningSummary = true,
        };

        /// <summary>Request settings for <see cref="Profile"/>.</summary>
        public static ChatRequestSettings Request(ModelProfile? profile = null) => new ChatRequestSettings
        {
            Profile = profile ?? Profile(), ReasoningEffort = (profile ?? Profile()).ReasoningEffort, SystemPrompt = "Test instructions",
            RequestTimeoutSeconds = 30, MaxIterations = 10,
        };

        /// <summary>A completed assistant message item with one text part.</summary>
        public static JsonObject OutputMessage(string text) => new JsonObject
        {
            ["type"] = "message", ["id"] = "msg_1", ["role"] = "assistant", ["status"] = "completed",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text, ["annotations"] = new JsonArray() }),
        };

        /// <summary>Parses JSON text into an object node.</summary>
        public static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

        /// <summary>Builds an SSE response whose body arrives in small chunks, to exercise split boundaries.</summary>
        public static HttpResponseMessage Sse(IEnumerable<object> events, int chunkSize = 11)
        {
            var text = string.Concat(events.Select(e => $"data: {(e is string s ? s : ((JsonNode)e).ToJsonString())}\r\n\r\n"));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChunkedStream(Encoding.UTF8.GetBytes(text), chunkSize))
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") },
                },
            };
        }

        /// <summary>Builds a JSON response.</summary>
        public static HttpResponseMessage JsonResponse(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
            new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

        /// <summary>Creates an HTTP client whose requests are answered by a function.</summary>
        public static HttpClient Http(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) => new HttpClient(new FakeHandler(answer));

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> answer;
            public FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) { this.answer = answer; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request);
        }

        /// <summary>Creates an empty temporary folder; the caller deletes it.</summary>
        public static string TempDirectory()
        {
            var path = Path.Combine(Path.GetTempPath(), "aigent-test-" + Guid.NewGuid());
            Directory.CreateDirectory(path);
            return path;
        }
    }

    /// <summary>A read-only stream that returns at most a fixed number of bytes per read.</summary>
    internal sealed class ChunkedStream : Stream
    {
        private readonly byte[] data;
        private readonly int chunk;
        private int position;

        public ChunkedStream(byte[] data, int chunk) { this.data = data; this.chunk = chunk; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, chunk), data.Length - position);
            Array.Copy(data, position, buffer, offset, n);
            position += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A model client that answers from a function, for agent tests.</summary>
    internal sealed class FakeModel : IModelClient
    {
        private readonly Func<IReadOnlyList<JsonObject>, IReadOnlyList<ToolDefinition>, Action<ModelDelta>, Task<ModelReply>> respond;

        public FakeModel(Func<IReadOnlyList<JsonObject>, IReadOnlyList<ToolDefinition>, Action<ModelDelta>, Task<ModelReply>> respond) { this.respond = respond; }

        public FakeModel(Func<IReadOnlyList<JsonObject>, ModelReply> respond) : this((input, _, _) => Task.FromResult(respond(input))) { }

        public Task<ModelReply> RespondAsync(IReadOnlyList<JsonObject> input, IReadOnlyList<ToolDefinition> tools, CancellationToken cancellation, Action<ModelDelta> onDelta) =>
            respond(input, tools, onDelta);
    }

    /// <summary>A tool registry that answers every call from a function.</summary>
    internal sealed class FakeTools : IToolRegistry
    {
        private readonly Func<string, JsonObject, CallObserver?, Task<ToolResult>> call;

        public FakeTools(Func<string, JsonObject, CallObserver?, Task<ToolResult>> call, params ToolDefinition[] definitions)
        {
            this.call = call;
            Definitions = definitions;
        }

        public IReadOnlyList<ToolDefinition> Definitions { get; }
        public IReadOnlyList<ToolOption> Catalog { get; } = new ToolOption[0];
        public Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null) => call(name, args, observer);

        /// <summary>A registry whose calls fail, for turns that must not call tools.</summary>
        public static FakeTools Unexpected() => new FakeTools((_, _, _) => throw new InvalidOperationException("Unexpected tool"));
    }
}
