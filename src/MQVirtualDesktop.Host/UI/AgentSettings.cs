using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MQVirtualDesktop;

// 只在用户选定的文件内增删 mqvirtualdesktop。检测与写入共用同一份快照。
internal sealed class AgentSettings
{
    const string Name = "mqvirtualdesktop";
    static readonly UTF8Encoding Utf8 = new(false, true);
    readonly string path;
    readonly byte[]? original;
    readonly string updated;
    public bool Present { get; }
    public string? OtherPath { get; private set; }
    public bool NeedsUpdate => OtherPath != null;
    public bool Shared { get; private set; }
    public string? Backup { get; }
    public bool ConcurrentChange { get; private set; }

    public AgentSettings(string path, string template, string executable, int format)
    {
        if (format is not (0 or 2 or 3 or 4)) throw new InvalidDataException();
        this.path = path;
        bool toml = format == 3;
        if (File.Exists(path))
        {
            var info = new FileInfo(path);
            if (info.Length > 16 * 1024 * 1024 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
            original = File.ReadAllBytes(path);
            Backup = path + ".mq-" + Guid.NewGuid().ToString("N") + ".bak";
        }
        var source = original == null ? "" : Utf8.GetString(original);
        bool bom = source.StartsWith('\uFEFF');
        if (bom) source = source[1..];
        if (!toml && string.IsNullOrWhiteSpace(source)) source += "{}";
        var change = toml ? EditToml(source, template, executable) : EditJson(source, template, format == 2, executable);
        Present = change.Present;
        updated = bom ? "\uFEFF" + change.Text : change.Text;
    }

    public void Apply()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".mq-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var replacement = Utf8.GetBytes(updated);
            File.WriteAllBytes(temp, replacement);
            if (original == null) File.Move(temp, path);
            else
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (current.Length != original.Length) throw new IOException();
                var bytes = new byte[original.Length];
                current.ReadExactly(bytes);
                if (!bytes.AsSpan().SequenceEqual(original)) throw new IOException();
                // 备份实际被替换的文件，识别快照核对后发生的原子改名。
                File.Replace(temp, path, Backup);
                ConcurrentChange = !File.ReadAllBytes(Backup!).AsSpan().SequenceEqual(original);
                if (ConcurrentChange) throw new IOException();
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(replacement)) throw new IOException();
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    static readonly JsonDocumentOptions Options = new()
    {
        AllowDuplicateProperties = false, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
    };

