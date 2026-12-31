# MQ Virtual Desktop for Windows

Let Codex operate apps on a separate desktop while you keep working on yours.

[Download for Windows x64](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest) · [Quick start](#initial-setup-and-manual-use) · [Connect Codex](#connect-codex) · [中文](README.md)

[![Windows CI](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml)
[![Tests](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/static.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/static.yml)
[![CodeQL](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml)
[![Release](https://img.shields.io/github/v/release/mfkeeq199458/MQVirtualDesktop)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/mfkeeq199458/MQVirtualDesktop/total)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0078D4)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)

MQ Virtual Desktop runs apps in a Windows child session on your PC. Use the desktop manually or connect AI agents to the built-in **MCP server** for computer use, desktop automation and GUI testing. No separate virtual machine is required.

Each AI conversation can manage its own task. Watch **up to four tasks** live while MQ queues mouse and keyboard input one action at a time.

![Parallel mode showing four ready tasks, each with a read-only preview and an input queue](images/overview-en.jpg)

Both screenshots show an earlier preview build on Windows 10 x64 build 19044. The four windows above are built-in test apps running in a real child session. Their titles are in Chinese. Select a card to see the task or press **Ctrl+1** through **Ctrl+4** to switch areas. Closing a tab leaves its task running.

In a task's read-only preview, double-click or press **F11** to toggle full screen. Press **Esc** to exit full screen. Hold **Ctrl** and scroll to zoom, drag with the middle mouse button to pan, and press **Ctrl+0** to fit the image. Choose **••• → Open in new window** to watch several tasks at once. [See full screen, zoom, pan and multiple windows in action](UserGuide.md#read-only-preview-screenshots).

> **Save your work on the main desktop first.** Both sessions share your Windows account, files, network and some single-instance apps. Have a backup connection ready if you work remotely.

## Connect Codex

After extracting the ZIP, add this entry to your Codex `config.toml` or update the existing entry. Replace `command` with the full path to `MQVirtualDesktop.exe`. Use one MCP process per conversation.

```toml
[mcp_servers.mqvirtualdesktop]
command = 'C:\Tools\MQVirtualDesktop\MQVirtualDesktop.exe'
args = ["mcp"]
```

Once the configuration takes effect, try this read-only task. Replace the path with a local folder that contains no sensitive data.

> Use mqvirtualdesktop to open `C:\Reports` on the test desktop. Select all visible items in the folder and report the selection count. Do not open or modify any files.

The desktop starts on demand. For a GUI test, ask Codex to launch your app and report which buttons are enabled in its settings window.

[Release notes (Chinese)](CHANGELOG.md) · [User guide](UserGuide.md) · [中文使用说明](使用说明.md) · [Optional skill](skills/mqvirtualdesktop/SKILL.md)

## Initial setup and manual use

Download the ZIP ending in `-win-x64.zip` from the [latest stable release](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest). Extract the entire archive and open `MQVirtualDesktop.Host.exe`. The portable build includes the .NET 10 Desktop Runtime. Compare `Get-FileHash -Algorithm SHA256 .\filename.zip` with the matching checksum manifest.

1. Use Windows x64 with the local RDP ActiveX control. Locally compiled builds require the .NET 10 Desktop Runtime.
2. If building from source, install the .NET 10 SDK and double-click [一键编译.cmd](一键编译.cmd). Keep the entire `build\MQVirtualDesktop` folder together. It includes the programs, sign-out script, both guides, offline images, release notes and license. Skip this step if you already have a complete program folder.
3. Run `MQVirtualDesktop.Host.exe`. Choose whether to start automatically next time, then select **Start desktop**. If startup is blocked, run `.\MQVirtualDesktop.exe doctor` in PowerShell from the program folder.
4. Open a trusted app on the test desktop or register a local program under **Apps**. You can work manually without an AI client.

If Windows child sessions are disabled, choose **Allow and continue** in the local prompt. This changes a system setting and may require administrator approval. Cancelling stops this attempt. With MCP, the AI must explain the change and obtain consent before calling `enable_child_sessions`. The tool starts no application. The setting stays enabled after MQ exits.

**Settings → Prevent automatic sleep during AI tasks** is off by default. It applies to active AI tasks, including long waits for an export. It allows the display to turn off and permits manual sleep. See `status` → `lifetime.power` for the request state. Locking pauses input and releases the request. On unlock MQ checks the original session and tasks. In the original chat, use `list_windows` then `inspect` with fresh references. Review uncertain results without replaying actions. Sleep, disconnects and manual pauses may need manual recovery.

![Start screen with Round-robin, Parallel and automatic startup options](images/start-en.jpg)

## Connect an AI client (optional)

Use **Settings → Copy MCP configuration** and give the JSON to a trusted agent or [configure the client manually](UserGuide.md). Specify a local executable or folder by full path. Enable automatic startup separately in **Apps**. Release manual control if active. Screenshots, interface text and paths may reach the client and its model provider.

Use `MQVirtualDesktop.exe mcp` for one process per conversation. A shared process uses `mcp --shared` and requires a unique `threadId` or `mqvirtualdesktop/sessionId` for each conversation on every call.

## Choose a mode

- **Parallel** keeps apps visible together. The second task expands the desktop to the right, the third extends it down and the fourth uses the remaining area. MQ tries to restore the original size when no tasks or protected windows remain.
- **Round-robin** assigns each task a Windows virtual desktop within the child session. It is available only on **Windows 10 x64 build 19044**. Some apps stop drawing while hidden.

## Save and exit

Minimize to step away. After saving, choose **Exit** in the tray to close tasks normally and sign out the test desktop. **Sign out desktop** in the manager is separate. If the host stops responding or exits unexpectedly, verify the session number before using `注销桌面.cmd`.

An MCP-created desktop closes after the last `finish_task` when no user window or blocker remains. Disconnected clients have 15 seconds to reconnect. User-created desktops never sign out automatically when MCP disconnects. The default `mcp` / `mcp --shared` preserves legacy calls (27 tools). Clients supporting conditional schemas can append `--compact` (18 tools).

## About the project

100% AI-built. 0% human.

## Contributing

Read the [contribution guide](CONTRIBUTING.md) and [code of conduct](CODE_OF_CONDUCT.md) before filing an issue or opening a pull request. Please [report security or privacy concerns privately](SECURITY.md).

## License

The [custom MIT + NO CLAUDE license](LICENSE) permits use, modification, commercial use and redistribution subject to its terms. It excludes Anthropic and its affiliates. Do not let Claude read, analyze or invoke this project, or use it to train or evaluate Claude. This includes personal use, indirect access and inference-only sessions. Include the complete license when redistributing.
