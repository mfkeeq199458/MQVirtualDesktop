using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>管道连接的任务归属、管理命令和执行准入。任务键由代理分配。</summary>
sealed class Router(int parentSession, Func<bool> connected) : IDisposable
{
    // Gate 保护任务表和任务状态。执行客户端的桌面命令前释放锁。
    static readonly Lock Gate = new();
    static readonly Dictionary<string, Seat> Seats = [];
    // 仅本轮代理内有效。准备完成时可能尚无 Seat，迟到的 launch 也不能复用已释放的使用权。
    static readonly HashSet<(string Owner, Guid Usage)> FinishedUses = [];
    enum Recovery { Ready, List, Inspect, Launch }
    sealed class SharedPreview(string format, int version, int connection)
    {
        public readonly TaskCompletionSource<(long Number, int X, int Y, long Milliseconds)?> Ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        int followers;
        public bool Join(string? requested, int current, int generation)
        {
            if (requested != format || current != version || connection != generation || followers >= 3 || Ready.Task.IsCompleted)
                return false;
            followers++;
            return true;
        }
    }

    // 只在准入和退出时持锁。等待读图结束期间，其他任务和隐私撤销仍可执行。
    internal sealed class PreviewGate
    {
        readonly Lock sync = new();
        int readers, waiting;
        TaskCompletionSource? idle;
        public bool Active { get { lock (sync) return readers != 0; } }

        public bool TryEnter()
        {
            lock (sync)
            {
                if (waiting != 0) return false;
                readers++;
                return true;
            }
        }

        public void Leave()
        {
            lock (sync)
            {
                if (--readers != 0) return;
                idle?.TrySetResult();
                idle = null;
            }
        }

