using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>The fields of a chat that the history list needs.</summary>
    public sealed class SessionSummary
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public ForkedFrom? ForkedFrom { get; set; }
        public string? Workspace { get; set; }

        public static SessionSummary From(Session session) => new SessionSummary
        {
            Id = session.Id, Title = session.Title, CreatedAt = session.CreatedAt, UpdatedAt = session.UpdatedAt,
            ForkedFrom = session.ForkedFrom, Workspace = Sessions.Workspace(session),
        };
    }

    /// <summary>Creates, forks, and identifies chats.</summary>
    public static class Sessions
    {
        /// <summary>Creates an empty chat titled "New chat".</summary>
        public static Session Create()
        {
            var now = Turn.Iso(DateTimeOffset.UtcNow);
            return new Session { Id = Part.NewId(), Title = "New chat", CreatedAt = now, UpdatedAt = now };
        }

        /// <summary>
        /// Returns the workspace root a chat belongs to, or null when unknown. Chats without a recorded workspace
        /// fall back to their file-change workspace, then to the folder of their instruction file.
        /// </summary>
        public static string? Workspace(Session session) =>
            session.Workspace ?? session.FileChangesWorkspace
            ?? (session.WorkspaceInstructions != null ? Path.GetDirectoryName(session.WorkspaceInstructions.Path) : null);

        /// <summary>Compares workspace roots by full path, ignoring case and trailing separators (Windows file systems ignore case).</summary>
        public static bool SameWorkspace(string a, string b) => string.Equals(NormalizeWorkspace(a), NormalizeWorkspace(b), StringComparison.Ordinal);

        /// <summary>Returns a workspace root as a lowercase full path without a trailing separator, for use as a key.</summary>
        public static string NormalizeWorkspace(string path) =>
            Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();

        /// <summary>
        /// Starts a new chat from the history before the chosen user message. The new chat copies the earlier turns,
        /// instructions, workspace, profile, and efforts; the draft holds the chosen message's text, images, and tool
        /// selection. All copies are independent. Throws when the message is not in the chat.
        /// </summary>
        public static (Session Session, Turn Draft) Fork(Session source, string turnId)
        {
            var index = source.Turns.FindIndex(turn => turn.Id == turnId);
            if (index == -1) throw new InvalidOperationException("The selected user message was not found.");

            var copy = Json.FromNode<Session>(Json.ToNode(source))!;
            var selected = copy.Turns[index];
            var session = Create();
            session.WorkspaceInstructions = copy.WorkspaceInstructions;
            session.Workspace = Workspace(source);
            session.ModelProfileId = copy.ModelProfileId;
            session.ReasoningEfforts = copy.ReasoningEfforts;
            session.Title = $"{(source.Title.Length > 65 ? source.Title.Substring(0, 65) : source.Title)} (fork)";
            session.Turns = copy.Turns.Take(index).ToList();
            session.ForkedFrom = new ForkedFrom { SessionId = source.Id, TurnId = turnId };

            var draft = new Turn { Text = selected.Text, Images = selected.Images, EnabledTools = selected.EnabledTools };
            return (session, draft);
        }
    }

    /// <summary>
    /// Stores one JSON file per chat in a folder. Saves are queued: each save serializes a snapshot immediately,
    /// then writes it atomically after earlier saves finish, so later edits cannot change an earlier checkpoint.
    /// Reads wait for queued writes. Files that cannot be read stay on disk for manual recovery.
    /// </summary>
    public sealed class SessionStore
    {
        private static readonly Regex IdPattern = new Regex("^[0-9a-f-]{36}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private readonly string directory;
        private readonly object gate = new object();
        private Task tail = Task.CompletedTask;

        public SessionStore(string directory) { this.directory = directory; }

        private string PathFor(string id)
        {
            if (!IdPattern.IsMatch(id)) throw new ArgumentException("Invalid session id.");
            return Path.Combine(directory, id + ".json");
        }

        /// <summary>Runs a file operation after all earlier ones, on the thread pool, and keeps the queue alive after failures.</summary>
        private Task Enqueue(Action operation)
        {
            lock (gate)
            {
                var task = tail.ContinueWith(_ => operation(), TaskScheduler.Default);
                tail = task.ContinueWith(_ => { }, TaskScheduler.Default);
                return task;
            }
        }

        private Task Pending() { lock (gate) return tail; }

        /// <summary>Lists readable chats, newest update first. Unreadable files are skipped.</summary>
        public async Task<List<SessionSummary>> ListAsync()
        {
            await Pending();
            var summaries = await Task.Run(() =>
            {
                Directory.CreateDirectory(directory);
                var list = new List<SessionSummary>();
                foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    if (!IdPattern.IsMatch(id)) continue;
                    try { list.Add(SessionSummary.From(Read(id))); }
                    catch (Exception error) when (error is IOException || error is JsonException || error is InvalidDataException || error is UnauthorizedAccessException) { }
                }
                return list;
            });

            return summaries.OrderByDescending(summary => summary.UpdatedAt, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Loads a chat. A turn that was still running when the extension stopped is marked stopped: its open timings
        /// end at the last save, its unfinished tools are cancelled with a result, and an error part explains the
        /// interruption. Throws for an invalid ID, a missing file, or a damaged chat.
        /// </summary>
        public async Task<Session> LoadAsync(string id)
        {
            var path = PathFor(id);
            await Pending();
            return await Task.Run(() => Read(id, path));
        }

        private Session Read(string id, string? path = null)
        {
            var text = File.ReadAllText(path ?? PathFor(id), Encoding.UTF8);
            var session = JsonSerializer.Deserialize<Session>(text, Json.Options);
            if (session == null || session.Version != 1 || session.Id != id || session.Turns == null) throw new InvalidDataException("Unsupported or damaged chat session.");

            foreach (var turn in session.Turns)
            {
                Reasoning.RestoreParts(turn);

                // Live activity describes an in-flight request that cannot survive a restart.
                turn.Activity = null;
                if (turn.Status == "running") RecoverInterrupted(session, turn);
            }

            return session;
        }

        private static void RecoverInterrupted(Session session, Turn turn)
        {
            var checkpoint = DateTimeOffset.TryParse(session.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var saved)
                ? saved.ToUnixTimeMilliseconds() : (long?)null;
            turn.Status = "stopped";

            foreach (var part in turn.Parts)
            {
                // Close open timings at the last checkpoint.
                if ((part.Kind == "reasoning" || part.Kind == "tool") && part.StartedAt != null && part.EndedAt == null)
                {
                    part.EndedAt = Math.Max(part.StartedAt.Value, checkpoint ?? part.StartedAt.Value);
                }

                // Unfinished tools get a recorded result so the history stays replayable.
                if (part.Kind == "tool" && (part.Status == "running" || part.Status == "queued" || part.Status == "awaiting_approval"))
                {
                    if (part.WaitingStartedAt != null)
                    {
                        part.WaitingMs = (part.WaitingMs ?? 0) + Math.Max(0, (checkpoint ?? part.WaitingStartedAt.Value) - part.WaitingStartedAt.Value);
                        part.WaitingStartedAt = null;
                    }

                    part.Status = "cancelled";
                    part.Result = "Extension stopped before a result was recorded.";
                }
            }

            turn.Parts.Add(Part.Error("Generation was interrupted when the extension closed. Send a follow-up to continue."));
        }

        /// <summary>Queues an atomic save of a snapshot taken now. The task fails when the write fails.</summary>
        public Task SaveAsync(Session session)
        {
            var path = PathFor(session.Id);
            var snapshot = JsonSerializer.Serialize(session, Json.Options);
            return Enqueue(() => AtomicFile.WriteAllText(path, snapshot));
        }

        /// <summary>Queues deletion of a chat file; deleting a missing file succeeds.</summary>
        public Task DeleteAsync(string id)
        {
            var path = PathFor(id);
            return Enqueue(() => { if (File.Exists(path)) File.Delete(path); });
        }
    }
}
