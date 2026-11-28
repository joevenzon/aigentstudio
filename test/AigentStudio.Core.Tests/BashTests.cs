using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    /// <summary>
    /// The built-in Bash tool: discovery, quoting, output normalization, and the persistent headless shell. Shell
    /// tests run the real Git for Windows found on this machine with the real approval manager; without Git Bash
    /// they pass without running.
    /// </summary>
    public class BashTests : IDisposable
    {
        private readonly string directory = TestData.TempDirectory();
        private readonly string workspace;
        private readonly AuthorizationState state;
        private readonly ApprovalManager manager;
        private readonly BashSessions sessions;
        private readonly List<string> notices = new List<string>();
        private readonly BashSource? source;

        public BashTests()
        {
            workspace = Path.Combine(directory, "workspace");
            Directory.CreateDirectory(workspace);
            source = Bash.Discover(true, "", workspace).Source;

            // Every call is allowed by policy unless a test changes it.
            state = new AuthorizationState { Workspace = workspace, Engine = new PermissionEngine(JsonValue.Create("allow")), Revision = "allow" };
            if (source != null) state.Sources[Bash.SourceKey] = source.Fingerprint;
            manager = new ApprovalManager(() => state, _ => { }, (_, _) => { });
            sessions = new BashSessions((chat, text) => { lock (notices) notices.Add($"{chat}: {text}"); }) { InterruptGraceMs = 1500 };
        }

        public void Dispose()
        {
            sessions.Dispose();
            manager.Dispose();

            // Killed shells release their working directory a moment later.
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(directory, true); return; }
                catch (IOException) when (attempt < 50) { Thread.Sleep(100); }
            }
        }

        private BashToolRegistry Tool(string chat = "chat", int timeoutMs = 20000) =>
            new BashToolRegistry(sessions, chat, source!, manager.ForTurn(chat, Part.NewId(), () => PermissionModes.Normal), timeoutMs);

        private static Task<ToolResult> Run(BashToolRegistry tool, string command, int? timeoutMs = null, CancellationToken cancellation = default)
        {
            var args = new JsonObject { ["command"] = command };
            if (timeoutMs != null) args["timeout_ms"] = timeoutMs;
            return tool.CallAsync("bash", args, cancellation);
        }

        // ----- Pure helpers -----

        [Fact]
        public void QuotingKeepsSourceOnOneAsciiLine()
        {
            Assert.Equal("$'echo \\'a\\\\b\\' \\xc3\\xa9\\x0aecho \\x09done'", Bash.Quote("echo 'a\\b' é\necho \tdone"));
            var envelope = Bash.Envelope("x\ny", "__S", "__E");
            Assert.Single(envelope.Split('\n'), line => line.Length > 0);
            Assert.All(envelope, c => Assert.True(c < 0x7f));
        }

        [Fact]
        public void TerminalControlsAreRemovedAcrossChunks()
        {
            var text = new TerminalText();
            var output = text.Push("a\x1b[31mred\x1b[") + text.Push("0m\r") + text.Push("\nb\x1b]0;tit") + text.Push("le\u0007c\r") + text.Finish();
            Assert.Equal("ared\nbc\n", output);
        }

        [Fact]
        public void PathsConvertAndCompare()
        {
            Assert.Equal(@"C:\Users\x y", Bash.WindowsPath("C:/Users/x y"));
            Assert.Equal(@"\\server\share", Bash.WindowsPath("//server/share"));
            Assert.Equal("/usr/bin", Bash.WindowsPath("/usr/bin"));
            Assert.True(Bash.SameDirectory(@"c:\Work\", @"C:\work"));
        }

        [Fact]
        public async Task ObserverCallbacksRunOnTheCallersScheduler()
        {
            if (source == null) return;

            // The chat host runs on an exclusive scheduler; every callback of a call that starts a shell must too.
            var scheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
            var callbacks = new List<(string Name, bool OnScheduler)>();
            void Record(string name) => callbacks.Add((name, TaskScheduler.Current == scheduler));
            var observer = new CallObserver { Waiting = _ => Record("waiting"), Decision = _ => Record("decision"), Dispatched = () => Record("dispatched") };

            state.Engine = new PermissionEngine(JsonValue.Create("ask"));
            manager.SetMode("chat", PermissionModes.Always);
            var result = await Task.Factory.StartNew(() => Tool().CallAsync("bash", new JsonObject { ["command"] = "echo ok" }, CancellationToken.None, observer),
                CancellationToken.None, TaskCreationOptions.None, scheduler).Unwrap();

            Assert.Contains("ok", result.Text);
            Assert.Contains(callbacks, callback => callback.Name == "dispatched");
            Assert.All(callbacks, callback => Assert.True(callback.OnScheduler, $"{callback.Name} ran off the scheduler"));
        }

        [Fact]
        public void DiscoveryAcceptsOnlyGitForWindowsLayouts()
        {
            // A fake install: bin\bash.exe next to cmd\git.exe and usr\bin\bash.exe.
            var git = Path.Combine(directory, "Programs", "Git");
            foreach (var file in new[] { @"bin\bash.exe", @"cmd\git.exe", @"usr\bin\bash.exe", @"git-bash.exe" })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(git, file))!);
                File.WriteAllText(Path.Combine(git, file), "");
            }

            // Found from the standard per-user folder and from a PATH entry.
            string? Env(string name) => name == "LOCALAPPDATA" ? directory : null;
            var found = Bash.Discover(true, "", workspace, Env).Source;
            Assert.Equal(Path.Combine(git, "bin", "bash.exe"), found?.ShellPath);
            Assert.Equal(workspace, found?.InitialDirectory);
            Assert.Equal(found?.ShellPath, Bash.Discover(true, "", workspace, name => name == "PATH" ? Path.Combine(git, "cmd") : null).Source?.ShellPath);

            // Launchers, incomplete layouts, relative overrides, and missing prerequisites are refused.
            Assert.Null(Bash.Discover(true, Path.Combine(git, "git-bash.exe"), workspace, Env).Source);
            Assert.Null(Bash.Discover(true, Path.Combine(git, "usr", "bin", "bash.exe"), workspace, Env).Source);
            Assert.Null(Bash.Discover(true, @"bin\bash.exe", workspace, Env).Source);
            Assert.Contains("Disabled", Bash.Discover(false, "", workspace, Env).Status);
            Assert.Null(Bash.Discover(true, "", null, Env).Source);
            File.Delete(Path.Combine(git, "cmd", "git.exe"));
            Assert.Null(Bash.Discover(true, "", workspace, Env).Source);

            // The fingerprint changes with the workspace.
            File.WriteAllText(Path.Combine(git, "cmd", "git.exe"), "");
            var other = Path.Combine(directory, "other");
            Assert.NotEqual(found!.Fingerprint, Bash.Discover(true, "", other, Env).Source!.Fingerprint);
        }

        [Fact]
        public void BashSettingsAreValidated()
        {
            Assert.Throws<ConfigurationException>(() => SettingsRules.Parse(TestData.Obj("""{"bashPath":"bin\\bash.exe"}"""), true));
            var settings = SettingsRules.Parse(TestData.Obj("""{"bashEnabled":false,"bashPath":"C:\\Git\\bin\\bash.exe"}"""), true);
            Assert.False(settings.BashEnabled);
            Assert.Equal(@"C:\Git\bin\bash.exe", settings.BashPath);
        }

        // ----- Real shell -----

        [Fact]
        public async Task ShellStatePersistsAcrossCallsAndOutputIsCombined()
        {
            if (source == null) return;
            var tool = Tool();

            // cd, exports, and functions survive into a later call; quoting and multiline source run as one call.
            Directory.CreateDirectory(Path.Combine(workspace, "sub dir"));
            var first = await Run(tool, "cd 'sub dir'\nexport GREETING=\"it's é\"\ngreet() { echo \"fn $1\"; }\necho out; echo err >&2");
            Assert.False(first.IsError, first.Summary + first.Text);
            Assert.Equal("out\nerr\n", first.Text);
            Assert.StartsWith("Bash status: completed; exit code: 0.", first.Summary);

            var second = await Run(Tool(), "echo \"$GREETING\"; greet x");
            Assert.Equal("it's é\nfn x\n", second.Text);

            // Nonzero exits are errors with the code; text resembling a marker does not end the call.
            var failed = await Run(tool, "echo '\n__AIGENT_00 0 /'; (exit 3)");
            Assert.True(failed.IsError);
            Assert.StartsWith("Bash status: completed; exit code: 3.", failed.Summary);
            Assert.Contains("__AIGENT_00 0 /", failed.Text);
        }

        [Fact]
        public async Task StdinIsEmptyAndOutputIsBounded()
        {
            if (source == null) return;
            sessions.CaptureChars = 1000;

            // A reader of stdin sees end of file instead of the shell's next command.
            var read = await Run(Tool(), "cat; echo done");
            Assert.Equal("done\n", read.Text);

            // Large output is truncated in memory but fully drained, so the call still completes.
            var large = await Run(Tool(), "for i in $(seq 1 20000); do echo line$i; done; echo end >&2");
            Assert.False(large.IsError);
            Assert.Equal(1000, large.Text.Length);
            Assert.Contains("truncated", large.Summary);
        }

        [Fact]
        public async Task TimeoutAndStopEndTheCommandButKeepTheShell()
        {
            if (source == null) return;
            var tool = Tool();
            await Run(tool, "export KEEP=1");

            // A child process is ended; the shell reports idle and keeps its state.
            var watch = Stopwatch.StartNew();
            var timedOut = await Run(tool, "sleep 30; echo late", timeoutMs: 500);
            Assert.True(watch.ElapsedMilliseconds < 10000);
            Assert.StartsWith("Bash status: timeout;", timedOut.Summary);
            Assert.DoesNotContain("late", timedOut.Text);
            Assert.DoesNotContain("discarded", timedOut.Summary);

            using var stop = new CancellationTokenSource(500);
            var stopped = await Run(tool, "sleep 30", cancellation: stop.Token);
            Assert.StartsWith("Bash status: interrupted;", stopped.Summary);
            Assert.Equal("permission_cancelled", stopped.Outcome);
            Assert.Equal("1\n", (await Run(tool, "echo $KEEP")).Text);
            Assert.Empty(notices);
        }

        [Fact]
        public async Task BusyOrExitedShellsAreDiscardedWithoutReplay()
        {
            if (source == null) return;
            var tool = Tool();
            await Run(tool, "export KEEP=1");

            // Even a builtin loop stops on interrupt, and the shell stays.
            var loop = await Run(tool, "while :; do :; done; echo after", timeoutMs: 300);
            Assert.StartsWith("Bash status: timeout;", loop.Summary);
            Assert.Equal("", loop.Text);
            Assert.DoesNotContain("discarded", loop.Summary);

            // A command that ignores SIGINT cannot be stopped without the shell, so the shell is discarded.
            loop = await Run(tool, "trap '' INT; while :; do :; done", timeoutMs: 300);
            Assert.StartsWith("Bash status: timeout; exit code: unknown.", loop.Summary);
            Assert.Contains("discarded", loop.Summary);
            Assert.Equal("\n", (await Run(tool, "echo $KEEP")).Text);

            // exit ends the shell; the next call starts a fresh one.
            var exited = await Run(tool, "export KEEP=2; exit 5");
            Assert.StartsWith("Bash status: closed; exit code: unknown.", exited.Summary);
            Assert.True(exited.IsError);
            Assert.Equal("\n", (await Run(tool, "echo $KEEP")).Text);
        }

        [Fact]
        public async Task DecisionsBindTheShellAndDeniedCallsStartNothing()
        {
            if (source == null) return;

            // A denied call starts no shell, so a reset reports nothing lost.
            state.Engine = new PermissionEngine(TestData.Obj("""{"@builtin/bash":"deny"}"""));
            state.Revision = "deny";
            await Assert.ThrowsAsync<PermissionException>(() => Run(Tool(), "echo hi"));
            sessions.Reset("chat");
            Assert.Empty(notices);

            // Approval cards carry the shell context, and chats have separate shells.
            JsonObject? context = null;
            state.Engine = new PermissionEngine(JsonValue.Create("allow"));
            state.Revision = "allow";
            var spy = new SpyAuthorizer(request => context = request.Source!.Context);
            var first = new BashToolRegistry(sessions, "chat", source, spy, 20000);
            await Run(first, "export ONLY=chat");
            Assert.True(context!["startupRequired"]!.GetValue<bool>());
            await Run(first, "true");
            Assert.False(context!["startupRequired"]!.GetValue<bool>());
            Assert.True(Bash.SameDirectory(workspace, context["currentDirectory"]!.GetValue<string>()));
            Assert.Equal("\n", (await Run(Tool("other"), "echo $ONLY")).Text);

            // Reset loses the state and changes the generation.
            var generation = context["generation"]!.GetValue<string>();
            Assert.True(sessions.Reset("chat"));
            Assert.Single(notices);
            await Run(first, "echo $ONLY");
            Assert.NotEqual(generation, context["generation"]!.GetValue<string>());
        }

        /// <summary>Allows every call and records each request.</summary>
        private sealed class SpyAuthorizer : IToolAuthorizer, IAuthorization
        {
            private readonly Action<ToolRequest> seen;
            public SpyAuthorizer(Action<ToolRequest> seen) { this.seen = seen; }

            public Task<IAuthorization> AuthorizeAsync(ToolRequest request, CancellationToken cancellation, CallObserver? observer = null)
            {
                seen(request);
                return Task.FromResult<IAuthorization>(this);
            }

            public void Check() { }
        }
    }
}
