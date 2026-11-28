using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>
    /// How one Bash command ended. <see cref="Status"/> is <c>completed</c> (the end marker arrived), <c>timeout</c>,
    /// <c>interrupted</c>, <c>closed</c> (the shell exited or was discarded), <c>capture_failure</c>, or
    /// <c>dispatch_failure</c>. <see cref="ExitCode"/> is null when the exit status is unknown.
    /// </summary>
    internal sealed class BashOutcome
    {
        public string Status = "";
        public long? ExitCode;
        public string Output = "";
        public bool Truncated;
    }

    /// <summary>
    /// One headless Git Bash process on pipes (a non-interactive login shell). Commands are written to stdin as
    /// one-line envelopes (see <see cref="Bash.Envelope"/>); a reader thread splits stdout at the random markers to
    /// find each command's output, exit status, and directory. Only one command runs at a time; callers serialize.
    /// Interrupting works like Ctrl+C in a terminal: SIGINT goes to the shell's process group, and the shell itself
    /// survives through its INT trap (see <see cref="Bash.Envelope"/>). A shell that does not then report the end in time is killed with its whole
    /// process group. Thread-safe.
    /// </summary>
    internal sealed class BashShell
    {
        private const int ErrorTailChars = 2000;
        private readonly object gate = new object();
        private readonly Process process;
        private readonly Stream input;
        private readonly string signalHelper;
        private readonly StringBuilder errors = new StringBuilder();
        private Execution? active;
        private bool exited;
        private Process? shellProcess;
        private int processGroup;

        /// <summary>The shell's Windows directory after the last command, or null when unknown.</summary>
        public string? Directory { get; private set; }

        /// <summary>True once the shell process has exited or was killed; it cannot run more commands.</summary>
        public bool Exited { get { lock (gate) return exited; } }

        /// <summary>How long an interrupted command may take to report its end before the shell is killed.</summary>
        public int InterruptGraceMs { get; set; } = 2000;

        /// <summary>
        /// The output of one command (or of startup) and its end. Fed under the shell's lock. Text before the start
        /// marker is dropped; text after it is normalized and captured up to a limit while the rest is drained.
        /// </summary>
        private sealed class Execution
        {
            private readonly string endMarker;
            private readonly int captureChars;
            private readonly TerminalText text = new TerminalText();
            private string? startMarker;
            private string pending = "";

            public readonly StringBuilder Output = new StringBuilder();
            public readonly TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Truncated;
            public string? Value;
            public string? Directory;
            public string? Status;

            /// <summary>Waits for <paramref name="startMarker"/> when set; a capture of 0 keeps no output.</summary>
            public Execution(string? startMarker, string endMarker, int captureChars)
            {
                this.startMarker = startMarker;
                this.endMarker = endMarker;
                this.captureChars = captureChars;
            }

            /// <summary>The end line's value as an exit code, or null when there was no end line or it is not a number.</summary>
            public long? Code => long.TryParse(Value, out var code) ? code : (long?)null;

            /// <summary>Consumes the next stdout text, completing the execution when the full end line has arrived.</summary>
            public void Feed(string chunk)
            {
                if (Done.Task.IsCompleted) return;
                pending += chunk;

                // Skip anything before the start marker (for example output of background jobs).
                if (startMarker != null)
                {
                    var start = pending.IndexOf(startMarker + "\n", StringComparison.Ordinal);
                    if (start < 0)
                    {
                        if (pending.Length > startMarker.Length) pending = pending.Substring(pending.Length - startMarker.Length);
                        return;
                    }

                    pending = pending.Substring(start + startMarker.Length + 1);
                    startMarker = null;
                }

                // Without the end marker, keep only a possible marker prefix back and capture the rest.
                var end = pending.IndexOf("\n" + endMarker + " ", StringComparison.Ordinal);
                if (end < 0)
                {
                    var keep = endMarker.Length + 2;
                    if (pending.Length > keep)
                    {
                        Append(pending.Substring(0, pending.Length - keep));
                        pending = pending.Substring(pending.Length - keep);
                    }

                    return;
                }

                // Capture up to the marker, then wait until its line is complete.
                Append(pending.Substring(0, end));
                pending = pending.Substring(end);
                var lineEnd = pending.IndexOf('\n', 1);
                if (lineEnd < 0) return;

                // The end line holds a value (the exit status) and the directory, which may contain spaces.
                var fields = pending.Substring(endMarker.Length + 2, lineEnd - endMarker.Length - 2).TrimEnd('\r');
                var space = fields.IndexOf(' ');
                Value = space < 0 ? fields : fields.Substring(0, space);
                var directory = space < 0 ? "" : fields.Substring(space + 1);
                Directory = directory.Length == 0 ? null : Bash.WindowsPath(directory);
                pending = "";
                Append(text.Finish());
                Done.TrySetResult(true);
            }

            /// <summary>Ends the execution without an end line (the shell is gone); the first status given wins.</summary>
            public void Finish(string status)
            {
                Status ??= status;
                Done.TrySetResult(false);
            }

            private void Append(string raw)
            {
                var normalized = text.Push(raw);
                if (captureChars <= 0) return;
                var room = captureChars - Output.Length;
                if (normalized.Length > room) Truncated = true;
                Output.Append(normalized, 0, Math.Max(0, Math.Min(room, normalized.Length)));
            }
        }

        private BashShell(Process process, string signalHelper)
        {
            this.process = process;
            this.signalHelper = signalHelper;
            input = process.StandardInput.BaseStream;
        }

        /// <summary>
        /// Starts a login shell in the source's initial directory, with no window. <c>CHERE_INVOKING</c> keeps the
        /// Git Bash profile from changing to the home folder, and <c>TERM=dumb</c> asks programs for plain output.
        /// Throws when the process cannot start.
        /// </summary>
        public static BashShell Start(BashSource source)
        {
            var info = new ProcessStartInfo(source.ShellPath, "--login")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = source.InitialDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            info.Environment["CHERE_INVOKING"] = "1";
            info.Environment["TERM"] = "dumb";

            // Signals are sent by the same installation's usr\bin\bash.exe, which shares the shell's MSYS runtime.
            var helper = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(source.ShellPath)!)!, "usr", "bin", "bash.exe");
            var shell = new BashShell(Process.Start(info) ?? throw new IOException("Git Bash could not be started."), helper);
            _ = Task.Run(shell.ReadOutputAsync);
            _ = Task.Run(shell.ReadErrorsAsync);
            return shell;
        }

        /// <summary>Delivers stdout to the running execution until the pipe closes, then marks the shell exited.</summary>
        private async Task ReadOutputAsync()
        {
            var status = "closed";
            try
            {
                var stream = process.StandardOutput.BaseStream;
                var decoder = new UTF8Encoding(false).GetDecoder();
                var bytes = new byte[8192];
                var chars = new char[decoder.GetCharCount(bytes, 0, bytes.Length) + 4];
                int read;
                while ((read = await stream.ReadAsync(bytes, 0, bytes.Length).ConfigureAwait(false)) > 0)
                {
                    var text = new string(chars, 0, decoder.GetChars(bytes, 0, read, chars, 0));
                    lock (gate) active?.Feed(text);
                }
            }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is InvalidOperationException)
            {
                status = "capture_failure";
            }

            Kill(status);
        }

        /// <summary>Keeps the end of stderr, which holds launcher and early startup errors.</summary>
        private async Task ReadErrorsAsync()
        {
            try
            {
                var buffer = new char[1024];
                int read;
                while ((read = await process.StandardError.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    lock (gate)
                    {
                        errors.Append(buffer, 0, read);
                        if (errors.Length > ErrorTailChars) errors.Remove(0, errors.Length - ErrorTailChars);
                    }
                }
            }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is InvalidOperationException)
            {
                // The output reader reports the shell's end.
            }
        }

        /// <summary>
        /// Waits for the login profile to finish and the shell to report its process group, process ID, and
        /// directory. Kills the shell and throws <see cref="IOException"/> when it exits or does not answer in time.
        /// </summary>
        public async Task ReadyAsync(int timeoutMs, CancellationToken cancellation)
        {
            var marker = Bash.NewMarker();
            var execution = new Execution(null, marker, 0);
            if (!Begin(execution, Bash.Startup(marker))) throw new IOException($"Git Bash exited during startup. {ErrorTail()}");

            // Bound the wait; cancellation and the timeout both discard the half-started shell.
            using (var timeout = new CancellationTokenSource(timeoutMs))
            using (timeout.Token.Register(() => Kill("timeout")))
            using (cancellation.Register(() => Kill("interrupted")))
            {
                await execution.Done.Task.ConfigureAwait(false);
            }

            lock (gate) if (active == execution) active = null;
            cancellation.ThrowIfCancellationRequested();

            // The value is "group:pid"; both are needed to interrupt and to clean up.
            var ids = (execution.Value ?? "").Split(':');
            if (ids.Length != 2 || !int.TryParse(ids[0], out var group) || !int.TryParse(ids[1], out var pid) || group <= 0 || pid <= 0)
            {
                Kill("closed");
                throw new IOException(execution.Status == "timeout"
                    ? $"Git Bash did not become ready within {timeoutMs / 1000} seconds. Check your Bash startup files. {ErrorTail()}"
                    : $"Git Bash exited during startup. {ErrorTail()}");
            }

            // Holding the shell's process handle keeps its ID from being reused before it is killed.
            try { shellProcess = Process.GetProcessById(pid); }
            catch (ArgumentException) { Kill("closed"); throw new IOException($"Git Bash exited during startup. {ErrorTail()}"); }

            processGroup = group;
            Directory = execution.Directory;
        }

        private string ErrorTail()
        {
            lock (gate) return errors.Length == 0 ? "No requested script was sent." : $"Output: {errors.ToString().Trim()} No requested script was sent.";
        }

        /// <summary>
        /// Runs one command and waits for it to end. The script is written before the first await, so a caller's
        /// final checks run immediately before dispatch. Timeout (from dispatch) and cancellation interrupt it.
        /// Never throws for command failures; a failed write kills the shell and reports <c>dispatch_failure</c>.
        /// </summary>
        public async Task<BashOutcome> RunAsync(string command, int timeoutMs, int captureChars, CancellationToken cancellation)
        {
            var start = Bash.NewMarker();
            var end = Bash.NewMarker();
            var execution = new Execution(start, end, captureChars);
            if (!Begin(execution, Bash.Envelope(command, start, end))) execution.Finish("dispatch_failure");

            // Wait for the end; timeout and Stop interrupt only this execution.
            using (var timeout = new CancellationTokenSource(timeoutMs))
            using (timeout.Token.Register(() => Interrupt(execution, "timeout")))
            using (cancellation.Register(() => Interrupt(execution, "interrupted")))
            {
                await execution.Done.Task.ConfigureAwait(false);
            }

            // The directory is known only from a completed end line.
            lock (gate)
            {
                if (active == execution) active = null;
                if (execution.Code != null) Directory = execution.Directory;
                return new BashOutcome
                {
                    Status = execution.Status ?? (execution.Code != null ? "completed" : "closed"),
                    ExitCode = execution.Code,
                    Output = TrimSurrogate(execution.Output.ToString(), execution.Truncated),
                    Truncated = execution.Truncated,
                };
            }
        }

        private static string TrimSurrogate(string text, bool truncated) =>
            truncated && text.Length > 0 && char.IsHighSurrogate(text[text.Length - 1]) ? text.Substring(0, text.Length - 1) : text;

        /// <summary>Makes an execution the active one and writes its script. Returns false (killing the shell) when the write fails.</summary>
        private bool Begin(Execution execution, string script)
        {
            lock (gate)
            {
                if (exited) return false;
                active = execution;
            }

            try
            {
                var bytes = Encoding.ASCII.GetBytes(script);
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
                return true;
            }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException)
            {
                Kill("dispatch_failure");
                return false;
            }
        }

        /// <summary>
        /// Interrupts a running command like Ctrl+C: SIGINT to the shell's process group, then a grace period for
        /// the shell to report the end. A shell that stays busy (for example a builtin loop) is killed. The first
        /// reason given becomes the status. The signal is sent on a pool thread, so callers never wait for it.
        /// </summary>
        private void Interrupt(Execution execution, string reason)
        {
            lock (gate)
            {
                if (execution.Done.Task.IsCompleted || execution.Status != null) return;
                execution.Status = reason;
            }

            _ = Task.Run(async () =>
            {
                if (!Signal("INT")) { Kill(reason); return; }
                await Task.Delay(InterruptGraceMs).ConfigureAwait(false);
                if (!execution.Done.Task.IsCompleted) Kill(reason);
            });
        }

        /// <summary>
        /// Sends a signal to the shell's whole process group (the shell, its commands, and background jobs) through
        /// the MSYS helper. Returns false when the group is unknown or the helper fails.
        /// </summary>
        private bool Signal(string signal)
        {
            if (processGroup <= 0) return false;
            try
            {
                using var helper = Process.Start(new ProcessStartInfo(signalHelper, $"--norc --noprofile -c \"kill -{signal} -- -{processGroup}\"")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                });
                return helper != null && helper.WaitForExit(10000) && helper.ExitCode == 0;
            }
            catch (Exception error) when (error is Win32Exception || error is InvalidOperationException || error is IOException)
            {
                return false;
            }
        }

        /// <summary>
        /// Kills the shell and everything in its process group, and ends the running execution with
        /// <paramref name="status"/> (unless it already has one). Returns at once and ends the processes on a pool
        /// thread, unless <paramref name="wait"/> asks to end them before returning (for shutdown). Safe to call
        /// more than once. Processes that left the shell's process group can survive.
        /// </summary>
        public void Kill(string status, bool wait = false)
        {
            lock (gate)
            {
                active?.Finish(status);
                if (exited) return;
                exited = true;
            }

            if (wait) EndProcesses();
            else _ = Task.Run(EndProcesses);
        }

        /// <summary>Ends the shell's process group, the launcher's Windows tree, and both held processes, then closes stdin.</summary>
        private void EndProcesses()
        {
            // SIGKILL to the group reaches command processes, which are not Windows children of the shell.
            Signal("KILL");

            // The launcher's Windows descendants include the shell even before it reported its IDs.
            try { ProcessTree.Kill(ProcessTree.Descendants(process.Id)); }
            catch (Win32Exception) { /* The held handles below still end the shell. */ }

            foreach (var target in new[] { shellProcess, process })
            {
                try { target?.Kill(); }
                catch (Exception error) when (error is ArgumentException || error is InvalidOperationException || error is Win32Exception)
                {
                    // Already gone.
                }
            }

            try { input.Dispose(); } catch (Exception) { /* The pipe is already closed. */ }
        }
    }

    /// <summary>
    /// A chat's shell slot. The generation identifies one shell lifetime; a replaced record is never reused.
    /// </summary>
    internal sealed class BashRecord
    {
        public readonly string Generation = Part.NewId();
        public readonly SemaphoreSlim Slot = new SemaphoreSlim(1, 1);
        public string Fingerprint = "";
        public BashShell? Shell;
    }

    /// <summary>
    /// Owns one persistent Bash shell per chat for the IDE session and serializes each chat's calls. A shell starts
    /// lazily on the first authorized call; <c>cd</c>, variables, and functions then persist across calls and turns.
    /// Each chat record has a generation that changes whenever its shell is lost, so decisions made for one shell
    /// never run in another. Nothing here is saved. <c>notice</c> is called with a chat ID and text when a chat's
    /// shell state is lost. Thread-safe.
    /// </summary>
    public sealed class BashSessions : IDisposable
    {
        private readonly object gate = new object();
        private readonly Dictionary<string, BashRecord> records = new Dictionary<string, BashRecord>();
        private readonly Action<string, string> notice;
        private bool disposed;

        /// <summary>Longest wait for the login profile of a new shell.</summary>
        public int StartupTimeoutMs { get; set; } = 30000;

        /// <summary>How long an interrupted command may take to stop before its shell is killed.</summary>
        public int InterruptGraceMs { get; set; } = 2000;

        /// <summary>Normalized output kept per call; the rest is drained and dropped.</summary>
        public int CaptureChars { get; set; } = 1048576;

        public BashSessions(Action<string, string> notice) { this.notice = notice; }

        /// <summary>
        /// Waits for the chat's exclusive slot and returns a lease with the execution context for approval. No shell
        /// is started here. A record for a different Bash source is discarded first. The lease must be disposed.
        /// </summary>
        public async Task<BashLease> AcquireAsync(string chatId, BashSource source, CancellationToken cancellation)
        {
            while (true)
            {
                // Find or create the chat's record for this source.
                BashRecord record;
                lock (gate)
                {
                    if (disposed) throw new PermissionException("permission_cancelled", "Bash sessions are closed.");
                    if (records.TryGetValue(chatId, out var existing) && existing.Fingerprint != source.Fingerprint) DiscardLocked(chatId, existing, true);
                    if (!records.TryGetValue(chatId, out record!)) records[chatId] = record = new BashRecord { Fingerprint = source.Fingerprint };
                }

                // A record replaced while waiting is stale; wait on the new one instead.
                await record.Slot.WaitAsync(cancellation).ConfigureAwait(false);
                if (IsCurrent(chatId, record)) return new BashLease(this, chatId, record, source);
                record.Slot.Release();
            }
        }

        /// <summary>Discards a chat's shell and its state. Returns false when the chat had no shell record.</summary>
        public bool Reset(string chatId)
        {
            lock (gate)
            {
                if (!records.TryGetValue(chatId, out var record)) return false;
                DiscardLocked(chatId, record, true);
                return true;
            }
        }

        /// <summary>Discards every shell, for example after a configuration or workspace change.</summary>
        public void ResetAll()
        {
            lock (gate)
            {
                foreach (var pair in records.ToList()) DiscardLocked(pair.Key, pair.Value, true);
            }
        }

        /// <summary>Kills every shell before returning (the IDE may exit right after) and refuses new calls.</summary>
        public void Dispose()
        {
            var shells = new List<BashShell>();
            lock (gate)
            {
                disposed = true;
                foreach (var record in records.Values)
                {
                    if (record.Shell != null) shells.Add(record.Shell);
                    record.Shell = null;
                }

                records.Clear();
            }

            foreach (var shell in shells) shell.Kill("closed", wait: true);
        }

        private bool IsCurrent(string chatId, BashRecord record)
        {
            lock (gate) return !disposed && records.TryGetValue(chatId, out var current) && current == record;
        }

        private void EnsureCurrent(string chatId, BashRecord record)
        {
            if (!IsCurrent(chatId, record)) throw new PermissionException("permission_cancelled", "The chat's Bash shell was reset. Request a new decision.");
        }

        /// <summary>Removes a record (if still current) and kills its shell; reports lost state when a shell existed.</summary>
        private void Discard(string chatId, BashRecord record, bool report)
        {
            lock (gate) DiscardLocked(chatId, record, report);
        }

        // Called under the lock. Shell kills do not call back into this class.
        private void DiscardLocked(string chatId, BashRecord record, bool report)
        {
            if (records.TryGetValue(chatId, out var current) && current == record) records.Remove(chatId);
            var shell = record.Shell;
            record.Shell = null;
            if (shell == null) return;
            shell.Kill("closed");
            if (report) notice(chatId, "Bash shell state was lost. The next authorized call starts a fresh shell.");
        }

        /// <summary>Describes the leased shell for approval cards and grants; see <see cref="BashLease.Context"/>.</summary>
        internal JsonObject Context(BashRecord record, BashSource source)
        {
            var shell = record.Shell;
            var context = new JsonObject
            {
                ["shellPath"] = source.ShellPath, ["shellType"] = "git-bash", ["initialDirectory"] = source.InitialDirectory,
                ["generation"] = record.Generation, ["startupRequired"] = shell == null, ["persistent"] = true,
            };
            if (shell?.Directory != null) context["currentDirectory"] = shell.Directory;
            return context;
        }

        /// <summary>
        /// Runs one authorized command in the leased shell, starting the shell when needed. <paramref name="check"/>
        /// re-validates the authorization; it runs before a shell starts (startup runs the user's profile) and again
        /// immediately before the command is written, with nothing awaited in between.
        /// </summary>
        internal async Task<ToolResult> ExecuteAsync(string chatId, BashRecord record, BashSource source, JsonObject context, string command,
            int timeoutMs, Action check, CancellationToken cancellation, CallObserver? observer)
        {
            // A new shell runs startup files, so it needs a valid decision first.
            check();
            EnsureCurrent(chatId, record);
            var shell = record.Shell;
            if (shell == null)
            {
                shell = BashShell.Start(source);
                shell.InterruptGraceMs = InterruptGraceMs;
                lock (gate)
                {
                    if (!IsCurrent(chatId, record)) { shell.Kill("closed"); throw new PermissionException("permission_cancelled", "The chat's Bash shell was reset. Request a new decision."); }
                    record.Shell = shell;
                }

                try { await shell.ReadyAsync(StartupTimeoutMs, cancellation); }
                catch { Discard(chatId, record, false); throw; }
            }

            // Final checks immediately before dispatch.
            observer?.Dispatched?.Invoke();
            check();
            EnsureCurrent(chatId, record);
            if (context["startupRequired"]?.GetValue<bool>() == true && shell.Directory != null && !Bash.SameDirectory(shell.Directory, source.InitialDirectory))
            {
                throw new PermissionException("permission_cancelled", $"Bash startup changed the directory to {shell.Directory}. Request a new decision.");
            }

            var outcome = await shell.RunAsync(command, timeoutMs, CaptureChars, cancellation).ConfigureAwait(false);

            // A shell that ended or was killed loses its state; the next call starts fresh.
            var discarded = shell.Exited;
            if (discarded) Discard(chatId, record, false);
            return Result(outcome, discarded);
        }

        /// <summary>Formats an outcome: host-owned status metadata in the summary, the command output as text.</summary>
        private ToolResult Result(BashOutcome outcome, bool discarded)
        {
            var summary = new StringBuilder($"Bash status: {outcome.Status}; exit code: {(outcome.ExitCode?.ToString() ?? "unknown")}.");
            if (outcome.Truncated) summary.Append($" Output capture truncated at {CaptureChars} characters.");
            if (discarded) summary.Append(" The shell was discarded and its state lost; the next call starts a fresh shell.");
            if (outcome.Status != "completed") summary.Append(" The command may have had effects; it was not replayed.");
            return new ToolResult
            {
                Text = outcome.Output, Summary = summary.ToString(), IsError = outcome.Status != "completed" || outcome.ExitCode != 0,
                Outcome = outcome.Status == "interrupted" ? "permission_cancelled" : null,
            };
        }

        /// <summary>Releases a chat slot taken by <see cref="AcquireAsync"/>.</summary>
        internal static void Release(BashRecord record) => record.Slot.Release();
    }

    /// <summary>
    /// A chat's exclusive use of its Bash shell, from before approval until the command ends. Dispose releases it.
    /// </summary>
    public sealed class BashLease : IDisposable
    {
        private readonly BashSessions owner;
        private readonly string chatId;
        private readonly BashRecord record;
        private readonly BashSource source;
        private int released;

        internal BashLease(BashSessions owner, string chatId, BashRecord record, BashSource source)
        {
            this.owner = owner;
            this.chatId = chatId;
            this.record = record;
            this.source = source;
            Context = owner.Context(record, source);
        }

        /// <summary>
        /// The host-owned execution context shown on approval cards and bound into grants: shell path and type,
        /// initial and known current directory, shell generation, and whether a new shell must start.
        /// </summary>
        public JsonObject Context { get; }

        /// <summary>Runs an authorized command; see <see cref="BashSessions.ExecuteAsync"/>.</summary>
        public Task<ToolResult> ExecuteAsync(string command, int timeoutMs, Action check, CancellationToken cancellation, CallObserver? observer = null) =>
            owner.ExecuteAsync(chatId, record, source, Context, command, timeoutMs, check, cancellation, observer);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0) BashSessions.Release(record);
        }
    }

    /// <summary>
    /// The built-in <c>bash</c> tool of one turn. A call is validated, then waits for the chat's shell slot, is
    /// authorized with the shell's execution context, and runs in the chat's persistent shell. Calls of one chat
    /// run one at a time; different chats run in parallel.
    /// </summary>
    public sealed class BashToolRegistry : IToolRegistry
    {
        private readonly BashSessions sessions;
        private readonly string chatId;
        private readonly BashSource source;
        private readonly IToolAuthorizer authorizer;
        private readonly int timeoutMs;

        /// <summary>The model-facing definition of the tool.</summary>
        public static readonly ToolDefinition Definition = new ToolDefinition
        {
            Name = "bash",
            Description = "Execute Bash source in this chat's persistent Git Bash shell (headless; there is no terminal window). "
                + "The shell starts in the workspace folder. cd, exports, functions, and other shell state persist between calls and turns. "
                + "Output combines stdout and stderr. Stdin is empty, so interactive programs cannot receive input. "
                + "Commands run in the foreground to completion; a timeout or Stop ends the processes the command started.",
            Parameters = (JsonObject)Json.Parse("""
                { "type": "object", "properties": {
                    "command": { "type": "string", "minLength": 1, "description": "Bash source to execute in this chat's persistent shell." },
                    "timeout_ms": { "type": "integer", "minimum": 1, "maximum": 3600000, "description": "Execution timeout; omitted uses the configured tool timeout." }
                  }, "required": ["command"], "additionalProperties": false }
                """)!,
        };

        /// <summary>
        /// Creates the tool for one chat and turn. <paramref name="source"/> is the Bash source captured when the
        /// turn started; <paramref name="timeoutMs"/> applies when a call gives no <c>timeout_ms</c>.
        /// </summary>
        public BashToolRegistry(BashSessions sessions, string chatId, BashSource source, IToolAuthorizer authorizer, int timeoutMs)
        {
            this.sessions = sessions;
            this.chatId = chatId;
            this.source = source;
            this.authorizer = authorizer;
            this.timeoutMs = timeoutMs;
        }

        public IReadOnlyList<ToolDefinition> Definitions { get; } = new[] { Definition };

        /// <summary>The tool picker entry of the Bash tool.</summary>
        public static readonly ToolOption Option = new ToolOption { Name = Definition.Name, Label = Definition.Name, Group = "Built-in tools", Description = Definition.Description };

        public IReadOnlyList<ToolOption> Catalog { get; } = new[] { Option };

        public async Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null)
        {
            // Validate before any approval or shell work.
            cancellation.ThrowIfCancellationRequested();
            if (name != Definition.Name) throw new ArgumentException($"Unknown built-in tool: {name}");
            var input = ToolArguments.Snapshot(args);
            ToolArguments.Validate(Definition.Parameters, input);
            var command = input["command"]!.GetValue<string>();
            if (command.Trim().Length == 0 || command.IndexOf('\0') >= 0) throw new ArgumentException("Bash command must contain non-whitespace source and no NUL characters.");
            var timeout = Json.IsSafeInteger(input["timeout_ms"], out var requested) ? (int)requested : timeoutMs;

            // Hold the chat's shell from approval to the end of the command, so the approved context is the one that runs.
            // These awaits resume on the caller's context, because approval and dispatch call the observer.
            using var lease = await sessions.AcquireAsync(chatId, source, cancellation);
            var authorization = await authorizer.AuthorizeAsync(new ToolRequest
            {
                Source = new ToolSource { Kind = "builtin", Id = "bash", Context = lease.Context },
                ServerId = "@builtin", ToolName = Definition.Name, ServerFingerprint = source.Fingerprint,
                SchemaFingerprint = Json.RequestHash(Definition.Parameters), Arguments = input,
                Description = Definition.Description, InputSchema = Definition.Parameters,
            }, cancellation, observer);
            return await lease.ExecuteAsync(command, timeout, authorization.Check, cancellation, observer);
        }
    }

    /// <summary>
    /// Combines the tool registries of one turn and routes each call to the registry that defines the tool.
    /// Throws at construction when two registries define the same name. The lists are read from the registries
    /// each time, so tools an MCP registry connects later are included; MCP aliases carry a hash suffix and cannot
    /// collide with built-in names. <see cref="CloseAsync"/> closes the file tools and the MCP servers.
    /// </summary>
    public sealed class CompositeToolRegistry : IToolRegistry
    {
        private readonly IReadOnlyList<IToolRegistry> registries;

        public CompositeToolRegistry(params IToolRegistry[] registries)
        {
            this.registries = registries;
            var names = registries.SelectMany(registry => registry.Definitions).Select(tool => tool.Name).ToList();
            var duplicate = names.GroupBy(n => n).FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null) throw new InvalidOperationException($"Duplicate tool name: {duplicate.Key}");
        }

        public IReadOnlyList<ToolDefinition> Definitions => registries.SelectMany(registry => registry.Definitions).ToList();

        public IReadOnlyList<ToolOption> Catalog => registries.SelectMany(registry => registry.Catalog).ToList();

        public Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null)
        {
            var owner = registries.FirstOrDefault(registry => registry.Definitions.Any(tool => tool.Name == name)) ?? throw new ArgumentException($"Unknown tool: {name}");
            return owner.CallAsync(name, args, cancellation, observer);
        }

        /// <summary>Closes the registries that hold resources (the file tools and the MCP servers).</summary>
        public Task CloseAsync() => Task.WhenAll(registries.OfType<FileToolRegistry>().Select(files => files.CloseAsync())
            .Concat(registries.OfType<McpToolRegistry>().Select(mcp => mcp.CloseAsync())));
    }
}
