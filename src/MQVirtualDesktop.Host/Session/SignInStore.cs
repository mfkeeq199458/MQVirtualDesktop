using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

/// <summary>只使用本产品的 Windows 凭据目标，禁止由 MCP 指定。</summary>
sealed class SignInStore
{
    public static readonly SignInStore Current = new("MQVirtualDesktop/child-session");
    readonly string targetName;
    SignInStore(string target) => targetName = target;

    const uint Generic = 1, PersistLocalMachine = 2;

    public (string user, string password)? Read()
    {
        if (!CredRead(targetName, Generic, 0, out var p))
        {
            if (Marshal.GetLastWin32Error() == 1168) return null;
            throw new System.ComponentModel.Win32Exception();
        }
        try
        {
            var c = Marshal.PtrToStructure<CREDENTIAL>(p);
            var user = Marshal.PtrToStringUni(c.UserName) ?? "";
            var password = c.CredentialBlobSize == 0 ? "" : Marshal.PtrToStringUni(c.CredentialBlob, (int)c.CredentialBlobSize / 2);
            return (user, password);
        }
        finally { CredFree(p); }
    }

    public void Write(string user, string password)
    {
        var blob = Marshal.StringToCoTaskMemUni(password);
        var target = Marshal.StringToCoTaskMemUni(targetName);
        var name = Marshal.StringToCoTaskMemUni(user);
        try
        {
            var c = new CREDENTIAL
            {
                Type = Generic, TargetName = target, UserName = name, Persist = PersistLocalMachine,
                CredentialBlob = blob, CredentialBlobSize = (uint)(password.Length * 2),
            };
            if (!CredWrite(ref c, 0)) throw new System.ComponentModel.Win32Exception();
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUnicode(blob);
            Marshal.FreeCoTaskMem(target);
            Marshal.FreeCoTaskMem(name);
        }
    }

    public void Delete()
    {
        if (!CredDelete(targetName, Generic, 0) && Marshal.GetLastWin32Error() != 1168)
            throw new System.ComponentModel.Win32Exception();
    }

    internal static bool CheckTemporaryEntry()
    {
        var temp = new SignInStore("MQVirtualDesktop/test/" + Guid.NewGuid().ToString("N"));
        var value = Guid.NewGuid().ToString("N");
        temp.Write("fixture", value);
        try { if (temp.Read() != ("fixture", value)) return false; }
        finally { temp.Delete(); }
        return temp.Read() == null;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CREDENTIAL
    {
        public uint Flags, Type;
        public IntPtr TargetName, Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredWrite(ref CREDENTIAL credential, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr buffer);
}
