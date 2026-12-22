using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    /// <summary>
    /// Built-in file tools with real files, real ripgrep (from PATH), and the real approval manager. Each test gets a
    /// workspace folder and a sibling folder outside it.
    /// </summary>
    public class FileToolsTests : IDisposable
    {
        private readonly string directory = TestData.TempDirectory();
        private readonly string workspace, outside;
        private readonly AuthorizationState state;
        private readonly ApprovalManager manager;
        private readonly List<FileToolRegistry> registries = new List<FileToolRegistry>();

        public FileToolsTests()
        {
            workspace = Path.Combine(directory, "workspace");
            outside = Path.Combine(directory, "sibling");
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(outside);
            state = new AuthorizationState { Workspace = workspace, Sources = new Dictionary<string, string> { [FileToolRegistry.SourceKey] = FileToolRegistry.Fingerprint(workspace) } };
            SetPolicy("\"allow\"");
            manager = new ApprovalManager(() => state, _ => { }, (_, _) => { });
        }

        public void Dispose()
        {
            foreach (var registry in registries) registry.CloseAsync().Wait();
            manager.Dispose();

            // Remove links first so the recursive delete never reaches through them.
            foreach (var link in Directory.GetDirectories(workspace).Where(path => new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))) Directory.Delete(link);
            Directory.Delete(directory, true);
        }

        private void SetPolicy(string json)
        {
            var policy = JsonNode.Parse(json);
            state.Engine = new PermissionEngine(policy);
            state.Revision = PermissionEngine.PolicyRevision(policy);
        }

        private FileToolRegistry Registry(string mode = PermissionModes.Normal, int timeoutMs = 5000, string turn = "turn")
        {
            var registry = new FileToolRegistry(workspace, manager.ForTurn("chat", turn, () => mode), timeoutMs);
            registries.Add(registry);
            return registry;
        }

        private Task<ToolResult> Call(string name, string args = "{}", FileToolRegistry? registry = null, CancellationToken cancellation = default, CallObserver? observer = null) =>
            (registry ?? Registry()).CallAsync(name, TestData.Obj(args), cancellation, observer);

        private static string Arg(string value) => System.Text.Json.JsonSerializer.Serialize(value);

        private string ReadText(string relative) => Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(workspace, relative)));

        private static async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 500; i++)
            {
                if (condition()) return;
                await Task.Delay(5);
            }
            throw new TimeoutException("The file tool did not reach the expected state.");
        }

        private static void Junction(string link, string target)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            process.WaitForExit();
            Assert.True(Directory.Exists(link), "Could not create a junction.");
        }

        [Fact]
        public async Task ToolsPreserveAtomicEditsTextPaginationImagesAndDirectoryResults()
        {
            var registry = Registry();
            Assert.Equal(new[] { "read", "edit", "write", "grep", "find", "ls" }, registry.Catalog.Select(tool => tool.Name));

            // Write keeps a byte order mark and CRLF; read pages by line.
            await Call("write", "{\"path\":\"sub/text\",\"content\":\"\\ufeffone\\r\\ntwo\\r\\nthree\"}", registry);
            Assert.Matches(@"(?s)^two\r\n\n\[Truncated.*Next offset: 3", (await Call("read", "{\"path\":\"sub/text\",\"offset\":2,\"limit\":1}", registry)).Text);

            // All old texts match the original, so "two" refers to the original second line.
            await Call("edit", "{\"path\":\"sub/text\",\"edits\":[{\"oldText\":\"one\",\"newText\":\"two\"},{\"oldText\":\"two\",\"newText\":\"next\"}]}", registry);
            Assert.Equal("\ufefftwo\r\nnext\r\nthree", ReadText("sub/text"));

            // A failed edit leaves the original intact and no temporary files.
            var failed = await Assert.ThrowsAnyAsync<Exception>(() => Call("edit", "{\"path\":\"sub/text\",\"edits\":[{\"oldText\":\"missing\",\"newText\":\"\"}]}", registry));
            Assert.Contains("not found", failed.Message);
            Assert.Equal("\ufefftwo\r\nnext\r\nthree", (await Call("read", $"{{\"path\":{Arg(Path.Combine(workspace, "sub", "text"))}}}", registry)).Text);
            Assert.Equal(new[] { "text" }, Directory.GetFileSystemEntries(Path.Combine(workspace, "sub")).Select(Path.GetFileName));
            Assert.Contains("sub/", (await Call("ls", "{}", registry)).Text);
            Assert.Contains("sub/text", (await Call("find", "{\"pattern\":\"*\"}", registry)).Text);

            // Images come back intact, whatever their extension; other binary content is refused.
            File.WriteAllBytes(Path.Combine(workspace, "image.dat"), Convert.FromBase64String(TestData.Png.Split(',')[1]));
            var image = await Call("read", "{\"path\":\"image.dat\"}", registry);
            Assert.Equal(TestData.Png, image.Images[0].DataUrl);
            Assert.Equal("image.dat", image.Images[0].Name);
            File.WriteAllBytes(Path.Combine(workspace, "unsupported.bmp"), new byte[] { (byte)'B', (byte)'M', 0, 0 });
            Assert.Contains("binary", (await Assert.ThrowsAnyAsync<Exception>(() => Call("read", "{\"path\":\"unsupported.bmp\"}", registry))).Message);
        }

        [Fact]
        public async Task EditRefusesAmbiguousAndIntersectingReplacementsAndReportsLines()
        {
            File.WriteAllText(Path.Combine(workspace, "text"), "aa\nb\nc\n");
            Assert.Contains("ambiguous", (await Assert.ThrowsAnyAsync<Exception>(() => Call("edit", "{\"path\":\"text\",\"edits\":[{\"oldText\":\"a\",\"newText\":\"x\"}]}"))).Message);
            Assert.Contains("intersect", (await Assert.ThrowsAnyAsync<Exception>(() => Call("edit", "{\"path\":\"text\",\"edits\":[{\"oldText\":\"aa\\nb\",\"newText\":\"x\"},{\"oldText\":\"b\\nc\",\"newText\":\"y\"}]}"))).Message);

            var result = await Call("edit", "{\"path\":\"text\",\"edits\":[{\"oldText\":\"c\\n\",\"newText\":\"C\\nD\\n\"}]}");
            Assert.Equal("Edited text: 1 replacements applied.\nChanged locations (resulting file):\n- text:3", result.Text);
            Assert.Equal("aa\nb\nC\nD\n", ReadText("text"));
        }

        [Fact]
        public async Task EditMatchesEitherLineEndingAndKeepsEachRegionsEndings()
        {
            string Edit(string oldText, string newText) =>
                $"{{\"path\":\"text\",\"edits\":[{{\"oldText\":{Arg(oldText)},\"newText\":{Arg(newText)}}}]}}";
            async Task<string> Apply(string content, string oldText, string newText)
            {
                File.WriteAllText(Path.Combine(workspace, "text"), content);
                await Call("edit", Edit(oldText, newText));
                return ReadText("text");
            }

            Assert.Equal("x\r\ny\r\nc\r\n", await Apply("a\r\nb\r\nc\r\n", "a\nb\n", "x\ny\n"));
            Assert.Equal("a\r\nc1\r\nc2\r\n", await Apply("a\r\nc\r\n", "c", "c1\nc2"));
            Assert.Equal("a\nB\nC\n", await Apply("a\nb\nc\n", "b\r\nc", "B\r\nC"));
            Assert.Equal("one\ntwo\n3\r\n4\r\n", await Apply("one\ntwo\nthree\r\nfour\r\n", "three\nfour", "3\n4"));

            // An exact match wins; without one, two line-ending variants are ambiguous.
            Assert.Equal("r\np\r\nq\n", await Apply("p\nq\np\r\nq\n", "p\nq", "r"));
            File.WriteAllText(Path.Combine(workspace, "text"), "p\r\nq\np\r\nq\n");
            Assert.Contains("ambiguous", (await Assert.ThrowsAnyAsync<Exception>(() => Call("edit", Edit("p\nq", "")))).Message);
        }

        [Fact]
        public async Task AllToolsDenyTraversalAndJunctionEscapesWithoutChangingOutsideFiles()
        {
            File.WriteAllText(Path.Combine(outside, "secret"), "outside");
            Junction(Path.Combine(workspace, "escape"), outside);

            foreach (var path in new[] { "../sibling", "escape", outside })
            {
                var file = Arg(Path.Combine(path, "secret"));
                foreach (var (name, args) in new[]
                {
                    ("read", $"{{\"path\":{file}}}"), ("write", $"{{\"path\":{file},\"content\":\"bad\"}}"),
                    ("edit", $"{{\"path\":{file},\"edits\":[{{\"oldText\":\"outside\",\"newText\":\"bad\"}}]}}"),
                    ("find", $"{{\"path\":{Arg(path)},\"pattern\":\"*\"}}"), ("ls", $"{{\"path\":{Arg(path)}}}"), ("grep", $"{{\"path\":{Arg(path)},\"pattern\":\"outside\"}}"),
                })
                {
                    var error = await Assert.ThrowsAnyAsync<Exception>(() => Call(name, args));
                    Assert.Contains("Access denied", error.Message);
                }
            }

            // Workspace-wide searches do not follow the junction either.
            Assert.Equal("0 matching lines.", (await Call("grep", "{\"pattern\":\"outside\"}")).Text);
            Assert.Equal("0 files.", (await Call("find", "{\"pattern\":\"secret\"}")).Text);
            Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "secret")));
        }

        [Fact]
        public async Task RequestsAreValidatedBeforeApprovalAndOnlyTheApprovedSnapshotRuns()
        {
            SetPolicy("\"ask\"");
            foreach (var (name, args) in new[] { ("read", "{\"path\":\"x\",\"limit\":0}"), ("ls", "{\"outside\":true}"), ("grep", "{\"pattern\":\"a\\nb\"}"), ("write", "{\"path\":\"x\",\"content\":1}") })
            {
                await Assert.ThrowsAnyAsync<ArgumentException>(() => Call(name, args));
                Assert.Empty(manager.Cards);
            }

            // Changing the caller's arguments after the request does not change the approved call.
            var args2 = TestData.Obj("{\"path\":\"approved\",\"content\":\"original\"}");
            var pending = Registry().CallAsync("write", args2, CancellationToken.None);
            await Until(() => manager.Cards.Count == 1);
            args2["content"] = "mutated";
            var card = manager.Cards[0];
            Assert.Equal("@builtin", card.ServerId);
            Assert.Equal("tool", card.Kind);
            Assert.Equal("files", card.Source!.Id);
            Assert.Equal(workspace, Json.Str(card.Source.Context, "workspaceFolder"));
            Assert.Equal("{\"content\":\"original\",\"path\":\"approved\"}", card.Arguments.ToJsonString());
            manager.Reply("chat", card.Id, "once");
            await pending;
            Assert.Equal("original", ReadText("approved"));
        }

        [Fact]
        public async Task DenialRejectionCancellationAndSourceChangesNeverWrite()
        {
            foreach (var behavior in new[] { "deny", "reject", "cancel", "source" })
            {
                SetPolicy(behavior == "deny" ? "\"deny\"" : "\"ask\"");
                state.Sources[FileToolRegistry.SourceKey] = FileToolRegistry.Fingerprint(workspace);
                using var controller = new CancellationTokenSource();
                var pending = Call("write", "{\"path\":\"target\",\"content\":\"bad\"}", Registry(turn: behavior), controller.Token);
                if (behavior != "deny")
                {
                    await Until(() => manager.Cards.Count == 1);
                    if (behavior == "cancel") controller.Cancel();
                    else
                    {
                        if (behavior == "source") state.Sources[FileToolRegistry.SourceKey] = "changed";
                        manager.Reply("chat", manager.Cards[0].Id, behavior == "reject" ? "reject" : "once");
                    }
                }

                await Assert.ThrowsAnyAsync<Exception>(() => pending);
                Assert.Empty(Directory.GetFileSystemEntries(workspace));
            }
        }

        [Fact]
        public async Task AuthorizationIsCheckedAgainAfterTheDispatchObserver()
        {
            var error = await Assert.ThrowsAsync<PermissionException>(() => Call("write", "{\"path\":\"target\",\"content\":\"bad\"}", observer: new CallObserver { Dispatched = () => manager.Invalidate() }));
            Assert.Contains("Authorization changed", error.Message);
            Assert.Empty(Directory.GetFileSystemEntries(workspace));
        }

        [Fact]
        public async Task TimeoutsExcludeApprovalWaitsAndClosingCancelsPendingApprovals()
        {
            // An approval wait longer than the execution timeout still runs the call.
            SetPolicy("\"ask\"");
            var registry = Registry(timeoutMs: 30);
            var pending = Call("write", "{\"path\":\"approved\",\"content\":\"ok\"}", registry);
            await Until(() => manager.Cards.Count == 1);
            await Task.Delay(100);
            manager.Reply("chat", manager.Cards[0].Id, "once");
            await pending;
            Assert.Equal("ok", ReadText("approved"));

            // Closing cancels a waiting call and refuses later ones.
            var waiting = Call("write", "{\"path\":\"closed\",\"content\":\"bad\"}", registry);
            await Until(() => manager.Cards.Count == 1);
            await registry.CloseAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => waiting);
            Assert.Empty(manager.Cards);
            Assert.Contains("closed", (await Assert.ThrowsAsync<PermissionException>(() => Call("read", "{\"path\":\"approved\"}", registry))).Message);
            Assert.False(File.Exists(Path.Combine(workspace, "closed")));
        }

        [Fact]
        public async Task GrepHonorsNestedIgnoresSkipsBinaryAndGitAndLimitsMatches()
        {
            Directory.CreateDirectory(Path.Combine(workspace, "sub"));
            Directory.CreateDirectory(Path.Combine(workspace, ".git"));
            File.WriteAllText(Path.Combine(workspace, ".gitignore"), "*.log\n");
            File.WriteAllText(Path.Combine(workspace, "sub", ".gitignore"), "skip.txt\n");
            File.WriteAllText(Path.Combine(workspace, "visible.txt"), "needle\nneedle\n");
            File.WriteAllText(Path.Combine(workspace, "hidden.log"), "needle");
            File.WriteAllText(Path.Combine(workspace, "sub", "skip.txt"), "needle");
            File.WriteAllText(Path.Combine(workspace, "sub", "also.log"), "needle");
            File.WriteAllText(Path.Combine(workspace, ".git", "config"), "needle");
            File.WriteAllBytes(Path.Combine(workspace, "binary"), Encoding.UTF8.GetBytes("needle\0"));

            Assert.Equal("visible.txt:1:needle\nvisible.txt:2:needle\n\n2 matching lines.", (await Call("grep", "{\"pattern\":\"needle\"}")).Text);
            Assert.Matches("(?s)1 matching lines.*global match limit", (await Call("grep", "{\"pattern\":\"needle\",\"limit\":1}")).Text);
            Assert.Equal("0 matching lines.", (await Call("grep", "{\"pattern\":\"needle\",\"path\":\"sub\"}")).Text);
            Assert.Contains("regex", (await Assert.ThrowsAnyAsync<Exception>(() => Call("grep", "{\"pattern\":\"[\"}"))).Message);

            // find includes ignored files (but never follows links).
            Assert.Contains("sub/skip.txt", (await Call("find", "{\"pattern\":\"*.txt\"}")).Text);

            // .git metadata stays hidden even when the pattern names a file inside it.
            Assert.Equal("0 files.", (await Call("find", "{\"pattern\":\"config\"}")).Text);
        }

        [Fact]
        public async Task GrepShowsContextAndPassesPatternsAndGlobsLiterally()
        {
            File.WriteAllText(Path.Combine(workspace, "a.txt"), "one\nsay \"hi\" \\ there\nthree\nfour\nfive\nsix\n");
            File.WriteAllText(Path.Combine(workspace, "b.md"), "say \"hi\" \\ there\n");

            var literal = await Call("grep", "{\"pattern\":\"\\\"hi\\\" \\\\\",\"literal\":true,\"glob\":\"*.txt\",\"context\":1}");
            Assert.Equal("a.txt-1-one\na.txt:2:say \"hi\" \\ there\na.txt-3-three\n\n1 matching lines.", literal.Text);

            var separated = await Call("grep", "{\"pattern\":\"one|six\",\"path\":\"a.txt\"}");
            Assert.Equal("a.txt:1:one\n--\na.txt:6:six\n\n2 matching lines.", separated.Text);
        }

        [Fact]
        public async Task ReadOnlyToolsSkipDefaultAsksInEveryModeWhileWritesAndSpecificAsksPrompt()
        {
            File.WriteAllText(Path.Combine(workspace, "text"), "needle");
            foreach (var policy in new[] { "\"ask\"", "{\"*\":\"ask\"}" })
            {
                SetPolicy(policy);
                foreach (var mode in new[] { PermissionModes.Normal, PermissionModes.Auto, PermissionModes.Always })
                {
                    manager.SetMode("chat", mode);
                    var methods = new List<string>();
                    var observer = new CallObserver { Decision = decision => methods.Add(decision.Method) };
                    var registry = Registry(mode, turn: $"{policy}{mode}");
                    Assert.Equal("needle", (await Call("read", "{\"path\":\"text\"}", registry, observer: observer)).Text);
                    await Call("grep", "{\"pattern\":\"needle\"}", registry, observer: observer);
                    await Call("find", "{\"pattern\":\"*\"}", registry, observer: observer);
                    await Call("ls", "{}", registry, observer: observer);
                    Assert.Equal(new[] { "read-only", "read-only", "read-only", "read-only" }, methods);
                    Assert.Empty(manager.Cards);
                }

                // Writes still ask in Normal mode.
                manager.SetMode("chat", PermissionModes.Normal);
                var pending = Call("write", "{\"path\":\"text\",\"content\":\"bad\"}", Registry(turn: $"{policy}write"));
                await Until(() => manager.Cards.Count == 1);
                manager.Reply("chat", manager.Cards[0].Id, "reject");
                await Assert.ThrowsAsync<PermissionException>(() => pending);
            }

            // A specific selector opts a read-only tool back into approval; denies still win.
            SetPolicy("{\"*\":\"ask\",\"@builtin/read\":\"ask\",\"@builtin/ls\":\"deny\"}");
            var asked = Call("read", "{\"path\":\"missing\"}");
            await Until(() => manager.Cards.Count == 1);
            manager.Reply("chat", manager.Cards[0].Id, "reject");
            await Assert.ThrowsAsync<PermissionException>(() => asked);
            Assert.Contains("denies", (await Assert.ThrowsAsync<PermissionException>(() => Call("ls"))).Message);
        }

        [Fact]
        public async Task AlwaysModeKeepsExplicitDenies()
        {
            SetPolicy("{\"*\":\"ask\",\"@builtin/write\":\"deny\"}");
            File.WriteAllText(Path.Combine(workspace, "text"), "hello");
            manager.SetMode("chat", PermissionModes.Always);
            var registry = Registry(PermissionModes.Always);
            Assert.Equal("hello", (await Call("read", "{\"path\":\"text\"}", registry)).Text);
            await Assert.ThrowsAsync<PermissionException>(() => Call("write", "{\"path\":\"text\",\"content\":\"bad\"}", registry));
            Assert.Empty(manager.Cards);
            Assert.Equal("hello", ReadText("text"));
        }

        [Fact]
        public void ArgumentsAreQuotedForTheWindowsCommandLine()
        {
            Assert.Equal("plain", Ripgrep.Quote("plain"));
            Assert.Equal("\"\"", Ripgrep.Quote(""));
            Assert.Equal("\"a b\"", Ripgrep.Quote("a b"));
            Assert.Equal("\"say \\\"hi\\\"\"", Ripgrep.Quote("say \"hi\""));
            Assert.Equal("\"trailing \\\\\"", Ripgrep.Quote("trailing \\"));
            Assert.Equal("back\\slash", Ripgrep.Quote("back\\slash"));
        }

        [Fact]
        public void ResolveRejectsDevicePathsStreamsAndNulCharacters()
        {
            var files = new WorkspaceFiles(workspace);
            Assert.Throws<ArgumentException>(() => files.Resolve("a\0b"));
            Assert.Throws<ArgumentException>(() => files.Resolve(@"\\?\C:\x"));
            Assert.Throws<ArgumentException>(() => files.Resolve("file.txt:stream"));
            Assert.Throws<UnauthorizedAccessException>(() => files.Resolve(@"\outside"));
            Assert.Equal("a/b", files.Display(files.Resolve("a/b", true).Requested));
        }

        [Fact]
        public async Task ReplaceWaitsForAnotherProgramToReleaseTheTarget()
        {
            // Hold the target the way an editor does while it reloads: readable, but not deletable.
            var path = Path.Combine(workspace, "held.txt");
            File.WriteAllText(path, "old");
            var files = new WorkspaceFiles(workspace);
            var target = files.Resolve("held.txt");
            var original = files.Snapshot(target);
            var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            // Release the file shortly after the replace starts; the replace must wait and then succeed.
            var release = Task.Delay(120).ContinueWith(_ => holder.Dispose());
            files.Replace(target, Encoding.UTF8.GetBytes("new"), original, CancellationToken.None);
            await release;

            Assert.Equal("new", ReadText("held.txt"));
            Assert.Empty(Directory.GetFiles(workspace, ".aigent-*.tmp"));
        }

        [Fact]
        public void ReplaceReportsATargetThatStaysInUse()
        {
            // Hold the target for the whole call; the replace gives up and leaves the file unchanged.
            var path = Path.Combine(workspace, "held.txt");
            File.WriteAllText(path, "old");
            var files = new WorkspaceFiles(workspace);
            var target = files.Resolve("held.txt");
            var original = files.Snapshot(target);

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = Assert.Throws<IOException>(() => files.Replace(target, Encoding.UTF8.GetBytes("new"), original, CancellationToken.None));
                Assert.Contains("in use by another program", error.Message);
            }

            Assert.Equal("old", ReadText("held.txt"));
            Assert.Empty(Directory.GetFiles(workspace, ".aigent-*.tmp"));
        }
    }
}
