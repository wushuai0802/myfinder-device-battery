from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parent.parent


class ReleasePolicyTests(unittest.TestCase):
    def test_release_sh_creates_text_only_github_release_without_binary_assets(self):
        script = (ROOT / ".ai" / "release" / "release.sh").read_text(encoding="utf-8")
        create_lines = [line.strip() for line in script.splitlines() if line.strip().startswith("gh release create")]
        self.assertEqual(len(create_lines), 1)
        create_cmd = create_lines[0]
        self.assertNotIn(".zip", create_cmd)
        self.assertNotIn("$R/$N", create_cmd)
        self.assertNotIn("SHA256SUMS.txt", create_cmd)
        self.assertNotIn(".sig", create_cmd)
        self.assertNotIn("gh release download", script)
        self.assertIn("gh release view \"v$v\" --json assets", script)
        self.assertIn('[ "$assets_count" = "0" ]', script)

    def test_package_ps1_excludes_probe_exe_while_build_keeps_it(self):
        package_ps1 = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        build_ps1 = (ROOT / "scripts" / "Build.ps1").read_text(encoding="utf-8")
        self.assertNotIn("AtkBatteryProbe.exe", package_ps1)
        self.assertIn("AtkMouseBattery.exe", package_ps1)
        self.assertIn("AtkBatteryProbe.exe", build_ps1)
        self.assertIn("--self-test", build_ps1)


if __name__ == "__main__":
    unittest.main()
