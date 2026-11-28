using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AigentStudio
{
    /// <summary>
    /// Hosts the chat UI in WebView2. The UI files are served from the extension folder under a private host name;
    /// navigation anywhere else is blocked. Messages pass both ways as JSON, and the VS theme is sent to the page as
    /// CSS variables whenever it changes. Shows a plain message when the WebView2 Runtime is missing.
    /// </summary>
    internal sealed class ChatControl : UserControl
    {
        private const string HostName = "aigent.studio";
        private readonly AigentService service;
        private readonly PageKeyWebView webView = new PageKeyWebView();
        private readonly TextBlock message = new TextBlock { Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        private bool started;

        public ChatControl(AigentService service)
        {
            this.service = service;
            var grid = new Grid();
            grid.Children.Add(webView);
            grid.Children.Add(message);
            Content = grid;
            message.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            webView.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            Loaded += (_, _) => StartAsync().FireAndForget();
        }

        /// <summary>True after the page reported that its script is running.</summary>
        public bool IsReady { get; private set; }

        private async Task StartAsync()
        {
            if (started) return;
            started = true;

            // The WebView2 Runtime is part of Windows 11, but can be missing on older systems.
            try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch (WebView2RuntimeNotFoundException)
            {
                ShowMessage("Aigent Chat needs the Microsoft Edge WebView2 Runtime. Install it from https://developer.microsoft.com/microsoft-edge/webview2/ and restart Visual Studio.");
                return;
            }

            try
            {
                // The default data folder next to devenv.exe is not writable, so use the local data folder.
                var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(service.LocalDirectory, "WebView2"));
                await webView.EnsureCoreWebView2Async(environment);
                var core = webView.CoreWebView2;
                core.SetVirtualHostNameToFolderMapping(HostName, service.MediaDirectory, CoreWebView2HostResourceAccessKind.Deny);

                // Keep the page an app: no browser chrome, popups, or navigation away.
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;
                core.Settings.IsZoomControlEnabled = false;
#if !DEBUG
                core.Settings.AreDevToolsEnabled = false;
#endif
                core.NewWindowRequested += (_, e) => e.Handled = true;
                core.NavigationStarting += (_, e) =>
                {
                    if (!e.Uri.StartsWith($"https://{HostName}/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
                };
                core.WebMessageReceived += OnWebMessage;
                VSColorTheme.ThemeChanged += _ =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    PostTheme();
                };

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                service.Attach(this);
                webView.Source = new Uri($"https://{HostName}/index.html");
            }
            catch (Exception error)
            {
                ShowMessage($"Aigent Chat could not start WebView2: {error.Message}");
            }
        }

        private void ShowMessage(string text)
        {
            message.Text = text;
            message.Visibility = Visibility.Visible;
            webView.Visibility = Visibility.Collapsed;
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var json = e.WebMessageAsJson;

            // The page's ready message also asks for the theme before the host's state arrives.
            var ready = JsonNode.Parse(json) is JsonObject obj && obj["type"]?.GetValueKind() == JsonValueKind.String && (string?)obj["type"] == "ready";
            if (ready)
            {
                IsReady = true;
                PostTheme();
            }

            service.Receive(json, ready);
        }

        /// <summary>Sends a JSON message to the page. Messages before the page loads are dropped; the page asks for state when ready.</summary>
        public void PostJson(string json)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (IsReady) webView.CoreWebView2?.PostWebMessageAsJson(json);
        }

        private void PostTheme()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            webView.CoreWebView2?.PostWebMessageAsJson(ThemeVariables.Build().ToJsonString());
        }

        /// <summary>Moves keyboard focus into the page's message box.</summary>
        public void FocusComposer()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            webView.Focus();
            if (IsReady && webView.CoreWebView2 != null) webView.CoreWebView2.ExecuteScriptAsync("window.aigentEdit && window.aigentEdit('focus')").FireAndForget();
        }

        /// <summary>
        /// Runs a clipboard or editing command in the page: copy, cut, paste, selectAll, undo, or redo. Copy and cut
        /// put the page's selected text on the Windows clipboard; paste inserts clipboard text at the cursor.
        /// </summary>
        public void EditCommand(string action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!IsReady || webView.CoreWebView2 == null) return;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var argument = action == "paste" && Clipboard.ContainsText() ? Clipboard.GetText() : "";
                var result = await webView.CoreWebView2.ExecuteScriptAsync($"window.aigentEdit({JsonSerializer.Serialize(action)}, {JsonSerializer.Serialize(argument)})");
                if (action != "copy" && action != "cut") return;

                // The script returns the selected text as a JSON string.
                var text = JsonNode.Parse(result) is JsonValue value && value.GetValueKind() == JsonValueKind.String ? (string?)value : null;
                if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text);
            }).FileAndForget("aigent/ui");
        }

        /// <summary>
        /// A WebView2 that keeps caret and scroll navigation keys (Home, End, Page Up, Page Down) in the page.
        /// The base control forwards these keys from the browser as WPF key events and lets the browser act on them
        /// only when no WPF element marks them handled. The Visual Studio tab strip that hosts docked tool windows
        /// handles Home and End by selecting the first or last tab, so without this the keys switch tabs and never
        /// reach the page. Combinations with Alt, and Ctrl+Page Up/Down, still go to Visual Studio.
        /// </summary>
        private sealed class PageKeyWebView : WebView2
        {
            protected override void OnPreviewKeyDown(KeyEventArgs e)
            {
                // Skip the base handler, which re-raises the key as a bubbling KeyDown for ancestors to handle.
                // The event stays unhandled, so the browser handles the key itself.
                if (IsPageKey(e)) return;
                base.OnPreviewKeyDown(e);
            }

            protected override void OnPreviewKeyUp(KeyEventArgs e)
            {
                if (IsPageKey(e)) return;
                base.OnPreviewKeyUp(e);
            }

            private static bool IsPageKey(KeyEventArgs e)
            {
                var modifiers = Keyboard.Modifiers;
                if ((modifiers & ModifierKeys.Alt) != 0) return false;

                // Ctrl+Home/End move to the start or end of text; Ctrl+Page Up/Down stay with Visual Studio.
                switch (e.Key)
                {
                    case Key.Home:
                    case Key.End:
                        return true;
                    case Key.PageUp:
                    case Key.PageDown:
                        return (modifiers & ModifierKeys.Control) == 0;
                    default:
                        return false;
                }
            }
        }
    }
}
