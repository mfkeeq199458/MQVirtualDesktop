using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

internal static partial class AllowedApps
{
    internal sealed partial record Item
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string Name => BlockName ?? Path.GetFileName(Exe);
        [System.Text.Json.Serialization.JsonIgnore]
        public System.Windows.Media.ImageSource? Image
        {
            get
            {
                try
                {
                    if (!Path.IsPathFullyQualified(Exe)) return null;
                    LaunchTarget.Validate(Exe);
                    using var icon = Icon.ExtractAssociatedIcon(Exe);
                    return icon == null ? null : System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle,
                        System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromWidthAndHeight(20, 20));
                }
                catch { return null; }
            }
        }
        public override string ToString() => Name;
    }
    internal static Item Inspect(string exe)
    {
        using var file = LaunchTarget.OpenValidated(exe);
        return new(file.Name);
    }

    internal static FileStream VerifyAuto(Item item)
    {
        if (!item.Auto) throw new InvalidOperationException(L.Get("AppChanged"));
        return LaunchTarget.OpenValidated(item.Exe);
    }

    internal static bool Running(string name, int session)
    {
        var list = Process.GetProcessesByName(name);
        try { return list.Any(p => p.SessionId == session); }
        finally { foreach (var p in list) p.Dispose(); }
    }

    internal static FileStream OpenForStart(string exe, bool auto) =>
        auto ? VerifyAuto(Registered(exe)) : LaunchTarget.OpenValidated(exe);

    internal static JsonObject Start(JsonObject request, int generation)
    {
        using var self = Process.GetCurrentProcess();
        if (Common.Testing || self.SessionId != SessionLink.Session || self.SessionId == SessionLink.Parent ||
            !LocalSession.Unlocked(SessionLink.Parent)) throw new InvalidOperationException(L.Get("Unavailable"));
        var exe = (string?)request["exe"] ?? "";
        bool auto = (bool?)request["auto"] == true;
        using var file = OpenForStart(exe, auto);
        exe = file.Name;
        string name = Path.GetFileNameWithoutExtension(exe);
        SessionLink.Require(generation);
        return Layers.StartAllowed<JsonObject>(auto, () =>
        {
            SessionLink.Require(generation);
            if (!LocalSession.Unlocked(SessionLink.Parent)) throw new InvalidOperationException(L.Get("Unavailable"));
            if (auto && Running(name, self.SessionId))
                throw new InvalidOperationException(L.Get("AppRunning"));
            AppLists.RequirePermitted(exe);
            using var child = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)!
            }) ?? throw new InvalidOperationException(L.Get("CreateFailed"));
            SessionLog.Write(auto ? "allowed-auto" : "allowed-manual", self.SessionId, name, child.Id);
            return new() { ["pid"] = child.Id };
        });
    }

    internal static JsonObject Launch(AgentClient client, string exe, bool auto = false) =>
        client.Call(new() { ["op"] = "allowed_app", ["exe"] = exe, ["auto"] = auto },
            responseTimeoutMs: 5000);

    internal static void AutoStart(string launch, int generation, int child)
    {
        try
        {
            using var client = new AgentClient(launch, generation);
            foreach (var item in AppLists.Read().Allow.Where(i => i.Auto))
                if ((bool?)Launch(client, item.Exe, auto: true)["ok"] != true)
                    SessionLog.Write("auto-skipped", child, Path.GetFileName(item.Exe));
        }
        catch { SessionLog.Write("auto-failed", child); }
    }
}
