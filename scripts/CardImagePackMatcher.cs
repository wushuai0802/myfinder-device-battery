using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class CardImageMatchCandidate {
        internal string DeviceKey;
        internal string DeviceName;
        internal string DeviceKind;
        internal string MatchedSourcePath; // 磁盘绝对路径或 zip 条目名
        internal string MatchedDisplayName;
        internal bool FromZip;
        internal int Score;
        internal bool Selected;
    }

    // 纯本地外设透明素材包自动匹配器：
    // 绝不内置任何素材图；仅扫描用户自行从网盘下载的 .zip 或已解压文件夹，防 ZipSlip / 路径穿越 / 超大炸弹。
    internal static class CardImagePackMatcher {
        const long MaxEntryBytes = 8L * 1024L * 1024L;
        const int MaxScanEntries = 2500;

        static readonly string[] SupportedExts = { ".png", ".jpg", ".jpeg", ".webp" };
        static readonly string[] NoiseTokens = {
            "wireless", "mouse", "keyboard", "headset", "earbuds", "gamepad", "gaming", "dongle",
            "receiver", "usb", "24g", "2.4g", "ble", "bluetooth", "tri", "mode", "wired",
            "monitor", "display", "gpu", "graphics", "cpu", "processor", "mousepad", "lightbar", "dock", "chair",
            "无线", "有线", "三模", "双模", "鼠标", "键盘", "耳机", "手柄", "接收器", "机械键盘",
            "显示器", "显卡", "处理器", "机箱", "主机", "鼠标垫", "桌垫", "挂灯", "屏幕挂灯", "拓展坞", "扩展坞", "声卡", "工学椅", "电竞椅",
            "透明", "抠图", "官方", "标准", "版本", "版", "白色", "黑色", "粉色", "蓝色", "灰色",
            "white", "black", "pink", "blue", "gray", "grey", "red", "purple", "green", "silver",
            "edition", "color", "light"
        };

        static readonly string[][] AliasMap = {
            new[] { "罗技", "logitech" },
            new[] { "雷蛇", "razer" },
            new[] { "炼狱蝰蛇", "deathadder" },
            new[] { "巴塞利斯蛇", "basilisk" },
            new[] { "毒蝰", "viper" },
            new[] { "狗屁王", "superlight" },
            new[] { "gpw", "superlight" },
            new[] { "华硕", "asus" },
            new[] { "微星", "msi" },
            new[] { "技嘉", "gigabyte" },
            new[] { "七彩虹", "colorful" },
            new[] { "影驰", "galax" },
            new[] { "索泰", "zotac" },
            new[] { "英伟达", "nvidia" },
            new[] { "红米", "redmi" },
            new[] { "小米", "xiaomi" },
            new[] { "明基", "benq" },
            new[] { "剑匠", "artisan" },
            new[] { "迈从", "mchose" },
            new[] { "狼蛛", "aula" },
            new[] { "达尔优", "dareu" },
            new[] { "黑爵", "ajazz" },
            new[] { "卓威", "zowie" },
            new[] { "飓风 3", "cloud iii" },
            new[] { "飓风3", "cloud iii" },
            new[] { "飓风 2", "cloud ii" },
            new[] { "飓风2", "cloud ii" },
            new[] { "cloud 3", "cloud iii" },
            new[] { "cloud3", "cloud iii" },
            new[] { "飓风", "cloud" },
            new[] { "夜魔", "azoth" },
            new[] { "极度未知", "hyperx" },
            new[] { "魔导士", "falchion" },
            new[] { "龙鳞", "harpe" },
            new[] { "魔刃", "chakram" }
        };

        sealed class AssetRef {
            internal string SourcePath;
            internal string DisplayName;
            internal string StemLower;
            internal string Compact;
            internal string[] Tokens;
            internal string KindHint;
            internal bool FromZip;
        }

        internal static bool IsSupportedImageName(string name) {
            if (String.IsNullOrWhiteSpace(name)) return false;
            string ext = Path.GetExtension(name).ToLowerInvariant();
            for (int i = 0; i < SupportedExts.Length; i++) {
                if (ext == SupportedExts[i]) return true;
            }
            return false;
        }

        internal static List<CardImageMatchCandidate> MatchFolder(string folderPath, IList<ControlCenterDeviceItem> devices) {
            var assets = new List<AssetRef>();
            if (!String.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath)) {
                try {
                    string[] files = Directory.GetFiles(folderPath, "*.*", SearchOption.AllDirectories);
                    for (int i = 0; i < files.Length && assets.Count < MaxScanEntries; i++) {
                        string fp = files[i];
                        if (!IsSupportedImageName(fp)) continue;
                        if (SkinPluginLauncher.HasReparsePointInPath(fp)) continue;
                        long len = 0;
                        try { len = new FileInfo(fp).Length; } catch (Exception) { continue; }
                        if (len <= 0 || len > MaxEntryBytes) continue;
                        string stem = Path.GetFileNameWithoutExtension(fp);
                        if (stem.StartsWith("通用", StringComparison.OrdinalIgnoreCase)) continue;
                        assets.Add(BuildAssetRef(fp, Path.GetFileName(fp), fp, false));
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("card_match", "folder_scan:" + ex.GetType().Name);
                }
            }
            return ScoreMatches(devices, assets);
        }

        internal static List<CardImageMatchCandidate> MatchZip(string zipPath, IList<ControlCenterDeviceItem> devices) {
            var assets = new List<AssetRef>();
            if (!String.IsNullOrWhiteSpace(zipPath) && File.Exists(zipPath) && !SkinPluginLauncher.HasReparsePointInPath(zipPath)) {
                try {
                    using (var archive = ZipFile.OpenRead(zipPath)) {
                        for (int i = 0; i < archive.Entries.Count && assets.Count < MaxScanEntries; i++) {
                            var entry = archive.Entries[i];
                            if (entry == null || String.IsNullOrEmpty(entry.Name)) continue;
                            if (!IsSafeZipEntryName(entry.FullName)) continue;
                            if (!IsSupportedImageName(entry.Name)) continue;
                            if (entry.Length <= 0 || entry.Length > MaxEntryBytes) continue;
                            string stem = Path.GetFileNameWithoutExtension(entry.Name);
                            if (stem.StartsWith("通用", StringComparison.OrdinalIgnoreCase)) continue;
                            assets.Add(BuildAssetRef(entry.FullName, entry.Name, entry.FullName, true));
                        }
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("card_match", "zip_scan:" + ex.GetType().Name);
                }
            }
            return ScoreMatches(devices, assets);
        }

        internal static bool IsSafeZipEntryName(string fullName) {
            if (String.IsNullOrWhiteSpace(fullName)) return false;
            if (fullName.StartsWith("/", StringComparison.Ordinal) || fullName.StartsWith("\\", StringComparison.Ordinal)) return false;
            if (fullName.IndexOf(':') >= 0 || fullName.IndexOf('\0') >= 0) return false;
            string[] parts = fullName.Split(new[] { '/', '\\' });
            for (int i = 0; i < parts.Length; i++) {
                if (parts[i] == "..") return false;
            }
            return true;
        }

        static readonly string[] BrandTokens = {
            "razer", "logitech", "atk", "vgn", "mchose", "aula", "dareu", "ajazz", "zowie",
            "asus", "rog", "msi", "gigabyte", "colorful", "galax", "zotac", "nvidia", "amd",
            "intel", "ryzen", "geforce", "radeon", "core", "redmi", "xiaomi", "benq", "artisan",
            "steelseries", "hyperx", "corsair", "keychron", "akko", "rapoo", "vxe", "eweadn",
            "darmoshark", "incott", "ninjutso", "pulsar", "wlmouse", "lamzu", "finalmouse",
            "cherry", "edifier", "moondrop", "sony", "apple", "bose", "sennheiser", "hp", "dell",
            "lg", "samsung", "aoc", "ktc", "titan", "hkc"
        };

        static readonly string[] TierOnlyTokens = {
            "pro", "max", "ultra", "mini", "air", "se", "plus", "lite", "v2", "v3", "v4",
            "ti", "super", "xt", "xtx", "x3d", "oled", "miniled", "4k", "2k", "8k", "1k",
            "he", "rt", "gt", "rgb", "turbo", "neo", "gen"
        };

        internal static int ComputeMatchScore(string deviceName, string deviceKind, string assetStem) {
            return ComputeMatchScore(deviceName, deviceKind, assetStem, null);
        }

        internal static int ComputeMatchScore(string deviceName, string deviceKind, string assetStem, string assetKindHint) {
            if (String.IsNullOrWhiteSpace(deviceName) || String.IsNullOrWhiteSpace(assetStem)) return 0;
            string effectiveHintKind = !String.IsNullOrEmpty(assetKindHint) ? assetKindHint : InferKindFromPath(assetStem);
            if (!String.IsNullOrEmpty(deviceKind) && !String.IsNullOrEmpty(effectiveHintKind) &&
                !String.Equals(deviceKind, effectiveHintKind, StringComparison.OrdinalIgnoreCase)) {
                return 0;
            }
            string dClean = NormalizeCompact(deviceName);
            string aClean = NormalizeCompact(assetStem);
            if (dClean.Length < 2 || aClean.Length < 2) return 0;

            int score = 0;
            if (String.Equals(dClean, aClean, StringComparison.Ordinal)) {
                score = 100;
            } else if (aClean.Contains(dClean) || dClean.Contains(aClean)) {
                int minLen = Math.Min(dClean.Length, aClean.Length);
                int maxLen = Math.Max(dClean.Length, aClean.Length);
                if (minLen >= 4) {
                    score = 62 + (int)Math.Round(30.0 * minLen / maxLen);
                }
            }

            string[] dToks = ExtractCoreTokens(deviceName);
            string[] aToks = ExtractCoreTokens(assetStem);
            bool hasDistinctDeviceModel = false;
            bool hasDistinctAssetModel = false;
            bool matchedDistinctModel = false;
            if (dToks.Length > 0 && aToks.Length > 0) {
                int hits = 0;
                for (int i = 0; i < dToks.Length; i++) {
                    bool dDistinct = IsDistinctModelToken(dToks[i]);
                    if (dDistinct) hasDistinctDeviceModel = true;
                    for (int j = 0; j < aToks.Length; j++) {
                        if (String.Equals(dToks[i], aToks[j], StringComparison.Ordinal)) {
                            hits++;
                            if (dDistinct) matchedDistinctModel = true;
                            break;
                        }
                        if (dToks[i].Length >= 3 && aToks[j].Length >= 3 &&
                            (dToks[i].Contains(aToks[j]) || aToks[j].Contains(dToks[i]))) {
                            hits++;
                            if (dDistinct && IsDistinctModelToken(aToks[j])) matchedDistinctModel = true;
                            break;
                        }
                    }
                }
                for (int j = 0; j < aToks.Length; j++) {
                    if (IsDistinctModelToken(aToks[j])) { hasDistinctAssetModel = true; break; }
                }
                if (hits > 0) {
                    int tokScore = (int)Math.Round(55.0 * hits / Math.Max(1, dToks.Length)) + Math.Min(28, hits * 10);
                    if (tokScore > score) score = tokScore;
                }
            }

            // 型号数字码冲突惩罚（如 7800X3D vs 9800X3D、RTX 4070 vs RTX 4080）：双方均含 >=3 位数字且完全无交集时扣 35 分
            string[] dNums = ExtractModelNumbers(deviceName);
            string[] aNums = ExtractModelNumbers(assetStem);
            if (dNums.Length > 0 && aNums.Length > 0 && !HasIntersection(dNums, aNums)) {
                score -= 35;
            }

            // 代差词一致性小幅加权/扣分（例如 A9 Air+ 与 A9 Pro、RTX 4070 Ti 与 RTX 4070 区分）
            string aliasedDev = NormalizeAliasText(deviceName);
            string aliasedAsset = NormalizeAliasText(assetStem);
            string[] tierWords = { "pro", "max", "ultra", "mini", "air", "se", "plus", "lite", "v2", "v3", "ti", "super", "xt", "xtx", "x3d", "oled", "miniled", "4k", "2k" };
            for (int t = 0; t < tierWords.Length; t++) {
                string w = tierWords[t];
                bool dHas = ContainsWord(aliasedDev, w);
                bool aHas = ContainsWord(aliasedAsset, w);
                if (dHas && aHas) score += 6;
                else if (dHas != aHas && score >= 45) score -= 5;
            }

            if (!String.IsNullOrEmpty(deviceKind) && !String.IsNullOrEmpty(effectiveHintKind) &&
                String.Equals(deviceKind, effectiveHintKind, StringComparison.OrdinalIgnoreCase)) {
                score += 6;
            }

            // 若双方都含有主体型号词（非品牌/非通用代差词），但主体型号词零交集（如 Viper V3 Pro vs DeathAdder V3 Pro），
            // 在全部加权之后仍强制封顶 42 分，避免代差词与品类加分把误匹配顶回默认勾选阈值（60）
            if (hasDistinctDeviceModel && hasDistinctAssetModel && !matchedDistinctModel && score > 42) {
                score = 42;
            }
            return Math.Max(0, Math.Min(100, score));
        }

        static bool IsDistinctModelToken(string token) {
            if (String.IsNullOrEmpty(token)) return false;
            for (int i = 0; i < BrandTokens.Length; i++) {
                if (String.Equals(token, BrandTokens[i], StringComparison.OrdinalIgnoreCase)) return false;
            }
            for (int i = 0; i < TierOnlyTokens.Length; i++) {
                if (String.Equals(token, TierOnlyTokens[i], StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        static string[] ExtractModelNumbers(string raw) {
            if (String.IsNullOrEmpty(raw)) return new string[0];
            var list = new List<string>();
            var matches = System.Text.RegularExpressions.Regex.Matches(raw, @"\d{3,5}");
            for (int i = 0; i < matches.Count; i++) {
                string v = matches[i].Value;
                if (!list.Contains(v)) list.Add(v);
            }
            return list.ToArray();
        }

        static bool HasIntersection(string[] a, string[] b) {
            for (int i = 0; i < a.Length; i++) {
                for (int j = 0; j < b.Length; j++) {
                    if (String.Equals(a[i], b[j], StringComparison.Ordinal)) return true;
                }
            }
            return false;
        }

        internal static bool ApplySelectedMatches(
            string sourcePath,
            bool fromZip,
            IList<CardImageMatchCandidate> selected,
            AudioBindings targetPref,
            out int appliedCount,
            out string error) {
            appliedCount = 0;
            error = null;
            if (selected == null || selected.Count == 0 || targetPref == null) return true;
            if (targetPref.DeviceCustomCardImages == null) targetPref.DeviceCustomCardImages = new Dictionary<string, string>();
            if (targetPref.DeviceCustomCardImageFits == null) targetPref.DeviceCustomCardImageFits = new Dictionary<string, string>();

            ZipArchive zip = null;
            string tempDir = null;
            try {
                if (fromZip) {
                    if (String.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath) || SkinPluginLauncher.HasReparsePointInPath(sourcePath)) {
                        error = "素材包 ZIP 文件不存在或不可访问。";
                        return false;
                    }
                    zip = ZipFile.OpenRead(sourcePath);
                    tempDir = Path.Combine(Path.GetTempPath(), "myfinder-pack-match-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Directory.CreateDirectory(tempDir);
                }
                for (int i = 0; i < selected.Count; i++) {
                    var item = selected[i];
                    if (item == null || !item.Selected || String.IsNullOrEmpty(item.DeviceKey) || String.IsNullOrEmpty(item.MatchedSourcePath)) continue;
                    string fileToImport = item.MatchedSourcePath;
                    if (fromZip && zip != null) {
                        if (!IsSafeZipEntryName(item.MatchedSourcePath)) continue;
                        var entry = zip.GetEntry(item.MatchedSourcePath);
                        if (entry == null || entry.Length <= 0 || entry.Length > MaxEntryBytes) continue;
                        string ext = Path.GetExtension(entry.Name);
                        if (!IsSupportedImageName(entry.Name)) continue;
                        fileToImport = Path.Combine(tempDir, "img-" + i + ext);
                        entry.ExtractToFile(fileToImport, true);
                    }
                    string managed;
                    bool hasAlpha;
                    string impErr;
                    if (CustomDeviceCardImageStore.ImportCardImageForDevice(item.DeviceKey, fileToImport, out managed, out hasAlpha, out impErr)) {
                        targetPref.DeviceCustomCardImages[item.DeviceKey] = managed;
                        targetPref.DeviceCustomCardImageFits[item.DeviceKey] = hasAlpha ? "contain" : "cover";
                        appliedCount++;
                    }
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("card_match", "apply:" + ex.GetType().Name);
                error = "应用匹配图片失败：" + ex.Message;
                return false;
            } finally {
                if (zip != null) zip.Dispose();
                if (tempDir != null && Directory.Exists(tempDir)) {
                    try { Directory.Delete(tempDir, true); } catch (Exception ex) { SafeDiagnostic.Transition("card_match", "tmp_del:" + ex.GetType().Name); }
                }
            }
        }

        static List<CardImageMatchCandidate> ScoreMatches(IList<ControlCenterDeviceItem> devices, List<AssetRef> assets) {
            var results = new List<CardImageMatchCandidate>();
            if (devices == null || assets.Count == 0) return results;
            for (int i = 0; i < devices.Count; i++) {
                var dev = devices[i];
                if (dev == null || String.IsNullOrEmpty(dev.Key) || String.IsNullOrWhiteSpace(dev.Name)) continue;
                AssetRef best = null;
                int bestScore = 0;
                for (int a = 0; a < assets.Count; a++) {
                    var asset = assets[a];
                    int s = ComputeMatchScore(dev.Name, dev.Kind, asset.StemLower, asset.KindHint);
                    if (s > bestScore) {
                        bestScore = s;
                        best = asset;
                    }
                }
                if (best != null && bestScore >= 48) {
                    results.Add(new CardImageMatchCandidate {
                        DeviceKey = dev.Key,
                        DeviceName = dev.Name,
                        DeviceKind = dev.Kind,
                        MatchedSourcePath = best.SourcePath,
                        MatchedDisplayName = best.DisplayName,
                        FromZip = best.FromZip,
                        Score = bestScore,
                        Selected = bestScore >= 60
                    });
                }
            }
            return results;
        }

        static AssetRef BuildAssetRef(string sourcePath, string displayName, string fullHint, bool fromZip) {
            string stem = Path.GetFileNameWithoutExtension(displayName ?? "");
            return new AssetRef {
                SourcePath = sourcePath,
                DisplayName = displayName,
                StemLower = stem.ToLowerInvariant(),
                Compact = NormalizeCompact(stem),
                Tokens = ExtractCoreTokens(stem),
                KindHint = InferKindFromPath(fullHint),
                FromZip = fromZip
            };
        }

        static string InferKindFromPath(string text) {
            if (String.IsNullOrEmpty(text)) return null;
            string s = text.ToLowerInvariant();
            if (s.Contains("mousepad") || s.Contains("鼠标垫") || s.Contains("桌垫")) return "mousepad";
            if (s.Contains("mouse") || s.Contains("鼠标")) return "mouse";
            if (s.Contains("keyboard") || s.Contains("键盘")) return "keyboard";
            if (s.Contains("lightbar") || s.Contains("挂灯") || s.Contains("screenbar")) return "lightbar";
            if (s.Contains("audio_interface") || s.Contains("声卡") || s.Contains("耳放") || ContainsWord(s, "dac")) return "audio_interface";
            if (s.Contains("dock") || s.Contains("拓展坞") || s.Contains("扩展坞") || s.Contains("分线器") || s.Contains("usb hub") || s.Contains("thunderbolt hub")) return "dock";
            if (s.Contains("chair") || s.Contains("工学椅") || s.Contains("电竞椅")) return "chair";
            if (s.Contains("monitor") || s.Contains("显示器")) return "monitor";
            if (s.Contains("gpu") || s.Contains("显卡") || s.Contains("geforce") || s.Contains("radeon") || ContainsWord(s, "rtx") || ContainsWord(s, "gtx") || s.Contains("rx 7") || s.Contains("rx 6") || s.Contains("rx 9")) return "gpu";
            if (s.Contains("cpu") || s.Contains("处理器") || s.Contains("ryzen") || s.Contains("core i") || s.Contains("core ultra") || s.Contains("x3d")) return "cpu";
            if (s.Contains("pc_case") || s.Contains("pc case") || s.Contains("机箱") || s.Contains("主机") || s.Contains("chassis")) return "pc_case";
            if (s.Contains("mic") || s.Contains("麦克风") || s.Contains("话筒")) return "mic";
            if (s.Contains("speaker") || s.Contains("音箱") || s.Contains("音响")) return "speaker";
            if (s.Contains("gamepad") || s.Contains("手柄") || s.Contains("controller")) return "gamepad";
            if (s.Contains("headset") || s.Contains("earbud") || s.Contains("tws") || s.Contains("耳机")) return "headset";
            return null;
        }

        static string NormalizeAliasText(string raw) {
            if (String.IsNullOrEmpty(raw)) return "";
            string s = raw.ToLowerInvariant();
            for (int i = 0; i < AliasMap.Length; i++) {
                if (s.Contains(AliasMap[i][0])) s = s.Replace(AliasMap[i][0], " " + AliasMap[i][1] + " ");
            }
            return s;
        }

        static string NormalizeCompact(string raw) {
            string aliased = NormalizeAliasText(raw);
            if (String.IsNullOrEmpty(aliased)) return "";
            var sb = new StringBuilder(aliased.Length);
            for (int i = 0; i < aliased.Length; i++) {
                char c = Char.ToLowerInvariant(aliased[i]);
                if (Char.IsLetterOrDigit(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        static string[] ExtractCoreTokens(string raw) {
            var list = new List<string>();
            string lower = NormalizeAliasText(raw);
            if (String.IsNullOrEmpty(lower)) return list.ToArray();
            char[] seps = { ' ', '\t', '-', '_', '/', '\\', '(', ')', '（', '）', '+', '·', ',', '.', '[', ']' };
            string[] parts = lower.Split(seps, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++) {
                string p = parts[i].Trim();
                if (p.Length < 2) continue;
                bool noise = false;
                for (int n = 0; n < NoiseTokens.Length; n++) {
                    if (String.Equals(p, NoiseTokens[n], StringComparison.OrdinalIgnoreCase)) { noise = true; break; }
                }
                if (!noise) list.Add(p);
            }
            return list.ToArray();
        }

        static bool ContainsWord(string text, string word) {
            if (String.IsNullOrEmpty(text) || String.IsNullOrEmpty(word)) return false;
            string lower = text.ToLowerInvariant();
            int idx = lower.IndexOf(word, StringComparison.Ordinal);
            while (idx >= 0) {
                bool leftOk = idx == 0 || !Char.IsLetterOrDigit(lower[idx - 1]);
                bool rightOk = idx + word.Length >= lower.Length || !Char.IsLetterOrDigit(lower[idx + word.Length]);
                if (leftOk && rightOk) return true;
                idx = lower.IndexOf(word, idx + 1, StringComparison.Ordinal);
            }
            return false;
        }
    }

    // 素材包一键批量匹配确认弹窗
    internal sealed class CardImageBatchMatchDialog : ThemedDialog {
        readonly ThemePalette palette;
        readonly List<CheckBox> checks = new List<CheckBox>();
        readonly List<CardImageMatchCandidate> candidates;

        internal List<CardImageMatchCandidate> SelectedCandidates { get; private set; }

        internal CardImageBatchMatchDialog(ThemePalette palette, bool dark, string sourceLabel, List<CardImageMatchCandidate> candidates)
            : base(dark) {
            this.palette = palette ?? ThemePalette.Current(dark);
            this.candidates = candidates ?? new List<CardImageMatchCandidate>();
            SelectedCandidates = new List<CardImageMatchCandidate>();

            Text = "从素材包一键匹配真机图";
            Name = "CardImageBatchMatchDialog";
            ClientSize = new Size(620, 440);
            BackColor = this.palette.WindowBackground;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            HandleCreated += delegate { ThemedTitleBar.Apply(Handle, Theme, this.palette.WindowBackground); };

            var root = new TableLayoutPanel {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(20, 16, 20, 14),
                BackColor = this.palette.WindowBackground
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var hint = Caption("来源：" + (sourceLabel ?? "本地素材包") + " · 已为以下设备匹配到相似图片，确认勾选后批量应用：", false, true);
            hint.BackColor = this.palette.WindowBackground;
            hint.ForeColor = ControlCenterTokens.SecondaryText(this.palette, dark);
            hint.Margin = new Padding(0, 0, 0, 10);
            root.Controls.Add(hint, 0, 0);

            var listPanel = new Panel {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = this.palette.Card,
                Padding = new Padding(12, 10, 12, 10),
                Margin = new Padding(0, 0, 0, 12)
            };
            if (this.candidates.Count == 0) {
                var empty = Caption("未在所选素材包中找到与当前设备型号高度匹配的图片。\n你可以手动选择对应设备单张换图，或等待后续素材包更新。", false, true);
                empty.BackColor = this.palette.Card;
                empty.Dock = DockStyle.Top;
                empty.Margin = new Padding(4, 18, 4, 4);
                listPanel.Controls.Add(empty);
            } else {
                for (int i = this.candidates.Count - 1; i >= 0; i--) {
                    var c = this.candidates[i];
                    var cb = new CheckBox {
                        Dock = DockStyle.Top,
                        Checked = c.Selected,
                        Height = 34,
                        Text = String.Format("{0}  →  {1}（匹配度 {2}%）", c.DeviceName, c.MatchedDisplayName, c.Score),
                        ForeColor = this.palette.Foreground,
                        BackColor = this.palette.Card,
                        AutoEllipsis = true,
                        Tag = c
                    };
                    checks.Add(cb);
                    listPanel.Controls.Add(cb);
                }
            }
            root.Controls.Add(listPanel, 0, 1);

            var foot = new FlowLayoutPanel {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                BackColor = this.palette.WindowBackground,
                Margin = Padding.Empty
            };
            var cancelBtn = new ThemedButton(Theme) { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
            var applyBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) { Text = "批量应用选中项", Enabled = this.candidates.Count > 0, AutoSize = true };
            applyBtn.Click += delegate {
                var chosen = new List<CardImageMatchCandidate>();
                for (int i = 0; i < checks.Count; i++) {
                    var item = checks[i].Tag as CardImageMatchCandidate;
                    if (item != null) {
                        item.Selected = checks[i].Checked;
                        if (item.Selected) chosen.Add(item);
                    }
                }
                SelectedCandidates = chosen;
                DialogResult = DialogResult.OK;
                Close();
            };
            foot.Controls.Add(cancelBtn);
            foot.Controls.Add(applyBtn);
            if (this.candidates.Count == 0) {
                // Nothing matched: offer the official pack right here instead of a dead end.
                var packBtn = new ThemedButton(Theme) {
                    Name = "BatchMatchResultPackButton",
                    Text = Localization.T("card_img.preview.pack_btn", "获取官方素材包 ▾"),
                    AutoSize = true
                };
                packBtn.Click += delegate {
                    UpdateCloudMirrorMenu.Show(
                        packBtn,
                        delegate(string url) { ControlCenterTokens.SafeOpenWebUrl(url); },
                        CustomDeviceCardImageStore.OfficialCardImagePackMirrors,
                        UpdateCloudMirrorMenu.CopyExtractCodeSafely);
                };
                foot.Controls.Add(packBtn);
            }
            root.Controls.Add(foot, 0, 2);

            AcceptButton = applyBtn;
            CancelButton = cancelBtn;
            Controls.Add(root);
        }
    }
}
