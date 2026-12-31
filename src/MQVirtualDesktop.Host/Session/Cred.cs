using System.Runtime.InteropServices;
using System.Text;

namespace MQVirtualDesktop;

static class Cred
{
    public static (string user, string password)? Prompt(string user, bool mcpPrompt, out bool remember)
    {
        remember = false;
        // 后台宿主没有前台窗口，用置顶所有者显示 Windows 凭据提示。
        using var owner = new Form
        {
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true, Opacity = 0,
            StartPosition = FormStartPosition.Manual, Size = new Size(1, 1),
        };
        var area = Screen.PrimaryScreen!.WorkingArea;
        owner.Location = new Point(area.Left + area.Width / 2, area.Top + area.Height / 2);
        owner.Show();
        owner.Activate();

        var info = new CREDUI_INFO
        {
            hwndParent = owner.Handle, pszCaptionText = L.Get("ManagerTitle"), pszMessageText = L.Get(mcpPrompt ? "McpCredentialsNotice" : "CredentialsNotice")
        };
        info.cbSize = Marshal.SizeOf(info);

        var inSize = 0;
        const int insufficientBuffer = 122;
        if (CredPackAuthenticationBuffer(0, user, "", IntPtr.Zero, ref inSize) ||
            Marshal.GetLastWin32Error() != insufficientBuffer || inSize <= 0)
            throw new InvalidOperationException(L.Get("CredentialsMissing"));
        var inBuf = Marshal.AllocCoTaskMem(inSize);
        IntPtr outBuf = IntPtr.Zero;
        uint outSize = 0;
        try
        {
            if (!CredPackAuthenticationBuffer(0, user, "", inBuf, ref inSize))
                throw new System.ComponentModel.Win32Exception();
            uint package = 0;
            const int generic = 0x1, showSaveCheckBox = 0x2;
            var save = false;
            if (!LocalSession.CurrentUnlocked()) return null;
            if (CredUIPromptForWindowsCredentials(ref info, 0, ref package, inBuf, (uint)inSize, out outBuf, out outSize, ref save, mcpPrompt ? generic : generic | showSaveCheckBox) != 0)
                return null;

            if (!LocalSession.CurrentUnlocked()) return null;
            int nu = 512, nd = 512, np = 512;
            StringBuilder u = new(nu), d = new(nd), pw = new(np);
            if (!CredUnPackAuthenticationBuffer(0, outBuf, outSize, u, ref nu, d, ref nd, pw, ref np)) return null;
            var name = u.ToString();
            if (d.Length != 0 && !name.Contains('\\') && !name.Contains('@')) name = d + "\\" + name;
            remember = !mcpPrompt && save;
            return (name, pw.ToString());
        }
        finally
        {
            Marshal.FreeCoTaskMem(inBuf);
            if (outBuf != IntPtr.Zero)
            {
                Marshal.Copy(new byte[outSize], 0, outBuf, (int)outSize);
                Marshal.FreeCoTaskMem(outBuf);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string pszMessageText, pszCaptionText;
        public IntPtr hbmBanner;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    static extern int CredUIPromptForWindowsCredentials(ref CREDUI_INFO info, int authError, ref uint authPackage,
        IntPtr inAuth, uint inAuthSize, out IntPtr outAuth, out uint outAuthSize, ref bool save, int flags);
    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredPackAuthenticationBuffer(int flags, string user, string password, IntPtr buffer, ref int size);
    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredUnPackAuthenticationBuffer(int flags, IntPtr buffer, uint size,
        StringBuilder user, ref int maxUser, StringBuilder domain, ref int maxDomain, StringBuilder password, ref int maxPassword);
}
