"""Check the native files MSBuild would pack, without building a NuGet archive."""

import json
import os
import subprocess
import sys
from pathlib import Path


def check_layout(root, rid, items):
    files = {p.resolve() for p in (root / "libimobiledevice" / rid).rglob("*") if p.is_file()}
    if not files:
        raise ValueError(f"No staged files for {rid}")

    destinations = set()
    packed = set()
    for item in items:
        source = Path(item["FullPath"]).resolve()
        if source not in files or item.get("Pack") != "true":
            continue
        target = item["PackagePath"].replace("\\", "/")
        if target.endswith("/"):
            target += source.name
        if target != f"runtimes/{rid}/native/{source.name}" or target in destinations:
            raise ValueError(f"Incorrect or duplicate package path for {source}: {target}")
        destinations.add(target)
        packed.add(source)
    if files - packed:
        raise ValueError(f"Missing package entries for {sorted(map(str, files - packed))}")
    return len(destinations)


if __name__ == "__main__":
    runtime = sys.argv[1]
    result = subprocess.check_output(
        ["dotnet", "msbuild", "iMobileDevice-net/iMobileDevice-net.csproj",
         "-nologo", "-getItem:Content"])
    count = check_layout(Path(os.environ["SYSTEM_ARTIFACTSDIRECTORY"]), runtime,
                         json.loads(result)["Items"]["Content"])
    print(f"Verified {count} native package paths for {runtime}")
