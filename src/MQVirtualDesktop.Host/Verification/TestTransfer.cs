using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

/// <summary>夹具之间的剪贴板竞争。仅用虚构数据，不打开文件、不枚举主桌面。</summary>
static class TestTransfer
{
    const string Text = "复制Ａ", Html = "<b>MQVD</b>", Rtf = @"{\rtf1 MQVD}";
    static readonly string FileName = Path.Combine(Path.GetTempPath(), "MQVD-no-file.txt");
    [DllImport("user32.dll")] static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();

    public static void Run(Form form, Keys key)
    {
        if (!Common.Testing || !Agent.InAgentSession()) return;
        void Show(Action report)
        {
            try { report(); }
            catch (Exception error) { form.Text = "MQVD clipboard failed " + error.GetType().Name; }
        }
        void Later(int ms, Action action)
        {
            var timer = new System.Windows.Forms.Timer { Interval = ms };
            timer.Tick += (_, _) => { timer.Dispose(); Show(action); };
            timer.Start();
        }
        Show(() =>
        {
            if (key == Keys.F1)
            {
                var data = new DataObject();
                data.SetData(DataFormats.UnicodeText, false, Text);
                data.SetData(DataFormats.Html, false, Html);
                data.SetData(DataFormats.Rtf, false, Rtf);
                data.SetData(DataFormats.FileDrop, false, new[] { FileName });
                var image = new Bitmap(12, 15, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (var graphics = Graphics.FromImage(image)) graphics.Clear(Color.White);
                image.SetPixel(6, 7, Color.Green);
                data.SetData(DataFormats.Bitmap, false, image);
                // 延迟渲染使剪贴板所有者可以反查到本进程。
                Clipboard.SetDataObject(data, false, 0, 0);
                form.Disposed += (_, _) => image.Dispose();
                form.Text = "MQVD rich copy";
            }
            else if (key == Keys.F2)
            {
                var copy = Clipboard.GetDataObject()!;
                using var image = (Bitmap?)copy.GetData(DataFormats.Bitmap);
                bool text = (string?)copy.GetData(DataFormats.UnicodeText) == Text;
                bool html = (string?)copy.GetData(DataFormats.Html) == Html;
                bool rtf = (string?)copy.GetData(DataFormats.Rtf) == Rtf;
                bool files = copy.GetData(DataFormats.FileDrop) is string[] paths && paths.SequenceEqual([FileName]);
                bool bmp = image is { Width: 12, Height: 15 } && image.GetPixel(6, 7).G == 128;
                form.Text = text && html && rtf && files && bmp ? "MQVD restored" :
                    $"MQVD incomplete text={text} html={html} rtf={rtf} files={files} image={bmp}";
            }
            else if (key == Keys.F3)
            {
                form.Text = "MQVD delayed";
                Later(1500, () =>
                {
                    Clipboard.SetDataObject("MQVD-neighbor", false, 0, 0);
                    var owner = GetClipboardOwner();
                    uint sequence = GetClipboardSequenceNumber();
                    // 由邻区在原任务关闭后通过后台消息核验，避免为了检查先切换剪贴板。
                    var check = new Button { Text = "Check", Name = "verifyCopy", Dock = DockStyle.Bottom, Height = 40, TabStop = false };
                    check.Click += (_, _) => Show(() =>
                    {
                        if (!Agent.InAgentSession() || !OpenClipboard(form.Handle)) throw new IOException();
                        try
                        {
                            if (owner == 0 || sequence == 0 || sequence != GetClipboardSequenceNumber() ||
                                owner != GetClipboardOwner() || DesktopWindows.RequirePid(owner) != Environment.ProcessId ||
                                !EmptyClipboard()) throw new IOException();
                        }
                        finally { CloseClipboard(); }
                        form.Text = "MQVD copy kept";
                    });
                    form.Controls.Add(check);
                    check.BringToFront();
                    form.Text = "MQVD competing";
                });
            }
            else if (key == Keys.F5 && OpenClipboard(form.Handle))
            {
                form.Text = "MQVD occupied";
                Later(1800, () =>
                {
                    if (!CloseClipboard()) throw new IOException();
                    form.Text = "MQVD unlocked";
                });
            }
        });
    }
}
