using Microsoft.Win32;
using System.Text.Json;

namespace MQVirtualDesktop;

// Explicit local diagnostic only. Keep values in this process and never enumerate Winlogon.
internal static class LoginChanges
{
    static readonly string[] Fields = ["AutoAdminLogon", "DefaultDomainName", "DefaultUserName", "AutoLogonSID"];
    static Dictionary<string, (RegistryValueKind?, string?)> Sample()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon")
            ?? throw new InvalidOperationException();
        var result = new Dictionary<string, (RegistryValueKind?, string?)>();
        foreach (string field in Fields)
        {
            object? value = key.GetValue(field, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            result[field] = value == null ? (null, null) : (key.GetValueKind(field), JsonSerializer.Serialize(value));
        }
        return result;
    }

    internal static int Watch()
    {
        try
        {
            var previous = Sample();
            Console.WriteLine("{\"stage\":0,\"changed\":[]}");
            int stage = 0;
            while (Console.ReadLine() is "")
            {
                var current = Sample();
                Console.WriteLine(JsonSerializer.Serialize(new { stage = ++stage,
                    changed = Fields.Where(name => current[name] != previous[name]).ToArray() }));
                previous = current;
            }
            return 0;
        }
        catch { Console.Error.WriteLine("{\"stage\":\"unavailable\"}"); return 1; }
    }
}
