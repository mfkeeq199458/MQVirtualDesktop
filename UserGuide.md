# MQ Virtual Desktop for Windows x64

Open a Windows child session to test trusted applications. You can use the mouse and keyboard directly or hand tasks to an AI agent. Manual use does not require an AI client, MCP or Python.

**Already connected to an AI client?** Send the task and target path directly. The AI starts the desktop as needed. Release manual control if active.

## First manual start

1. Use Windows x64 with the desktop experience and the local RDP ActiveX control. The portable package includes .NET 10 Desktop Runtime. For other builds, install the runtime separately. To build from source, install the .NET 10 SDK, double-click `一键编译.cmd` in the project root and open `build\MQVirtualDesktop`. Keep the program files together.
2. **Save your work on the main desktop.** Both sessions share the account, files, network and some single-instance apps. Services and scheduled tasks can still start apps even when ordinary startup entries are skipped.
3. For startup issues, open **Settings → General → Advanced settings** or run `./MQVirtualDesktop.exe doctor`.
4. Double-click `MQVirtualDesktop.Host.exe`. Review the shared account notice, choose whether to start automatically next time and start the desktop. Subsequent launches try to restore the existing desktop first. Select a language in Settings and restart to apply it. The client also accepts `MQVD_LANGUAGE` set to `en` or `zh`.
5. Select **Control** to use the desktop. Closing the manager keeps MQ running. Double-click the tray icon to return. Save your work and select **Quit app** to exit.

If Windows child sessions are disabled, choose **Allow and continue** in the local prompt. This changes a system setting and may require administrator approval. Cancelling stops this attempt. With MCP, the AI must explain the change and obtain consent before calling `enable_child_sessions`. The tool starts no application.

**Settings → Prevent automatic sleep during AI tasks** is off by default. It applies to active AI tasks, including long waits for an export. It allows the display to turn off and permits manual sleep. See `status` → `lifetime.power` for the request state. Locking pauses input and releases the request. On unlock MQ checks the original session and tasks. In the original chat, use `list_windows` then `inspect` with fresh references. Review uncertain results without replaying actions. Sleep, disconnects and manual pauses may need manual recovery.

## Choose the work area

The default resolution follows the primary display at sign-in. A custom size applies at the next sign-in. Changing the local window size or using full screen leaves the test resolution unchanged.

- **Parallel** starts with one work area. A second task doubles the width and a third doubles the height. A fourth reuses the remaining area. Vacancies are filled first. After resizing, list and inspect windows again. Reduce the base size if a dimension exceeds 8192 or the total exceeds 33,177,600 pixels. MQ attempts to shrink when idle with no windows to protect.
- **Round-robin** is preferred on first use and is available on Windows 10 x64 build 19044 only. Each task gets a Win + Tab desktop inside the child session. Input requires activation and verification. Background work may continue while hidden. Some apps slow down or stop drawing when hidden. Choose Parallel if an app needs to stay visible. **Last frame** can be stale. Select the tab to refresh. Other tasks can rotate without changing the selected tab. Manual control blocks switching away. Pinned windows, an Explorer restart or unclear ownership can stop operations. If a desktop remains unverified, use **Check desktops again** when all tasks have ended. New assignments wait for verification.

## Use the manager

