"""Build one self-contained distribution and test the actual ZIP in a clean folder."""

import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

TOOLS = {"imobiledevice": "iMobileDevice.Tools", "imobile-collect": "iMobileDevice.Collect"}


def check_macos_target(path):
    commands = subprocess.check_output(["otool", "-arch", "arm64", "-l", str(path)], text=True)
    target = re.search(r"^\s*minos (\d+)\.(\d+)(?:\.(\d+))?\s*$", commands, re.MULTILINE)
    if not target or tuple(map(int, target.groups("0"))) > (15, 0, 0):
        raise ValueError(f"Missing ARM64 target or requires newer than macOS 15.0: {path}")


def build(rid, version, folder):
    shutil.copytree(Path("artifacts/libimobiledevice") / rid, folder)
    shutil.copytree("licenses", folder / "licenses")
    shutil.copy("LICENSE.txt", folder)
    shutil.copy("docs/downloads.md", folder / "README.md")
    # Record the actual upstream revisions used by this platform, not moving branch URLs.
    sources = []
    for repo in sorted(Path("native-src").iterdir()):
        if (repo / ".git").is_dir():
            rev = subprocess.check_output(["git", "-C", str(repo), "rev-parse", "HEAD"], text=True).strip()
            sources.append(f"https://github.com/libimobiledevice/{repo.name}/archive/{rev}.tar.gz")
            for name in ("COPYING", "COPYING.LESSER", "LICENSE", "LICENSE.md"):
                if (repo / name).is_file():
                    shutil.copy(repo / name, folder / "licenses" / f"{repo.name}-{name}")
    if rid == "osx-arm64":
        sources.append(Path("native-src/openssl/source-url.txt").read_text().strip())
    (folder / "SOURCES.txt").write_text("\n".join(sources) + "\n", encoding="utf-8")

    ext = ".exe" if rid == "win-x64" else ""
    for command, project in TOOLS.items():
        dest = folder / command
        subprocess.run(["dotnet", "publish", project, "-c", "Release", "-r", rid,
                        "--self-contained", "true", "-p:PackAsTool=false", "-p:DebugType=none",
                        f"-p:Version={version}", "-o", str(dest)], check=True)
        (dest / (project + ext)).rename(dest / (command + ext))

    config = json.loads((folder / "imobiledevice/iMobileDevice.Tools.runtimeconfig.json").read_bytes())
    framework = next(f for f in config["runtimeOptions"]["includedFrameworks"]
                     if f["name"] == "Microsoft.NETCore.App")
    cache = Path(os.environ.get("NUGET_PACKAGES") or Path.home() / ".nuget/packages")
    runtime = cache / f"microsoft.netcore.app.runtime.{rid}" / framework["version"]
    for name in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
        shutil.copy(runtime / name, folder / "licenses" / ("dotnet-" + name))


def smoke(archive, rid, unpacked):
    # Python's extractall does not restore POSIX executable bits. Use the ZIP mode.
    with ZipFile(archive) as bundle:
        for item in bundle.infolist():
            out = Path(bundle.extract(item, unpacked))
            if os.name != "nt" and (item.external_attr >> 16) & 0o111:
                out.chmod(0o755)
    if rid == "osx-arm64":
        binaries = list(unpacked.glob("bin/*")) + list(unpacked.rglob("*.dylib"))
        binaries.extend(unpacked / tool / tool for tool in TOOLS)
        for binary in binaries:
            check_macos_target(binary)
        print(f"Verified macOS deployment target on {len(binaries)} ARM64 binaries")
    ext = ".exe" if rid == "win-x64" else ""
    commands = [(f"{name}/{name}", "--help") for name in TOOLS]
    commands += [("bin/idevice_id", "--version"), ("bin/ideviceimagemounter", "--version")]
    env = dict(os.environ, DOTNET_ROOT=str(unpacked / "empty"), DOTNET_MULTILEVEL_LOOKUP="0")
    for command, flag in commands:
        result = subprocess.run([str(unpacked / (command + ext)), flag], cwd=unpacked,
                                env=env, check=True, stdout=subprocess.PIPE, timeout=60)
        print(f"{command} {flag} passed ({len(result.stdout)} bytes of output)")


if __name__ == "__main__":
    target, release = sys.argv[1:]
    output = Path("platform-zips") / (target + ".zip")
    output.parent.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory() as temp:
        staging = Path(temp) / "stage"
        build(target, release, staging)
        with ZipFile(output, "w", ZIP_DEFLATED, compresslevel=6) as archive:
            for path in sorted(staging.rglob("*")):
                if path.is_file():
                    archive.write(path, path.relative_to(staging))
        smoke(output, target, Path(temp) / "extracted")
