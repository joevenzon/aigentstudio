using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace AigentStudio.Core
{
    /// <summary>A path checked by <see cref="WorkspaceFiles.Resolve"/>.</summary>
    public sealed class ResolvedPath
    {
        /// <summary>The full path as requested (links not resolved), used for display.</summary>
        public string Requested { get; set; } = "";

        /// <summary>The path with every link resolved; a missing suffix is appended to its canonical parent.</summary>
        public string Canonical { get; set; } = "";

        public bool Exists { get; set; }
    }

    /// <summary>The bytes of a file and the metadata used to detect external changes before a replace.</summary>
    public sealed class FileSnapshot
    {
        public byte[] Bytes { get; set; } = new byte[0];
        public DateTime LastWriteUtc { get; set; }
        public long Length { get; set; }
    }

    /// <summary>
    /// Confines file access to one workspace root and performs atomic, conflict-checked writes. Every path is
    /// resolved through symbolic links and junctions, and access is denied when the requested or the resolved
    /// path leaves the root. These checks are application confinement, not an operating-system sandbox: they do
    /// not defend against another process that swaps links while a call runs. Methods are synchronous; callers run
    /// them off the UI thread. Errors are thrown as exceptions with messages meant for the model.
    /// </summary>
    public sealed class WorkspaceFiles
    {
        // One gate for all writes in the process, so two chats or two link spellings cannot interleave a replace.
        private static readonly SemaphoreSlim WriteGate = new SemaphoreSlim(1, 1);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly Regex BinaryCharacters = new Regex("[\u0000-\u0008\u000b\u000e-\u001a\u001c-\u001f]", RegexOptions.CultureInvariant);

        private readonly IFileChangeObserver? observer;

        /// <summary>The canonical workspace root.</summary>
        public string Root { get; }

        /// <summary>
        /// Resolves the root through links. Throws when it is not an existing directory. The optional
        /// <paramref name="observer"/> is told about every replacement this instance makes.
        /// </summary>
        public WorkspaceFiles(string root, IFileChangeObserver? observer = null)
        {
            var full = Path.GetFullPath(root);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Workspace folder must be an existing directory: {root}");
            Root = RealPath(full);
            this.observer = observer;
        }

        // ----- Path resolution -----

        /// <summary>
        /// Resolves a path relative to the root (or absolute) and checks confinement. Rejects NUL characters,
        /// Windows device paths, and alternate data streams. With <paramref name="allowMissing"/>, a path whose tail
        /// does not exist yet is allowed (for writes); otherwise a missing path throws. A dangling link throws.
        /// </summary>
        public ResolvedPath Resolve(string? input, bool allowMissing = false)
        {
            input = string.IsNullOrEmpty(input) ? "." : input!;
            if (input.IndexOf('\0') >= 0) throw new ArgumentException("Paths must not contain NUL characters.");
            if (Regex.IsMatch(input, @"^[\\/]{2}[?.][\\/]")) throw new ArgumentException("Windows device paths and alternate data streams are not supported.");

            // Normalize lexically, as Windows does, then check the requested spelling.
            string requested;
            try { requested = Path.GetFullPath(Path.Combine(Root, input)); }
            catch (Exception error) when (error is ArgumentException || error is NotSupportedException || error is PathTooLongException)
            {
                throw new ArgumentException($"Invalid path: {input}");
            }

            if (requested.Substring(Path.GetPathRoot(requested)!.Length).IndexOf(':') >= 0) throw new ArgumentException("Windows device paths and alternate data streams are not supported.");
            AssertInside(requested);

            // Find the deepest existing ancestor. Missing components cannot be links, so resolving it covers every link.
            var existing = requested;
            var missing = new List<string>();
            while (!Exists(existing))
            {
                if (!allowMissing) throw new FileNotFoundException($"Path not found: {Display(requested)}");
                missing.Insert(0, Path.GetFileName(existing));
                existing = Path.GetDirectoryName(existing)!;
            }

            if (missing.Count > 0 && !Directory.Exists(existing)) throw new IOException($"Path component is not a directory: {Display(existing)}");

            // The resolved location must also stay inside.
            var canonical = RealPath(existing);
            if (missing.Count > 0) canonical = Path.Combine(canonical, Path.Combine(missing.ToArray()));
            AssertInside(canonical);
            return new ResolvedPath { Requested = requested, Canonical = canonical, Exists = missing.Count == 0 };
        }

        /// <summary>Resolves an existing directory; throws when the path is missing or a file.</summary>
        public ResolvedPath ResolveDirectory(string? input)
        {
            var resolved = Resolve(input);
            if (!Directory.Exists(resolved.Canonical)) throw new IOException($"Expected a directory: {Display(resolved.Requested)}");
            return resolved;
        }

        /// <summary>Returns true when the path is inside the root (or is the root), comparing without case.</summary>
        public bool IsInside(string path)
        {
            var root = Root.TrimEnd('\\') + "\\";
            return string.Equals(path.TrimEnd('\\'), Root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        private void AssertInside(string path)
        {
            if (!IsInside(path)) throw new UnauthorizedAccessException($"Access denied outside base folder: {path}");
        }

        /// <summary>Returns the workspace-relative path with forward slashes ("." for the root), or the full path when outside.</summary>
        public string Display(string path)
        {
            if (!IsInside(path)) return path.Replace('\\', '/');
            var relative = path.Length <= Root.TrimEnd('\\').Length ? "" : path.Substring(Root.TrimEnd('\\').Length + 1);
            return relative.Length == 0 ? "." : relative.Replace('\\', '/');
        }

        /// <summary>Returns true for an existing file, directory, or link (a dangling link counts as existing).</summary>
        private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

        // ----- Reading -----

        /// <summary>Reads a regular file with its change metadata. Throws for directories and missing files.</summary>
        public FileSnapshot Snapshot(ResolvedPath target)
        {
            if (Directory.Exists(target.Canonical)) throw new IOException($"Expected a regular file: {Display(target.Requested)}");
            var info = new FileInfo(target.Canonical);
            var bytes = File.ReadAllBytes(target.Canonical);
            return new FileSnapshot { Bytes = bytes, LastWriteUtc = info.LastWriteTimeUtc, Length = info.Length };
        }

        /// <summary>
        /// Decodes strict UTF-8, keeping a byte order mark as a character so edits preserve it. Throws for invalid
        /// UTF-8 (silent replacement could corrupt an edited file) and for binary control characters.
        /// </summary>
        public static string DecodeText(byte[] bytes)
        {
            string text;
            try { text = StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("Cannot decode this file as UTF-8. Convert its encoding before reading or editing it.");
            }

            if (BinaryCharacters.IsMatch(text)) throw new InvalidDataException("Unsupported binary content. Only UTF-8 text and supported images can be read.");
            return text;
        }

        // ----- Writing -----

        /// <summary>
        /// Runs a write under the process-wide write gate. The target is resolved before and after waiting; a change
        /// of its resolved location in between is a conflict. Throws <see cref="OperationCanceledException"/> when
        /// cancelled while waiting.
        /// </summary>
        public T Mutate<T>(string input, Func<ResolvedPath, T> operation, CancellationToken cancellation)
        {
            var initial = Resolve(input, true);
            WriteGate.Wait(cancellation);
            try
            {
                var fresh = Resolve(input, true);
                if (!SamePath(initial.Canonical, fresh.Canonical)) throw new IOException($"Conflict: the target changed while waiting to write: {input}");
                return operation(fresh);
            }
            finally
            {
                WriteGate.Release();
            }
        }

        /// <summary>
        /// Replaces (or creates) a file atomically. Missing parent folders are created. The new bytes are written to
        /// a temporary file beside the target, the target is checked for external changes against
        /// <paramref name="original"/> (or for having appeared, when creating), and the temporary file then replaces
        /// it in one step. When another process briefly holds the target, the check and the swap are retried for a
        /// short time. There is no non-atomic fallback. The temporary file never survives a failure. The observer, if
        /// any, is called before the conflict check (its failure aborts the write) and after the swap.
        /// </summary>
        public void Replace(ResolvedPath target, byte[] bytes, FileSnapshot? original, CancellationToken cancellation)
        {
            // Create parents, then confirm the target still resolves to the same place.
            Directory.CreateDirectory(Path.GetDirectoryName(target.Canonical)!);
            var fresh = Resolve(target.Requested, true);
            AssertSameTarget(target, fresh);

            var temporary = Path.Combine(Path.GetDirectoryName(fresh.Canonical)!, $".aigent-{Guid.NewGuid()}.tmp");
            try
            {
                // Write and flush the new content beside the target.
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                // Let the observer save the original; the conflict check below still covers changes made meanwhile.
                observer?.BeforeReplace(fresh, original?.Bytes);

                for (var attempt = 1; ; attempt++)
                {
                    // Refuse when the file changed, vanished, or appeared since it was read.
                    fresh = Resolve(target.Requested, true);
                    AssertSameTarget(target, fresh);
                    if (original != null)
                    {
                        if (!fresh.Exists) throw new IOException($"Conflict: file was removed: {Display(target.Requested)}");
                        var current = Snapshot(fresh);
                        if (current.LastWriteUtc != original.LastWriteUtc || current.Length != original.Length || !current.Bytes.SequenceEqual(original.Bytes))
                        {
                            throw new IOException($"Conflict: file changed externally; no replacement applied: {Display(target.Requested)}");
                        }
                    }
                    else if (fresh.Exists)
                    {
                        throw new IOException($"Conflict: a file appeared before creation: {Display(target.Requested)}");
                    }

                    // Swap in one step. Move refuses to overwrite, so a file created meanwhile is not lost.
                    cancellation.ThrowIfCancellationRequested();
                    if (original == null)
                    {
                        File.Move(temporary, fresh.Canonical);
                        break;
                    }

                    if (TrySwap(temporary, fresh.Canonical, attempt == ReplaceAttempts)) break;

                    // Another process (an editor reloading the file, a virus scanner, an indexer) briefly holds the
                    // target. Nothing changed, so wait and check again.
                    cancellation.WaitHandle.WaitOne(ReplaceRetryDelayMs * attempt);
                }

                // The new content is in place; cancellation can no longer undo it.
                observer?.AfterReplace(fresh);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { /* A leftover temporary file is harmless and uniquely named. */ }
            }
        }

        private const int ReplaceAttempts = 8;
        private const int ReplaceRetryDelayMs = 50;
        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;
        private const int ErrorUnableToRemoveReplaced = 1175;
        private const int ErrorUnableToMoveReplacement = 1176;

        /// <summary>
        /// Replaces <paramref name="target"/> with <paramref name="temporary"/> in one step. Returns true on success
        /// and false when another process briefly holds the target and both files are unchanged, so the caller can
        /// retry. With <paramref name="last"/>, that case throws instead. When Windows removed the target but could
        /// not rename the temporary file, the rename is finished here so the new content is never lost. Other errors
        /// are thrown.
        /// </summary>
        private bool TrySwap(string temporary, string target, bool last)
        {
            try
            {
                File.Replace(temporary, target, null);
                return true;
            }
            catch (IOException error)
            {
                var code = error.HResult & 0xFFFF;

                // The target is gone and the new content still has the temporary name: finish the swap.
                if (code == ErrorUnableToMoveReplacement && !File.Exists(target) && File.Exists(temporary))
                {
                    File.Move(temporary, target);
                    return true;
                }

                // A transient lock leaves both files as they were.
                var locked = code == ErrorUnableToRemoveReplaced || code == ErrorSharingViolation || code == ErrorLockViolation;
                if (!locked) throw;
                if (last) throw new IOException($"The file is in use by another program; no replacement applied: {Display(target)}", error);
                return false;
            }
        }

        private void AssertSameTarget(ResolvedPath initial, ResolvedPath fresh)
        {
            if (!SamePath(initial.Canonical, fresh.Canonical)) throw new IOException($"Conflict: filesystem target changed: {Display(initial.Requested)}");
        }

        private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // ----- Link resolution -----

        private const uint FileFlagBackupSemantics = 0x02000000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder buffer, uint length, uint flags);

        /// <summary>
        /// Returns the final path of an existing file or directory with every symbolic link and junction resolved.
        /// Throws <see cref="IOException"/> when the path cannot be opened, for example a dangling link.
        /// </summary>
        public static string RealPath(string path)
        {
            using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException($"Dangling link or inaccessible path cannot be accessed: {path} (error {Marshal.GetLastWin32Error()})");

            // Ask for the size first, then read the path.
            var size = GetFinalPathNameByHandleW(handle, new StringBuilder(0), 0, 0);
            var buffer = new StringBuilder((int)size + 1);
            if (size == 0 || GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0) == 0) throw new IOException($"Cannot resolve path: {path} (error {Marshal.GetLastWin32Error()})");

            // Drop the \\?\ prefix that the API always returns.
            var final = buffer.ToString();
            if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + final.Substring(8);
            if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) return final.Substring(4);
            return final;
        }
    }
}
