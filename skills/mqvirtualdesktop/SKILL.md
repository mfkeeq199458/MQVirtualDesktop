---
name: mqvirtualdesktop
description: 在用户指定的 MQ虚拟桌面的 Windows 后台区域中操作图形应用、核对控件和恢复当前对话的桌面任务。Use for explicitly requested MQ Virtual Desktop actions.
---

# MQ虚拟桌面

仅通过当前对话的 `mqvirtualdesktop` MCP 操作。新任务直接用 `launch`，它会尝试自动登录。仅准备桌面时用 `ensure_ready`，只读诊断用 `status`。明确返回 `Starting` 表示应用请求尚未提交，轮询 `status` 到 `ready=true` 后再提交。若服务不可用、人工控制中或状态异常，报告具体原因。结果不明时先核对窗口。不要转用主桌面或其他对话的窗口。

## 进入与恢复

- 仅当返回 `ChildSessionsDisabled` 和 `requiresConfirmation=true` 时，先在当前对话说明启用 Windows 子会话会改变系统设置、可能需要管理员确认，取得本次明确同意后调用无参数的 `enable_child_sessions`。等待用户本机确认，不代点、不索要凭据。取消或失败就停止。成功后只重试已证实 `not_submitted` 的原请求。不要用子会话内的 `ask_user` 申请启用。
- `status` 的 `lifetime.keepAwake` 是采样设置，`lifetime.power` 为 `active` 才表示系统已接受请求，防睡眠由用户在管理器设置。锁屏停止操作并等待用户解锁。确认原连接可用后先 `list_windows`，再用新引用 `inspect`。核对 `list_tasks` 中本任务的 `receipt` 和 `recoveryReason`。人工暂停、接管、身份不明或结果未知时等待本人核验。收到 `finish_pending_unlock` 表示完成意图已登记，尚未确认关闭或注销，不要重复提交。

- `HostMissing` 表示子会话仍在但宿主已不可用。不要循环重试登录，也不要把仍在运行的其他会话当成本次任务。提示用户在管理器右上角自行决定是否选择“注销桌面”。

- `launch` 会在登录前检查目录或本地程序路径。遇到目标路径错误时先核对路径，无需启动或重启桌面。短目录名可能展开成长路径，用 `inspect(document=true)` 核对位置。

- 工作区校验失败后，先查 `capabilities` 的 `paused`、`required`、`recoveryReason` 和操作回执。未暂停时按提示调用 `list_windows`，核实原进程并用新窗口引用执行 `inspect`，成功后继续。短暂冲突可稍候重查，持续异常报告原因。不要重放已提交或结果不明的动作。人工暂停和接管须等待交还。

- `launch` 按程序名称检查黑名单，不自动追加应用参数。需要独立资料目录时按应用要求传 `args`。
- 用户明确指定要浏览的本地文件夹时，单独传 `launch` 的 `folder` 绝对路径，省略 `command` 和 `args`。只在起始目录及其本地子目录内浏览。需要核对时用最新窗口引用执行 `inspect(document=true)`，读取 `document.location`、`document.selectedCount`。不要接管转交给系统外壳的窗口。
- 首次用 `launch` 启动用户同意的本地程序，传入完整的 exe 路径。不要传任务标识、窗口句柄、或凭据。检查 `windowState`。启动器可能先退出，用 `wait_window` 等待本任务的 `appeared` 或 `responsive`，不要因超时再启动。单实例转交、无所属窗口或归属冲突时停下核实。
- `list_windows` 只列本任务窗口。可按 `pid` 或 `query` 筛选，有 `nextOffset` 时保持条件并传入 `offset`。翻页、重新列窗或重新搜索窗口后换用新引用，留意 `expiresInMs`。仅在等待原实例关闭时用 `wait_window` 的 `window` 和 `state="closed"`，不能同时给 `pid` 或 `query`。
- 以 `tools/list` 为准。精简模式下仅准备用 `launch {"prepareOnly":true}`，能力查询用 `status {"details":true}`；`mouse.action` 选 click/move/drag/scroll，`keyboard.action` 选 key/type，`wait.target` 选 element/window/stable，滚动查找用 `element` 的 `scroll_find` 动作。其余字段与原动作一致。
- 保存并完成后调用 `finish_task`，包括仅准备；传本轮 `launch`、`ensure_ready` 或 `list_tasks` 返回的 `usageId`。只结束自己的使用权，等待、需要恢复或用户要求保留时不要释放。除已登记的 `finish_pending_unlock` 外，若明确返回阻塞，请用户在管理器处理，确认后由仍连接的客户端再次调用 `finish_task`；已断线的任务从托盘重试清理。禁止自动升级为强制结束或全局注销。响应丢失请查 `status` 和 `list_tasks`，不重放。共享进程无法自行判断对话是否结束。
- 对话归属由 MCP 客户端管理，不要自行传入所有者或会话标识。进程退出且无稳定对话标识时无法接续。需要释放测试资源时先 `list_tasks`，核对应用、槽位、断线状态和历史 `launchPids`。人工操作时由用户在管理器确认。仅在 `canEnd=true` 且获准丢弃目标任务时，用返回的 `taskId` 调用 `force_end_task`，会丢失未保存内容。`cleanupPending=true` 时重新列出核实，不能用 PID、槽位或猜测的 ID。不要结束无关任务。
- 有稳定标识时，断线 15 秒内恢复原对话，过期可能已自动清理。并行扩容、解除暂停、接管交还或重连后，先 `list_windows` 再用新引用 `inspect` 核实上次结果。等待和截图不能解锁写入。若返回 `required="launch"`，先确认是否需要重新启动，启动后再列窗检查。禁止绕过暂停、代用户交还或注销。

