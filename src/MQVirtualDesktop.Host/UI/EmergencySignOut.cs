namespace MQVirtualDesktop;

// 独立入口。没有命令行会话参数，必须由用户确认 Windows 当前返回的子会话。
internal static class EmergencySignOut
{
    internal static async Task<string> Run(Func<int, Task<bool>> confirm, LocalSession.Child? expected = null)
    {
        if (!LocalSession.CurrentUnlocked()) return L.Get("ParentLocked");
        if (LocalSession.CurrentChild() is not { } child)
            return L.Get(Common.NoChild() ? "NoBackground" : "VerifyLink");
        if (expected is { } target && !LocalSession.Matches(target, child)) return L.Get("VerifyLink");
        if (!await confirm(child.Id)) return "";
        LocalSession.SignOut(child);
        SessionLog.Write("emergency-sign-out", child.Id);
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(500).ConfigureAwait(false);
            if (LocalSession.CurrentChild() is { } current && !LocalSession.Matches(child, current)) return L.Get("VerifyLink");
            if (Common.NoChild())
            {
                await Task.Delay(300).ConfigureAwait(false);
                if (Common.NoChild())
                {
                    SessionLog.Write("emergency-ended", child.Id);
                    return L.Get("SessionEnded");
                }
            }
        }
        return L.Get("SignOutUnconfirmed");
    }

    internal static int Show()
    {
        string label = L.Get("Emergency");
        try
        {
            string result = Run(id => Task.FromResult(MessageBox.Show(L.Format("ConfirmEmergency", id), label,
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes))
                .GetAwaiter().GetResult();
            if (result.Length != 0) MessageBox.Show(result, label);
            return 0;
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, label); return 1; }
    }
}
