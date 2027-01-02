using System.Globalization;
using System.Text;
using static MQVirtualDesktop.VerifyTools;

namespace MQVirtualDesktop;

static class Program
{
    static int Main(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            switch (args.FirstOrDefault())
            {
                case "verify-stdio": Mcp.Run(testing: true); return 0;
                case "verify-session" or "verify-codex": Mcp.Run(testing: true, verifySession: true); return 0;
                case "mcp" when args is [_] or [_, "--shared" or "--compact"] or
                    [_, "--shared", "--compact"] or [_, "--compact", "--shared"]:
                    Mcp.Run(shared: args.Contains("--shared"), compact: args.Contains("--compact"));
                    return 0;
                case "doctor" when args is [_, "--watch-login"]: return LoginChanges.Watch();
                case "doctor" when args.Length == 1:
                    Console.WriteLine(Doctor.Check().Summary());
                    return 0;
                case "status":
                    var state = Common.State.Read();
                    var live = HostState.IsAlive(state);
                    if (state != null) state["hostAlive"] = live;
                    Console.WriteLine(state?.ToJsonString() ?? L.Get("Stopped"));
                    if (live && (string?)state?["state"] == "logged-in")
                    {
                        using var client = new AgentClient();
                        Console.WriteLine(DesktopClient.Call(client, new() { ["op"] = "ping" }));
                    }
                    return 0;
                case "verify-audit" when args is [_, var launch]:
                    return Verify.Audit(launch);
                case "verify-end" when args.Length >= 2:
                    return Verify.Finish(int.Parse(args[1], CultureInfo.InvariantCulture),
                        args.Skip(2).Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToHashSet());
                case "verify" when args.Length == 1: return Verify.Run();
                case "verify-display" when args.Length == 1: return Series("--targeted-once --single", VerifyDisplay.Run);
                case "verify-workspace" when args.Length == 1: return Workspace();
                case "verify-workspace-recovery" when args.Length == 1: return Workspace(recoveryOnly: true);
                case "verify-rotation-4k" when args.Length == 1: return VerifyRotation.Run(true);
                case "verify-adaptive" when args.Length == 1: return VerifyDisplay.Adaptive();
                case "verify-rotation" when args.Length == 1: return VerifyRotation.Run();
                case "verify-dual" when args.Length == 1:
                    return Series("--dual", Privacy, Manual, InputRecovery, Launch, Run, Link, Browser);
                case "verify-quad" when args.Length == 1: return Series("--quad", Frames, Stress);
                case "verify-quad" when args is [_, "--office"]:
                    RequireOfficeFree();
                    return Series("--quad", Frames, Stress, Office);
                case "verify-manual" when args.Length == 1: return Series("--dual", Manual);
                case "verify-frames" when args.Length == 1: return Series("--quad", Frames);
                case "verify-privacy" when args.Length == 1: return Series("--dual", Privacy);
                case "verify-shutdown" when args.Length == 1: return Shutdown();
                case "verify-link" when args.Length == 1: return Series("--dual", Link);
                case "verify-recovery" when args.Length == 1: return Recovery();
                case "verify-cancel" when args is [_, "submitted" or "ready"]:
                    return InterruptLogin(args[1] == "submitted");
                case "verify-office" when args is [_, "--sheet"]: return Office(true);
                case "verify-office" when args.Length == 1: return Office();
                case "verify-wps" when args is [_, "writer" or "sheet"]: return Wps(args[1] == "sheet");
                case "verify-explorer" when args.Length == 1: return Series("--dual", Explorer);
                case "verify-browser" when args.Length == 1: return Series("--dual", Browser);
                case "verify-force-end" when args.Length == 1: return Series("--dual", ForceEnd);
                case "verify-force-end" when args is [_, "--adaptive"]: return Series("--test-adaptive", ForceEnd);
                case "verify-launch" when args.Length == 1: return Series("--dual", Launch);
                case "verify-stress" when args.Length == 1: return Series("--quad", Stress);
                case "verify-input" when args is [_, "--repeat"]: return ClipboardCycles();
                case "verify-input" when args.Length == 1: return Series("--dual", InputRecovery);
                case "verify-tools" when args.Length == 1: return Series("--dual", Run);
                case "verify-win32" when args.Length == 1:
                    using (var probe = new TestRun("--single"))
                    {
                        var report = HostControl.Send(probe.Original, "probe").GetAwaiter().GetResult();
                        Console.WriteLine(report);
                        return report["hidden"] is System.Text.Json.Nodes.JsonArray { Count: 2 } windows &&
                            report["composite"] is System.Text.Json.Nodes.JsonArray { Count: 2 } combined &&
                            windows.All(w => (string?)w is "marker" or "different" or "missing" or "timeout" or "blank") &&
                            combined.All(w => (string?)w is "marker" or "different" or "blank") &&
                            windows.Select((w, i) => (string?)w != "marker" || (string?)combined[i] == "marker").All(valid => valid) &&
                            report["followed"] != null && report["rdp"] != null && report["before"] != null && report["after"] != null &&
                            (bool?)report["restored"] == true && (bool?)report["inputMatched"] == true &&
                            (bool?)report["threadMatched"] == true && (bool?)report["physicalInput"] == false ? 0 : 1;
                    }
                case "verify-reconnect" when args is [_, var hostPid, var launchId]:
                    return VerifyDisplay.Reconnect(int.Parse(hostPid, CultureInfo.InvariantCulture), launchId);
                default: Console.WriteLine(L.Get("Usage")); return 2;
            }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
