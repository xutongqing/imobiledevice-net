"""Validate the exact files to be published, both before and after artifact transfer."""

import hashlib
import os
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZipFile

PACKAGES = ("iMobileDevice.Managed", "iMobileDevice.Managed.RemotePairing",
            "iMobileDevice.Collect", "iMobileDevice.Tools", "iMobileDevice-net")
RIDS = tuple(os.environ.get("IMOBILEDEVICE_RIDS", "linux-x64,win-x64").split(","))
if RIDS not in (("linux-x64", "win-x64"), ("linux-x64", "win-x64", "osx-arm64")):
    raise ValueError("Both Linux x64 and Windows x64 are required")
CHECKSUMS = "SHA256SUMS.txt"


def digest(path):
    result = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            result.update(chunk)
    return result.hexdigest()


def check_package(path, name, version, repo, sha):
    with ZipFile(path) as archive:
        metadata = ET.fromstring(archive.read(name + ".nuspec")).find("{*}metadata")
        if metadata.findtext("{*}id") != name or metadata.findtext("{*}version") != version:
            raise ValueError(f"Package identity does not match {path.name}")
        repository = metadata.find("{*}repository")
        if (repository is None or repository.get("url") != f"https://github.com/{repo}"
                or repository.get("commit") != sha):
            raise ValueError(f"Incorrect source repository or revision in {name}")
        for field, filename in (("license", "LICENSE.txt"), ("readme", "README.md")):
            if metadata.findtext("{*}" + field) != filename or not archive.read(filename):
                raise ValueError(f"Missing {field} in {name}")
        if name == "iMobileDevice.Managed.RemotePairing":
            dep = metadata.find(".//{*}dependency[@id='iMobileDevice.Managed']")
            if dep is None or dep.get("version") != version:
                raise ValueError("RemotePairing must reference this Managed version")
        if name == "iMobileDevice-net":
            for tfm in ("net45", "netstandard2.0", "netcoreapp3.0"):
                archive.getinfo(f"lib/{tfm}/iMobileDevice-net.dll")
            actual = {item.split("/")[1] for item in archive.namelist() if item.startswith("runtimes/")}
            if actual != set(RIDS):
                raise ValueError(f"Unexpected native package platforms: {actual}")
            for rid in RIDS:
                ext = ".exe" if rid == "win-x64" else ""
                archive.getinfo(f"runtimes/{rid}/native/idevice_id{ext}")


def check_platform(path, rid):
    with ZipFile(path) as archive:
        ext = ".exe" if rid == "win-x64" else ""
        for name in ("LICENSE.txt", "README.md", "SOURCES.txt"):
            if not archive.read(name):
                raise ValueError(f"Empty {name} in {rid}")
        for name in ("bin/idevice_id", "bin/ideviceimagemounter", "imobiledevice/imobiledevice",
                     "imobile-collect/imobile-collect"):
            info = archive.getinfo(name + ext)
            if not info.file_size or (not ext and not (info.external_attr >> 16) & 0o111):
                raise ValueError(f"Not executable: {rid}/{name}")


def validate(root, version, repo, sha, create=False):
    files = {f"{name}.{version}.nupkg" for name in PACKAGES} | {rid + ".zip" for rid in RIDS}
    expected = files if create else files | {CHECKSUMS}
    actual = {p.name for p in root.iterdir()}
    if actual != expected or any(p.is_symlink() or not p.is_file() for p in root.iterdir()):
        raise ValueError(f"Unexpected release contents: {actual ^ expected}")
    for name in PACKAGES:
        check_package(root / f"{name}.{version}.nupkg", name, version, repo, sha)
    for rid in RIDS:
        check_platform(root / f"{rid}.zip", rid)
    manifest = "".join(f"{digest(root / name)}  {name}\n" for name in sorted(files)).encode()
    if create:
        (root / CHECKSUMS).write_bytes(manifest)
    elif (root / CHECKSUMS).read_bytes() != manifest:
        raise ValueError("Release checksum mismatch")
    print(f"Verified {len(PACKAGES)} packages, {len(RIDS)} distributions and SHA-256 for {version}")


if __name__ == "__main__":
    validate(Path("release"), os.environ["IMOBILEDEVICE_VERSION"], os.environ["GITHUB_REPOSITORY"],
             os.environ["GITHUB_SHA"], create=sys.argv[1:] == ["--create"])
