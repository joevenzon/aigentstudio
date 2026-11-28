using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AigentStudio.Core
{
    /// <summary>
    /// One validated MCP server entry. <see cref="Transport"/> is <c>stdio</c>, <c>http</c> (Streamable HTTP), or
    /// <c>sse</c> (legacy SSE). Values still hold their unresolved placeholders; <see cref="Raw"/> is the entry as
    /// written, which acceptance fingerprints hash.
    /// </summary>
    public sealed class McpServerConfig
    {
        public string Id { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public string Transport { get; set; } = "stdio";
        public string? Command { get; set; }
        public List<string> Args { get; set; } = new List<string>();
        public string? Cwd { get; set; }
        public Dictionary<string, string> Env { get; set; } = new Dictionary<string, string>();
        public string? Url { get; set; }
        public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();
        public JsonObject Raw { get; set; } = new JsonObject();
    }

    /// <summary>Validation, naming, fingerprints, and display of the <c>mcpServers</c> setting.</summary>
    public static class McpServers
    {
        private static readonly Regex ServerId = new Regex("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant);
        private static readonly Regex Unsafe = new Regex("[^A-Za-z0-9_-]", RegexOptions.CultureInvariant);
        private static readonly Regex Reference = new Regex(@"\$\{(?:secret|env):([^}]+)\}", RegexOptions.CultureInvariant);
        private static readonly Regex SecretFlag = new Regex("^--?[^=]*(?:password|secret|token|api[-_]?key|authorization)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly string[] Fields = { "enabled", "type", "command", "args", "cwd", "env", "url", "headers" };

        /// <summary>
        /// Checks the servers object (keyed by server name) and returns its entries in order. A server uses stdio
        /// when it has a <c>command</c> and Streamable HTTP when it has a <c>url</c>, unless <c>type</c> says
        /// otherwise. Throws <see cref="ConfigurationException"/> naming the server for any invalid shape, unknown
        /// field, or URL that is not plain http or https.
        /// </summary>
        public static List<McpServerConfig> Validate(JsonNode? raw)
        {
            if (raw is not JsonObject servers) throw new ConfigurationException("Invalid mcpServers. Use an object keyed by server name.");
            if (servers.Count > 50) throw new ConfigurationException("Configure up to 50 MCP servers.");

            var list = new List<McpServerConfig>();
            foreach (var entry in servers)
            {
                var id = entry.Key;
                if (!ServerId.IsMatch(id)) throw new ConfigurationException("Each MCP server name must contain only letters, numbers, underscores, or hyphens.");
                if (entry.Value is not JsonObject config) throw new ConfigurationException($"Invalid configuration for MCP server {id}.");
                if (config.Any(pair => !Fields.Contains(pair.Key))) throw new ConfigurationException($"Unknown setting in MCP server {id}.");
                if (config.ContainsKey("command") && config.ContainsKey("url")) throw new ConfigurationException($"MCP server {id} must specify either command or url.");

                // The transport is explicit or follows from command versus url.
                var server = new McpServerConfig { Id = id, Raw = Json.CloneObject(config) };
                if (config.TryGetPropertyValue("type", out var type))
                {
                    if (!Json.IsString(type, out var name) || (name != "stdio" && name != "http" && name != "sse")) throw new ConfigurationException($"Invalid transport for {id}.");
                    server.Transport = name;
                }
                else server.Transport = config.ContainsKey("command") ? "stdio" : "http";

                if (config.TryGetPropertyValue("enabled", out var enabled))
                {
                    if (!Json.IsBool(enabled)) throw new ConfigurationException($"Invalid enabled flag for {id}.");
                    server.Enabled = enabled!.GetValue<bool>();
                }

                // Transport fields.
                if (server.Transport == "stdio")
                {
                    if (!Json.IsString(config["command"], out var command) || command.Trim().Length == 0) throw new ConfigurationException($"MCP server {id} needs a command.");
                    server.Command = command;
                    if (config.TryGetPropertyValue("args", out var args))
                    {
                        if (args is not JsonArray array || array.Any(arg => !Json.IsString(arg, out _))) throw new ConfigurationException($"Invalid args for {id}.");
                        server.Args = array.Select(arg => arg!.GetValue<string>()).ToList();
                    }

                    if (config.TryGetPropertyValue("cwd", out var cwd))
                    {
                        if (!Json.IsString(cwd, out var folder)) throw new ConfigurationException($"Invalid cwd for {id}.");
                        server.Cwd = folder;
                    }
                }
                else
                {
                    var url = Json.Str(config, "url");
                    if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var parsed)) throw new ConfigurationException($"MCP server {id} needs a valid URL.");
                    if ((parsed.Scheme != "http" && parsed.Scheme != "https") || parsed.UserInfo.Length > 0) throw new ConfigurationException($"Invalid HTTP(S) URL for {id}.");
                    server.Url = url;
                }

                // Environment variables and headers are string maps.
                server.Env = StringMap(config, "env", id);
                server.Headers = StringMap(config, "headers", id);
                list.Add(server);
            }

            return list;
        }

        private static Dictionary<string, string> StringMap(JsonObject config, string field, string id)
        {
            var map = new Dictionary<string, string>();
            if (!config.TryGetPropertyValue(field, out var value)) return map;
            if (value is not JsonObject obj || obj.Any(pair => !Json.IsString(pair.Value, out _))) throw new ConfigurationException($"Invalid {field} for {id}.");
            foreach (var pair in obj) map[pair.Key] = pair.Value!.GetValue<string>();
            return map;
        }

        /// <summary>
        /// Returns the model-facing name of a server's tool: a readable stem of at most 42 characters plus 16 hex
        /// characters of a hash of the exact server and tool names, so distinct tools never collide and every name
        /// fits the function-name rules.
        /// </summary>
        public static string ToolAlias(string serverId, string name)
        {
            var stem = Unsafe.Replace($"{serverId}_{name}", "_");
            if (stem.Length > 42) stem = stem.Substring(0, 42);
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes($"{serverId}\0{name}"));
            return $"{stem}_{string.Concat(hash.Take(8).Select(b => b.ToString("x2")))}";
        }

        /// <summary>
        /// Fingerprints a server's unresolved configuration together with the workspace. Startup acceptance and
        /// grants are bound to it, so any edit of the entry, or another workspace, needs a new acceptance.
        /// </summary>
        public static string Fingerprint(McpServerConfig server, string? workspace) =>
            Json.RequestHash(new JsonObject { ["id"] = server.Id, ["config"] = Json.CloneObject(server.Raw), ["workspace"] = workspace ?? "" });

        /// <summary>
        /// Describes a server for its startup acceptance card: the command and argument vector (values after
        /// secret-looking flags redacted), the working directory, the endpoint without its query, the names of
        /// referenced secrets and environment values, and the names (never values) of its env entries and headers.
        /// </summary>
        public static JsonObject Display(McpServerConfig server, string? workspace)
        {
            // Never show query strings, which often hold credentials.
            string? endpoint = null;
            if (server.Url != null)
            {
                var url = new Uri(server.Url);
                endpoint = $"{url.Scheme}://{url.Authority}{url.AbsolutePath}{(url.Query.Length > 0 ? "?[redacted]" : "")}";
            }

            // Redact the value of a secret flag, whether it is joined with = or follows as the next argument.
            var args = new JsonArray();
            var redactNext = false;
            foreach (var arg in server.Args)
            {
                if (redactNext) { redactNext = false; args.Add("[redacted]"); continue; }
                if (SecretFlag.IsMatch(arg))
                {
                    if (arg.Contains("=")) { args.Add($"{arg.Substring(0, arg.IndexOf('='))}=[redacted]"); continue; }
                    redactNext = true;
                }

                args.Add(arg);
            }

            var references = Reference.Matches(server.Raw.ToJsonString()).Cast<Match>().Select(match => match.Groups[1].Value).Distinct().ToArray();
            return new JsonObject
            {
                ["transport"] = server.Transport, ["command"] = server.Command, ["arguments"] = args,
                ["cwd"] = server.Transport == "stdio" ? server.Cwd ?? workspace ?? "(no workspace folder)" : null,
                ["endpoint"] = endpoint, ["credentialReferences"] = Json.StringArray(references),
                ["environmentNames"] = Json.StringArray(server.Env.Keys), ["headerNames"] = Json.StringArray(server.Headers.Keys),
            };
        }
    }

    /// <summary>
    /// Accepts MCP server startup, in addition to authorizing tool calls. Implemented by the turn authorizers of
    /// <see cref="ApprovalManager"/>.
    /// </summary>
    public interface IServerAuthorizer : IToolAuthorizer
    {
        /// <summary>
        /// Returns when the server configuration is accepted, asking the user with a startup card when it is new or
        /// changed. Throws <see cref="PermissionException"/> when the policy denies every tool of the server, the
        /// user rejects startup, or the decision is invalidated.
        /// </summary>
        Task AcceptServerAsync(string serverId, string fingerprint, JsonObject display, CancellationToken cancellation);

        /// <summary>Throws <see cref="PermissionException"/> unless the configuration is current and accepted.</summary>
        void CheckServer(string serverId, string fingerprint);
    }

    /// <summary>
    /// The tools of the configured MCP servers for one turn (or one tool discovery). <see cref="ConnectAsync"/>
    /// accepts, starts, and lists each enabled server; one failing server does not affect the others. Calls go
    /// through the turn's authorizer, and <see cref="CloseAsync"/> ends every connection and server process.
    /// Callers use one instance from one logical flow at a time.
    /// </summary>
    public sealed class McpToolRegistry : IToolRegistry
    {
        private const int DiscoveryLimitMs = 30000;
        private const int ErrorTailChars = 600;

        // Windows environment variables a stdio server inherits; other variables of the IDE are not passed on.
        private static readonly string[] InheritedEnvironment = { "APPDATA", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "PATH", "PROCESSOR_ARCHITECTURE", "SYSTEMDRIVE", "SYSTEMROOT", "TEMP", "USERNAME", "USERPROFILE", "PROGRAMFILES" };
        private static readonly Regex Placeholder = new Regex(@"\$\{(workspaceFolder|env:[^}]+|secret:[^}]+)\}", RegexOptions.CultureInvariant);

        private readonly IReadOnlyList<McpServerConfig> servers;
        private readonly int timeoutMs;
        private readonly Func<string, string?> getSecret;
        private readonly string? workspace;
        private readonly IServerAuthorizer authorizer;
        private readonly object gate = new object();
        private readonly List<Connection> connections = new List<Connection>();
        private readonly List<ToolDefinition> definitions = new List<ToolDefinition>();
        private readonly Dictionary<string, Route> routes = new Dictionary<string, Route>();

        /// <summary>A started server: its client and, for stdio, its process and the end of its stderr.</summary>
        private sealed class Connection
        {
            public McpServerConfig Server = new McpServerConfig();
            public string Fingerprint = "";
            public McpClient? Client;
            public Process? Process;
            public readonly StringBuilder Errors = new StringBuilder();
        }

        /// <summary>Where a model-facing tool name leads: the connection, the server's own tool name, and its schema.</summary>
        private sealed class Route
        {
            public Connection Connection = null!;
            public string OriginalName = "";
            public string Description = "";
            public JsonObject InputSchema = new JsonObject();
            public string SchemaFingerprint = "";
        }

        /// <summary>
        /// Creates an unconnected registry for <paramref name="servers"/> (disabled entries are skipped).
        /// <paramref name="getSecret"/> returns a named MCP secret or null; <paramref name="workspace"/> (null without
        /// one) fills <c>${workspaceFolder}</c> and is the default working directory of stdio servers.
        /// <paramref name="timeoutMs"/> bounds each tool call.
        /// </summary>
        public McpToolRegistry(IEnumerable<McpServerConfig> servers, int timeoutMs, Func<string, string?> getSecret, string? workspace, IServerAuthorizer authorizer)
        {
            this.servers = servers.Where(server => server.Enabled).ToList();
            this.timeoutMs = timeoutMs;
            this.getSecret = getSecret;
            this.workspace = workspace;
            this.authorizer = authorizer;
        }

        /// <summary>The tools of every connected server, in server and listing order.</summary>
        public IReadOnlyList<ToolDefinition> Definitions
        {
            get { lock (gate) return definitions.ToList(); }
        }

        /// <summary>The connected tools for the tool picker, grouped by server and labeled with their own names.</summary>
        public IReadOnlyList<ToolOption> Catalog
        {
            get
            {
                lock (gate)
                {
                    return definitions.Select(tool => routes[tool.Name]).Zip(definitions, (route, tool) => new ToolOption
                    {
                        Name = tool.Name, Label = route.OriginalName, Group = $"MCP / {route.Connection.Server.Id}", Description = route.Description,
                    }).ToList();
                }
            }
        }

        /// <summary>
        /// Accepts, starts, and lists the tools of each enabled server in order. <paramref name="onStatus"/> gets each
        /// server's progress and its result (<c>N tools ready</c> or <c>Unavailable: reason</c>). Startup and listing
        /// of one server take at most 30 seconds. Failures are reported and skipped; only cancellation throws.
        /// </summary>
        public async Task ConnectAsync(CancellationToken cancellation, Action<string, string> onStatus)
        {
            foreach (var server in servers)
            {
                cancellation.ThrowIfCancellationRequested();
                var connection = new Connection { Server = server, Fingerprint = McpServers.Fingerprint(server, workspace) };

                // A new or changed configuration needs the user's acceptance before anything starts.
                try
                {
                    onStatus(server.Id, "Checking server acceptance…");
                    await authorizer.AcceptServerAsync(server.Id, connection.Fingerprint, McpServers.Display(server, workspace), cancellation);
                }
                catch (Exception error)
                {
                    cancellation.ThrowIfCancellationRequested();
                    onStatus(server.Id, $"Unavailable: {Errors.Text(error)}");
                    continue;
                }

                lock (gate) connections.Add(connection);
                onStatus(server.Id, "Connecting…");
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                limit.CancelAfter(Math.Min(timeoutMs, DiscoveryLimitMs));
                try
                {
                    var count = await StartAsync(connection, limit.Token);
                    onStatus(server.Id, $"{count} tools ready");
                }
                catch (Exception error)
                {
                    // Forget the server's tools and stop it; other servers stay usable.
                    lock (gate)
                    {
                        foreach (var name in routes.Where(pair => pair.Value.Connection == connection).Select(pair => pair.Key).ToList()) routes.Remove(name);
                        definitions.RemoveAll(tool => !routes.ContainsKey(tool.Name));
                    }

                    await CloseConnectionAsync(connection);
                    cancellation.ThrowIfCancellationRequested();
                    var reason = limit.IsCancellationRequested ? $"Startup timed out after {Math.Min(timeoutMs, DiscoveryLimitMs) / 1000} seconds." : Errors.Text(error);
                    string tail;
                    lock (connection.Errors) tail = connection.Errors.ToString().Trim();
                    onStatus(server.Id, $"Unavailable: {reason}{(tail.Length > 0 ? $" Server output: {tail}" : "")}");
                }
            }
        }

        /// <summary>Starts one accepted server, initializes the session, and lists its tools. Returns the tool count.</summary>
        private async Task<int> StartAsync(Connection connection, CancellationToken cancellation)
        {
            var server = connection.Server;
            authorizer.CheckServer(server.Id, connection.Fingerprint);
            var transport = CreateTransport(connection);
            var options = new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "aigent-studio", Version = typeof(McpToolRegistry).Assembly.GetName().Version?.ToString() ?? "0" },
                InitializationTimeout = TimeSpan.FromMilliseconds(Math.Min(timeoutMs, DiscoveryLimitMs)),
            };
            connection.Client = await WhenCancelled(McpClient.CreateAsync(transport, options, null, cancellation), cancellation);

            // Page through the tools; a repeated cursor would loop forever.
            var found = new List<(ToolDefinition Definition, Route Route)>();
            var cursors = new HashSet<string>();
            string? cursor = null;
            do
            {
                var page = await WhenCancelled(connection.Client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, cancellation).AsTask(), cancellation);
                foreach (var tool in page.Tools)
                {
                    var name = McpServers.ToolAlias(server.Id, tool.Name);
                    var schema = JsonNode.Parse(tool.InputSchema.GetRawText()) as JsonObject ?? new JsonObject { ["type"] = "object" };
                    lock (gate)
                    {
                        if (routes.ContainsKey(name) || found.Any(item => item.Definition.Name == name)) throw new InvalidOperationException($"Duplicate MCP tool name: {tool.Name}");
                    }

                    found.Add((new ToolDefinition { Name = name, Description = $"[MCP {server.Id} / {tool.Name}] {tool.Description ?? ""}", Parameters = schema }, new Route
                    {
                        Connection = connection, OriginalName = tool.Name, Description = tool.Description ?? "",
                        InputSchema = schema, SchemaFingerprint = Json.RequestHash(schema),
                    }));
                }

                cursor = page.NextCursor;
                if (cursor != null && !cursors.Add(cursor)) throw new InvalidOperationException("Server repeated a tools pagination cursor.");
            }
            while (cursor != null);

            // Publish the server's tools only once the whole listing succeeded.
            lock (gate)
            {
                foreach (var (definition, route) in found)
                {
                    definitions.Add(definition);
                    routes[definition.Name] = route;
                }
            }

            return found.Count;
        }

        /// <summary>
        /// Runs a tool after authorization. The arguments are snapshotted once, so the decision, the approval card,
        /// and the request see the same data. Throws <see cref="ArgumentException"/> for an unknown tool and
        /// <see cref="PermissionException"/> for permission outcomes; the call is bounded by the request timeout.
        /// </summary>
        public async Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null)
        {
            cancellation.ThrowIfCancellationRequested();
            Route? route;
            lock (gate) routes.TryGetValue(name, out route);
            if (route == null) throw new ArgumentException($"Unknown MCP tool: {name}");

            var snapshot = Json.CloneObject(args);
            var server = route.Connection.Server;
            var authorization = await authorizer.AuthorizeAsync(new ToolRequest
            {
                ServerId = server.Id, ToolName = route.OriginalName, ServerFingerprint = route.Connection.Fingerprint,
                SchemaFingerprint = route.SchemaFingerprint, Arguments = snapshot, Description = route.Description, InputSchema = route.InputSchema,
            }, cancellation, observer);
            observer?.Dispatched?.Invoke();

            // Nothing asynchronous may run between this check and the request.
            authorization.Check();
            lock (gate)
            {
                if (!routes.TryGetValue(name, out var current) || current != route || route.Connection.Client == null) throw new PermissionException("permission_cancelled", "MCP route changed before dispatch.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(timeoutMs);
            var arguments = snapshot.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));
            CallToolResult result;
            try
            {
                result = await WhenCancelled(route.Connection.Client!.CallToolAsync(new CallToolRequestParams { Name = route.OriginalName, Arguments = arguments }, timeout.Token).AsTask(), timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException($"MCP tool call timed out after {timeoutMs / 1000} seconds.");
            }

            return Convert(result, route.OriginalName);
        }

        /// <summary>
        /// Converts a tool result for the model: text blocks, embedded text resources, and structured content become
        /// text; images are checked like attachments; other blocks are kept as JSON text.
        /// </summary>
        private static ToolResult Convert(CallToolResult result, string toolName)
        {
            var text = new List<string>();
            var images = new JsonArray();
            foreach (var content in result.Content)
            {
                if (content is TextContentBlock block) text.Add(block.Text);
                else if (content is ImageContentBlock image) images.Add(new JsonObject { ["name"] = $"{toolName} result", ["dataUrl"] = $"data:{image.MimeType};base64,{Encoding.ASCII.GetString(image.Data.ToArray())}" });
                else if (content is EmbeddedResourceBlock embedded && embedded.Resource is TextResourceContents resource) text.Add(resource.Text);
                else text.Add(JsonSerializer.Serialize(content, McpJsonUtilities.DefaultOptions));
            }

            if (result.StructuredContent != null) text.Add(JsonSerializer.Serialize(result.StructuredContent, McpJsonUtilities.DefaultOptions));
            var checkedImages = Images.Validate(images);
            var output = string.Join("\n", text);
            if (output.Length == 0) output = checkedImages.Count > 0 ? "Image result" : "Tool completed without text output.";
            return new ToolResult { Text = output, Images = checkedImages, IsError = result.IsError == true };
        }

        /// <summary>Ends every session and stops every server process. Never throws; the registry is then empty.</summary>
        public async Task CloseAsync()
        {
            List<Connection> all;
            lock (gate)
            {
                all = connections.ToList();
                connections.Clear();
                routes.Clear();
                definitions.Clear();
            }

            await Task.WhenAll(all.Select(CloseConnectionAsync));
        }

        /// <summary>
        /// Disposes a connection's client, then gives a stdio server a moment to exit on its own (its input is closed)
        /// before its whole process tree is ended.
        /// </summary>
        private static async Task CloseConnectionAsync(Connection connection)
        {
            var client = connection.Client;
            connection.Client = null;
            try { if (client != null) await client.DisposeAsync(); }
            catch (Exception) { /* Closing is best effort. */ }

            var process = connection.Process;
            connection.Process = null;
            if (process == null) return;
            try
            {
                try { process.StandardInput.Close(); } catch (Exception) { /* Already closed. */ }
                if (!await Task.Run(() => process.WaitForExit(1000)))
                {
                    var tree = ProcessTree.Descendants(process.Id);
                    tree.Insert(0, process.Id);
                    ProcessTree.Kill(tree);
                }
            }
            catch (Exception) { /* The process already ended. */ }
            finally
            {
                process.Dispose();
            }
        }

        /// <summary>
        /// Creates the client transport for a server, resolving placeholders first. A stdio server is started here,
        /// directly and without a shell; HTTP and SSE use the SDK transport with the configured headers on every request.
        /// </summary>
        private IClientTransport CreateTransport(Connection connection)
        {
            var server = connection.Server;
            if (server.Transport != "stdio")
            {
                var headers = server.Headers.ToDictionary(pair => pair.Key, pair => Resolve(pair.Value));
                return new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(Resolve(server.Url!)), Name = server.Id, AdditionalHeaders = headers,
                    TransportMode = server.Transport == "sse" ? HttpTransportMode.Sse : HttpTransportMode.StreamableHttp,
                    ConnectionTimeout = TimeSpan.FromMilliseconds(Math.Min(timeoutMs, DiscoveryLimitMs)),
                });
            }

            // Resolve the command line, the folder, and the environment.
            var cwd = server.Cwd != null ? Path.GetFullPath(Resolve(server.Cwd)) : workspace ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var command = ResolveCommand(Resolve(server.Command!), cwd);
            var info = new ProcessStartInfo(command, WindowsArguments(server.Args.Select(Resolve)))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            info.EnvironmentVariables.Clear();
            foreach (var name in InheritedEnvironment)
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (value != null && !value.StartsWith("()", StringComparison.Ordinal)) info.EnvironmentVariables[name] = value;
            }

            foreach (var pair in server.Env) info.EnvironmentVariables[pair.Key] = Resolve(pair.Value);

            // Start the server and keep the end of its stderr for failure reports.
            var process = Process.Start(info) ?? throw new IOException($"Could not start {command}.");
            connection.Process = process;
            _ = Task.Run(async () =>
            {
                try
                {
                    var buffer = new char[1024];
                    int read;
                    while ((read = await process.StandardError.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    {
                        lock (connection.Errors)
                        {
                            connection.Errors.Append(buffer, 0, read);
                            if (connection.Errors.Length > ErrorTailChars) connection.Errors.Remove(0, connection.Errors.Length - ErrorTailChars);
                        }
                    }
                }
                catch (Exception) { /* The process ended. */ }
            });

            return new StreamClientTransport(process.StandardInput.BaseStream, process.StandardOutput.BaseStream);
        }

        /// <summary>
        /// Replaces <c>${workspaceFolder}</c>, <c>${env:NAME}</c>, and <c>${secret:NAME}</c> in one pass, so resolved
        /// values are never expanded again. Throws when a value is missing.
        /// </summary>
        private string Resolve(string value) => Placeholder.Replace(value, match =>
        {
            var key = match.Groups[1].Value;
            if (key == "workspaceFolder") return workspace ?? throw new InvalidOperationException("No workspace folder is open.");
            if (key.StartsWith("env:", StringComparison.Ordinal)) return Environment.GetEnvironmentVariable(key.Substring(4)) ?? throw new InvalidOperationException($"Missing env value: {key.Substring(4)}");
            return getSecret(key.Substring(7)) ?? throw new InvalidOperationException($"Missing secret value: {key.Substring(7)}");
        });

        /// <summary>
        /// Finds the executable of a stdio server the way it starts without a shell: a path is resolved against the
        /// working directory, and a bare name is looked up on PATH. A name without an extension means its
        /// <c>.exe</c>. Batch files are refused, because Windows can only run them through cmd.exe.
        /// </summary>
        internal static string ResolveCommand(string command, string cwd)
        {
            var extension = Path.GetExtension(command);
            if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{command} is a batch file, which needs a shell. MCP servers start without one; to use cmd.exe explicitly, set command to \"cmd\" and args to [\"/c\", \"{Path.GetFileNameWithoutExtension(command)}\", ...].");
            }

            var file = extension.Length == 0 ? command + ".exe" : command;
            var folders = command.IndexOfAny(new[] { '\\', '/' }) >= 0 || Path.IsPathRooted(command)
                ? new[] { cwd }
                : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var folder in folders)
            {
                string candidate;
                try { candidate = Path.GetFullPath(Path.Combine(folder.Trim().Trim('"'), file)); }
                catch (Exception error) when (error is ArgumentException || error is NotSupportedException || error is PathTooLongException) { continue; }
                if (File.Exists(candidate)) return candidate;
            }

            throw new InvalidOperationException($"Command not found: {command}. MCP servers start without a shell, so only executables are found; for npx or other scripts, set command to \"cmd\" and args to [\"/c\", \"{command}\", ...].");
        }

        /// <summary>Joins arguments into a Windows command line that the C runtime splits back into the same vector.</summary>
        internal static string WindowsArguments(IEnumerable<string> args) => string.Join(" ", args.Select(arg =>
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;

            // Backslashes are literal unless they precede a quote, so double those runs and escape the quote.
            var quoted = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
                backslashes = 0;
            }

            return quoted.Append('\\', backslashes * 2).Append('"').ToString();
        }));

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
    }
}