- When connected with no tasks, the manager shows a read-only view of the child desktop. Select **Control** to interact and **Stop controlling** to return. Change modes in **Settings → General**.
- **Settings → Apps → Allowlist** controls sign-in startup only. Checked apps start from their registered paths unless a process with the same name already runs in the child session. Manual and MCP launches do not require a listing.
- **Settings → Apps → Blocklist** takes priority for automatic, manual and AI launches. Choose an executable or enter a process name and select **Add by name**. Names ignore case and the .exe suffix. Both lists save automatically. MQ periodically stops matching processes in the child session, including ones already running. External launches may run briefly. Forced closure can lose work or disconnect remote access.
- Use **Quit app** for normal exit. If a child session remains without a host, the connection fails or exit is blocked, the manager shows **Sign out desktop** at the top right once it verifies the session. Check the session number before confirming. Signing out closes every app in that session and may discard unsaved work.
- In **Settings → MCP**, copy the configuration for your client or copy the instructions to paste into a configured chat.
- Choose a task card or tab. Use Ctrl+Tab or Ctrl+Shift+Tab to cycle through tabs and Ctrl+1 through Ctrl+4 to select an area.
- Right-click a task tab or open its **•••** menu to pause, resume, end the task or open a separate preview.
- **View a task.** Select an Overview card to open its read-only preview. Double-click the image, press F11 or select **Full screen** to fill the current display. Double-click again or press F11 or Esc to exit full screen. Check the capture time because a busy or inactive task may show an older frame.
- **Zoom in.** Hold Ctrl and scroll over a read-only preview to zoom around the pointer, up to 8 times the fitted size. Drag with the middle mouse button to pan. Press Ctrl + 0 to fit the image again. Zoom only affects the local view. During manual control, double-clicks and scrolling still go to the application.
- Open a separate preview from the task menu. Pin it in that window or move it to another monitor and press F11 for full screen. Closing a preview keeps the task running.
The screenshots below show an earlier version. Use the controls described above.
- Press F5 to refresh or Esc to cancel a confirmation or close the current panel or notice. **Activity** shows queue delays, recent actions and delivery states. **Connection diagnostics** shows version, session and startup checks. Select **Save report** to export a filtered summary. Keep the raw state file private.

### Read-only preview screenshots

Captured in version 1.0.0 on Windows 10 x64 build 19044, using the Chinese interface and sample data in verification mode.

**Full screen.** Press F11 to expand a task. Its area, read-only status and capture time remain in the upper left. Press Esc to exit.

![Full-screen preview of area 1 with its task label and timestamp in the upper left](images/fullscreen-zh.jpg)

**Zoom.** Point to the part you want to inspect, hold Ctrl and scroll up. The indicator in the lower left shows that the separate preview for area 2 is at 173%.

![Area 2 at 173% zoom with the entire row of keyboard shortcuts visible](images/zoom-zh.jpg)

**Pan.** Hold the middle mouse button and drag up and to the left. The zoom shortcut moves to the left edge while the scale stays at 173%. Press Ctrl + 0 to fit the image again.

![After panning, the Ctrl + Wheel shortcut is on the left and the zoom indicator still reads 173%](images/pan-zh.jpg)

**Multiple windows.** Four tasks are running. The manager shows area 4, the pinned preview on the left shows area 3, and the separate window on the right shows area 1.

![Four ready tasks with three areas visible in the manager, a pinned preview and a separate window](images/multiwindow-zh.jpg)

## Connect an AI agent (optional)

Select **Settings → MCP → Copy MCP configuration**. Ask a trusted agent to register the copied JSON as a local stdio server named `mqvirtualdesktop` in its own format, then reload the MCP configuration. The updated catalog should list 27 tools. Give the AI a task and the full path of a local app or local folder. Release manual control if active. Skills and Python are optional. The client handles model access. MQ uses local stdio and named pipes.

**Optional compact mode (18 tools):** Append `--compact` to `mcp` or `mcp --shared`. It changes discovery and naming, not binding or permissions. Existing clients need no changes. Use the default if the client cannot express `oneOf` conditions.

- `launch {"prepareOnly":true}` replaces `ensure_ready {}`. `status {"details":true}` returns current task capabilities and status; only explicit `probeCapture:true` requests a capture probe.
- Set `wait.target` to `element`, `window` or `stable`, `mouse.action` to `click`, `move`, `drag` or `scroll`, and `keyboard.action` to `key` or `type`. Keep the original fields for each action; do not mix them.
- Use `element` with `action:"scroll_find"` and the original `window`, `container` and conditions. Batch, clipboard, takeover, screenshot and task closure permissions are unchanged.

