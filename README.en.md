# MQ Virtual Desktop 1.0.1

[![Windows CI](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml)
[![Tests](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/static.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/static.yml)
[![CodeQL](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml)
[![Release](https://img.shields.io/github/v/release/mfkeeq199458/MQVirtualDesktop)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![Nightly](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/tag/nightly)
[![Downloads](https://img.shields.io/github/downloads/mfkeeq199458/MQVirtualDesktop/total)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0078D4)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)

[中文](README.md) · [User guide](docs/Guide.md) · [中文使用说明](docs/使用说明.md) · [Optional skill](skills/mqvirtualdesktop/SKILL.md)

Open a test desktop in a Windows child session on your PC. Use apps directly or let separate AI conversations work on their own tasks through MCP. The manager keeps **up to four tasks** open and queues mouse and keyboard input one action at a time.

100% AI-built. 0% human.

![Parallel mode showing four ready tasks, each with a read-only preview and an input queue](docs/images/overview-en.jpg)

Both screenshots show an earlier preview build on Windows 10 x64 build 19044. The four windows above are built-in test apps running in a real child session. Their titles are in Chinese. Select a card to see the task or press **Ctrl+1** through **Ctrl+4** to switch areas. Closing a tab leaves its task running.

In a task's read-only preview, double-click or press **F11** to toggle full screen. Press **Esc** to exit full screen. Hold **Ctrl** and scroll to zoom, drag with the middle mouse button to pan, and press **Ctrl+0** to fit the image. Choose **••• → Open in new window** to watch several tasks at once. [See full screen, zoom, pan and multiple windows in action](docs/Guide.md#read-only-preview-screenshots).

> **Save your work on the main desktop first.** Both sessions share your Windows account, files, network and some single-instance apps. Have a backup connection ready if you work remotely.

## Run a test with AI

Once MCP is connected, describe the task and the expected result. For example, “Open `C:\Reports` on the test desktop, enter the Pictures folder, select all items and report the count.” The desktop starts on demand. The AI can recheck windows and continue after temporary conflicts.

## Initial setup and manual use

Download the ZIP ending in `-win-x64.zip` from the [latest stable release](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest). Extract the entire archive and open `MQVirtualDesktop.Host.exe`. The portable build includes the .NET 10 Desktop Runtime. [Nightly previews](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/tag/nightly) check for new commits at 03:17 Beijing time (19:17 UTC) and skip unchanged builds. Compare `Get-FileHash -Algorithm SHA256 .\filename.zip` with the matching checksum manifest.

1. Use Windows x64 with child sessions enabled and the local RDP ActiveX control. Locally compiled builds require the .NET 10 Desktop Runtime.
2. If building from source, install the .NET 10 SDK and double-click [一键编译.cmd](一键编译.cmd). Open `build\MQVirtualDesktop` when the build finishes. If you already have a complete program folder, skip this step.
3. Run `MQVirtualDesktop.Host.exe`. Choose whether to start automatically next time, then select **Start desktop**. If startup is blocked, run `.\MQVirtualDesktop.exe doctor` in PowerShell from the program folder.
4. Open a trusted app on the test desktop or register a local program under **Apps**. You can work manually without an AI client.

![Start screen with Round-robin, Parallel and automatic startup options](docs/images/start-en.jpg)

## Connect an AI client (optional)

Add a client in **Settings → AI integration** and [reload its configuration](docs/Guide.md). Register programs in **Apps** or specify local folders directly. Release manual control if active. Screenshots, interface text and paths may reach the client and its model provider.

Use `MQVirtualDesktop.exe mcp` for one process per conversation. A shared process uses `mcp --shared` and requires a unique `threadId` or `mqvirtualdesktop/sessionId` for each conversation on every call. Existing `mcp --codex` configurations still work.

Use **Remove** to delete the entry for this installation or **Update path** after moving the folder. Backups beside the original configuration may contain secrets. Keep them private.

## Choose a mode

- **Parallel** keeps apps visible together. The second task expands the desktop to the right, the third extends it down and the fourth uses the remaining area. MQ tries to restore the original size when no tasks or protected windows remain.
- **Round-robin** assigns each task a Windows virtual desktop within the child session. It is available only on **Windows 10 x64 build 19044**. Some apps stop drawing while hidden.

## Save and exit

Minimize the window to step away. Double-click the tray icon or reopen MQ to return. To end the session, save all work, select **Sign out desktop** and verify the session number. If the host stops responding or exits unexpectedly, use `注销桌面.cmd` in the program folder.

## Contributing

Read the [contribution guide](CONTRIBUTING.md) and [code of conduct](CODE_OF_CONDUCT.md) before filing an issue or opening a pull request. Please [report security or privacy concerns privately](SECURITY.md).

## License

The [custom MIT + NO CLAUDE license](LICENSE) permits use, modification, commercial use and redistribution subject to its terms. It excludes Anthropic and its affiliates. Do not let Claude read, analyze or invoke this project, or use it to train or evaluate Claude. This includes personal use, indirect access and inference-only sessions. Include the complete license when redistributing.
