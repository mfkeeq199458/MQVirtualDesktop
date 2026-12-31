"""默认只做原名 Codex 的离线预检。--live、--model-live 须分别获得实机和模型授权。"""
import argparse
import asyncio as aio
import base64
import ctypes as ct
import itertools
import json
import os
from pathlib import Path
import shutil
import statistics
import struct
import subprocess
import tempfile
import time
import zipfile

if not __debug__:
    raise RuntimeError("Run without -O to enable all safety checks")
parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
for name in ("codex", "app", "sandbox"):
    parser.add_argument(name, type=lambda p: Path(p).resolve(strict=True))
mode = parser.add_mutually_exclusive_group()
mode.add_argument("--check", action="store_true", help="只预检技能、工具定义及对话身份（默认）")
mode.add_argument("--live", action="store_true", help="通过预检后启动测试宿主，执行四对话与断线恢复")
mode.add_argument("--model-live", action="store_true", help="单独授权后用现有登录及隔离的只读参数调用真实模型，仅测试自建窗口")
parser.add_argument("--model", help="只适用于 --model-live，留空使用 Codex 默认模型")
options = parser.parse_args()
if options.model and not options.model_live:
    parser.error("--model 只可配合 --model-live")
codex, app, sandbox = options.codex, options.app, options.sandbox
client = app / "MQVirtualDesktop.exe"
if codex.name.lower() != "codex.exe" or not codex.is_file():
    parser.error("预检需要本机原名 codex.exe")


def isolated_env(home):
    # 限制传给子进程的环境，不继承正在使用的对话、模型密钥或远程宿主。
    keep = {"SYSTEMROOT", "WINDIR", "PATH", "PATHEXT", "COMSPEC", "TEMP", "TMP", "USERPROFILE",
            "LOCALAPPDATA", "APPDATA", "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)",
            "PROGRAMW6432", "HOMEDRIVE", "HOMEPATH", "USERNAME", "USERDOMAIN", "DOTNET_ROOT"}
    env = {k: v for k, v in os.environ.items() if k.upper() in keep}
    env.update(CODEX_HOME=str(home), MQVD_LANGUAGE="en")
    return env


def prepare_home(home, args):
    root = Path(__file__).resolve().parents[2]
    archive = app / "MQVirtualDesktop-skill.zip"
    files = ["mqvirtualdesktop/SKILL.md", "mqvirtualdesktop/agents/openai.yaml"]
    if not archive.exists() and app == root / "build" / "MQVirtualDesktop":
        # 一键编译不生成发布包。仅本地构建使用仓库配套技能。
        for name in files:
            target = home / "skills" / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(root / "skills" / name, target)
    else:
        with zipfile.ZipFile(archive) as bundle:
            if sorted(bundle.namelist()) != files:
                raise ValueError("Unexpected packaged skill")
            bundle.extractall(home / "skills")
    # 只直调 app-server 的本地方法。即使误发模型请求，也会因协议不受支持而失败。
    settings = f"""model_provider="offline"
model="local"
check_for_update_on_startup=false
[features]
plugins=false
apps=false
external_agent_memory_import=false
[analytics]
enabled=false
[model_providers.offline]
name="offline"
base_url="offline://mqvd/no-model"
wire_api="responses"
request_max_retries=0
stream_max_retries=0
[mcp_servers.mqvirtualdesktop]
command={json.dumps(str(client), ensure_ascii=False)}
args={json.dumps(args)}
env={{ MQVD_LANGUAGE="en" }}
required=true
"""
    (home / "config.toml").write_text(settings, encoding="utf8")


