using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>只供独立实机用例。目录绑定本轮启动编号，应用从本机固定注册项查找，不接受外部文件或参数。</summary>
static class TestSamples
{
    // 仅测试程序使用。不能凭没有子会话或另一轮留下的 ended 快照认定本轮已收尾。
    internal static bool Ended(JsonObject original, JsonObject? final) =>
        final != null && (bool?)original["testing"] == true && (bool?)final["testing"] == true &&
        (string?)original["state"] == "logged-in" && (string?)final["state"] == "ended" &&
        (int?)original["childSession"] is > 0 && (int?)original["parentSession"] is > 0 &&
        (int?)original["childSession"] != (int?)original["parentSession"] && (int?)final["childSession"] == -1 &&
        Guid.TryParseExact((string?)original["launchId"], "N", out var id) && id != Guid.Empty &&
        (string?)final["launchId"] == (string?)original["launchId"] &&
        (int?)final["parentSession"] == (int?)original["parentSession"] &&
        (int?)original["connection"] is > 0 && (int?)final["connection"] == (int?)original["connection"] &&
        (int?)original["pid"] is > 0 && (int?)final["pid"] == (int?)original["pid"] &&
        (long?)original["started"] is > 0 && (long?)final["started"] == (long?)original["started"] &&
        (int?)original["agentPid"] is > 0 && (int?)final["agentPid"] == (int?)original["agentPid"] &&
        (long?)original["agentStarted"] is > 0 && (long?)final["agentStarted"] == (long?)original["agentStarted"];

    public static string Root(string launch)
    {
        if (!Guid.TryParseExact(launch, "N", out var id) || id == Guid.Empty)
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        return Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Temp", $"MQVirtualDesktop-sample-{id:N}"));
    }

    public static string SampleName(string launch, bool sheet) =>
        "MQVDsample" + Guid.ParseExact(launch, "N").ToString("N")[..10] + (sheet ? ".xlsx" : ".docx");

    public const string BrowserOptions = "--no-default-browser-check --disable-extensions --disable-sync " +
        "--disable-background-networking --disable-component-update --disable-default-apps --no-pings " +
        "--host-resolver-rules=\"MAP * ~NOTFOUND\"";

    // 只包含自造输入、无外链。由网页事件更新标题，便于从另一条窗口观察核对动作是否生效。
    internal static string BrowserPage(string key) => Page.Replace("TOKEN", key, StringComparison.Ordinal);
    internal static string WorkspaceExport(string key) => key + ",,0,19.154.199.255";
    const string Page = """
        <!doctype html><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'">
        <title>MQVD ready</title>
        <style>body{margin:40px;font:18px sans-serif} button,input{padding:12px;font-size:20px}
        canvas{display:block;margin-top:20px;background:#cdf}#items{margin-top:20px;width:380px;height:120px;overflow:auto}</style>
        <input aria-label="Sample field" autocomplete="off" id="entry">
        <button id="apply">Apply sample</button><button id="download">Export sample</button>
        <canvas role="img" aria-label="Sample pad" width="380" height="140" id="pad"></canvas>
        <div tabindex="0" role="region" aria-label="Sample list" id="items"><div style="height:2000px">Scrollable</div></div>
        <input aria-label="First part" autocomplete="off" id="first" size="8">
        <input aria-label="Next part" autocomplete="off" id="next" size="8">
        <script>
          const field = document.getElementById('entry'), apply = document.getElementById('apply');
          const pad = document.getElementById('pad'), items = document.getElementById('items');
          let count = 0, start = null, moves = 0;
          const first = document.getElementById("first"), next = document.getElementById("next");
          first.oninput = () => {
            if (first.value.length === 2) {
              next.focus();
              document.title = "MQVD switched";
            }
          };
          next.oninput = () => document.title = "MQVD spill";
          apply.onmousemove = () => document.title = "MQVD hover";
          apply.onclick = () => document.title = "MQVD form " + field.value + " " + (++count);
          items.onscroll = () => document.title = items.scrollTop > 0 ? "MQVD scroll" : "MQVD top";
          pad.onpointerdown = e => { start = e.offsetX; };
          pad.onpointermove = e => {
            if (start != null && e.buttons == 1) { pad.getContext('2d').fillRect(e.offsetX,e.offsetY,5,5); moves++; }
          };
          pad.onpointerup = e => {
            if (start != null && moves > 0 && e.offsetX - start > 50) document.title = "MQVD stroke";
            start = null;
          };
          document.getElementById('download').onclick = () => {
            document.title = "MQVD exporting";
            setTimeout(() => {
              let pixel = "";
              if (count === 0) {
                const ctx = pad.getContext("2d");
                ctx.fillStyle = "#139ac7";
                ctx.fillRect(8, 8, 20, 20);
                pixel = "," + ctx.getImageData(16, 16, 1, 1).data.join(".");
              }
              const a = document.createElement("a");
              a.href = URL.createObjectURL(new Blob(["TOKEN," + field.value + "," + count + pixel], {type:"text/plain"}));
              a.download = "MQVD-TOKEN.txt";
              a.click();
              document.title = "MQVD exported";
            }, 2200);
          };
        </script>
        """;
}
