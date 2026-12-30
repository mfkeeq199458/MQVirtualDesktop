using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

internal static partial class AllowedApps
{
    internal sealed partial record Item
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string Name => Path.GetFileName(Exe);
        [System.Text.Json.Serialization.JsonIgnore]
        public System.Windows.Media.ImageSource? Image
        {
            get
            {
                try
                {
                    LaunchTarget.Validate(Exe, null);
                    using var icon = Icon.ExtractAssociatedIcon(Exe);
                    return icon == null ? null : System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle,
                        System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromWidthAndHeight(20, 20));
                }
                catch { return null; }
            }
        }
        public override string ToString() => Name;
    }
    internal static void Save(Item[] items)
    {
        Directory.CreateDirectory(Common.DataDir);
        var tmp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(items);
            if (bytes.Length > 65536) throw new InvalidDataException(L.Get("AppChanged"));
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, FileName, true);
        }
        finally { File.Delete(tmp); }
    }

    internal static Item Inspect(string exe)
    {
        LaunchTarget.Validate(exe, null);
        using var file = File.OpenRead(exe);
        return new(exe, Convert.ToHexString(SHA256.HashData(file)));
    }

    internal static FileStream Verify(Item item, bool checkChild)
    {
        LaunchTarget.Validate(item.Exe, null);
        var file = File.OpenRead(item.Exe);
        try
        {
            CheckHash(item, file);
            string name = Path.GetFileNameWithoutExtension(item.Exe);
            if (Running(name, SessionLink.Parent) || checkChild && Running(name, SessionLink.Session))
            {
                SessionLog.Write("app-already-running", SessionLink.Session, name);
                throw new InvalidOperationException(L.Get("AppRunning"));
            }
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static bool Running(string name, int session)
    {
        var list = Process.GetProcessesByName(name);
        try { return list.Any(p => p.SessionId == session); }
        finally { foreach (var p in list) p.Dispose(); }
    }

    // 管理器只传递登记项的身份。始终在已核实的子会话代理中直接启动，不解析命令行。
    internal static JsonObject Start(JsonObject request, int generation)
    {
        using var self = Process.GetCurrentProcess();
        if (Common.Testing || self.SessionId != SessionLink.Session || self.SessionId == SessionLink.Parent ||
            !LocalSession.Unlocked(SessionLink.Parent)) throw new InvalidOperationException(L.Get("Unavailable"));
        var item = Registered((string?)request["exe"] ?? "");
        bool auto = (bool?)request["auto"] == true;
        if (item.Hash != (string?)request["hash"] || auto && !item.Auto)
            throw new InvalidOperationException(L.Get("AppChanged"));
        using var file = Verify(item, true);
        string name = Path.GetFileNameWithoutExtension(item.Exe);
        SessionLink.Require(generation);
        return Layers.StartAllowed<JsonObject>(auto, () =>
        {
            SessionLink.Require(generation);
            if (!LocalSession.Unlocked(SessionLink.Parent) || Running(name, SessionLink.Parent) || Running(name, self.SessionId))
                throw new InvalidOperationException(L.Get("AppRunning"));
            using var child = Process.Start(new ProcessStartInfo(item.Exe)
            {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(item.Exe)!
            }) ?? throw new InvalidOperationException(L.Get("CreateFailed"));
            SessionLog.Write(auto ? "allowed-auto" : "allowed-manual", self.SessionId, name, child.Id);
            return new() { ["pid"] = child.Id };
        });
    }

    internal static JsonObject Launch(AgentClient client, Item item, bool auto) =>
        client.Call(new() { ["op"] = "allowed_app", ["exe"] = item.Exe, ["hash"] = item.Hash, ["auto"] = auto },
            responseTimeoutMs: 5000);

    internal static void AutoStart(string launch, int generation, int child)
    {
        try
        {
            using var client = new AgentClient(launch, generation);
            foreach (var item in Read().Where(i => i.Auto))
                if ((bool?)Launch(client, item, true)["ok"] != true)
                    SessionLog.Write("auto-skipped", child, Path.GetFileName(item.Exe));
        }
        catch { SessionLog.Write("auto-failed", child); }
    }
}
