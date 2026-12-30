using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using MyFinderLauncher;

static class LauncherTests {
    static int passed;
    static void Check(bool condition, string name) {
        if (!condition) throw new Exception("FAIL " + name);
        passed++;
    }

    static void CreateCompleteRoot(string root) {
        Directory.CreateDirectory(Path.Combine(root, "outputs"));
        Directory.CreateDirectory(Path.Combine(root, "engine", "runtime"));
        File.WriteAllText(Path.Combine(root, "outputs", "AtkMouseBattery.exe"), "stub-exe");
        File.WriteAllText(Path.Combine(root, "engine", "server.py"), "# stub");
        File.WriteAllText(Path.Combine(root, "engine", "runtime", "python.exe"), "stub-py");
    }

    static void CheckFrame(Bitmap frame, int size) {
        int hi = size - 1;
        Check(frame.Size == new Size(size, size) && frame.GetPixel(size / 2, size / 2).A != 0,
            "nonempty app icon " + size);
        Check(frame.GetPixel(0, 0).A == 0 && frame.GetPixel(hi, 0).A == 0 &&
            frame.GetPixel(0, hi).A == 0 && frame.GetPixel(hi, hi).A == 0, "transparent icon corners " + size);
    }

    static void TestAppIcon(string repoRoot) {
        string path = Path.Combine(repoRoot, "assets", "app-icon.ico");
        byte[] ico = File.ReadAllBytes(path);
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        Check(ico.Length <= 110000 && BitConverter.ToUInt16(ico, 4) == sizes.Length, "ICO frame count and budget");
        for (int i = 0; i < sizes.Length; i++) {
            int size = sizes[i], entry = 6 + 16 * i;
            int length = BitConverter.ToInt32(ico, entry + 8), offset = BitConverter.ToInt32(ico, entry + 12);
            Check(ico[entry] == (size % 256) && ico[entry + 1] == ico[entry] &&
                BitConverter.ToUInt16(ico, entry + 6) == 32 && offset + length <= ico.Length, "ICO entry " + size);
            // Framework Icon may choose 128 for a 256 request (directory width byte 0).
            // Also decode each large PNG directly so a bad 256 payload cannot go unnoticed.
            using (var icon = new Icon(path, size, size))
            // The Framework file-backed ToBitmap fast path assumes DIB bytes even for a PNG.
            // Use the actual Win32 icon handle for those frames, as the shell and Form.Icon do.
            using (var native = Icon.FromHandle(icon.Handle))
            using (Bitmap frame = size >= 96 ? native.ToBitmap() : icon.ToBitmap()) {
                Check(frame.Width == size || (size == 256 && frame.Width == 128), "native icon selection " + size);
                CheckFrame(frame, frame.Width);
            }
            if (size <= 64) {
                Check(BitConverter.ToInt32(ico, offset) == 40 && BitConverter.ToUInt16(ico, offset + 14) == 32,
                    "classic 32-bit DIB " + size);
            } else {
                Check(BitConverter.ToUInt32(ico, offset) == 0x474e5089 && ico[offset + 25] == 6, "RGBA PNG " + size);
                using (var stream = new MemoryStream(ico, offset, length, false))
                using (var png = new Bitmap(stream)) CheckFrame(png, size);
            }
        }
    }

