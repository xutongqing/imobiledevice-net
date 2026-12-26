"""Promote an already validated bundle. Only the tag job receives a write token."""

import base64
import hashlib
import json
import os
import subprocess
import tempfile
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

from release_bundle import PACKAGES, digest, validate


def output(*args):
    return subprocess.check_output(args, text=True).strip()


def release_notes(version, sha, repo):
    url = f"https://github.com/{repo}"
    previous = output("git", "describe", "--tags", "--match", "v[0-9]*", "--abbrev=0", sha + "^") \
        if output("git", "tag", "--merged", sha + "^", "-l", "v[0-9]*") else None
    if previous:
        changes = (f"[与 {previous} 的完整差异]({url}/compare/{previous}...v{version})\n\n"
                   + output("git", "log", "-20", "--no-merges", "--format=- %s (%h)",
                            f"{previous}..{sha}").replace("@", "@\u200b"))
    else:
        changes = """首次提供 Windows x64、Linux x64 的自包含命令行工具和五个 NuGet 包。

- 支持 USB 与 Wi-Fi 设备识别、配对、文件管理和应用管理。
- 提供屏幕采集、开发者服务、备份和离线数据处理接口。
- 改进多设备选择、中断后的重连、备份保护和媒体输出检查。"""
    warning = ("\n\n**预发布版本**。真机覆盖仍有限，尤其是完整备份、恢复和应用安装。"
               "请先在测试设备上验证，并保留独立备份。" if "-" in version else "")
    return f"""## 更新内容

{changes}{warning}

## 下载与安装

| 系统 | 文件 |
| --- | --- |
| Windows x64 | `win-x64.zip` |
| Linux x64 | `linux-x64.zip` |

校验 `SHA256SUMS.txt` 后解压整个 ZIP。两个命令行工具自带 .NET 运行时。
运行 `imobiledevice/imobiledevice --help` 或 `imobile-collect/imobile-collect --help`，Windows 使用对应的 .exe 文件。
设备驱动、USB 服务和 FFmpeg 等要求见[使用说明]({url}/blob/{sha}/docs/downloads.md)。

.NET 开发者可以直接下载附件中的 NuGet 包。将包放在 ./feed 后运行
`dotnet add package iMobileDevice.Managed --version {version} --source ./feed`。
也可使用已授权的 GitHub Packages 包源。

[源代码]({url}/tree/{sha}) · [许可证]({url}/blob/{sha}/LICENSE.txt)
"""


def registry_get(url):
    if not url.startswith("https://nuget.pkg.github.com/"):
        raise ValueError("Unexpected NuGet endpoint")
    credentials = os.environ["GITHUB_ACTOR"] + ":" + os.environ["GH_TOKEN"]
    req = Request(url)
    req.add_unredirected_header("Authorization", "Basic " + base64.b64encode(credentials.encode()).decode())
    return urlopen(req, timeout=60)


def verify_remote(url, expected):
    for delay in (0, 3, 6, 12, 24):
        time.sleep(delay)
        try:
            with registry_get(url) as response:
                hasher = hashlib.sha256()
                for chunk in iter(lambda: response.read(1024 * 1024), b""):
                    hasher.update(chunk)
                actual = hasher.hexdigest()
            if actual != expected:
                raise ValueError(f"Published package differs from the candidate: {url}")
            return
        except HTTPError as exc:
            if exc.code not in (404, 429, 502, 503) or delay == 24:
                raise


def publish_packages(root, version, repo):
    index = "https://nuget.pkg.github.com/" + repo.split("/")[0] + "/index.json"
    with registry_get(index) as response:
        resources = json.load(response)["resources"]
    base = next(r["@id"] for r in resources if r["@type"] == "PackageBaseAddress/3.0.0").rstrip("/")
    with tempfile.TemporaryDirectory() as tmp:
        config = Path(tmp) / "NuGet.Config"
        config.write_text('<configuration><packageSources><clear/></packageSources></configuration>')
        # Keep the token out of the checkout, config file and logs.
        subprocess.run(["dotnet", "nuget", "add", "source", index, "-n", "github",
                        "--configfile", str(config)], check=True)
        env = dict(os.environ, NuGetPackageSourceCredentials_github=(
            f"Username={os.environ['GITHUB_ACTOR']};Password={os.environ['GH_TOKEN']}"))
        for name in PACKAGES:
            package = (root / f"{name}.{version}.nupkg").resolve()
            # Running inside tmp isolates this push from any user or repository feed.
            result = subprocess.run(["dotnet", "nuget", "push", str(package), "--source", "github",
                                     "--api-key", os.environ["GH_TOKEN"], "--skip-duplicate"],
                                    cwd=tmp, env=env)
            if result.returncode:
                raise RuntimeError(f"Could not publish {name} to GitHub Packages")
            verify_remote(f"{base}/{name.lower()}/{version}/{package.name.lower()}", digest(package))
            print(f"Verified registry download for {name} {version}", flush=True)


