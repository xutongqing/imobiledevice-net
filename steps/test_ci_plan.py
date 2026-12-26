import json
import os
import subprocess
import unittest
from unittest.mock import patch

from ci_plan import has_main_pr, platforms, select_mode


class PlanTests(unittest.TestCase):
    def test_event_matrix(self):
        cases = [
            ("push", "refs/heads/main", {}, "quick"),
            ("push", "refs/heads/topic", {}, "quick"),
            ("push", "refs/heads/v1.2.3", {}, "quick"),
            ("push", "refs/heads/codex/verify-dev", {}, "verify"),
            ("pull_request", "refs/pull/7/merge", {}, "verify"),
            ("merge_group", "refs/heads/gh-readonly-queue/main/pr-7", {}, "verify"),
            ("push", "refs/tags/v1.2.3", {}, "package"),
            ("workflow_dispatch", "refs/heads/main", {}, "verify"),
        ]
        for mode in ("quick", "verify", "package"):
            cases.append(("workflow_dispatch", "refs/heads/main", {"mode": mode}, mode))
        for event, ref, inputs, expected in cases:
            with self.subTest(event=event, ref=ref, inputs=inputs):
                mode = select_mode(event, ref, inputs, lambda _: False)
                self.assertEqual(expected, mode)
                self.assertEqual(["linux-x64"] if expected == "quick" else
                                 ["linux-x64", "win-x64"],
                                 [p["rid"] for p in platforms(mode)])

    def test_macos_is_opt_in_and_never_replaces_a_required_platform(self):
        self.assertEqual(["linux-x64"], [p["rid"] for p in platforms("quick", True)])
        for mode in ("verify", "package"):
            self.assertEqual(["linux-x64", "win-x64"], [p["rid"] for p in platforms(mode)])
            selected = platforms(mode, include_macos=True)
            self.assertEqual(platforms(mode), selected[:2])
            self.assertEqual({"rid": "osx-arm64", "runner": "macos-26"}, selected[-1])

    def test_only_non_main_push_can_defer_to_pr(self):
        for branch in ("topic", "codex/verify-dev"):
            self.assertEqual("covered", select_mode("push", "refs/heads/" + branch, {}, lambda _: True))
        for event, ref in (("push", "refs/heads/main"), ("push", "refs/tags/v1"),
                           ("pull_request", "refs/pull/7/merge")):
            select_mode(event, ref, {}, self.fail)

    @patch.dict(os.environ, GITHUB_REPOSITORY="org/repo", GITHUB_SHA="new")
    @patch("ci_plan.subprocess.check_output")
    def test_only_exact_pr_head_suppresses_push(self, api):
        for repo, branch, sha, expected in (("org/repo", "topic", "new", True),
                                            ("org/fork", "topic", "new", False),
                                            ("org/repo", "other", "new", False),
                                            ("org/repo", "topic", "old", False)):
            api.return_value = json.dumps([{"head": {"repo": {"full_name": repo},
                                                   "ref": branch, "sha": sha}}])
            self.assertEqual(expected, has_main_pr("topic"))
        api.side_effect = subprocess.TimeoutExpired("gh", 15)
        with patch("builtins.print"):
            self.assertEqual("verify", select_mode("push", "refs/heads/codex/verify-x", {}))

    def test_invalid_inputs_fail_closed(self):
        with self.assertRaises(ValueError):
            select_mode("workflow_dispatch", "refs/heads/main", {"mode": "skip"})
        with self.assertRaises(ValueError):
            select_mode("push", "refs/tags/unrelated", {})
