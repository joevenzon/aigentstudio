using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AigentStudio.Core
{
    /// <summary>
    /// A validated Git for Windows Bash installation and where its shells start. <see cref="Fingerprint"/> binds
    /// approvals and grants to the executable, its launch settings, and the workspace; it changes when any of them do.
    /// </summary>
    public sealed class BashSource
    {
        public string ShellPath { get; set; } = "";
        public string InitialDirectory { get; set; } = "";
        public string Fingerprint { get; set; } = "";
    }

    /// <summary>Whether Bash can be offered: a status line for the UI and, when it can, the source to launch.</summary>
    public sealed class BashAvailability
    {
        public string Status { get; set; } = "";
        public BashSource? Source { get; set; }
    }

    /// <summary>
    /// Git Bash discovery and the text protocol of the headless shell: script quoting and the sentinel envelope
    /// that marks where a command's output starts and ends.
    /// </summary>
    public static class Bash
    {
        /// <summary>The key of Bash in <see cref="AuthorizationState.Sources"/>.</summary>
        public const string SourceKey = "@builtin:bash";

        /// <summary>Changes when the launch or envelope protocol changes, so older grants no longer match.</summary>
        private const int ImplementationRevision = 1;

        /// <summary>
        /// Finds a Git for Windows <c>bin\bash.exe</c>. An explicit <paramref name="overridePath"/> is the only
        /// candidate when set; otherwise the standard install folders are tried, then folders derived from PATH
        /// entries (such as <c>Git\cmd</c>). A candidate is accepted only inside a Git for Windows layout
        /// (<c>cmd\git.exe</c> and <c>usr\bin\bash.exe</c> next to <c>bin</c>), which rejects the WSL
        /// <c>bash.exe</c> and the <c>git-bash.exe</c> launcher. Never throws; problems become the status text.
        /// Bash needs a workspace, which is also its starting directory. <paramref name="environment"/> reads
        /// environment variables (for tests).
        /// </summary>
        public static BashAvailability Discover(bool enabled, string overridePath, string? workspace, Func<string, string?>? environment = null)
        {
            if (!enabled) return new BashAvailability { Status = "Disabled in settings." };
            if (workspace == null) return new BashAvailability { Status = "Unavailable: open a solution or folder to use Bash." };
            environment ??= Environment.GetEnvironmentVariable;

            // Standard install folders first, then installs found through PATH.
            var candidates = new List<string>();
            if (overridePath.Length > 0) candidates.Add(overridePath);
            else
            {
                foreach (var root in new[] { environment("ProgramW6432"), environment("ProgramFiles"), environment("ProgramFiles(x86)") })
                {
                    if (!string.IsNullOrEmpty(root)) candidates.Add(Path.Combine(root, "Git", "bin", "bash.exe"));
                }

                var local = environment("LOCALAPPDATA");
                if (!string.IsNullOrEmpty(local)) candidates.Add(Path.Combine(local, "Programs", "Git", "bin", "bash.exe"));
                foreach (var entry in (environment("PATH") ?? "").Split(';').Where(entry => entry.Trim().Length > 0))
                {
                    try
                    {
                        var parent = Path.GetDirectoryName(entry.Trim().TrimEnd('\\', '/'));
                        if (parent == null) continue;
                        candidates.Add(Path.Combine(parent, "bin", "bash.exe"));
                        var grandparent = Path.GetDirectoryName(parent);
                        if (grandparent != null) candidates.Add(Path.Combine(grandparent, "bin", "bash.exe"));
                    }
                    catch (ArgumentException) { /* Malformed PATH entries are skipped. */ }
                }
            }

            // The first valid Git for Windows layout wins.
            foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var shell = Validate(candidate);
                if (shell == null) continue;
                var executable = new FileInfo(shell);
                var initialDirectory = Path.GetFullPath(workspace);
                var fingerprint = Json.RequestHash(new JsonObject
                {
                    ["implementation"] = ImplementationRevision, ["shellPath"] = shell, ["overridePath"] = overridePath,
                    ["initialDirectory"] = initialDirectory, ["size"] = executable.Length, ["modified"] = executable.LastWriteTimeUtc.Ticks,
                });
                return new BashAvailability
                {
                    Status = $"Ready: Git Bash at {shell}",
                    Source = new BashSource { ShellPath = shell, InitialDirectory = initialDirectory, Fingerprint = fingerprint },
                };
            }

            return new BashAvailability
            {
                Status = overridePath.Length > 0
                    ? "Unavailable: the configured Bash path is not bin\\bash.exe of a Git for Windows installation."
                    : "Unavailable: Git for Windows was not found. Install it or set the Bash path in settings.",
            };
        }

        /// <summary>Returns the full path when a candidate is <c>bin\bash.exe</c> of a Git for Windows install, else null.</summary>
        private static string? Validate(string candidate)
        {
            try
            {
                if (!Path.IsPathRooted(candidate)) return null;
                var full = Path.GetFullPath(candidate);
                var bin = Path.GetDirectoryName(full);
                if (!string.Equals(Path.GetFileName(full), "bash.exe", StringComparison.OrdinalIgnoreCase) || bin == null
                    || !string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;

                var root = Path.GetDirectoryName(bin);
                if (root == null || !File.Exists(Path.Combine(root, "cmd", "git.exe")) || !File.Exists(Path.Combine(root, "usr", "bin", "bash.exe"))) return null;
                return full;
            }
            catch (Exception error) when (error is ArgumentException || error is IOException || error is NotSupportedException || error is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// Quotes source as one Bash ANSI-C string (<c>$'...'</c>). Printable ASCII is kept, quotes and backslashes
        /// are escaped, and every other character is written as its UTF-8 bytes (<c>\xNN</c>). The result is pure
        /// ASCII on one line, so it cannot end the envelope early and does not depend on the pipe's encoding.
        /// </summary>
        public static string Quote(string source)
        {
            var quoted = new StringBuilder("$'");
            foreach (var b in new UTF8Encoding(false).GetBytes(source))
            {
                if (b == (byte)'\'' || b == (byte)'\\') quoted.Append('\\').Append((char)b);
                else if (b >= 0x20 && b < 0x7f) quoted.Append((char)b);
                else quoted.Append("\\x").Append(b.ToString("x2"));
            }

            return quoted.Append('\'').ToString();
        }

        /// <summary>
        /// Builds the line that runs one command in the persistent shell. It prints the start marker, evaluates the
        /// source in the current shell (so <c>cd</c>, variables, and functions persist) with stdin from
        /// <c>/dev/null</c>, then prints a line with the end marker, the exit status, and the Windows form of the
        /// current directory (<see cref="EndLine"/>). The markers are random per call, so command output cannot
        /// forge them.
        /// <para>
        /// The source runs inside a one-pass loop, and an INT trap breaks out of every loop. So SIGINT (see
        /// <see cref="BashShell"/>) ends the running program and skips the remaining top-level commands, like Ctrl+C
        /// at a prompt, while the shell itself survives. Inside a shell function the break cannot leave the
        /// function, so its remaining commands and its callers still run. The trap is set again on every call in
        /// case a command replaced it.
        /// </para>
        /// </summary>
        public static string Envelope(string source, string startMarker, string endMarker) =>
            $"builtin printf '%s\\n' {startMarker}; builtin trap 'builtin break 1000 2>/dev/null' INT; "
            + $"for __aigent_pass in 1; do builtin eval -- {Quote(source)} < /dev/null; done; {EndLine(endMarker, "\"$?\"")}\n";

        /// <summary>
        /// Builds the startup line: merge stderr into stdout for the rest of the shell's life, then print the ready
        /// marker with <c>processGroup:windowsProcessId</c> and the current directory.
        /// </summary>
        public static string Startup(string readyMarker) =>
            "exec 2>&1; IFS= read -r __aigent_pgid < /proc/$$/pgid; IFS= read -r __aigent_winpid < /proc/$$/winpid; "
            + $"{EndLine(readyMarker, "\"${__aigent_pgid:-0}:${__aigent_winpid:-0}\"")}\n";

        /// <summary>
        /// Prints <c>\n MARKER VALUE DIRECTORY\n</c>. <c>pwd -W</c> gives the Windows path (<c>C:/...</c>) without
        /// starting a process; an empty directory means it is unknown.
        /// </summary>
        private static string EndLine(string marker, string value) =>
            $"builtin printf '\\n%s %s ' {marker} {value}; builtin pwd -W 2>/dev/null || builtin echo";

        /// <summary>Returns a new random marker for <see cref="Envelope"/> or <see cref="Startup"/>.</summary>
        public static string NewMarker() => "__AIGENT_" + Guid.NewGuid().ToString("N");

        /// <summary>
        /// Converts a directory reported by <c>pwd -W</c> (<c>C:/Users/x</c>) to backslash form. Anything else is
        /// returned unchanged.
        /// </summary>
        public static string WindowsPath(string reported) =>
            Regex.IsMatch(reported, "^[A-Za-z]:/") || reported.StartsWith("//", StringComparison.Ordinal) ? reported.Replace('/', '\\') : reported;

        /// <summary>Compares two Windows directories, ignoring case and trailing separators.</summary>
        public static bool SameDirectory(string a, string b) =>
            string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Removes terminal control sequences (CSI, OSC and other strings, two-character escapes) and normalizes CRLF
    /// and lone CR to LF. It keeps parser state between chunks, so a sequence split across reads is still removed.
    /// Control payloads are dropped, never interpreted.
    /// </summary>
    public sealed class TerminalText
    {
        private enum State { Text, Escape, EscapeIntermediate, Csi, String, StringEscape }

        private State state = State.Text;
        private bool carriageReturn;

        /// <summary>Returns the normalized text of the next chunk.</summary>
        public string Push(string chunk)
        {
            var output = new StringBuilder(chunk.Length);
            foreach (var c in chunk)
            {
                // Inside a control sequence: wait for its terminator.
                switch (state)
                {
                    case State.StringEscape:
                        state = c == '\\' ? State.Text : State.String;
                        continue;
                    case State.String:
                        if (c == '\x07' || c == '\x9c') state = State.Text;
                        else if (c == '\x1b') state = State.StringEscape;
                        continue;
                    case State.Csi:
                        if (c >= '@' && c <= '~') state = State.Text;
                        continue;
                    case State.EscapeIntermediate:
                        if (c >= '0' && c <= '~') state = State.Text;
                        continue;
                    case State.Escape:
                        state = c == '[' ? State.Csi : "]P^_X".IndexOf(c) >= 0 ? State.String : c >= ' ' && c <= '/' ? State.EscapeIntermediate : State.Text;
                        continue;
                }

                // CRLF becomes one newline, including when split between chunks.
                if (carriageReturn)
                {
                    output.Append('\n');
                    carriageReturn = false;
                    if (c == '\n') continue;
                }

                // Start of a control sequence, or a character to keep.
                if (c == '\r') carriageReturn = true;
                else if (c == '\x1b') state = State.Escape;
                else if (c == '\x9b') state = State.Csi;
                else if (c == '\x90' || c == '\x9d' || c == '\x9e' || c == '\x9f') state = State.String;
                else if (c == '\n' || c == '\t' || (c >= ' ' && !(c >= '\x7f' && c <= '\x9f'))) output.Append(c);
            }

            return output.ToString();
        }

        /// <summary>Flushes a trailing carriage return; an unfinished control sequence is dropped.</summary>
        public string Finish()
        {
            var result = carriageReturn ? "\n" : "";
            carriageReturn = false;
            return result;
        }
    }

    /// <summary>
    /// Finds and ends Windows process trees by parent process ID. The Git Bash launcher starts the real shell as a
    /// Windows child, so this reaches the shell even before it reports its own IDs. Commands the shell runs are not
    /// reliably Windows children (MSYS <c>exec</c> leaves their parent as an ended process), so they are stopped
    /// with MSYS signals instead.
    /// </summary>
    internal static class ProcessTree
    {
        /// <summary>Returns the IDs of every live descendant of a process, parents before children.</summary>
        public static List<int> Descendants(int root)
        {
            // Snapshot every process with its parent.
            var children = new Dictionary<int, List<int>>();
            var snapshot = CreateToolhelp32Snapshot(0x2, 0);
            if (snapshot == new IntPtr(-1)) throw new Win32Exception();
            try
            {
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                {
                    var parent = (int)entry.ParentProcessId;
                    if (!children.TryGetValue(parent, out var list)) children[parent] = list = new List<int>();
                    if ((int)entry.ProcessId != parent) list.Add((int)entry.ProcessId);
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }

            // Walk down from the root; the visited set guards against reused IDs forming a cycle.
            var result = new List<int>();
            var visited = new HashSet<int> { root };
            var queue = new Queue<int>(new[] { root });
            while (queue.Count > 0)
            {
                if (!children.TryGetValue(queue.Dequeue(), out var list)) continue;
                foreach (var child in list.Where(visited.Add))
                {
                    result.Add(child);
                    queue.Enqueue(child);
                }
            }

            return result;
        }

        /// <summary>Terminates processes by ID. Processes that already ended or cannot be opened are skipped.</summary>
        public static void Kill(IEnumerable<int> ids)
        {
            foreach (var id in ids)
            {
                try
                {
                    using var process = Process.GetProcessById(id);
                    process.Kill();
                }
                catch (Exception error) when (error is ArgumentException || error is InvalidOperationException || error is Win32Exception || error is NotSupportedException)
                {
                    // Already gone or not ours to end.
                }
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
