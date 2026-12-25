using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class AssetPackDeviceRef {
        internal string Key;
        internal string Name;
        internal AssetPackDeviceRef() { }
        internal AssetPackDeviceRef(string key, string name) {
            Key = key ?? "";
            Name = name ?? "";
        }
    }

    internal sealed class UserAssetPackSummary {
        internal int CardImageCount;
        internal int MatchedDeviceCount;
        internal int SkinCount;
        internal int SkinAssetCount;
        internal int ThemeCount;
        internal int SkippedCount;
    }

    [DataContract]
    internal sealed class UserAssetPackManifest {
        [DataMember(Name = "schema")] public int Schema = 1;
        [DataMember(Name = "kind")] public string Kind = "myfinder-asset-pack";
        [DataMember(Name = "appVersion")] public string AppVersion = "";
        [DataMember(Name = "exportedUtc")] public string ExportedUtc = "";
        [DataMember(Name = "cards")] public List<UserAssetCardEntry> Cards = new List<UserAssetCardEntry>();
        [DataMember(Name = "skins")] public List<string> Skins = new List<string>();
        [DataMember(Name = "themes")] public List<string> Themes = new List<string>();
    }

    [DataContract]
    internal sealed class UserAssetCardEntry {
        [DataMember(Name = "deviceKey")] public string DeviceKey = "";
        [DataMember(Name = "deviceName")] public string DeviceName = "";
        [DataMember(Name = "file")] public string File = "";
    }

    // 个人素材库（设备真机图 / 自制皮肤及配套贴图 / 预留自定义主题）的独立导入、导出与定位服务。
    // 与 .mfbackup 整机备份严格区分：素材分享包不含任何偏好设置、快捷键或支持者凭据，导入绝不覆盖对方设置。
    internal static class UserAssetPackArchive {
        internal const long MaxTotalUncompressedBytes = 50L * 1024L * 1024L;
        internal const long MaxSingleImageBytes = 10L * 1024L * 1024L;
        internal const long MaxSkinJsonBytes = 256L * 1024L;
        internal const long MaxThemeEntryBytes = 5L * 1024L * 1024L;
        internal const int MaxEntryCount = 400;
        internal const int MaxRelativeDepth = 3;

        internal const string CardFolder = "card-images/";
        internal const string SkinFolder = "custom-skins/";
        internal const string ThemeFolder = "custom-themes/";

        static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        internal static Action<string> OpenFolderOverride { get; set; }
        internal static Action<string> RevealFileOverride { get; set; }
        internal static Func<string> CustomThemesDirectoryOverride { get; set; }

        internal static string CustomThemesDirectory {
            get {
                if (CustomThemesDirectoryOverride != null) return CustomThemesDirectoryOverride();
                try { return Path.Combine(DeviceSettings.DataDirectory, "custom-themes"); }
                catch (Exception ex) {
                    SafeDiagnostic.Transition("asset_pack", "themes_dir_err:" + ex.GetType().Name);
                    return null;
                }
            }
        }

        internal static string BuildSuggestedDeviceImageFileName(string deviceName, string fallbackKey) {
            string raw = !String.IsNullOrWhiteSpace(deviceName) ? deviceName.Trim() : (fallbackKey ?? "device").Trim();
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            bool lastDash = false;
            for (int i = 0; i < raw.Length && sb.Length < 48; i++) {
                char c = raw[i];
                if (Char.IsControl(c) || DeviceSettings.IsBidiChar(c)) continue;
                bool bad = c == '/' || c == '\\' || c == ':' || c == '.' || c == ' ' || c == '\t';
                if (!bad) {
                    for (int j = 0; j < invalid.Length; j++) {
                        if (c == invalid[j]) { bad = true; break; }
                    }
                }
                if (bad) {
                    if (sb.Length > 0 && !lastDash) { sb.Append('-'); lastDash = true; }
                } else {
                    sb.Append(c);
                    lastDash = (c == '-');
                }
            }
            string stem = sb.ToString().Trim('-', '_');
            if (stem.Length == 0) stem = "device-image";
            return stem + ".png";
        }

        internal static bool HasPngMagic(string filePath) {
            if (String.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
            try {
                byte[] header = new byte[PngMagic.Length];
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
                    if (fs.Length < PngMagic.Length) return false;
                    int read = fs.Read(header, 0, header.Length);
                    if (read != header.Length) return false;
                }
                for (int i = 0; i < PngMagic.Length; i++) {
                    if (header[i] != PngMagic[i]) return false;
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("asset_pack", "png_magic_err:" + ex.GetType().Name);
                return false;
            }
        }

        internal static bool IsSafeRelativePath(string relPath, int maxSegments) {
            if (String.IsNullOrWhiteSpace(relPath) || relPath.Length > 200) return false;
            if (relPath.StartsWith("/", StringComparison.Ordinal) || relPath.StartsWith("\\", StringComparison.Ordinal)) return false;
            if (relPath.IndexOf(':') >= 0) return false;
            for (int i = 0; i < relPath.Length; i++) {
                char c = relPath[i];
                if (Char.IsControl(c) || DeviceSettings.IsBidiChar(c)) return false;
            }
            string norm = relPath.Replace('\\', '/');
            string[] parts = norm.Split('/');
            if (parts.Length == 0 || parts.Length > maxSegments) return false;
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < parts.Length; i++) {
                string p = parts[i];
                if (String.IsNullOrWhiteSpace(p) || p == "." || p == "..") return false;
                if (p.EndsWith(".", StringComparison.Ordinal) || p.EndsWith(" ", StringComparison.Ordinal)) return false;
                if (p.IndexOfAny(invalid) >= 0) return false;
            }
            return true;
        }

        internal static bool ExportSingleCardImage(string sourceManagedPath, string destinationPath, out string error) {
            error = null;
            if (String.IsNullOrWhiteSpace(sourceManagedPath) || !File.Exists(sourceManagedPath)) {
                error = "未找到该设备的图片文件。";
                return false;
            }
            if (!CustomDeviceCardImageStore.IsManagedCardImagePath(sourceManagedPath)
                || CustomDeviceCardImageStore.HasReparsePointComponent(sourceManagedPath)) {
                error = "图片路径异常，已拒绝导出。";
                return false;
            }
            if (String.IsNullOrWhiteSpace(destinationPath)) {
                error = "未指定导出路径。";
                return false;
            }
            try {
                string destFull = Path.GetFullPath(destinationPath);
                if (!SkinPluginLauncher.IsLocalAbsolutePath(destFull)) {
                    error = "仅支持导出到本地磁盘路径。";
                    return false;
                }
                string dir = Path.GetDirectoryName(destFull);
                if (String.IsNullOrEmpty(dir)) {
                    error = "导出目录无效。";
                    return false;
                }
                Directory.CreateDirectory(dir);
                string temp = Path.Combine(dir, ".export-img-" + Guid.NewGuid().ToString("N") + ".tmp");
                try {
                    File.Copy(sourceManagedPath, temp, true);
                    AtomicText.ReplaceFile(temp, destFull);
                } finally {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception ex) { SafeDiagnostic.Transition("asset_pack", "export_img_cleanup:" + ex.GetType().Name); }
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("asset_pack", "export_single_err:" + ex.GetType().Name);
                error = "导出图片失败：" + ex.Message;
                return false;
            }
        }

        internal static bool RevealManagedCardImage(string path, out string error) {
            error = null;
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
                error = "未找到该设备的图片文件。";
                return false;
            }
            if (!CustomDeviceCardImageStore.IsManagedCardImagePath(path)
                || CustomDeviceCardImageStore.HasReparsePointComponent(path)) {
                error = "图片路径不在个人素材库内，已拒绝打开。";
                return false;
            }
            string full = Path.GetFullPath(path);
            if (RevealFileOverride != null) {
                RevealFileOverride(full);
                return true;
            }
            try {
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(explorer, "/select,\"" + full + "\"") { UseShellExecute = true });
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("asset_pack", "reveal_err:" + ex.GetType().Name);
                error = "无法打开资源管理器：" + ex.Message;
                return false;
            }
        }

        internal static bool OpenManagedDirectory(string dirPath, out string error) {
            error = null;
            if (String.IsNullOrWhiteSpace(dirPath) || !SkinPluginLauncher.IsLocalAbsolutePath(dirPath)) {
                error = "目录路径无效。";
                return false;
            }
            try {
                string full = Path.GetFullPath(dirPath);
                if (SkinPluginLauncher.HasReparsePointInPath(full)) {
                    error = "目录包含不安全的链接，已拒绝打开。";
                    return false;
                }
                Directory.CreateDirectory(full);
                if (SkinPluginLauncher.HasReparsePointInPath(full)) {
                    error = "目录包含不安全的链接，已拒绝打开。";
                    return false;
                }
                if (OpenFolderOverride != null) {
                    OpenFolderOverride(full);
                    return true;
                }
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(explorer, "\"" + full + "\"") { UseShellExecute = true });
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("asset_pack", "open_dir_err:" + ex.GetType().Name);
                error = "无法打开目录：" + ex.Message;
                return false;
            }
        }

        // 收集用户目录中的自定义皮肤（.json）与安全相对路径 PNG 贴图。
        internal static List<KeyValuePair<string, string>> CollectSafeSkinFiles(string skinDir, out int skinJsonCount, out int skinPngCount) {
            skinJsonCount = 0;
            skinPngCount = 0;
            var results = new List<KeyValuePair<string, string>>();
            if (String.IsNullOrEmpty(skinDir) || !Directory.Exists(skinDir) || SkinPluginLauncher.HasReparsePointInPath(skinDir)) {
                return results;
            }
            string root = Path.GetFullPath(skinDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            CollectSafeFilesRecursive(skinDir, root, 0, results, true, ref skinJsonCount, ref skinPngCount);
            return results;
        }

        internal static List<KeyValuePair<string, string>> CollectSafeThemeFiles(string themeDir) {
            var results = new List<KeyValuePair<string, string>>();
            if (String.IsNullOrEmpty(themeDir) || !Directory.Exists(themeDir) || SkinPluginLauncher.HasReparsePointInPath(themeDir)) {
                return results;
            }
            int j = 0, p = 0;
            string root = Path.GetFullPath(themeDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            CollectSafeFilesRecursive(themeDir, root, 0, results, false, ref j, ref p);
            return results;
        }

        static void CollectSafeFilesRecursive(string currentDir, string rootPrefix, int depth, List<KeyValuePair<string, string>> output, bool isSkinDir, ref int jsonCount, ref int pngCount) {
            if (depth >= MaxRelativeDepth || output.Count >= 200) return;
            try {
                string[] files = Directory.GetFiles(currentDir);
                for (int i = 0; i < files.Length && output.Count < 200; i++) {
                    string full = Path.GetFullPath(files[i]);
                    if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string rel = full.Substring(rootPrefix.Length).Replace('\\', '/');
                    if (!IsSafeRelativePath(rel, MaxRelativeDepth)) continue;
                    var fi = new FileInfo(full);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    string ext = Path.GetExtension(full).ToLowerInvariant();
                    if (isSkinDir) {
                        if (ext == ".json" && depth == 0 && fi.Length > 0 && fi.Length <= MaxSkinJsonBytes) {
                            output.Add(new KeyValuePair<string, string>(rel, full));
                            jsonCount++;
                        } else if (ext == ".png" && fi.Length > 0 && fi.Length <= MaxSingleImageBytes && HasPngMagic(full)) {
                            output.Add(new KeyValuePair<string, string>(rel, full));
                            pngCount++;
                        }
                    } else {
                        if ((ext == ".json" || ext == ".png" || ext == ".theme") && fi.Length > 0 && fi.Length <= MaxThemeEntryBytes) {
                            if (ext == ".png" && !HasPngMagic(full)) continue;
                            output.Add(new KeyValuePair<string, string>(rel, full));
                        }
                    }
                }
                if (depth + 1 < MaxRelativeDepth) {
                    string[] subDirs = Directory.GetDirectories(currentDir);
                    for (int i = 0; i < subDirs.Length && output.Count < 200; i++) {
                        try {
                            FileAttributes attrs = File.GetAttributes(subDirs[i]);
                            if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                            CollectSafeFilesRecursive(subDirs[i], rootPrefix, depth + 1, output, isSkinDir, ref jsonCount, ref pngCount);
                        } catch (Exception ex) {
                            SafeDiagnostic.Transition("asset_pack", "scan_subdir_err:" + ex.GetType().Name);
                        }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("asset_pack", "scan_dir_err:" + ex.GetType().Name);
            }
        }

        internal static bool ExportAssetPack(string destinationZipPath, AudioBindings pref, Func<string, string> resolveDeviceName, out UserAssetPackSummary summary, out string error) {
            summary = new UserAssetPackSummary();
            error = null;
            if (String.IsNullOrWhiteSpace(destinationZipPath)) {
                error = "未指定导出文件路径。";
                return false;
            }
            string destFull;
            try { destFull = Path.GetFullPath(destinationZipPath); }
            catch (Exception ex) { error = "导出路径无效：" + ex.Message; return false; }
            if (!SkinPluginLauncher.IsLocalAbsolutePath(destFull)) {
                error = "仅支持导出到本地磁盘路径。";
                return false;
            }
            string dir = Path.GetDirectoryName(destFull);
            if (String.IsNullOrEmpty(dir)) {
                error = "导出目录无效。";
                return false;
            }
            Directory.CreateDirectory(dir);
            string tempZip = Path.Combine(dir, ".asset-pack-" + Guid.NewGuid().ToString("N") + ".tmp");

            try {
                var manifest = new UserAssetPackManifest {
                    Schema = 1,
                    Kind = "myfinder-asset-pack",
                    AppVersion = AppRuntime.Version,
                    ExportedUtc = DateTime.UtcNow.ToString("o")
                };

                var cardSources = new List<KeyValuePair<string, string>>();
                var usedCardNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (pref != null && pref.DeviceCustomCardImages != null) {
                    foreach (var kv in pref.DeviceCustomCardImages) {
                        if (String.IsNullOrWhiteSpace(kv.Key) || String.IsNullOrWhiteSpace(kv.Value)) continue;
                        if (!File.Exists(kv.Value) || CustomDeviceCardImageStore.HasReparsePointComponent(kv.Value)) continue;
                        string displayName = resolveDeviceName != null ? resolveDeviceName(kv.Key) : kv.Key;
                        string baseStem = Path.GetFileNameWithoutExtension(BuildSuggestedDeviceImageFileName(displayName, kv.Key));
                        string keyHash = ComputeShortHash(kv.Key);
                        string zipName = baseStem + "__" + keyHash + ".png";
                        if (!usedCardNames.Add(zipName)) continue;
                        if (!IsSafeRelativePath(CardFolder + zipName, MaxRelativeDepth + 1)) continue;
                        cardSources.Add(new KeyValuePair<string, string>(zipName, kv.Value));
                        manifest.Cards.Add(new UserAssetCardEntry {
                            DeviceKey = kv.Key,
                            DeviceName = String.IsNullOrWhiteSpace(displayName) ? kv.Key : displayName,
                            File = CardFolder + zipName
                        });
                    }
                }

                int skinJsonCount, skinPngCount;
                var skinFiles = CollectSafeSkinFiles(SkinPluginLauncher.UserSkinsDirectory, out skinJsonCount, out skinPngCount);
                for (int i = 0; i < skinFiles.Count; i++) manifest.Skins.Add(SkinFolder + skinFiles[i].Key);

                var themeFiles = CollectSafeThemeFiles(CustomThemesDirectory);
                for (int i = 0; i < themeFiles.Count; i++) manifest.Themes.Add(ThemeFolder + themeFiles[i].Key);

                summary.CardImageCount = cardSources.Count;
                summary.SkinCount = skinJsonCount;
                summary.SkinAssetCount = skinPngCount;
                summary.ThemeCount = themeFiles.Count;

                if (cardSources.Count == 0 && skinFiles.Count == 0 && themeFiles.Count == 0) {
                    error = "当前还没有可导出的自定义设备图、自制皮肤或主题。";
                    return false;
                }

                using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, false, Encoding.UTF8)) {
                    using (var ms = new MemoryStream()) {
                        new DataContractJsonSerializer(typeof(UserAssetPackManifest)).WriteObject(ms, manifest);
                        WriteBytes(zip, "manifest.json", ms.ToArray());
                    }
                    for (int i = 0; i < cardSources.Count; i++) {
                        WriteFile(zip, CardFolder + cardSources[i].Key, cardSources[i].Value, MaxSingleImageBytes);
                    }
                    for (int i = 0; i < skinFiles.Count; i++) {
                        long cap = skinFiles[i].Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? MaxSkinJsonBytes : MaxSingleImageBytes;
                        WriteFile(zip, SkinFolder + skinFiles[i].Key, skinFiles[i].Value, cap);
                    }
                    for (int i = 0; i < themeFiles.Count; i++) {
                        WriteFile(zip, ThemeFolder + themeFiles[i].Key, themeFiles[i].Value, MaxThemeEntryBytes);
                    }
                }

                AtomicText.ReplaceFile(tempZip, destFull);
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("asset_pack", "export_err:" + ex.GetType().Name);
                error = "导出素材分享包失败：" + ex.Message;
                return false;
            } finally {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); }
                catch (Exception ex) { SafeDiagnostic.Transition("asset_pack", "export_cleanup:" + ex.GetType().Name); }
            }
        }

        internal static bool ImportAssetPack(string sourcePath, AudioBindings targetPref, IList<AssetPackDeviceRef> currentDevices, out UserAssetPackSummary summary, out string error) {
            summary = new UserAssetPackSummary();
            error = null;
            if (String.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) {
                error = "所选文件不存在。";
                return false;
            }
            FileAttributes attrs = File.GetAttributes(sourcePath);
            if ((attrs & FileAttributes.Directory) != 0 || (attrs & FileAttributes.ReparsePoint) != 0) {
                error = "不支持直接导入文件夹或符号链接，请选择 .zip 或 .json 文件。";
                return false;
            }
            string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (ext == ".json") {
                return ImportSingleSkinJson(sourcePath, out summary, out error);
            }
            if (ext != ".zip") {
                error = "仅支持导入 .zip 素材/皮肤包，或单个 .json 皮肤文件。";
                return false;
            }

            string stageDir = Path.Combine(DeviceSettings.DataDirectory, ".asset-import-" + Guid.NewGuid().ToString("N"));
            try {
                Directory.CreateDirectory(stageDir);
                string stageRoot = Path.GetFullPath(stageDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                long totalBytes = 0;

                using (var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, false, Encoding.UTF8)) {
                    if (zip.Entries.Count > MaxEntryCount) {
                        error = "素材包文件数量超过安全上限（" + MaxEntryCount + "）。";
                        return false;
                    }
                    for (int i = 0; i < zip.Entries.Count; i++) {
                        var entry = zip.Entries[i];
                        if (String.IsNullOrEmpty(entry.Name)) continue;
                        string norm = entry.FullName.Replace('\\', '/');
                        if (!IsSafeRelativePath(norm, MaxRelativeDepth + 1)) {
                            error = "素材包包含不安全的路径条目，已拒绝导入。";
                            return false;
                        }
                        string entryExt = Path.GetExtension(norm).ToLowerInvariant();
                        long limit = entryExt == ".json" ? MaxSkinJsonBytes : MaxSingleImageBytes;
                        string outPath = Path.GetFullPath(Path.Combine(stageDir, norm.Replace('/', Path.DirectorySeparatorChar)));
                        if (!outPath.StartsWith(stageRoot, StringComparison.OrdinalIgnoreCase)) {
                            error = "素材包路径越界，已拒绝导入。";
                            return false;
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                        long written = 0;
                        using (var es = entry.Open())
                        using (var os = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
                            byte[] buf = new byte[16384];
                            int read;
                            while ((read = es.Read(buf, 0, buf.Length)) > 0) {
                                written += read;
                                totalBytes += read;
                                if (written > limit || totalBytes > MaxTotalUncompressedBytes) {
                                    error = "素材包解压体积超过安全上限（50 MB），已拒绝导入。";
                                    return false;
                                }
                                os.Write(buf, 0, read);
                            }
                        }
                    }
                }

                // 1) Read optional manifest for exact device key mapping
                UserAssetPackManifest manifest = null;
                string manifestPath = Path.Combine(stageDir, "manifest.json");
                if (File.Exists(manifestPath)) {
                    try {
                        byte[] mBytes = File.ReadAllBytes(manifestPath);
                        using (var ms = new MemoryStream(mBytes)) {
                            manifest = new DataContractJsonSerializer(typeof(UserAssetPackManifest)).ReadObject(ms) as UserAssetPackManifest;
                        }
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("asset_pack", "manifest_parse_err:" + ex.GetType().Name);
                    }
                }

                // 2) Import custom skins (JSON strictly validated, PNG magic verified)
                string stagedSkins = Path.Combine(stageDir, SkinFolder.TrimEnd('/'));
                if (Directory.Exists(stagedSkins)) {
                    ImportStagedSkins(stagedSkins, stageRoot, summary);
                } else {
                    // Also allow standalone skin zip (JSON + PNG directly at root)
                    string[] rootJsons = Directory.GetFiles(stageDir, "*.json", SearchOption.TopDirectoryOnly);
                    bool hasStandaloneSkin = false;
                    for (int i = 0; i < rootJsons.Length; i++) {
                        if (!String.Equals(Path.GetFileName(rootJsons[i]), "manifest.json", StringComparison.OrdinalIgnoreCase)) {
                            hasStandaloneSkin = true;
                            break;
                        }
                    }
                    if (hasStandaloneSkin) {
                        ImportStagedSkins(stageDir, stageRoot, summary);
                    }
                }

                // 3) Import custom themes (future-ready reserved directory)
                string stagedThemes = Path.Combine(stageDir, ThemeFolder.TrimEnd('/'));
                if (Directory.Exists(stagedThemes)) {
                    ImportStagedThemes(stagedThemes, summary);
                }

                // 4) Import matched device card images incrementally (never alters unrelated preferences)
                string stagedCards = Path.Combine(stageDir, CardFolder.TrimEnd('/'));
                if (Directory.Exists(stagedCards) && targetPref != null) {
                    ImportStagedCards(stagedCards, manifest, targetPref, currentDevices, summary);
                }

                if (summary.CardImageCount == 0 && summary.SkinCount == 0 && summary.SkinAssetCount == 0 && summary.ThemeCount == 0) {
                    error = summary.SkippedCount > 0
                        ? "包内内容未通过安全校验或未匹配到当前设备。"
                        : "未在所选包中找到可导入的皮肤、主题或设备真机图。";
                    return false;
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("asset_pack", "import_err:" + ex.GetType().Name);
                error = "导入素材包失败：" + ex.Message;
                return false;
            } finally {
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); }
                catch (Exception ex) { SafeDiagnostic.Transition("asset_pack", "import_cleanup:" + ex.GetType().Name); }
            }
        }

        static bool ImportSingleSkinJson(string sourcePath, out UserAssetPackSummary summary, out string error) {
            summary = new UserAssetPackSummary();
            error = null;
            try {
                var fi = new FileInfo(sourcePath);
                if (fi.Length <= 0 || fi.Length > MaxSkinJsonBytes) {
                    error = "皮肤文件体积无效或超过 256 KB 上限。";
                    return false;
                }
                string text = File.ReadAllText(sourcePath, Encoding.UTF8);
                string safeName, dispName, valErr;
                if (!SkinClipboardImporter.ValidateDeclarativeSkinJson(text, out safeName, out dispName, out valErr)) {
                    error = valErr ?? "皮肤文件未通过安全性校验。";
                    return false;
                }
                string targetDir = SkinPluginLauncher.UserSkinsDirectory;
                if (String.IsNullOrEmpty(targetDir) || SkinPluginLauncher.HasReparsePointInPath(targetDir)) {
                    error = "自定义皮肤目录不可写入。";
                    return false;
                }
                Directory.CreateDirectory(targetDir);
                string target = Path.Combine(targetDir, safeName);
                if (SkinPluginLauncher.HasReparsePointInPath(target)) {
                    error = "目标路径包含不安全的链接。";
                    return false;
                }
                WriteUtf8Atomic(target, text);
                summary.SkinCount = 1;
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("asset_pack", "import_skin_err:" + ex.GetType().Name);
                error = "导入皮肤失败：" + ex.Message;
                return false;
            }
        }

        static void ImportStagedSkins(string stagedSkinsDir, string stageRoot, UserAssetPackSummary summary) {
            string targetDir = SkinPluginLauncher.UserSkinsDirectory;
            if (String.IsNullOrEmpty(targetDir) || SkinPluginLauncher.HasReparsePointInPath(targetDir)) return;
            Directory.CreateDirectory(targetDir);
            string targetRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string srcRoot = Path.GetFullPath(stagedSkinsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            string[] jsons = Directory.GetFiles(stagedSkinsDir, "*.json", SearchOption.TopDirectoryOnly);
            for (int i = 0; i < jsons.Length; i++) {
                string fileName = Path.GetFileName(jsons[i]);
                if (String.Equals(fileName, "manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                try {
                    string text = File.ReadAllText(jsons[i], Encoding.UTF8);
                    string safeName, dispName, valErr;
                    if (!SkinClipboardImporter.ValidateDeclarativeSkinJson(text, out safeName, out dispName, out valErr)) {
                        summary.SkippedCount++;
                        continue;
                    }
                    string dst = Path.GetFullPath(Path.Combine(targetDir, safeName));
                    if (!dst.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase) || SkinPluginLauncher.HasReparsePointInPath(dst)) {
                        summary.SkippedCount++;
                        continue;
                    }
                    WriteUtf8Atomic(dst, text);
                    summary.SkinCount++;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("asset_pack", "skin_json_skip:" + ex.GetType().Name);
                    summary.SkippedCount++;
                }
            }

            string[] pngs = Directory.GetFiles(stagedSkinsDir, "*.png", SearchOption.AllDirectories);
            for (int i = 0; i < pngs.Length; i++) {
                string full = Path.GetFullPath(pngs[i]);
                if (!full.StartsWith(srcRoot, StringComparison.OrdinalIgnoreCase)) continue;
                string rel = full.Substring(srcRoot.Length).Replace('\\', '/');
                if (!IsSafeRelativePath(rel, MaxRelativeDepth) || !HasPngMagic(full)) {
                    summary.SkippedCount++;
                    continue;
                }
                string dst = Path.GetFullPath(Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!dst.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase)) {
                    summary.SkippedCount++;
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                if (SkinPluginLauncher.HasReparsePointInPath(dst)) {
                    summary.SkippedCount++;
                    continue;
                }
                File.Copy(full, dst, true);
                summary.SkinAssetCount++;
            }
        }

        static void ImportStagedThemes(string stagedThemesDir, UserAssetPackSummary summary) {
            string targetDir = CustomThemesDirectory;
            if (String.IsNullOrEmpty(targetDir) || SkinPluginLauncher.HasReparsePointInPath(targetDir)) return;
            Directory.CreateDirectory(targetDir);
            string targetRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string srcRoot = Path.GetFullPath(stagedThemesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            string[] allFiles = Directory.GetFiles(stagedThemesDir, "*", SearchOption.AllDirectories);
            for (int i = 0; i < allFiles.Length; i++) {
                string full = Path.GetFullPath(allFiles[i]);
                if (!full.StartsWith(srcRoot, StringComparison.OrdinalIgnoreCase)) continue;
                string rel = full.Substring(srcRoot.Length).Replace('\\', '/');
                string ext = Path.GetExtension(rel).ToLowerInvariant();
                if (!IsSafeRelativePath(rel, MaxRelativeDepth) || (ext != ".json" && ext != ".png" && ext != ".theme")) {
                    summary.SkippedCount++;
                    continue;
                }
                if (ext == ".png" && !HasPngMagic(full)) {
                    summary.SkippedCount++;
                    continue;
                }
                string dst = Path.GetFullPath(Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!dst.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase)) {
                    summary.SkippedCount++;
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                if (SkinPluginLauncher.HasReparsePointInPath(dst)) {
                    summary.SkippedCount++;
                    continue;
                }
                File.Copy(full, dst, true);
                summary.ThemeCount++;
            }
        }

        static void ImportStagedCards(string stagedCardsDir, UserAssetPackManifest manifest, AudioBindings targetPref, IList<AssetPackDeviceRef> currentDevices, UserAssetPackSummary summary) {
            if (targetPref.DeviceCustomCardImages == null) targetPref.DeviceCustomCardImages = new Dictionary<string, string>(StringComparer.Ordinal);
            if (targetPref.DeviceCustomCardImageFits == null) targetPref.DeviceCustomCardImageFits = new Dictionary<string, string>(StringComparer.Ordinal);

            var devByKey = new Dictionary<string, AssetPackDeviceRef>(StringComparer.OrdinalIgnoreCase);
            var devByName = new Dictionary<string, AssetPackDeviceRef>(StringComparer.OrdinalIgnoreCase);
            if (currentDevices != null) {
                for (int i = 0; i < currentDevices.Count; i++) {
                    var d = currentDevices[i];
                    if (d == null || String.IsNullOrWhiteSpace(d.Key)) continue;
                    if (!devByKey.ContainsKey(d.Key)) devByKey[d.Key] = d;
                    if (!String.IsNullOrWhiteSpace(d.Name) && !devByName.ContainsKey(d.Name.Trim())) devByName[d.Name.Trim()] = d;
                }
            }

            bool usedManifest = false;
            if (manifest != null && manifest.Cards != null && manifest.Cards.Count > 0) {
                usedManifest = true;
                for (int i = 0; i < manifest.Cards.Count; i++) {
                    var entry = manifest.Cards[i];
                    if (entry == null || String.IsNullOrWhiteSpace(entry.File) || String.IsNullOrWhiteSpace(entry.DeviceKey)) continue;
                    string rel = entry.File.Replace('\\', '/');
                    if (!rel.StartsWith(CardFolder, StringComparison.OrdinalIgnoreCase)) continue;
                    string fName = rel.Substring(CardFolder.Length);
                    if (!IsSafeRelativePath(fName, 1)) { summary.SkippedCount++; continue; }
                    string full = Path.Combine(stagedCardsDir, fName);
                    if (!File.Exists(full) || !HasPngMagic(full)) { summary.SkippedCount++; continue; }

                    string targetKey = entry.DeviceKey;
                    AssetPackDeviceRef matched;
                    if (devByKey.TryGetValue(entry.DeviceKey, out matched)) {
                        targetKey = matched.Key;
                        summary.MatchedDeviceCount++;
                    } else if (!String.IsNullOrWhiteSpace(entry.DeviceName) && devByName.TryGetValue(entry.DeviceName.Trim(), out matched)) {
                        targetKey = matched.Key;
                        summary.MatchedDeviceCount++;
                    }

                    string normKey = AudioBindings.NormalizeDevicePreferenceKey(targetKey);
                    if (String.IsNullOrEmpty(normKey)) { summary.SkippedCount++; continue; }

                    string managedPath, impErr;
                    bool hasAlpha;
                    if (CustomDeviceCardImageStore.ImportCardImageForDevice(normKey, full, out managedPath, out hasAlpha, out impErr)) {
                        targetPref.DeviceCustomCardImages[normKey] = managedPath;
                        targetPref.DeviceCustomCardImageFits[normKey] = hasAlpha ? "contain" : "cover";
                        summary.CardImageCount++;
                    } else {
                        summary.SkippedCount++;
                    }
                }
            }

            if (!usedManifest && currentDevices != null && currentDevices.Count > 0) {
                string[] files = Directory.GetFiles(stagedCardsDir, "*.png", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < files.Length; i++) {
                    if (!HasPngMagic(files[i])) { summary.SkippedCount++; continue; }
                    string stem = Path.GetFileNameWithoutExtension(files[i]);
                    int split = stem.IndexOf("__", StringComparison.Ordinal);
                    string candidateName = (split > 0 ? stem.Substring(0, split) : stem).Replace('-', ' ').Trim();
                    AssetPackDeviceRef matched = null;
                    for (int j = 0; j < currentDevices.Count; j++) {
                        var d = currentDevices[j];
                        if (d == null || String.IsNullOrWhiteSpace(d.Name)) continue;
                        if (String.Equals(d.Name.Trim(), candidateName, StringComparison.OrdinalIgnoreCase)) { matched = d; break; }
                    }
                    if (matched == null) { summary.SkippedCount++; continue; }
                    string managedPath, impErr;
                    bool hasAlpha;
                    if (CustomDeviceCardImageStore.ImportCardImageForDevice(matched.Key, files[i], out managedPath, out hasAlpha, out impErr)) {
                        targetPref.DeviceCustomCardImages[matched.Key] = managedPath;
                        targetPref.DeviceCustomCardImageFits[matched.Key] = hasAlpha ? "contain" : "cover";
                        summary.CardImageCount++;
                        summary.MatchedDeviceCount++;
                    } else {
                        summary.SkippedCount++;
                    }
                }
            }
        }

        static void WriteUtf8Atomic(string targetPath, string text) {
            string dir = Path.GetDirectoryName(targetPath);
            string tmp = Path.Combine(dir, ".skin-imp-" + Guid.NewGuid().ToString("N") + ".tmp");
            try {
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                AtomicText.ReplaceFile(tmp, targetPath);
            } finally {
                try { if (File.Exists(tmp)) File.Delete(tmp); }
                catch (Exception ex) { SafeDiagnostic.Transition("asset_pack", "skin_tmp_clean:" + ex.GetType().Name); }
            }
        }

        static string ComputeShortHash(string text) {
            using (var sha = System.Security.Cryptography.SHA256.Create()) {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var sb = new StringBuilder(8);
                for (int i = 0; i < 4; i++) sb.Append(bytes[i].ToString("x2"));
                return sb.ToString();
            }
        }

        static void WriteBytes(ZipArchive zip, string entryName, byte[] data) {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using (var es = entry.Open()) es.Write(data, 0, data.Length);
        }

        static void WriteFile(ZipArchive zip, string entryName, string sourcePath, long maxBytes) {
            var fi = new FileInfo(sourcePath);
            if (fi.Length <= 0 || fi.Length > maxBytes) return;
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = entry.Open()) {
                byte[] buf = new byte[16384];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0) dst.Write(buf, 0, n);
            }
        }
    }
}
