using System.Text.Json;

namespace MQVirtualDesktop;

internal sealed record DesktopOptions(bool AutoOpen = true, bool Rotation = true, int Width = 0, int Height = 0, string? Language = null, bool KeepAwake = false, bool SetupPending = false)
{
    const string FileName = "desktop-options.json";
    internal static bool Valid(int w, int h) => w is >= 800 and <= 8192 && h is >= 600 and <= 8192 && (long)w * h <= 33_177_600;
    internal static DesktopOptions? Read(string? directory = null)
    {
        string path = Path.Combine(directory ?? Common.DataDir, FileName);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= 4096 &&
                JsonSerializer.Deserialize<DesktopOptions>(File.ReadAllBytes(path)) is { Language: null or "zh" or "en" } value &&
                (value.Width == 0 && value.Height == 0 || Valid(value.Width, value.Height))) return value;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return null;
    }

    // 不同管理器可能同时打开。只合并本窗口实际编辑的字段，分辨率按一对处理。
    internal DesktopOptions SaveChanges(DesktopOptions previous, string? directory = null)
    {
        using var mutex = new Mutex(false, @"Local\MQVirtualDesktop.Options");
        try { if (!mutex.WaitOne(1500)) throw new IOException(L.Get("Busy")); }
        catch (AbandonedMutexException) { }
        try
        {
            var current = Read(directory) ?? previous;
            bool size = Width != previous.Width || Height != previous.Height;
            var merged = new DesktopOptions(AutoOpen == previous.AutoOpen ? current.AutoOpen : AutoOpen,
                Rotation == previous.Rotation ? current.Rotation : Rotation, size ? Width : current.Width,
                size ? Height : current.Height, Language == previous.Language ? current.Language : Language,
                KeepAwake == previous.KeepAwake ? current.KeepAwake : KeepAwake,
                SetupPending == previous.SetupPending ? current.SetupPending : SetupPending);
            merged.Save(directory);
            return merged;
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal void Save(string? directory = null)
    {
        directory ??= Common.DataDir;
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, FileName);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal Canvas Initial()
    {
        var bounds = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
        int w = Width == 0 ? bounds.Width : Width, h = Height == 0 ? bounds.Height : Height;
        if (!Valid(w, h)) throw new InvalidOperationException(L.Get("InvalidSize"));
        return new Canvas("auto", w, h);
    }
}
