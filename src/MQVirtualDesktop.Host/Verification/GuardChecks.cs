namespace MQVirtualDesktop;

static class GuardChecks
{
    internal static int Run()
    {
        if (AgentWait.Expired(0, 89999) || !AgentWait.Expired(0, 90000)) return 1;
        LaunchTarget.Validate(Application.ExecutablePath);
        LaunchTarget.Validate(Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.exe"));
        foreach (var rejected in new[] { typeof(Program).Assembly.Location, "relative.exe", @"\\server.invalid\share\test.exe",
            @"\\?\" + Application.ExecutablePath })
        {
            try { LaunchTarget.Validate(rejected); return 1; }
            catch (ArgumentException) { }
        }
        Input.ParseKeys("ctrl+a ctrl+c ctrl+end F12 enter");
        foreach (var chord in new[] { "", "alt+tab", "ctrl+shift+esc", "control+escape", "shift+win+d",
            "alt+control+end", "alt+ctrl+del", "ctrl+a super+r", "ctrl++s", "enter bad-key", "cmd", "printscreen" })
        {
            try { Input.ParseKeys(chord); return 1; }
            catch (ArgumentException) { }
        }
        if (Takeover.ToPixel(new(800, 600), new(1440, 900), new(400, 300)) != new Point(720, 450) ||
            Takeover.ToPixel(new(800, 600), new(1440, 900), new(0, 5)) != null) return 1;
        Layers.BeginEnd();
        try { Layers.Allocate(); return 1; }
        catch (InvalidOperationException ex) when (ex.Message == L.Get("Stopping")) { return 0; }
        finally { Layers.CancelEnd(); }
    }
}