class AppServer:
    async def start(self, directory):
        self.process = await aio.create_subprocess_exec(
            codex, "app-server", cwd=directory, env=isolated_env(directory),
            stdin=aio.subprocess.PIPE, stdout=aio.subprocess.PIPE,
            stderr=aio.subprocess.DEVNULL, limit=16*1024*1024)
        self.pending = {}
        self.ids = itertools.count(1)
        self.reader = aio.create_task(self.receive())
        try:
            await self.rpc("initialize", clientInfo=dict(name="test", version="1"),
                           capabilities=dict(experimentalApi=True))
            self.process.stdin.write(b'{"method":"initialized"}\n')
        except BaseException:
            await self.close()
            raise

    async def receive(self):
        try:
            while line := await self.process.stdout.readline():
                msg = json.loads(line)
                if "method" in msg:
                    continue
                f = self.pending.pop(msg.get("id"), None)
                if f and not f.done():
                    f.set_result(msg)
        finally:
            for future in self.pending.values():
                if not future.done():
                    future.set_exception(ConnectionError("Codex app-server closed"))

    async def rpc(self, method, **params):
        i = next(self.ids)
        self.pending[i] = future = aio.get_running_loop().create_future()
        try:
            self.process.stdin.write((json.dumps(dict(method=method, id=i, params=params)) + "\n").encode())
            await self.process.stdin.drain()
            r = await aio.wait_for(future, 65)
        finally:
            self.pending.pop(i, None)
        if "error" in r:
            raise RuntimeError(r["error"])
        return r["result"]

    async def close(self):
        if self.process.returncode is None:
            self.process.stdin.close()
            try:
                await aio.wait_for(self.process.wait(), 20)
            except TimeoutError:
                self.process.kill()  # 仅回收本脚本创建且未退出的 app-server。
                await self.process.wait()
                raise
        await self.reader

    async def call(self, thread, tool, *, denied=None, meta=None, **args):
        response = await self.rpc("mcpServer/tool/call", threadId=thread, server="mqvirtualdesktop",
                                  tool=tool, arguments=args, _meta=meta)
        item = response["content"][0]
        if denied:
            assert response.get("isError") and denied in item["text"], (tool, "expected refusal", denied)
            return
        if response.get("isError"):
            raise RuntimeError((tool, item["text"]))
        if tool == "screenshot":
            return base64.b64decode(item["data"])
        result = json.loads(item["text"])
        if tool == "inspect" and args.get("includeScreenshot"):
            metadata = result["screenshot"]
            assert len(response["content"]) == 2 and "png" not in metadata
            image = response["content"][1]
            assert image["type"] == "image" and image["mimeType"] == "image/png"
            assert struct.unpack(">II", base64.b64decode(image["data"])[16:24]) == (metadata["width"], metadata["height"])
        else:
            assert len(response["content"]) == 1
        return result


def status():
    output = subprocess.check_output([client, "status"], encoding="utf8", timeout=8, stderr=subprocess.DEVNULL).splitlines()
    return json.loads(output[0]), json.loads("".join(output[1:])) if len(output) > 1 else {}


def check_mask(frames, bounds):
    # 在内存中解析自有窗口的三帧 PNG，只返回取样断言结果，不保存图片。
    check = r"""
    $ErrorActionPreference = 'Stop'
    Add-Type -AssemblyName System.Drawing
    $x,$y = ([Console]::ReadLine() -split ' ') -as [int[]]
    $mask = [Drawing.Color]::FromArgb(25,35,52).ToArgb()
    foreach ($covered in $false,$true,$false) {
        $data = [IO.MemoryStream]::new([Convert]::FromBase64String([Console]::ReadLine()))
        $image = [Drawing.Bitmap]::new($data)
        try {
            if ($image.Width -ne 1440 -or $image.Height -ne 900) { throw 'size' }
            if ($image.GetPixel(0, 0).ToArgb() -ne $mask) { throw 'background' }
            foreach ($dx in 100,120,140) {
                foreach ($dy in 140,150,160) {
                    $masked = $image.GetPixel($x + $dx, $y + $dy).ToArgb() -eq $mask
                    if ($covered -ne $masked) { throw 'occlusion' }
                }
            }
        } finally { $image.Dispose(); $data.Dispose() }
    }
    """
    data = f"{bounds['x']} {bounds['y']}\n".encode() + b"".join(base64.b64encode(f) + b"\n" for f in frames)
    subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command", check], input=data, check=True, timeout=15)


async def check_codex(directory):
    # 只走 stdio，不提交模型回合。正式入口必须认可原名父进程和对话，再拒绝缺少后台的请求。
    prepare_home(directory, ["mcp"])
    srv = AppServer()
    await srv.start(directory)
    try:
        listing = await srv.rpc("skills/list", cwds=[str(directory)], forceReload=True)
        matches = [s for d in listing["data"] for s in d["skills"] if s["name"] == "mqvirtualdesktop"]
        if (len(matches) != 1 or not matches[0]["enabled"]
                or Path(matches[0]["path"]).resolve() != directory / "skills/mqvirtualdesktop/SKILL.md"):
            raise RuntimeError("Codex 未发现本次解压的技能")
        start = await srv.rpc("thread/start", cwd=str(directory), ephemeral=True, sandbox="read-only",
                              allowProviderModelFallback=False)
        thread = start["thread"]["id"]
        result = await srv.rpc("mcpServerStatus/list", threadId=thread, serverName="mqvirtualdesktop",
                               detail="toolsAndAuthOnly")
        entries = result["data"]
        if (len(entries) != 1 or entries[0]["name"] != "mqvirtualdesktop" or result.get("nextCursor")
                or entries[0].get("runtimeStatus") != "connected" or entries[0].get("toolsError")
                or entries[0].get("httpUrl") or entries[0].get("httpOrigin")):
            raise RuntimeError("未找到唯一且完整的本机 MQ 虚拟桌面 stdio 工具清单")

        # 对照同一程序的原始 tools/list，核对 Codex 实际获得的说明、约束与注解。
        messages = [
            dict(jsonrpc="2.0", id=1, method="initialize", params=dict(protocolVersion="2025-06-18")),
            dict(jsonrpc="2.0", method="notifications/initialized"),
            dict(jsonrpc="2.0", id=2, method="tools/list"),
        ]
        raw = subprocess.run([client, "mcp"], cwd=directory, env=isolated_env(directory),
                             input=("\n".join(map(json.dumps, messages)) + "\n").encode(), timeout=10,
                             stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=True)
        hello, tools = map(json.loads, raw.stdout.splitlines())
        info = hello["result"]["serverInfo"]
        exported = tools["result"]["tools"]
        catalog = {tool["name"]: tool for tool in exported}
        if (hello["id"] != 1 or tools["id"] != 2 or info["name"] != "mqvirtualdesktop"
                or info["version"] != entries[0]["serverInfo"]["version"]
                or len(catalog) != 25 or len(exported) != 25 or catalog != entries[0]["tools"]):
            raise RuntimeError("Codex 接收的工具定义与程序导出的 25 项不一致")
        environment = await srv.call(thread, "status")
        assert environment["ready"] is False and environment["state"] and environment["next"]
        assert set(environment) == {"state", "ready", "next", "warning"}
        await srv.call(thread, "list_windows", denied="appropriate background session")
        print("Original Codex stdio OK: skill, 25 exact tool definitions, thread binding, no-session guard")
    finally:
        await srv.close()


