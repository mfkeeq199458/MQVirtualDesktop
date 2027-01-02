# MQ Virtual Desktop for Windows

Let Codex operate Windows apps on a separate desktop while you keep working on yours. MQ runs in a local Windows child session, so you don't need a virtual machine.

**[Download for Windows x64](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)** · [Quick start](#initial-setup-and-manual-use) · [Connect Codex](#connect-codex) · [User guide](UserGuide.md) · [中文](README.md)

[![Release](https://img.shields.io/github/v/release/mfkeeq199458/MQVirtualDesktop)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![Windows CI](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml)
[![CodeQL](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml)

Use the desktop manually or connect AI agents to the built-in **Windows MCP server** for computer use, desktop automation and GUI testing. In Parallel mode you can monitor **up to four tasks** from separate conversations. MQ queues mouse and keyboard input one action at a time.

![Parallel mode showing four ready tasks, each with a read-only preview and an input queue](images/overview-en.jpg)

*Four built-in test windows running in a Windows child session. Both screenshots show an early preview on Windows 10 x64 build 19044.* [See multiple windows, full screen and zoom](UserGuide.md#read-only-preview-screenshots)

## Initial setup and manual use

You need Windows x64, local RDP ActiveX and support for Windows child sessions. **The portable build includes the .NET 10 Desktop Runtime.**

> **Save your work on the main desktop first.** Both sessions share your account, files, network and some single-instance apps. Run only trusted software. Remote access may disconnect, so have a backup connection ready.

1. From the [latest stable release](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest), download the ZIP ending in **`-win-x64.zip`** and `SHA256SUMS.txt`. The `-source.zip` archive contains the source code.
2. In PowerShell, run `Get-FileHash -Algorithm SHA256 .\filename.zip` with the actual ZIP name. Compare the hash with the entry for that file in the manifest. Once they match, extract the entire ZIP.
3. **For manual use**, open `MQVirtualDesktop.Host.exe`, choose whether to start automatically next time and select **Start desktop**, then **Control** once connected. No AI client is required. **For Codex**, go straight to the next section. The test desktop starts on demand.

If Windows child sessions are disabled, choosing **Allow and continue** in the local prompt changes a system setting and may require administrator approval. Cancelling stops this attempt. With MCP, the AI must explain the change and obtain consent for this attempt before calling `enable_child_sessions`, then wait for local confirmation. The tool starts no application. The setting stays enabled after MQ exits.

<details>
<summary>View the start screen or build from source</summary>

![Start screen with Round-robin, Parallel and automatic startup options](images/start-en.jpg)

To build from source, install the .NET 10 SDK and double-click [一键编译.cmd](一键编译.cmd) in the project root. Keep the entire `build\MQVirtualDesktop` folder together. Locally compiled builds require the .NET 10 Desktop Runtime. Building the project does not install MQ or sign you in.

</details>

## Connect Codex

Add or update this entry in your Codex `config.toml`. Set `command` to the full path of **`MQVirtualDesktop.exe`**, keeping the single quotes. Use one MCP process per conversation.

```toml
[mcp_servers.mqvirtualdesktop]
command = 'C:\Tools\MQVirtualDesktop\MQVirtualDesktop.exe'
args = ["mcp"]
```

Reload the MCP configuration. Use a trusted client because screenshots, interface text and paths may reach the client and its model provider. If you have manual control of the test desktop, release it first.

### Test the connection with the included images

First, ask Codex to check the MCP connection without signing in to the test desktop.

> Call only the `status` tool on mqvirtualdesktop. Report the current state and next step. Do not start the desktop or change any settings.

`Available` means you can try starting the desktop. `Connected` with `ready=true` means it is ready. Replace the path below with the path to the extracted `images` folder, then send this second prompt.

> Use mqvirtualdesktop to open `C:\Tools\MQVirtualDesktop\images` on the test desktop. Select all items in the file list. Use `inspect(document=true)` to verify the folder path and selection count. Report both values and finish the task normally. Do not open or modify any files.

**Expected result** — In a fresh copy of the 1.0.4 portable build, `document.location` should point to that `images` folder and `document.selectedCount` should be **4**. The source tree contains a different number of images.

For a first GUI test, ask Codex to launch your app, report which buttons in its settings window are enabled or disabled, and close the window without saving changes.

[MCP tool reference](UserGuide.md#mcp-tool-reference) · [Optional Codex skill](skills/mqvirtualdesktop/SKILL.md) · [Release notes (Chinese)](CHANGELOG.md) · [中文使用说明](使用说明.md)

## FAQ

**What if startup fails?** Open PowerShell in the program folder and run `.\MQVirtualDesktop.exe doctor`. [Sign-in, settings and troubleshooting](UserGuide.md#sign-in-settings-and-troubleshooting)

**Will the agent take over my mouse?** MQ sends input to the test desktop. You can keep using your keyboard and mouse on the main desktop. Both sessions share your account, so some single-instance apps may affect a program already open on your main desktop.

**Can four tasks send input at once?** Up to four tasks can run in the same child session. Mouse and keyboard actions run in sequence. Press **Ctrl+1** through **Ctrl+4** to switch areas. Closing a tab leaves its task running.

**How do I zoom or watch several windows?** In a read-only preview, double-click or press **F11** to toggle full screen. Press **Esc** to exit full screen. Hold **Ctrl** and scroll to zoom, drag with the middle mouse button to pan, and press **Ctrl+0** to fit the image. Choose **••• → Open in new window** to watch a task separately.

**Can the agent keep working when I lock Windows?** Locking pauses input. On unlock MQ checks the original session and tasks. In the original chat, use `list_windows` then `inspect` with fresh references. Verify the last result before continuing. [Help, reconnection and shutdown](UserGuide.md#help-reconnection-and-shutdown)

**Can I prevent sleep during long tasks?** Enable **Settings → Prevent automatic sleep during AI tasks**. It is off by default. The display can still turn off and manual sleep remains available. Locking releases the request. Check `lifetime.power` in the `status` response.

## Connect an AI client (optional)

For other clients, choose **Settings → MCP → Copy MCP configuration** in MQ and give the JSON to a trusted client, or [configure the client manually](UserGuide.md#connect-an-ai-agent-optional). Specify a local executable or folder by full path. Enable automatic startup separately in **Settings → Apps → Allowlist**.

Use `MQVirtualDesktop.exe mcp` for one process per conversation. A shared process uses `mcp --shared` and requires a unique `threadId` or `mqvirtualdesktop/sessionId` for each conversation on every call. Both modes expose 27 tools by default. Clients supporting conditional schemas can append `--compact` for 18 tools.

## Choose a mode

- **Parallel** keeps apps visible together. The second task expands the desktop to the right, the third extends it down and the fourth uses the remaining area. MQ tries to restore the original size when no tasks or protected windows remain.
- **Round-robin** assigns each task a Windows virtual desktop within the child session. It is available only on **Windows 10 x64 build 19044**. Some apps stop drawing while hidden.

## Save and exit

Closing the manager keeps MQ running. Save your work and select **Quit app** for normal exit. For a verified session conflict, the manager shows **Sign out desktop** at the top right. Confirming closes all apps in that child session.

An MCP-created desktop closes after the last `finish_task` when no user window or blocker remains. Disconnected clients have 15 seconds to reconnect. User-created desktops never sign out automatically when MCP disconnects.

## About the project

100% AI-built. 0% human.

## Contributing

Read the [contribution guide](CONTRIBUTING.md) and [code of conduct](CODE_OF_CONDUCT.md) before filing an issue or opening a pull request. Please [report security or privacy concerns privately](SECURITY.md).

## License

The [custom MIT + NO CLAUDE license](LICENSE) permits use, modification, commercial use and redistribution subject to its terms. It excludes Anthropic and its affiliates. Do not let Claude read, analyze or invoke this project, or use it to train or evaluate Claude. This includes personal use, indirect access and inference-only sessions. Include the complete license when redistributing.