def verify_assets(assets, expected):
    for asset in assets:
        if asset["name"] not in expected or asset.get("digest") != expected[asset["name"]]:
            raise ValueError(f"Refusing to replace release asset {asset['name']}")
    return set(expected) - {asset["name"] for asset in assets}


def get_or_create_release(repo, version, sha):
    tag = "v" + version
    prerelease = "-" in version
    endpoint = f"repos/{repo}/releases"
    releases = json.loads(output("gh", "api", endpoint + "?per_page=100"))
    matches = [item for item in releases if item["tag_name"] == tag]
    if len(matches) > 1:
        raise ValueError(f"Multiple releases match {tag}")
    if matches:
        release = matches[0]
    else:
        # The releases list can lag behind a successful write. Use the POST
        # response and address the draft by ID until it is published.
        payload = dict(tag_name=tag, name=f"iMobileDevice.NET {tag}", target_commitish=sha,
                       body=release_notes(version, sha, repo), draft=True, prerelease=prerelease)
        release = json.loads(subprocess.check_output(
            ["gh", "api", endpoint, "--method", "POST", "--input", "-"],
            input=json.dumps(payload), text=True))
        if not release["draft"]:
            raise ValueError("Expected GitHub to create a draft")
    if release["tag_name"] != tag or release["prerelease"] != prerelease:
        raise ValueError(f"Release {release['id']} does not match {tag} (prerelease={prerelease})")
    print(f"Verified release {release['id']} for {tag}, draft={release['draft']}", flush=True)
    return release


def upload_asset(endpoint, path):
    query = urlencode({"name": path.name})
    with path.open("rb") as stream:
        request = Request(f"https://uploads.github.com/{endpoint}/assets?{query}", data=stream)
        request.add_unredirected_header("Authorization", "Bearer " + os.environ["GH_TOKEN"])
        request.add_header("Content-Type", "application/octet-stream")
        request.add_header("Content-Length", str(path.stat().st_size))
        with urlopen(request, timeout=300) as response:
            return json.load(response)


def verify_tag(repo, tag):
    remote = output("gh", "api", f"repos/{repo}/git/ref/tags/{tag}", "--jq", ".object.sha")
    if remote != output("git", "rev-parse", "refs/tags/" + tag):
        raise ValueError(f"Remote tag {tag} has changed")


def publish():
    repo, sha = os.environ["GITHUB_REPOSITORY"], os.environ["GITHUB_SHA"]
    version = os.environ["IMOBILEDEVICE_VERSION"]
    tag = "v" + version
    if os.environ["GITHUB_EVENT_NAME"] != "push" or os.environ["GITHUB_REF"] != "refs/tags/" + tag:
        raise ValueError("Publishing requires a matching release tag push")
    promote(repo, version, sha)


def promote(repo, version, sha):
    tag = "v" + version
    if output("git", "rev-parse", "refs/tags/" + tag + "^{commit}") != sha or output("git", "rev-parse", "HEAD") != sha:
        raise ValueError("Tag and checked out commit differ")
    subprocess.run(["git", "merge-base", "--is-ancestor", sha, "origin/main"], check=True)
    verify_tag(repo, tag)
    root = Path("release")
    validate(root, version, repo, sha)
    expected = {path.name: "sha256:" + digest(path) for path in root.iterdir()}
    release = get_or_create_release(repo, version, sha)
    endpoint = f"repos/{repo}/releases/{release['id']}"
    missing = verify_assets(release["assets"], expected)
    if missing and not release["draft"]:
        raise ValueError("Published release is missing assets")
    for name in sorted(missing):
        verify_assets([upload_asset(endpoint, root / name)], {name: expected[name]})
        print(f"Verified upload of {name}", flush=True)
    for delay in (0, 2, 5, 10):
        time.sleep(delay)
        assets = json.loads(output("gh", "api", f"{endpoint}/assets"))
        if not verify_assets(assets, expected):
            break
    else:
        raise ValueError("Incomplete GitHub release")
    publish_packages(root, version, repo)
    if release["draft"]:
        verify_tag(repo, tag)
        result = json.loads(output("gh", "api", endpoint, "--method", "PATCH", "-F", "draft=false"))
        if result["draft"] or result["tag_name"] != tag or result["prerelease"] != release["prerelease"]:
            raise ValueError(f"Could not confirm publication of {tag}")
    print(f"Published https://github.com/{repo}/releases/tag/{tag}")


if __name__ == "__main__":
    publish()
