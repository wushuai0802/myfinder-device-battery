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

    internal sealed class CardImageCategoryPackInfo {
        internal string Code;          // "01" .. "08"
        internal string PackKey;       // e.g. "pack.01"
        internal string DefaultTitle;  // Localized via Localization.T
        internal string SizeRange;     // "10–35 MB" range label
        internal string[] Kinds;
    }

    internal sealed class CardImageUnmatchedPackHint {
        internal CardImageCategoryPackInfo Pack;
        internal List<string> DeviceNames = new List<string>();
        internal List<string> Brands = new List<string>();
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
            // Long/specific Chinese brand & series aliases first to avoid partial prefix shadowing.
            new[] { "漫步者电竞", "hecate" },
            new[] { "美商海盗船", "corsair" },
            new[] { "拜亚动力", "beyerdynamic" },
            new[] { "盖世小鸡", "gamesir" },
            new[] { "西伯利亚", "xiberia" },
            new[] { "极度未知", "hyperx" },
            new[] { "玩家国度", "rog" },
            new[] { "败家之眼", "rog" },
            new[] { "机械革命", "mechrevo" },
            new[] { "酷冷至尊", "coolermaster" },
            new[] { "血手幽灵", "bloody" },
            new[] { "森海塞尔", "sennheiser" },
            new[] { "弱水时砂", "rose" },
            new[] { "哈曼卡顿", "harmankardon" },
            new[] { "天使吉米", "tanchjim" },
            new[] { "泰坦军团", "titan" },
            new[] { "蚂蚁电竞", "antgamer" },
            new[] { "联合创新", "innocn" },
            new[] { "赫曼米勒", "hermanmiller" },
            new[] { "利奥博德", "leopold" },
            new[] { "瓦尔基里", "valkyrie" },
            new[] { "福克斯特", "focusrite" },
            new[] { "创新科技", "creative" },
            new[] { "微软手柄", "xbox" },
            new[] { "蜜瓜极客", "melgeek" },
            new[] { "博士音响", "bose" },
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
            new[] { "北通", "betop" },
            new[] { "英菲克", "inphic" },
            new[] { "竹林鸟", "zhulinniao" },
            new[] { "凌豹", "leobog" },
            new[] { "怒喵", "angrymiao" },
            new[] { "狼途", "langtu" },
            new[] { "珂芝", "kzzi" },
            new[] { "机械师", "machenike" },
            new[] { "蜜氪", "mikk" },
            new[] { "魔极客", "monsgeek" },
            new[] { "觅声", "misheng" },
            new[] { "洛斐", "lofree" },
            new[] { "飞智", "flydigi" },
            new[] { "八位堂", "8bitdo" },
            new[] { "墨将", "bigbigwon" },
            new[] { "谷粒", "gulikit" },
            new[] { "魔派", "mobapad" },
            new[] { "易速马", "easysmx" },
            new[] { "任天堂", "nintendo" },
            new[] { "雷神", "thunderobot" },
            new[] { "黑鲨", "blackshark" },
            new[] { "外星人", "alienware" },
            new[] { "恩杰", "nzxt" },
            new[] { "联想", "lenovo" },
            new[] { "拯救者", "legion" },
            new[] { "惠普", "hp" },
            new[] { "戴尔", "dell" },
            new[] { "苹果", "apple" },
            new[] { "三星", "samsung" },
            new[] { "华为", "huawei" },
            new[] { "荣耀", "honor" },
            new[] { "一加", "oneplus" },
            new[] { "红魔", "redmagic" },
            new[] { "前行者", "eweadn" },
            new[] { "雷柏", "rapoo" },
            new[] { "达摩鲨", "darmoshark" },
            new[] { "英科特", "incott" },
            new[] { "因科特", "incott" },
            new[] { "杜伽", "durgod" },
            new[] { "腹灵", "flsports" },
            new[] { "黑峡谷", "hyeku" },
            new[] { "高斯", "ganss" },
            new[] { "斐尔可", "filco" },
            new[] { "阿米洛", "varmilo" },
            new[] { "美加狮", "madcatz" },
            new[] { "冰豹", "roccat" },
            new[] { "赛睿", "steelseries" },
            new[] { "海盗船", "corsair" },
            new[] { "樱桃", "cherry" },
            new[] { "红龙", "redragon" },
            new[] { "钛度", "tidu" },
            new[] { "双飞燕", "a4tech" },
            new[] { "多彩", "delux" },
            new[] { "新贵", "newmen" },
            new[] { "摩豹", "motospeed" },
            new[] { "京造", "jdjz" },
            new[] { "艾石头", "irok" },
            new[] { "玄派", "xuanpai" },
            new[] { "万灵", "wlmouse" },
            new[] { "兰族", "lamzu" },
            new[] { "忍者鼠", "ninjutso" },
            new[] { "醉鹿", "drunkdeer" },
            new[] { "小呆虫", "skyloong" },
            new[] { "肯辛通", "kensington" },
            new[] { "艾酷", "akko" },
            new[] { "渴创", "keychron" },
            new[] { "帕萨", "pulsar" },
            new[] { "漫步者", "edifier" },
            new[] { "水月雨", "moondrop" },
            new[] { "索尼", "sony" },
            new[] { "铁三角", "audiotechnica" },
            new[] { "拜雅", "beyerdynamic" },
            new[] { "飞利浦", "philips" },
            new[] { "马歇尔", "marshall" },
            new[] { "声阔", "soundcore" },
            new[] { "韶音", "shokz" },
            new[] { "达音科", "dunu" },
            new[] { "飞傲", "fiio" },
            new[] { "山灵", "shanling" },
            new[] { "雅马哈", "yamaha" },
            new[] { "罗德", "rode" },
            new[] { "舒尔", "shure" },
            new[] { "闪克", "maono" },
            new[] { "猛玛", "hollyland" },
            new[] { "惠威", "hivi" },
            new[] { "万魔", "1more" },
            new[] { "兴戈", "simgot" },
            new[] { "斐风", "fifine" },
            new[] { "科睿", "koorui" },
            new[] { "盛色", "sanc" },
            new[] { "优派", "viewsonic" },
            new[] { "雕牌", "aorus" },
            new[] { "蓝宝石", "sapphire" },
            new[] { "讯景", "xfx" },
            new[] { "撼讯", "powercolor" },
            new[] { "盈通", "yeston" },
            new[] { "铭瑄", "maxsun" },
            new[] { "耕升", "gainward" },
            new[] { "映众", "inno3d" },
            new[] { "绿联", "ugreen" },
            new[] { "安克", "anker" },
            new[] { "贝尔金", "belkin" },
            new[] { "傲风", "autofull" },
            new[] { "西昊", "sihoo" },
            new[] { "保友", "ergonor" },
            new[] { "飓风 3", "cloud iii" },
            new[] { "飓风3", "cloud iii" },
            new[] { "飓风 2", "cloud ii" },
            new[] { "飓风2", "cloud ii" },
            new[] { "cloud 3", "cloud iii" },
            new[] { "cloud3", "cloud iii" },
            new[] { "飓风", "cloud" },
            new[] { "夜魔", "azoth" },
            new[] { "魔导士", "falchion" },
            new[] { "龙鳞", "harpe" },
            new[] { "魔刃", "chakram" },
            new[] { "阿修罗", "asura" },
            new[] { "宙斯", "zeus" },
            new[] { "鲲鹏", "kunpeng" },
            new[] { "八爪鱼", "apex" },
            new[] { "黑武士", "vader" },
            new[] { "冰原狼", "direwolf" },
            new[] { "猎户座", "ultimate" },
            new[] { "小顺", "flow" },
            new[] { "惊鸿", "jinghong" },
            new[] { "青鸾", "qingluan" },
            new[] { "天鹅", "swan" }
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
            "lg", "samsung", "aoc", "ktc", "titan", "hkc",
            // WP-08 expanded peripheral / audio / controller / hardware / desk brands
            "betop", "gamesir", "flydigi", "8bitdo", "bigbigwon", "gulikit", "mobapad", "easysmx",
            "xbox", "nintendo", "playstation", "thunderobot", "inphic", "xiberia", "zhulinniao",
            "leobog", "angrymiao", "hecate", "langtu", "kzzi", "machenike", "mikk", "monsgeek",
            "misheng", "lofree", "durgod", "flsports", "hyeku", "ganss", "leopold", "filco",
            "varmilo", "madcatz", "roccat", "coolermaster", "mechrevo", "blackshark", "alienware",
            "nzxt", "lenovo", "legion", "redragon", "tidu", "a4tech", "bloody", "delux", "newmen",
            "motospeed", "jdjz", "irok", "valkyrie", "xuanpai", "redmagic", "oneplus", "huawei",
            "honor", "audiotechnica", "beyerdynamic", "philips", "marshall", "soundcore", "shokz",
            "rose", "dunu", "fiio", "shanling", "yamaha", "focusrite", "rode", "shure", "maono",
            "hollyland", "creative", "jbl", "harmankardon", "hivi", "1more", "simgot", "tanchjim",
            "antgamer", "koorui", "sanc", "innocn", "viewsonic", "aorus", "sapphire", "xfx",
            "powercolor", "yeston", "maxsun", "gainward", "inno3d", "ugreen", "anker", "belkin",
            "autofull", "sihoo", "ergonor", "hermanmiller", "endgamegear", "glorious", "nuphy",
            "wooting", "melgeek", "drunkdeer", "skyloong", "realforce", "hhkb", "kensington",
            "elgato", "fifine"
        };

        // Sibling brand families that legitimately co-occur on the same product (e.g., ASUS ROG, Xiaomi Redmi).
        static readonly string[][] CompatibleBrandFamilies = {
            new[] { "asus", "rog" },
            new[] { "xiaomi", "redmi" },
            new[] { "lenovo", "legion" },
            new[] { "gigabyte", "aorus" },
            new[] { "nvidia", "geforce" },
            new[] { "amd", "ryzen", "radeon" },
            new[] { "intel", "core" }
        };

        // Local-only category pack catalog (01..08, 10-35 MB each; never auto-downloads single images).
        internal static readonly CardImageCategoryPackInfo[] CategoryPackCatalog = {
            new CardImageCategoryPackInfo { Code = "01", PackKey = "card_pack.01", DefaultTitle = "01 鼠标精选分包", SizeRange = "18–32 MB", Kinds = new[] { "mouse" } }, // hygiene:allow-cjk
            new CardImageCategoryPackInfo { Code = "02", PackKey = "card_pack.02", DefaultTitle = "02 键盘客制化分包", SizeRange = "20–35 MB", Kinds = new[] { "keyboard" } }, // hygiene:allow-cjk
            new CardImageCategoryPackInfo { Code = "03", PackKey = "card_pack.03", DefaultTitle = "03 耳机与 TWS 分包", SizeRange = "15–28 MB", Kinds = new[] { "headset", "earbuds" } }, // hygiene:allow-cjk
            new CardImageCategoryPackInfo { Code = "04", PackKey = "card_pack.04", DefaultTitle = "04 手柄与主机外设分包", SizeRange = "12–22 MB", Kinds = new[] { "gamepad" } }, // hygiene:allow-cjk
            new CardImageCategoryPackInfo { Code = "05", PackKey = "card_pack.05", DefaultTitle = "05 麦克风声卡音箱分包", SizeRange = "12–25 MB", Kinds = new[] { "mic", "speaker", "audio_interface" } }, // hygiene:allow-cjk
            new CardImageCategoryPackInfo { Code = "06", PackKey = "card_pack.06", DefaultTitle = "06 显示器与挂灯分包", SizeRange = "14–26 MB", Kinds = new[] { "monitor", "lightbar" } }, // hygiene:allow-cjk
            new CardImageCategoryPackInfo { Code = "07", PackKey = "card_pack.07", DefaultTitle = "07 显卡 CPU 机箱分包", SizeRange = "18–34 MB", Kinds = new[] { "gpu", "cpu", "pc_case" } }, // hygiene:allow-cjk
            new CardImageCategoryPackInfo { Code = "08", PackKey = "card_pack.08", DefaultTitle = "08 桌垫拓展坞桌搭分包", SizeRange = "10–22 MB", Kinds = new[] { "mousepad", "dock", "chair", "phone", "device" } } // hygiene:allow-cjk
        };

        internal static List<string> DetectBrandTokens(string text) {
            var found = new List<string>();
            if (String.IsNullOrWhiteSpace(text)) return found;
            string[] toks = ExtractCoreTokens(text);
            for (int i = 0; i < toks.Length; i++) {
                string t = toks[i];
                for (int b = 0; b < BrandTokens.Length; b++) {
                    if (String.Equals(t, BrandTokens[b], StringComparison.OrdinalIgnoreCase)) {
                        if (!found.Contains(BrandTokens[b])) found.Add(BrandTokens[b]);
                        break;
                    }
                }
            }
            return found;
        }

        static bool AreBrandsCompatible(List<string> a, List<string> b) {
            for (int i = 0; i < a.Count; i++) {
                for (int j = 0; j < b.Count; j++) {
                    if (String.Equals(a[i], b[j], StringComparison.OrdinalIgnoreCase)) return true;
                    for (int f = 0; f < CompatibleBrandFamilies.Length; f++) {
                        string[] fam = CompatibleBrandFamilies[f];
                        bool hasA = Array.IndexOf(fam, a[i]) >= 0;
                        bool hasB = Array.IndexOf(fam, b[j]) >= 0;
                        if (hasA && hasB) return true;
                    }
                }
            }
            return false;
        }

        internal static CardImageCategoryPackInfo RecommendCategoryPack(string deviceKind, string deviceName = null) {
            string kind = !String.IsNullOrWhiteSpace(deviceKind) ? deviceKind.Trim().ToLowerInvariant() : (InferKindFromPath(deviceName) ?? "device");
            for (int i = 0; i < CategoryPackCatalog.Length; i++) {
                var pack = CategoryPackCatalog[i];
                for (int k = 0; k < pack.Kinds.Length; k++) {
                    if (String.Equals(pack.Kinds[k], kind, StringComparison.OrdinalIgnoreCase)) return pack;
                }
            }
            return CategoryPackCatalog[CategoryPackCatalog.Length - 1];
        }

        internal static List<CardImageUnmatchedPackHint> BuildUnmatchedPackHints(IList<ControlCenterDeviceItem> devices, AudioBindings pref) {
            var byCode = new Dictionary<string, CardImageUnmatchedPackHint>(StringComparer.Ordinal);
            var ordered = new List<CardImageUnmatchedPackHint>();
            if (devices == null) return ordered;
            for (int i = 0; i < devices.Count; i++) {
                var dev = devices[i];
                if (dev == null || String.IsNullOrEmpty(dev.Key) || String.IsNullOrWhiteSpace(dev.Name)) continue;
                string existing = pref != null ? CustomDeviceCardImageStore.ResolveCardImagePath(pref, dev.Key) : null;
                if (!String.IsNullOrEmpty(existing) && File.Exists(existing)) continue;
                var pack = RecommendCategoryPack(dev.Kind, dev.Name);
                CardImageUnmatchedPackHint hint;
                if (!byCode.TryGetValue(pack.Code, out hint)) {
                    hint = new CardImageUnmatchedPackHint { Pack = pack };
                    byCode[pack.Code] = hint;
                    ordered.Add(hint);
                }
                if (!hint.DeviceNames.Contains(dev.Name)) hint.DeviceNames.Add(dev.Name);
                var brands = DetectBrandTokens(dev.Name);
                for (int b = 0; b < brands.Count; b++) {
                    if (!hint.Brands.Contains(brands[b])) hint.Brands.Add(brands[b]);
                }
            }
            ordered.Sort(delegate(CardImageUnmatchedPackHint a, CardImageUnmatchedPackHint b) {
                return StringComparer.Ordinal.Compare(a.Pack.Code, b.Pack.Code);
            });
            return ordered;
        }

        internal static string FormatUnmatchedPackSummary(IList<CardImageUnmatchedPackHint> hints) {
            if (hints == null || hints.Count == 0) return "";
            var parts = new List<string>(hints.Count);
            for (int i = 0; i < hints.Count && i < 3; i++) {
                var h = hints[i];
                string title = Localization.T(h.Pack.PackKey, h.Pack.DefaultTitle);
                parts.Add(title + " (" + h.Pack.SizeRange + ")");
            }
            string list = String.Join(" / ", parts.ToArray());
            if (hints.Count > 3) list += " …";
            return Localization.Format("card_pack.unmatched_hint", "检测到未配图设备，推荐按需下载对应品类分包（10–35 MB）并用 ZIP 免解压导入：{0}", list);
        }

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

            // 若双方都识别到明确品牌且品牌家族零交集（如漫步者电竞 vs 漫步者、北通 vs 盖世小鸡、机械师 vs 机械革命），
            // 强制封顶 35 分杜绝跨品牌同名型号误配。
            var dBrands = DetectBrandTokens(deviceName);
            var aBrands = DetectBrandTokens(assetStem);
            if (dBrands.Count > 0 && aBrands.Count > 0 && !AreBrandsCompatible(dBrands, aBrands) && score > 35) {
                score = 35;
            }

            // 仅含通用代差词（如 "Pro Max"）而无明确品牌或有效独立型号时，封顶 49 分禁止默认勾选。
            if (!hasDistinctDeviceModel && dBrands.Count == 0 && score > 49) {
                score = 49;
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
