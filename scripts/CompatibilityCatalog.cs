using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class CompatibilityCatalogEntry {
        internal string Id;
        internal string Name;
        internal string Kind;
        internal string VerificationLevel;
        internal string VerificationText;
        internal string TransportSummary;
        internal string[] VidPids;
        internal string MatchSummary;
        internal string SearchBlob;
    }

    // Offline hardware compatibility catalog backed by local engine/compatibility.json
    // and engine/families/builtin/*.json so mainland users can search supported models
    // and VID:PIDs instantaneously without visiting GitHub.
    internal static class CompatibilityCatalog {
        const int MaxCatalogFileBytes = 4 * 1024 * 1024;
        const int MaxFamilyFileBytes = 256 * 1024;
        const int MaxSourcePreviewBytes = 1024 * 1024;
        static readonly object Gate = new object();
        static readonly Regex VidPidRegex = new Regex(@"\b([0-9A-Fa-f]{4}):([0-9A-Fa-f]{4})\b", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
        static readonly Regex HexPairRegex = new Regex(@"\(\s*0x([0-9A-Fa-f]{4})\s*,\s*0x([0-9A-Fa-f]{4})\s*\)", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
        static List<CompatibilityCatalogEntry> cachedEntries;
        static int cachedReaderCount;
        static int cachedFamilyCount;

        [DataContract]
        sealed class RawCatalogRoot {
            [DataMember(Name = "nativeProfiles")] public RawNativeProfile[] NativeProfiles;
            [DataMember(Name = "readers")] public RawReaderEntry[] Readers;
        }

        [DataContract]
        sealed class RawNativeMatch {
            [DataMember(Name = "vendorId")] public string VendorId;
            [DataMember(Name = "productId")] public string ProductId;
        }

        [DataContract]
        sealed class RawNativeProfile {
            [DataMember(Name = "id")] public string Id;
            [DataMember(Name = "provider")] public string Provider;
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "kind")] public string Kind;
            [DataMember(Name = "verificationLevel")] public string VerificationLevel;
            [DataMember(Name = "transport")] public string Transport;
            [DataMember(Name = "match")] public RawNativeMatch Match;
        }

        [DataContract]
        sealed class RawReaderEntry {
            [DataMember(Name = "provider")] public string Provider;
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "kinds")] public string[] Kinds;
            [DataMember(Name = "verificationLevel")] public string VerificationLevel;
            [DataMember(Name = "source")] public string Source;
            [DataMember(Name = "matchScope")] public string MatchScope;
        }

        [DataContract]
        sealed class RawFamilyMatch {
            [DataMember(Name = "vid")] public string Vid;
            [DataMember(Name = "pid")] public string Pid;
            [DataMember(Name = "vendorId")] public string VendorId;
            [DataMember(Name = "productId")] public string ProductId;
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "productString")] public string ProductString;
        }

        [DataContract]
        sealed class RawFamilySpec {
            [DataMember(Name = "id")] public string Id;
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "kind")] public string Kind;
            [DataMember(Name = "verification")] public string Verification;
            [DataMember(Name = "verificationLevel")] public string VerificationLevel;
            [DataMember(Name = "matches")] public RawFamilyMatch[] Matches;
            [DataMember(Name = "devices")] public RawFamilyMatch[] Devices;
        }

        internal static int ReaderCount {
            get { EnsureLoaded(); return cachedReaderCount; }
        }

        internal static int FamilyCount {
            get { EnsureLoaded(); return cachedFamilyCount; }
        }

        internal static IList<CompatibilityCatalogEntry> AllEntries() {
            EnsureLoaded();
            return cachedEntries.AsReadOnly();
        }

        internal static List<CompatibilityCatalogEntry> Search(string query, int maxResults = 30) {
            EnsureLoaded();
            var list = cachedEntries;
            var results = new List<CompatibilityCatalogEntry>();
            if (list == null || list.Count == 0 || maxResults <= 0) return results;

            string trimmed = (query ?? "").Trim();
            if (trimmed.Length == 0) {
                int cap = Math.Min(maxResults, list.Count);
                for (int i = 0; i < cap; i++) results.Add(list[i]);
                return results;
            }

            string[] rawTokens = trimmed.Split(new[] { ' ', '\t', ',', '，', '/', '|' }, StringSplitOptions.RemoveEmptyEntries);
            var tokens = new List<string>(rawTokens.Length);
            for (int i = 0; i < rawTokens.Length; i++) {
                tokens.Add(rawTokens[i].ToLowerInvariant());
            }

            var exactVidPidMatches = new List<CompatibilityCatalogEntry>();
            var nameMatches = new List<CompatibilityCatalogEntry>();
            var scopeMatches = new List<CompatibilityCatalogEntry>();

            for (int i = 0; i < list.Count; i++) {
                var entry = list[i];
                if (entry == null) continue;
                string blob = entry.SearchBlob ?? "";
                bool allMatched = true;
                bool anyExactVidPid = false;
                bool allInName = true;

                string lowerName = (entry.Name ?? "").ToLowerInvariant();
                for (int t = 0; t < tokens.Count; t++) {
                    string tok = tokens[t];
                    string tokColon = tok.Length == 8 && IsHex8(tok) ? tok.Substring(0, 4) + ":" + tok.Substring(4, 4) : tok;
                    if (blob.IndexOf(tok, StringComparison.Ordinal) < 0 &&
                        blob.IndexOf(tokColon, StringComparison.Ordinal) < 0) {
                        allMatched = false;
                        break;
                    }
                    if (lowerName.IndexOf(tok, StringComparison.Ordinal) < 0) {
                        allInName = false;
                    }
                    if (entry.VidPids != null) {
                        for (int v = 0; v < entry.VidPids.Length; v++) {
                            if (String.Equals(entry.VidPids[v], tokColon, StringComparison.OrdinalIgnoreCase)) {
                                anyExactVidPid = true;
                                break;
                            }
                        }
                    }
                }
                if (!allMatched) continue;
                if (anyExactVidPid) exactVidPidMatches.Add(entry);
                else if (allInName) nameMatches.Add(entry);
                else scopeMatches.Add(entry);
            }

            AppendUpTo(results, exactVidPidMatches, maxResults);
            AppendUpTo(results, nameMatches, maxResults);
            AppendUpTo(results, scopeMatches, maxResults);
            return results;
        }

        internal static List<string> FindEntryIdsForVidPid(int vid, int pid) {
            EnsureLoaded();
            var ids = new List<string>();
            if (vid < 0 || vid > 0xFFFF || pid < 0 || pid > 0xFFFF || cachedEntries == null || cachedEntries.Count == 0) return ids;
            string needle = String.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:X4}:{1:X4}", vid, pid);
            for (int i = 0; i < cachedEntries.Count; i++) {
                var e = cachedEntries[i];
                if (e == null || e.VidPids == null || String.IsNullOrEmpty(e.Id)) continue;
                for (int j = 0; j < e.VidPids.Length; j++) {
                    if (String.Equals(e.VidPids[j], needle, StringComparison.OrdinalIgnoreCase)) {
                        if (!ids.Contains(e.Id)) ids.Add(e.Id);
                        break;
                    }
                }
            }
            return ids;
        }

        static void AppendUpTo(List<CompatibilityCatalogEntry> dest, List<CompatibilityCatalogEntry> src, int max) {
            for (int i = 0; i < src.Count && dest.Count < max; i++) {
                dest.Add(src[i]);
            }
        }

        static bool IsHex8(string s) {
            for (int i = 0; i < s.Length; i++) {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        internal static bool HasReparsePointInPath(string path) {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string full;
            try {
                full = Path.GetFullPath(path);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("compat_catalog", "path_normalize:" + ex.GetType().Name);
                return true;
            }
            for (string part = full; !String.IsNullOrEmpty(part); part = Path.GetDirectoryName(part)) {
                try {
                    FileAttributes attrs = File.GetAttributes(part);
                    if ((attrs & FileAttributes.ReparsePoint) != 0 && !AtkBattery.AdaptationEvidence.IsCloudPlaceholderReparsePoint(part)) return true;
                } catch (FileNotFoundException) {
                    continue;
                } catch (DirectoryNotFoundException) {
                    continue;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("compat_catalog", "attrs_error:" + ex.GetType().Name);
                    return true;
                }
            }
            return false;
        }

        internal static string SafeTruncatePreview(string text, int maxLen) {
            if (String.IsNullOrEmpty(text) || maxLen <= 0) return "";
            if (text.Length <= maxLen) return text;
            int cut = maxLen;
            while (cut > 0 && Char.IsHighSurrogate(text[cut - 1])) cut--;
            return cut > 0 ? text.Substring(0, cut) : "";
        }

        static string ResolveEngineDir() {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new[] {
                Path.Combine(baseDir, "engine"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "engine")),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "engine")),
                Path.Combine(Environment.CurrentDirectory, "engine")
            };
            for (int i = 0; i < candidates.Length; i++) {
                string compatPath = Path.Combine(candidates[i], "compatibility.json");
                if (File.Exists(compatPath) && !HasReparsePointInPath(compatPath)) return candidates[i];
            }
            return null;
        }

        static string FormatVerification(string level) {
            if (level == "A") return "A 级 · 本项目已实机验证";
            if (level == "B") return "B 级 · 上游实机验证";
            return "C 级 · 待实机验证";
        }

        static string FormatKind(string kind) {
            if (kind == "mouse") return "鼠标";
            if (kind == "keyboard") return "键盘";
            if (kind == "headset") return "耳机";
            if (kind == "gamepad") return "手柄";
            return "无线外设";
        }

        static string[] ExtractVidPids(string text) {
            if (String.IsNullOrEmpty(text)) return new string[0];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            try {
                var matches = VidPidRegex.Matches(text);
                for (int i = 0; i < matches.Count; i++) {
                    string pageCheck = matches[i].Groups[1].Value.ToUpperInvariant();
                    // Exclude obvious HID UsagePages like FF00..FFFF or 0001:0002/0006
                    if (pageCheck.StartsWith("FF", StringComparison.Ordinal) || pageCheck == "0001" || pageCheck == "000C") continue;
                    string vp = pageCheck + ":" + matches[i].Groups[2].Value.ToUpperInvariant();
                    if (seen.Add(vp)) list.Add(vp);
                }
                var hexPairs = HexPairRegex.Matches(text);
                for (int i = 0; i < hexPairs.Count; i++) {
                    string pageCheck = hexPairs[i].Groups[1].Value.ToUpperInvariant();
                    if (pageCheck.StartsWith("FF", StringComparison.Ordinal) || pageCheck == "0001" || pageCheck == "000C") continue;
                    string vp = pageCheck + ":" + hexPairs[i].Groups[2].Value.ToUpperInvariant();
                    if (seen.Add(vp)) list.Add(vp);
                }
            } catch (RegexMatchTimeoutException) {
                SafeDiagnostic.Transition("compat_catalog", "vidpid_regex_timeout");
            }
            return list.ToArray();
        }

        static string NormalizeHex4(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            int val;
            if (s.Length <= 4 && Int32.TryParse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out val)) {
                return val.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);
            }
            if (Int32.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out val) && val >= 0 && val <= 0xFFFF) {
                return val.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);
            }
            return null;
        }

        internal static byte[] ReadBoundedBytes(string path, int maxBytes) {
            if (String.IsNullOrWhiteSpace(path) || maxBytes <= 0) return null;
            try {
                string trimmed = path.Trim();
                if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)) return null;
                string full = Path.GetFullPath(trimmed);
                if (full.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(full) || HasReparsePointInPath(full)) return null;
                FileAttributes attrs = File.GetAttributes(full);
                if ((attrs & FileAttributes.Directory) != 0 || ((attrs & FileAttributes.ReparsePoint) != 0 && !AtkBattery.AdaptationEvidence.IsCloudPlaceholderReparsePoint(full))) return null;
                var info = new FileInfo(full);
                if (info.Length <= 0 || info.Length > maxBytes) return null;
                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var ms = new MemoryStream((int)Math.Min(info.Length, Math.Min((long)maxBytes, 1024L * 1024L)))) {
                    var buf = new byte[8192];
                    long total = 0;
                    int read;
                    while (true) {
                        long remaining = (long)maxBytes + 1L - total;
                        if (remaining <= 0) return null;
                        int toRead = (int)Math.Min(buf.Length, remaining);
                        read = fs.Read(buf, 0, toRead);
                        if (read <= 0) break;
                        total += read;
                        if (total > maxBytes) return null;
                        ms.Write(buf, 0, read);
                    }
                    return total > 0 ? ms.ToArray() : null;
                }
            } catch (IOException) {
                return null;
            } catch (UnauthorizedAccessException) {
                return null;
            } catch (ArgumentException) {
                return null;
            } catch (NotSupportedException) {
                return null;
            }
        }

        static bool IsPathWithinRoot(string rootDir, string candidatePath) {
            try {
                string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string fullCandidate = Path.GetFullPath(candidatePath);
                return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
            } catch (Exception) {
                return false;
            }
        }

        static void AppendFamilyMatches(RawFamilyMatch[] rows, HashSet<string> vpSet, List<string> vpList, StringBuilder modelNames) {
            if (rows == null) return;
            for (int m = 0; m < rows.Length; m++) {
                var match = rows[m];
                if (match == null) continue;
                string v = NormalizeHex4(match.Vid ?? match.VendorId);
                string p = NormalizeHex4(match.Pid ?? match.ProductId);
                if (v != null && p != null && vpSet.Add(v + ":" + p)) vpList.Add(v + ":" + p);
                if (!String.IsNullOrWhiteSpace(match.Name)) modelNames.Append(' ').Append(match.Name);
                if (!String.IsNullOrWhiteSpace(match.ProductString)) modelNames.Append(' ').Append(match.ProductString);
            }
        }

        static void EnsureLoaded() {
            lock (Gate) {
                if (cachedEntries != null) return;
                var entries = new List<CompatibilityCatalogEntry>();
                int readerCount = 0;
                int familyCount = 0;
                string engineDir = ResolveEngineDir();
                if (engineDir != null) {
                    string compatPath = Path.Combine(engineDir, "compatibility.json");
                    try {
                        byte[] rawBytes = ReadBoundedBytes(compatPath, MaxCatalogFileBytes);
                        if (rawBytes != null) {
                            int bomOffset = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF ? 3 : 0;
                            var ser = new DataContractJsonSerializer(typeof(RawCatalogRoot));
                            using (var ms = new MemoryStream(rawBytes, bomOffset, rawBytes.Length - bomOffset, false)) {
                                var root = ser.ReadObject(ms) as RawCatalogRoot;
                                if (root != null) {
                                    if (root.NativeProfiles != null) {
                                        for (int i = 0; i < root.NativeProfiles.Length; i++) {
                                            var np = root.NativeProfiles[i];
                                            if (np == null) continue;
                                            string vp = (np.Match != null && !String.IsNullOrEmpty(np.Match.VendorId) && !String.IsNullOrEmpty(np.Match.ProductId))
                                                ? np.Match.VendorId.ToUpperInvariant() + ":" + np.Match.ProductId.ToUpperInvariant()
                                                : null;
                                            string[] vps = vp != null ? new[] { vp } : new string[0];
                                            entries.Add(BuildEntry(np.Provider ?? np.Id, np.Name, FormatKind(np.Kind), np.VerificationLevel ?? "A", np.Transport ?? "2.4G 接收器", vps, np.Transport));
                                        }
                                    }
                                    if (root.Readers != null) {
                                        readerCount = root.Readers.Length;
                                        string repoRoot = Path.GetFullPath(Path.Combine(engineDir, ".."));
                                        for (int i = 0; i < root.Readers.Length; i++) {
                                            var r = root.Readers[i];
                                            if (r == null) continue;
                                            string kindStr = (r.Kinds != null && r.Kinds.Length > 0) ? FormatKind(r.Kinds[0]) : "无线外设";
                                            string extraSourceText = "";
                                            if (!String.IsNullOrWhiteSpace(r.Source)) {
                                                try {
                                                    string rel = r.Source.Trim().Replace('/', Path.DirectorySeparatorChar);
                                                    if (!Path.IsPathRooted(rel)) {
                                                        string srcPath = Path.Combine(repoRoot, rel);
                                                        if (IsPathWithinRoot(repoRoot, srcPath) && File.Exists(srcPath)) {
                                                            byte[] srcBytes = ReadBoundedBytes(srcPath, MaxSourcePreviewBytes);
                                                            if (srcBytes != null) {
                                                                int srcOffset = srcBytes.Length >= 3 && srcBytes[0] == 0xEF && srcBytes[1] == 0xBB && srcBytes[2] == 0xBF ? 3 : 0;
                                                                string rawSrc = Encoding.UTF8.GetString(srcBytes, srcOffset, srcBytes.Length - srcOffset);
                                                                extraSourceText = SafeTruncatePreview(rawSrc, 24000);
                                                            }
                                                        }
                                                    }
                                                } catch (Exception ex) {
                                                    SafeDiagnostic.Transition("compat_source", ex.GetType().Name);
                                                }
                                            }
                                            string combinedScope = (r.MatchScope ?? "") + "\n" + extraSourceText;
                                            string[] vps = ExtractVidPids(combinedScope);
                                            string transport = InferTransport(r.Name, r.MatchScope);
                                            entries.Add(BuildEntry(r.Provider, r.Name, kindStr, r.VerificationLevel ?? "C", transport, vps, combinedScope));
                                        }
                                    }
                                }
                            }
                        }
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("compat_catalog", "load:" + ex.GetType().Name);
                    }

                    string familiesDir = Path.Combine(Path.Combine(engineDir, "families"), "builtin");
                    if (Directory.Exists(familiesDir) && !HasReparsePointInPath(familiesDir)) {
                        try {
                            string[] files = Directory.GetFiles(familiesDir, "*.json");
                            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                            var famSer = new DataContractJsonSerializer(typeof(RawFamilySpec));
                            for (int i = 0; i < files.Length; i++) {
                                try {
                                    byte[] fb = ReadBoundedBytes(files[i], MaxFamilyFileBytes);
                                    if (fb == null) continue;
                                    int bomOffset = fb.Length >= 3 && fb[0] == 0xEF && fb[1] == 0xBB && fb[2] == 0xBF ? 3 : 0;
                                    string rawText = Encoding.UTF8.GetString(fb, bomOffset, fb.Length - bomOffset);
                                    using (var ms = new MemoryStream(fb, bomOffset, fb.Length - bomOffset, false)) {
                                        var spec = famSer.ReadObject(ms) as RawFamilySpec;
                                        if (spec == null || String.IsNullOrWhiteSpace(spec.Name)) continue;
                                        familyCount++;
                                        var vpSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                        var vpList = new List<string>();
                                        var modelNames = new StringBuilder();
                                        AppendFamilyMatches(spec.Devices, vpSet, vpList, modelNames);
                                        AppendFamilyMatches(spec.Matches, vpSet, vpList, modelNames);
                                        foreach (string extraVp in ExtractVidPids(rawText)) {
                                            if (vpSet.Add(extraVp)) vpList.Add(extraVp);
                                        }
                                        string level = !String.IsNullOrWhiteSpace(spec.VerificationLevel)
                                            ? spec.VerificationLevel.Trim()
                                            : (!String.IsNullOrWhiteSpace(spec.Verification) ? spec.Verification.Trim() : "C");
                                        entries.Add(BuildEntry(
                                            "family:" + (spec.Id ?? Path.GetFileNameWithoutExtension(files[i])),
                                            spec.Name,
                                            FormatKind(spec.Kind),
                                            level,
                                            InferTransport(spec.Name, rawText),
                                            vpList.ToArray(),
                                            modelNames.ToString()));
                                    }
                                } catch (Exception ex) {
                                    SafeDiagnostic.Transition("compat_family", ex.GetType().Name);
                                }
                            }
                        } catch (Exception ex) {
                            SafeDiagnostic.Transition("compat_families_dir", ex.GetType().Name);
                        }
                    }
                }
                cachedEntries = entries;
                cachedReaderCount = readerCount;
                cachedFamilyCount = familyCount;
            }
        }

        static string InferTransport(string name, string scope) {
            string text = ((name ?? "") + " " + (scope ?? "")).ToLowerInvariant();
            bool has24 = text.Contains("2.4g") || text.Contains("接收器") || text.Contains("dongle") || text.Contains("receiver");
            bool hasBt = text.Contains("蓝牙") || text.Contains("bluetooth") || text.Contains("ble");
            bool hasWired = text.Contains("有线") || text.Contains("wired") || text.Contains("cable");
            var parts = new List<string>(3);
            if (has24) parts.Add("2.4G");
            if (hasBt) parts.Add("蓝牙");
            if (hasWired) parts.Add("有线");
            return parts.Count > 0 ? String.Join(" / ", parts.ToArray()) : "USB / 无线";
        }

        static CompatibilityCatalogEntry BuildEntry(string id, string name, string kindText, string level, string transport, string[] vidPids, string scope) {
            string vpJoined = vidPids != null && vidPids.Length > 0 ? String.Join(", ", vidPids) : "";
            string blob = ((id ?? "") + " " + (name ?? "") + " " + kindText + " " + vpJoined + " " + (scope ?? "")).ToLowerInvariant();
            return new CompatibilityCatalogEntry {
                Id = id ?? "",
                Name = name ?? id ?? "未知设备",
                Kind = kindText,
                VerificationLevel = level ?? "C",
                VerificationText = FormatVerification(level ?? "C"),
                TransportSummary = transport ?? "无线",
                VidPids = vidPids ?? new string[0],
                MatchSummary = vpJoined,
                SearchBlob = blob
            };
        }
    }
}
