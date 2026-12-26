"""Choose the checks for one GitHub event. Only a release can produce artifacts."""

import json
import os
import subprocess
from pathlib import Path

X64_PLATFORMS = [
    {"runner": "ubuntu-latest", "rid": "linux-x64"},
    {"runner": "windows-latest", "rid": "win-x64"},
]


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
            if branch != "main" and covered(branch):
                return "covered"
            return "verify" if branch.startswith("codex/verify-") else "quick"
    raise ValueError(f"Unexpected event {event!r} on {ref!r}")


def platforms(mode):
    # GitHub evaluates the job condition before expanding its matrix.
    if mode not in ("verify", "package"):
        return X64_PLATFORMS[:1]
    # Test on the current ARM64 image. Keep publishing on macOS 15 because
    # Homebrew's prebuilt OpenSSL libraries inherit the runner's minimum OS.
    macos = "macos-15" if mode == "package" else "macos-26"
    return X64_PLATFORMS + [{"runner": macos, "rid": "osx-arm64"}]


if __name__ == "__main__":
    payload = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
    mode = select_mode(os.environ["GITHUB_EVENT_NAME"], os.environ["GITHUB_REF"],
                       payload.get("inputs") or {})
    print(f"CI mode: {mode}")
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"mode={mode}", file=output)
        print(f"platforms={json.dumps(platforms(mode))}", file=output)