    static void TestTransientDetection(string root) {
        string fakeTemp = Path.Combine(root, "CustomTemp");
        Check(LauncherPolicy.IsTransientPath(Path.Combine(fakeTemp, "MyFinder Device Battery.exe"), fakeTemp), "detects explicit %TEMP% root");
        Check(LauncherPolicy.IsTransientPath(@"C:\Users\Demo\AppData\Local\Temp\MyFinder Device Battery.exe", @"D:\OtherTemp"), "detects AppData Local Temp");
        Check(LauncherPolicy.IsTransientPath(@"C:\Windows\Temp\7zO1A2B3C4\MyFinder Device Battery.exe", @"D:\OtherTemp"), "detects Windows Temp");
        Check(LauncherPolicy.IsTransientPath(@"D:\Work\Temp\Rar$EXa1234.5678\MyFinder Device Battery.exe", @"C:\Temp"), "detects WinRAR preview folder");
        Check(LauncherPolicy.IsTransientPath(@"D:\Work\Temp\7zO9a8b7c6d\MyFinder Device Battery.exe", @"C:\Temp"), "detects 7-Zip preview folder");
        Check(LauncherPolicy.IsTransientPath(@"D:\Work\Temp\Bandizip_123\MyFinder Device Battery.exe", @"C:\Temp"), "detects Bandizip preview folder");
        Check(LauncherPolicy.IsTransientPath(@"D:\Work\Temp\360zip_tmp\MyFinder Device Battery.exe", @"C:\Temp"), "detects 360zip preview folder");
        Check(!LauncherPolicy.IsTransientPath(@"D:\Tools\MyFinderDeviceBattery\MyFinder Device Battery.exe", fakeTemp), "ordinary D: extracted folder is not transient");
        Check(!LauncherPolicy.IsTransientPath(@"C:\Users\Demo\Desktop\MyFinder\MyFinder Device Battery.exe", fakeTemp), "Desktop extracted folder is not transient");
    }

    static void TestForwardArguments() {
        Check(LauncherPolicy.BuildForwardArguments(new string[0]) == "--show --takeover", "default launch adds --show --takeover");
        Check(LauncherPolicy.BuildForwardArguments(new[] { "--show" }) == "--show --takeover", "preserves --show and adds --takeover");
        Check(LauncherPolicy.BuildForwardArguments(new[] { "--show-updated" }) == "--show-updated --takeover", "preserves --show-updated and adds --takeover");
        Check(LauncherPolicy.BuildForwardArguments(new[] { "--show", "--takeover" }) == "--show --takeover", "does not duplicate --show --takeover");
        Check(LauncherPolicy.BuildForwardArguments(new[] { "--exit" }) == "--exit", "offline --exit subcommand forwarded verbatim");
        Check(LauncherPolicy.BuildForwardArguments(new[] { "--preview", @"D:\a b\out" }) == "--preview \"D:\\a b\\out\"", "offline --preview preserves quoting without adding --show");
        Check(LauncherPolicy.BuildForwardArguments(new[] { "--silent" }) == "", "--silent strips flag and launches quietly without --show --takeover");
        Check(LauncherPolicy.BuildForwardArguments(new[] { "--quiet" }) == "", "--quiet strips flag and launches quietly without --show --takeover");
    }

