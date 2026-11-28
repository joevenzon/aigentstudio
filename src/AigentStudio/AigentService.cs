using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AigentStudio.Core;
using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Task = System.Threading.Tasks.Task;

namespace AigentStudio
{
    /// <summary>
    /// Connects the chat core to Visual Studio. One instance exists per IDE process. It owns the chat host, the
    /// settings and credential stores, the current workspace root, and the message queue to the chat window. It also
    /// implements <see cref="IChatEnvironment"/> for the host.
    /// </summary>
    internal sealed class AigentService : IChatEnvironment
    {
        private static AigentService? instance;
        private readonly ConcurrentQueue<string> outbox = new ConcurrentQueue<string>();
        private readonly HttpClient http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        private readonly SettingsStore settings;
        private volatile string? workspaceRoot;
        private ChatControl? control;
        private int pumpScheduled;
        private string? pendingSettingsFocus;
        private bool settingsRequested;

        /// <summary>The service; available after the package has initialized.</summary>
        public static AigentService Instance => instance ?? throw new InvalidOperationException("Aigent Studio has not finished loading.");

        public ChatHost Host { get; }

        /// <summary>Folder with the chat UI files.</summary>
        public string MediaDirectory { get; }

        /// <summary>Local data folder (%LOCALAPPDATA%\Aigent Studio): chats, credentials, WebView2 data.</summary>
        public string LocalDirectory { get; }

        private AigentService()
        {
            // Settings roam with the user profile; chats and credentials stay on this machine.
            var roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Aigent Studio");
            LocalDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aigent Studio");
            MediaDirectory = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!, "media");
            settings = new SettingsStore(Path.Combine(roaming, "settings.json"));

