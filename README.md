# MQ 虚拟桌面 1.0.1

[![Windows CI](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/build.yml)
[![Tests](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/static.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/static.yml)
[![CodeQL](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/security.yml)
[![Release](https://img.shields.io/github/v/release/mfkeeq199458/MQVirtualDesktop)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![Nightly](https://github.com/mfkeeq199458/MQVirtualDesktop/actions/workflows/release.yml/badge.svg?branch=main)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/tag/nightly)
[![Downloads](https://img.shields.io/github/downloads/mfkeeq199458/MQVirtualDesktop/total)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0078D4)](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)

[English](README.en.md) · [中文使用说明](docs/使用说明.md) · [English guide](docs/Guide.md) · [可选技能](skills/mqvirtualdesktop/SKILL.md)

在同一台 Windows 电脑上开一个测试桌面。你可以直接操作应用，也可以让不同的 AI 对话通过 MCP 分别处理任务。管理器最多保留 **4 个任务**，真实键鼠输入按顺序执行。

纯AI工程，含人量0%。

![并行模式下，管理器用四张卡片展示各区域的预览、就绪状态和输入队列](docs/images/overview-zh.jpg)

两张截图均拍自 Windows 10 x64 构建 19044 上的早期预览版。上图是实际子会话中的四个内置测试窗口。点卡片查看任务详情，按 **Ctrl+1** 至 **Ctrl+4** 切换区域。关闭标签后，任务仍会运行。

在单个任务的只读预览中，双击或按 **F11** 切换全屏，按 **Esc** 退出全屏。按住 **Ctrl** 滚动滚轮放大局部，中键拖动平移，**Ctrl+0** 恢复自适应。要同时查看多个任务，点 **••• → 独立窗口**。[查看全屏、缩放、平移和多窗口实拍](docs/使用说明.md#只读预览实拍)

> **启动前请保存主桌面的工作。** 两个会话共享 Windows 账户、文件、网络及部分单实例应用。远程操作时请准备备用连接。

## 直接让 AI 测试

已经接入 MCP 时，直接告诉 AI 要测试的程序或文件夹和预期结果。例如“在测试桌面打开 `C:\Reports`，进入图片目录，全选并告诉我选中了多少项”。后台按需启动。遇到临时窗口冲突，AI 可以重新核对窗口并继续。

## 首次安装和手动使用

下载[最新正式版](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/latest)中的 `win-x64.zip` 程序包，完整解压后双击 `MQVirtualDesktop.Host.exe`。便携包已内置 .NET 10 桌面运行时。[Nightly 预览版](https://github.com/mfkeeq199458/MQVirtualDesktop/releases/tag/nightly)每天北京时间 03:17 检查更新，有新提交才自动构建。下载后可用 `Get-FileHash -Algorithm SHA256 .\文件名.zip` 与同一版本的校验清单比对。

1. 准备 Windows x64 桌面环境，确认 Windows 子会话已启用、本机 RDP ActiveX 可用。从源码编译需要 .NET 10 SDK，运行本地编译产物需要 .NET 10 Desktop Runtime。
2. 双击根目录的 [一键编译.cmd](一键编译.cmd)。脚本将客户端、宿主和独立注销脚本写入 `build\MQVirtualDesktop`，不会打包、安装或自动登录。已有可运行目录时可跳过这一步。
3. 打开程序目录，双击 `MQVirtualDesktop.Host.exe`。首次选择是否自动启动，点击“启动桌面”。启动遇阻时，在该目录的 PowerShell 中运行 `.\MQVirtualDesktop.exe doctor` 查看原因。
4. 在测试桌面中手动打开应用，或在“应用”里添加本地程序。手动操作无需配置 AI 客户端。

![启动页提供轮询、并行和自动启动选项](docs/images/start-zh.jpg)

## 接入 AI（可选）

在“设置 → AI 接入”添加客户端，按[使用说明](docs/使用说明.md)重新加载配置。测试程序需在“应用”中登记，本地文件夹可直接指定。手动控制桌面时先交还控制。截图、控件文字和路径可能传给客户端及其模型服务。

停用时在同一位置点“移除接入”，只移除当前安装目录对应的 `mqvirtualdesktop` 条目。程序搬迁后可点“更新路径”。已有配置文件会在原目录生成 `.bak` 备份，请勿提交或分享。

通用入口为 `MQVirtualDesktop.exe mcp`。默认每个对话独立启动进程。共享进程使用 `mcp --shared`，要求客户端逐次提供每个对话唯一的 `threadId` 或 `mqvirtualdesktop/sessionId`。原有 `mcp --codex` 配置可继续使用。

## 选择模式

- **并行**适合需要持续显示的应用。第二个任务向右扩展，第三个向下扩展，第四个复用右下区域。全部结束且没有需要保护的窗口时，桌面尝试恢复初始尺寸。
- **轮询**让每个任务使用子会话内独立的 Win + Tab 桌面，按需切换。此模式仅在 Windows 10 x64 构建 19044 开放。后台窗口是否持续绘制取决于应用。

## 保存和退出

暂时离开时可最小化窗口，双击托盘图标或再次启动可找回桌面。结束使用时，先保存所有任务，再点“注销桌面”并核对会话号。宿主无响应或意外退出时，可双击程序目录中的 `注销桌面.cmd`。

## 参与项目

提交问题或改动前，请阅读[贡献指南](CONTRIBUTING.md)和[行为准则](CODE_OF_CONDUCT.md)。发现安全或隐私问题，请按[安全说明](SECURITY.md)私下报告。

## 许可

本项目采用 [MIT + NO CLAUDE 自定义许可证](LICENSE)。在遵守许可条件的前提下，允许使用、修改、商用和再分发。禁止 Anthropic 及其关联方使用本项目，也禁止任何人让 Claude 直接或间接读取、分析、调用本项目或用本项目训练、评测 Claude。个人使用、第三方转接和仅推理也受此限制。再分发时须保留完整许可证。
