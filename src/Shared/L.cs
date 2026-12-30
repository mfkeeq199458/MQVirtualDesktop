using System.Globalization;
using System.Text.Json;

namespace MQVirtualDesktop;

/// <summary>按 Windows 显示语言选择嵌入资源，缺少翻译时逐项回退到英语。</summary>
internal static class L
{
    private static readonly Dictionary<string, string> English = Load("en");
    private static readonly Dictionary<string, string> Chinese = Load("zh");
    public static string Language { get; private set; } = SelectLanguage();

    private static string SelectLanguage()
    {
        var name = Environment.GetEnvironmentVariable("MQVD_LANGUAGE");
        try
        {
            var culture = string.IsNullOrWhiteSpace(name)
                ? CultureInfo.CurrentUICulture : CultureInfo.GetCultureInfo(name.Trim());
            return culture.TwoLetterISOLanguageName == "zh" ? "zh" : "en";
        }
        catch (CultureNotFoundException) { return "en"; }
    }

    // 登录代理由 Windows 启动，无法继承宿主进程的环境变量。
    public static void UseHostLanguage(string? language)
    {
        if (language is "en" or "zh") Language = language;
    }

    private static Dictionary<string, string> Load(string language)
    {
        var name = $"MQVirtualDesktop.Locales.{language}.json";
        using var stream = typeof(L).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(name);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidDataException(name);
    }

    public static string Get(string key) =>
        Language == "zh" && Chinese.TryGetValue(key, out var text) ? text : English[key];

    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);
}
