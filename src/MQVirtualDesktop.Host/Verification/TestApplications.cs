using System.Text.Json;

namespace MQVirtualDesktop;

/// <summary>只供 test-host 下的直接验证通道使用。模型的 launch 不能选择这些样本。</summary>
static class TestApplications
{
    internal static (string File, string Args, string? Hash) Prepare(Layer layer, string sample)
    {
        if (!Common.Testing || sample is not ("browser" or "word" or "sheet" or "wps" or "et" or "folder")) throw new InvalidOperationException(L.Get("FixtureOnly"));
        var root = TestSamples.Root(SessionLink.LaunchId);
        if (!Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        var directory = Path.Combine(root, layer.Key);
        if (Directory.Exists(directory)) throw new InvalidOperationException(L.Get("Occupied"));
        Directory.CreateDirectory(directory);
        if (sample == "folder")
        {
            Directory.CreateDirectory(Path.Combine(directory, "Selected"));
            Directory.CreateDirectory(Path.Combine(directory, "Other"));
            return (directory, "", null);
        }
        if (sample != "browser") return OfficeSample.Create(directory, layer.Key,
            sample is "sheet" or "et", sample is "wps" or "et");
        string browser = InstalledApplications.Executable("chrome.exe");
        var file = Path.Combine(directory, "sample.html");
        var profile = Path.Combine(root, "profiles", "chrome-" + layer.Key, "Default");
        Directory.CreateDirectory(profile);
        var prefs = new { download = new { default_directory = directory, prompt_for_download = false } };
        Write(Path.Combine(profile, "Preferences"), JsonSerializer.Serialize(prefs));
        Write(file, TestSamples.BrowserPage(layer.Key));
        return (browser, $"--user-data-dir=\"{Path.GetDirectoryName(profile)}\" --no-first-run {TestSamples.BrowserOptions} --force-renderer-accessibility --window-size=1080,780 \"{new Uri(file).AbsoluteUri}\"", null);
    }

    static void Write(string file, string text)
    {
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }
}
