"""Choose the checks for one GitHub event. Only a release can produce artifacts."""

import json
import os
import re
import subprocess
import xml.etree.ElementTree as ET
from pathlib import Path

X64_PLATFORMS = [
    {"runner": "ubuntu-latest", "rid": "linux-x64"},
    {"runner": "windows-latest", "rid": "win-x64"},
]
REHEARSAL = "codex/verify-release-"


def version_for(event, ref, mode, props=Path("Directory.Build.props")):
    project = ET.parse(props)
    prefix = project.findtext(".//VersionPrefix")
    suffix = project.findtext(".//VersionSuffix") or ""
    version = prefix + ("-" + suffix if suffix else "")
    if not re.fullmatch(r"(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)"
                        r"(?:-[a-z][a-z0-9]*(?:\.(?:0|[1-9]\d*|[a-z][a-z0-9]*))*)?", version):
        raise ValueError("Expected a normalized release version in Directory.Build.props")
    if event == "push" and ref.startswith("refs/tags/") and ref != "refs/tags/v" + version:
        raise ValueError(f"Release tag must match v{version}")
    if event == "workflow_dispatch" and mode == "package":
        return f"{prefix}-ci.{os.environ['GITHUB_RUN_NUMBER']}.{os.environ['GITHUB_RUN_ATTEMPT']}"
    return version


def verified_candidate(repo, sha, version):
    """Only promote a successful same-repository push of this exact commit."""
    def api(path):
        return json.loads(subprocess.check_output(
            ["gh", "api", f"repos/{repo}/actions/{path}"], timeout=30))

    runs = api(f"workflows/build-native-and-pack.yml/runs?event=push&status=success&head_sha={sha}")
    for run in runs["workflow_runs"]:
        if (run["head_sha"] != sha or run["event"] != "push" or run["conclusion"] != "success"
                or not run["head_branch"].startswith(REHEARSAL)
                or (run.get("head_repository") or {}).get("full_name") != repo):
            continue
        artifacts = api(f"runs/{run['id']}/artifacts")["artifacts"]
        if any(a["name"] == f"release-{version}" and not a["expired"] for a in artifacts):
            return str(run["id"])
    return ""


def has_main_pr(branch):
    # A synchronize event verifies the merge candidate. A stale PR head must
    # never suppress checks on a newer push.
    repo = os.environ["GITHUB_REPOSITORY"]
    owner = repo.split("/")[0]
    try:
        data = subprocess.check_output(
            ["gh", "api", "--method", "GET", f"repos/{repo}/pulls", "-f", "state=open",
             "-f", "base=main", "-f", f"head={owner}:{branch}"], timeout=15)
        for pr in json.loads(data):
            head = pr["head"]
            if ((head.get("repo") or {}).get("full_name") == repo
                    and head["ref"] == branch and head["sha"] == os.environ["GITHUB_SHA"]):
                return True
    except (OSError, subprocess.SubprocessError, ValueError, KeyError):
        print("::warning::Could not confirm PR coverage. Running push checks.")
    return False


def select_mode(event, ref, inputs, covered=has_main_pr):
    if event in ("pull_request", "merge_group"):
        return "verify"
    if event == "workflow_dispatch":
        mode = inputs.get("mode", "verify")
        if mode not in ("quick", "verify", "package"):
            raise ValueError(f"Unknown mode {mode!r}")
        return mode
    if event == "push":
        if ref.startswith("refs/tags/v"):
            return "package"
        if ref.startswith("refs/heads/"):
            branch = ref[len("refs/heads/"):]
            if branch.startswith(REHEARSAL):
                return "package"
            if branch != "main" and covered(branch):
                return "covered"
            return "verify" if branch.startswith("codex/verify-") else "quick"
    raise ValueError(f"Unexpected event {event!r} on {ref!r}")


def platforms(mode, include_macos=False):
    # GitHub evaluates the job condition before expanding its matrix.
    if mode not in ("verify", "package"):
        return X64_PLATFORMS[:1]
    if include_macos:
        return X64_PLATFORMS + [{"runner": "macos-26", "rid": "osx-arm64"}]
    return X64_PLATFORMS


if __name__ == "__main__":
    payload = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
    mode = select_mode(os.environ["GITHUB_EVENT_NAME"], os.environ["GITHUB_REF"],
                       payload.get("inputs") or {})
    version = version_for(os.environ["GITHUB_EVENT_NAME"], os.environ["GITHUB_REF"], mode)
    candidate = ""
    if os.environ["GITHUB_EVENT_NAME"] == "push" and os.environ["GITHUB_REF"].startswith("refs/tags/"):
        candidate = verified_candidate(os.environ["GITHUB_REPOSITORY"], os.environ["GITHUB_SHA"], version)
        if candidate:
            print(f"Reusing verified release artifacts from run {candidate}")
    include_mac = (os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch" and
                   (payload.get("inputs") or {}).get("include_macos") == "true")
    matrix = platforms(mode, include_mac)
    rids = ",".join(p["rid"] for p in matrix)
    print(f"CI mode: {mode} ({rids})")
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"version={version}", file=output)
        print(f"candidate={candidate}", file=output)
        print(f"mode={mode}", file=output)
        print(f"rids={rids}", file=output)
        print(f"platforms={json.dumps(matrix)}", file=output)
