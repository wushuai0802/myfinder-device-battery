using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Text;
using AtkBattery;
using AtkBatteryTray;

static class AssetPackArchiveTests {
    static int checks;

    static void Check(bool cond, string msg) {
        if (!cond) throw new Exception("FAIL: " + msg);
        checks++;
    }

    static void WriteTestPng(string path, Color color) {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        using (var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(bmp)) {
                g.Clear(Color.Transparent);
                using (var br = new SolidBrush(color)) g.FillEllipse(br, 8, 8, 48, 48);
            }
            bmp.Save(path, ImageFormat.Png);
        }
    }

    [STAThread]
    static int Main(string[] args) {
        string root = Path.Combine(args.Length > 0 ? args[0] : Path.GetTempPath(), "asset-pack-test-" + Guid.NewGuid().ToString("N"));
        string dataA = Path.Combine(root, "data-a");
        string skinsA = Path.Combine(root, "skins-a");
        string themesA = Path.Combine(root, "themes-a");
        string dataB = Path.Combine(root, "data-b");
        string skinsB = Path.Combine(root, "skins-b");
        string themesB = Path.Combine(root, "themes-b");
        string exportDir = Path.Combine(root, "exports");
        Directory.CreateDirectory(dataA); Directory.CreateDirectory(skinsA); Directory.CreateDirectory(themesA);
        Directory.CreateDirectory(dataB); Directory.CreateDirectory(skinsB); Directory.CreateDirectory(themesB);
        Directory.CreateDirectory(exportDir);

        string prevDataEnv = Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
        var prevSkinDir = SkinPluginLauncher.UserSkinsDirectoryOverride;
        var prevThemeDir = UserAssetPackArchive.CustomThemesDirectoryOverride;
        var prevOpenFolder = UserAssetPackArchive.OpenFolderOverride;
        var prevReveal = UserAssetPackArchive.RevealFileOverride;

        try {
            // 1) Suggested filename sanitizes Windows illegal characters cleanly
            string sug = UserAssetPackArchive.BuildSuggestedDeviceImageFileName("ROG: Delta II / 2.4G", "dev-1");
            Check(sug == "ROG-Delta-II-2-4G.png", "suggested device image filename sanitized: " + sug);

            // 2) Set up isolated Host A with card image, custom skin + relative PNG texture, and custom theme file
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR", dataA);
            SkinPluginLauncher.UserSkinsDirectoryOverride = delegate { return skinsA; };
            UserAssetPackArchive.CustomThemesDirectoryOverride = delegate { return themesA; };

            string srcImg = Path.Combine(root, "raw-mouse.png");
            WriteTestPng(srcImg, Color.DodgerBlue);
            string managedImg, impErr;
            bool hasAlpha;
            Check(CustomDeviceCardImageStore.ImportCardImageForDevice("dev-mouse-1", srcImg, out managedImg, out hasAlpha, out impErr), "import card image into managed store A: " + impErr);
            Check(hasAlpha && File.Exists(managedImg), "imported card image preserves transparency and exists");

            string prefAFile = Path.Combine(dataA, "audio-settings.json");
            var prefA = new AudioBindings { ThemeStyle = "obsidian", WarningThreshold = 20 };
            prefA.DeviceCustomCardImages["dev-mouse-1"] = managedImg;
            prefA.DeviceCustomCardImageFits["dev-mouse-1"] = "contain";
            DeviceSettings.SaveBindings(prefAFile, prefA);
            DeviceSettings.UseTransientConfiguration(prefA);

            string skinJson = "{\"schema\":1,\"id\":\"my-test-skin\",\"name\":\"测试自制皮肤\",\"layout\":{\"mode\":\"horizontal\"},\"elements\":[{\"type\":\"text\",\"x\":8,\"y\":8,\"text\":\"OK\",\"color\":\"#FFFFFF\"}]}";
            File.WriteAllText(Path.Combine(skinsA, "my-test-skin.json"), skinJson, Encoding.UTF8);
            WriteTestPng(Path.Combine(skinsA, "textures", "bg-glow.png"), Color.MediumPurple);
            File.WriteAllText(Path.Combine(themesA, "midnight.json"), "{\"name\":\"Midnight\"}", Encoding.UTF8);

            // 3) Single-image export & reveal hooks
            string singleOut = Path.Combine(exportDir, sug);
            string err;
            Check(UserAssetPackArchive.ExportSingleCardImage(managedImg, singleOut, out err) && UserAssetPackArchive.HasPngMagic(singleOut), "single card image export succeeds with PNG magic: " + err);

            string revealedPath = null, openedDir = null;
            UserAssetPackArchive.RevealFileOverride = delegate(string p) { revealedPath = p; };
            UserAssetPackArchive.OpenFolderOverride = delegate(string d) { openedDir = d; };
            Check(UserAssetPackArchive.RevealManagedCardImage(managedImg, out err) && String.Equals(revealedPath, Path.GetFullPath(managedImg), StringComparison.OrdinalIgnoreCase), "reveal managed image calls explorer hook");
            Check(UserAssetPackArchive.OpenManagedDirectory(CustomDeviceCardImageStore.ManagedCardImagesDirectory, out err) && !String.IsNullOrEmpty(openedDir), "open managed directory succeeds");

            // 4) Export shareable asset pack (.zip)
            string packZip = Path.Combine(exportDir, "my-share-pack.zip");
            UserAssetPackSummary expSum;
            Check(UserAssetPackArchive.ExportAssetPack(packZip, prefA, delegate(string k) { return k == "dev-mouse-1" ? "ROG Delta II" : k; }, out expSum, out err), "export asset pack succeeds: " + err);
            Check(expSum.CardImageCount == 1 && expSum.SkinCount == 1 && expSum.SkinAssetCount == 1 && expSum.ThemeCount == 1, "export summary counts all asset categories");

            // Also export .mfbackup and verify it now includes skin relative PNG & custom-themes
            string backupFile = Path.Combine(exportDir, "full.mfbackup");
            ConfigBackupSummary bSum;
            Check(ConfigBackupArchive.ExportBackup(backupFile, out bSum, out err), "mfbackup export succeeds: " + err);
            Check(bSum.SkinCount == 1 && bSum.CardImageCount == 1, "mfbackup export summary valid");

            // 5) Import asset pack into isolated Host B and ensure Host B's preferences remain untouched!
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR", dataB);
            SkinPluginLauncher.UserSkinsDirectoryOverride = delegate { return skinsB; };
            UserAssetPackArchive.CustomThemesDirectoryOverride = delegate { return themesB; };

            var prefB = new AudioBindings { ThemeStyle = "graphite", WarningThreshold = 30 };
            UserAssetPackSummary impSum;
            var devsB = new List<AssetPackDeviceRef> { new AssetPackDeviceRef("dev-mouse-1", "ROG Delta II") };
            Check(UserAssetPackArchive.ImportAssetPack(packZip, prefB, devsB, out impSum, out err), "import asset pack into B succeeds: " + err);
            Check(impSum.CardImageCount == 1 && impSum.MatchedDeviceCount == 1 && impSum.SkinCount == 1 && impSum.SkinAssetCount == 1 && impSum.ThemeCount == 1, "import summary matches exported counts");
            Check(prefB.ThemeStyle == "graphite" && prefB.WarningThreshold == 30, "asset pack import never overwrites host preferences");
            Check(File.Exists(Path.Combine(skinsB, "my-test-skin.json")) && File.Exists(Path.Combine(skinsB, "textures", "bg-glow.png")), "skin JSON and relative PNG texture restored");
            Check(File.Exists(Path.Combine(themesB, "midnight.json")), "custom theme file restored");

            // 6) Verify .mfbackup restores skin PNG texture & custom theme
            File.Delete(Path.Combine(skinsB, "textures", "bg-glow.png"));
            File.Delete(Path.Combine(themesB, "midnight.json"));
            AudioBindings restored;
            ConfigBackupSummary rSum;
            Check(ConfigBackupArchive.ImportBackup(backupFile, out restored, out rSum, out err), "mfbackup import succeeds: " + err);
            Check(File.Exists(Path.Combine(skinsB, "textures", "bg-glow.png")), "mfbackup restores skin relative PNG asset");
            Check(File.Exists(Path.Combine(themesB, "midnight.json")), "mfbackup restores custom theme asset");

            // 7) Security gates: Zip-Slip, fake PNG, and malicious script skin must all be blocked
            string badSlipZip = Path.Combine(exportDir, "bad-slip.zip");
            using (var fs = new FileStream(badSlipZip, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create)) {
                var e = zip.CreateEntry("../evil.json");
                using (var s = e.Open()) { byte[] b = Encoding.UTF8.GetBytes("{}"); s.Write(b, 0, b.Length); }
            }
            Check(!UserAssetPackArchive.ImportAssetPack(badSlipZip, prefB, devsB, out impSum, out err), "zip-slip path rejected");

            string badSkinZip = Path.Combine(exportDir, "bad-skin.zip");
            using (var fs = new FileStream(badSkinZip, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create)) {
                var e1 = zip.CreateEntry("custom-skins/evil.json");
                using (var s = e1.Open()) { byte[] b = Encoding.UTF8.GetBytes("{\"schema\":1,\"id\":\"evil\",\"elements\":[{\"type\":\"text\",\"text\":\"<script>alert(1)</script>\"}]}"); s.Write(b, 0, b.Length); }
                var e2 = zip.CreateEntry("custom-skins/fake.png");
                using (var s = e2.Open()) { byte[] b = Encoding.UTF8.GetBytes("not a real png file"); s.Write(b, 0, b.Length); }
            }
            Check(!UserAssetPackArchive.ImportAssetPack(badSkinZip, prefB, devsB, out impSum, out err), "malicious script skin and fake PNG rejected");

            // 8) Single .json skin file import works cleanly
            string singleSkin = Path.Combine(exportDir, "solo.json");
            File.WriteAllText(singleSkin, skinJson.Replace("my-test-skin", "solo-skin"), Encoding.UTF8);
            Check(UserAssetPackArchive.ImportAssetPack(singleSkin, prefB, devsB, out impSum, out err) && impSum.SkinCount == 1, "single skin json import succeeds: " + err);

            Console.WriteLine("ASSET_PACK_TESTS_OK: " + checks + " checks passed");
            return 0;
        } catch (Exception ex) {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        } finally {
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR", prevDataEnv);
            SkinPluginLauncher.UserSkinsDirectoryOverride = prevSkinDir;
            UserAssetPackArchive.CustomThemesDirectoryOverride = prevThemeDir;
            UserAssetPackArchive.OpenFolderOverride = prevOpenFolder;
            UserAssetPackArchive.RevealFileOverride = prevReveal;
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception ex) { SafeDiagnostic.Transition("asset_pack_test", "cleanup_err:" + ex.GetType().Name); }
        }
    }
}