**License restriction.** The custom MIT + NO CLAUDE license prohibits giving Claude access to read, analyze, invoke or control this project, including through another client or proxy. Upgrading leaves third-party configuration files untouched. If you previously connected Claude Code, remove the `mqvirtualdesktop` entry in that client and reload its configuration.

**Upgrading:** If your client uses `mcp --codex` or `mcp --dedicated`, replace it with `mcp` and reload the MCP configuration. Keep `--shared` for shared processes.

The button copies only `command` and `args` for the current installation. The manager does not read or write client configuration files. After moving MQ, copy the new path and update the client. To disconnect, remove `mqvirtualdesktop` in the client.

For manual setup with `mcpServers`, place the copied object under `mqvirtualdesktop`, for example:

```json
{"mcpServers":{"mqvirtualdesktop":{"command":"C:\\Tools\\MQVirtualDesktop\\MQVirtualDesktop.exe","args":["mcp"]}}}
```

- **Force end.** In the manager, select a task and confirm **Force end** in its task menu. This revokes manual control and terminates the task’s entire Windows job without waiting for a window review. Unsaved changes are lost. A working host and agent connection is required. External processes outside the job are unaffected.
- **MCP cleanup.** `list_tasks` shows your conversation’s tasks and disconnected tasks without session IDs. Verify `app`, `slot`, `detached` and `launchPids` (recorded at launch, not a live inventory). When authorized to discard a task, call `force_end_task` with `{"taskId":"<ID from list_tasks>"}`, never a PID or slot. If `cleanupPending` is true, list again until the task disappears. If `canEnd=false`, manual control requires confirmation in the manager. Check `cleanupError` before retrying. If `clipboardConflict=true`, check and clear the child session clipboard manually.
- **Separate process per chat.** Use `mcp`. The first conversation ID is pinned. Without an ID the process owns one task and must serve only one chat. After exit a new process cannot resume it. Check `list_tasks` if normal cleanup is blocked.
- **Shared process.** Use `mcp --shared`. The client must send a stable string unique to each chat in `params._meta` on every `tools/call`. MQ prefers `mqvirtualdesktop/sessionId` over `threadId`. A bare `sessionId` is rejected in shared mode. Chats that send the same ID share a task. Never supply IDs through model arguments. Without IDs, use separate processes. Shared requests run sequentially.
- **Resume.** Dedicated processes also accept `sessionId`. Keep the parent process name, `clientInfo.name`, ID field and value unchanged. After the previous connection closes, call `list_windows` then `inspect`. Client names in the main task list are labels for identification only.
- **Codex.** Use `mcp` with one process per chat. The same session rules apply to all clients.

```toml
[mcp_servers.mqvirtualdesktop]
command = 'C:\Tools\MQVirtualDesktop\MQVirtualDesktop.exe'
args = ["mcp"]
```

To use the optional skill, copy the project's `skills\mqvirtualdesktop` folder to your Codex skills directory. Check and back up any existing copy first. Building MQ does not register the skill or the MCP server. Invoke `$mqvirtualdesktop` in a conversation and describe your task.

## Help, reconnection and shutdown

The agent briefly rechecks window ownership after a desktop change. If verification still fails, the AI can follow `capabilities.required`, list windows and inspect a fresh reference before continuing. No manual resume is needed. `recoveryReason` identifies the failed check. Verify the outcome of any submitted or uncertain action before continuing.

The same button switches between **Pause** and **Resume**. Use **Pause all tasks** in the tray to revoke manual control and stop further input. Review the IDs of operations still finishing. `ask_user` pauses one task with a 1–500 character message and its own request ID. Help requests are silent. Open the matching task from the tray menu. The `timeout` is 1000 to 86400000 ms, default 15 minutes. Declining or letting a request expire leaves the task paused. Keep secrets out of requests and tool arguments. Pausing cannot recall input already submitted.

