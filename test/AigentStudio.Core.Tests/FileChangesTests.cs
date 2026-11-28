using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    /// <summary>
    /// The changed-files tracker with real files and the real <c>edit</c> and <c>write</c> tools. Each test gets a
    /// workspace folder and a storage folder outside it; tools run under an allow-all policy.
    /// </summary>
    public class FileChangesTests : IDisposable
    {
        private readonly string directory = TestData.TempDirectory();
        private readonly string workspace, storage;
        private readonly ApprovalManager manager;
        private readonly List<FileToolRegistry> registries = new List<FileToolRegistry>();
        private int notifications;

        public FileChangesTests()
        {
            workspace = Path.Combine(directory, "workspace");
            storage = Path.Combine(directory, "changes", "chat");
            Directory.CreateDirectory(workspace);

            // Allow every call, so the tests exercise the file changes rather than approvals.
            var policy = JsonNode.Parse("\"allow\"");
            var state = new AuthorizationState
            {
                Workspace = workspace, Engine = new PermissionEngine(policy), Revision = PermissionEngine.PolicyRevision(policy),
                Sources = new Dictionary<string, string> { [FileToolRegistry.SourceKey] = FileToolRegistry.Fingerprint(workspace) },
            };
            manager = new ApprovalManager(() => state, _ => { }, (_, _) => { });
        }

        public void Dispose()
        {
            foreach (var registry in registries) registry.CloseAsync().Wait();
            manager.Dispose();
            Directory.Delete(directory, true);
        }

        private FileChanges Tracker(string? folder = null) => new FileChanges(workspace, folder ?? storage, () => notifications++);

        private Task<ToolResult> Call(IFileChangeObserver changes, string name, object args)
        {
            var registry = new FileToolRegistry(workspace, manager.ForTurn("chat", "turn", () => PermissionModes.Normal), 5000, "rg", changes);
            registries.Add(registry);
            return registry.CallAsync(name, (JsonObject)JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(args))!, default);
        }

        private static object Edit(string path, string oldText, string newText) => new { path, edits = new[] { new { oldText, newText } } };

        private static (string, int, int, bool) Row(FileChange change) => (change.Path, change.Added, change.Removed, change.Binary);

        [Fact]
        public void LineCountsHandleReplacementsRepeatsBlankLinesCrlfAndEndOfFile()
        {
            var cases = new (string, string, int, int)[]
            {
                ("", "", 0, 0), ("", "one\ntwo\n", 2, 0), ("one\ntwo\n", "", 0, 2),
                ("a\nb\nc\n", "a\nnew\nc\n", 1, 1), ("x\nx\ny\n", "x\ny\ny\n", 1, 1),
                ("a\n\nb\n", "a\nb\n", 0, 1), ("a\r\nb\r\n", "a\r\nc\r\n", 1, 1),
                ("a", "a\n", 1, 1), ("\n", "", 0, 1),
            };
            foreach (var (original, current, added, removed) in cases) Assert.Equal((added, removed), FileChanges.CountLineChanges(original, current));

            // A large rewrite with one shared line must not search through all unmatched lines.
            var oldLines = Enumerable.Range(0, 10000).Select(i => $"before {i}\n").ToList();
            var newLines = Enumerable.Range(0, 10000).Select(i => $"after {i}\n").ToList();
            oldLines.Insert(5000, "\n");
            newLines.Insert(5000, "\n");
            Assert.Equal((10000, 10000), FileChanges.CountLineChanges(string.Concat(oldLines), string.Concat(newLines)));

            // Cross-check shortest paths against an independent LCS over short texts with repeated lines.
            var random = new Random(19);
            for (var sample = 0; sample < 300; sample++)
            {
                var before = Enumerable.Range(0, random.Next(12)).Select(_ => $"{random.Next(4)}\n").ToArray();
                var after = Enumerable.Range(0, random.Next(12)).Select(_ => $"{random.Next(4)}\n").ToArray();
                var table = new int[before.Length + 1, after.Length + 1];
                for (var i = 1; i <= before.Length; i++)
                {
                    for (var j = 1; j <= after.Length; j++) table[i, j] = before[i - 1] == after[j - 1] ? table[i - 1, j - 1] + 1 : Math.Max(table[i - 1, j], table[i, j - 1]);
                }

                var common = table[before.Length, after.Length];
                Assert.Equal((after.Length - common, before.Length - common), FileChanges.CountLineChanges(string.Concat(before), string.Concat(after)));
            }
        }

        [Fact]
        public async Task EditsKeepTheFirstOriginalSurviveReopeningAndHideRestoredFiles()
        {
            var tracker = Tracker();
            var original = "﻿one\r\ntwo\r\n";
            File.WriteAllText(Path.Combine(workspace, "test.txt"), original);

            // Two changes count against the first original; storage holds only the original and the manifest.
            await Call(tracker, "edit", Edit("test.txt", "one", "first"));
            await Call(tracker, "write", new { path = "test.txt", content = "﻿first\r\nsecond\r\nthird\r\n" });
            var change = Assert.Single(tracker.List());
            Assert.Equal(("test.txt", 3, 2, false), Row(change));
            Assert.Equal(original, Encoding.UTF8.GetString(tracker.Original(change.Id)));
            Assert.Equal(2, notifications);
            Assert.Equal(new[] { $"{change.Id}.original", "manifest.json" }, Directory.GetFiles(storage).Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal));
            Assert.Equal(new[] { "test.txt" }, Directory.GetFileSystemEntries(workspace).Select(Path.GetFileName));

            // Reopening restores the list.
            var reopened = Tracker();
            Assert.Equal(Row(change), Row(Assert.Single(reopened.List())));
            Assert.Equal(original, Encoding.UTF8.GetString(reopened.Original(change.Id)));

            // Restoring hides the row, but the original stays for later edits.
            await Call(tracker, "write", new { path = "test.txt", content = original });
            Assert.Empty(tracker.List());
            await Call(tracker, "edit", Edit("test.txt", "two", "last"));
            Assert.Equal(("test.txt", 1, 1, false), Row(Assert.Single(tracker.List())));
            Assert.Equal(original, Encoding.UTF8.GetString(tracker.Original(change.Id)));
        }

        [Fact]
        public async Task NewFilesUseEmptyOriginalsAndChatsStayIndependent()
        {
            var tracker = Tracker();
            await Call(tracker, "write", new { path = "new.txt", content = "new\n" });
            await Call(tracker, "write", new { path = "sub/empty.txt", content = "" });
            var changes = tracker.List();
            Assert.Equal(new[] { ("new.txt", 1, 0, false), ("sub/empty.txt", 0, 0, false) }, changes.Select(Row));
            Assert.Empty(tracker.Original(changes[0].Id));

            // Another chat starts with an empty list and keeps its own original.
            var other = Tracker(Path.Combine(directory, "changes", "other"));
            Assert.Empty(other.List());
            await Call(other, "write", new { path = "new.txt", content = "another\n" });
            Assert.Equal("new\n", Encoding.UTF8.GetString(other.Original(changes[0].Id)));
            Assert.Empty(tracker.Original(changes[0].Id));

            // Only listed IDs are served.
            Assert.Throws<InvalidOperationException>(() => other.Target("../../secret"));
            Assert.Throws<InvalidOperationException>(() => other.Original(changes[1].Id));
            Assert.Equal(Path.Combine(workspace, "new.txt"), other.Target(changes[0].Id), ignoreCase: true);
        }

        /// <summary>Saves originals through a tracker, then runs an extra action that simulates another program.</summary>
        private sealed class Interfering : IFileChangeObserver
        {
            private readonly FileChanges tracker;
            private readonly Action<ResolvedPath> action;
            public Interfering(FileChanges tracker, Action<ResolvedPath> action) { this.tracker = tracker; this.action = action; }
            public void BeforeReplace(ResolvedPath target, byte[]? original) { tracker.BeforeReplace(target, original); action(target); }
            public void AfterReplace(ResolvedPath target) => throw new InvalidOperationException("A conflicted write must not complete.");
        }

        [Fact]
        public async Task FailedAndConflictedWritesAreNotListed()
        {
            var tracker = Tracker();
            var path = Path.Combine(workspace, "existing");
            File.WriteAllText(path, "old");

            // A failed edit records nothing.
            await Assert.ThrowsAsync<InvalidOperationException>(() => Call(tracker, "edit", Edit("existing", "missing", "new")));
            Assert.Empty(tracker.List());
            Assert.Equal(0, notifications);

            // A change made while the original is saved still aborts the write.
            var conflicting = new Interfering(tracker, target => File.WriteAllText(target.Canonical, "external"));
            var error = await Assert.ThrowsAsync<IOException>(() => Call(conflicting, "write", new { path = "existing", content = "new" }));
            Assert.Contains("changed externally", error.Message);
            Assert.Equal("external", File.ReadAllText(path));
            Assert.Empty(tracker.List());

            // The same holds for a file that appears while being created.
            error = await Assert.ThrowsAsync<IOException>(() => Call(conflicting, "write", new { path = "created", content = "agent" }));
            Assert.Contains("appeared before creation", error.Message);
            Assert.Empty(tracker.List());

            // A retry compares against the version just before the first completed write.
            await Call(tracker, "write", new { path = "existing", content = "successful" });
            Assert.Equal("external", Encoding.UTF8.GetString(tracker.Original(Assert.Single(tracker.List()).Id)));
            Assert.Equal(1, notifications);
        }

        [Fact]
        public async Task BinaryOriginalsKeepTheirBytesAndADamagedManifestIsRefused()
        {
            var tracker = Tracker();
            var binary = new byte[] { 0, 255, 1, 2 };
            File.WriteAllBytes(Path.Combine(workspace, "binary"), binary);
            await Call(tracker, "write", new { path = "binary", content = "text" });
            var change = Assert.Single(tracker.List());
            Assert.Equal(("binary", 0, 0, true), Row(change));
            Assert.Equal(binary, tracker.Original(change.Id));

            // A manifest entry whose ID does not match its path is rejected.
            File.WriteAllText(Path.Combine(storage, "manifest.json"), $"{{\"version\":1,\"files\":[{{\"id\":\"{change.Id}\",\"path\":\"other\",\"existed\":true}}]}}");
            Assert.Throws<InvalidDataException>(() => Tracker());
        }
    }
}
