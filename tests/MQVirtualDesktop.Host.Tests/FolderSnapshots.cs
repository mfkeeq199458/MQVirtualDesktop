using MQVirtualDesktop;
using System.Diagnostics;
using System.Globalization;

// 以不可见的自建窗口应答，不创建真实文件夹视图，也不读取其他桌面。
sealed class FolderSnapshots : NativeWindow
{
    static readonly string Sample = @"C:\虚构 目录\🌍";
    int requests;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x003D && m.LParam == FolderWindow.SelectionObject)
        {
            int index = requests++;
            m.Result = index switch
            {
                3 => FolderWindow.Snapshot(m.WParam, Sample, -1),
                4 => FolderWindow.Snapshot(m.WParam, "x", 0),
                5 => FolderWindow.Snapshot(m.WParam, new string('长', ToolLimits.FolderCharacters + 1), 1),
                _ => FolderWindow.Snapshot(m.WParam, Sample, index)
            };
            return;
        }
        base.WndProc(ref m);
    }

    public static void Serve()
    {
        var target = new FolderSnapshots();
        target.CreateHandle(new CreateParams());
        try
        {
            Console.WriteLine(((long)target.Handle).ToString(CultureInfo.InvariantCulture));
            using var timer = new System.Windows.Forms.Timer { Interval = 10000 };
            timer.Tick += (_, _) => Application.ExitThread();
            timer.Start();
            Task.Run(() => { Console.ReadLine(); PostMessage(target.Handle, 0x0012, 0, 0); });
            Application.Run();
        }
        finally { target.DestroyHandle(); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool PostMessage(nint window, uint msg, nint wparam, nint lparam);

    public static void Run()
    {
        using var process = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "folder-snapshot")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true
        })!;
        bool exited;
        try
        {
            using var limit = new CancellationTokenSource(5000);
            string? line = process.StandardOutput.ReadLineAsync(limit.Token).AsTask().GetAwaiter().GetResult();
            if (!nint.TryParse(line, CultureInfo.InvariantCulture, out nint target) || DesktopWindows.RequirePid(target) != process.Id)
                throw new InvalidOperationException("测试窗口进程不符");
            for (int i = 0; i <= 2; i++)
                if (FolderWindow.ReadSnapshot(target) != (Sample, i)) throw new InvalidOperationException("文件夹快照内容不符");
            for (int i = 0; i < 3; i++)
            {
                try { FolderWindow.ReadSnapshot(target); throw new InvalidOperationException("接受了异常文件夹快照"); }
                catch (InvalidDataException) { }
            }
        }
        finally
        {
            process.StandardInput.Close();
            exited = process.WaitForExit(5000);
            if (!exited) process.Kill();
        }
        if (!exited) throw new TimeoutException("隐藏快照窗口退出超时");
        if (process.ExitCode != 0) throw new InvalidOperationException("隐藏快照窗口退出异常");
        Console.WriteLine("隐藏测试窗口跨进程读取目录、零选、单选与多选快照，拒绝异常计数和长度通过。");
    }
}
