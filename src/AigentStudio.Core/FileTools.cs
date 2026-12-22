using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>
    /// The built-in workspace file tools (<c>read</c>, <c>edit</c>, <c>write</c>, <c>grep</c>, <c>find</c>,
    /// <c>ls</c>). Every call is validated against its schema, authorized through the turn's authorizer, checked
    /// again just before it runs, and then executed on a thread-pool thread with a timeout that excludes approval
    /// waits. All paths are confined to the workspace root by <see cref="WorkspaceFiles"/>. <see cref="CloseAsync"/>
    /// cancels running calls (including ripgrep processes) and waits for them to clean up.
    /// </summary>
    public sealed class FileToolRegistry : IToolRegistry
    {
        /// <summary>The key of the file tools in <see cref="AuthorizationState.Sources"/>.</summary>
        public const string SourceKey = "@builtin:files";

        public const int TextByteLimit = 51200;
        public const int ImageByteLimit = 6 * 1024 * 1024;
        private const int MaxSearchOutputBytes = 2 * 1024 * 1024;

        private readonly string workspace;
        private readonly IToolAuthorizer authorizer;
        private readonly int timeoutMs;
        private readonly string ripgrepPath;
        private readonly string fingerprint;
        private readonly Lazy<WorkspaceFiles> files;
        private readonly CancellationTokenSource closing = new CancellationTokenSource();
        private readonly HashSet<Task> running = new HashSet<Task>();
        private bool closed;

        /// <summary>The model-facing tool definitions, in catalog order.</summary>
        public static readonly IReadOnlyList<ToolDefinition> FileToolDefinitions = new[]
        {
            Define("read", "Read a UTF-8 text file by line, or return a supported image (PNG, JPEG, GIF, WebP). Paths are relative to the workspace folder unless absolute.", """
                { "type": "object", "properties": {
                    "path": { "type": "string", "minLength": 1, "description": "Absolute path or path relative to the workspace folder." },
                    "offset": { "type": "integer", "minimum": 1, "default": 1, "description": "First text line to read (1-based)." },
                    "limit": { "type": "integer", "minimum": 1, "default": 2000, "description": "Maximum text lines; a 51,200-byte ceiling also applies." }
                  }, "required": ["path"], "additionalProperties": false }
                """),
            Define("edit", "Apply exact, unique, nonoverlapping text replacements to a file atomically. All old text is matched against the original file.", """
                { "type": "object", "properties": {
                    "path": { "type": "string", "minLength": 1 },
                    "edits": { "type": "array", "minItems": 1, "items": { "type": "object", "properties": {
                      "oldText": { "type": "string", "minLength": 1, "description": "Exact, unique text in the original file; LF and CRLF line breaks match each other." },
                      "newText": { "type": "string", "description": "Replacement text; may be empty. Line breaks are converted to the file's line endings." }
                    }, "required": ["oldText", "newText"], "additionalProperties": false } }
                  }, "required": ["path", "edits"], "additionalProperties": false }
                """),
            Define("write", "Create or replace a UTF-8 text file atomically. Creates missing parent folders as needed.", """
                { "type": "object", "properties": {
                    "path": { "type": "string", "minLength": 1 },
                    "content": { "type": "string", "description": "Complete UTF-8 content to write." }
                  }, "required": ["path", "content"], "additionalProperties": false }
                """),
            Define("grep", "Search workspace text files with ripgrep. Honors .gitignore, skips binary files and .git metadata, and limits results.", """
                { "type": "object", "properties": {
                    "pattern": { "type": "string", "description": "Ripgrep regular expression, or a fixed string when literal is true. Must not contain line breaks." },
                    "path": { "type": "string", "minLength": 1, "description": "File or folder to search; omitted means the workspace folder." },
                    "glob": { "type": "string", "minLength": 1, "description": "Filename glob, or a glob with / relative to the search folder." },
                    "ignoreCase": { "type": "boolean", "default": false },
                    "literal": { "type": "boolean", "default": false },
                    "context": { "type": "integer", "minimum": 0, "maximum": 1000, "default": 0, "description": "Context lines before and after each match." },
                    "limit": { "type": "integer", "minimum": 1, "default": 100, "description": "Maximum matching lines across all files, excluding context." }
                  }, "required": ["pattern"], "additionalProperties": false }
                """),
            Define("find", "List regular files matching a glob under a workspace folder, in path order. Includes files ignored by .gitignore, but skips .git metadata.", """
                { "type": "object", "properties": {
                    "pattern": { "type": "string", "minLength": 1, "description": "Glob; without / it matches filenames at any depth, otherwise paths relative to the search folder." },
                    "path": { "type": "string", "minLength": 1, "description": "Folder to search; omitted means the workspace folder." },
                    "limit": { "type": "integer", "minimum": 1, "default": 1000 }
                  }, "required": ["pattern"], "additionalProperties": false }
                """),
            Define("ls", "List immediate entries in a workspace folder. Folders end with /.", """
                { "type": "object", "properties": {
                    "path": { "type": "string", "minLength": 1, "description": "Folder to list; omitted means the workspace folder." },
                    "limit": { "type": "integer", "minimum": 1, "default": 500 }
                  }, "additionalProperties": false }
                """),
        };

        private static ToolDefinition Define(string name, string description, string parameters) =>
            new ToolDefinition { Name = name, Description = description, Parameters = (JsonObject)Json.Parse(parameters)! };

        /// <summary>
        /// Creates the tools for one workspace root. <paramref name="ripgrepPath"/> is the <c>rg.exe</c> to run (a
        /// bare name is looked up on PATH). The root is resolved on first use, so a missing root fails each call.
        /// The optional <paramref name="changes"/> observer records every file that <c>edit</c> and <c>write</c> replace.
        /// </summary>
        public FileToolRegistry(string workspace, IToolAuthorizer authorizer, int timeoutMs, string ripgrepPath = "rg", IFileChangeObserver? changes = null)
        {
            this.workspace = workspace;
            this.authorizer = authorizer;
            this.timeoutMs = timeoutMs;
            this.ripgrepPath = ripgrepPath;
            fingerprint = Fingerprint(workspace);
            files = new Lazy<WorkspaceFiles>(() => new WorkspaceFiles(workspace, changes));
        }

        /// <summary>The source fingerprint of the file tools for a workspace; it changes when the root changes.</summary>
        public static string Fingerprint(string workspace) => Json.RequestHash(new JsonObject { ["id"] = "files", ["workspaceFolder"] = Path.GetFullPath(workspace) });

        public IReadOnlyList<ToolDefinition> Definitions => FileToolDefinitions;

        /// <summary>The tool picker entries of the file tools.</summary>
        public static readonly IReadOnlyList<ToolOption> Options = FileToolDefinitions.Select(tool => new ToolOption { Name = tool.Name, Label = tool.Name, Group = "Built-in tools", Description = tool.Description }).ToList();

        public IReadOnlyList<ToolOption> Catalog => Options;

        // ----- Dispatch -----

        public async Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null)
        {
            // Track the call so closing can cancel it and wait for its cleanup.
            Task<ToolResult> call;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, closing.Token);
            lock (running)
            {
                if (closed) throw new PermissionException("permission_cancelled", "File tools were closed.");
                call = ExecuteAsync(name, args, linked.Token, observer);
                running.Add(call);
            }

            try { return await call; }
            catch (OperationCanceledException) when (closing.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                throw new PermissionException("permission_cancelled", "File tools were closed.");
            }
            finally
            {
                lock (running) running.Remove(call);
            }
        }

        /// <summary>Validates, authorizes, rechecks, and runs one call. Validation errors happen before any approval.</summary>
        private async Task<ToolResult> ExecuteAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer)
        {
            cancellation.ThrowIfCancellationRequested();
            var definition = FileToolDefinitions.FirstOrDefault(tool => tool.Name == name) ?? throw new ArgumentException($"Unknown built-in file tool: {name}");
            var input = ToolArguments.Snapshot(args);
            ToolArguments.Validate(definition.Parameters, input);
            if (name == "grep" && Regex.IsMatch(input["pattern"]!.GetValue<string>(), "[\r\n]")) throw new ArgumentException("Patterns must be line-oriented; embedded newlines are unsupported.");

            // Authorization sees the same snapshot that runs.
            var authorization = await authorizer.AuthorizeAsync(new ToolRequest
            {
                Source = new ToolSource { Kind = "builtin", Id = "files", Context = new JsonObject { ["workspaceFolder"] = workspace, ["confined"] = true } },
                ServerId = "@builtin", ToolName = name, ServerFingerprint = fingerprint,
                SchemaFingerprint = Json.RequestHash(definition.Parameters), Arguments = input,
                Description = definition.Description, InputSchema = definition.Parameters,
            }, cancellation, observer);

            // The timeout starts after approval. The decision is checked again right before the work starts.
            using var timeout = new CancellationTokenSource(timeoutMs);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
            observer?.Dispatched?.Invoke();
            authorization.Check();
            try
            {
                return await Task.Run(() => Run(name, input, bounded.Token), bounded.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                throw new TimeoutException($"File tool execution timed out after {timeoutMs} ms.");
            }
        }

        private ToolResult Run(string name, JsonObject input, CancellationToken cancellation)
        {
            var workspaceFiles = files.Value;
            return name switch
            {
                "read" => Read(workspaceFiles, input, cancellation),
                "edit" => Text(Edit(workspaceFiles, input, cancellation)),
                "write" => Text(Write(workspaceFiles, input, cancellation)),
                "grep" => Text(Grep(workspaceFiles, input, cancellation)),
                "find" => Text(Find(workspaceFiles, input, cancellation)),
                _ => Text(List(workspaceFiles, input, cancellation)),
            };
        }

        private static ToolResult Text(string text) => new ToolResult { Text = text };

        /// <summary>Cancels running calls, waits for them to finish their cleanup, and refuses new calls.</summary>
        public async Task CloseAsync()
        {
            Task[] calls;
            lock (running)
            {
                closed = true;
                calls = running.ToArray();
            }

            closing.Cancel();
            try { await Task.WhenAll(calls); }
            catch (Exception) { /* Each call reports its own failure to its caller. */ }
        }

        // ----- Argument access -----

        private static string Str(JsonObject input, string key) => input[key]!.GetValue<string>();

        private static string? OptionalStr(JsonObject input, string key) => Json.Str(input, key);

        private static int Int(JsonObject input, string key, int fallback) =>
            Json.IsSafeInteger(input[key], out var value) ? (int)Math.Min(value, int.MaxValue) : fallback;

        private static bool Bool(JsonObject input, string key) => Json.Kind(input[key]) == System.Text.Json.JsonValueKind.True;

        // ----- read -----

        /// <summary>Identifies PNG, JPEG, GIF, and WebP from their file signatures; returns null for anything else.</summary>
        public static string? ImageMime(byte[] header)
        {
            bool Starts(params byte[] signature) => header.Length >= signature.Length && signature.Select((b, i) => header[i] == b).All(x => x);
            string Ascii(int start, int length) => header.Length >= start + length ? Encoding.ASCII.GetString(header, start, length) : "";

            if (Starts(137, 80, 78, 71, 13, 10, 26, 10)) return "image/png";
            if (Starts(0xff, 0xd8, 0xff)) return "image/jpeg";
            if (Ascii(0, 6) == "GIF87a" || Ascii(0, 6) == "GIF89a") return "image/gif";
            if (Ascii(0, 4) == "RIFF" && Ascii(8, 4) == "WEBP") return "image/webp";
            return null;
        }

        /// <summary>
        /// Returns an image intact (never truncated), or a page of UTF-8 lines with line terminators kept exactly.
        /// A page stops at the line limit or at 51,200 bytes, and then ends with the next offset.
        /// </summary>
        private static ToolResult Read(WorkspaceFiles files, JsonObject input, CancellationToken cancellation)
        {
            var target = files.Resolve(Str(input, "path"));
            var bytes = files.Snapshot(target).Bytes;
            cancellation.ThrowIfCancellationRequested();

            // Images go back as image content.
            var mime = ImageMime(bytes.Take(16).ToArray());
            if (mime != null)
            {
                if (bytes.Length > ImageByteLimit) throw new IOException($"Image exceeds the {ImageByteLimit}-byte payload ceiling; image bytes are never truncated.");
                var image = new ImageInput { Id = Part.NewId(), Name = Path.GetFileName(target.Requested), DataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}" };
                return new ToolResult { Images = { image } };
            }

            // Split into lines that keep their terminators, preserving LF and CRLF.
            var display = files.Display(target.Requested);
            var lines = Regex.Matches(WorkspaceFiles.DecodeText(bytes), "[^\n]*\n|[^\n]+$").Cast<Match>().Select(match => match.Value).ToList();
            var offset = Int(input, "offset", 1);
            var limit = Int(input, "limit", 2000);
            var start = offset - 1;
            if (start >= lines.Count) return Text($"[Offset {offset} is beyond the file ({lines.Count} lines); empty result.] {display}");

            // Take whole lines until a limit is reached. A single line over the byte ceiling cannot be paged.
            var selected = new StringBuilder();
            var count = 0;
            var used = 0;
            for (var index = start; index < lines.Count && count < limit; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                var size = Encoding.UTF8.GetByteCount(lines[index]);
                if (used + size > TextByteLimit)
                {
                    if (count == 0) throw new IOException($"Line {index + 1} is {size} bytes, exceeding the {TextByteLimit}-byte text ceiling. Line-based pagination cannot return this oversized line; split it before reading.");
                    break;
                }

                selected.Append(lines[index]);
                count++;
                used += size;
            }

            var next = start + count + 1;
            if (next <= lines.Count) selected.Append($"\n[Truncated after {count} lines / {used} bytes. Next offset: {next}.] {display}:{next}");
            return Text(selected.ToString());
        }

        // ----- edit and write -----

        /// <summary>
        /// Returns the line ending used most often in text, so inserted lines match the file's convention. Ties and
        /// text without line breaks resolve to LF.
        /// </summary>
        private static string DominantLineEnding(string text)
        {
            var total = Newlines(text);
            var crlf = Regex.Matches(text, "\r\n").Count;
            return crlf > total - crlf ? "\r\n" : "\n";
        }

        /// <summary>
        /// Finds the single range of text that <paramref name="oldText"/> refers to. An exact match is preferred; when
        /// there is none, line breaks in the old text match either LF or CRLF, because callers usually send LF even
        /// for CRLF files. Overlapping occurrences count as ambiguous. Throws when the text is missing or ambiguous;
        /// <paramref name="number"/> names the edit in the message.
        /// </summary>
        private static (int Start, int Length) Locate(string text, string oldText, int number)
        {
            Exception NotFound() => new InvalidOperationException($"Edit {number}: oldText was not found; no edits applied.");
            Exception Ambiguous() => new InvalidOperationException($"Edit {number}: oldText is ambiguous (multiple occurrences, including overlaps); no edits applied.");

            // An exact match takes priority.
            var exact = text.IndexOf(oldText, StringComparison.Ordinal);
            if (exact >= 0)
            {
                if (text.IndexOf(oldText, exact + 1, StringComparison.Ordinal) >= 0) throw Ambiguous();
                return (exact, oldText.Length);
            }

            // Without line breaks there is nothing to relax, so the exact miss is final.
            var lines = oldText.Replace("\r\n", "\n").Split('\n');
            if (lines.Length == 1) throw NotFound();

            // Treat every line break as LF-or-CRLF and require exactly one match. Restarting one character later
            // also detects overlapping occurrences.
            var pattern = new Regex(string.Join("\\r?\\n", lines.Select(Regex.Escape)), RegexOptions.CultureInvariant);
            var first = pattern.Match(text);
            if (!first.Success) throw NotFound();
            if (pattern.Match(text, first.Index + 1).Success) throw Ambiguous();
            return (first.Index, first.Length);
        }

        /// <summary>
        /// Rewrites the line breaks in a replacement to the ending used by the text it replaces, so an edit does not
        /// mix line endings within a region. When the replaced text has no line break, <paramref name="fallback"/> is used.
        /// </summary>
        private static string MatchLineEndings(string replacement, string replaced, string fallback)
        {
            var ending = replaced.Contains("\r\n") ? "\r\n" : replaced.Contains("\n") ? "\n" : fallback;
            return Regex.Replace(replacement, "\r?\n", ending);
        }

        /// <summary>
        /// Applies all replacements to the original text at once. Each old text must occur exactly once (overlapping
        /// occurrences count), ranges must not intersect, and nothing is written when any check fails. Line endings in
        /// old text are matched leniently, and new text adopts the file's line endings.
        /// </summary>
        private static string Edit(WorkspaceFiles files, JsonObject input, CancellationToken cancellation)
        {
            return files.Mutate(Str(input, "path"), target =>
            {
                var original = files.Snapshot(target);
                var text = WorkspaceFiles.DecodeText(original.Bytes);
                var fileEnding = DominantLineEnding(text);

                // Locate every range in the original before building anything.
                var edits = input["edits"]!.AsArray().Select(edit => (Old: Str((JsonObject)edit!, "oldText"), New: Str((JsonObject)edit!, "newText"))).ToList();
                var ranges = new List<(int Start, int End, string Replacement)>();
                for (var index = 0; index < edits.Count; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var (start, length) = Locate(text, edits[index].Old, index + 1);
                    ranges.Add((start, start + length, MatchLineEndings(edits[index].New, text.Substring(start, length), fileEnding)));
                }

                ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
                for (var index = 1; index < ranges.Count; index++)
                {
                    if (ranges[index].Start < ranges[index - 1].End) throw new InvalidOperationException("Edit ranges intersect; no edits applied. Adjacent ranges are allowed.");
                }

                // Build the result and note the line where each replacement lands.
                var result = new StringBuilder();
                var cursor = 0;
                var line = 1;
                var locations = new List<int>();
                foreach (var range in ranges)
                {
                    var unchanged = text.Substring(cursor, range.Start - cursor);
                    line += Newlines(unchanged);
                    locations.Add(line);
                    line += Newlines(range.Replacement);
                    result.Append(unchanged).Append(range.Replacement);
                    cursor = range.End;
                }

                result.Append(text.Substring(cursor));
                files.Replace(target, new UTF8Encoding(false).GetBytes(result.ToString()), original, cancellation);

                // A deletion at the end can remove its starting line, so links point to lines that still exist.
                var total = line + Newlines(text.Substring(cursor));
                var display = files.Display(target.Requested);
                var links = locations.Select(location => Math.Min(location, total)).Distinct().Select(location => $"- {display}:{location}");
                return $"Edited {display}: {ranges.Count} replacements applied.\nChanged locations (resulting file):\n{string.Join("\n", links)}";
            }, cancellation);
        }

        private static int Newlines(string value) => value.Count(c => c == '\n');

        /// <summary>Creates or replaces a file with the given UTF-8 text; an existing file is checked for external changes.</summary>
        private static string Write(WorkspaceFiles files, JsonObject input, CancellationToken cancellation)
        {
            return files.Mutate(Str(input, "path"), target =>
            {
                var original = target.Exists ? files.Snapshot(target) : null;
                var bytes = new UTF8Encoding(false).GetBytes(Str(input, "content"));
                files.Replace(target, bytes, original, cancellation);
                return $"Wrote {bytes.Length} bytes to {files.Display(target.Requested)}.";
            }, cancellation);
        }

        // ----- ls -----

        /// <summary>Lists a folder's immediate entries by ordinal name. Links are listed by name and never followed.</summary>
        private static string List(WorkspaceFiles files, JsonObject input, CancellationToken cancellation)
        {
            var directory = files.ResolveDirectory(OptionalStr(input, "path"));
            var limit = Int(input, "limit", 500);
            var entries = new DirectoryInfo(directory.Canonical).EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal).ToList();
            cancellation.ThrowIfCancellationRequested();

            var names = entries.Take(limit).Select(entry =>
                entry is DirectoryInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint) ? entry.Name + "/" : entry.Name).ToList();
            var truncated = entries.Count > limit ? $" Truncated ({entries.Count} total)." : "";
            return $"{string.Join("\n", names)}{(names.Count > 0 ? "\n\n" : "")}{names.Count} entries in {files.Display(directory.Requested)}.{truncated}";
        }

        // ----- find -----

        /// <summary>
        /// Lists regular files matching a glob, in path order, including ignored files but not .git metadata. Ripgrep
        /// walks the folder without following links; every path it returns is checked against the root again.
        /// </summary>
        private string Find(WorkspaceFiles files, JsonObject input, CancellationToken cancellation)
        {
            var directory = files.ResolveDirectory(OptionalStr(input, "path"));
            var limit = Int(input, "limit", 1000);
            var found = new List<string>();
            var truncated = false;

            var args = new List<string> { "--files", "--no-config", "--no-ignore", "--hidden", "--sort", "path", "--glob", Str(input, "pattern"), "--glob", "!.git", "--", "." };
            Ripgrep.Run(ripgrepPath, args, directory.Canonical, line =>
            {
                if (found.Count == limit) { truncated = true; return true; }
                var path = files.Resolve(Path.Combine(directory.Canonical, line));
                found.Add(files.Display(path.Requested));
                return false;
            }, cancellation);

            var note = truncated ? " Truncated; increase limit or narrow the pattern." : "";
            return $"{string.Join("\n", found)}{(found.Count > 0 ? "\n\n" : "")}{found.Count} files.{note}";
        }

        // ----- grep -----

        /// <summary>One file's lines in a search result.</summary>
        private sealed class SearchFile
        {
            public string Display = "";
            public List<(long Number, string Text, bool Match)> Lines = new List<(long, string, bool)>();
        }

        /// <summary>
        /// Searches with ripgrep, which honors nested and parent .gitignore files, skips binary files, and does not
        /// follow links; .git metadata, global ignore files, and ripgrep config are excluded. Output lines are
        /// <c>path:line:text</c> for matches and <c>path-line-text</c> for context. The global match limit stops
        /// the search once the last match's trailing context is complete.
        /// </summary>
        private string Grep(WorkspaceFiles files, JsonObject input, CancellationToken cancellation)
        {
            var target = files.Resolve(OptionalStr(input, "path"));
            var isDirectory = Directory.Exists(target.Canonical);
            var cwd = isDirectory ? target.Canonical : Path.GetDirectoryName(target.Canonical)!;
            var limit = Int(input, "limit", 100);
            var context = Int(input, "context", 0);

            // Arguments: no ambient configuration; the user glob comes before the .git exclusion so the exclusion wins.
            var args = new List<string> { "--no-config", "--no-ignore-global", "--no-ignore-dot", "--no-ignore-exclude", "--no-require-git", "--hidden", "--json", "--sort", "path", "--context", context.ToString() };
            if (Bool(input, "ignoreCase")) args.Add("--ignore-case");
            if (Bool(input, "literal")) args.Add("--fixed-strings");
            if (OptionalStr(input, "glob") is string glob) args.AddRange(new[] { "--glob", glob });
            args.AddRange(new[] { "--glob", "!.git", "--regexp", Str(input, "pattern"), "--", isDirectory ? "." : Path.GetFileName(target.Canonical) });

            // Collect each file's lines, keeping them only when ripgrep did not find the file to be binary.
            var results = new List<SearchFile>();
            SearchFile? active = null;
            var matches = 0;
            var limited = false;
            long? stopAfter = null;
            long outputBytes = 0;

            Ripgrep.Run(ripgrepPath, args, cwd, line =>
            {
                if (line.Length == 0 || Json.Parse(line) is not JsonObject message || message["data"] is not JsonObject data) return false;
                switch (Json.Str(message, "type"))
                {
                    case "begin":
                        var path = files.Resolve(Path.Combine(cwd, FieldText(data["path"])));
                        active = new SearchFile { Display = files.Display(path.Requested) };
                        return false;

                    case "match":
                    case "context":
                        if (active == null || !Json.IsSafeInteger(data["line_number"], out var number)) throw new InvalidDataException("Ripgrep returned invalid line information.");
                        var isMatch = Json.Str(message, "type") == "match" && matches < limit;
                        if (isMatch && ++matches == limit)
                        {
                            limited = true;
                            stopAfter = number + context;
                        }

                        // Context groups can touch or overlap, so merge by line number.
                        if (stopAfter == null || number <= stopAfter)
                        {
                            var text = FieldText(data["lines"]);
                            outputBytes += Encoding.UTF8.GetByteCount(text) + active.Display.Length + 16;
                            if (outputBytes > MaxSearchOutputBytes) throw new InvalidOperationException("Search output exceeds 2 MiB. Narrow the pattern, limit, or context.");
                            var last = active.Lines.Count - 1;
                            if (last >= 0 && active.Lines[last].Number == number) active.Lines[last] = (number, active.Lines[last].Text, active.Lines[last].Match || isMatch);
                            else active.Lines.Add((number, text, isMatch));
                        }

                        if (stopAfter != null && number >= stopAfter)
                        {
                            results.Add(active);
                            active = null;
                            return true;
                        }

                        return false;

                    case "end":
                        if (active != null)
                        {
                            if (Json.Kind(data["binary_offset"]) == System.Text.Json.JsonValueKind.Number) matches -= active.Lines.Count(entry => entry.Match);
                            else if (active.Lines.Any(entry => entry.Match)) results.Add(active);
                        }

                        active = null;
                        return limited;

                    default:
                        return false;
                }
            }, cancellation);

            // Format files as blocks, with -- between separated groups of lines.
            var blocks = results.Select(file =>
            {
                var rows = new List<string>();
                long previous = 0;
                foreach (var entry in file.Lines)
                {
                    if (previous > 0 && entry.Number > previous + 1) rows.Add("--");
                    var separator = entry.Match ? ':' : '-';
                    rows.Add($"{file.Display}{separator}{entry.Number}{separator}{entry.Text.TrimEnd('\n').TrimEnd('\r')}");
                    previous = entry.Number;
                }

                return string.Join("\n", rows);
            }).ToList();

            var note = limited ? " Stopped at the global match limit; additional matches may exist. Narrow the search or increase limit." : "";
            return $"{string.Join("\n\n", blocks)}{(blocks.Count > 0 ? "\n\n" : "")}{matches} matching lines.{note}";
        }

        /// <summary>Returns a ripgrep JSON text field, decoding the base64 form used for non-UTF-8 data.</summary>
        private static string FieldText(JsonNode? field)
        {
            if (field is JsonObject obj)
            {
                if (Json.Str(obj, "text") is string text) return text;
                if (Json.Str(obj, "bytes") is string bytes) return Encoding.UTF8.GetString(Convert.FromBase64String(bytes));
            }

            throw new InvalidDataException("Ripgrep returned an invalid JSON field.");
        }
    }

    /// <summary>Runs ripgrep as a subprocess without a shell and streams its output lines.</summary>
    internal static class Ripgrep
    {
        private const int MaxLineChars = 1024 * 1024;

        /// <summary>
        /// Runs ripgrep in <paramref name="cwd"/> and passes each stdout line to <paramref name="onLine"/>, which
        /// returns true to stop early (the process is then killed). Cancellation kills the process and throws
        /// <see cref="OperationCanceledException"/>. Exit codes 0 (matches) and 1 (no matches) succeed; anything
        /// else throws with ripgrep's error text. Exceptions from <paramref name="onLine"/> kill the process and propagate.
        /// </summary>
        public static void Run(string executable, IList<string> args, string cwd, Func<string, bool> onLine, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(executable, string.Join(" ", args.Select(Quote)))
                {
                    WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
                },
            };

            // Keep a bounded copy of stderr for error messages.
            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { lock (stderr) if (e.Data != null && stderr.Length < 16384) stderr.AppendLine(e.Data); };
            try { process.Start(); }
            catch (Win32Exception error)
            {
                throw new InvalidOperationException($"Cannot run ripgrep ({executable}). Install rg on PATH or reinstall Aigent Studio. {error.Message}");
            }

            // Ripgrep must not wait for input; then read until the end or an early stop.
            process.StandardInput.Close();
            process.BeginErrorReadLine();
            var stopped = false;
            var drained = false;
            using (cancellation.Register(() => Kill(process)))
            {
                try
                {
                    string? line;
                    while ((line = process.StandardOutput.ReadLine()) != null)
                    {
                        if (line.Length > MaxLineChars) throw new InvalidDataException("Ripgrep returned an oversized line; narrow the search.");
                        if (onLine(line)) { stopped = true; break; }
                    }

                    drained = line == null;
                }
                finally
                {
                    // A process that reached the end of its output exits by itself; any other exit path kills it.
                    if (!drained || cancellation.IsCancellationRequested) Kill(process);
                    process.WaitForExit();
                }
            }

            // Report cancellation and failures; an early stop always succeeds.
            cancellation.ThrowIfCancellationRequested();
            if (stopped || process.ExitCode == 0 || process.ExitCode == 1) return;
            string message;
            lock (stderr) message = stderr.ToString().Trim();
            throw new InvalidOperationException($"Ripgrep search failed (exit {process.ExitCode}): {(message.Length > 0 ? message : "process terminated unexpectedly")}");
        }

        private static void Kill(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException || error is Win32Exception) { /* Already exited. */ }
        }

        /// <summary>Quotes one argument by the Windows command-line rules that ripgrep's parser follows.</summary>
        internal static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;

            var quoted = new StringBuilder("\"");
            for (var index = 0; index < arg.Length; index++)
            {
                // Backslashes are literal unless they precede a quote or the closing quote.
                var backslashes = 0;
                while (index < arg.Length && arg[index] == '\\') { backslashes++; index++; }
                if (index == arg.Length) { quoted.Append('\\', backslashes * 2); break; }
                if (arg[index] == '"') quoted.Append('\\', backslashes * 2 + 1).Append('"');
                else quoted.Append('\\', backslashes).Append(arg[index]);
            }

            return quoted.Append('"').ToString();
        }
    }
}