            // Credentials are encrypted for the current Windows user (DPAPI).
            var credentials = new CredentialStore(Path.Combine(LocalDirectory, "credentials.dat"),
                bytes => ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser),
                bytes => ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));

            // Search uses the ripgrep shipped with the extension when present, else rg from PATH.
            var bundledRipgrep = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!, "rg.exe");

            Host = new ChatHost(this, new ChatHostOptions
            {
                DataDirectory = LocalDirectory, Settings = settings, Credentials = credentials, Http = http,
                Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3),
                RipgrepPath = File.Exists(bundledRipgrep) ? bundledRipgrep : "rg",
            });
        }

        /// <summary>Creates the service, reads the current workspace, and starts watching solutions and settings.</summary>
        public static async Task InitializeAsync(AsyncPackage package)
        {
            if (instance != null) return;
            var service = new AigentService();
            instance = service;

            // Track the workspace root: the solution directory, or the folder in Open Folder mode.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);
            service.workspaceRoot = await ReadWorkspaceRootAsync();
            VS.Events.SolutionEvents.OnAfterOpenSolution += _ => service.RefreshWorkspace();
            VS.Events.SolutionEvents.OnAfterCloseSolution += () => service.RefreshWorkspace();
            VS.Events.SolutionEvents.OnAfterOpenFolder += _ => service.RefreshWorkspace();
            VS.Events.SolutionEvents.OnAfterCloseFolder += _ => service.RefreshWorkspace();

            // External edits of settings.json update the UI.
            service.settings.Changed += (_, _) => service.Host.SettingsChangedAsync().FireAndForget();
            service.settings.Watch();
        }

        /// <summary>Stops running chats when Visual Studio closes.</summary>
        public static void Shutdown()
        {
            if (instance == null) return;
            instance.settings.Dispose();
            instance.Host.Dispose();
        }

        private static async System.Threading.Tasks.Task<string?> ReadWorkspaceRootAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var solution = await VS.Services.GetSolutionAsync();
            solution.GetSolutionInfo(out var directory, out _, out _);
            return string.IsNullOrEmpty(directory) ? null : directory.TrimEnd('\\');
        }

        private void RefreshWorkspace()
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var root = await ReadWorkspaceRootAsync();
                if (string.Equals(root, workspaceRoot, StringComparison.OrdinalIgnoreCase)) return;
                workspaceRoot = root;
                await Host.WorkspaceChangedAsync();
            }).FileAndForget("aigent/ui");
        }

        // ----- Chat window connection -----

        /// <summary>Connects the chat window that displays posted messages. Only one window exists.</summary>
        public void Attach(ChatControl chat)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            control = chat;
        }

        /// <summary>Requests the settings page. If the UI has not loaded yet, it opens once the UI reports ready.</summary>
        public Task ShowSettingsAsync(string? focus)
        {
            pendingSettingsFocus = focus;
            settingsRequested = true;
            return control?.IsReady == true ? FlushSettingsRequestAsync() : Task.CompletedTask;
        }

        private Task FlushSettingsRequestAsync()
        {
            if (!settingsRequested) return Task.CompletedTask;
            settingsRequested = false;
            return Host.ShowSettingsAsync(pendingSettingsFocus);
        }

        /// <summary>Forwards a UI message to the host. The UI's ready message also delivers a pending settings request.</summary>
        public void Receive(string json, bool ready)
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await Host.ReceiveAsync(json);
                if (ready) await FlushSettingsRequestAsync();
            }).FileAndForget("aigent/receive");
        }

        // ----- IChatEnvironment -----

        public string? WorkspaceRoot => workspaceRoot;

        /// <summary>Queues a message for the chat window. A single pump on the UI thread delivers the queue in order.</summary>
        public void Post(JsonObject message)
        {
            outbox.Enqueue(message.ToJsonString());
            if (System.Threading.Interlocked.Exchange(ref pumpScheduled, 1) == 1) return;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                System.Threading.Interlocked.Exchange(ref pumpScheduled, 0);
                while (outbox.TryDequeue(out var json)) control?.PostJson(json);
            }).FileAndForget("aigent/ui");
        }

        public void OpenExternal(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

        /// <summary>
        /// Opens a file. With a line, the file opens in the preview tab with the caret on that line (and column),
        /// lines up to the end line selected, and the caret centered. Lines past the end of the file go to the last line.
        /// </summary>
        public void OpenFile(string path, int? line = null, int? endLine = null, int? column = null)
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (line == null)
                {
                    await VS.Documents.OpenAsync(path);
                    return;
                }

                // Find the target position, clamped to the file.
                var view = (await VS.Documents.OpenInPreviewTabAsync(path))?.TextView;
                if (view == null) return;
                var snapshot = view.TextSnapshot;
                var start = snapshot.GetLineFromLineNumber(Math.Min(line.Value, snapshot.LineCount) - 1);
                var caret = new SnapshotPoint(snapshot, start.Start + Math.Min((column ?? 1) - 1, start.Length));

                // Select the range, or just place the caret, then bring it into view.
                if (endLine != null)
                {
                    var end = snapshot.GetLineFromLineNumber(Math.Min(endLine.Value, snapshot.LineCount) - 1);
                    view.Selection.Select(new SnapshotSpan(start.Start, end.End), false);
                }
                else view.Selection.Clear();
                view.Caret.MoveTo(caret);
                view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(caret, 0), EnsureSpanVisibleOptions.AlwaysCenter);
            }).FileAndForget("aigent/ui");
        }

        /// <summary>
        /// Returns the active document's path and selected lines. The active document stays the last one used while
        /// the chat window has focus. A selection that ends at the start of a line does not include that line.
        /// </summary>
        public async System.Threading.Tasks.Task<EditorSelection?> GetEditorSelectionAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var dte = await VS.GetServiceAsync<EnvDTE.DTE, EnvDTE80.DTE2>();
            var document = dte?.ActiveDocument;
            if (document == null || string.IsNullOrEmpty(document.FullName)) return null;

            var result = new EditorSelection { Path = document.FullName };
            if (document.Selection is EnvDTE.TextSelection selection && !selection.IsEmpty)
            {
                var top = selection.TopPoint.Line;
                var bottom = selection.BottomPoint.Line;
                if (bottom > top && selection.BottomPoint.LineCharOffset == 1) bottom--;
                result.StartLine = top;
                result.EndLine = bottom;
            }

            return result;
        }

        /// <summary>Opens the native comparison window; the left (original) side is marked temporary and read-only.</summary>
        public void OpenDiff(string originalPath, string currentPath, string title)
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var diff = await VS.GetServiceAsync<SVsDifferenceService, IVsDifferenceService>() ?? throw new InvalidOperationException("The Visual Studio diff service is unavailable.");
                var options = (uint)(__VSDIFFSERVICEOPTIONS.VSDIFFOPT_LeftFileIsTemporary | __VSDIFFSERVICEOPTIONS.VSDIFFOPT_DetectBinaryFiles);
                diff.OpenComparisonWindow2(originalPath, currentPath, title, currentPath, "Chat original", "Current", title, null, options);
            }).FileAndForget("aigent/ui");
        }
    }
}