def verified_model_trace(trace, stamp):
    """只接受本次启动、列窗和观察实际签发的引用。写回执不能代替后续独立读取。"""
    pid = window = editor = None
    inspected = written = readback = False
    for name, args, result in trace:
        if not isinstance(args, dict) or not isinstance(result, dict):
            return False
        if name == "launch":
            if pid is not None or args.get("command") != "fixture" or args.get("args") or "folder" in args:
                return False
            pid = result.get("pid")
            if type(pid) is not int or pid <= 0:
                return False
        elif pid is None:
            return False
        elif name == "list_windows":
            rows = result.get("windows")
            if (not isinstance(rows, list) or len(rows) != 1 or not isinstance(rows[0], dict)
                    or type(rows[0].get("pid")) is not int or rows[0]["pid"] != pid or result.get("truncated") is not False):
                return False
            # 重新列窗会作废已有引用。同一进程的新窗口不能证明写入前后是同一个编辑框。
            current = rows[0].get("window")
            if not isinstance(current, str) or not current or (written and current != window):
                return False
            window, editor, inspected = current, None, False
        elif name in ("inspect", "wait"):
            owner, nodes = result.get("window"), result.get("elements")
            if (not window or args.get("window") != window or not isinstance(owner, dict)
                    or type(owner.get("pid")) is not int or owner["pid"] != pid
                    or not isinstance(nodes, list) or not all(isinstance(n, dict) for n in nodes)):
                return False
            fields = [n for n in nodes if n.get("role") == "Edit" and n.get("automationId") == "editor"]
            editor = None
            if written:
                readback = (len(fields) == 1 and fields[0].get("valueComplete") is True
                            and fields[0].get("text") == stamp)
            elif len(fields) == 1:
                field = fields[0]
                actions = field.get("actions")
                if field.get("enabled") is True and isinstance(actions, list) and "set_value" in actions:
                    editor = field.get("element")
                    if not isinstance(editor, str) or not editor:
                        return False
                    inspected |= name == "inspect"
        elif name == "element":
            if written or not inspected or not editor or args.get("element") != editor:
                return False
            editor = None
            if args.get("action") == "focus":
                continue
            if args.get("action") != "set_value" or args.get("value") != stamp or result.get("performed") != "set_value" or \
                    result.get("delivery") != "verified" or result.get("verified") is not True:
                return False
            written = True
        else:
            return False
    return written and readback