1. Select **Control**. MQ pauses a running task and waits for the current input to finish.
2. Select **Stop controlling** to return. A previously paused task stays paused. Closing or minimizing the control window also leaves the task paused. Resume it from the task menu.
3. Call `ask_user` to pause for assistance. MQ filters recognized password controls. Window titles and business text do not trigger automatic pauses. Ordinary screenshots may contain sensitive data.

If the client supplies stable IDs, resume the original conversation after a disconnect. For a disconnected display choose **Reconnect display**. Verify the original host, agent, session and task before handing back control. Parent session locks and missed heartbeats also block writing. Losing the original agent or session prevents recovery from the state file. After reconnecting or resuming, run `list_windows` and then `inspect` on a fresh reference before writing. A screenshot or a successful wait cannot unlock input. If the job has no live processes and the list reports `required="launch"`, confirm a fresh start is appropriate. Launch, list and inspect again. Always check uncertain outcomes before another attempt.

## Sign-in, settings and troubleshooting

Use the current Windows identity by default. Alternative credentials are under Settings, in the advanced section. Settings and application registrations are stored in `desktop-options.json` and `apps.json` under `%LOCALAPPDATA%\MQVirtualDesktop`. The first list edit imports `allowed-apps.json` and `blocked-apps.txt` and leaves both originals in place.

- **MCP sign-in.** If Windows authentication fails during startup from `launch` or `ensure_ready` and the child session is free, Windows prompts once on the local PC. Use the current account only. MQ neither reads saved credentials nor saves this password. Cancel unexpected prompts. Never send passwords in chat. On `Starting`, poll `status` until `ready=true` before submitting work. Do not automatically retry a cancelled sign-in.
- **Manual sign-in** accepts only the current account. The password is saved under `MQVirtualDesktop/child-session` in Windows Credential Manager only after explicit consent and a verified successful login. Sign-in options allow using saved credentials, a single fallback on a confirmed authentication failure with a free child session, or removal of saved credentials.
- **Interrupted startup.** Cancellation may have to wait for sign-in to finish. If only sign-out is available, verify the session, sign out, close the host and choose **Restore interrupted startup changes** in Settings. Keep recovery files intact if a conflict is reported. Do not manually delete startup entries or `agent.pending`.
- **Single-instance apps.** Both sessions share an account. Verify the window and process if a launch is forwarded to an existing instance.
- **Operation in progress.** Wait for input or preview work to finish before resuming. Check recent operations and the screen before repeating a request.
- **Desktop unavailable.** Run `.\MQVirtualDesktop.exe status` in the program directory. The child session may outlive the host. Reopen the manager to find **Sign out desktop**. If the manager is unresponsive, run `.\MQVirtualDesktop.Host.exe emergency-signout` to open a separate confirmation dialog.
- **End a task.** Save your work and review the processes and windows. Ending a task stops all its processes. Review the list again if it changes or confirmation expires. Signing out closes every app in the child session.
- **Remove MQ.** Sign out and resolve pending recovery first. Remove saved credentials in Sign-in options if needed. Remove only the MCP entries and skill you added, then delete the program directory. Back up any data you need before removing files in `%LOCALAPPDATA%\MQVirtualDesktop`.

## MCP tool reference

### Launch and find windows

- Before signing in, `launch` checks that the folder exists or that the local executable path is valid. Local folders accept Windows short paths and trailing backslashes. Read the actual location with `inspect`.

