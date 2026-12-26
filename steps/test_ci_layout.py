import tempfile
import unittest
from pathlib import Path

from check_native_layout import check_layout


class LayoutTests(unittest.TestCase):
    def test_native_package_entries(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            tool = root / "libimobiledevice/linux-x64/bin/idevice_id"
            tool.parent.mkdir(parents=True)
            tool.touch()
            item = dict(FullPath=str(tool), Pack="true", PackagePath="runtimes/linux-x64/native/")
            self.assertEqual(1, check_layout(root, "linux-x64", [item]))
            for invalid in ([], [item, item], [dict(item, Pack="false")],
                            [dict(item, PackagePath="runtimes/win-x64/native/")]):
                with self.assertRaises(ValueError):
                    check_layout(root, "linux-x64", invalid)
            with self.assertRaises(ValueError):
                check_layout(root, "osx-arm64", [])
