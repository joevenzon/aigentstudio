using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AigentStudio.Core
{
    /// <summary>
    /// Reads displayable reasoning from wire items. Only explicit plaintext fields are read; encrypted reasoning
    /// is kept for replay and never displayed.
    /// </summary>
    public static class Reasoning
    {
        public const string NoReasoningText = "The provider did not return readable reasoning text or a summary.";
        private const string LegacyPlaceholder = "The model used reasoning but did not expose a summary.";

        /// <summary>Joins a string, or the nonblank <c>text</c> fields of an array, with newlines.</summary>
        private static string TextParts(JsonNode? value)
        {
            if (Json.IsString(value, out var text)) return text;
            if (value is not JsonArray array) return "";
            return string.Join("\n", array.Select(part => Json.IsString(part, out var s) ? s
                : part is JsonObject obj && Json.Str(obj, "text") is string t ? t : "").Where(s => s.Trim().Length > 0));
        }

        /// <summary>
        /// Returns the text to show for a reasoning item and its source: <c>summary</c> when the API returned a
        /// summary, else <c>raw</c> for plaintext reasoning. Returns null when the item has no readable text.
        /// </summary>
        public static (string Text, string Source)? Display(JsonObject item)
        {
            var summary = TextParts(item["summary"]);
            if (summary.Trim().Length > 0) return (summary, "summary");

            foreach (var key in new[] { "content", "reasoning_content", "reasoning", "text" })
            {
                var text = TextParts(item[key]);
                if (text.Trim().Length > 0) return (text, "raw");
            }

            return null;
        }

        /// <summary>Replaces placeholder reasoning parts of a reopened turn with text recovered from its saved context.</summary>
        public static void RestoreParts(Turn turn)
        {
            var items = turn.Context.Where(item => Json.Str(item, "type") == "reasoning").ToList();
            var index = 0;
            foreach (var part in turn.Parts.Where(part => part.Kind == "reasoning"))
            {
                var item = index < items.Count ? items[index] : null;
                index++;
                if (part.Text != LegacyPlaceholder && part.Text != NoReasoningText) continue;

                var display = item == null ? null : Display(item);
                part.Text = display?.Text ?? NoReasoningText;
                part.ReasoningSource = display?.Source ?? "unavailable";
            }
        }
    }

    /// <summary>Limits the text of tool results that the model and the chat file keep.</summary>
    public static class ToolResults
    {
        public const int DefaultMaxChars = 20000;

        /// <summary>
        /// Returns the text unchanged when it fits (or the limit is 0), else a prefix plus a notice that tells the
        /// model how much was omitted. The cut never splits a UTF-16 surrogate pair. Images are not affected.
        /// </summary>
        public static string Truncate(string text, long maxChars)
        {
            if (maxChars == 0 || text.Length <= maxChars) return text;

            var end = (int)maxChars;
            if (char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end--;
            return $"{text.Substring(0, end)}\n\n[Tool result truncated: showing {end} of {text.Length} characters; {text.Length - end} characters omitted. Request a smaller or more specific result if needed.]";
        }
    }

    /// <summary>Checks links before they leave the chat UI.</summary>
    public static class Links
    {
        /// <summary>
        /// Returns a normalized URL when the link is http, https, or mailto (with an address), else null.
        /// Text with control characters or spaces, or longer than 10,000 characters, is rejected.
        /// </summary>
        public static string? SafeLinkUrl(string? raw)
        {
            if (raw == null || raw.Length > 10000 || raw.Any(c => c <= ' ' || c == '\u007f')) return null;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var url)) return null;
            if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeMailto) return null;
            if (url.Scheme == Uri.UriSchemeMailto && url.OriginalString.Length <= "mailto:".Length) return null;
            return url.AbsoluteUri;
        }
    }

    /// <summary>Loads the workspace instruction file (<c>agents.md</c>) that a new chat snapshots.</summary>
    public static class Instructions
    {
        /// <summary>
        /// Reads <c>agents.md</c> from the workspace root only. The name match ignores case, and <c>AGENTS.md</c>
        /// wins over other spellings. Returns null without a directory, without a matching file, or when the file
        /// is blank. Throws when the directory or a matching entry cannot be read (for example, a directory named
        /// agents.md), so the caller can report it. The text is kept exactly, including any byte order mark.
        /// </summary>
        public static WorkspaceInstructions? Read(string? directory)
        {
            if (directory == null) return null;

            // Ordinal sort gives a stable choice when several spellings exist.
            var candidates = Directory.EnumerateFileSystemEntries(directory).Select(System.IO.Path.GetFileName)
                .Where(name => string.Equals(name, "agents.md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(name => name, StringComparer.Ordinal).ToList();
            var chosen = candidates.Contains("AGENTS.md") ? "AGENTS.md" : candidates.FirstOrDefault();
            if (chosen == null) return null;

            // Decode without stripping the byte order mark, then treat whitespace-only text as absent.
            var path = System.IO.Path.Combine(directory, chosen);
            var text = new UTF8Encoding(false).GetString(File.ReadAllBytes(path));
            return text.Trim().Trim('﻿').Trim().Length > 0 ? new WorkspaceInstructions { Path = path, Text = text } : null;
        }
    }
}