- `status` checks the environment without signing in or requiring a task. It returns `state`, `ready`, `next` and `warning`. `Available` means startup is possible. `Connected` with `ready=true` means the desktop is verified. The agent still checks the launch target and task state.
- For `ChildSessionsDisabled` with `requiresConfirmation=true`, explain the system change and possible administrator prompt in the original chat. Get explicit consent for this attempt before calling `enable_child_sessions` with no arguments. Wait for local confirmation. Do not use `ask_user` inside the desktop. If elevation is required, only the enable action requests UAC and the same account must confirm again. Stop on cancellation or failure. After `Enabled`, retry only the original request marked `delivery=not_submitted`. Exiting MQ leaves the setting enabled.
- Sleep prevention defaults to off. The host samples the manager setting on a valid heartbeat. In `status`, `lifetime.keepAwake` is the sampled setting. For `lifetime.power`, `active` means Windows accepted the request, `idle` means no request is held and `failed` means a request or release failed. Missing fields or `lifetime=unknown` are inconclusive. Preparation, polling, waiting for intervention, locking, losing the connection or leftover processes alone do not keep Windows awake. The display can turn off and manual sleep remains available.
- Wait for the user to unlock on `Locked` and for checks to finish on `Recovering`. Ask the user to check the connection on `Disconnected` or `Unknown`. Only an actual client disconnect starts the 15-second grace period, even during a lock. After recovery, check your own `receipt.operationId`, `receipt.delivery` and `recoveryReason` in `list_tasks`. Get human review for `result_unknown` or `review_required`. Respect manual pauses and manual control. Call `list_windows` then `inspect` with a fresh reference. Never replay a potentially delivered action.
- `finish_pending_unlock` with `finished=false` records the intent to finish. Closure and sign-out remain unverified. A duplicate with the same `usageId` only returns a receipt. Do not resubmit. Check `status` and `list_tasks` after unlocking. Resolve remaining blockers in the manager and use **Retry cleanup** in the tray.
- `HostMissing` means a Windows child session remains without an active host. Starting again cannot restore its tasks. Review unsaved work and the session number before choosing **Sign out desktop** in the manager.
- After saving and completing work, call `finish_task` even for preparation alone. `{}` works on first use. Prefer `{"usageId":"current value"}` from `launch`, `ensure_ready` or `list_tasks`; it is required on subsequent uses. `finished` refers to your task only. See `desktop`, `remainingUsers` and `reason` for the host. Check `status` and tasks after a lost reply; never replay. Do not release while waiting or asked to keep work open. A shared service that stays connected without a completion signal cannot infer chat completion.
- Reconnect within 15 seconds of disconnect. After that, MQ attempts normal closure of that user's tasks only. It never forces exit or answers save prompts. For manual control, unsaved work or unknown windows, review in the manager. Except for `finish_pending_unlock`, after resolving a confirmed blocker, call `finish_task` again if still connected, or choose **Retry cleanup** in the tray for disconnected tasks. `force_end_task` is not normal completion. An MCP-created desktop requests sign-out only after all users release it and user windows close. Minimized windows still count. A user-created desktop stays open. **Quit app** in the tray applies to both, with confirmation for active tasks. Only verified session disappearance means exit succeeded.
- Optional local diagnostic: `MQVirtualDesktop.exe doctor --watch-login`. Press Enter to compare selected non-password sign-in fields with the previous stage; type q and Enter to stop. Only stage and changed field names are printed. No values are logged or written back; this cannot establish the cause of a startup issue.
- Use `ensure_ready` to prepare the desktop alone or call `launch` directly for new work. When idle, MQ attempts to start the tray host with the current Windows account, the configured resolution and a supported layout. It skips ordinary startup entries. Configured automatic apps may still run. The manager can stay closed.
- Preparation waits about 20 seconds. An explicit `Starting` reply means no app request was submitted. Poll `status` until ready before submitting it. If the outcome is uncertain, use `list_windows` and `inspect` first. Follow the returned advice for manual control, a locked desktop, failed sign-in or pending recovery.
- To browse a local folder requested by the user, call `launch` with just `{"folder":"C:\\Reports"}`. Omit `command` and `args`. The task hosts a Windows Explorer folder view. Use an absolute drive path of up to 2048 UTF-16 code units. Navigation stays in the initial folder and its local subfolders. Links, mount points and network paths are refused. File operations still use the current account's permissions. Use Alt+Up to go up one level within the starting folder. Call `inspect` with the latest window reference and `document=true` to read `document.location` and `document.selectedCount`. A normal `explorer.exe` launch may hand off to a window outside the job. The task cannot adopt it.
- The first `launch` assigns the task. Pass the absolute path of a local Windows executable as `command`. UNC paths, device paths, and mapped network drives are rejected. The blocklist applies by executable name. MQ adds no profile arguments. Supply any required profile directory in `args`. Check the actual window and PID before continuing. Check `windowState` and `activeProcesses`. A launcher may exit while its child process is starting. Verify any handoff to another instance.
- Use `wait_window` to wait for `appeared` or `responsive`. Filter by `pid` or `query`, or pass an existing `window` alone. A search refreshes references. Use `state="closed"` with the original `window` to check for closure. Hiding and minimizing leave the original window open. The default timeout is 5000 ms, with a range of 0 to 20000. Check ownership and processes before retrying after `timeout`, `unknown` or `exited_or_forwarded`.
- `list_windows` returns verified visible windows. Optionally restrict results by `pid` or use `query` for a case-insensitive substring in the title or process name. Keep filters unchanged across pages. Request the next page with `offset` set to the returned `nextOffset`. Each page replaces earlier references. Check `expiresInMs` for their remaining lifetime. Use `window` with `focus`, `raise`, `fit` or `set_bounds`. The latter requires `x`, `y`, `width` and `height` together. List again after moving a window.

