from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parent.parent


class ReleasePolicyTests(unittest.TestCase):
    def test_bluetooth_bridge_is_built_verified_packaged_and_signable(self):
        build = (ROOT / "scripts" / "Build.ps1").read_text(encoding="utf-8")
        package = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        sign = (ROOT / "scripts" / "Sign-Release.ps1").read_text(encoding="utf-8")
        self.assertIn("& $bridge --self-test", build)
        self.assertRegex(build, r"\$builtFiles = .*'MyFinderBtBridge.exe'")
        for script in (build, package):
            self.assertIn("scripts/bt-bridge/MyFinderBtBridge.cs", script)
        self.assertIn("Copy-Item -LiteralPath (Join-Path $BuildDirectory 'MyFinderBtBridge.exe')", package)
        for script in (package, sign):
            self.assertIn("'outputs/MyFinderBtBridge.exe'", script)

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

    def test_package_zip_budget_is_decimal_16_mb_with_13_5_mb_warning(self):
        package_ps1 = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        sign_ps1 = (ROOT / "scripts" / "Sign-Release.ps1").read_text(encoding="utf-8")
        common = (ROOT / "scripts" / "Update.Common.ps1").read_text(encoding="utf-8")
        for script in (package_ps1, sign_ps1):
            self.assertIn("$maxZipBytes=16000000", script)
            self.assertIn("$warnZipBytes=13500000", script)
            self.assertNotIn("10000000", script.replace("16000000", "").replace("13500000", ""))
            self.assertNotIn("16777216", script)          # decimal MB, never MiB
            self.assertIn("Get-DeviceBatteryZipBudget", script)
        self.assertIn("$script:DeviceBatteryZipWarnBytes=13500000", common)
        self.assertIn("$script:DeviceBatteryZipMaxBytes=16000000", common)
        self.assertIn("Write-Warning", common)

    def test_every_release_zip_path_runs_the_shared_final_gate(self):
        package_ps1 = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        sign_ps1 = (ROOT / "scripts" / "Sign-Release.ps1").read_text(encoding="utf-8")
        common = (ROOT / "scripts" / "Update.Common.ps1").read_text(encoding="utf-8")
        self.assertIn("function Assert-StagedRelease", common)
        self.assertIn("Assert-StagedRelease -ZipPath $zip -StageDirectory $stage -ChecksumsPath $sum", package_ps1)
        self.assertIn("Assert-StagedRelease -ZipPath $ZipPath", sign_ps1)
        # Online, Authenticode-rebuilt and offline-signed ZIPs all go through the same wrapper.
        self.assertIn("Assert-ReleaseFinalZip $zips[0].FullName $unpacked $sums -Label 'Online release ZIP'", sign_ps1)
        self.assertIn("Assert-ReleaseFinalZip $temporaryZip $Directory $null -Label 'Re-signed package ZIP'", sign_ps1)
        self.assertIn("Assert-ReleaseFinalZip $temporary $null $null -Offline -Label 'Offline signed ZIP'", sign_ps1)
        self.assertNotIn("$zipBytes -ge $maxZipBytes", sign_ps1)   # no private, weaker budget check left

    def test_build_and_release_locks_are_emitted_once(self):
        package_ps1 = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        sign_ps1 = (ROOT / "scripts" / "Sign-Release.ps1").read_text(encoding="utf-8")
        common = (ROOT / "scripts" / "Update.Common.ps1").read_text(encoding="utf-8")
        self.assertIn("'build-lock.json'", package_ps1)
        self.assertIn("'release-lock.json'", sign_ps1)
        for key in ("schema=1", "appId=", "version=", "gitHead=", "manifestSha256=", "timestampUtc="):
            self.assertIn(key, package_ps1)
            self.assertIn(key, sign_ps1)
        for key in ("fileCount=", "zip=[ordered]@{path="):
            self.assertIn(key, package_ps1)
        self.assertIn("onlineZip=", sign_ps1)
        self.assertIn("offlineSignedZip=", sign_ps1)
        self.assertIn("signatureFiles=", sign_ps1)
        self.assertIn("checksumsSha256=", sign_ps1)
        self.assertRegex(sign_ps1, r"\[string\]\$InstallerPath\b")
        self.assertIn("['installer']=", sign_ps1)
        self.assertIn("Lock file already exists and is immutable", common)
        self.assertNotRegex(common + package_ps1 + sign_ps1, r"(?i)&\s*git\b|git\.exe")   # offline: never shells out to git

    def test_python_stdlib_slimming_drops_residual_dev_helpers(self):
        package_ps1 = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        for name in ("tomllib/mypy.ini", "ctypes/macholib/fetch_macholib", "ctypes/macholib/fetch_macholib.bat",
                     "ctypes/macholib/README.ctypes"):
            self.assertIn("'" + name + "'", package_ps1)

    def test_package_ps1_excludes_probe_exe_while_build_keeps_it(self):
        package_ps1 = (ROOT / "scripts" / "Package.ps1").read_text(encoding="utf-8")
        build_ps1 = (ROOT / "scripts" / "Build.ps1").read_text(encoding="utf-8")
        self.assertNotIn("AtkBatteryProbe.exe", package_ps1)
        self.assertIn("AtkMouseBattery.exe", package_ps1)
        self.assertIn("AtkBatteryProbe.exe", build_ps1)
        self.assertIn("--self-test", build_ps1)


if __name__ == "__main__":
    unittest.main()