    static void TestSlotPointerAndRecovery(string root) {
        string tempDir = Path.Combine(root, "slot-temp");
        string dataDir = Path.Combine(root, "slot-data");
        string localAppData = Path.Combine(root, "slot-localappdata");
        string installRoot = Path.Combine(root, "slot-install");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(localAppData);
        Directory.CreateDirectory(installRoot);

        Check(LauncherPolicy.IsValidSlotName("app-2.5.0"), "accepts stable slot name");
        Check(LauncherPolicy.IsValidSlotName("app-2.5.0-beta.3"), "accepts beta slot name");
        Check(!LauncherPolicy.IsValidSlotName("app-..\\evil"), "rejects traversal slot name");
        Check(!LauncherPolicy.IsValidSlotName("app-2.5"), "rejects incomplete semver slot name");
        Check(!LauncherPolicy.IsValidSlotName("other-2.5.0"), "rejects non-app prefix slot name");

        CreateCompleteRoot(Path.Combine(installRoot, "app-2.4.4"));
        CreateCompleteRoot(Path.Combine(installRoot, "app-2.5.0"));
        File.WriteAllText(Path.Combine(installRoot, "current.json"),
            "{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"activeVersion\":\"2.5.0\",\"activeSlot\":\"app-2.5.0\",\"previousVersion\":\"2.4.4\",\"previousSlot\":\"app-2.4.4\"}",
            new UTF8Encoding(false));

        // 1) Normal slot routing
        var d1 = LauncherPolicy.Decide(Path.Combine(installRoot, "MyFinder Device Battery.exe"), new[] { "--silent" }, tempDir, dataDir, localAppData);
        Check(d1.Kind == LauncherDecisionKind.LaunchLocal && d1.TargetExecutable.Equals(Path.Combine(installRoot, "app-2.5.0", "outputs", "AtkMouseBattery.exe"), StringComparison.OrdinalIgnoreCase), "current.json routes launcher to activeSlot executable");
        Check(d1.ForwardArguments == "", "--silent forwards empty quiet args to slot executable");

        // 2) Active slot missing/corrupt falls back to previousSlot
        File.Delete(Path.Combine(installRoot, "app-2.5.0", "engine", "server.py"));
        var d2 = LauncherPolicy.Decide(Path.Combine(installRoot, "MyFinder Device Battery.exe"), new string[0], tempDir, dataDir, localAppData);
        Check(d2.Kind == LauncherDecisionKind.LaunchLocal && d2.TargetExecutable.Equals(Path.Combine(installRoot, "app-2.4.4", "outputs", "AtkMouseBattery.exe"), StringComparison.OrdinalIgnoreCase), "broken activeSlot falls back to previousSlot");
        Check(d2.ForwardArguments == "--show --takeover", "double click still forwards --show --takeover in slot mode");

        // 3) Switching journal + incomplete target prefers journal previousSlot
        CreateCompleteRoot(Path.Combine(installRoot, "app-2.5.1"));
        File.Delete(Path.Combine(installRoot, "app-2.5.1", "engine", "server.py"));
        File.WriteAllText(Path.Combine(installRoot, "current.json"),
            "{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"activeVersion\":\"2.5.1\",\"activeSlot\":\"app-2.5.1\",\"previousVersion\":\"2.4.4\",\"previousSlot\":\"app-2.4.4\"}",
            new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(installRoot, "slot-journal.json"),
            "{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"state\":\"switching\",\"targetSlot\":\"app-2.5.1\",\"previousSlot\":\"app-2.4.4\"}",
            new UTF8Encoding(false));
        var d3 = LauncherPolicy.Decide(Path.Combine(installRoot, "MyFinder Device Battery.exe"), new string[0], tempDir, dataDir, localAppData);
        Check(d3.Kind == LauncherDecisionKind.LaunchLocal && d3.TargetExecutable.Equals(Path.Combine(installRoot, "app-2.4.4", "outputs", "AtkMouseBattery.exe"), StringComparison.OrdinalIgnoreCase), "switching journal with half-written targetSlot falls back to previousSlot");

        // 4) FindInstalledCopy discovers parallel-slot installation from receipt
        File.WriteAllText(Path.Combine(dataDir, "install.json"),
            "{\"AppId\":\"myfinder-device-battery\",\"Schema\":2,\"InstallDirectory\":\"" + installRoot.Replace("\\", "\\\\") + "\"}",
            new UTF8Encoding(false));
        string found = LauncherPolicy.FindInstalledCopy(dataDir, localAppData, tempDir);
        Check(found != null && found.Equals(Path.Combine(installRoot, "app-2.4.4", "outputs", "AtkMouseBattery.exe"), StringComparison.OrdinalIgnoreCase), "FindInstalledCopy resolves healthy slot executable from receipt");

        // 5) Malicious pointer with traversal slot rejected; falls back to safe scanned slot
        File.WriteAllText(Path.Combine(installRoot, "current.json"),
            "{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"activeVersion\":\"9.9.9\",\"activeSlot\":\"../evil\",\"previousSlot\":\"\"}",
            new UTF8Encoding(false));
        var d4 = LauncherPolicy.Decide(Path.Combine(installRoot, "MyFinder Device Battery.exe"), new string[0], tempDir, dataDir, localAppData);
        Check(d4.Kind == LauncherDecisionKind.LaunchLocal && d4.TargetExecutable.Equals(Path.Combine(installRoot, "app-2.4.4", "outputs", "AtkMouseBattery.exe"), StringComparison.OrdinalIgnoreCase), "traversal activeSlot rejected and falls back to healthy scanned slot");

        // 6) Compiled launcher end-to-end slot handoff with --silent
        string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        string slotExeRoot = Path.Combine(root, "slot-e2e");
        string slotDir = Path.Combine(slotExeRoot, "app-2.5.0");
        Directory.CreateDirectory(Path.Combine(slotDir, "outputs"));
        Directory.CreateDirectory(Path.Combine(slotDir, "engine", "runtime"));
        File.WriteAllText(Path.Combine(slotDir, "engine", "server.py"), "# stub");
        File.WriteAllText(Path.Combine(slotDir, "engine", "runtime", "python.exe"), "stub");
        string markerPath = Path.Combine(slotExeRoot, "slot-handoff-args.txt");
        string stubCs = Path.Combine(slotExeRoot, "stub-slot.cs");
        File.WriteAllText(stubCs,
            "using System; using System.IO;\n" +
            "static class StubSlot { static void Main(string[] args) { File.WriteAllText(@\"" + markerPath.Replace("\"", "\"\"") + "\", \"CALLED:\" + string.Join(\" \", args)); } }\n",
            new UTF8Encoding(false));
        RunCsc(compiler, "/nologo /target:winexe /platform:x64 \"/out:" + Path.Combine(slotDir, "outputs", "AtkMouseBattery.exe") + "\" \"" + stubCs + "\"");
        File.WriteAllText(Path.Combine(slotExeRoot, "current.json"),
            "{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"activeVersion\":\"2.5.0\",\"activeSlot\":\"app-2.5.0\",\"previousSlot\":\"\"}",
            new UTF8Encoding(false));
        string launcherExe = Path.Combine(slotExeRoot, "MyFinder Device Battery.exe");
        string launcherSrc = Path.Combine(Environment.CurrentDirectory, "scripts", "launcher", "MyFinderLauncher.cs");
        if (File.Exists(launcherSrc)) {
            string iconPath = Path.Combine(Environment.CurrentDirectory, "assets", "app-icon.ico");
            string manifestPath = Path.Combine(Environment.CurrentDirectory, "scripts", "app.manifest");
            RunCsc(compiler,
                "/nologo /target:winexe /platform:x64 /optimize+ \"/win32icon:" + iconPath + "\" \"/win32manifest:" + manifestPath +
                "\" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll \"/out:" + launcherExe + "\" \"" + launcherSrc + "\"");
            using (var proc = Process.Start(new ProcessStartInfo(launcherExe, "--silent") { WorkingDirectory = slotExeRoot, UseShellExecute = false })) {
                Check(proc != null && proc.WaitForExit(10000) && proc.ExitCode == 0, "compiled slot launcher exits immediately with code 0");
            }
            var wait = Stopwatch.StartNew();
            while (!File.Exists(markerPath) && wait.ElapsedMilliseconds < 5000) System.Threading.Thread.Sleep(25);
            Check(File.Exists(markerPath) && File.ReadAllText(markerPath) == "CALLED:", "compiled slot launcher invoked app-2.5.0 quietly with no --show --takeover");
        }
    }

