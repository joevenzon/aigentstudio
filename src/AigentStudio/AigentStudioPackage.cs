using System;
using System.Runtime.InteropServices;
using System.Threading;
using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace AigentStudio
{
    /// <summary>GUIDs and command IDs declared in VSCommandTable.vsct.</summary>
    internal static class PackageIds
    {
        public const string PackageGuid = "001e157b-5705-4168-8147-7120e854a852";
        public const string CommandSetGuid = "467725c0-1845-4471-b36a-2642634c97f1";
        public const string ChatWindowGuid = "a5d31f8a-f9c3-404b-b562-9d602301526f";
        public const int OpenChat = 0x0100;
        public const int NewChat = 0x0101;
        public const int Settings = 0x0102;
        public const int SetApiKey = 0x0103;
        public const int SetReviewerApiKey = 0x0104;
        public const int ResetTerminal = 0x0105;
    }

    /// <summary>
    /// The Visual Studio package. It registers the commands and the chat tool window, and starts the shared
    /// <see cref="AigentService"/> that connects the chat core to the IDE. It loads in the background when a command
    /// or the restored tool window first needs it.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("Aigent Studio", "Agent chat for Visual Studio", "0.1.0")]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideToolWindow(typeof(ChatToolWindow.Pane), Style = VsDockStyle.Tabbed, Window = WindowGuids.SolutionExplorer)]
    [Guid(PackageIds.PackageGuid)]
    public sealed class AigentStudioPackage : ToolkitPackage
    {
        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await AigentService.InitializeAsync(this);
            await this.RegisterCommandsAsync();
            this.RegisterToolWindows();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) AigentService.Shutdown();
            base.Dispose(disposing);
        }
    }
}
