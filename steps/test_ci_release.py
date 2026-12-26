import io
import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from zipfile import ZipFile

from ci_plan import select_mode, verified_candidate, version_for
from publish_release import (get_or_create_release, publish, upload_asset, verify_assets,
                             verify_remote, verify_tag)
from release_platform import check_macos_target
from release_bundle import PACKAGES, RIDS, check_package, digest, validate


class ReleaseTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("bash") and os.name != "nt", "requires a POSIX shell")
    def test_native_build_keeps_upstream_versions(self):
        script = Path(__file__).with_name("build-native.sh").resolve()
        workflow = script.parents[1] / ".github/workflows/build-native-and-pack.yml"
        self.assertNotRegex(workflow.read_text(), r"(?m)^\s*RELEASE_VERSION:")
        with tempfile.TemporaryDirectory() as tmp:
            # Stop at the first clone, before making any network request.
            nproc = Path(tmp) / "nproc"
            nproc.write_text("#!/bin/sh\necho 2\n")
            nproc.chmod(0o755)
            git = Path(tmp) / "git"
            git.write_text('#!/bin/sh\ntest -z "$RELEASE_VERSION" && exit 42\nexit 1\n')
            git.chmod(0o755)
            env = dict(os.environ, RELEASE_VERSION="1.0.0-beta.1", PATH=tmp + ":" + os.environ["PATH"])
            result = subprocess.run(["bash", str(script), "linux-x64"], cwd=tmp, env=env,
                                    stdout=subprocess.PIPE)
            self.assertEqual(42, result.returncode)

    @patch("release_platform.subprocess.check_output")
    def test_macos_deployment_target(self, otool):
        for version in ("11.0", "15.0", "15.0.0"):
            otool.return_value = f"    minos {version}\n      sdk 26.0"
            check_macos_target("example")
        for text in ("", "minos 15.0.1", "minos 15.1", "minos 26.0"):
            otool.return_value = text
            with self.assertRaises(ValueError):
                check_macos_target("example")

    def test_rehearsal_dispatch_and_tags(self):
        self.assertEqual("package", select_mode("push", "refs/heads/codex/verify-release-test", {}, self.fail))
        with tempfile.TemporaryDirectory() as tmp:
            props = Path(tmp) / "version.props"
            props.write_text("<Project><VersionPrefix>1.0.0</VersionPrefix>"
                             "<VersionSuffix>beta.1</VersionSuffix></Project>")
            self.assertEqual("1.0.0-beta.1", version_for("push", "refs/tags/v1.0.0-beta.1", "package", props))
            with self.assertRaises(ValueError):
                version_for("push", "refs/tags/v1.0.0", "package", props)
            with patch.dict(os.environ, GITHUB_RUN_NUMBER="3", GITHUB_RUN_ATTEMPT="2"):
                self.assertEqual("1.0.0-ci.3.2", version_for("workflow_dispatch", "refs/heads/main",
                                                             "package", props))

    @patch("ci_plan.subprocess.check_output")
    def test_reuse_requires_exact_successful_candidate(self, api):
        run = dict(id=123, head_sha="abc", event="push", conclusion="success",
                   head_branch="codex/verify-release-test", head_repository={"full_name": "org/repo"})
        for change in ({"head_sha": "old"}, {"event": "pull_request"}, {"conclusion": "failure"},
                       {"head_branch": "main"}, {"head_repository": {"full_name": "fork/repo"}}):
            api.return_value = json.dumps({"workflow_runs": [dict(run, **change)]})
            self.assertEqual("", verified_candidate("org/repo", "abc", "1.0.0"))
        for name, expired, expected in (("release-1.0.0", True, ""), ("release-1.0.1", False, ""),
                                        ("release-1.0.0", False, "123")):
            api.side_effect = [json.dumps({"workflow_runs": [run]}),
                               json.dumps({"artifacts": [dict(name=name, expired=expired)]})]
            self.assertEqual(expected, verified_candidate("org/repo", "abc", "1.0.0"))

    @patch.dict(os.environ, GITHUB_REPOSITORY="org/repo", GITHUB_SHA="abc", IMOBILEDEVICE_VERSION="1.0.0",
                GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_REF="refs/tags/v1.0.0")
    def test_manual_run_never_publishes(self):
        with self.assertRaisesRegex(ValueError, "tag push"):
            publish()

    @patch("publish_release.release_notes", return_value="notes")
    @patch("publish_release.subprocess.check_output")
    def test_new_draft_uses_create_response_without_relisting(self, api, notes):
        draft = dict(id=123, tag_name="v1.2.3-beta.1", draft=True, prerelease=True, assets=[])
        api.side_effect = ["[]", json.dumps(draft)]
        self.assertEqual(draft, get_or_create_release("org/repo", "1.2.3-beta.1", "abc"))
        self.assertEqual(2, api.call_count)
        args, kwargs = api.call_args
        self.assertIn("POST", args[0])
        self.assertEqual(dict(tag_name=draft["tag_name"], name="iMobileDevice.NET v1.2.3-beta.1",
                              target_commitish="abc", body="notes", draft=True, prerelease=True),
                         json.loads(kwargs["input"]))

    @patch("publish_release.output")
    def test_resume_keeps_exact_draft_and_rejects_ambiguous_or_wrong_state(self, get):
        draft = dict(id=17, tag_name="v1.2.3", draft=True, prerelease=False, assets=[])
        get.return_value = json.dumps([draft])
        self.assertEqual(draft, get_or_create_release("org/repo", "1.2.3", "abc"))
        for items in ([draft, draft], [dict(draft, prerelease=True)]):
            get.return_value = json.dumps(items)
            with self.assertRaises(ValueError):
                get_or_create_release("org/repo", "1.2.3", "abc")
        get.side_effect = ["new", "old"]
        with self.assertRaisesRegex(ValueError, "has changed"):
            verify_tag("org/repo", "v1.2.3")

    @patch.dict(os.environ, GH_TOKEN="mock")
    @patch("publish_release.urlopen")
    def test_upload_streams_to_exact_draft_without_forwarding_token(self, urlopen):
        def upload(request, timeout):
            self.assertEqual("https://uploads.github.com/repos/org/repo/releases/17/assets?name=test.zip",
                             request.full_url)
            self.assertEqual("POST", request.get_method())
            self.assertNotIn("Authorization", request.headers)
            self.assertEqual("Bearer mock", request.get_header("Authorization"))
            self.assertEqual("4", request.get_header("Content-length"))
            self.assertEqual(b"test", request.data.read())
            return io.BytesIO(b'{"name":"test.zip"}')
        urlopen.side_effect = upload
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "test.zip"
            path.write_bytes(b"test")
            self.assertEqual({"name": "test.zip"}, upload_asset("repos/org/repo/releases/17", path))

    def test_verify_metadata(self):
        with tempfile.TemporaryDirectory() as tmp:
            pkg = Path(tmp) / "Example.nupkg"
            with ZipFile(pkg, "w") as archive:
                archive.writestr("Example.nuspec", """<package xmlns="urn:test"><metadata>
                <id>Example</id><version>1.2.3</version><license>LICENSE.txt</license>
                <readme>README.md</readme><repository url="https://github.com/org/repo" commit="abc"/>
                </metadata></package>""")
                archive.writestr("README.md", "readme")
                archive.writestr("LICENSE.txt", "license")
            check_package(pkg, "Example", "1.2.3", "org/repo", "abc")
            for version, repo, sha in (("1.0.0", "org/repo", "abc"), ("1.2.3", "wrong", "abc"),
                                       ("1.2.3", "org/repo", "old")):
                with self.assertRaises(ValueError):
                    check_package(pkg, "Example", version, repo, sha)

    @patch("release_bundle.check_package")
    @patch("release_bundle.check_platform")
    def test_bundle_rejects_missing_extra_and_modified_files(self, platform, package):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            args = root, "1.0.0", "org/repo", "abc"
            with self.assertRaises(ValueError):
                validate(*args, create=True)
            for name in PACKAGES:
                (root / f"{name}.1.0.0.nupkg").write_bytes(b"package")
            for rid in RIDS:
                (root / f"{rid}.zip").write_bytes(b"zip")
            validate(*args, create=True)
            validate(*args)
            (root / "extra").touch()
            with self.assertRaisesRegex(ValueError, "Unexpected"):
                validate(*args)
            (root / "extra").unlink()
            (root / "linux-x64.zip").write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "checksum"):
                validate(*args)

    def test_retries_must_not_replace_published_content(self):
        assets = [dict(name="asset", digest="sha256:abc")]
        self.assertEqual({"missing"}, verify_assets(assets, {"asset": "sha256:abc", "missing": "sha256:def"}))
        with self.assertRaises(ValueError):
            verify_assets(assets, {"asset": "sha256:different"})
        with patch("publish_release.registry_get", return_value=io.BytesIO(b"different")):
            with self.assertRaises(ValueError):
                verify_remote("mock", digest(Path(__file__)))
