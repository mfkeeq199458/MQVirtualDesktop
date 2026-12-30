#Requires -Version 7.0
# 在主桌面独立采样，只保存计数，不记录句柄、标题、剪贴板值或坐标。
param([Parameter(Mandatory)][scriptblock] $Test)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '仅支持 Windows' }
if (!('MQVirtualDesktopVerification.Guard' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace MQVirtualDesktopVerification {
    public sealed class Guard : IDisposable {
        delegate void EventCallback(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint tid, uint time);
        [StructLayout(LayoutKind.Sequential)] struct Point { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct Message {
            public IntPtr handle; public uint id; public UIntPtr wParam; public IntPtr lParam;
            public uint time; public Point pt; public uint reserved;
        }
        [DllImport("user32")] static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr dll, EventCallback fn, uint pid, uint tid, uint flags);
        [DllImport("user32")] static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32")] static extern bool PeekMessage(out Message m, IntPtr hwnd, uint first, uint last, uint flags);
        [DllImport("user32")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
        [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32")] static extern bool IsWindowEnabled(IntPtr h);
        [DllImport("kernel32")] static extern bool ProcessIdToSessionId(uint pid,out uint id);
        [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h,System.Text.StringBuilder name,int length);
        [DllImport("user32",CharSet=CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint ex,string name,string title,uint style,
            int x,int y,int width,int height,IntPtr owner,IntPtr menu,IntPtr instance,IntPtr param);
        [DllImport("user32")] static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr hwnd);
        [DllImport("user32")] static extern bool GetCursorPos(out Point p);
        [DllImport("user32")] static extern uint GetClipboardSequenceNumber();
        [DllImport("user32")] static extern int GetLastInputInfo(ref LastInput info);
        [StructLayout(LayoutKind.Sequential)] struct LastInput { public uint cbSize, time; }
        readonly Thread thread;
        readonly ManualResetEventSlim ready = new ManualResetEventSlim();
        volatile bool stop;
        public int Events, SameForeground, ChangedForeground, Changes, CursorMoves, ClipboardChanges, Unavailable, Samples, InputChanges, TestBoxChanges;
        public int AtCallback, FromTest, ConsoleEvents, OtherSession, Invisible, Expired, Returned;
        public int HostEvents, ClientEvents, DisabledHostEvents;
        public long FirstTestMs=-1;
        public int OfficeEvents, ShellEvents, ErrorEvents, OtherEvents;
        public bool SameAtEnd;
        public long FirstChangeMs=-1, LastChangeMs=-1;
        public Guard() {
            thread = new Thread(Sample) { IsBackground = true };
            thread.Start();
            if (!ready.Wait(5000)) { stop = true; throw new TimeoutException(); }
        }
        void Sample() {
            // 隐藏且不可激活的自建输入框，检测误发字符。指针、前景和剪贴板都只读原始标记。
            var field = CreateWindowEx(0x08000080,"EDIT","MQ",0x80000000,0,0,1,1,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
            if (field==IntPtr.Zero) Unavailable++;
            var start=Environment.TickCount64;
            var previous=GetForegroundWindow();
            var initial=previous;
            using var own=System.Diagnostics.Process.GetCurrentProcess();
            var session=own.SessionId;
            if (previous==IntPtr.Zero) Unavailable++;
            EventCallback callback = (a,b,c,d,e,f,g) => {
                Events++;
                if (c==IntPtr.Zero) Unavailable++;
                if (c==previous) SameForeground++;
                else {
                    ChangedForeground++;
                    if (c==GetForegroundWindow()) AtCallback++;
                    if (c==initial) Returned++;
                    else if (GetWindowThreadProcessId(c,out var id)==0 || !ProcessIdToSessionId(id,out var sid)) Expired++;
                    else {
                        if (sid!=session) OtherSession++;
                        if (!IsWindowVisible(c)) Invisible++;
                        var cls=new System.Text.StringBuilder(64);
                        if (GetClassName(c,cls,64)>0 && cls.ToString()=="ConsoleWindowClass") ConsoleEvents++;
                        try {
                            using var process=System.Diagnostics.Process.GetProcessById((int)id);
                            switch (process.ProcessName.ToLowerInvariant()) {
                                case "mqvirtualdesktop.host": case "mqvirtualdesktop":
                                    if (FromTest++==0) FirstTestMs=Environment.TickCount64-start;
                                    if (process.ProcessName.Equals("mqvirtualdesktop.host",StringComparison.OrdinalIgnoreCase)) {
                                        HostEvents++;
                                        if (!IsWindowEnabled(c)) DisabledHostEvents++;
                                    } else ClientEvents++;
                                    break;
                                case "winword": case "excel": case "officeclicktorun":
                                case "wpsoffice": case "wps": case "et": case "wpp": case "wpscloudsvr": OfficeEvents++; break;
                                case "explorer": case "shellexperiencehost": case "startmenuexperiencehost": ShellEvents++; break;
                                case "werfault": case "wermgr": case "dw20": ErrorEvents++; break;
                                default: OtherEvents++; break;
                            }
                        } catch { Expired++; }
                    }
                    LastChangeMs=Environment.TickCount64-start;
                    if (FirstChangeMs<0) FirstChangeMs=LastChangeMs;
                }
                previous=c;
            };
            var hook = SetWinEventHook(3,3,IntPtr.Zero,callback,0,0,0);
            if (hook == IntPtr.Zero) Unavailable++;
            var prior = GetForegroundWindow();
            var clipboard = GetClipboardSequenceNumber();
            Point last;
            if (!GetCursorPos(out last)) Unavailable++;
            LastInput input = new LastInput { cbSize = 8 };
            if (GetLastInputInfo(ref input)==0) Unavailable++;
            try {
                ready.Set();
                do {
                    Message msg;
                    while (PeekMessage(out msg, IntPtr.Zero, 0, 0, 1))
                        if (field!=IntPtr.Zero && msg.handle==field && (msg.id==0x100 || msg.id==0x102 || msg.id==0x302)) TestBoxChanges++;
                    if (field!=IntPtr.Zero && GetWindowTextLength(field)!=2) TestBoxChanges++;
                    var current = GetForegroundWindow();
                    if (current == IntPtr.Zero) Unavailable++;
                    if (prior != current) { Changes++; prior=current; }
                    Point p;
                    if (!GetCursorPos(out p)) Unavailable++;
                    else if (last.x != p.x || last.y != p.y) { CursorMoves++; last=p; }
                    uint next = GetClipboardSequenceNumber();
                    if (next == 0) Unavailable++;
                    if (next != clipboard) { ClipboardChanges++; clipboard=next; }
                    var old = input.time;
                    if (GetLastInputInfo(ref input)==0) Unavailable++;
                    else if (input.time != old) InputChanges++;
                    Samples++;
                    Thread.Sleep(10);
                } while (!stop);
            } finally {
                SameAtEnd=initial!=IntPtr.Zero && initial==GetForegroundWindow();
                if (hook != IntPtr.Zero && !UnhookWinEvent(hook)) Unavailable++;
                if (field!=IntPtr.Zero && !DestroyWindow(field)) Unavailable++;
                GC.KeepAlive(callback);
            }
        }
        public void Dispose() {
            stop=true;
            if (!thread.Join(5000)) throw new TimeoutException();
            ready.Dispose();
        }
    }
}
'@
}
$guard = [MQVirtualDesktopVerification.Guard]::new()
try { & $Test }
finally {
    $guard.Dispose()
    $guard | Select-Object Samples,Events,SameForeground,ChangedForeground,AtCallback,FromTest,HostEvents,ClientEvents,DisabledHostEvents,FirstTestMs,OfficeEvents,ShellEvents,ErrorEvents,OtherEvents,SameAtEnd,ConsoleEvents,OtherSession,Invisible,Expired,Returned,FirstChangeMs,LastChangeMs,Changes,CursorMoves,ClipboardChanges,InputChanges,TestBoxChanges,Unavailable | ConvertTo-Json -Compress
    if ($guard.Unavailable) { Write-Warning '部分采样不可用，主桌面影响待核实' }
    if ($guard.ChangedForeground -or $guard.TestBoxChanges -or $guard.Changes -or $guard.CursorMoves -or $guard.ClipboardChanges -or $guard.InputChanges) {
        Write-Warning '主桌面发生变化，请结合人工操作与事件时间复核'
    }
    if ($guard.FromTest -or $guard.TestBoxChanges) {
        throw '监测到测试程序前景事件或自建输入框变化，停止串行测试并核实原因'
    }
}