    static void TestDecisions(string root) {
        string tempDir = Path.Combine(root, "temp-sim");
        string dataDir = Path.Combine(root, "data-sim");
        string localAppData = Path.Combine(root, "localappdata-sim");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(localAppData);

        // 1) Normal complete extracted directory -> LaunchLocal
        string normalRoot = Path.Combine(root, "extracted-ok");
        CreateCompleteRoot(normalRoot);
        var d1 = LauncherPolicy.Decide(Path.Combine(normalRoot, "MyFinder Device Battery.exe"), new string[0], tempDir, dataDir, localAppData);
        Check(d1.Kind == LauncherDecisionKind.LaunchLocal, "normal complete folder decides LaunchLocal");
        Check(d1.TargetExecutable.Equals(Path.Combine(normalRoot, "outputs", "AtkMouseBattery.exe"), StringComparison.OrdinalIgnoreCase), "targets outputs\\AtkMouseBattery.exe");
        Check(d1.ForwardArguments == "--show --takeover", "forwards --show --takeover");

        // 2) Incomplete extracted directory (missing engine/server.py) -> IncompletePayload
        string partialRoot = Path.Combine(root, "extracted-partial");
        Directory.CreateDirectory(Path.Combine(partialRoot, "outputs"));
        File.WriteAllText(Path.Combine(partialRoot, "outputs", "AtkMouseBattery.exe"), "stub-exe");
        var d2 = LauncherPolicy.Decide(Path.Combine(partialRoot, "MyFinder Device Battery.exe"), new string[0], tempDir, dataDir, localAppData);
        Check(d2.Kind == LauncherDecisionKind.IncompletePayload, "incomplete folder decides IncompletePayload");
        Check(d2.MissingSummary.Contains(@"engine\server.py") && d2.MissingSummary.Contains(@"engine\runtime\python.exe"), "missing summary lists absent engine files");

        // 3) Transient preview with NO installed copy -> BlockedTransient
        string previewDir = Path.Combine(tempDir, "7zO1234abcd");
        Directory.CreateDirectory(previewDir);
        var d3 = LauncherPolicy.Decide(Path.Combine(previewDir, "MyFinder Device Battery.exe"), new string[0], tempDir, dataDir, localAppData);
        Check(d3.Kind == LauncherDecisionKind.BlockedTransient, "transient folder with no fixed install decides BlockedTransient");

        // 4) Transient preview WITH default Programs\MyFinderDeviceBattery installed copy -> OfferInstalledCopy
        string defaultInstalledRoot = Path.Combine(localAppData, "Programs", "MyFinderDeviceBattery");
        CreateCompleteRoot(defaultInstalledRoot);
        var d4 = LauncherPolicy.Decide(Path.Combine(previewDir, "MyFinder Device Battery.exe"), new string[0], tempDir, dataDir, localAppData);
        Check(d4.Kind == LauncherDecisionKind.OfferInstalledCopy, "transient folder detects default fixed install copy");
        Check(d4.TargetExecutable.Equals(Path.Combine(defaultInstalledRoot, "outputs", "AtkMouseBattery.exe"), StringComparison.OrdinalIgnoreCase), "offers default installed AtkMouseBattery.exe");

        // 5) Transient preview WITH custom receipt InstallDirectory -> prefers receipt copy
        string customInstalledRoot = Path.Combine(root, "Custom中文Install");
        CreateCompleteRoot(customInstalledRoot);
        string receiptJson = "{\"AppId\":\"myfinder-device-battery\",\"Schema\":2,\"InstallDirectory\":\"" + customInstalledRoot.Replace("\\", "\\\\") + "\"}";
        File.WriteAllText(Path.Combine(dataDir, "install.json"), receiptJson, new UTF8Encoding(false));
        var d5 = LauncherPolicy.Decide(Path.Combine(previewDir, "MyFinder Device Battery.exe"), new string[0], tempDir, dataDir, localAppData);
        Check(d5.Kind == LauncherDecisionKind.OfferInstalledCopy, "transient folder prefers receipt fixed install copy");
        Check(d5.TargetExecutable.Equals(Path.Combine(customInstalledRoot, "outputs", "AtkMouseBattery.exe"), StringComparison.OrdinalIgnoreCase), "offers receipt-recorded AtkMouseBattery.exe");

        // 6) Verify preserve-assets reassurance copy matches contract
        Check(LauncherPolicy.PreserveAssetsNotice.Contains("自动保留全部自定义设备真机图") && LauncherPolicy.PreserveAssetsNotice.Contains("支持者勋章"), "reassurance notice preserved verbatim");

        // 7) Verify MOTW (Zone.Identifier) is NEVER deleted by LauncherPolicy
        string motwTarget = Path.Combine(normalRoot, "MyFinder Device Battery.exe");
        File.WriteAllText(motwTarget, "stub-launcher");
        bool motwWritten = false;
        try {
            File.WriteAllText(motwTarget + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            motwWritten = true;
        } catch (Exception) {
            motwWritten = false;
        }
        var dMotw = LauncherPolicy.Decide(motwTarget, new string[0], tempDir, dataDir, localAppData);
        Check(dMotw.Kind == LauncherDecisionKind.LaunchLocal, "normal folder with MOTW still resolves LaunchLocal");
        if (motwWritten) {
            string ads = File.ReadAllText(motwTarget + ":Zone.Identifier");
            Check(ads.Contains("ZoneId=3"), "launcher never strips Windows MOTW Zone.Identifier ADS");
        }
    }

    static void TestCompiledWinExeHandoff(string outputDir, string repoRoot) {
        string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        string fixtureRoot = Path.Combine(outputDir, "launcher-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(fixtureRoot, "outputs"));
        Directory.CreateDirectory(Path.Combine(fixtureRoot, "engine", "runtime"));
        File.WriteAllText(Path.Combine(fixtureRoot, "engine", "server.py"), "# stub");
        File.WriteAllText(Path.Combine(fixtureRoot, "engine", "runtime", "python.exe"), "stub");
        try {
            string stubCs = Path.Combine(fixtureRoot, "stub-target.cs");
            string markerPath = Path.Combine(fixtureRoot, "handoff-args.txt");
            File.WriteAllText(stubCs,
                "using System; using System.IO;\n" +
                "static class StubApp { static void Main(string[] args) { File.WriteAllText(@\"" + markerPath.Replace("\"", "\"\"") + "\", string.Join(\" \", args)); } }\n",
                new UTF8Encoding(false));
            RunCsc(compiler, "/nologo /target:winexe /platform:x64 \"/out:" + Path.Combine(fixtureRoot, "outputs", "AtkMouseBattery.exe") + "\" \"" + stubCs + "\"");

            string launcherExe = Path.Combine(fixtureRoot, "MyFinder Device Battery.exe");
            string launcherSrc = Path.Combine(repoRoot, "scripts", "launcher", "MyFinderLauncher.cs");
            string iconPath = Path.Combine(repoRoot, "assets", "app-icon.ico");
            string manifestPath = Path.Combine(repoRoot, "scripts", "app.manifest");
            RunCsc(compiler,
                "/nologo /target:winexe /platform:x64 /optimize+ \"/win32icon:" + iconPath + "\" \"/win32manifest:" + manifestPath +
                "\" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll \"/out:" + launcherExe + "\" \"" + launcherSrc + "\"");

            // Verify PE subsystem is Windows GUI (2 = IMAGE_SUBSYSTEM_WINDOWS_GUI, never console = 3)
            byte[] pe = File.ReadAllBytes(launcherExe);
            int peOffset = BitConverter.ToInt32(pe, 0x3C);
            ushort optionalMagic = BitConverter.ToUInt16(pe, peOffset + 24);
            int subsystemOffset = peOffset + 24 + 68;
            ushort subsystem = BitConverter.ToUInt16(pe, subsystemOffset);
            Check((optionalMagic == 0x20B || optionalMagic == 0x10B) && subsystem == 2, "compiled launcher is a true WinExe GUI subsystem (0 console window)");

            var sw = Stopwatch.StartNew();
            using (var proc = Process.Start(new ProcessStartInfo(launcherExe) { WorkingDirectory = fixtureRoot, UseShellExecute = false })) {
                Check(proc != null && proc.WaitForExit(10000) && proc.ExitCode == 0, "launcher hands off and exits immediately with code 0 (0 resident launcher process)");
            }
            Check(sw.ElapsedMilliseconds < 10000, "launcher exits promptly without staying resident");

            var wait = Stopwatch.StartNew();
            while (!File.Exists(markerPath) && wait.ElapsedMilliseconds < 5000) System.Threading.Thread.Sleep(25);
            Check(File.Exists(markerPath) && File.ReadAllText(markerPath) == "--show --takeover", "launched outputs\\AtkMouseBattery.exe received --show --takeover");
        } finally {
            try { if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, true); } catch (Exception ex) { Console.Error.WriteLine("Launcher fixture cleanup: " + ex.Message); }
        }
    }

    static void RunCsc(string compiler, string args) {
        using (var p = Process.Start(new ProcessStartInfo(compiler, args) {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })) {
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(30000);
            if (p.ExitCode != 0) throw new Exception("csc failed: " + stdout + " " + stderr);
        }
    }

    [STAThread]
    static int Main(string[] args) {
        string outputDir = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.GetTempPath();
        string repoRoot = args.Length > 1 ? Path.GetFullPath(args[1]) : Environment.CurrentDirectory;
        string root = Path.Combine(outputDir, "launcher-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            TestAppIcon(repoRoot);
            TestTransientDetection(root);
            TestForwardArguments();
            TestDecisions(root);
            TestSlotPointerAndRecovery(root);
            TestCompiledWinExeHandoff(outputDir, repoRoot);
            Console.WriteLine("PASS " + passed + " launcher checks; WinExe handoff & zero-MOTW-strip verified");
            return 0;
        } catch (Exception ex) {
            Console.Error.WriteLine(ex);
            return 1;
        } finally {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception ex) { Console.Error.WriteLine("Launcher fixture cleanup: " + ex.Message); }
        }
    }
}
