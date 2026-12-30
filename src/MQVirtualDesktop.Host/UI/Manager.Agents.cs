using System.Windows;
using System.Text.Json;

namespace MQVirtualDesktop;

internal sealed record AgentPreferences(int Format, Dictionary<int, string> Files)
{
    const string Name = "agent-files.json";

    public static AgentPreferences Load(string directory)
    {
        try
        {
            string file = Path.Combine(directory, Name);
            if (File.Exists(file) && new FileInfo(file).Length < 1024 * 1024 &&
                JsonSerializer.Deserialize<AgentPreferences>(File.ReadAllBytes(file)) is { Format: >= 0 and <= 4, Files: not null } saved &&
                saved.Files.All(p => p.Key is >= 0 and <= 4 && !string.IsNullOrWhiteSpace(p.Value) &&
                    Path.IsPathFullyQualified(p.Value) && (p.Key == 3 ? Path.GetExtension(p.Value).ToLowerInvariant() == ".toml"
                        : Path.GetExtension(p.Value).ToLowerInvariant() is ".json" or ".jsonc")))
            {
                saved.Files.Remove(1);
                return saved.Format == 1 ? saved with { Format = 0 } : saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return new(0, []);
    }

    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, Name);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }
}

sealed partial class Manager
{
    // 持久化编号 1 已停用，保留其他模板的原编号，避免旧路径串用。
    static readonly int[] AgentFormatIds = [0, 2, 3, 4];
    int SelectedAgentFormat => AgentFormat.SelectedIndex < 0 ? 0 : AgentFormatIds[AgentFormat.SelectedIndex];
    Dictionary<int, string> selectedFiles = [];
    bool preferencesLoaded;
    AgentSettings? agentSnapshot;

    void SelectAgentFile()
    {
        int format = SelectedAgentFormat;
        if (!selectedFiles.TryGetValue(format, out var path))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string codex = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex");
            string config = Path.Combine(home, ".config", "opencode", "opencode.json");
            path = format switch
            {
                2 => File.Exists(config + "c") && !File.Exists(config) ? config + "c" : config,
                3 => Path.IsPathFullyQualified(codex) ? Path.Combine(codex, "config.toml") : "",
                _ => ""
            };
        }
        AgentFile.Text = path;
        if (!AgentPanel.IsExpanded || !preferencesLoaded) return;
        InspectAgent();
        try { new AgentPreferences(format, selectedFiles).Save(Common.DataDir); }
        catch (Exception)
        {
            SettingsResult.Text = L.Get("AgentPreferenceFailed");
            SettingsNotice.Visibility = Visibility.Visible;
        }
    }

    void ChooseAgentFile(object sender, RoutedEventArgs e)
    {
        bool toml = SelectedAgentFormat == 3;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            CheckFileExists = false, CheckPathExists = true, DefaultExt = toml ? ".toml" : ".json",
            Filter = toml ? "TOML|*.toml" : "JSON / JSONC|*.json;*.jsonc"
        };
        if (dialog.ShowDialog(this) != true) return;
        string extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();
        if (toml ? extension != ".toml" : extension is not (".json" or ".jsonc"))
        {
            SettingsResult.Text = L.Get("AgentConflict");
            SettingsNotice.Visibility = Visibility.Visible;
            return;
        }
        selectedFiles[SelectedAgentFormat] = dialog.FileName;
        SelectAgentFile();
    }

    void RefreshAgent(object sender, RoutedEventArgs e)
    {
        if (!preferencesLoaded)
        {
            var saved = AgentPreferences.Load(Common.DataDir);
            selectedFiles = saved.Files;
            AgentFormat.SelectedIndex = Array.IndexOf(AgentFormatIds, saved.Format);
            SelectAgentFile();
            preferencesLoaded = true;
        }
        InspectAgent();
    }

    void InspectAgent()
    {
        SettingsNotice.Visibility = Visibility.Collapsed;
        agentSnapshot = null;
        AddAgent.Content = L.Get("AddAgent");
        AddAgent.IsEnabled = RemoveAgent.IsEnabled = false;
        if (AgentFile.Text.Length == 0)
        {
            AgentState.Text = L.Get("AgentSelect");
            return;
        }
        try
        {
            var snapshot = new AgentSettings(AgentFile.Text, AgentConfig.Text, McpPath.Text, SelectedAgentFormat);
            AgentState.Text = L.Get(snapshot.Present ? "AgentPresent" : "AgentAbsent");
            if (snapshot.OtherPath is string other)
            {
                AgentState.Text = L.Format(File.Exists(other) ? "AgentOther" : "AgentMissing", other);
                AddAgent.Content = L.Get("AgentUpdate");
            }
            bool available = File.Exists(McpPath.Text);
            if (!available) AgentState.Text += "\n" + L.Format("AgentMissing", McpPath.Text);
            if (snapshot.Present) AgentState.Text += "\n" + L.Get(snapshot.Shared ? "AgentShared" : "AgentSingle");
            AddAgent.IsEnabled = available && (!snapshot.Present || snapshot.NeedsUpdate);
            RemoveAgent.IsEnabled = snapshot.Present && !snapshot.NeedsUpdate;
            agentSnapshot = snapshot;
        }
        catch (Exception) { AgentState.Text = L.Get("AgentConflict"); }
    }

    void ChangeAgent(object sender, RoutedEventArgs e)
    {
        if (agentSnapshot is not { } snapshot || (snapshot.Present && !snapshot.NeedsUpdate) != (sender == RemoveAgent)) return;
        string question = snapshot.NeedsUpdate
            ? L.Format("AgentUpdateConfirm", AgentFile.Text, snapshot.OtherPath, McpPath.Text)
            : L.Format(snapshot.Present ? "AgentRemoveConfirm" : "AgentAddConfirm", AgentFile.Text);
        if (snapshot.Backup != null) question += "\n\n" + L.Format("AgentBackup", snapshot.Backup);
        if (System.Windows.MessageBox.Show(this, question, L.Get("AgentAccess"), MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        bool saved = false;
        try { snapshot.Apply(); saved = true; }
        catch (Exception) { /* 不显示可能包含客户端配置内容的异常。 */ }
        InspectAgent();
        bool expected = snapshot.NeedsUpdate || !snapshot.Present;
        bool verified = saved && agentSnapshot is { NeedsUpdate: false } && agentSnapshot.Present == expected;
        SettingsResult.Text = L.Get(snapshot.ConcurrentChange ? "AgentConcurrent" : verified ? "AgentSaved" : "AgentWriteFailed");
        if (snapshot.Backup != null && File.Exists(snapshot.Backup))
            SettingsResult.Text += "\n" + L.Format("AgentBackup", snapshot.Backup);
        SettingsNotice.Visibility = Visibility.Visible;
    }
}