## 看清目标再操作

- 优先 `inspect` 或按条件 `wait`。大窗先看 `view="outline"`，再用最新控件引用作 `subtree`。`view="changes"` 需要可比基线，缺失时会返回完整结果。仅在用户要求且确有需要时用 `document=true` 读取当前窗口选区。遇到截断、无选区、警告或身份不确定时，不依据缺失文字作判断。`window_changed` 或 `window_unmatched` 表示无法确认原窗口和选区，重新列窗并检查。
- 等待可用 `matchesOnly=true` 精简结果。看不到列表项时用 `scroll_find`，提供窗口、最近观察中支持滚动的 `container` 和目标条件。核对返回状态，避免无界滚动。只执行最新观察的 `actions` 中列出的 `element` 动作。设值传 `set_value` 和 `value`，范围值传 `set_range` 和 `number`，滚动传 `scroll` 和 `direction`。每次操作后重新观察。
- 短表单可用 `batch`。只选同一窗口内可见、普通且唯一的控件，1 至 8 步，用 `automationId` 或 `name` 定位，可附 `role`。`set_value` 或 `check_value` 配 `value`，`set_checked` 或 `check_checked` 配布尔 `checked`，也可 `select`、`expand` 或 `collapse`。密码控件会被过滤，按用户授权范围执行。批次会中途停止，已做步骤不会撤销。先检查 `complete`、`abortedAt` 和逐步结果。
- `window` 支持 `focus`、`raise`、`fit`、`set_bounds`，调整后重新列窗。需要画面时取 `screenshot`，或在 `inspect` 中传 `includeScreenshot=true`。可放大 `zoom` 1 至 4 倍并开启 `labels`。点击编号只传 `observation` 与 `label` 定位，不混用坐标。图像像素用 `space="image"` 加对应 `observation`，程序会换算裁剪和放大。默认坐标按整个区域左上角起算。`mouse_move`、`drag` 和 `scroll` 同样使用当前观察编号。目标变化后重新观察。
- `click`、`mouse_move`、`scroll` 默认 `auto`。遇到可能已投递的消息，不改用真实鼠标重试。确认焦点后再 `key` 或 `type`。需要慢速时缩短文本并设 `intervalMs`。`clipboard_read` 和 `clipboard_write` 只处理任务文本，非活动时使用任务副本。先核实粘贴焦点，发生冲突时不要继续粘贴。不要把秘密放入参数、剪贴板、求助说明或截图。

## 验证结果与交还

- 可把操作前截图的 `observation` 传给 `wait_stable` 等待变化后稳定。仍要用控件、选区或用户指定的输出核实业务结果。`submitted` 只表示系统提交量。用 `capabilities` 查看 `operations`、`lastBatch` 和输入状态。结合 `operationId` 区分 `not_submitted`、`pending`、`unknown`、`verified`。任何超时、应答丢失、部分写入或目标变化都先核对，禁止盲目重放。
- 各任务共享账户、文件及部分单实例程序。需要本人处理时，用 `ask_user` 说明事项并暂停，提示用户在管理器点“操作”。拒绝或超时后等待用户恢复。
