from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parent.parent


class ReleasePolicyTests(unittest.TestCase):
    def test_release_sh_creates_text_only_github_release_without_binary_assets(self):
        path = ROOT / ".ai" / "release" / "release.sh"
        if not path.is_file():
            self.skipTest("Local-only .ai/release/release.sh is absent from this checkout")
        script = path.read_text(encoding="utf-8")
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

    def test_sign_release_supports_manifest_and_optional_authenticode(self):
        script = (ROOT / "scripts" / "Sign-Release.ps1").read_text(encoding="utf-8")
        for name in ("ReleaseDirectory", "PrivateKeyPath", "UnpackedDirectory",
                     "AuthenticodePfxPath", "AuthenticodePfxPasswordEnv",
                     "AuthenticodeThumbprint", "TimestampUrl"):
            self.assertRegex(script, r"\[string\]\$" + name + r"\b")
        self.assertIn("SHA256SUMS.txt", script)
        self.assertIn("package-manifest.json.sig", script)
        self.assertIn(".SignData(", script)
        self.assertIn(".VerifyData(", script)
        self.assertIn("[IO.File]::WriteAllBytes", script)
        self.assertIn("[Environment]::GetEnvironmentVariable($AuthenticodePfxPasswordEnv)", script)
        self.assertIn("Get-AuthenticodeSignature", script)
        self.assertIn("signtool.exe", script)
        self.assertIn("outputs/plugins/transparent-skin-widget/MyFinderSkinWidget.exe", script)
        self.assertIn("Authenticode was requested, but no executable files were found to sign.", script)
        self.assertNotRegex(script, r"(?i)<(?:D|P|Q|DP|DQ|InverseQ)>|BEGIN (?:RSA )?PRIVATE KEY")
        self.assertNotRegex(script, r"(?i)\[string\]\$(?:Password|AuthenticodePfxPassword)\b")

    def test_sign_release_keeps_online_zip_clean_and_signs_root_launcher(self):
        script = (ROOT / "scripts" / "Sign-Release.ps1").read_text(encoding="utf-8")
        self.assertRegex(script, r"\[switch\]\$CreateOfflineSignedZip\b")
        self.assertIn("Get-DeviceBatteryLauncherName", script)
        self.assertIn("$launcherName,'AtkMouseBattery.exe'", script)
        self.assertIn("'offline-signed'", script)
        # The online ZIP must never receive an embedded signature (v2.0.x clients reject unlisted entries).
        self.assertIn("if($relative -ieq 'package-manifest.json.sig'){continue}", script)
        validation = (ROOT / "scripts" / "src" / "Updates" / "UpdateValidation.cs").read_text(encoding="utf-8")
        self.assertIn("ReadVerifiedEmbeddedManifest", validation)

    def test_package_zip_budget_is_decimal_ten_megabytes(self):
        package_ps1 = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        self.assertIn("$maxZipBytes=10000000", package_ps1)
        self.assertNotIn("10485760", package_ps1)

    def test_package_ps1_excludes_probe_exe_while_build_keeps_it(self):
        package_ps1 = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        build_ps1 = (ROOT / "scripts" / "Build.ps1").read_text(encoding="utf-8")
        self.assertNotIn("AtkBatteryProbe.exe", package_ps1)
        self.assertIn("AtkMouseBattery.exe", package_ps1)
        self.assertIn("AtkBatteryProbe.exe", build_ps1)
        self.assertIn("--self-test", build_ps1)


if __name__ == "__main__":
    unittest.main()
