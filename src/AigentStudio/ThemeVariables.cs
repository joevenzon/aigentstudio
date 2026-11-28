using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace AigentStudio
{
    /// <summary>
    /// Builds the theme message for the chat page: VS theme colors mapped to the CSS variable names the page uses
    /// (the VS Code names, so the stylesheet can keep its fallbacks), plus the environment font, a dark flag, and a
    /// high-contrast flag. Colors the page derives itself (muted text, code backgrounds) are not sent.
    /// </summary>
    internal static class ThemeVariables
    {
        public static JsonObject Build()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var vars = new JsonObject();
            void Set(string name, ThemeResourceKey key) => vars[name] = Css(VSColorTheme.GetThemedColor(key));

            // Window surfaces and text.
            Set("--vscode-foreground", EnvironmentColors.ToolWindowTextColorKey);
            Set("--vscode-sideBar-background", EnvironmentColors.ToolWindowBackgroundColorKey);
            Set("--vscode-panel-border", EnvironmentColors.ToolWindowBorderColorKey);
            Set("--vscode-textLink-foreground", EnvironmentColors.ControlLinkTextColorKey);
            Set("--vscode-textLink-activeForeground", EnvironmentColors.ControlLinkTextHoverColorKey);
            Set("--vscode-focusBorder", EnvironmentColors.SystemHighlightColorKey);
            Set("--vscode-list-activeSelectionBackground", EnvironmentColors.SystemHighlightColorKey);
            Set("--vscode-list-activeSelectionForeground", EnvironmentColors.SystemHighlightTextColorKey);
            Set("--vscode-toolbar-hoverBackground", EnvironmentColors.CommandBarMouseOverBackgroundBeginColorKey);

            // Controls.
            Set("--vscode-button-background", CommonControlsColors.ButtonDefaultColorKey);
            Set("--vscode-button-foreground", CommonControlsColors.ButtonDefaultTextColorKey);
            Set("--vscode-button-secondaryBackground", CommonControlsColors.ButtonColorKey);
            Set("--vscode-button-secondaryForeground", CommonControlsColors.ButtonTextColorKey);
            Set("--vscode-button-secondaryHoverBackground", CommonControlsColors.ButtonHoverColorKey);
            Set("--vscode-input-background", CommonControlsColors.TextBoxBackgroundColorKey);
            Set("--vscode-input-foreground", CommonControlsColors.TextBoxTextColorKey);
            Set("--vscode-input-border", CommonControlsColors.TextBoxBorderColorKey);

            // Environment font.
            if (Application.Current?.TryFindResource(VsFonts.EnvironmentFontFamilyKey) is System.Windows.Media.FontFamily family) vars["--vscode-font-family"] = $"\"{family.Source}\", \"Segoe UI\", sans-serif";
            if (Application.Current?.TryFindResource(VsFonts.EnvironmentFontSizeKey) is double size) vars["--vscode-font-size"] = $"{size.ToString(CultureInfo.InvariantCulture)}px";

            var background = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
            var luminance = (0.2126 * background.R + 0.7152 * background.G + 0.0722 * background.B) / 255;
            return new JsonObject { ["type"] = "theme", ["vars"] = vars, ["dark"] = luminance < 0.5, ["highContrast"] = SystemParameters.HighContrast };
        }

        private static string Css(System.Drawing.Color color) =>
            $"rgba({color.R}, {color.G}, {color.B}, {(color.A / 255.0).ToString("0.###", CultureInfo.InvariantCulture)})";
    }
}
