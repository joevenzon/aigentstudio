# Aigent Studio

A Visual Studio 2022 (17.14 or later, x64) extension for chatting with an OpenAI-compatible endpoint. Its agent loop includes built-in workspace file tools and Bash, plus tools from MCP servers.

## Layout

| Path | Contents |
| --- | --- |
| `src/AigentStudio.Core` | Host-independent core (`netstandard2.0`): contracts, settings, sessions, credentials, permissions, Chat Completions client, agent loop, and `ChatHost` (the UI message handler). |
| `src/AigentStudio` | VSIX (`net48`, VSSDK + Community.VisualStudio.Toolkit): package, commands, WebView2 tool window, theme mapping. `media/` holds the chat UI. |
| `test/AigentStudio.Core.Tests` | xUnit tests for the core (`net8.0`). |

## Build, test, run

- Tests: `dotnet test test\AigentStudio.Core.Tests`
- Everything, including the VSIX: open `AigentStudio.sln` in Visual Studio 2022, or run Visual Studio's MSBuild:
  `"C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" AigentStudio.sln -restore`
  (the `dotnet` CLI cannot build the VSIX project).
- Debug: set `AigentStudio` as the startup project and press F5. This starts the experimental instance (`/rootsuffix Exp`).
- Open the chat from **View > Other Windows > Open Chat** or **Tools > Aigent Studio**.

### Increment the extension version

The version is set in two places in `src/AigentStudio`. Change both so they match:

1. `source.extension.vsixmanifest`: the `Version` attribute of the `<Identity>` element, for example `Version="0.1.1"`. Visual Studio compares this value with the installed extension, so a VSIX built with an unchanged version does not upgrade the installed one.
2. `Properties/AssemblyInfo.cs`: `AssemblyVersion` and `AssemblyFileVersion`, using four parts, for example `"0.1.1.0"`. The Settings page displays the assembly version.

Rebuild the `AigentStudio` project afterward. The new `.vsix` is written to `src\AigentStudio\bin\<Configuration>\`. Do not edit `extension.vsixmanifest` under `bin\`, because the build regenerates it.

## Data locations

| File | Purpose |
| --- | --- |
| `%APPDATA%\Aigent Studio\settings.json` | All settings (one user layer). Edited in the chat's settings page or directly; external edits are picked up. |
| `%LOCALAPPDATA%\Aigent Studio\sessions\*.json` | One file per chat. |
| `%LOCALAPPDATA%\Aigent Studio\changes\<chat-id>\` | Originals of the files a chat changed, for the changed-files diff. Deleting the chat from history deletes this folder. |
| `%LOCALAPPDATA%\Aigent Studio\workspaces.json` | Last selected chat per workspace (solution directory or open folder). |
| `%LOCALAPPDATA%\Aigent Studio\credentials.dat` | API keys and named MCP secrets, encrypted with DPAPI for the current Windows user. |
| `%LOCALAPPDATA%\Aigent Studio\mcp-accepted.json` | Fingerprints of the MCP server configurations accepted for startup, each bound to a workspace. |
| `%LOCALAPPDATA%\Aigent Studio\WebView2` | WebView2 user data (UI drafts are kept in its local storage). |

The default profile targets a local llama.cpp server at `http://localhost:8080/v1` with Chat Completions and no API key.
