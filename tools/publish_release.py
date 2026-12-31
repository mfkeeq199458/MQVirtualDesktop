"""GitHub Actions 的版本检查、校验和与发布。手动和定时事件只允许操作 nightly。"""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from datetime import datetime, timedelta, timezone
from xml.etree import ElementTree

env = os.environ
repo = env["GITHUB_REPOSITORY"]
sha = env["GITHUB_SHA"]
ref = env["GITHUB_REF"]
event = env["GITHUB_EVENT_NAME"]
base = ElementTree.parse("src/Directory.Build.props").findtext("PropertyGroup/Version")
stable = event == "push"
tag = base if stable else "nightly"
url = f"https://github.com/{repo}"
assets = Path("dist/assets")


def check(condition, message):
    if not condition:
        raise SystemExit(message)


def run(*args, data=None):
    return subprocess.run(args, input=data, text=True, encoding="utf-8", check=True,
                          stdout=subprocess.PIPE).stdout.strip()


def api(endpoint, method="GET", **body):
    args = ["gh", "api", f"repos/{repo}/{endpoint}", "-X", method]
    if body:
        args.extend(["--input", "-"])
    result = run(*args, data=json.dumps(body) if body else None)
    return json.loads(result) if result else None


def latest_stable():
    # 新仓库可能只有预览版或发布中的草稿。查询失败时仍应中止发布。
    releases = api("releases?per_page=100")
    if len(releases) < 100 and not any(not r["draft"] and not r["prerelease"] for r in releases):
        return None
    return api("releases/latest")["tag_name"]


def validate():
    check(re.fullmatch(r"(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)", base), "Invalid version")
    check(run("git", "rev-parse", "HEAD") == sha, "Unexpected checkout")
    if stable:
        check(ref == "refs/tags/" + base, "Expected a matching version tag")
        check(api("git/ref/tags/" + base)["object"]["sha"] == run("git", "rev-parse", ref), "Tag moved")
        run("git", "merge-base", "--is-ancestor", sha, "origin/main")
        latest = latest_stable()
        if latest:
            check(tuple(map(int, base.split("."))) > tuple(map(int, latest.split("."))), "Not a new version")
    else:
        check(event in ("schedule", "workflow_dispatch") and ref == "refs/heads/main", "Only main can run nightly")
        check(api("git/ref/heads/main")["object"]["sha"] == sha, "main changed; run again on the latest commit")