    (bool Present, string Text) EditJson(string source, string template, bool openCode, string executable)
    {
        var expected = JsonNode.Parse(source, documentOptions: Options)!.AsObject();
        // 已识别其他客户端的配置结构时，不能误添加第二套服务表。
        if (openCode && expected.ContainsKey("mcpServers") ||
            !openCode && expected["mcp"] is JsonObject mcp && mcp.ContainsKey("servers"))
            throw new InvalidDataException();
        var container = expected;
        var sample = JsonNode.Parse(template)!.AsObject();
        string[] keys = openCode ? ["mcp", "servers", Name] : ["mcpServers", Name];
        var data = Utf8.GetBytes(source);
        int start = 0;
        foreach (string key in keys)
        {
            if (container.Any(p => p.Key != key && p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException();
            if (!container.TryGetPropertyValue(key, out var value))
            {
                var addition = sample[key]!.DeepClone();
                var insert = JsonSerializer.Serialize(key) + ": " + addition.ToJsonString() + (container.Count > 0 ? "," : "");
                container.Add(key, addition);
                return Check(false, Utf8.GetString(data, 0, start + 1) + insert + Utf8.GetString(data.AsSpan(start + 1)));
            }

            // 使用原始字节位置，保留其他字段的格式、注释和数字精度。
            var reader = new Utf8JsonReader(data.AsSpan(start), new JsonReaderOptions
                { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            reader.Read();
            int previousEnd = -1;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                int property = start + (int)reader.TokenStartIndex;
                bool match = reader.ValueTextEquals(key);
                reader.Read();
                int offset = start + (int)reader.TokenStartIndex;
                reader.Skip();
                int end = start + (int)reader.BytesConsumed;
                if (!match) { previousEnd = end; continue; }
                if (key == Name)
                {
                    var entry = value!.AsObject();
                    CheckEntry(entry, openCode, executable);
                    if (NeedsUpdate)
                    {
                        // 仅替换 command 的路径字符串，保留参数、注释和客户端扩展字段。
                        var item = new Utf8JsonReader(data.AsSpan(offset, end - offset), new JsonReaderOptions
                            { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                        while (item.Read())
                        {
                            if (item.CurrentDepth != 1 || item.TokenType != JsonTokenType.PropertyName ||
                                !item.ValueTextEquals("command")) continue;
                            item.Read();
                            if (openCode) { item.Read(); entry["command"]![0] = executable; }
                            else entry["command"] = executable;
                            if (item.TokenType != JsonTokenType.String) throw new InvalidDataException();
                            return Check(true, Utf8.GetString(data, 0, offset + (int)item.TokenStartIndex)
                                + JsonSerializer.Serialize(executable) + Utf8.GetString(data.AsSpan(offset + (int)item.BytesConsumed)));
                        }
                        throw new InvalidDataException();
                    }
                    container.Remove(key);
                    var rest = Utf8.GetString(data.AsSpan(end));
                    var prefix = Utf8.GetString(data, 0, property);
                    // 只移除一个分隔逗号，跳过注释里的标点。
                    int comma = Comma(rest);
                    if (comma >= 0) rest = rest.Remove(comma, 1);
                    else if (previousEnd >= 0)
                    {
                        var gap = Utf8.GetString(data, previousEnd, property - previousEnd);
                        prefix = Utf8.GetString(data, 0, previousEnd) + gap.Remove(Comma(gap), 1);
                    }
                    return Check(true, prefix + rest);
                }
                start = offset;
                container = value!.AsObject();
                sample = sample[key]!.AsObject();
                break;
            }
        }
        throw new InvalidDataException();

        (bool, string) Check(bool present, string result)
        {
            if (!JsonNode.DeepEquals(expected, JsonNode.Parse(result, documentOptions: Options))) throw new InvalidDataException();
            return (present, result);
        }
    }

    static int Comma(string text)
    {
        // 单独的逗号不是 JSON 值，仅扫描前导空白和注释。
        int i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (text.AsSpan(i).StartsWith("//")) { i = text.IndexOfAny(['\r', '\n'], i); if (i < 0) return -1; }
            else if (text.AsSpan(i).StartsWith("/*"))
            {
                int close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0) throw new InvalidDataException();
                i = close + 2;
            }
            else return text[i] == ',' ? i : -1;
        }
        return -1;
    }

    void CheckPath(string? exe, string executable)
    {
        if (string.IsNullOrWhiteSpace(exe) || !Path.IsPathFullyQualified(exe) ||
            !string.Equals(Path.GetFileName(exe), "MQVirtualDesktop.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        if (!string.Equals(Path.GetFullPath(exe), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase))
            OtherPath = exe;
    }

    void CheckEntry(JsonObject entry, bool openCode, string executable)
    {
        if (entry.ContainsKey("url")) throw new InvalidDataException();
        var args = (openCode ? entry["command"] : entry["args"])!.AsArray();
        int first = openCode ? 1 : 0;
        CheckPath((string?)(openCode ? args[0] : entry["command"]), executable);
        if (args.Count <= first || (string?)args[first] != "mcp" || args.Count > first + 2)
            throw new InvalidDataException();
        if (args.Count == first + 2)
        {
            var mode = (string?)args[first + 1];
            if (mode is not ("--shared" or "--codex" or "--dedicated")) throw new InvalidDataException();
            Shared = mode == "--shared";
        }
    }

    // 按完整语句划分表，忽略字符串中的 #、方括号和伪表头。
    static IEnumerable<(int Start, int End, string Code)> Statements(string source)
    {
        int start = 0, depth = 0;
        var code = new StringBuilder();
        for (int i = 0; i <= source.Length; i++)
        {
            char c = i == source.Length ? '\n' : source[i];
            if (c == '#')
            {
                while (i < source.Length && source[i] != '\n') i++;
                c = '\n';
            }
            if (c is '"' or '\'')
            {
                int first = i;
                bool multi = i + 2 < source.Length && source[i + 1] == c && source[i + 2] == c;
                i += multi ? 3 : 1;
                while (true)
                {
                    if (i >= source.Length || !multi && source[i] == '\n') throw new InvalidDataException();
                    if (c == '"' && source[i] == '\\') { i += 2; continue; }
                    if (source[i] != c) { i++; continue; }
                    if (!multi) break;
                    int quotes = 1;
                    while (i + 1 < source.Length && source[i + 1] == c) { quotes++; i++; }
                    if (quotes >= 3) break;
                    i++;
                }
                code.Append(source, first, i - first + 1);
                continue;
            }
            if (c is '[' or '{') depth++;
            if (c is ']' or '}') depth--;
            if (depth < 0) throw new InvalidDataException();
            if (c != '\n' || depth != 0) { code.Append(c); continue; }
            var line = code.ToString().Trim();
            if (line.Length > 0) yield return (start, Math.Min(i + 1, source.Length), line);
            code.Clear();
            start = i + 1;
        }
        if (depth != 0) throw new InvalidDataException();
    }

    (bool Present, string Text) EditToml(string source, string template, string executable)
    {
        const string header = "[mcp_servers.mqvirtualdesktop]";
        bool inside = false, found = false, parent = false, args = false, environment = false;
        int commandStart = -1, commandLength = 0;
        var remove = new List<(int Start, int End)>();
        foreach (var (start, end, line) in Statements(source))
        {
            if (line.StartsWith('['))
            {
                var table = Regex.Replace(line, @"[ \t]", "");
                parent = table is "[mcp_servers]" or "['mcp_servers']" or "[\"mcp_servers\"]";
                inside = table == header;
                environment = table == "[mcp_servers.mqvirtualdesktop.env]";
                if (environment)
                {
                    if (!found || !Regex.IsMatch(line, @"^\[\s*mcp_servers\s*\.\s*mqvirtualdesktop\s*\.\s*env\s*\]$"))
                        throw new InvalidDataException();
                    remove.Add((start, end));
                }
                else if (inside)
                {
                    if (found || line != header && !Regex.IsMatch(line, @"^\[\s*mcp_servers\s*\.\s*mqvirtualdesktop\s*\]$"))
                        throw new InvalidDataException();
                    found = true;
                    remove.Add((start, end));
                }
                else if (table.Contains("mcp_servers", StringComparison.OrdinalIgnoreCase) &&
                         Regex.IsMatch(table, @"(?<![\w-])mqvirtualdesktop(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new InvalidDataException();
                continue;
            }
            var pair = line.Split('=', 2);
            if (pair.Length != 2) throw new InvalidDataException();
            if (environment) { remove.Add((start, end)); continue; }
            var key = pair[0].Trim();
            if (!inside)
            {
                var root = key.Split('.')[0].Trim().Trim('"', '\'');
                if (root == "mcp_servers" || parent && root.Equals(Name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                continue;
            }
            string value = pair[1].Trim();
            if (key == "command")
            {
                if (commandStart >= 0 || value.Length < 2) throw new InvalidDataException();
                string? exe = value.StartsWith('\'') && value.EndsWith('\'') ? value[1..^1] : JsonSerializer.Deserialize<string>(value);
                CheckPath(exe, executable);
                commandStart = source.IndexOf(value, start, end - start, StringComparison.Ordinal);
                commandLength = value.Length;
            }
            else if (key == "args")
            {
                if (args || !Regex.IsMatch(value.Replace('\'', '"'),
                    """^\[\s*"mcp"\s*(?:,\s*"--(?:codex|shared|dedicated)"\s*)?,?\s*\]$""")) throw new InvalidDataException();
                args = true;
                Shared = value.Contains("--shared", StringComparison.Ordinal);
            }
            else if (!Regex.IsMatch(key, @"^[a-zA-Z0-9_-]+$") || key == "url") throw new InvalidDataException();
            remove.Add((start, end));
        }
        if (found)
        {
            if (commandStart < 0 || !args) throw new InvalidDataException();
            if (NeedsUpdate) return (true, source.Remove(commandStart, commandLength).Insert(commandStart, JsonSerializer.Serialize(executable)));
            var result = new StringBuilder(source);
            foreach (var range in remove.AsEnumerable().Reverse()) result.Remove(range.Start, range.End - range.Start);
            return (true, result.ToString());
        }
        string nl = source.Contains("\r\n") ? "\r\n" : "\n";
        return (false, source + (source.Length > 0 && !source.EndsWith('\n') ? nl : "") + template.ReplaceLineEndings(nl) + nl);
    }
}
