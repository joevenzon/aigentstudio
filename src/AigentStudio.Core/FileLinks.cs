using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AigentStudio.Core
{
    /// <summary>
    /// A file reference from chat text: a path, plus an optional 1-based line, last line of a range, or column.
    /// A reference has an end line or a column, never both.
    /// </summary>
    public sealed class FileReference
    {
        public string Path { get; set; } = "";
        public int? Line { get; set; }
        public int? EndLine { get; set; }
        public int? Column { get; set; }
    }

    /// <summary>An editor's file and selected lines, as reported by the IDE. Null lines mean nothing is selected.</summary>
    public sealed class EditorSelection
    {
        public string Path { get; set; } = "";
        public int? StartLine { get; set; }
        public int? EndLine { get; set; }
    }

    /// <summary>
    /// Validates, formats, and resolves the file references that the chat shows as links. Detecting references in
    /// message text happens in the UI (<c>media/markdown.js</c>); the host checks a clicked reference again here and
    /// only then looks at the file system.
    /// </summary>
    public static class FileLinks
    {
        private static readonly Regex Location = new Regex(@":(\d+)(?:-(\d+)|:(\d+))?$", RegexOptions.CultureInvariant);
        private static readonly Regex Forbidden = new Regex("[\u0000-\u001f\u007f<>\"|?*]", RegexOptions.CultureInvariant);
        private static readonly Regex Drive = new Regex(@"^[a-zA-Z]:[\\/]", RegexOptions.CultureInvariant);
        private static readonly Regex PlainPath = new Regex(@"^[^\s<>()\[\]{}""'`,;@#]+$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Parses an explicit reference such as <c>src/a.cs</c>, <c>src/a.cs:30</c>, <c>src/a.cs:30:5</c>, or
        /// <c>src/a.cs:30-40</c>. Returns null for anything that is not a plain file path: URLs and other schemes,
        /// UNC shares, drive-relative paths, folders (a trailing separator), <c>.</c> and <c>..</c>, characters that
        /// Windows forbids in paths, line or column 0, and ranges that end before they start. This is syntax only;
        /// the file system is not touched.
        /// </summary>
        public static FileReference? Parse(string? raw)
        {
            if (string.IsNullOrEmpty(raw) || raw!.Length > 10000) return null;
            var path = raw;
            var reference = new FileReference();

            // An optional :line, :line-endLine, or :line:column suffix.
            var location = Location.Match(path);
            if (location.Success)
            {
                if (!Positive(location.Groups[1].Value, out var line)) return null;
                reference.Line = line;
                if (location.Groups[2].Success)
                {
                    if (!Positive(location.Groups[2].Value, out var end) || end < line) return null;
                    reference.EndLine = end;
                }
                if (location.Groups[3].Success)
                {
                    if (!Positive(location.Groups[3].Value, out var column)) return null;
                    reference.Column = column;
                }
                path = path.Substring(0, location.Index);
            }

            // A drive prefix is the only colon allowed, so a click can never open a URL or another scheme.
            if (path.Length == 0 || path.Trim() != path || Forbidden.IsMatch(path)) return null;
            var drive = Drive.IsMatch(path);
            if ((drive ? path.Substring(2) : path).Contains(':') || path.StartsWith("//") || path.StartsWith(@"\\") || path.StartsWith(@"/\") || path.StartsWith(@"\/")) return null;
            if (path.EndsWith("/") || path.EndsWith(@"\")) return null;
            var name = path.Split('/', '\\').Last();
            if (name == "." || name == "..") return null;

            reference.Path = path;
            return reference;
        }

        /// <summary>Parses a whole positive number that fits an editor line or column.</summary>
        private static bool Positive(string text, out int value) => int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value) && value > 0;

        /// <summary>
        /// Returns the full path of an existing file for a reference path. Drive paths are used as they are; a path
        /// that starts with a separator is rooted on the workspace drive; other paths are relative to the workspace
        /// root. Only that exact path is checked; nothing is searched. Throws <see cref="InvalidOperationException"/>
        /// for an invalid path, a relative path without a workspace, or a missing file.
        /// </summary>
        public static string Resolve(string? workspaceRoot, string? path)
        {
            var reference = Parse(path);
            if (reference == null || reference.Line != null || reference.Path != path) throw new InvalidOperationException("Invalid file path.");

            // Find the one candidate path.
            string full;
            if (Drive.IsMatch(path!)) full = System.IO.Path.GetFullPath(path!);
            else if (workspaceRoot == null) throw new InvalidOperationException("Open a solution or folder to follow relative file links.");
            else if (path!.StartsWith("/") || path.StartsWith(@"\")) full = System.IO.Path.GetFullPath(System.IO.Path.GetPathRoot(workspaceRoot) + path.Substring(1));
            else full = System.IO.Path.GetFullPath(System.IO.Path.Combine(workspaceRoot, path));

            if (!File.Exists(full)) throw new InvalidOperationException($"File not found: {path}");
            return full;
        }

        /// <summary>
        /// Formats an editor selection as a reference for the composer: <c>@path</c>, <c>@path:line</c>, or
        /// <c>@path:start-end</c>. Files inside the workspace use a relative path with forward slashes; others keep
        /// their full path. Paths with spaces or punctuation that would end a reference are quoted, as in
        /// <c>@"my folder/a.cs":3</c>. The chat UI shows every form as a file link.
        /// </summary>
        public static string Format(EditorSelection selection, string? workspaceRoot)
        {
            // Prefer a workspace-relative path.
            var path = selection.Path;
            if (workspaceRoot != null)
            {
                var root = workspaceRoot.TrimEnd('\\', '/') + "\\";
                var full = System.IO.Path.GetFullPath(path);
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) path = full.Substring(root.Length).Replace('\\', '/');
            }

            // Lines: one line, or a range.
            var lines = "";
            if (selection.StartLine is int start)
            {
                var end = selection.EndLine ?? start;
                lines = end > start ? $":{start}-{end}" : $":{start}";
            }

            return PlainPath.IsMatch(path) ? $"@{path}{lines}" : $"@\"{path}\"{lines}";
        }
    }
}
