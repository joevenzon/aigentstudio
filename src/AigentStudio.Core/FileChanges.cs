using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AigentStudio.Core
{
    /// <summary>
    /// Receives notice of each atomic file replacement made by <see cref="WorkspaceFiles.Replace"/>. Both calls run
    /// inside the process-wide write gate, so the calls of two replacements never interleave.
    /// </summary>
    public interface IFileChangeObserver
    {
        /// <summary>
        /// Runs before the conflict check and the swap. <paramref name="original"/> holds the bytes being replaced, or
        /// null when the file is created. Throwing aborts the replacement and leaves the target unchanged.
        /// </summary>
        void BeforeReplace(ResolvedPath target, byte[]? original);

        /// <summary>Runs after the new content is in place. Throwing reports an error, but the file stays written.</summary>
        void AfterReplace(ResolvedPath target);
    }

    /// <summary>One file's net change against its original in a chat.</summary>
    public sealed class FileChange
    {
        /// <summary>A stable identity derived from the workspace-relative path; the UI uses it to request a diff.</summary>
        public string Id { get; set; } = "";

        /// <summary>The workspace-relative path with forward slashes.</summary>
        public string Path { get; set; } = "";

        public int Added { get; set; }
        public int Removed { get; set; }

        /// <summary>True when either version is not UTF-8 text; the line counts are then zero.</summary>
        public bool Binary { get; set; }

        public JsonObject ToJson() => new JsonObject { ["id"] = Id, ["path"] = Path, ["added"] = Added, ["removed"] = Removed, ["binary"] = Binary };
    }

    /// <summary>
    /// Tracks the files that one chat's built-in <c>edit</c> and <c>write</c> tools changed. The first replacement of
    /// a file saves its original bytes in the chat's storage folder; later replacements keep that original. A
    /// manifest lists the files whose replacement completed, so the list survives reopening the chat. The storage
    /// folder lives outside the workspace and is created on the first change. Methods are thread-safe and
    /// synchronous; callers run them off the UI thread. I/O errors are thrown.
    /// </summary>
    public sealed class FileChanges : IFileChangeObserver
    {
        private const string ManifestName = "manifest.json";
        private readonly object gate = new object();
        private readonly WorkspaceFiles files;
        private readonly string directory;
        private readonly Action changed;

        // Files with a completed replacement, by ID, and whether each existed before the chat changed it.
        private readonly Dictionary<string, (string Path, bool Existed)> committed = new Dictionary<string, (string, bool)>();

        // The file whose original was saved for a replacement that has not completed yet.
        private (string Id, string Path, bool Existed)? pending;

        /// <summary>The workspace root these changes belong to, as given.</summary>
        public string Workspace { get; }

        /// <summary>
        /// Loads the saved list of a chat. <paramref name="directory"/> is the chat's private storage folder; it is
        /// not created until the first change. <paramref name="changed"/> runs (inside the write gate) after each
        /// completed replacement. Throws when the workspace is missing or the manifest is damaged.
        /// </summary>
        public FileChanges(string workspace, string directory, Action changed)
        {
            Workspace = workspace;
            files = new WorkspaceFiles(workspace);
            this.directory = directory;
            this.changed = changed;

            // A missing manifest means the chat has changed no files yet.
            var manifest = System.IO.Path.Combine(directory, ManifestName);
            if (!File.Exists(manifest)) return;
            if (Json.Parse(File.ReadAllText(manifest, Encoding.UTF8)) is not JsonObject saved || Json.Kind(saved["version"]) != System.Text.Json.JsonValueKind.Number
                || saved["version"]!.GetValue<int>() != 1 || saved["files"] is not JsonArray entries)
            {
                throw new InvalidDataException("Unsupported file changes manifest.");
            }

            // Every entry must still be a confined path whose ID matches it.
            foreach (var entry in entries)
            {
                var path = Json.Str(entry as JsonObject, "path");
                var existed = Json.Kind(entry?["existed"]);
                if (path == null || (existed != System.Text.Json.JsonValueKind.True && existed != System.Text.Json.JsonValueKind.False)) throw new InvalidDataException("Invalid file changes manifest.");
                var identity = Identify(files.Resolve(path, true));
                if (identity.Path != path || identity.Id != Json.Str((JsonObject)entry!, "id")) throw new InvalidDataException("Invalid file changes manifest path.");
                committed[identity.Id] = (path, existed == System.Text.Json.JsonValueKind.True);
            }
        }

        /// <summary>Returns the ID and workspace-relative path of a file. Throws when it is outside this workspace.</summary>
        private (string Id, string Path) Identify(ResolvedPath target)
        {
            if (!files.IsInside(target.Canonical) || files.Display(target.Canonical) == ".")
            {
                throw new InvalidOperationException("The chat workspace changed. Start a new chat to edit files in this workspace.");
            }

            // Windows paths ignore case, so the ID does too.
            var path = files.Display(target.Canonical);
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
            return (string.Concat(hash.Select(b => b.ToString("x2"))), path);
        }

        private string OriginalPath(string id) => System.IO.Path.Combine(directory, id + ".original");

        // ----- Observer -----

        /// <summary>
        /// Saves the original of a file the chat has not changed yet. A file already in the list keeps its first
        /// original. An original left by a replacement that failed is overwritten, so a retry compares against the
        /// version just before the first completed change.
        /// </summary>
        public void BeforeReplace(ResolvedPath target, byte[]? original)
        {
            var (id, path) = Identify(target);
            lock (gate)
            {
                pending = null;
                if (committed.ContainsKey(id)) return;
                Directory.CreateDirectory(directory);
                AtomicFile.WriteAllBytes(OriginalPath(id), original ?? new byte[0]);
                pending = (id, path, original != null);
            }
        }

        /// <summary>Adds the replaced file to the saved list, then reports the change.</summary>
        public void AfterReplace(ResolvedPath target)
        {
            var (id, _) = Identify(target);
            lock (gate)
            {
                // The file is listed already, or its original was saved just before this replacement.
                if (!committed.ContainsKey(id))
                {
                    if (pending?.Id != id) throw new InvalidOperationException("The file original was not saved before replacement.");
                    committed[id] = (pending.Value.Path, pending.Value.Existed);
                }

                pending = null;
                SaveManifest();
            }

            changed();
        }

        /// <summary>Writes the list of completed files atomically.</summary>
        private void SaveManifest()
        {
            var entries = new JsonArray(committed.Select(pair => (JsonNode)new JsonObject { ["id"] = pair.Key, ["path"] = pair.Value.Path, ["existed"] = pair.Value.Existed }).ToArray());
            AtomicFile.WriteAllText(System.IO.Path.Combine(directory, ManifestName), new JsonObject { ["version"] = 1, ["files"] = entries }.ToJsonString());
        }

        // ----- Queries -----

        /// <summary>
        /// Compares each listed file with its original and returns the files that differ, sorted by path. A file
        /// restored to its original content (and existence) is left out but stays tracked. A missing file compares
        /// as empty.
        /// </summary>
        public List<FileChange> List()
        {
            List<KeyValuePair<string, (string Path, bool Existed)>> entries;
            lock (gate) entries = committed.ToList();

            var changes = new List<FileChange>();
            foreach (var entry in entries)
            {
                // Read both versions; restored files drop out of the list.
                var original = File.ReadAllBytes(OriginalPath(entry.Key));
                var target = files.Resolve(entry.Value.Path, true);
                var current = target.Exists ? files.Snapshot(target).Bytes : new byte[0];
                if (target.Exists == entry.Value.Existed && original.SequenceEqual(current)) continue;

                // Binary content gets a label instead of meaningless line counts.
                var change = new FileChange { Id = entry.Key, Path = entry.Value.Path };
                try { (change.Added, change.Removed) = CountLineChanges(WorkspaceFiles.DecodeText(original), WorkspaceFiles.DecodeText(current)); }
                catch (InvalidDataException) { change.Binary = true; }
                changes.Add(change);
            }

            return changes.OrderBy(change => change.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Returns the saved original of a listed file. Throws when the ID is not in the list.</summary>
        public byte[] Original(string id)
        {
            lock (gate) if (!committed.ContainsKey(id)) throw new InvalidOperationException("This file is not tracked by the chat.");
            return File.ReadAllBytes(OriginalPath(id));
        }

        /// <summary>Returns the current full path of a listed file. Throws when the ID is unknown or the file is missing.</summary>
        public string Target(string id)
        {
            string path;
            lock (gate) path = committed.TryGetValue(id, out var entry) ? entry.Path : throw new InvalidOperationException("This file is not tracked by the chat.");
            return files.Resolve(path).Canonical;
        }

        // ----- Line counts -----

        /// <summary>
        /// Counts the inserted and deleted lines between two texts along a shortest edit path (Myers). Lines keep
        /// their terminators, so a changed line ending or a missing final newline counts as a changed line.
        /// </summary>
        public static (int Added, int Removed) CountLineChanges(string original, string current)
        {
            static List<string> Lines(string text) => Regex.Matches(text, "[^\n]*\n|[^\n]+$").Cast<Match>().Select(match => match.Value).ToList();
            var before = Lines(original);
            var after = Lines(current);

            // Strip unchanged edges, so small edits in large files need only a small search.
            var start = 0;
            var endBefore = before.Count;
            var endAfter = after.Count;
            while (start < endBefore && start < endAfter && before[start] == after[start]) start++;
            while (endBefore > start && endAfter > start && before[endBefore - 1] == after[endAfter - 1]) { endBefore--; endAfter--; }
            var beforeMiddle = before.GetRange(start, endBefore - start);
            var afterMiddle = after.GetRange(start, endAfter - start);

            // Lines absent from the other version cannot match; removing them keeps broad rewrites cheap.
            var beforeValues = new HashSet<string>(beforeMiddle, StringComparer.Ordinal);
            var afterValues = new HashSet<string>(afterMiddle, StringComparer.Ordinal);
            var a = beforeMiddle.Where(afterValues.Contains).ToList();
            var b = afterMiddle.Where(beforeValues.Contains).ToList();
            var removed = beforeMiddle.Count - a.Count;
            var added = afterMiddle.Count - b.Count;
            int n = a.Count, m = b.Count;
            if (n == 0 || m == 0) return (added + m, removed + n);

            // Extend the furthest point on each diagonal, one edit at a time, until both ends are reached.
            var frontier = new Dictionary<int, int> { [1] = 0 };
            for (var distance = 0; distance <= n + m; distance++)
            {
                for (var diagonal = -distance; diagonal <= distance; diagonal += 2)
                {
                    var left = frontier.TryGetValue(diagonal - 1, out var l) ? l : int.MinValue;
                    var right = frontier.TryGetValue(diagonal + 1, out var r) ? r : int.MinValue;
                    var x = diagonal == -distance || (diagonal != distance && left < right) ? right : left + 1;
                    var y = x - diagonal;

                    // Matching lines are free.
                    while (x < n && y < m && a[x] == b[y]) { x++; y++; }
                    frontier[diagonal] = x;
                    if (x >= n && y >= m) return (added + (distance + m - n) / 2, removed + (distance + n - m) / 2);
                }
            }

            throw new InvalidOperationException("Could not compute file changes.");
        }
    }
}
