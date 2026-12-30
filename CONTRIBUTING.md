# 参与贡献 · Contributing

欢迎用中文或英文提交问题和改进建议。参与前请阅读[行为准则](CODE_OF_CONDUCT.md)和[自定义许可证](LICENSE)，尤其是 NO CLAUDE 条款。安全或隐私问题请按[安全说明](SECURITY.md)私下报告。

## 提交改动

1. 从 `main` 创建分支。一次处理一个问题，说明复现步骤和预期结果。涉及界面时注明 Windows 构建号、显示缩放和任务模式。
2. 宿主、管理器与子会话代码在 `src/MQVirtualDesktop.Host`，MCP 和诊断在 `src/MQVirtualDesktop.Client`，共享协议和双语资源在 `src/Shared`。修改工具时同步检查两份使用说明和[技能说明](skills/mqvirtualdesktop/SKILL.md)。
3. 用 PowerShell 7 运行下方静态检查。需要编译时，按 [README](README.md) 在 Windows x64 上手动运行 `一键编译.cmd`。实机测试前保存工作，使用非敏感样本，远控时准备备用连接。
4. 在 PR 中说明实际验证了什么、还有什么没有验证。请勿上传真实桌面截图、客户端配置、日志、诊断包或生成的程序文件。

## Contributing changes

Issues and pull requests are welcome in English or Chinese. Read the [code of conduct](CODE_OF_CONDUCT.md) and [custom license](LICENSE), including the NO CLAUDE restriction. Report security and privacy concerns [privately](SECURITY.md).

1. Branch from `main` and keep each change focused. Include steps to reproduce and expected results. For UI issues, include the Windows build, display scaling and task mode.
2. The manager and child session live in `src/MQVirtualDesktop.Host`, MCP and diagnostics in `src/MQVirtualDesktop.Client`, and shared protocols and translations in `src/Shared`. For tool changes, review both guides and the [skill](skills/mqvirtualdesktop/SKILL.md).
3. Run the static checks below in PowerShell 7. To build manually on Windows x64, follow the [README](README.en.md). Save your work before testing a live session. Use sample data and have a backup connection when working remotely.
4. Describe what you tested and what remains unverified. Keep personal screenshots, client settings, logs, diagnostic bundles and binaries out of the PR.

## 静态检查 · Static checks

```powershell
git diff --check
git diff --cached --check
./tests/scripts/Test-MQVirtualDesktopLanguages.ps1 -StaticOnly
```

## 云端构建与发布 · GitHub Actions

- 推送到 `main` 或提交 PR 会触发 Windows 编译、离线测试、安装与回退测试、便携包解压验证、双语检查及 CodeQL。PR 另做依赖变更检查。GitHub 托管环境不执行真实登录、远控或模型调用。
- 手动运行 **Windows CI** 可获取保留 7 天的打包产物。**Nightly and releases** 在北京时间每天 03:17 检查 `main`，无变化时跳过。在 `main` 手动运行会强制构建并更新 `nightly` 预发布。
- 正式发布前，先在 `main` 更新 `src/Directory.Build.props` 和中英文 README 的版本号。仅推送与源码版本一致且高于最新正式版的数字标签（格式为 `X.Y.Z`），发布流程会校验附件后创建新正式版。不要移动已有正式标签。

Pushes to `main` and PRs run Windows builds, offline tests, install and rollback tests, portable archive checks, translation checks and CodeQL. PRs also get dependency review. Hosted checks do not sign in to a real child session, test remote control or call models.

Run **Windows CI** manually for a seven-day artifact. **Nightly and releases** checks for changes at 19:17 UTC daily. Dispatching it on `main` forces a build and updates the `nightly` prerelease. For a stable release, update the version in `src/Directory.Build.props` and both READMEs on `main`, then push a matching numeric `X.Y.Z` tag newer than the latest stable version. Keep existing stable tags intact.