def check_model_trace():
    field = dict(role="Edit", automationId="editor", enabled=True, element="e1", actions=["set_value"])
    listed = ("list_windows", {}, dict(truncated=False, windows=[dict(pid=7, window="w")]))
    read = ("inspect", dict(window="w"), dict(window=dict(pid=7), elements=[field]))
    write = ("element", dict(element="e1", action="set_value", value="example"),
             dict(performed="set_value", delivery="verified", verified=True))
    complete = dict(field, text="example", valueComplete=True)
    after = ("wait", dict(window="w"), dict(window=dict(pid=7), elements=[complete]))
    launch = ("launch", dict(command="fixture"), dict(pid=7))
    sequence = [launch, listed, read, write, after]
    assert verified_model_trace(sequence, "example")
    other = ("list_windows", {}, dict(truncated=False, windows=[dict(pid=7, window="second")]))
    reread = ("inspect", dict(window="second"), dict(read[2], elements=[dict(field, element="e2")]))
    changed = ("element", dict(write[1], element="e2"), write[2])
    latest = ("inspect", dict(window="second"), after[2])
    assert verified_model_trace([launch, listed, read, other, reread, changed, latest], "example")
    invalid = {
        "missing readback": sequence[:-1],
        "missing launch": sequence[1:],
        "duplicate launch": [launch, *sequence],
        "expired element": [launch, listed, read, listed, write, after],
        "duplicate write": [launch, listed, read, write, write, after],
        "wrong element": [launch, listed, read, changed, after],
        "wrong process": [*sequence[:4], ("wait", after[1], dict(after[2], window=dict(pid=8)))],
        "wrong window": [*sequence[:4], ("wait", dict(window="other"), after[2])],
        "different window after write": [*sequence[:4], other, latest],
        "missing new inspection": [launch, listed, read, other, ("wait", *reread[1:]), changed, latest],
        "truncated value": [*sequence[:4], ("wait", after[1], dict(after[2], elements=[dict(complete, valueComplete=False)]))],
        "unknown length": [*sequence[:4], ("wait", after[1], dict(after[2], elements=[dict(field, text="example")]))],
        "invalid actions": [launch, listed, ("inspect", read[1], dict(read[2], elements=[dict(field, actions="set_value")])),
                            write, after],
        "invalid window row": [launch, ("list_windows", {}, dict(truncated=False, windows=[None])), read, write, after],
        "invalid control row": [*sequence[:4], ("wait", after[1], dict(after[2], elements=[None]))],
        "invalid reference": [launch, listed, ("inspect", read[1], dict(read[2], elements=[dict(field, element=7)])),
                              ("element", dict(write[1], element=7), write[2]), after],
    }
    for reason, trace in invalid.items():
        assert not verified_model_trace(trace, "example"), reason
    assert not verified_model_trace(sequence, "different")
    print("Model trace ownership, stale references, single write and separate readback checks OK")


def run_model(directory, host_pid, launched):
    """登录由原名 Codex 自行使用。只提交合成内容，既不复制登录文件，也不改用户配置或信任列表。"""
    from secrets import token_hex
    stamp = "MQ-" + token_hex(5)
    expected_tools = ["launch", "list_windows", "inspect", "wait", "element"]
    request = (
        "Perform a short integration test only in the provided mqvirtualdesktop MCP test fixture. "
        "Do not use the shell, files, web, other servers, credentials, shortcuts, or external applications. "
        "The sole permitted launch command is the literal fixture, once, with no arguments. "
        "Open that test window, list_windows, inspect its editable field, use element to set the exact "
        f"synthetic marker {stamp} in it once, then read the field back using inspect or wait. "
        "Leave the window open. If the field contains exactly that marker, reply only VERIFIED. "
        "If any tool is unavailable, report BLOCKED and stop."
    )
    directory.mkdir()
    env = isolated_env(os.environ.get("CODEX_HOME", Path.home() / ".codex"))
    for key, value in os.environ.items():
        if key.upper() in {"HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY", "SSL_CERT_FILE"}:
            env[key] = value
    # 仅预先允许本次已授权的五个夹具工具。正式 MCP、命令行权限和用户配置均不变。
    grants = ", ".join(name + '={approval_mode="approve"}' for name in expected_tools)
    server = ("mcp_servers.mqvirtualdesktop={command=" + json.dumps(str(client), ensure_ascii=False) +
              ',args=["verify-codex"],env={MQVD_LANGUAGE="en"},required=true,enabled_tools=' +
              json.dumps(expected_tools) + ",tools={" + grants + "}}")
    command = [codex, "exec", "--ignore-user-config", "--ephemeral", "--skip-git-repo-check",
               "--no-read-memories", "--no-subagents", "--sandbox", "read-only", "--json",
               "--web-search", "disabled", "-c", "project_doc_max_bytes=0", "-c", "check_for_update_on_startup=false",
               "-c", "analytics.enabled=false", "-c", "history.persistence=\"none\"", "-c", server]
    for feature in ("apps", "plugins", "shell_tool", "external_agent_memory_import", "browser_use", "in_app_browser"):
        command.extend(["--disable", feature])
    if options.model:
        command.extend(["--model", options.model])
    start = time.monotonic()
    try:
        process = subprocess.run(command + [request], cwd=directory, env=env, stdin=subprocess.DEVNULL,
                                 stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=210)
    except subprocess.TimeoutExpired as exc:
        # 已收到的启动回执仍用于核实归属，不打印异常中的完整命令和随机标记。
        process = subprocess.CompletedProcess([], 124, exc.stdout or b"", exc.stderr or b"")
    # 无论断言成功与否都不输出事件、标记、日志、参数或模型正文，只输出工具名和固定计数。
    calls, trace, final, extra = [], [], False, False
    for raw in process.stdout.splitlines():
        try:
            event = json.loads(raw)
        except (json.JSONDecodeError, UnicodeDecodeError):
            continue
        if event.get("type") != "item.completed":
            continue
        item = event.get("item", {})
        if item.get("type") == "agent_message":
            final = item.get("text", "").strip() == "VERIFIED"
        if item.get("type") in ("command_execution", "file_change", "web_search"):
            extra = True
        if item.get("type") != "mcp_tool_call":
            continue
        name = item.get("tool")
        if name not in expected_tools or item.get("server") != "mqvirtualdesktop":
            extra = True
            continue
        calls.append(name)
        args = item.get("arguments") or {}
        value = item.get("result") or {}
        if item.get("status") != "completed" or item.get("error") or value.get("isError"):
            extra = True
        # 仅记录固定类别，绝不打印环境、认证信息、输入内容和原始模型事件。
        failure = json.dumps([item.get("error"), value], ensure_ascii=False).lower()
        kinds = ("dedicated codex", "original thread", "only the test window", "appropriate background session",
                 "unsupported", "invalid tool arguments", "approval", "declined", "cancelled", "not allowed",
                 "permission", "tool call failed", "timeout", "sandbox", "refused", "unable to verify")
        print("tool", name, "ok", item.get("status") == "completed", "result", bool(value), "error", bool(item.get("error")),
              "fixture", args.get("command") == "fixture" if name == "launch" else None,
              "categories", [kind for kind in kinds if kind in failure])
        replies = []
        for block in value.get("content", []):
            if block.get("type") != "text":
                continue
            try:
                result = json.loads(block["text"])
            except (KeyError, ValueError):
                continue
            if not isinstance(result, dict):
                continue
            replies.append(result)
            if name == "launch" and type(result.get("pid")) is int and result["pid"] > 0:
                launched.add(result["pid"])
        if len(replies) != 1:
            extra = True
        else:
            trace.append((name, args, replies[0]))
    readback = verified_model_trace(trace, stamp)
    print("Model test", "exit", process.returncode, "elapsed_ms", round((time.monotonic()-start)*1000),
          "tools", calls, "verified", readback, "final", final, "extra", extra)
    if process.returncode or not calls or not readback:
        diagnostics = (process.stderr + process.stdout).lower()
        hints = ("unauthorized", "not authenticated", "permission denied", "model is not supported",
                 "trust", "missing", "invalid", "refused", "timeout", "sandbox", "not found", "error",
                 "mcp client", "disabled", "unsupported", "unknown feature", "rate limit", "usage limit")
        print("Failure categories", [hint for hint in hints if hint.encode() in diagnostics])
    state, info = status()
    assert state.get("testing") and state.get("pid") == host_pid and state["childSession"] == info["session"]
    assert len(launched) == 1 and len(info["tasks"]) == 1
    assert info["tasks"][0]["pids"] == info["tasks"][0]["windowPids"] == str(next(iter(launched)))
    assert calls.count("launch") == 1 and calls[0] == "launch" and "list_windows" in calls
    assert not extra and process.returncode == 0 and readback and final
    print("Live model, one owned window, independent UIA readback and no other tool use OK")