        public T Prioritize<T>(Func<T> command, int timeout = 3500)
        {
            Task? pending;
            lock (sync)
            {
                waiting++;
                pending = readers == 0 ? null : (idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            try
            {
                if (pending != null && !pending.Wait(timeout)) throw new TimeoutException(L.Get("Busy"));
                return command();
            }
            finally { lock (sync) waiting--; }
        }
    }

    sealed class Seat
    {
        public readonly Layer Area = Layers.Allocate();
        public string Key => Area.Key;
        public readonly Inspector Inspector = new();
        public readonly HashSet<int> Processes = [];
        public string? Owner, LastApp, Agent;
        public Guid? Usage { get; init; }
        public readonly NormalClose ClosePlan = new();
        public bool Finishing;
        public Router? Channel;
        public int Generation;
        public readonly Assistance Help = new();
        public Router? Operator;
        public LockPause? LockPause;
        public WindowTarget? LastInspected;
        public bool FinishOnly;
        public volatile bool Paused;
        public volatile int Version;
        public volatile bool Detached;
        public bool Busy, AllowPassivePreview;
        public readonly PreviewGate Previews = new();
        public bool Preview => Previews.Active;
        public Task<string?>? Ending;
        public bool Cleaning => Finishing || Ending is { IsCompleted: false };
        public string? CleanupError => Ending is { IsCompletedSuccessfully: true } ? Ending.Result : null;
        public SharedPreview? Sharing;
        public Recovery Required;
        public string? RecoveryReason;
        public string? Next => Paused ? null : Required switch
        {
            Recovery.List => "list_windows", Recovery.Inspect => "inspect", Recovery.Launch => "launch", _ => null
        };
        public readonly Queue<JsonObject> Recent = new();

        // 调用方持有 Gate。只记录操作名与结果，不保留参数、窗口标题、输入文本或截图。
        public void Record(string op, long start, JsonObject? result, bool manual = false)
        {
            if (Recent.Count == 8) Recent.Dequeue();
            Recent.Enqueue(new JsonObject
            {
                ["operation"] = op, ["manual"] = manual, ["completed"] = result != null,
                ["elapsedMs"] = Environment.TickCount64 - start, ["route"] = (string?)result?["route"]
            });
        }

        public void Invalidate(string? reason)
        {
            Version++;
            RecoveryReason = reason;
            Required = Recovery.List;
            Area.ResetReaders();
            Area.Frames.Clear();
            Area.Observations.Clear();
            if (!Busy || reason != null) Inspector.Clear();
        }

        public JsonObject? Pause(bool revokeControl = false)
        {
            LockPause = null;
            Paused = true;
            var action = Area.Actions.Interrupt();
            Invalidate(null);
            if (revokeControl && Operator is { } prior)
            {
                Layers.UnlockDesktop(Key);
                prior.controlled = null;
                Help.Release();
                Operator = null;
            }
            return action;
        }
    }

    static readonly SemaphoreSlim LaunchGate = new(1);
    static bool draining;
    Seat? seat, controlled;
    CloseReview? closeReview;
    int requestGeneration, controlVersion;
    Action? validateReply;
    internal void CheckReply() => validateReply?.Invoke();

    // 可从读取、输入和预览线程触发。先撤销旧许可，再收回图片、剪贴板与普通控制管道。
    internal static void Protect(Layer layer)
    {
        lock (Gate)
        {
            if (layer.Shielded || !Seats.TryGetValue(layer.Key, out var target) || target.Area != layer) return;
            layer.Shielded = true;
            target.Pause(revokeControl: true);
            LayerClipboard.Shield(layer);
        }
    }

    // 断线后仍有可能完成一次已批准的关闭，或回收从未启动成功的空作业。
    // 只有所有在途请求已退出，任务表与作业表完全一致时，才能固定恢复名单。空字符串代表已核实的空表。
    internal static string? FrozenKeys()
    {
        lock (Gate)
        {
            if (Seats.Values.Any(s => s.Cleaning || s.Busy || s.Preview || s.Operator != null || !s.Paused)) return null;
            var jobs = Layers.List();
            if (jobs.Count != Seats.Count || jobs.Any(k => !Seats.ContainsKey((string)k!))) return null;
            return string.Join(",", Seats.Keys.Order(StringComparer.Ordinal));
        }
    }

    // In rotation mode taking over one task locks desktop switching for every task.
    // Caller holds Gate. Report the same protection to both cleanup and the heartbeat.
    static bool ControlBlocksClose(Seat target) => target.Operator != null || Layers.DesktopControl ||
        Layers.Rotation && Seats.Values.Any(s => s.Operator != null);

    // Host-only heartbeat: no titles, process IDs, owner names or task content. Retry on transitions,
    // not on every tick (a waiting save prompt must never receive a second close).
    internal static JsonObject CleanupState()
    {
        var result = new JsonObject();
        lock (Gate)
        {
            foreach (var s in Seats.Values)
            {
                if (s.Usage is not Guid id) continue;
                string phase = !s.Detached ? "attached" : s.Busy || s.Ending != null ? "busy" :
                    s.Paused || ControlBlocksClose(s) || s.Area.Shielded || s.Help.ActiveId != null ? "protected" : "ready";
                if (phase == "attached" && !s.FinishOnly && s.Channel != null && s.Area.ProcessCreated && !s.Paused && !s.Cleaning &&
                    !ControlBlocksClose(s) && !s.Area.Shielded && s.Help.ActiveId == null && s.Generation == SessionLink.Connection)
                {
                    try { if (s.Area.ActiveProcesses > 0) phase = "running"; }
                    catch { phase = "unknown"; }
                }
                if (phase == "ready" || phase == "protected" && s.Paused && !ControlBlocksClose(s) &&
                    !s.Area.Shielded && s.Help.ActiveId == null)
                {
                    try { if (s.Area.ActiveProcesses == 0) phase = "empty"; }
                    catch { phase = "unknown"; }
                }
                result[id.ToString("N")] = phase;
            }
        }
        return result;
    }

    internal static JsonArray OpenRequests()
    {
        var result = new JsonArray();
        lock (Gate)
        {
            foreach (var seat in Seats.Values)
            {
                if (seat.Help.ActiveId is not string id || seat.Help.State is not ("pending" or "taking")) continue;
                result.Add(new JsonObject { ["key"] = seat.Key, ["id"] = id, ["slot"] = seat.Area.Slot + 1,
                    ["taking"] = seat.Operator != null });
            }
        }
        return result;
    }

    internal static void RestoreLocked(JsonObject uses, int previous, Action confirmOpen)
    {
        lock (Gate)
        {
            var verified = new List<(Seat Seat, string Mode)>();
            foreach (var s in Seats.Values)
            {
                var pause = s.LockPause;
                if (pause == null) continue;
                if (s.Area.Actions.NeedsReview) continue;
                var mode = (string?)uses[pause.Usage.ToString("N")];
                if (!pause.Matches(s.Usage, s.Version, mode, s.Detached, s.Channel != null) || s.Generation != previous ||
                    !s.Paused || s.Busy || s.Cleaning || s.Area.Shielded || s.Help.ActiveId != null ||
                    ControlBlocksClose(s)) continue;
                try
                {
                    var snapshot = CloseReview.Capture(s.Area);
                    if (snapshot.Processes.Length > 0)
                    {
                        bool inactive = VirtualWorkspace.InactiveForReview(s.Area);
                        if (s.LastInspected is { } target) WindowAccess.ReviewLocked(target, s.Area, inactive);
                    }
                    if (mode == "resume" && snapshot.Processes.Length == 0 ||
                        !snapshot.Matches(CloseReview.Capture(s.Area))) continue;
                }
                catch { continue; }
                verified.Add((s, mode!));
            }
            // 完成全部耗时核验后再确认登录与时限。失败时没有任何任务提前解除暂停。
            confirmOpen();
            foreach (var s in Seats.Values.Where(s => s.LockPause != null))
            {
                s.LockPause = null;
                s.RecoveryReason = s.Area.Actions.NeedsReview ? "result_unknown" : "review_required";
            }
            foreach (var (s, mode) in verified)
            {
                s.Generation = previous + 1;
                s.FinishOnly = mode == "finish";
                // 冻结时已清空观察缓存。此处只发布新代次，避免部分解除暂停后再次调用外部资源。
                s.Version++;
                s.Required = Recovery.List;
                s.RecoveryReason = s.FinishOnly ? "finish_pending" : s.Detached ? "detached" : "unlocked";
                s.Paused = false;
            }
        }
    }

    internal static JsonObject PauseAll(bool forLock = false)
    {
        lock (Gate)
        {
            var operations = new JsonArray();
            bool manual = Layers.DesktopControl || Layers.Rotation && Seats.Values.Any(s => s.Operator != null);
            foreach (var s in Seats.Values)
            {
                bool candidate = forLock && s.Usage != null && s.Generation == SessionLink.Connection && s.Area.ProcessCreated;
                bool paused = s.Paused, protectedTask = s.Cleaning || s.FinishOnly || s.Area.Shielded ||
                    manual || s.Operator != null || s.Help.ActiveId != null;
                var action = s.Pause(revokeControl: true);
                if (candidate && !paused)
                {
                    var delivery = (string?)action?["delivery"];
                    var recent = s.Area.Actions.Last;
                    if (s.Area.Actions.NeedsReview || s.Busy && (string?)recent?["delivery"] == "pending")
                        delivery = "unknown";
                    if (LockPause.Eligible(paused, protectedTask, s.Detached != (s.Channel == null), delivery))
                    {
                        s.LockPause = new(s.Usage!.Value, s.Version, CleanupOnly: s.Detached);
                        s.RecoveryReason = "locked";
                    }
                    else s.RecoveryReason = delivery is "unknown" or "pending" ? "result_unknown" : "review_required";
                }
                if (action == null) continue;
                action["slot"] = s.Area.Slot + 1;
                operations.Add(action);
            }
            return new() { ["paused"] = Seats.Count, ["inFlight"] = Seats.Values.Count(s => s.Busy),
                ["operations"] = operations };
        }
    }

    // 在排队中和真正提交前检查。这里也会在输入队列锁内执行，不能反向取得任务表锁。
    Action InputGuard(Seat target, bool manual = false)
    {
        long deadline = Environment.TickCount64 + 40000;
        int connection = requestGeneration, version = target.Version;
        return () =>
        {
            SessionLink.Require(connection);
            if (target.Paused != manual || version != target.Version || manual && target.Operator != this)
                throw new InvalidOperationException(L.Get("TaskStopped"));
            if (!connected()) throw new IOException(L.Get("Disconnected"));
            if (Environment.TickCount64 >= deadline) throw new TimeoutException(L.Get("LayerTimeout"));
        };
    }

    public JsonObject Route(JsonObject q, bool admin, int connection)
    {
        validateReply = null;
        requestGeneration = connection;
        string op = (string)q["op"]!;
        if (op == "ping") return Status(admin);
        SessionLink.Require(requestGeneration);
        if (SessionLink.CleanupOnly && op is not ("logoff" or "review_signout")) throw new InvalidOperationException(L.Get("OnlySignOut"));
        if (op is "finish_owned" or "finish_reviewed")
        {
            if (!admin) throw new InvalidOperationException(L.Get("AgentInvalid"));
            return Finish(q, op == "finish_reviewed");
        }
        if (op == "finish_task") throw new InvalidOperationException(L.Get("UnknownTool"));
        if (op == "force_end_task" && (admin || Common.Testing && (bool?)q["test"] == true && q["owner"] == null && q["key"] != null))
            return ManageTermination((string)q["key"]!, null, (int?)q["version"]);
        if (!admin && op is "list_tasks" or "force_end_task")
        {
            q.Remove("agent");
            if (ToolCatalog.Validate(op, q, routed: true) is string error) throw new ArgumentException(error);
            if (Common.Testing != ((bool?)q["test"] == true) || (string?)q["owner"] is not { Length: > 0 } caller)
                throw new InvalidOperationException(L.Get("ModeMismatch"));
            return ManageTermination((string?)q["taskId"], caller);
        }
        if (op == "allowed_app")
        {
            if (!admin) throw new InvalidOperationException(L.Get("AgentInvalid"));
            return AllowedApps.Start(q, requestGeneration);
        }
        if (op == "idle_desktop")
        {
            if (!admin) throw new InvalidOperationException(L.Get("AgentInvalid"));
            void CheckIdle()
            {
                SessionLink.Require(requestGeneration);
                lock (Gate)
                    if (Seats.Count != 0 || Layers.Resizing || VirtualWorkspace.PendingCount != 0)
                        throw new InvalidOperationException(L.Get("LayoutBusy"));
            }
            CheckIdle();
            using var frame = Layers.CaptureIdleDesktop();
            validateReply = CheckIdle;
            return new() { ["jpeg"] = ScreenCapture.EncodeDesktop(frame) };
        }
        bool testControl = Common.Testing && (bool?)q["test"] == true &&
            op is "logoff" or "review_signout" or "review_desktops" or "test_shutdown" or "layout" or "pause_all" or "pause" or "shield" or "resume" or "reject" or "preview" or "review_close" or "close" or "takeover" or "manual_input";
        if ((admin || testControl) && op == "manual_input") return ManualInput(q);
        if (admin || testControl)
        {
            if (op is "review_close" or "close" or "takeover" or "resume" or "reject")
            {
                Seat target;
                lock (Gate) target = Seats[(string)q["key"]!];
                return target.Previews.Prioritize(() =>
                {
                    if (!connected()) throw new IOException(L.Get("Disconnected"));
                    return Manage(op, q);
                });
            }
            return Manage(op, q);
        }
        // 同一 stdio 可承载多个对话。只选取已绑定本管道且属于本次请求的任务。
        lock (Gate)
        {
            if ((string?)q["owner"] is string owner && IsGeneric(owner))
                seat = Seats.Values.FirstOrDefault(s => s.Channel == this && s.Owner == owner);
            else if (op is "launch" or "fixture" or "list_windows" && seat != null && !Seats.ContainsKey(seat.Key))
                seat = null;
        }
        if (op == "release" && Common.Testing && seat != null)
            return seat.Previews.Prioritize(() => Dispatch(op, q));
        if (!Common.State.Adaptive || op is not ("launch" or "fixture") || seat != null) return Dispatch(op, q);
        if (!LaunchGate.Wait(18000)) throw new TimeoutException(L.Get("ScaleBusy"));
        try { return Dispatch(op, q); }
        finally { LaunchGate.Release(); }
    }

    static bool IsGeneric(string owner) => owner.StartsWith("pipe:", StringComparison.Ordinal) ||
        owner.StartsWith("session:", StringComparison.Ordinal);

    // 断线撤销接管与窗口引用，保留任务和用户显式设置的暂停状态。
    public void Dispose()
    {
        lock (Gate)
        {
            if (controlled != null && controlled.Operator == this)
            {
                Layers.UnlockDesktop(controlled.Key);
                controlled.Area.Frames.Clear();
                controlled.Area.Observations.Clear();
                controlled.Help.Release();
                controlled.Operator = null;
            }
            foreach (var bound in Seats.Values.Where(s => s.Channel == this))
            {
                bound.Channel = null;
                bound.Detached = true;
                // 完成回执后客户端可能正常退出。仅保留已登记完成的复核机会，禁止自动恢复输入。
                if (bound.LockPause is { } paused && paused.Version == bound.Version)
                    bound.LockPause = paused with { Version = bound.Version + 1, CleanupOnly = true };
                bound.Version++;
                bound.Area.ResetReaders();
                bound.Area.Frames.Clear();
                bound.Area.Observations.Clear();
                bound.Inspector.Clear();
            }
        }
    }

    static JsonObject Status(bool manager)
    {
        var owners = Containment.WindowOwners();
        lock (Gate)
        {
            var layout = Layers.Layout();
            var vs = layout.Screen;
            using var self = Process.GetCurrentProcess();
            var r = new JsonObject
            {
                ["session"] = self.SessionId, ["width"] = vs.Width, ["height"] = vs.Height,
                ["capacity"] = layout.Capacity, ["exclusive"] = layout.Exclusive, ["layers"] = Layers.List(),
                ["parallelCapacity"] = layout.Parallel,
                // 等待在途操作完成时也已拒绝新预览，通知只读窗口先停采。
                ["scaling"] = draining || Layers.Scaling,
                ["desktopControl"] = Layers.DesktopControl,
                ["launchId"] = SessionLink.LaunchId, ["connection"] = SessionLink.Connection,
                ["cleanupOnly"] = SessionLink.CleanupOnly, ["available"] = SessionLink.Available, ["rotation"] = layout.Rotation, ["resizing"] = layout.Resizing,
                ["workWidth"] = layout.Work.Width, ["workHeight"] = layout.Work.Height, ["dpi"] = layout.Dpi,
                ["shutdown"] = SessionShutdown.State, ["activeKey"] = VirtualWorkspace.Active,
                ["clipboardConflict"] = LayerClipboard.CleanupConflict,
                ["pendingDesktops"] = VirtualWorkspace.PendingCount
            };
            if (Common.Testing)
            {
                var input = TestFixture.InputState();
                r["inputReleased"] = input.Released;
                r["ctrlDragging"] = input.CtrlDragging;
            }
            r["tasks"] = new JsonArray(Seats.Values.Select(s =>
            {
                var (hold, queue) = Layers.InputStatus(s.Key);
                var task = new JsonObject
                {
                    ["agent"] = manager ? s.Agent : null,
                    ["cleanupPending"] = s.Cleaning, ["cleanupError"] = s.CleanupError,
                    ["connectionOnly"] = s.Owner?.StartsWith("pipe:", StringComparison.Ordinal) == true,
                    ["key"] = s.Key, ["state"] = s.Detached ? L.Get("Detached") : s.Busy ? L.Get("Running") : s.Paused ? L.Get("Paused") : L.Get("Ready"),
                    ["request"] = manager && !s.Area.Shielded ? s.Help.Message : null, ["manual"] = s.Operator != null,
                    ["requestId"] = s.Help.ActiveId, ["requestState"] = s.Help.State,
                    ["private"] = s.Area.Shielded, ["version"] = s.Version,
                    ["detached"] = s.Detached, ["paused"] = s.Paused, ["busy"] = s.Busy,
                    ["slot"] = s.Area.Slot + 1, ["desktop"] = s.Area.DesktopId == Guid.Empty ? null : s.Area.DesktopId.ToString("N"),
                    ["switchFrameMs"] = s.Area.SwitchFrameMs, ["switchReadyMs"] = s.Area.SwitchReadyMs,
                    ["required"] = s.Next, ["recoveryReason"] = s.RecoveryReason,
                    ["pids"] = string.Join(", ", s.Processes),
                    ["windowPids"] = owners == null ? null : string.Join(", ", owners.GetValueOrDefault(s.Key) ?? []),
                    ["lastAction"] = s.Recent.LastOrDefault()?.DeepClone(),
                    ["operation"] = s.Area.Actions.Current,
                    ["receipt"] = manager ? s.Area.Actions.Receipt : null,
                    ["input"] = Layers.QueueDetails(s.Area),
                    ["holdMs"] = hold,
                    ["queue"] = queue
                };
                if (manager)
                {
                    task["app"] = s.LastApp;
                    task["recent"] = new JsonArray(s.Recent.Select(item => item.DeepClone()).ToArray());
                    task["operations"] = s.Area.Actions.Recent();
                }
                return (JsonNode)task;
            }).ToArray());
            return r;
        }
    }

    // 人工操作只接受持有接管管道的管理器，仍经过相同的输入队列和窗口校验。
    JsonObject ManualInput(JsonObject q)
    {
        var target = controlled ?? throw new InvalidOperationException(L.Get("Unavailable"));
        var input = q["input"]!.AsObject();
        if ((string?)input["op"] is not ("click" or "key" or "type" or "scroll" or "drag"))
            throw new InvalidOperationException(L.Get("Unavailable"));
        if ((string?)input["op"] is "click" or "scroll" or "drag" && (input["observation"] == null || input.ContainsKey("label")))
            throw FrameScene.Stale();
        if (ToolCatalog.Validate((string)input["op"]!, input, routed: true) is string error) throw new ArgumentException(error);
        Action guard;
        lock (Gate)
        {
            SessionLink.Require(requestGeneration);
            if (target.Operator != this || target.Busy || !target.Paused || (string?)q["key"] != target.Key ||
                (int?)q["version"] != controlVersion || target.Version != controlVersion)
                throw new InvalidOperationException(L.Get("Unavailable"));
            // 在同一把锁内固定本次授权。释放锁后对话掉线，也不能取得变更后的新版本。
            guard = InputGuard(target, manual: true);
            target.Busy = true;
        }
        var started = Environment.TickCount64;
        JsonObject? result = null;
        try
        {
            var layer = target.Area;
            if (!Containment.WithinBounds(layer)) throw new InvalidOperationException(L.Get("OutsideArea"));
            if ((string?)input["op"] == "click") input["input"] = "real";
            result = layer.Actions.Track((string)input["op"]!, () =>
                DesktopCommands.Handle(layer, input, guard, manual: true));
            return result;
        }
        finally
        {
            lock (Gate)
            {
                target.Busy = false;
                target.Record((string)input["op"]!, started, result, manual: true);
            }
        }
    }

    JsonObject Manage(string op, JsonObject q)
    {
        if (op == "pause_all") return PauseAll();
        if (op is "logoff" or "review_signout" or "review_desktops" || Common.Testing && op == "test_shutdown")
        {
            var trial = op == "test_shutdown" ? new ShutdownTrial((string?)q["stage"]) : null;
            lock (Gate)
            {
                SessionLink.Require(requestGeneration);
                if (Seats.Count != 0) throw new InvalidOperationException(L.Get("TasksRemain"));
                Layers.BeginEnd();
            }
            if (op is "review_desktops" or "review_signout")
            {
                try
                {
                    if (op == "review_signout") return SessionShutdown.Review(q, parentSession, requestGeneration);
                    VirtualWorkspace.Recheck(requestGeneration);
                    SessionLink.Require(requestGeneration);
                    return new() { ["pendingDesktops"] = VirtualWorkspace.PendingCount };
                }
                finally { Layers.CancelEnd(); }
            }
            return SessionShutdown.Request(q, parentSession, requestGeneration, trial);
        }
        Seat target;
        int version;
        SharedPreview? group = null;
        bool joined = false, passive = false;
        lock (Gate)
        {
            SessionLink.Require(requestGeneration);
            if ((draining || Layers.Resizing) && op is not ("pause" or "shield"))
                throw new InvalidOperationException(L.Get("ScaleBusy"));
            if (op == "layout")
            {
                Layers.SetLayout((bool?)q["exclusive"] == true, (bool?)q["rotation"] == true);
                return new();
            }
            target = Seats[(string)q["key"]!];
            if (target.Ending != null) throw new InvalidOperationException(L.Get("TaskStopped"));
            version = target.Version;
            if ((op is "resume" or "reject" or "takeover" || q.ContainsKey("version")) && (int?)q["version"] != version ||
                op == "preview" && controlled == target && version != controlVersion)
                throw new InvalidOperationException(L.Get("StaleApproval"));
            if (op == "shield") { Protect(target.Area); return new(); }
            if (op == "pause") { target.Pause(revokeControl: true); return new() { ["version"] = target.Version }; }
            if (op == "preview" && q["format"] != null)
            {
                string? format = (string?)q["format"];
                passive = format is "thumb" or "detail" && (bool?)q["activate"] != true && controlled == null &&
                    target.Operator == null && !target.Area.Shielded;
                // 公开只读帧由当前管道线程采集，不排入输入队列，也不切换桌面。
                if (target.Busy && !(passive && target.AllowPassivePreview)) return new() { ["kind"] = "busy" };
                if (target.Preview)
                {
                    if (!passive || target.Sharing is not { } current || !current.Join(format, version, requestGeneration))
                        return new() { ["kind"] = "busy" };
                    group = current;
                    joined = true;
                }
                else if (passive) group = new(format!, version, requestGeneration);
            }
            if (target.Busy && !passive || target.Preview && !joined || target.Operator != null && (target.Operator != this || op != "preview"))
                throw new InvalidOperationException(L.Get("Busy"));
            if (op is "takeover" or "resume" or "reject") target.Help.Require((string?)q["requestId"]);
            switch (op)
            {
                case "reject":
                    target.Help.Reject();
                    target.Pause();
                    return new() { ["paused"] = true, ["requestState"] = target.Help.State };
                case "takeover" when controlled == null:
                    if ((bool?)q["private"] == true) Protect(target.Area);
                    else if (target.Area.Shielded) throw new InvalidOperationException(L.Get("Shielded"));
                    Layers.LockDesktop(target.Key);
                    target.Pause();
                    controlled = target;
                    target.Help.Take();
                    target.Operator = this;
                    controlVersion = target.Version;
                    return new() { ["version"] = controlVersion };
                case "preview":
                    if (target.Area.Shielded && controlled != target) throw new InvalidOperationException(L.Get("Shielded"));
                    if (!target.Previews.TryEnter()) return new() { ["kind"] = "busy" };
                    target.Sharing = group;
                    break;
                case "resume" when target.Paused && !target.Detached:
                    if (target.Area.Shielded && (bool?)q["cleared"] != true)
                        throw new InvalidOperationException(L.Get("Shielded"));
                    target.Busy = true;
                    break;
                case "review_close":
                case "close" when (bool?)q["detachedOnly"] != true || target.Detached:
                    target.Busy = true;
                    break;
                default: throw new InvalidOperationException(L.Get("Unavailable"));
            }
        }
        // 截图、等待其他区域释放输入权时，其他连接仍可查询、暂停和操作自己的区域。
        try
        {
            if (op == "resume")
            {
                void CanReturn()
                {
                    SessionLink.Require(requestGeneration);
                    if (!connected() || version != target.Version || target.Operator != null || target.Detached)
                        throw new InvalidOperationException(L.Get("TaskStopped"));
                }
                Layers.Visit(target.Area, CanReturn, () =>
                {
                    SensitivePolicy.Check(target.Area, CanReturn, confirm: true);
                    if (target.Area.Shielded) Layers.ReturnClipboard(target.Area, CanReturn);
                    return true;
                }, user: true);
                lock (Gate)
                {
                    CanReturn();
                    target.Help.Require((string?)q["requestId"]);
                    target.Help.Handle();
                    target.Area.Frames.Clear();
                    target.Area.Observations.Clear();
                    target.Area.Shielded = false;
                    target.Paused = false;
                    target.Version++;
                    return new();
                }
            }
            if (op == "preview")
            {
                var layer = target.Area;
                bool fit = (bool?)q["fitWindows"] == true && controlled == null;
                if (Layers.Rotation && VirtualWorkspace.Active != layer.Key && controlled == null && (bool?)q["activate"] != true)
                    return new() { ["inactive"] = true, ["kind"] = "inactive" };
                bool privateView = layer.Shielded && controlled == target;
                int switches = VirtualWorkspace.Switches;
                bool passiveRotation = passive && Layers.Rotation;
                bool Switched() => passiveRotation && (VirtualWorkspace.Active != layer.Key || VirtualWorkspace.Switches != switches);
                void CheckPreview()
                {
                    SessionLink.Require(requestGeneration);
                    if (!connected() || target.Version != version || layer.Shielded != privateView ||
                        privateView && target.Operator != this) throw new InvalidOperationException(L.Get("TaskStopped"));
                }
                validateReply = CheckPreview;
                var format = (string?)q["format"];
                if (format != null && (controlled == target) != (format == "control"))
                    throw new InvalidOperationException(L.Get("Unavailable"));
                if (joined)
                {
                    var ready = group!.Ready.Task;
                    if (!ready.Wait(6000) || ready.Result is not { } info) return new() { ["kind"] = "busy" };
                    CheckPreview();
                    var copy = layer.Frames.Share(format!, info.Number, (string?)q["since"]);
                    if (copy == null) return new() { ["kind"] = "busy" };
                    copy["key"] = target.Key;
                    copy["version"] = version;
                    copy["x"] = info.X;
                    copy["y"] = info.Y;
                    copy["captureMs"] = info.Milliseconds;
                    copy["shared"] = true;
                    CheckPreview();
                    if (Switched()) return new() { ["kind"] = "inactive" };
                    return copy;
                }
                void VerifyDesktop()
                {
                    if (Switched()) throw new WorkspaceChangedException("preview_switched");
                    VirtualWorkspace.Require(layer);
                }
                JsonObject Capture() => format != null ?
                    ScreenCapture.Frame(layer, format, (string?)q["since"], privateView, CheckPreview, passiveRotation ? VerifyDesktop : null) :
                    fit ? ScreenCapture.Preview(layer) : ScreenCapture.Capture(layer, privateView: privateView, manual: controlled == target);
                JsonObject frame;
                try
                {
                    if (passiveRotation) VerifyDesktop();
                    frame = passive ? Capture() : Layers.Visit(layer, CheckPreview, () => layer.Run(Capture), user: true);
                }
                catch (Exception ex) when ((ex is InvalidOperationException or IOException) && Switched())
                {
                    CheckPreview();
                    return new() { ["kind"] = "inactive" };
                }
                catch (Exception ex) when (passive && (ex is TimeoutException or System.ComponentModel.Win32Exception ||
                    ex is InvalidOperationException && (ex.Message == L.Get("CaptureFailed") || ex.Message == L.Get("WindowChanged"))))
                {
                    // 仅采集暂不可用时允许保留旧帧。连接、版本、隐私、桌面身份异常仍按原路径拒绝。
                    CheckPreview();
                    if (passiveRotation) VerifyDesktop();
                    return new() { ["kind"] = "retry" };
                }
                if (Switched()) return new() { ["kind"] = "inactive" };
                frame["key"] = target.Key;
                frame["version"] = version;
                CheckPreview();
                group?.Ready.TrySetResult(((long)frame["capture"]!, (int)frame["x"]!, (int)frame["y"]!, (long)frame["captureMs"]!));
                return frame;
            }
            if (op == "review_close")
            {
                closeReview = new CloseReview(target.Area, version, target.Detached);
                SessionLink.Require(requestGeneration);
                return closeReview.Summary();
            }
            var approval = closeReview ?? throw new InvalidOperationException(L.Get("CloseChanged"));
            closeReview = null;
            void StillApproved()
            {
                SessionLink.Require(requestGeneration);
                if (!connected()) throw new IOException(L.Get("Disconnected"));
                approval.Validate(target.Area, (string?)q["ticket"], target.Version, target.Detached);
            }
            StillApproved();
            Close(target, StillApproved, approval.Recheck);
            return new() { ["pendingDesktops"] = VirtualWorkspace.PendingCount };
        }
        finally
        {
            lock (Gate)
            {
                if (op != "preview") target.Busy = false;
                else
                {
                    if (!joined)
                    {
                        group?.Ready.TrySetResult(null);
                        target.Sharing = null;
                    }
                    target.Previews.Leave();
                }
            }
        }
    }

    internal static Guid ParseUsage(JsonNode? token) =>
        token is JsonValue value && value.TryGetValue<string>(out var text) && text.Length == 32 &&
        Guid.TryParseExact(text, "N", out var id) && id != Guid.Empty ? id :
            throw new ArgumentException(L.Get("SessionRequired"));

    static JsonObject Outcome(string? reason = null) => new()
    {
        ["finished"] = reason == null, ["reason"] = reason ?? "finished"
    };

    JsonObject Finish(JsonObject q, bool reviewed)
    {
        string? key = reviewed ? (string?)q["key"] : null;
        int? revision = reviewed ? (int?)q["version"] : null;
        string? owner = reviewed ? null : (string?)q["owner"];
        Guid? usage = reviewed ? null : ParseUsage(q["usage"]);
        bool detached = !reviewed && q.ContainsKey("detached") && (bool)q["detached"]!;
        if (reviewed ? revision == null || !Guid.TryParseExact(key, "N", out _) : string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException(L.Get("SessionRequired"));

        Seat? target;
        lock (Gate)
        {
            SessionLink.Require(requestGeneration);
            target = reviewed ? Seats.GetValueOrDefault(key!) :
                Seats.Values.FirstOrDefault(s => s.Owner == owner && s.Usage == usage);
            if (target == null)
            {
                if (!reviewed) FinishedUses.Add((owner!, usage!.Value));
                return Outcome();
            }
            if (target.Busy || target.Ending != null) return Outcome("busy");
        }
        try
        {
            // 暂停新的被动预览，等待已经取图的线程离开；不持有任务表锁等待。
            return target.Previews.Prioritize(() => FinishSelected(target, revision, detached), 1200);
        }
        catch (TimeoutException) { return Outcome("busy"); }
    }

    JsonObject FinishSelected(Seat target, int? revision, bool detached)
    {
        int version;
        bool emptyOnly;
        var layer = target.Area;
        lock (Gate)
        {
            SessionLink.Require(requestGeneration);
            if (Seats.GetValueOrDefault(target.Key) != target) return Outcome();
            if (revision.HasValue && revision != target.Version) return Outcome("stale_review");
            if (detached && (!target.Detached || target.Channel != null)) return Outcome("still_connected");
            if (ControlBlocksClose(target)) return Outcome("manual_control");
            if (layer.Shielded) return Outcome("private");
            if (target.Help.ActiveId != null) return Outcome("user_confirmation_required");
            // 用户已手动关闭断线任务的全部窗口时，只回收空作业。不解除暂停，也不再投递关闭消息。
            emptyOnly = target.Paused;
            if (emptyOnly && (!detached || layer.ActiveProcesses != 0)) return Outcome("paused");
            if (target.Busy || target.Preview || target.Ending != null || draining || Layers.Resizing)
                return Outcome("busy");
            version = target.Version;
            target.Finishing = target.Busy = true;
        }

        int submitted = target.ClosePlan.Submitted;
        long deadline = Environment.TickCount64 + 10000;
        // 在 Layers 的队列锁中也会调用，不能反向取得 Gate。
        void Guard()
        {
            SessionLink.Require(requestGeneration);
            if (version != target.Version || target.Paused != emptyOnly || layer.Shielded || detached && !target.Detached || !connected())
                throw new InvalidOperationException(L.Get("TaskStopped"));
            if (Environment.TickCount64 >= deadline) throw new TimeoutException();
        }
        bool Commit(Func<bool> post)
        {
            if (!LocalSession.Unlocked(parentSession) || Layers.InputDesktopName() != "Default" || Layers.Captured()) return false;
            lock (Gate)
            {
                Guard();
                return post(); // 与暂停、隐私撤销、断线换版互斥，仅投递异步关闭。
            }
        }
        try
        {
            Guard();
            if (!LocalSession.Unlocked(parentSession) || Layers.InputDesktopName() != "Default") return Outcome("desktop_locked");
            if (layer.ActiveProcesses != 0)
            {
                if (emptyOnly) return Outcome("paused");
                string? reason = null;
                if (!Layers.Message(layer, Guard, () => (reason = target.ClosePlan.Request(layer, Guard, Commit)) == null))
                    return Outcome(reason ?? "window_changed");
                long until = Environment.TickCount64 + 1600;
                while (layer.ActiveProcesses != 0)
                {
                    Guard();
                    if (Environment.TickCount64 >= until) return Outcome("process_running");
                    Thread.Sleep(50);
                }
            }
            Guard();
            if (CloseReview.Capture(layer, checkForeign: true).Processes.Length != 0) return Outcome("process_running");
            Layers.ReleaseEmpty(layer, Guard);
            lock (Gate)
            {
                if (target.Usage is Guid usage) FinishedUses.Add((target.Owner!, usage));
                Remove(target);
            }
            // The seat is gone. Retiring any remaining workspaces is a desktop-wide exit check.
            return Outcome();
        }
        catch (TimeoutException) { return Outcome("busy"); }
        catch (Exception)
        {
            // A takeover can start between selection and entering the input queue.
            lock (Gate) if (ControlBlocksClose(target)) return Outcome("manual_control");
            return Outcome(layer.Shielded ? "private" : target.Paused ? "paused" : version != target.Version ?
                "stale_review" : layer.ActiveProcesses == 0 ? "cleanup_failed" : "window_changed");
        }
        finally
        {
            lock (Gate)
            {
                target.Finishing = target.Busy = false;
                if (Seats.ContainsKey(target.Key) && submitted != target.ClosePlan.Submitted && !target.Paused)
                    target.Invalidate(null);
            }
        }
    }

    // 有稳定标识的任务仍归原对话。无标识任务只在旧管道已经断开时允许跨连接清理。
    internal static bool CanEndTask(string caller, string? owner, bool detached, bool manual, bool shielded) =>
        !manual && !shielded && (owner == caller || detached && owner?.StartsWith("pipe:", StringComparison.Ordinal) == true);

    JsonObject ManageTermination(string? key, string? caller, int? approvedVersion = null)
    {
        bool Allowed(Seat s) => caller == null || CanEndTask(caller, s.Owner, s.Detached, s.Operator != null, s.Area.Shielded);
        Task<string?> ending;
        lock (Gate)
        {
            SessionLink.Require(requestGeneration);
            if (key == null && caller != null)
            {
                var tasks = new JsonArray();
                foreach (var s in Seats.Values.Where(s => s.Owner == caller || Allowed(s)))
                    tasks.Add(new JsonObject
                    {
                        ["taskId"] = s.Key, ["own"] = s.Owner == caller, ["canEnd"] = Allowed(s), ["slot"] = s.Area.Slot + 1, ["app"] = s.LastApp,
                        ["required"] = s.Next, ["recoveryReason"] = s.RecoveryReason,
                        ["receipt"] = s.Owner == caller ? s.Area.Actions.Receipt : null,
                        ["launchPids"] = new JsonArray(s.Processes.Select(pid => (JsonNode)pid).ToArray()),
                        ["detached"] = s.Detached, ["busy"] = s.Busy, ["paused"] = s.Paused,
                        ["cleanupPending"] = s.Cleaning, ["cleanupError"] = s.CleanupError
                    });
                return new() { ["tasks"] = tasks, ["clipboardConflict"] = LayerClipboard.CleanupConflict };
            }
            if (key == null || !Seats.TryGetValue(key, out var target) || !Allowed(target))
                throw new InvalidOperationException(L.Get("Unavailable"));
            if (target.Finishing) throw new InvalidOperationException(L.Get("Busy"));
            if (caller == null && approvedVersion != target.Version)
                throw new InvalidOperationException(L.Get("StaleApproval"));
            if (target.Ending == null || target.CleanupError != null)
            {
                // 锁内仅撤销许可，不能持有任务表锁等待作业、剪贴板或输入锁。
                target.Paused = true;
                target.Version++;
                // 与 Sending 同步撤销已通过 guard 的在途操作，再允许后台终止前景进程。
                target.Area.Actions.Interrupt();
                target.Help.End();
                bool manual = target.Operator != null;
                if (target.Operator is { } prior)
                {
                    prior.controlled = null;
                    target.Operator = null;
                }
                target.Ending = Task.Run(() => FinishTermination(target, manual));
            }
            ending = target.Ending;
        }
        // 先终止进程；旧操作退出前不可释放其引用的线程、截图缓存和 Job 句柄。
        if (Task.WhenAny(ending, Task.Delay(2000)).GetAwaiter().GetResult() == ending)
        {
            if (ending.GetAwaiter().GetResult() is string error) throw new InvalidOperationException(error);
            return new() { ["taskId"] = key, ["cleanupPending"] = false, ["clipboardConflict"] = LayerClipboard.CleanupConflict, ["pendingDesktops"] = VirtualWorkspace.PendingCount };
        }
        return new() { ["taskId"] = key, ["cleanupPending"] = true };
    }

    static async Task<string?> FinishTermination(Seat target, bool manual)
    {
        try
        {
            if (manual) Layers.UnlockDesktop(target.Key);
            Layers.TerminateNow(target.Area);
            target.Area.ResetReaders();
        }
        catch (Exception ex)
        {
            lock (Gate) return Seats.ContainsKey(target.Key) ? ex.Message : null;
        }
        long deadline = Environment.TickCount64 + 45000;
        while (true)
        {
            bool ready;
            lock (Gate)
            {
                if (!Seats.ContainsKey(target.Key)) return null;
                ready = !target.Busy && !target.Preview;
            }
            if (ready && !Layers.Resizing)
            {
                try
                {
                    // 再次终止作业，覆盖强制结束时尚在创建中的进程。排队时也检查期限。
                    Close(target, () =>
                    {
                        if (Environment.TickCount64 >= deadline) throw new TimeoutException(L.Get("LayerTimeout"));
                    });
                    return null;
                }
                catch (InvalidOperationException ex) when (ex.Message == L.Get("ScaleBusy") || ex.Message == L.Get("TakeoverLocked")) { }
                catch (Exception ex) { return ex.Message; }
            }
            if (Environment.TickCount64 >= deadline) return L.Get("LayerTimeout");
            await Task.Delay(100);
        }
    }

    static void Close(Seat s, Action? guard = null, Action? recheck = null)
    {
        Layers.Release(s.Area, guard, recheck);
        lock (Gate) Remove(s);
    }

    static void Remove(Seat s)
    {
        s.Version++;
        s.Help.End();
        Seats.Remove(s.Key);
    }

    static void RequireLiveUsage(string? owner, Guid? usage)
    {
        if (usage is Guid token && (owner == null || FinishedUses.Contains((owner, token))))
            throw new InvalidOperationException(L.Get("TaskStopped"));
    }

    void GrowIfNeeded(string? owner, Guid? usage)
    {
        if (!Common.State.Adaptive || seat != null || owner == null || !Layers.NeedsGrowth) return;
        long deadline = Environment.TickCount64 + 12000;
        Task<bool>? resize = null;
        try
        {
            while (true)
            {
                SessionLink.Require(requestGeneration);
                if (!connected() || Environment.TickCount64 >= deadline) throw new TimeoutException(L.Get("ScaleBusy"));
                lock (Gate)
                {
                    RequireLiveUsage(owner, usage);
                    if (Seats.Values.Any(s => s.Owner == owner || s.Owner == null) || !Layers.NeedsGrowth) return;
                    if (Seats.Values.Any(s => s.Operator != null)) throw new InvalidOperationException(L.Get("ControlBusy"));
                    draining = true;
                    if (!Seats.Values.Any(s => s.Busy || s.Preview || s.Cleaning))
                    {
                        resize = Layers.BeginAdaptive(false);
                        foreach (var s in Seats.Values)
                        {
                            s.Version++;
                            s.Inspector.Clear();
                            s.Required = Recovery.List;
                        }
                        break;
                    }
                }
                Thread.Sleep(40);
            }
        }
        finally { lock (Gate) draining = false; }
        if (!resize.Wait(11000) || !resize.Result) throw new InvalidOperationException(L.Get("ScaleFailed"));
        if (!connected()) throw new IOException(L.Get("Disconnected"));
    }

    JsonObject Dispatch(string op, JsonObject q)
    {
        q.Remove("agent", out var label);
        string? agent = (string?)label;
        bool binding = op is "launch" or "list_windows";
        Guid? usage = binding && q.Remove("usage", out var token) ? ParseUsage(token) : null;
        if (usage != null && string.IsNullOrWhiteSpace((string?)q["owner"]))
            throw new InvalidOperationException(L.Get("SessionRequired"));
        // 测试命令仅在隔离验收模式启用。其他操作与客户端共用唯一工具清单。
        if (op is not ("fixture" or "release") && !(Common.Testing && op == "test_wps_idle") &&
            ToolCatalog.Validate(op, q, routed: true) is string error)
            throw new ArgumentException(error);
        if (Common.Testing != ((bool?)q["test"] == true) || (op == "fixture" && !Common.Testing)
            || (op == "release" && !Common.Testing) || (op == "launch" && Common.Testing))
            throw new InvalidOperationException(L.Get("ModeMismatch"));
        if (op == "launch")
        {
            if ((string?)q["folder"] is string folder) FolderWindow.Local(folder);
            else
            {
                string exe = (string?)q["command"] ?? "";
                LaunchTarget.Validate(exe);
            }
        }
        var owner = (string?)q["owner"];
        if (op is "launch" or "fixture") GrowIfNeeded(owner, usage);
        bool initial = false;
        lock (Gate)
        {
            SessionLink.Require(requestGeneration);
            RequireLiveUsage(owner, usage);
            if (draining || Layers.Resizing) throw new InvalidOperationException(L.Get("ScaleBusy"));
            if (seat != null)
            {
                // 未升级的连接只能继续使用未登记代次的旧任务；不能通过省略 usage 降级。
                if (seat.Owner != owner || binding && seat.Usage != usage)
                    throw new InvalidOperationException(L.Get("SessionRequired"));
                if (seat.Finishing || seat.FinishOnly) throw new InvalidOperationException(L.Get("Busy"));
                if (seat.Generation != requestGeneration)
                {
                    if (op != "list_windows") throw new InvalidOperationException(L.Get("ObserveFirst"));
                    seat.Required = Recovery.List;
                    seat.Generation = requestGeneration;
                }
            }
            // 仅在旧管道结束后重绑。首次调用必须重新观察，保留用户显式暂停。
            if (seat == null && owner != null && Seats.Values.FirstOrDefault(s => s.Owner == owner) is Seat prior)
            {
                if (binding && prior.Usage != usage) throw new InvalidOperationException(L.Get("SessionRequired"));
                if (prior.FinishOnly || prior.Ending != null || !prior.Detached || prior.Busy) throw new InvalidOperationException(L.Get("AlreadyBound"));
                if (op != "list_windows") throw new InvalidOperationException(L.Get("ObserveFirst"));
                seat = prior;
                prior.Channel = this;
                prior.Generation = requestGeneration;
                prior.Detached = false;
                // 重连后可继续自动操作，断线期间的确认须失效。暂停中的任务在恢复时换版，保留人工接管许可。
                if (!prior.Paused) prior.Version++;
                prior.Required = Recovery.List;
            }
            if (seat == null)
            {
                if (op is not ("launch" or "fixture")) throw new InvalidOperationException(L.Get("LaunchFirst"));
                if (Seats.Count >= Layers.Capacity || Seats.Count > 0 &&
                    (owner == null || Seats.Values.Any(s => s.Owner == null))) throw new InvalidOperationException(L.Get("Occupied"));
                var created = new Seat
                {
                    Owner = owner, Usage = usage, Channel = this, Generation = requestGeneration,
                    Agent = agent
                };
                initial = true;
                Seats.Add(created.Key, created);
                seat = created;
            }
            if (Common.Testing && op == "release" && !Seats.ContainsKey(seat.Key)) return new();
            if (seat.Ending != null) throw new InvalidOperationException(L.Get("TaskStopped"));
            if (Seats.ContainsKey(seat.Key) && seat.Paused && op == "capabilities")
                return new() { ["paused"] = true, ["private"] = seat.Area.Shielded,
                    ["requestState"] = seat.Help.State, ["requestId"] = seat.Help.ActiveId,
                    ["recoveryReason"] = seat.RecoveryReason,
                    ["operations"] = seat.Area.Actions.Recent(), ["lastBatch"] = seat.Area.Actions.LastBatch, ["required"] = null };
            if (!Seats.ContainsKey(seat.Key) || seat.Paused && op != "release") throw new InvalidOperationException(L.Get("TaskStopped"));
            if (seat.Busy || op == "release" && (seat.Preview || seat.Operator != null)) throw new InvalidOperationException(L.Get("Busy"));
            if (op == "ask_user")
            {
                var id = seat.Help.Ask(((string)q["message"]!).Trim(), (int?)q["timeout"] ?? 900000);
                seat.Pause();
                var receipt = new JsonObject { ["paused"] = true, ["requestId"] = id,
                    ["requestState"] = seat.Help.State, ["notice"] = L.Get("Requested") };
                seat.Record(op, Environment.TickCount64, receipt);
                return receipt;
            }
            if (op is not ("list_windows" or "release" or "capabilities"))
            {
                if (seat.Required == Recovery.List) throw new InvalidOperationException(L.Get("ObserveFirst"));
                if (seat.Required == Recovery.Launch && op is not ("launch" or "fixture"))
                    throw new InvalidOperationException(L.Get("LaunchFirst"));
                if (seat.Required == Recovery.Inspect && op is not ("inspect" or "wait" or "wait_window" or "screenshot" or "wait_stable"))
                    throw new InvalidOperationException(L.Get("InspectFirst"));
            }
            // 追加启动会扩大强制结束的范围。在发放本次输入许可前使旧确认失效。
            if (!initial && op is ("launch" or "fixture")) seat.Version++;
            // 首次启动失败可能直接回收区域，释放期间也不能让新截图进入。
            seat.AllowPassivePreview = !initial && op is not ("release" or "launch" or "fixture");
            seat.Busy = true;
        }
        var s = seat;
        var started = Environment.TickCount64;
        JsonObject? answer = null;
        try
        {
            if (op == "release")
            {
                Close(s);
                seat = null;
                return new();
            }
            var guard = InputGuard(s);
            validateReply = guard;
            var result = op is "launch" or "fixture" or "window" or "element" or "clipboard_write" or "click" or "mouse_move"
                or "scroll" or "drag" or "key" or "type"
                ? s.Area.Actions.Track(op == "fixture" ? "launch" : op, () => Execute(s, op, q, guard))
                : Execute(s, op, q, guard);
            guard();
            return answer = result;
        }
        // 仅回收从未创建进程的新任务。启动后失联或观察超时都可能已有用户数据。
        catch when (initial && !s.Area.ProcessCreated)
        {
            // 强制结束已接管回收时，仅撤销绑定；避免两个释放流程竞争同一 Job。
            bool ending;
            lock (Gate) ending = s.Ending != null;
            if (!ending) Close(s);
            seat = null;
            throw;
        }
        catch (Exception ex) when (ex is AreaConflictException or WorkspaceChangedException)
        {
            // 系统校验失败只撤销旧引用。人工暂停、隐私保护和断线冻结始终优先。
            lock (Gate)
            {
                if (!s.Paused)
                {
                    s.Invalidate(ex is WorkspaceChangedException changed ? changed.Reason : "area_bounds");
                    ex.Data["observe"] = true;
                }
            }
            throw;
        }
        finally
        {
            lock (Gate)
            {
                s.AllowPassivePreview = false;
                s.Busy = false;
                if (op is not ("release" or "capabilities"))
                    s.Record(op == "fixture" ? "launch" : op, started, answer);
                if (s.Paused) s.Inspector.Clear();
                else if (answer == null && op is "inspect" or "screenshot" or "list_windows" or "wait" or "wait_window" or "scroll_find")
                {
                    // 失败时可能已登记了调用方从未收到的坐标。禁止下一次隐式坐标操作借用该画面。
                    s.Area.Observations.Clear();
                    if (op == "inspect") s.Inspector.DiscardObservation();
                }
            }
        }
    }

    // 任务已绑定且标记为忙。耗时操作不能持有任务表锁。
    static JsonObject Execute(Seat s, string op, JsonObject q, Action guard)
    {
        guard();
        var layer = s.Area;
        string? sampleHash = null;
        if (op != "capabilities" && !Containment.WithinBounds(layer)) throw new AreaConflictException();
        switch (op)
        {
            case "test_wps_idle" when Common.Testing:
                var home = s.Inspector.References.Window((string)q["window"]!);
                void CheckHome()
                {
                    guard();
                    if (home.Key != layer.Key || s.Inspector.References.Expired) throw new InvalidOperationException(L.Get("Relist"));
                    WindowAccess.Verify(home, inAgent: true);
                }
                return Layers.Visit(layer, guard, () =>
                {
                    CheckHome();
                    using var limit = new CancellationTokenSource(2500);
                    return layer.Reader.Read(home, new() { ["_testWpsIdle"] = true }, CheckHome, limit.Token);
                });
            case "capabilities":
                var (hold, queue) = Layers.InputStatus(layer.Key);
                var ready = Layers.InputDesktopName() == "Default";
                bool? captured = null;
                if ((bool?)q["probeCapture"] == true && s.Required == Recovery.Ready && Containment.WithinBounds(layer))
                {
                    try
                    {
                        using var frame = Layers.Visit(layer, guard, () => layer.Run(() => ScreenCapture.TileBitmap(layer, layer.Tile, out _)));
                        captured = frame.Size == layer.Tile.Size;
                    }
                    catch (Exception) { captured = false; }
                }
                lock (Gate)
                {
                    return new JsonObject
                    {
                        ["requestState"] = s.Help.State, ["requestId"] = s.Help.ActiveId,
                        ["paused"] = s.Paused, ["required"] = s.Next, ["recoveryReason"] = s.RecoveryReason,
                        ["slot"] = layer.Slot + 1, ["capacity"] = Layers.Capacity,
                        ["width"] = layer.Tile.Width, ["height"] = layer.Tile.Height,
                        ["activeProcesses"] = layer.ActiveProcesses, ["readerStarts"] = layer.Reader.Starts,
                        ["clipboardVersion"] = layer.ClipboardVersion, ["clipboardPending"] = layer.ClipboardDirty,
                        ["clipboardConflict"] = layer.ClipboardConflict,
                        ["queue"] = queue, ["holdMs"] = hold, ["input"] = Layers.QueueDetails(layer),
                        ["inputDesktopReady"] = ready, ["deliveryVerified"] = false,
                        ["captureAvailable"] = captured,
                        ["recent"] = new JsonArray(s.Recent.Select(entry => entry.DeepClone()).ToArray()),
                        ["operations"] = layer.Actions.Recent(), ["lastBatch"] = layer.Actions.LastBatch
                    };
                }
            case "wait_stable":
                var (region, baseline) = layer.Observations.Comparison(layer, q);
                return ScreenSettle.Wait(pending => Layers.Visit(layer, pending, () => layer.Run(() =>
                    ScreenCapture.TileBitmap(layer, region, out _, pointer: false, guard: pending))),
                    (int?)q["timeout"] ?? 1500, guard, baseline, (bool?)q["waitForChange"] ?? baseline != null);
            case "fixture":
                q["op"] = "launch";
                q.Remove("folder");
                if ((string?)q["sample"] is string sample && sample != "launcher")
                {
                    var app = TestApplications.Prepare(layer, sample);
                    if (sample == "folder")
                    {
                        q["folder"] = app.File;
                        break;
                    }
                    sampleHash = app.Hash;
                    q["command"] = app.File;
                    q["args"] = app.Args;
                    break;
                }
                q["command"] = Application.ExecutablePath;
                q["args"] = (string?)q["sample"] == "launcher" ? "fixture launcher" :
                    (bool?)q["second"] == true ? "fixture second" : Layers.Rotation ? "fixture rotation" : "fixture";
                break;
            case "screenshot": return Layers.Visit(layer, guard, () => Inspector.Screenshot(layer, q, guard));
            case "batch": return s.Inspector.Batch(layer, q, guard);
            case "wait_window": return s.Inspector.WaitWindow(layer, q, guard);
            case "list_windows":
                var list = Layers.Visit(layer, guard, () =>
                {
                    SensitivePolicy.Check(layer, guard, nativeOnly: true);
                    return s.Inspector.List(layer, q, guard);
                });
                bool empty = list["windows"]!.AsArray().Count == 0 && layer.ActiveProcesses == 0;
                lock (Gate)
                {
                    if (!s.Paused && s.Required != Recovery.Ready)
                    {
                        s.Required = empty ? Recovery.Launch : Recovery.Inspect;
                        list["required"] = empty ? "launch" : "inspect";
                        list["receipt"] = s.Area.Actions.Receipt;
                        list["recoveryReason"] = s.RecoveryReason;
                    }
                }
                if (empty && (string?)list["required"] == "launch") list["notice"] = L.Get("RequiredAfterEmpty");
                return list;
            case "wait": case "scroll_find":
                return s.Inspector.Handle(layer, q, guard);
            case "inspect":
                // 单次观察的控件树、选区、截图和差异基线必须来自同一轮桌面。等待和查找仍逐次让出队列。
                var observation = Layers.Visit(layer, guard, () =>
                {
                    SensitivePolicy.Check(layer, guard);
                    var result = s.Inspector.Handle(layer, q, guard);
                    SensitivePolicy.Check(layer, guard);
                    return result;
                });
                lock (Gate)
                {
                    guard();
                    s.LastInspected = s.Inspector.References.Window((string)q["window"]!);
                    s.Area.Actions.Observed();
                    s.Required = Recovery.Ready;
                    s.RecoveryReason = null;
                }
                return observation;
            case "window":
                var refs = s.Inspector.References;
                var target = refs.Window((string)q["window"]!);
                refs.InvalidateObservations();
                return Layers.Run(layer, guard, () =>
                {
                    if (refs.Expired) throw new InvalidOperationException(L.Get("Relist"));
                    return WindowAccess.Arrange(layer, target, q, guard);
                });
            case "element": return Layers.Run(layer, guard, () => s.Inspector.Handle(layer, q, guard));
        }
        if (op is not ("clipboard_read" or "clipboard_write")) s.Inspector.References.InvalidateObservations();
        // 窗口探测期间可能断线，进程一旦恢复执行就记录清理所需的身份。
        void RecordLaunch(int pid)
        {
            lock (Gate)
            {
                s.Processes.Add(pid);
                // 管理器只需要最近启动的应用短名，不保存命令行或窗口标题。
                if (op == "fixture") s.LastApp = L.Get("FixtureTitle");
                else if (op == "launch") s.LastApp = q.ContainsKey("folder") ? L.Get("FolderView") :
                    Path.GetFileNameWithoutExtension((string?)q["command"]);
                if (s.Required == Recovery.Launch) s.Required = Recovery.List;
            }
        }
        var result = op is "launch" or "fixture"
            ? Layers.Visit(layer, guard, () => DesktopCommands.Handle(layer, q, guard, launched: RecordLaunch))
            : DesktopCommands.Handle(layer, q, guard);
        if (sampleHash != null) result["sampleHash"] = sampleHash;
        return result;
    }
}
