# MQ Virtual Desktop｜给 AI 一个单独的 Windows 桌面

让 Codex 在测试桌面操作应用，你在主桌面继续工作。MQ 虚拟桌面使用本机 Windows 子会话，无需另装虚拟机。

Windows MCP server for computer use, desktop automation and GUI testing. [Read in English](README.en.md)

**[下载 Windows x64 便携版](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)** · [首次安装](#首次安装和手动使用) · [接入 Codex](#接入-codex) · [使用说明](使用说明.md) · [版本更新](CHANGELOG.md)

[![Release](https://img.shields.io/github/v/release/mfkeeq199458/MQVirtualDesktop)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![Windows CI](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml)
[![CodeQL](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml)

你可以手动操作应用，也可以让不同的 AI 对话通过 MCP 分别执行桌面自动化任务。并行模式最多同时预览 **4 个任务**，真实键鼠输入按顺序执行。

![并行模式下，管理器用四张卡片展示各区域的预览、就绪状态和输入队列](images/overview-zh.jpg)

*上图是 Windows 10 x64 构建 19044 子会话中的四个内置测试窗口。两张截图均来自早期预览版。* [查看多窗口、全屏和缩放实拍](使用说明.md#只读预览实拍)

## 首次安装和手动使用

需要 Windows x64、本机 RDP ActiveX 和 Windows 子会话支持。**便携版已内置 .NET 10 桌面运行时**，无需编译。

> **启动前请保存主桌面的工作。** 两个会话共享 Windows 账户、文件、网络及部分单实例应用。只运行可信程序。远程连接可能中断，请准备备用连接。

1. 在[最新正式版](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)下载文件名以 **`-win-x64.zip`** 结尾的程序包和 `SHA256SUMS.txt`。`-source.zip` 是源码包。
2. 在 PowerShell 中运行 `Get-FileHash -Algorithm SHA256 .\文件名.zip`，把文件名替换为实际下载的名称。核对清单中同名文件的哈希值，确认一致后完整解压。
3. **手动试用**时，双击 `MQVirtualDesktop.Host.exe`，选择是否自动启动，再点“启动桌面”，连接后点“操作”。手动操作无需 AI 客户端。**使用 Codex** 时，直接按下节配置即可，测试桌面会按需启动。

若 Windows 子会话已禁用，在本机提示中选择“允许并继续”会更改系统设置，可能需要管理员确认。取消即停止本次启动。通过 MCP 使用时，AI 必须先解释影响、取得本次明确同意，再调用 `enable_child_sessions` 并等待本机确认。该工具不会启动应用。退出 MQ 后系统设置保留。

<details>
<summary>查看启动界面或从源码编译</summary>

![启动页提供轮询、并行和自动启动选项](images/start-zh.jpg)

从源码编译需要 .NET 10 SDK，运行本地编译产物需要 .NET 10 Desktop Runtime。双击根目录的 [一键编译.cmd](一键编译.cmd)，保留完整的 `build\MQVirtualDesktop` 目录。编译不会安装程序或自动登录。

</details>

## 接入 Codex

在 Codex 的 `config.toml` 中添加或更新以下条目。将 `command` 换成 **`MQVirtualDesktop.exe`** 的实际完整路径，保留单引号。每个对话使用独立的 MCP 进程。

```toml
[mcp_servers.mqvirtualdesktop]
command = 'C:\Tools\MQVirtualDesktop\MQVirtualDesktop.exe'
args = ["mcp"]
```

重新加载 MCP 配置。截图、控件文字和路径可能传给客户端及其模型服务，请仅使用可信客户端。若正在手动操作测试桌面，先交还控制。

### 用随包图片验证连接

先让 Codex 检查 MCP 连接，这一步无需登录测试桌面。

> 只调用 mqvirtualdesktop 的 `status`，告诉我当前状态和下一步。不要启动桌面或更改设置。

返回 `Available` 表示可以尝试启动，`Connected` 且 `ready=true` 表示桌面已就绪。把下面的路径换成解压目录里的 `images` 文件夹，再发送第二条指令。

> 用 mqvirtualdesktop 在测试桌面打开 `C:\Tools\MQVirtualDesktop\images`，全选文件列表中的项目。通过 `inspect(document=true)` 核对实际路径和选中数量，报告结果后正常结束本次任务。不要打开或修改文件。

**预期结果**　全新解压的 1.0.4 便携包中，`document.location` 应指向该 `images` 文件夹，`document.selectedCount` 应为 **4**。源码目录的图片数量不同。

验证通过后，可以让 Codex 做一次 GUI 测试。例如让它打开待测程序，列出设置窗口中可用和禁用的按钮，然后关闭窗口，不保存任何更改。

[MCP 工具参考](使用说明.md#mcp-工具参考) · [可选 Codex 技能](skills/mqvirtualdesktop/SKILL.md) · [English guide](UserGuide.md)

## 常见问题

**启动失败怎么排查？** 在程序目录打开 PowerShell，运行 `.\MQVirtualDesktop.exe doctor`。[登录、设置和故障处理](使用说明.md#登录设置和故障处理)

**AI 会占用主桌面的鼠标吗？** MQ 将输入发往测试桌面，你可以继续使用主桌面的键鼠。两个会话仍共享账户，某些单实例应用可能影响主桌面上已打开的程序。

**四个任务能同时输入吗？** 四个任务可以同时运行，真实键鼠输入按顺序执行。按 **Ctrl+1** 至 **Ctrl+4** 查看各区域，关闭标签后任务仍会运行。

**如何看清小字或同时观察多个窗口？** 在只读预览中双击或按 **F11** 切换全屏，按 **Esc** 退出全屏。按住 **Ctrl** 滚动滚轮缩放，中键拖动平移，**Ctrl+0** 恢复自适应。点 **••• → 独立窗口** 可单独查看任务。

**锁屏后 AI 还能操作吗？** 锁屏会暂停输入。解锁后 MQ 自动复核原会话和任务，原对话须先用 `list_windows` 再用新引用 `inspect`，核验结果后再继续。[暂停、接管和恢复](使用说明.md#暂停接管和恢复)

**长任务如何防止自动睡眠？** “设置 → AI 任务运行时防止自动睡眠”默认关闭。开启后，运行中的 AI 任务可防止系统自动睡眠，仍允许关闭显示器和手动睡眠。锁屏会释放防睡眠请求。用 `status` 的 `lifetime.power` 查看请求状态。

## 接入 AI（可选）

接入其他客户端时，在 MQ 的“设置 → MCP 接入”中点“复制 MCP 配置”，将 JSON 交给可信的 AI 客户端，或按[使用说明](使用说明.md#接入-ai可选)手动配置。可直接指定本地程序或文件夹的完整路径。需要自启动时，在“设置 → 应用管理 → 白名单”中添加并勾选。

通用入口为 `MQVirtualDesktop.exe mcp`。默认每个对话独立启动进程。共享进程使用 `mcp --shared`，要求客户端逐次提供每个对话唯一的 `threadId` 或 `mqvirtualdesktop/sessionId`。默认提供 27 项工具，支持条件参数的客户端可追加 `--compact`（18 项）。

## 选择模式

- **并行**适合需要持续显示的应用。第二个任务向右扩展，第三个向下扩展，第四个复用右下区域。全部结束且没有需要保护的窗口时，桌面尝试恢复初始尺寸。
- **轮询**让每个任务使用子会话内独立的 Win + Tab 桌面，按需切换。此模式仅在 Windows 10 x64 构建 19044 开放。后台窗口是否持续绘制取决于应用。

## 保存和退出

关闭管理器后 MQ 仍在后台运行。保存工作后选择“退出应用”可正常退出。检测到会话冲突并核实子会话后，管理器右上角会显示“注销桌面”。确认后会关闭该子会话内的所有程序。

MCP 创建的桌面在最后一方调用 `finish_task` 且没有用户窗口或阻塞后自动收尾。进程断线后有 15 秒重连时间。用户创建的桌面不会因 MCP 断开而自动注销。

## 关于项目

纯AI工程，含人量0%。

## 参与项目

提交问题或改动前，请阅读[贡献指南](CONTRIBUTING.md)和[行为准则](CODE_OF_CONDUCT.md)。发现安全或隐私问题，请按[安全说明](SECURITY.md)私下报告。

## 许可

本项目采用 [MIT + NO CLAUDE 自定义许可证](LICENSE)。在遵守许可条件的前提下，允许使用、修改、商用和再分发。禁止 Anthropic 及其关联方使用本项目，也禁止任何人让 Claude 直接或间接读取、分析、调用本项目或用本项目训练、评测 Claude。个人使用、第三方转接和仅推理也受此限制。再分发时须保留完整许可证。