### Observe controls and documents

- `inspect` reads the control tree. The default budgets are 200 controls, depth 8 and 6000 UTF-16 code units. Their maximums are 500, 20 and 12000. Use `maxElements` and `maxDepth` to limit traversal and `includeOffscreen` to include offscreen controls. Text and selections share the `maxTextChars` budget, counted in UTF-16 code units. Each control also has separate caps on text and selection length, so increasing the total budget may still leave content truncated. See `tools/list` for parameter ranges. Optional `includeScreenshot=true` appends a masked window image to the text result. If the window moves or capture fails, check `screenshotError`. The page lifetime remaining is `expiresInMs`.
- `wait` requires a name, role, automation ID or text condition. States are `exists`, `enabled`, `disabled` and `missing`. `missing` requires a complete traversal of the default visible controls with no warnings and does not accept a text condition. A timeout of zero requests one check.
- Select `view="outline"` to omit body text, then use a recent element reference as `subtree` to expand its branch with its ancestors. `view="changes"` compares structure and control state, excluding text content. After a failed inspection or an incompatible baseline the next comparison returns `full`. Optional `document=true` attempts to read the selection from the exact Word window, one Excel range, WPS Writer or Spreadsheets, Explorer location and selection count or a UI Automation selection. WPS requires a running provider that uniquely identifies the window and document, or a verifiable UI Automation selection in that window. If the document, worksheet or selection changes while reading, check for `window_changed` or `window_unmatched` and inspect the intended window again. Table excerpts are limited to 12 rows by 8 columns, 500 UTF-16 code units per cell and 4000 in total. This can expose private data. Check `document.truncated` or `document.reason`. The ordinary tree is still available if the provider is unavailable.
- `wait` compares the original name and automation ID. Results may truncate `name` and `automationId`. When `identityTruncated=true`, the displayed prefix cannot identify the control and the action list is empty. Use `matchesOnly=true` to keep matching controls and their ancestors.
- `scroll_find` needs a `window`, a recent `container` reference offering `scroll` and at least one search condition. It scrolls down by default and checks each page, with one read-only recheck at a boundary or when progress stops. Set `maxSteps` from 1 to 24, default 10. Check `matched`, `reason`, `steps` and `rechecks`. A limit, timeout or boundary leaves the item's existence uncertain.

### Act on controls and forms

