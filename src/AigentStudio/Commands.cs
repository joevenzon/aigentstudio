using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace AigentStudio
{
    /// <summary>Opens (or focuses) the chat tool window.</summary>
    [Command(PackageIds.CommandSetGuid, PackageIds.OpenChat)]
    internal sealed class OpenChatCommand : BaseCommand<OpenChatCommand>
    {
        protected override Task ExecuteAsync(OleMenuCmdEventArgs e) => ChatToolWindow.ShowAndFocusAsync();
    }

    /// <summary>Starts a new chat in the current workspace and shows it.</summary>
    [Command(PackageIds.CommandSetGuid, PackageIds.NewChat)]
    internal sealed class NewChatCommand : BaseCommand<NewChatCommand>
    {
        protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
        {
            await ChatToolWindow.ShowAndFocusAsync();
            await AigentService.Instance.Host.NewChatAsync();
        }
    }

    /// <summary>Shows the settings page of the chat window.</summary>
    [Command(PackageIds.CommandSetGuid, PackageIds.Settings)]
    internal sealed class SettingsCommand : BaseCommand<SettingsCommand>
    {
        protected override Task ExecuteAsync(OleMenuCmdEventArgs e) => ChatToolWindow.ShowSettingsAsync(null);
    }

    /// <summary>Shows the settings page with the API key field of the chat's profile focused.</summary>
    [Command(PackageIds.CommandSetGuid, PackageIds.SetApiKey)]
    internal sealed class SetApiKeyCommand : BaseCommand<SetApiKeyCommand>
    {
        protected override Task ExecuteAsync(OleMenuCmdEventArgs e) => ChatToolWindow.ShowSettingsAsync("apiKey");
    }

    /// <summary>Shows the settings page with the reviewer API key field focused.</summary>
    [Command(PackageIds.CommandSetGuid, PackageIds.SetReviewerApiKey)]
    internal sealed class SetReviewerApiKeyCommand : BaseCommand<SetReviewerApiKeyCommand>
    {
        protected override Task ExecuteAsync(OleMenuCmdEventArgs e) => ChatToolWindow.ShowSettingsAsync("reviewerKey");
    }

    /// <summary>Discards the selected chat's Bash shell and its state; the next Bash call starts a fresh shell.</summary>
    [Command(PackageIds.CommandSetGuid, PackageIds.ResetTerminal)]
    internal sealed class ResetTerminalCommand : BaseCommand<ResetTerminalCommand>
    {
        protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
        {
            await ChatToolWindow.ShowAndFocusAsync();
            await AigentService.Instance.Host.ResetTerminalAsync();
        }
    }
}
