using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;

namespace AigentStudio
{
    /// <summary>
    /// The Aigent Chat tool window. It hosts a single <see cref="ChatControl"/> (one WebView2 for all chats) and routes
    /// the standard Edit commands (copy, cut, paste, select all, undo, redo) to it while the window is active.
    /// </summary>
    internal sealed class ChatToolWindow : BaseToolWindow<ChatToolWindow>
    {
        private static ChatControl? current;

        public override string GetTitle(int toolWindowId) => "Aigent Chat";

        public override Type PaneType => typeof(Pane);

        public override async Task<FrameworkElement> CreateAsync(int toolWindowId, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            current = new ChatControl(AigentService.Instance);
            return current;
        }

        /// <summary>Shows the window and moves keyboard focus to the message box.</summary>
        public static async Task ShowAndFocusAsync()
        {
            await ShowAsync();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            current?.FocusComposer();
        }

        /// <summary>Shows the window with its settings page, optionally focusing <c>apiKey</c> or <c>reviewerKey</c>.</summary>
        public static async Task ShowSettingsAsync(string? focus)
        {
            await ShowAsync();
            await AigentService.Instance.ShowSettingsAsync(focus);
        }

        [Guid(PackageIds.ChatWindowGuid)]
        internal sealed class Pane : ToolkitToolWindowPane
        {
            public Pane()
            {
                BitmapImageMoniker = KnownMonikers.Comment;
            }

            protected override void Initialize()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                base.Initialize();

                // Visual Studio routes Edit commands (and their shortcuts, when it handles them) to the active window.
                if (GetService(typeof(IMenuCommandService)) is not OleMenuCommandService commands) return;
                var set = VSConstants.GUID_VSStandardCommandSet97;
                Add(commands, new CommandID(set, (int)VSConstants.VSStd97CmdID.Copy), "copy");
                Add(commands, new CommandID(set, (int)VSConstants.VSStd97CmdID.Cut), "cut");
                Add(commands, new CommandID(set, (int)VSConstants.VSStd97CmdID.Paste), "paste");
                Add(commands, new CommandID(set, (int)VSConstants.VSStd97CmdID.SelectAll), "selectAll");
                Add(commands, new CommandID(set, (int)VSConstants.VSStd97CmdID.Undo), "undo");
                Add(commands, new CommandID(set, (int)VSConstants.VSStd97CmdID.Redo), "redo");
            }

            private static void Add(OleMenuCommandService commands, CommandID id, string action)
            {
                commands.AddCommand(new OleMenuCommand((_, _) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    current?.EditCommand(action);
                }, id));
            }
        }
    }
}
