using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    /// <summary>MCP server configuration and the stdio client, ported from the reference MCP tests.</summary>
    public class McpTests
    {
        /// <summary>An authorizer that accepts every server and call, for tests of the transport itself.</summary>
        private sealed class AllowAll : IServerAuthorizer, IAuthorization
        {
            public readonly List<ToolRequest> Requests = new List<ToolRequest>();
            public Task AcceptServerAsync(string serverId, string fingerprint, JsonObject display, CancellationToken cancellation) => Task.CompletedTask;
            public void CheckServer(string serverId, string fingerprint) { }
            public void Check() { }

            public Task<IAuthorization> AuthorizeAsync(ToolRequest request, CancellationToken cancellation, CallObserver? observer = null)
            {
                Requests.Add(request);
                return Task.FromResult<IAuthorization>(this);
            }
        }

        private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "mcp-fixture-server.ps1");

        /// <summary>A stdio server entry that runs the PowerShell fixture, with extra fields from <paramref name="extra"/>.</summary>
        private static JsonObject FixtureServer(string extra = "") => TestData.Obj(
            $"{{\"command\":\"powershell\",\"args\":[\"-NoProfile\",\"-NonInteractive\",\"-ExecutionPolicy\",\"Bypass\",\"-File\",{System.Text.Json.JsonSerializer.Serialize(Fixture)}]{extra}}}");

        [Fact]
        public void AcceptsNamedServersAndInfersTransports()
        {
            var raw = TestData.Obj("{\"time\":{\"command\":\"uvx\",\"args\":[\"mcp-server-time\"]},\"remote\":{\"url\":\"https://example.com/mcp\",\"headers\":{\"Authorization\":\"Bearer ${secret:token}\"}},\"events\":{\"type\":\"sse\",\"url\":\"https://example.com/sse\",\"enabled\":false}}");
            var servers = McpServers.Validate(raw);

            Assert.Equal(new[] { "time:stdio", "remote:http", "events:sse" }, servers.Select(server => $"{server.Id}:{server.Transport}"));
            Assert.Equal(new[] { "mcp-server-time" }, servers[0].Args);
            Assert.False(servers[2].Enabled);
            Assert.Equal("Bearer ${secret:token}", servers[1].Headers["Authorization"]);

            // The entries are copies: changing them leaves the settings unchanged.
            servers[0].Raw["args"]!.AsArray().Add("changed");
            Assert.Equal("[\"mcp-server-time\"]", raw["time"]!["args"]!.ToJsonString());
        }

        [Fact]
        public void RejectsInvalidShapesAndFields()
        {
            foreach (var json in new[]
            {
                "null", "\"invalid\"", "[]", "{\"time\":null}", "{\"bad name\":{\"command\":\"uvx\"}}", "{\"time\":{\"command\":\"uvx\",\"unknown\":true}}",
                "{\"time\":{\"command\":\"uvx\",\"args\":\"invalid\"}}", "{\"time\":{\"command\":\"uvx\",\"type\":\"invalid\"}}",
                "{\"time\":{\"command\":\"uvx\",\"url\":\"https://example.com\"}}", "{\"time\":{\"url\":\"file:///private\"}}",
                "{\"time\":{\"url\":\"https://user:pass@example.com\"}}", "{\"time\":{\"command\":\"uvx\",\"env\":{\"TOKEN\":123}}}",
                "{\"time\":{\"command\":\"uvx\",\"enabled\":\"false\"}}", "{\"time\":{\"command\":\" \"}}",
            })
            {
                Assert.Throws<ConfigurationException>(() => McpServers.Validate(JsonNode.Parse(json)));
            }

            var many = new JsonObject();
            for (var i = 0; i < 51; i++) many[$"s{i}"] = new JsonObject { ["command"] = "uvx" };
            Assert.Contains("up to 50", Assert.Throws<ConfigurationException>(() => McpServers.Validate(many)).Message);
        }

        [Fact]
        public void SettingsReportInvalidServersAndKeepTheDefault()
        {
            var problems = new List<string>();
            var settings = SettingsRules.Parse(TestData.Obj("{\"mcpServers\":{\"x\":{\"url\":\"file:///private\"}}}"), false, problems);
            Assert.Empty(settings.McpServers);
            Assert.Contains(problems, problem => problem.StartsWith("mcpServers:", StringComparison.Ordinal));
            Assert.Throws<ConfigurationException>(() => SettingsRules.Parse(TestData.Obj("{\"mcpServers\":{\"x\":{\"url\":\"file:///private\"}}}"), true));
        }

        [Fact]
        public void ToolAliasesAvoidCollisionsAndFitFunctionNames()
        {
            Assert.NotEqual(McpServers.ToolAlias("one", "a.b"), McpServers.ToolAlias("one", "a_b"));
            Assert.Matches("^[A-Za-z0-9_-]{1,64}$", McpServers.ToolAlias("one", "長い tool/name"));
            Assert.Matches("^[A-Za-z0-9_-]{1,64}$", McpServers.ToolAlias(new string('s', 60), new string('t', 60)));
            Assert.Equal(McpServers.ToolAlias("one", "echo"), McpServers.ToolAlias("one", "echo"));
        }

        [Fact]
        public void StartupDisplayShowsTheLaunchButNoSecretValues()
        {
            var server = McpServers.Validate(TestData.Obj("{\"s\":{\"command\":\"server.exe\",\"args\":[\"--token\",\"abc\",\"--api-key=xyz\",\"plain\"],\"env\":{\"KEY\":\"${secret:key}\"}},\"h\":{\"url\":\"https://example.com/mcp?key=1\",\"headers\":{\"Authorization\":\"${env:TOKEN}\"}}}"));
            var stdio = McpServers.Display(server[0], "C:\\work");
            Assert.Equal("[\"--token\",\"[redacted]\",\"--api-key=[redacted]\",\"plain\"]", stdio["arguments"]!.ToJsonString());
            Assert.Equal("C:\\work", Json.Str(stdio, "cwd"));
            Assert.Equal("[\"key\"]", stdio["credentialReferences"]!.ToJsonString());
            Assert.Equal("[\"KEY\"]", stdio["environmentNames"]!.ToJsonString());

            var http = McpServers.Display(server[1], null);
            Assert.Equal("https://example.com/mcp?[redacted]", Json.Str(http, "endpoint"));
            Assert.Equal("[\"Authorization\"]", http["headerNames"]!.ToJsonString());
            Assert.DoesNotContain("key=1", http.ToJsonString());
        }

        [Fact]
        public void FingerprintsChangeWithTheConfigurationAndTheWorkspace()
        {
            var a = McpServers.Validate(TestData.Obj("{\"s\":{\"command\":\"a.exe\"}}"))[0];
            var b = McpServers.Validate(TestData.Obj("{\"s\":{\"command\":\"b.exe\"}}"))[0];
            Assert.Equal(McpServers.Fingerprint(a, "C:\\one"), McpServers.Fingerprint(a, "C:\\one"));
            Assert.NotEqual(McpServers.Fingerprint(a, "C:\\one"), McpServers.Fingerprint(b, "C:\\one"));
            Assert.NotEqual(McpServers.Fingerprint(a, "C:\\one"), McpServers.Fingerprint(a, "C:\\two"));
        }

        [DllImport("shell32.dll", SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string commandLine, out int count);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        /// <summary>Splits a command line like the C runtime does, after a dummy program name.</summary>
        private static string[] Split(string arguments)
        {
            var pointer = CommandLineToArgvW("program " + arguments, out var count);
            try { return Enumerable.Range(1, count - 1).Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size))!).ToArray(); }
            finally { LocalFree(pointer); }
        }

        [Fact]
        public void ArgumentsSurviveTheWindowsCommandLine()
        {
            var args = new[] { "plain", "", "two words", "quote\"inside", "trailing\\", "C:\\path with space\\", "back\\\\\"slash", "tab\there", "&|<>^%" };
            Assert.Equal(args, Split(McpToolRegistry.WindowsArguments(args)));
        }

        [Fact]
        public void CommandsAreFoundWithoutAShell()
        {
            var cwd = Path.GetTempPath();
            Assert.EndsWith("cmd.exe", McpToolRegistry.ResolveCommand("cmd", cwd), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("needs a shell", Assert.Throws<InvalidOperationException>(() => McpToolRegistry.ResolveCommand("npx.cmd", cwd)).Message);
            Assert.Contains("Command not found", Assert.Throws<InvalidOperationException>(() => McpToolRegistry.ResolveCommand("no-such-command-aigent", cwd)).Message);
        }

        [Fact]
        public async Task StdioServersListPaginatedToolsAndResolvePlaceholders()
        {
            Environment.SetEnvironmentVariable("AIGENT_TEST_ENV", "environment");
            Environment.SetEnvironmentVariable("AIGENT_TEST_HIDDEN", "leaked");
            var workspace = Path.GetTempPath().TrimEnd('\\');
            var servers = McpServers.Validate(new JsonObject { ["fixture"] = FixtureServer(",\"env\":{\"TEST_MCP_SECRET\":\"${secret:test}\",\"TEST_MCP_ENV\":\"${env:AIGENT_TEST_ENV}\"}") });
            var authorizer = new AllowAll();
            var registry = new McpToolRegistry(servers, 20000, name => name == "test" ? "secret-value" : null, workspace, authorizer);
            var statuses = new List<string>();
            try
            {
                await registry.ConnectAsync(CancellationToken.None, (_, status) => statuses.Add(status));
                Assert.Equal("2 tools ready", statuses.Last());
                Assert.Equal(new[] { "echo", "environment" }, registry.Catalog.Select(tool => tool.Label));
                Assert.All(registry.Catalog, tool => Assert.Equal("MCP / fixture", tool.Group));

                // Calls use the server's own tool name and the exact argument snapshot.
                var echo = await registry.CallAsync(McpServers.ToolAlias("fixture", "echo"), TestData.Obj("{\"value\":\"hello MCP\"}"), CancellationToken.None);
                Assert.Equal("hello MCP", echo.Text);
                Assert.Equal("echo", authorizer.Requests.Single().ToolName);
                Assert.Equal("fixture", authorizer.Requests.Single().ServerId);

                // Placeholders resolve; other variables of the host are not inherited; the workspace is the default folder.
                var environment = await registry.CallAsync(McpServers.ToolAlias("fixture", "environment"), new JsonObject(), CancellationToken.None);
                Assert.Equal($"secret-value:environment::{workspace}", environment.Text);
                await Assert.ThrowsAsync<ArgumentException>(() => registry.CallAsync("nonexistent", new JsonObject(), CancellationToken.None));
            }
            finally
            {
                Environment.SetEnvironmentVariable("AIGENT_TEST_ENV", null);
                Environment.SetEnvironmentVariable("AIGENT_TEST_HIDDEN", null);
                await registry.CloseAsync();
            }

            Assert.Empty(registry.Definitions);
        }

        [Fact]
        public async Task FailedServersAreReportedAndDisabledServersDoNotStart()
        {
            var servers = McpServers.Validate(TestData.Obj("{\"disabled\":{\"command\":\"invalid\",\"enabled\":false},\"missing\":{\"command\":\"${secret:missing}\"},\"absent\":{\"command\":\"no-such-command-aigent\"}}"));
            var registry = new McpToolRegistry(servers, 5000, _ => null, null, new AllowAll());
            var statuses = new Dictionary<string, string>();
            await registry.ConnectAsync(CancellationToken.None, (id, status) => statuses[id] = status);

            Assert.Empty(registry.Definitions);
            Assert.False(statuses.ContainsKey("disabled"));
            Assert.Equal("Unavailable: Missing secret value: missing", statuses["missing"]);
            Assert.StartsWith("Unavailable: Command not found", statuses["absent"]);
            await registry.CloseAsync();
        }

        [Fact]
        public async Task CancellationStopsAServerThatNeverAnswers()
        {
            // A server that never answers initialize.
            var servers = McpServers.Validate(TestData.Obj("{\"silent\":{\"command\":\"powershell\",\"args\":[\"-NoProfile\",\"-Command\",\"Start-Sleep 60\"]}}"));
            var registry = new McpToolRegistry(servers, 30000, _ => null, null, new AllowAll());
            using var cancel = new CancellationTokenSource(500);
            var started = DateTime.UtcNow;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.ConnectAsync(cancel.Token, (_, _) => { }));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
            await registry.CloseAsync();
        }
    }
}