- Choose an `element` action from the latest observation. Each attempted action consumes its snapshot. The agent checks the connection, pause state, reference lifetime and window ownership again before sending the action. A pause cannot undo a submitted action. For `set_value` pass `value`, for `set_range` pass an in-range `number` and for `scroll` pass `direction` with an optional `small` or `large` amount. Verify the resulting state.
- `batch` accepts 1 to 8 ordinary form steps in one `window`. Use a unique `automationId` or `name` with an optional `role`. Pass a single-line `value` up to 500 characters for `set_value` or `check_value`, a boolean `checked` for `set_checked` or `check_checked`, or use `select`, `expand` or `collapse`. Password controls are filtered. The caller decides which actions to authorize. Timeouts range from 500 to 20000 ms. All controls must be verifiable before the first step. The agent locates and checks them again at each step. It skips writes for satisfied conditions and stops on ambiguity, popups, timeout or failed verification. Completed steps remain in effect. Check `complete`, `abortedAt`, `verified`, `unknown` and `results`.

### Images and input

- `screenshot` and `wait_stable` accept an optional four-field rectangle. Masking checks run before and after capture and cover controls embedded from other jobs. Rapid changes and transparency can affect masking. Use `zoom` from 1 to 4 and `labels=true` to mark up to 60 actionable controls. The zoomed image is limited to 16777216 pixels. In `inspect` these options require `includeScreenshot=true`. To click by number, pass `observation` and `label` without coordinates or `space`. For image pixels pass `space="image"` with `observation`. The agent applies the crop origin and zoom. Default `space="area"` uses the top left of the whole area. Supply the observation ID for cropped or zoomed views, image coordinates and labels. Observe again after a move, popup, occlusion or expiry.
- `wait_stable` compares three masked frames, ignoring the pointer, zoom and labels. Set `waitForChange=true` to wait for a change first. To catch a change that may already have occurred, pass the pre-action screenshot's `observation`. This reuses its region and waits for change by default. Any explicit rectangle must match. Capture failure returns `stable=null`. Always verify the business result separately.
- `click`, `mouse_move` and `scroll` default to `input="auto"`. They can use messages in supported Chromium client areas. Standard buttons can also receive message clicks. Use `message` for message delivery only. Clicks in this mode must be unmodified single left clicks. `real` uses the mouse. Message timeouts never trigger follow-up clicks. Use 2 to 32 points for `drag` and 1 to 30 notches for `scroll`. Optional `waitStable=true` checks the image after releasing input. Mouse modifiers are Ctrl, Alt and Shift.
- Verify focus before `key` or `type`. Separate chords with spaces and name modifiers explicitly, as in `ctrl+s shift+1`. Use `type` to enter literal punctuation. Modifiers count toward the key limit. `type` accepts up to 2048 Unicode scalars. Set `intervalMs` to 0–500 ms between grapheme clusters, default 8. Shorten the text if time is insufficient. A focus change, input method change, composition or candidate list can stop typing. `submitted` counts characters submitted to Windows. When `deliveryVerified=false`, verify the application content.
- `clipboard_read` and `clipboard_write` handle text. Write an empty string to clear it. Inactive tasks use a private in-memory copy until activation. Switching preserves supported text, HTML, RTF, file lists and bitmaps within size limits. If another app takes the clipboard, verify the original content and copy again before pasting.

### Check delivery and recover

- `capabilities` reports size, input readiness, process count and recent action summaries. `probeCapture=true` tests masked capture without returning pixels. `operations` holds up to eight receipts. Match `operationId` to `delivery`. The four states are `not_submitted`, `pending` (submitted, awaiting verification), `unknown` and `verified`. After a lost batch response check `lastBatch` and inspect the app before deciding what remains. Never replay the batch blindly. The summary omits titles, arguments and screenshots. Password controls are filtered. Screenshots, ordinary fields, command lines and the clipboard may still contain private data.
