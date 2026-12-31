# MQ Virtual Desktop｜给 AI 一个单独的 Windows 桌面

让 Codex 在测试桌面操作软件，你可以在主桌面继续工作。

[下载 Windows x64 版](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest) · [首次安装](#首次安装和手动使用) · [接入 Codex](#接入-codex) · [English](README.en.md)

[![Windows CI](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml)
[![Tests](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/static.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/static.yml)
[![CodeQL](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml)
[![Release](https://img.shields.io/github/v/release/mfkeeq199458/MQVirtualDesktop)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/mfkeeq199458/MQVirtualDesktop/total)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0078D4)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)

MQ 虚拟桌面在本机 Windows 子会话中运行应用。你可以手动操作，也可以通过内置的 **MCP Server** 让 AI 助手执行桌面自动化和 GUI 测试，无需另装虚拟机。

不同 AI 对话可以分别管理任务。你可以同时预览最多 **4 个任务**，真实键鼠输入按顺序执行。

MQ Virtual Desktop gives AI agents a separate Windows desktop for computer use, desktop automation and GUI testing via MCP.

![并行模式下，管理器用四张卡片展示各区域的预览、就绪状态和输入队列](images/overview-zh.jpg)

两张截图均拍自 Windows 10 x64 构建 19044 上的早期预览版。上图是实际子会话中的四个内置测试窗口。点卡片查看任务详情，按 **Ctrl+1** 至 **Ctrl+4** 切换区域。关闭标签后，任务仍会运行。

在单个任务的只读预览中，双击或按 **F11** 切换全屏，按 **Esc** 退出全屏。按住 **Ctrl** 滚动滚轮放大局部，中键拖动平移，**Ctrl+0** 恢复自适应。要同时查看多个任务，点 **••• → 独立窗口**。[查看全屏、缩放、平移和多窗口实拍](使用说明.md#只读预览实拍)

> **启动前请保存主桌面的工作。** 两个会话共享 Windows 账户、文件、网络及部分单实例应用。远程操作时请准备备用连接。

## 接入 Codex

解压后，在 Codex 的 `config.toml` 中添加以下配置。如果已有同名配置，请更新原条目。将 `command` 换成解压目录中 `MQVirtualDesktop.exe` 的完整路径，每个对话使用独立的 MCP 进程。

```toml
[mcp_servers.mqvirtualdesktop]
command = 'C:\Tools\MQVirtualDesktop\MQVirtualDesktop.exe'
args = ["mcp"]
```

配置生效后，可以先用一个只读任务验证连接。把路径换成本机已有的非敏感文件夹。

> 使用 mqvirtualdesktop 在测试桌面打开 `C:\Reports`，全选当前目录中可见的项目，告诉我选中了多少项。不要打开或修改文件。

测试桌面会按需启动。你还可以让 Codex 打开待测应用，检查设置窗口中的按钮是否可用，并报告实际结果。

[版本更新](CHANGELOG.md) · [中文使用说明](使用说明.md) · [English guide](UserGuide.md) · [可选技能](skills/mqvirtualdesktop/SKILL.md)

## 首次安装和手动使用

下载[最新正式版](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)中的 `win-x64.zip` 程序包，完整解压后双击 `MQVirtualDesktop.Host.exe`。便携包已内置 .NET 10 桌面运行时。下载后可用 `Get-FileHash -Algorithm SHA256 .\文件名.zip` 与同一版本的校验清单比对。

1. 准备 Windows x64 桌面环境，确认本机 RDP ActiveX 可用。从源码编译需要 .NET 10 SDK，运行本地编译产物需要 .NET 10 Desktop Runtime。
2. 双击根目录的 [一键编译.cmd](一键编译.cmd)。程序、注销脚本、中英文使用说明、配图、版本更新和许可证都会放到 `build\MQVirtualDesktop`。请保留整个目录，方便离线查看说明。编译不会安装程序或自动登录。已有可运行目录时可跳过这一步。
3. 打开程序目录，双击 `MQVirtualDesktop.Host.exe`。首次选择是否自动启动，点击“启动桌面”。启动遇阻时，在该目录的 PowerShell 中运行 `.\MQVirtualDesktop.exe doctor` 查看原因。
4. 在测试桌面中手动打开应用，或在“应用”里添加本地程序。手动操作无需配置 AI 客户端。

若 Windows 子会话已禁用，在本机提示中选择“允许并继续”。这会更改系统设置，可能需要管理员确认。取消即停止本次启动。通过 MCP 使用时，AI 必须先解释影响、取得本次明确同意，再调用 `enable_child_sessions` 并等待本机确认。该工具不会启动应用。退出 MQ 后系统设置保留。

“设置 → AI 任务运行时防止自动睡眠”默认关闭。开启后，运行中的 AI 任务（包括等待导出）可防止系统自动睡眠，仍允许关闭显示器和手动睡眠。用 `status` 的 `lifetime.power` 查看请求状态。锁屏会暂停输入并释放防睡眠请求。解锁后 MQ 自动复核原会话和任务，原对话须先用 `list_windows` 再用新引用 `inspect`。先核验结果，不重放操作。睡眠、真实断线或人工暂停后可能需要手动恢复。

![启动页提供轮询、并行和自动启动选项](images/start-zh.jpg)

## 接入 AI（可选）

在“设置”中点“复制 MCP 配置”，将 JSON 交给可信的 AI 客户端，或按[使用说明](使用说明.md)手动配置。可直接指定本地程序或文件夹的完整路径。需要自启动时，在“应用”中添加并勾选。手动控制桌面时先交还控制。截图、控件文字和路径可能传给客户端及其模型服务。

通用入口为 `MQVirtualDesktop.exe mcp`。默认每个对话独立启动进程。共享进程使用 `mcp --shared`，要求客户端逐次提供每个对话唯一的 `threadId` 或 `mqvirtualdesktop/sessionId`。

## 选择模式

- **并行**适合需要持续显示的应用。第二个任务向右扩展，第三个向下扩展，第四个复用右下区域。全部结束且没有需要保护的窗口时，桌面尝试恢复初始尺寸。
- **轮询**让每个任务使用子会话内独立的 Win + Tab 桌面，按需切换。此模式仅在 Windows 10 x64 构建 19044 开放。后台窗口是否持续绘制取决于应用。

## 保存和退出

暂时离开请最小化窗口。保存工作后，右键托盘选“退出”可正常关闭任务并注销测试桌面。管理器的“注销桌面”仍为独立操作；宿主无响应或意外退出时才使用 `注销桌面.cmd`，请先核对会话号。

MCP 创建的桌面在最后一方 `finish_task` 且没有用户窗口或阻塞后自动收尾；进程断线保留 15 秒重连期。用户创建的桌面不会因 MCP 断开而自动注销。 默认 `mcp` / `mcp --shared` 兼容原调用（27 项）；支持条件参数的客户端可追加 `--compact`（18 项）。

## 关于项目

纯AI工程，含人量0%。

## 参与项目

提交问题或改动前，请阅读[贡献指南](CONTRIBUTING.md)和[行为准则](CODE_OF_CONDUCT.md)。发现安全或隐私问题，请按[安全说明](SECURITY.md)私下报告。

## 许可

本项目采用 [MIT + NO CLAUDE 自定义许可证](LICENSE)。在遵守许可条件的前提下，允许使用、修改、商用和再分发。禁止 Anthropic 及其关联方使用本项目，也禁止任何人让 Claude 直接或间接读取、分析、调用本项目或用本项目训练、评测 Claude。个人使用、第三方转接和仅推理也受此限制。再分发时须保留完整许可证。
