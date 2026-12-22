# Aigent Studio

Aigent Studio is an LLM chat extension that provides an agent harness for Visual Studio 2022/2026. It connects to any OpenAI-compatible Chat Completions server, hosted in the cloud or locally (such as llama.cpp), and gives the model tools to work in your solution: file tools, a persistent Git Bash shell, and tools from MCP servers. Each tool call goes through a permission policy and approval prompts that you control.

## Features

**Chat**
- Chat tool window with streaming Markdown. It follows the Visual Studio theme (light, dark, and high contrast).
- Several chats can run at once. The history pane shows which chats are running, need approval, or are unread. You can search, rename, close, and delete chats.
- **Fork & edit**: start a new chat from the history before any of your messages, then edit that message and send it again.
- Attach images (PNG, JPEG, WebP, GIF) with **＋ → Attach image…**, by pasting, or by dragging and dropping them.
- **＋ → Reference active file** adds a reference to the active editor's file and selected lines.
- File references in messages and tool output (`path`, `path:line`, `path:line:col`) are clickable links.
- Project instructions: when a chat starts, `AGENTS.md` (any capitalization) in the workspace root is loaded and sent as context.
- Thinking is displayed, a context usage meter, and cumulative token usage.
- Chats and drafts are saved and restored, one JSON file per chat. Each solution reopens the chat that was last selected in it.

**Models**
- Named **model profiles**, each with an endpoint, model, API key, temperature, maximum context, and reasoning-effort options. Each chat can select its own profile and effort next to the message box.
- API keys are optional. Without a key, no `Authorization` header is sent.
- History stays usable when a chat changes to another profile or provider.

**Built-in tools**
- File tools `read`, `edit`, `write`, `grep`, `find`, and `ls`. They are confined to the workspace root (the solution folder, or the folder in Open Folder mode), including through symlinks and junctions. Edits and writes are atomic and refuse to overwrite external changes.
- **Changed files** list: shows the files a chat changed with net `+added -removed` line counts. Click a file to open a Visual Studio diff against its original.
- `bash`: each chat has its own hidden Git for Windows shell. `cd`, variables, and functions persist between calls. Stop and timeouts interrupt like Ctrl+C. **Reset shell** discards the shell. The shell is NOT sandboxed and CAN PERFORM DANGEROUS COMMANDS.

**MCP servers**
- stdio, Streamable HTTP, and legacy SSE transports.
- `${env:NAME}`, `${secret:NAME}`, and `${workspaceFolder}` placeholders.
- A new or changed server configuration must be accepted before it starts.
- If one server fails, the other servers stay usable.

**Permissions and approvals**
- A JSON permission policy with `allow` / `ask` / `deny`, wildcards, and rules that match tool arguments.
- Approval cards: **Allow once**, **Allow for this chat** (for the exact same call only), or **Reject**.
- Approval modes for each chat:
  - **Normal** asks you.
  - **Auto** asks a reviewer model to rate the risk of the call first. Low-risk calls run without asking you, and optionally medium-risk calls too.
  - **ALWAYS** allows every call that would ask.

  Denies from the permission policy apply in every mode.
- Read-only file tools (`read`, `grep`, `find`, `ls`) run without asking unless your policy affects them.
- Repeat guard: before a third identical call in a turn, you choose to continue or stop the turn.
- Tool picker: turn individual tools on or off for the next message, or during a running turn.

## Requirements

