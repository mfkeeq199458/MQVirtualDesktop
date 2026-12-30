namespace MQVirtualDesktop;

static class GuardChecks
{
    internal static int Run()
    {
        if (AgentWait.Expired(0, 89999) || !AgentWait.Expired(0, 90000)) return 1;
        if (!LaunchTarget.IsGuiProgram(Application.ExecutablePath) ||
            LaunchTarget.IsGuiProgram(Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.exe")) ||
            LaunchTarget.IsGuiProgram(typeof(string).Assembly.Location) ||
            LaunchTarget.IsGuiProgram(Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.runtimeconfig.json"))) return 1;
        LaunchTarget.Validate(Application.ExecutablePath, null);
        foreach (var rejected in new[] { typeof(Program).Assembly.Location, "relative.exe", @"\\server.invalid\share\test.exe",
            @"\\?\" + Application.ExecutablePath })
        {
            try { LaunchTarget.Validate(rejected, null); return 1; }
            catch (ArgumentException) { }
        }
        if (new[] { "--user-data-dir=a", "-USER-DATA-dir b", "/user-data-dir=c", "--user-\"data\"-dir=d" }
            .Any(arg => !LaunchTarget.HasProfileArgument(arg))) return 1;
        const string site = "https://example.invalid/";
        if (LaunchTarget.HasProfileArgument(site + "user-data-dir")) return 1;
        var firstProfile = LayerLauncher.ProfileArguments("chrome", "one", "Test Profile", site);
        if (firstProfile == LayerLauncher.ProfileArguments("chrome", "two", "Test Profile", site) ||
            !firstProfile.Contains("\"Test Profile\\profiles\\chrome-one\"") || !firstProfile.EndsWith(site)) return 1;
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
