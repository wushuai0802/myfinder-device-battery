using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AtkBattery;
using AtkBatteryTray;

static class AdaptationEvidenceTests {
    static int checks;

    static void Check(bool condition, string message) {
        if (!condition) throw new Exception(message);
        checks++;
    }

    static void Reject(string install, string data, string output) {
        try {
            AdaptationEvidence.CreateStartInfo(install, data, output);
        } catch (ArgumentException) {
            checks++;
            return;
        }
        throw new Exception("Accepted a protected or invalid output path.");
    }

    static void RedactionVectors() {
        var method = typeof(AdaptationEvidence).GetMethod("RedactValueString", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Func<string,string> redact = delegate(string input) { return (string)method.Invoke(null, new object[] { input }); };
        string result = redact("密钥MFQQ-ABCD-1234-EFGH结尾和MF2F-A1-B2中文MF-SUP1.abc.def结束");
        Check(result == "密钥[redacted-token]结尾和[redacted-token]中文[redacted-token]结束", "Chinese adjacency on both sides");
        result = redact("头Authorization:Bearer abc.def-9==\r\nAuthorization: Basic QWxwaGE=\n后续Bearer XYZ_456尾ghp_abcdef结尾sk-test_1234完");
        Check(result == "头Authorization:[redacted-token]  Authorization: [redacted-token] 后续[redacted-token]尾[redacted-token]结尾[redacted-token]完", "multiple headers, padding and adjacent credentials");
        Check(redact("Authorization: Bearer\r\n abcdef123456\r\n电量 82%").EndsWith("Authorization: [redacted-token]  电量 82%"), "folded bearer header preserves the next diagnostic");
        string benign = "Logitech G Pro X / Razer SK-650 电池 82% 3.8V VID_046D&PID_C547 desk-stand firmware-MFQQ-board BearerMode";
        Check(redact(benign) == benign, "hardware, embedded prefixes and ordinary diagnostics survive");

        string path = Path.Combine("contracts", "redaction-vectors.json");
        Check(File.Exists(path), "redaction-vectors.json corpus exists: " + path);
        if (!File.Exists(path)) return;
        var corpus = PackJson.Object(PackJson.Parse(Encoding.UTF8.GetBytes(File.ReadAllText(path, Encoding.UTF8))));
        Check(PackJson.Integer(corpus["schema"]) == 1, "shared redaction schema");
        var vectors = PackJson.Array(corpus["vectors"]);
        Check(vectors.Count > 0, "shared redaction vectors present");
        var vectorReport = new FeedbackReport("2.3.0", "11", null, null, null, null, null);
        foreach (var item in vectors) {
            var vector = PackJson.Object(item);
            string id = PackJson.String(vector["id"]);
            string input = PackJson.String(vector["input"]);
            string clean = redact(input);
            string diag = SafeDiagnostic.Clean(input);
            string field = FeedbackReport.CleanField(input);
            string desc = input.Trim().Length < 5 ? ("ctx: " + input) : input;
            if (desc.Length > 1900) {
                int cut = 1900;
                if (Char.IsHighSurrogate(desc[cut - 1])) cut--;
                desc = desc.Substring(0, cut);
            }
            var vecBrowser = vectorReport.BrowserSubmission("other", desc, false, null);
            foreach (var forbidden in PackJson.Array(vector["mustNotContain"])) {
                string secret = PackJson.String(forbidden);
                Check(!clean.Contains(secret), id + " removes sensitive text");
                Check(!diag.Contains(secret), id + " SafeDiagnostic removes sensitive text");
                Check(!field.Contains(secret), id + " FeedbackReport.CleanField removes sensitive text");
                Check(!vecBrowser.Text.Contains(secret), id + " BrowserSubmission.Text removes sensitive text");
                Check(!vecBrowser.Url.Contains(secret) && !vecBrowser.Url.Contains(Uri.EscapeDataString(secret)), id + " BrowserSubmission.Url removes sensitive text");
            }
            foreach (var retained in PackJson.Array(vector["mustContain"])) {
                string keep = PackJson.String(retained);
                Check(clean.Contains(keep), id + " preserves diagnostics");
                Check(diag.Contains(keep), id + " SafeDiagnostic preserves diagnostics");
            }
        }
        string sampleDiag = SafeDiagnostic.Clean("2026-12-28T04:00:00Z VID:PID 373B:1278 密钥MF-SUP1.abc_123结尾\r\nAuthorization: Bearer tok_987654\r\nghp_abcdef123456");
        Check(sampleDiag.Contains("2026-12-28T04:00:00Z") && sampleDiag.Contains("373B:1278") && !sampleDiag.Contains("MF-SUP1.abc_123") && !sampleDiag.Contains("tok_987654") && !sampleDiag.Contains("ghp_abcdef123456"), "SafeDiagnostic preserves timestamp/VID:PID and scrubs secrets");
        string pathDiag = SafeDiagnostic.Clean("C:/Users/Alice/AppData/file.txt \\\\NAS\\share\\secret.txt C:\\Users\\John Doe\\AppData\\foo.txt | at App.Run() https://example.com/status 400/800/1600/3200");
        Check(!pathDiag.Contains("Alice") && !pathDiag.Contains("\\\\NAS") && !pathDiag.Contains("John Doe") && pathDiag.Contains("at App.Run()") && pathDiag.Contains("https://example.com/status") && pathDiag.Contains("400/800/1600/3200"), "SafeDiagnostic scrubs forward-slash, UNC and spaced paths without harming URLs or stack traces");
        string unhandled = SafeDiagnostic.FormatUnhandledException(new InvalidOperationException("Failed C:\\Users\\John Doe\\cfg.json | Bearer tok_unhandled MF-SUP1.unh_123"));
        Check(!unhandled.Contains("John Doe") && !unhandled.Contains("tok_unhandled") && !unhandled.Contains("unh_123") && unhandled.Contains("[path]") && unhandled.Contains("[redacted-token]"), "SafeDiagnostic.FormatUnhandledException scrubs paths and tokens");
        string cleanField = FeedbackReport.CleanField("Device MFQQ-ABCD-1234 sk-abcdef123456");
        Check(!cleanField.Contains("MFQQ-ABCD-1234") && !cleanField.Contains("sk-abcdef123456"), "FeedbackReport.CleanField scrubs project codes and sk- keys");
        var report = new FeedbackReport("2.3.0", "11", null, null, null, null, null);
        var browser = report.BrowserSubmission("other", "Test MF2F-1234-5678 Cookie: sid=xyz123", true, "extra MF-LEASE1.lease_999");
        Check(!browser.Text.Contains("MF2F-1234-5678") && !browser.Text.Contains("sid=xyz123") && !browser.Text.Contains("lease_999"), "BrowserSubmission clipboard scrubs secrets");
        Check(!browser.Url.Contains("MF2F-1234-5678") && !browser.Url.Contains("sid%3Dxyz123") && !browser.Url.Contains("xyz123"), "BrowserSubmission URL scrubs secrets");
        string pemClean = SafeDiagnostic.Clean("-----BEGIN PRIVATE KEY-----\r\nFAKEKEYMATERIAL12345\r\n-----END PRIVATE KEY-----");
        Check(!pemClean.Contains("FAKEKEYMATERIAL12345") && !pemClean.Contains("BEGIN PRIVATE KEY"), "SafeDiagnostic scrubs PEM private key");
    }

    [STAThread] static int Main(string[] args) {
        try {
            RedactionVectors();
            string root = Path.Combine(Path.GetFullPath(args[0]), "adaptation evidence");
            string install = Path.Combine(root, "app");
            string engine = Path.Combine(install, "engine");
            string runtime = Path.Combine(engine, "runtime");
            string data = Path.Combine(root, "data");
            string sibling = Path.Combine(root, "data-export");
            Directory.CreateDirectory(runtime);
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(sibling);
            string interpreter = Path.Combine(runtime, "python.exe");
            string script = Path.Combine(engine, "hid_inventory.py");
            string output = Path.Combine(sibling, "设备资料 01.txt");
            File.WriteAllText(interpreter, "");
            File.WriteAllText(script, "");

            var start = AdaptationEvidence.CreateStartInfo(install, data, output);
            Check(start.FileName == interpreter && start.WorkingDirectory == engine, "Bundled runtime and script directory.");
            Check(!start.UseShellExecute && start.CreateNoWindow, "The exporter uses a direct hidden process.");
            Check(start.Arguments == "-I -B \"" + script + "\" --out \"" + output + "\"", "Exact argument list with spaces and Unicode.");
            Check(!File.Exists(output), "Constructing the command produces no file.");

            var compactStart = AdaptationEvidence.CreateCompactStartInfo(install, 12000, new[] { "3554:fa09", "bad-token", "05ac:024f", "3554:FA09" });
            Check(compactStart.RedirectStandardOutput && compactStart.StandardOutputEncoding == Encoding.UTF8 && !compactStart.UseShellExecute && compactStart.CreateNoWindow, "Compact collector redirects UTF-8 stdout without window.");
            Check(compactStart.Arguments == "-I -B \"" + script + "\" --stdout --compact --max-chars 12000 --priority 3554:FA09,05AC:024F", "Compact start info filters, deduplicates, and formats priority VID:PIDs.");

            // Packaged layout has AtkMouseBattery.exe inside outputs\ while engine\ lives at parent install root.
            string outputsDir = Path.Combine(install, "outputs");
            Directory.CreateDirectory(outputsDir);
            Check(AdaptationEvidence.ResolveInstallRoot(outputsDir).Equals(install, StringComparison.OrdinalIgnoreCase), "ResolveInstallRoot resolves parent install root from packaged outputs directory.");
            Check(AdaptationEvidence.ResolveInstallRoot(install).Equals(install, StringComparison.OrdinalIgnoreCase), "ResolveInstallRoot keeps direct install root when engine is sibling.");
            var fullStdoutStart = AdaptationEvidence.CreateFullStdoutStartInfo(install);
            Check(fullStdoutStart.Arguments == "-I -B \"" + script + "\" --stdout" && fullStdoutStart.RedirectStandardOutput && fullStdoutStart.RedirectStandardError, "CreateFullStdoutStartInfo builds full --stdout fallback command.");

            // ExportDetailed captures stderr permission failure and surfaces clear Chinese guidance instead of opaque failure.
            string cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            if (File.Exists(cmdExe)) {
                var permFail = new System.Diagnostics.ProcessStartInfo(cmdExe, "/c echo PermissionError: [WinError 5] Access is denied 1>&2 & exit /b 2") {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var permRes = AdaptationEvidence.ExportDetailed(permFail, null, null);
                Check(!permRes.Succeeded && permRes.ErrorCode == "permission_denied" && permRes.UserMessage.Contains("权限"),
                    "ExportDetailed classifies PermissionError stderr and surfaces clear permission message.");

                var genericFail = new System.Diagnostics.ProcessStartInfo(cmdExe, "/c exit /b 7") {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var genRes = AdaptationEvidence.ExportDetailed(genericFail, null, null);
                Check(!genRes.Succeeded && genRes.ErrorCode == "exit_7" && genRes.UserMessage.Contains("7"),
                    "ExportDetailed reports non-zero exit code clearly.");

                // CollectCompact captures UTF-8 stdout, strips BOM/whitespace, and safely disposes wait handles on both success and timeout
                var okCompact = new System.Diagnostics.ProcessStartInfo(cmdExe, "/c echo {\"schema\":1,\"compact\":true}") {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                string collected = AdaptationEvidence.CollectCompact(okCompact, 5000);
                Check(collected == "{\"schema\":1,\"compact\":true}", "CollectCompact captures child stdout cleanly via BoundedStreamCollector.");

                var timeoutCompact = new System.Diagnostics.ProcessStartInfo(cmdExe, "/c for /L %i in (1,1,2000000) do @rem") {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                Check(AdaptationEvidence.CollectCompact(timeoutCompact, 500) == null, "CollectCompact terminates hung child and disposes collector cleanly without ObjectDisposedException.");
            }

            // Value-only JSON sanitization preserves keys like "pid" while redacting paths, serials, MACs, and UUIDs
            string leaky = "{\"schema\":1,\"compact\":true,\"total\":1,\"included\":1,\"omitted\":0,\"interfaces\":[{\"vid\":\"05AC\",\"pid\":\"024F\",\"up\":\"FF13\",\"prod\":\"INFI75 SN: UNIT-999 C:\\\\Users\\\\alice\\\\a.txt AA:BB:CC:DD:EE:FF 12345678-1234-1234-1234-1234567890ab\"}]}";
            string sanitized = AdaptationEvidence.SanitizeCompactJson(leaky);
            Check(sanitized.Contains("\"pid\":\"024F\"") && sanitized.Contains("\"vid\":\"05AC\"") && !sanitized.Contains("UNIT-999") && !sanitized.Contains("alice") && !sanitized.Contains("AA:BB:CC:DD:EE:FF") && !sanitized.Contains("12345678-1234"), "SanitizeCompactJson preserves JSON keys and redacts leaked secrets/paths/MACs/UUIDs.");

            // Hard 20,000-char bound with priority interface pruning while preserving base report
            var sbBig = new StringBuilder("{\"schema\":1,\"compact\":true,\"total\":120,\"included\":120,\"omitted\":0,\"interfaces\":[");
            for (int i = 0; i < 120; i++) {
                if (i > 0) sbBig.Append(',');
                sbBig.Append("{\"vid\":\"3554\",\"pid\":\"FA").Append(i.ToString("X2")).Append("\",\"up\":\"FF02\",\"u\":\"0002\",\"prod\":\"Priority Device ").Append(i).Append(" ").Append(new string('X', 160)).Append("\"}");
            }
            sbBig.Append("]}");
            string bigBase = "BASE-HEADER\r\n" + new string('B', 7500);
            string combined = AdaptationEvidence.CombineDiagnostics(bigBase, true, sbBig.ToString(), true, 20000);
            Check(combined != null && combined.Length <= 20000 && combined.StartsWith(bigBase, StringComparison.Ordinal), "Combined diagnostics strictly respect 20,000-char hard limit and preserve base report first.");
            Check(combined.Contains(AdaptationEvidence.SectionHeader) && combined.Contains("\"vid\":\"3554\",\"pid\":\"FA00\"") && combined.Contains("\"omitted\":") && combined.EndsWith("]}", StringComparison.Ordinal), "Oversized compact JSON prunes trailing interfaces cleanly into valid JSON.");
            string adaptOnly = AdaptationEvidence.CombineDiagnostics(bigBase, false, sanitized, true, 20000);
            Check(adaptOnly != null && !adaptOnly.Contains("BASE-HEADER") && adaptOnly.Contains("\"pid\":\"024F\""), "Adaptation evidence can be sent without base diagnostics when explicitly selected.");
            Check(AdaptationEvidence.CombineDiagnostics(bigBase, false, sanitized, false, 20000) == null, "Unchecking both diagnostics and adaptation evidence yields null.");
            string unavailable = AdaptationEvidence.CombineDiagnostics("base", true, null, true, 20000);
            Check(unavailable.Contains("base") && unavailable.Contains(AdaptationEvidence.UnavailableNote), "Unavailable collector degrades cleanly to explicit note without failing.");
            Reject(install, data, "relative.txt");
            Reject(install, data, "C:relative.txt");
            Reject(install, data, @"\\example.invalid\share\inventory.txt");
            Reject(install, data, output + ":alternate-stream");
            Reject(install, data, Path.Combine(engine, "inventory.txt"));
            Reject(install, data, Path.Combine(data, "inventory.txt"));
            Reject(install, data, Path.Combine(root, "DATA", "case-insensitive.txt"));
            Reject(install, data, sibling);

            DeviceSettings.UseTransientConfiguration(new AudioBindings { RememberReadings = false, ReducedMotion = true });
            using (var owner = new TrayContext(false, delegate(bool readBattery) { return new MouseSnapshot(); },
                delegate(int dpi) { throw new InvalidOperationException(); })) {
                using (var cc = new ControlCenterForm(owner, ControlCenterPage.Diagnostics, null, null)) {
                    var exportBtns = cc.Controls.Find("ExportAdaptationEvidenceButton", true);
                    Check(exportBtns != null && exportBtns.Length == 1 && exportBtns[0].Enabled, "The export action is available on the Control Center diagnostics page.");
                }
            }
            CompatibilityCatalogHardeningChecks(root);
            AdaptationEvidenceHardeningChecks(root);
            Console.WriteLine("PASS " + checks + " adaptation export checks; fake paths and menu only");
            return 0;
        } catch (Exception error) {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void CompatibilityCatalogHardeningChecks(string root) {
        // 1. SafeTruncatePreview preserves UTF-16 surrogate pair boundaries cleanly.
        string surr = new string('A', 23999) + "\uD83D\uDE80tail";
        string cut = CompatibilityCatalog.SafeTruncatePreview(surr, 24000);
        Check(cut.Length == 23999 && !Char.IsSurrogate(cut[cut.Length - 1]),
            "CompatibilityCatalog.SafeTruncatePreview never splits UTF-16 surrogate pair at 24000 boundary");
        Check(CompatibilityCatalog.SafeTruncatePreview(null, 100) == "" && CompatibilityCatalog.SafeTruncatePreview("abc", 0) == "",
            "CompatibilityCatalog.SafeTruncatePreview handles null and non-positive limits");

        // 2. HasReparsePointInPath & ReadBoundedBytes allow regular files reached through an ancestor directory junction and shared-open reads.
        string realDir = Path.Combine(root, "compat-real");
        string juncDir = Path.Combine(root, "compat-junc");
        Directory.CreateDirectory(realDir);
        string realFile = Path.Combine(realDir, "sample.json");
        File.WriteAllText(realFile, "{\"ok\":true}", Encoding.UTF8);
        Check(!CompatibilityCatalog.HasReparsePointInPath(realFile) && CompatibilityCatalog.ReadBoundedBytes(realFile, 4096) != null,
            "CompatibilityCatalog.ReadBoundedBytes reads normal local file cleanly");
        using (var sharedHold = new FileStream(realFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) {
            Check(CompatibilityCatalog.ReadBoundedBytes(realFile, 4096) != null,
                "CompatibilityCatalog.ReadBoundedBytes succeeds while another handle holds shared read/write access");
        }
        bool created = false;
        try {
            using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + juncDir + "\" \"" + realDir + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })) {
                mk.WaitForExit(5000);
                created = mk.ExitCode == 0 && Directory.Exists(juncDir);
            }
            if (created) {
                string linkedFile = Path.Combine(juncDir, "sample.json");
                Check(!CompatibilityCatalog.HasReparsePointInPath(linkedFile),
                    "CompatibilityCatalog.HasReparsePointInPath allows normal leaf file beneath an ancestor directory junction");
                Check(CompatibilityCatalog.ReadBoundedBytes(linkedFile, 4096) != null,
                    "CompatibilityCatalog.ReadBoundedBytes reads regular file beneath an ancestor directory junction");
            }
        } finally {
            if (created && Directory.Exists(juncDir)) {
                try { Directory.Delete(juncDir, false); } catch (IOException) { /* temp junction cleanup */ }
            }
        }
    }

    static void AdaptationEvidenceHardeningChecks(string root) {
        // 1. SanitizeCompactJson strips Bidi controls, replaces lone \uD800/\uDC00 surrogates, preserves valid \uD83D\uDE80 pairs, and rejects malformed \u escapes/unterminated strings
        string dirtyJson = "{\"schema\":1,\"interfaces\":[{\"prod\":\"A\\u202EB\\uD800C\\uD83D\\uDE80D\\u 041E\\uZZZZ\"}]}";
        string cleaned = AdaptationEvidence.SanitizeCompactJson(dirtyJson);
        Check(cleaned != null && !cleaned.Contains("\u202E") && cleaned.Contains("\uD83D\uDE80") && cleaned.Contains("\uFFFD"),
            "SanitizeCompactJson strips Bidi overrides, preserves valid surrogate pairs, and replaces lone surrogates");
        Check(cleaned.Contains("041E") && cleaned.Contains("ZZZZ"),
            "SanitizeCompactJson rejects whitespace/non-hex \\u escapes instead of misparsing");
        Check(AdaptationEvidence.SanitizeCompactJson("{\"interfaces\":[{\"prod\":\"unterminated}") == null,
            "SanitizeCompactJson rejects unterminated JSON string literals cleanly");

        // 2. TryWriteExportFromHost handles directory junction cleanly (returns false with linked_path, never throws unhandled InvalidDataException)
        string realDir = Path.Combine(root, "ae-real");
        string juncDir = Path.Combine(root, "ae-junc");
        Directory.CreateDirectory(realDir);
        var tryWrite = typeof(AdaptationEvidence).GetMethod("TryWriteExportFromHost", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        bool created = false;
        try {
            using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + juncDir + "\" \"" + realDir + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })) {
                mk.WaitForExit(5000);
                created = mk.ExitCode == 0 && Directory.Exists(juncDir);
            }
            if (created) {
                object[] invokeArgs = new object[] { Path.Combine(juncDir, "out.json"), "{\"ok\":true}", Path.Combine(root, "app"), null };
                bool wrote = (bool)tryWrite.Invoke(null, invokeArgs);
                Check(!wrote && (string)invokeArgs[3] == "linked_path",
                    "TryWriteExportFromHost catches InvalidDataException on junction path and reports linked_path");
            }
            object[] badArgs = new object[] { @"\\unc-server\share\out.json", "{\"ok\":true}", Path.Combine(root, "app"), null };
            bool uncWrote = (bool)tryWrite.Invoke(null, badArgs);
            Check(!uncWrote && (string)badArgs[3] == "invalid_path",
                "TryWriteExportFromHost rejects UNC fallback target paths");
            var redact = typeof(AdaptationEvidence).GetMethod("RedactValueString", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            string redacted = (string)redact.Invoke(null, new object[] { "tok=MF-SUP1.abc123.def456 q=MFQQ-ABCDEFGHJK t=MF2F-CA1B2C3D4E5-VKH4SXHL" });
            Check(!redacted.Contains("MF-SUP1.") && !redacted.Contains("MFQQ-") && !redacted.Contains("MF2F-") && redacted.Contains("[redacted-token]"),
                "RedactValueString redacts MF-SUP1, MFQQ, and MF2F supporter/join tokens");
        } finally {
            if (created && Directory.Exists(juncDir)) {
                try { Directory.Delete(juncDir, false); } catch (IOException) { /* temp junction cleanup */ }
            }
        }
    }
}