async def run(host, launched):
    for _ in range(210):
        await aio.sleep(.5)
        assert host.poll() is None, "test host exited"
        try:
            state, info = status()
        except (ValueError, subprocess.CalledProcessError):
            continue
        if state.get("pid") == host.pid and state["state"] == "logged-in" and info.get("session"):
            break
    else:
        raise TimeoutError("host")
    assert state["testing"] and state["hostAlive"] and info["capacity"] == 4 and not info["tasks"]
    assert state["parentSession"] != state["childSession"] == info["session"]
    print("Main session", state["parentSession"], "test session", info["session"])
    if options.model_live:
        run_model(root / "synthetic", host.pid, launched)
        return
    # 原名程序必须通过父进程和线程检查，但正式 MCP 仍不能进入测试宿主。
    formal = root / "formal"
    probe = AppServer()
    await probe.start(formal)
    try:
        thread = (await probe.rpc("thread/start", cwd=str(formal), ephemeral=True, allowProviderModelFallback=False))["thread"]["id"]
        await probe.call(thread, "list_windows", denied="appropriate background session")
        assert not status()[1]["tasks"]
        print("Original Codex parent and thread accepted, production/test separation OK")
    finally:
        await probe.close()
    srv = AppServer()
    await srv.start(root)
    try:
        threads = []
        for _ in range(4):
            t = (await srv.rpc("thread/start", cwd=str(root), allowProviderModelFallback=False))["thread"]["id"]
            threads.append(t)
            await srv.rpc("thread/inject_items", threadId=t, items=[
                dict(type="message", role="user", content=[dict(type="input_text", text="fixture")])])
        assert len(set(threads)) == 4
        ids, windows = [], []
        await srv.call(threads[0], "list_windows", denied="Start a task first")
        await srv.call(threads[0], "launch", command="not-a-fixture", denied="Only the test window")
        assert not status()[1]["tasks"]
        for t in threads:
            pid = (await srv.call(t, "launch", command="fixture"))["pid"]
            launched.add(pid)
            owned = (await srv.call(t, "list_windows"))["windows"]
            assert {w["pid"] for w in owned} == {pid}, owned
            windows.append(owned[0])
            ids.append(pid)
        assert len(set(ids)) == 4
        task_info = sorted(status()[1]["tasks"], key=lambda t: t["slot"])
        assert [t["windowPids"] for t in task_info] == list(map(str, ids))
        extra_thread = (await srv.rpc("thread/start", cwd=str(root), allowProviderModelFallback=False))["thread"]["id"]
        await srv.call(extra_thread, "launch", command="fixture", denied="capacity")
        assert len(status()[1]["tasks"]) == 4
        print("Codex threads", len(threads), "fixture PIDs", ids)
        # 在一个区域内往返测试焦点、窗口层次与可见边框，其他区域不得使用这个引用。
        t, first = threads[0], windows[0]
        w, original = first["window"], first["bounds"]
        details = await srv.call(t, "capabilities", probeCapture=True)
        assert details["activeProcesses"] >= 1 and details["slot"] == 1 and details["capacity"] == 4
        assert details["inputDesktopReady"] and details["captureAvailable"] and not details["deliveryVerified"]
        assert (details["width"], details["height"]) == (1440, 900)
        await srv.call(threads[1], "window", action="focus", window=w, denied="expired window reference")
        for action in ("raise", "focus"):
            result = await srv.call(t, "window", action=action, window=w)
            assert result["pid"] == ids[0] and result["performed"] == action
            if action == "focus":
                assert result["foreground"]
        target = dict(x=86, y=98, width=648, height=394)
        moved = await srv.call(t, "window", action="set_bounds", window=w, **target)
        assert moved["bounds"] == target
        fitted = await srv.call(t, "window", action="fit", window=w)
        assert fitted["bounds"] == dict(x=0, y=0, width=1440, height=900)
        restored = await srv.call(t, "window", action="set_bounds", window=w, **original)
        assert restored["bounds"] == original
        await srv.call(t, "window", action="set_bounds", window=w, x=1439, y=0, width=5, height=30,
                       denied="rectangle must fit")
        crop = await srv.call(t, "screenshot", x=0, y=0, width=83, height=35)
        assert struct.unpack(">II", crop[16:24]) == (83, 35)
        await srv.call(t, "screenshot", x=0, y=898, width=3, height=4, denied="rectangle must fit")
        stable = await srv.call(t, "wait_stable", x=0, y=0, width=4, height=4)
        assert stable["stable"] and stable["samples"] >= 3
        limited = await srv.call(t, "inspect", window=w, maxDepth=0, maxElements=1, maxTextChars=0)
        assert len(limited["elements"]) == 1 and limited["truncated"] and "text" not in limited["elements"][0]
        picture = await srv.call(t, "inspect", window=w, includeScreenshot=True)
        assert all(picture["screenshot"][key] == original[key] for key in original)
        assert 0 < picture["expiresInMs"] <= 90000
        assert not (await srv.call(t, "list_windows", pid=ids[1]))["windows"]
        by_title = await srv.call(t, "list_windows", pid=ids[0], query=first["title"].swapcase())
        assert [item["pid"] for item in by_title["windows"]] == [ids[0]]
        by_process = await srv.call(t, "list_windows", query="mqvirtualdesktop.host")
        assert len(by_process["windows"]) == 1 and by_process["windows"][0]["pid"] == ids[0]
        print("Filtered window list, task isolation and observed-window screenshot OK")
        await srv.call(t, "list_windows", offset=256)
        await srv.call(t, "inspect", window=w, denied="expired window reference")
        page = await srv.call(t, "list_windows")
        assert not page["truncated"] and len(page["windows"]) == 1
        windows[0] = page["windows"][0]
        assert windows[0]["window"] != w
        print("Readiness, window actions, crop, stability, bounded observation and paging OK")
        elapsed = [[] for _ in threads]
        texts = [""] * 4

        async def exercise(i):
            t, w = threads[i], windows[i]["window"]
            await srv.call(t, "inspect", window=windows[i-1]["window"], denied="expired window reference",
                           meta={"threadId": threads[i-1]})
            for j in range(12):
                begin = time.monotonic()
                text = f"区域{i+1}第{j+1}轮"
                texts[i] += text
                await srv.call(t, "key", keys="ctrl+end")
                typed = await srv.call(t, "type", text=text)
                assert typed["submitted"] == len(text) and not typed["deliveryVerified"]
                obs = await srv.call(t, "wait", window=w, text=texts[i], timeout=5000)
                assert any(e.get("text") == texts[i] for e in obs["elements"] if e["role"] == "Edit")
                await srv.call(t, "clipboard_write", text=text)
                assert (await srv.call(t, "clipboard_read"))["text"] == text
                png = await srv.call(t, "screenshot")
                assert struct.unpack(">II", png[16:24]) == (1440, 900)
                elapsed[i].append(round(1000*(time.monotonic()-begin)))
                if j in (0, 5, 11):
                    print("area", i+1, "round", j+1)
        await aio.gather(*(exercise(i) for i in range(4)))
        print("median/max ms", [(statistics.median(a), max(a)) for a in elapsed])
        print("working set KiB", subprocess.check_output(
            ["pwsh", "-NoProfile", "-Command", f"Get-Process -Id {','.join(map(str, ids))} | ForEach-Object {{[int]($_.WorkingSet64 / 1KB)}}"],
            text=True).split())
        # 验证中文、辅助平面文字和较长文本的逐字读回。只检查当前任务的内存活动摘要。
        t, w = threads[2], windows[2]["window"]
        extra_text = "测试😀𠮷" * 70
        typed = await srv.call(t, "type", text=extra_text)
        assert typed["submitted"] == len(extra_text)
        texts[2] += extra_text
        obs = await srv.call(t, "wait", window=w, text=texts[2], timeout=5000)
        assert any(e.get("text") == texts[2] for e in obs["elements"] if e["role"] == "Edit")
        history = (await srv.call(t, "capabilities"))["recent"]
        assert len(history) == 8 and history[-1]["operation"] == "wait"
        assert all(set(e) == {"operation", "manual", "completed", "elapsedMs", "route"} for e in history)
        assert "测试" not in json.dumps(history, ensure_ascii=False)
        box = windows[2]["bounds"]
        scroll = await srv.call(t, "scroll", x=box["x"]+80, y=box["y"]+120, amount=1, waitStable=True)
        assert scroll["route"] == "real" and scroll["settle"]["samples"] >= 1
        print("Unicode, bounded activity history and post-scroll observation OK")
        # 同时请求拖动和键入。检查另一区域在弹窗和 UI 线程挂起时仍能观察。
        box = windows[0]["bounds"]
        x, y = box["x"]+80, box["y"]+100
        await aio.gather(srv.call(threads[0], "drag", path=[[x,y],[x+16,y+15]]),
                         srv.call(threads[1], "type", text="并行"))
        texts[1] += "并行"
        for key, title in [("f9", "MQVirtualDesktop Modal"), ("f10", "MQVirtualDesktop Busy")]:
            await srv.call(threads[0], "key", keys=key)
            await aio.sleep(.35)
            items = (await srv.call(threads[0], "list_windows"))["windows"]
            assert any(w["title"] == title for w in items), items
            if title == "MQVirtualDesktop Modal":
                dialog = next(w for w in items if w["title"] == title)
                obs = await srv.call(threads[0], "inspect", window=dialog["window"])
                assert any(e.get("name") == title for e in obs["elements"])
                await srv.call(threads[1], "inspect", window=dialog["window"], denied="expired window reference")
                print("Owned dialog inspected and foreign reference rejected")
            else:
                busy_window = next(w for w in items if w["title"] == title)
                stalled = aio.create_task(srv.call(threads[0], "wait", window=busy_window["window"],
                                          name="nonexistent", timeout=700, denied="condition was not met"))
            before = time.monotonic()
            assert await srv.call(threads[1], "screenshot")
            assert await srv.call(threads[2], "inspect", window=windows[2]["window"])
            if title == "MQVirtualDesktop Busy":
                await stalled
            assert time.monotonic()-before < 4
            await aio.sleep(5)
            if title == "MQVirtualDesktop Busy":
                recovered = await srv.call(threads[0], "inspect", window=busy_window["window"])
                assert recovered["window"]["pid"] == ids[0]
                print("Timed observation, concurrent reads and worker recovery OK")
        before_launch = next(t for t in status()[1]["tasks"] if t["pids"] == str(ids[3]))
        extra = await srv.call(threads[3], "launch", command="fixture-second")
        launched.add(extra["pid"])
        after_launch = next(t for t in status()[1]["tasks"] if t["key"] == before_launch["key"])
        assert after_launch["version"] != before_launch["version"], "stale force-end approval still valid"
        assert extra["note"] and extra["pid"] not in ids
        assert {w["pid"] for w in (await srv.call(threads[3], "list_windows"))["windows"]} == {ids[3]}
        forwarded = (await srv.call(threads[0], "list_windows"))["windows"]
        assert any(w["pid"] == ids[0] and w["title"] == "MQVirtualDesktop Forwarded" for w in forwarded)
        assert status()[1]["inputReleased"]
        print("drag, typing, modal, hang, single instance forwarding and input release OK")
        # 同一对话仍在线时，第二个服务不能取得任务。
        other = AppServer()
        await other.start(root)
        try:
            try:
                await other.rpc("thread/resume", threadId=threads[0])
            except RuntimeError as error:
                if "already has an active writer" not in str(error):
                    raise
                print("Codex rejected concurrent writer")
            else:
                await other.call(threads[0], "type", text="不得写入", denied="still active")
        finally:
            await other.close()
        print("duplicate connection rejected")
        # 重启整个 app-server，强制更换 MCP 进程和管道。
        await srv.close()
        for _ in range(30):
            detached = status()[1]["tasks"]
            if len(detached) == 4 and all(t["detached"] for t in detached):
                break
            await aio.sleep(.1)
        else:
            raise RuntimeError("Disconnect did not retain four detached tasks")
        # 缺少最后一个窗口的启动记录时，必须在关闭任何任务之前整体拒绝。
        incomplete = subprocess.run([client, "verify-end", str(host.pid), *map(str, sorted(launched - {ids[-1]}))],
                                    capture_output=True, timeout=12)
        assert incomplete.returncode == 1 and b"matched to this test run" in incomplete.stderr
        assert {t["key"] for t in status()[1]["tasks"]} == {t["key"] for t in detached}
        print("Incomplete process list rejected, all four tasks retained")
        await srv.start(root)
        for t in threads:
            assert (await srv.rpc("thread/resume", threadId=t))["thread"]["id"] == t
        for i, t in enumerate(threads):
            await srv.call(t, "type", text="不得提交", denied="list_windows")
            owned = (await srv.call(t, "list_windows"))["windows"]
            assert {w["pid"] for w in owned} == {ids[i]}
            await srv.call(t, "type", text="未检查不得提交", denied="inspect")
            await srv.call(t, "inspect", window=windows[i]["window"], denied="expired window reference")
            assert await srv.call(t, "screenshot")
            await srv.call(t, "clipboard_write", text="未检查不得写入", denied="inspect")
            obs = await srv.call(t, "inspect", window=owned[0]["window"])
            edit = next(e for e in obs["elements"] if e["role"]=="Edit")
            assert edit["text"] == texts[i], (i, edit["text"], texts[i])
            await srv.call(t, "element", element=edit["element"], action="focus")
            await srv.call(t, "key", keys="ctrl+end")
            await srv.call(t, "type", text="恢复")
            await aio.sleep(.2)
            obs = await srv.call(t, "inspect", window=owned[0]["window"])
            assert any(e.get("text") == texts[i]+"恢复" for e in obs["elements"]), (i, [e.get("text") for e in obs["elements"]])
        reconnected = status()[1]["tasks"]
        old_versions = {t["key"]: t["version"] for t in detached}
        assert {t["key"] for t in reconnected} == set(old_versions)
        assert all(not t["detached"] and t["required"] is None for t in reconnected)
        assert all(t["version"] != old_versions[t["key"]] for t in reconnected)
        print("reconnected 4/4")
        # F8 在第一任务窗口上显示第二任务的跨作业弹窗。只允许第一任务看到遮罩。
        first = (await srv.call(threads[0], "list_windows"))["windows"][0]
        assert first["pid"] == ids[0]
        frames = [await srv.call(threads[0], "screenshot")]
        await srv.call(threads[1], "key", keys="f8")
        await aio.sleep(.3)
        await srv.call(threads[1], "list_windows", denied="unverified owner")
        frames.append(await srv.call(threads[0], "screenshot"))
        await aio.sleep(2)
        frames.append(await srv.call(threads[0], "screenshot"))
        check_mask(frames, first["bounds"])
        print("Screenshot background and cross-job occlusion mask OK")
    finally:
        await srv.close()