- Visual Studio 2022 version 17.14 or later, x64.
- The WebView2 Runtime, which is included with Windows 11.
- [Git for Windows](https://gitforwindows.org/), for the `bash` tool.
- [ripgrep](https://github.com/BurntSushi/ripgrep) (`rg.exe`) on `PATH`, for `grep` and `find`.
- An OpenAI-compatible server that supports the Chat Completions API.

## Installing

1. Get `AigentStudio.vsix` from the [Releases](../../releases) page.
2. Close Visual Studio, then double-click the `.vsix` file and follow the installer.
3. Open the chat from **View > Other Windows > Open Chat** or **Tools > Aigent Studio > Open Chat**.

The **Tools > Aigent Studio** menu also has **New Chat**, **Settings**, **Set API Key**, **Set Reviewer API Key**, and **Reset Terminal**.

## Configuring

Open **Settings** (⚙ in the chat window). Valid changes save automatically. You can also click **Open settings.json** and edit the file directly; external edits are applied immediately.

### Model profiles

The default profile uses a local llama.cpp server at `http://localhost:8080/v1` with no API key. To use another server, edit the profile or add one:

| Field | Notes |
| --- | --- |
| API endpoint | The base URL, such as `https://api.example.com/v1`. `/chat/completions` is added to it. |
| Model | The model ID that the server expects. |
| API key | Optional. A saved key is sent only to the endpoint it was saved for. If you change the endpoint, save the key again. |
| Credential reference | Profiles with the same reference and endpoint use the same saved key. |
| Supported reasoning efforts | Effort names that your server accepts, such as `low, medium, high`. Leave blank to use the provider default. |
| Maximum context | Optional, display only. Shows context use as a percentage. |

Other chat settings: iteration limit (default 25), request timeout, tool result limit (default 20,000 characters, 0 for unlimited), system instructions, and display options.

### Permission policy

The default is `"ask"`. A policy is a single action, or an ordered map whose keys are `server/tool` selectors (`@builtin/<tool>` for built-in tools). `*` and `?` are wildcards. The **last** matching selector wins. Rules match tool arguments by JSON Pointer with `glob` or `equals`:

```json
{
  "*": "ask",
  "@builtin/find": "allow",
  "@builtin/read": {
    "default": "ask",
    "rules": [
      { "arguments": { "/path": { "glob": "docs/*" } }, "action": "allow" },
      { "arguments": { "/path": { "glob": "*.env*" } }, "action": "deny" }
    ]
  },
  "@builtin/bash": "ask",
  "github/delete_repository": "deny"
}
```

An invalid policy turns off all tools, and the error is shown in the chat. Chat without tools still works.

The **default approval mode** setting selects the mode for new chats. Each chat can change its own mode next to the message box.

### Auto approval reviewer

Auto mode uses a reviewer model. Its model, endpoint, API format, and timeout are set separately. Blank fields use the default profile. The reviewer sees your messages and the proposed call, but not tool results or keys. The default profile's key is reused only when the reviewer uses the same endpoint. Otherwise, save a key with **Set Reviewer API Key**. If the reviewer fails, you are asked as in Normal mode.

The reviewer can also have a **reasoning effort**, sent as written (blank uses the provider default). **Prompt me for reviewer risk of** chooses which ratings ask you: medium and high (the default), or high only.

### Bash

Bash is on by default and finds Git for Windows automatically. If it is installed in another location, set **Git Bash path** to the absolute path of its `bin\bash.exe`. The WSL `bash.exe` is not supported. The shell is NOT sandboxed and CAN PERFORM DANGEROUS COMMANDS.

### MCP servers

Add servers to the **MCP servers** JSON, keyed by name:

```json
{
  "filesystem": {
    "command": "cmd",
    "args": ["/c", "npx", "-y", "@modelcontextprotocol/server-filesystem", "${workspaceFolder}"]
  },
  "github": {
    "url": "https://api.githubcopilot.com/mcp/",
    "headers": { "Authorization": "Bearer ${secret:GITHUB_TOKEN}" }
  },
  "legacy": { "type": "sse", "url": "http://localhost:3001/sse", "enabled": false }
}
```

- A server with `command` (plus optional `args`, `cwd`, `env`) uses stdio. A server with `url` (plus optional `headers`) uses Streamable HTTP. Add `"type": "sse"` for legacy SSE.
- Commands start without a shell, so run `npx` and other scripts through `cmd /c` as shown above.
- Save secrets in the settings page, then use them as `${secret:NAME}` in `env`, `headers`, `args`, or `url`. Saved secrets are encrypted and never shown again.
- Servers that you enter in the settings page are accepted for the current workspace. Servers that you add directly to `settings.json` show an acceptance card before their first start.
- Click **Discover MCP tools** in the tool picker to list the tools of your servers before you send a message.

## Data and privacy

Various configuration and history files are stored on your computer.

| Location | Contents |
| --- | --- |
| `%APPDATA%\Aigent Studio\settings.json` | Settings |
| `%LOCALAPPDATA%\Aigent Studio\sessions\` | Chat history |
| `%LOCALAPPDATA%\Aigent Studio\changes\` | Originals of changed files, for the diff. Deleting a chat deletes its originals. |
| `%LOCALAPPDATA%\Aigent Studio\credentials.dat` | API keys and MCP secrets, encrypted with Windows DPAPI for your user account |
| `%LOCALAPPDATA%\Aigent Studio\mcp-accepted.json` | Accepted MCP server configurations |

## Limitations

- Only the Chat Completions API is supported. The OpenAI Responses API is not available yet.
- MCP OAuth, sampling, elicitation, prompts, and resources are not supported.
- "Allow for this chat" grants last until Visual Studio closes or the chat is closed. They cannot be listed or revoked individually.
- The bash tool is not sandboxed.

## Releasing

Releases are published on the [Releases](../../releases) page. Each one has a `v<version>` tag with `AigentStudio.vsix` attached.

You need:

- Visual Studio with the **Visual Studio extension development** workload.
- The .NET 8 SDK or later, for the tests.
- Python 3, for the version script.
- The [GitHub CLI](https://cli.github.com/) (`gh`), signed in with `gh auth login`.

Run these PowerShell commands from the repository root. Start on an up-to-date `main` with your work committed.

1. **Set the new version.**

   ```powershell
   python scripts/bump_version.py
   ```

   This increases the last number, such as `0.1.3` to `0.1.4`. To choose the version, pass it as an argument: `python scripts/bump_version.py 0.2.0`. It must be higher than the current one, because Visual Studio only offers an upgrade when the version increases.

   The script updates both places that hold the version:

   - `src/AigentStudio/source.extension.vsixmanifest`: the `Version` attribute of `Identity`.
   - `src/AigentStudio/Properties/AssemblyInfo.cs`: `AssemblyVersion` and `AssemblyFileVersion`, with a fourth number of `0`. The settings page shows this version.

2. **Test.**

   ```powershell
   dotnet test test/AigentStudio.Core.Tests
   ```

3. **Build the VSIX.** The extension project needs Visual Studio's MSBuild; `dotnet build` cannot build it.

   ```powershell
   $msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
   & $msbuild AigentStudio.sln -restore -t:Rebuild -p:Configuration=Release -p:DeployExtension=false
   ```

   The result is `src\AigentStudio\bin\Release\AigentStudio.vsix`. Install it and try it before you publish.

4. **Commit and tag the version.** Set `$v` to the version that step 1 printed.

   ```powershell
   $v = "0.1.4"
   git commit -am "Release $v"
   git tag -a "v$v" -m "Aigent Studio v$v"
   ```

5. **Push the commit and the tag.**

   ```powershell
   git push --follow-tags
   ```

6. **Create the GitHub release** and attach the VSIX.

   ```powershell
   gh release create "v$v" src\AigentStudio\bin\Release\AigentStudio.vsix --verify-tag --title "Aigent Studio v$v" --generate-notes
   ```

   `--generate-notes` lists merged pull requests and links to the full list of changes. To write your own notes, replace it with `--notes "..."` or `--notes-file <file>`.

## License

Third-party notices are in [THIRD_PARTY_NOTICES.txt](src/AigentStudio/THIRD_PARTY_NOTICES.txt).