def plan():
    validate()
    version = base
    if not stable:
        if event == "schedule" and run("git", "tag", "--points-at", sha, "--list", "nightly"):
            release = api("releases/tags/nightly")
            if release["prerelease"] and len(release["assets"]) == 3 and f"<!-- build:{sha} -->" in release["body"]:
                print("No changes since the last verified nightly.")
                return
        date = datetime.now(timezone(timedelta(hours=8))).strftime("%Y%m%d")
        version += f"-nightly.{date}.{env['GITHUB_RUN_NUMBER']}.{env['GITHUB_RUN_ATTEMPT']}"
    print(version)
    with open(env["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"version={version}", file=output)


def version_notes(version):
    text = Path("CHANGELOG.md").read_text(encoding="utf-8")
    sections = re.split(r"^## ", text, flags=re.MULTILINE)[1:]
    matches = [s.partition("\n")[2].strip() for s in sections if s.partition("\n")[0].strip() == version]
    check(len(matches) == 1 and matches[0], f"Missing or duplicate release notes for {version}")
    return matches[0]


def notes(version, previous):
    last = previous or latest_stable()
    compare = f"[完整对比 / Compare]({url}/compare/{last}...{sha}) · " if last else ""
    suffix = "正式版 / Stable" if stable else "每夜预览版 / Nightly preview"
    summary = version_notes(version) if stable else "预览版功能可能继续调整。 / Preview features may change."
    return f"""**{suffix} · {version}**

Windows x64 · .NET 10 Desktop Runtime 已内置 / included

- 下载 MQVirtualDesktop-{version}-win-x64.zip，完整解压后运行 MQVirtualDesktop.Host.exe。请先保存主桌面的工作。子会话共享账户和文件，远控可能断开。
- Extract the complete Windows ZIP and run MQVirtualDesktop.Host.exe. Save your work first. Sessions share the account and files, and remote access may disconnect.
- 需要 Windows 子会话和本机 RDP ActiveX / Requires Windows child sessions and local RDP ActiveX.
- [中文说明]({url}/blob/{sha}/使用说明.md) · [English guide]({url}/blob/{sha}/UserGuide.md) · [MIT + NO CLAUDE]({url}/blob/{sha}/LICENSE)

{summary}

[历次版本更新 / Release notes]({url}/blob/{sha}/CHANGELOG.md) · {compare}[构建 / Build]({url}/actions/runs/{env['GITHUB_RUN_ID']})

请根据附件中的 SHA256 清单校验两个压缩包。 / Check both archives against the attached SHA256 manifest.
<!-- build:{sha} -->"""


def publish():
    validate()
    version = env["BUILD_VERSION"]
    if stable:
        check(version == base, "Incorrect release version")
    else:
        # 仅重试发布作业时，产物版本来自同一个 run 内已成功的构建尝试。
        expected = re.escape(base) + r"-nightly\.\d{8}\." + env["GITHUB_RUN_NUMBER"] + r"\.\d+"
        check(re.fullmatch(expected, version), "Incorrect nightly version")
    files = [assets / f"MQVirtualDesktop-{version}-{kind}.zip" for kind in ("source", "win-x64")]
    manifest = assets / "SHA256SUMS.txt"
    check(set(assets.iterdir()) == set(files + [manifest]), "Unexpected files")
    hashes = {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in files}
    check(manifest.read_text().splitlines() == [f"{h.upper()}  {n}" for n, h in hashes.items()], "Bad checksums")
    if not stable:
        manifest = manifest.rename(assets / f"SHA256SUMS-{version}.txt")
    files.append(manifest)
    hashes[manifest.name] = hashlib.sha256(manifest.read_bytes()).hexdigest()

    old = None
    previous = None
    if not stable and run("git", "tag", "--list", "nightly"):
        old = api("releases/tags/nightly")
        previous = run("git", "rev-parse", "refs/tags/nightly")
        check(old["prerelease"] and old["tag_name"] == "nightly" and not old["immutable"]
              and f"<!-- build:{previous} -->" in old["body"], "Not a managed nightly")
    body = notes(version, previous)
    title = f"MQ Virtual Desktop {version}"
    if old:
        rid = old["id"]
        run("gh", "release", "upload", tag, *map(str, files))
    else:
        draft = api("releases", "POST", tag_name=tag, name=title, body=body, draft=True,
                    target_commitish=sha, prerelease=not stable)
        rid = draft["id"]
        for path in files:
            run("gh", "api", draft["upload_url"].split("{")[0] + "?name=" + path.name,
                "-H", "Content-Type: application/octet-stream", "--input", str(path))
    release = api(f"releases/{rid}")
    check(release["tag_name"] == tag and release["prerelease"] == (not stable), "Release changed")
    remote = {a["name"]: a for a in release["assets"]}
    for name, digest in hashes.items():
        check(remote[name]["state"] == "uploaded" and remote[name]["digest"] == "sha256:" + digest, name)
    validate()
    if old and previous != sha:
        api("git/refs/tags/nightly", "PATCH", sha=sha, force=True)
    try:
        result = api(f"releases/{rid}", "PATCH", name=title, body=body, draft=False,
                     prerelease=not stable, make_latest="true" if stable else "false")
    except Exception:
        # 写入结果不明时先读回，避免重复发布或错误地移动标签。
        result = api(f"releases/{rid}")
        if old and result["body"] == old["body"] and previous != sha:
            api("git/refs/tags/nightly", "PATCH", sha=previous, force=True)
        if result["draft"] or result["body"] != body:
            raise
    print(result["html_url"])
    if old:
        for asset in old["assets"]:
            if re.fullmatch(r"(MQVirtualDesktop-|SHA256SUMS-)\d+\.\d+\.\d+-nightly\.\d{8}\.\d+\.\d+(-(source|win-x64)\.zip|\.txt)", asset["name"]):
                api(f"releases/assets/{asset['id']}", "DELETE")


if __name__ == "__main__":
    {"plan": plan, "publish": publish}[sys.argv[1]]()