with tempfile.TemporaryDirectory(dir=sandbox, prefix="codex-") as folder:
    root = Path(folder)
    os.environ["MQVD_LANGUAGE"] = "en"
    check_model_trace()
    aio.run(check_codex(root / "formal"))
    if not (options.live or options.model_live):
        print("Preflight complete. No test host or model call.")
        raise SystemExit(0)
    prepare_home(root, ["verify-codex"])
    subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-File",
                    Path(__file__).resolve().parents[1] / "scripts" / "Test-MQVirtualDesktopIdle.ps1"], check=True, timeout=20)

    # 主会话只读写本进程创建的隐藏窗口。失败时也不接管已有会话。
    user = ct.windll.user32
    user.CreateWindowExW.restype = ct.c_void_p
    hwnd = ct.c_void_p(user.CreateWindowExW(0, "STATIC", "MQVirtualDesktop-marker", 0, 0, 0, 1, 1, 0, 0, 0, 0))
    assert hwnd.value
    launched = set()
    try:
        host = subprocess.Popen([app / "MQVirtualDesktop.Host.exe", "test-host"])
        try:
            aio.run(run(host, launched))
        finally:
            if host.poll() is None:
                end_timeout = 160 if os.environ.get("MQVD_TEST_WAIT_SIGNOUT") == "1" else 50
                subprocess.run([client, "verify-end", str(host.pid), *map(str, sorted(launched))], check=True, timeout=end_timeout)
            assert host.wait(5) == 0
            print("shutdown OK")
    finally:
        # 注销保护拒绝结束会话时，仍须复核自建标记并移除临时配置。
        try:
            buf = ct.create_unicode_buffer(64)
            user.GetWindowTextW(hwnd, buf, len(buf))
            assert buf.value == "MQVirtualDesktop-marker"
            print("marker OK")
        finally:
            user.DestroyWindow(hwnd)
