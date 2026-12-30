using Microsoft.Win32;

namespace MQVirtualDesktop;

/// <summary>只允许对用户所选的现有字符串值做条件替换。保留 REG_EXPAND_SZ 中未展开的文本。</summary>
interface IRunEntries
{
    IEnumerable<StartupSelection.Item> List();
    bool Replace(string name, RegistryValueKind kind, string expected, string replacement);
}

sealed class RunEntries(string key) : IRunEntries
{
    public IEnumerable<StartupSelection.Item> List()
    {
        using var run = Registry.CurrentUser.OpenSubKey(key);
        if (run == null) yield break;
        foreach (var name in run.GetValueNames())
        {
            if (string.IsNullOrWhiteSpace(name) || name.Equals(Common.AutostartValue, StringComparison.OrdinalIgnoreCase)) continue;
            var kind = run.GetValueKind(name);
            if (kind is RegistryValueKind.String or RegistryValueKind.ExpandString &&
                run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value &&
                !string.IsNullOrWhiteSpace(value))
                yield return new(name, kind, value, null);
        }
    }

    public bool Replace(string name, RegistryValueKind kind, string expected, string replacement)
    {
        using var run = Registry.CurrentUser.OpenSubKey(key, true);
        if (run == null || run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string != expected ||
            run.GetValueKind(name) != kind) return false;
        run.SetValue(name, replacement, kind);
        return true;
    }
}
