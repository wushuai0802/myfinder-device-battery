using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using AtkBattery;

namespace AtkBatteryTray {
    [DataContract]
    internal sealed class ConfigBackupManifest {
        [DataMember(Order = 0, Name = "schema")] public int Schema = 1;
        [DataMember(Order = 1, Name = "appVersion")] public string AppVersion;
        [DataMember(Order = 2, Name = "exportedUtc")] public string ExportedUtc;
        [DataMember(Order = 3, Name = "cardImageCount")] public int CardImageCount;
        [DataMember(Order = 4, Name = "iconCount")] public int IconCount;
        [DataMember(Order = 5, Name = "skinCount")] public int SkinCount;
    }

    internal sealed class ConfigBackupSummary {
        internal int CardImageCount;
        internal int IconCount;
        internal int SkinCount;
        internal int ShowcaseCount;
    }

    // Portable ZIP backup/restore (.mfbackup) for preferences, showcase cards, custom device card photos,
    // custom small icons, and user custom JSON skins. Never bundles volatile caches or Local API tokens.
    internal static class ConfigBackupArchive {
        internal const long MaxTotalUncompressedBytes = 50L * 1024L * 1024L;
        internal const long MaxSingleEntryBytes = 10L * 1024L * 1024L;
        internal const long MaxSkinEntryBytes = 256L * 1024L;
        internal const int MaxEntryCount = 200;

        const string CardPrefix = "@managed-card/";
        const string IconPrefix = "@managed-icon/";
        const string CardFolder = "custom-card-images/";
        const string IconFolder = "custom-device-icons/";
        const string SkinFolder = "custom-skins/";
        const string ThemeFolder = "custom-themes/";

        internal static bool IsSafeArchiveEntryName(string fullName) {
            if (String.IsNullOrWhiteSpace(fullName)) return false;
            if (fullName.Length > 200) return false;
            if (fullName.StartsWith("/", StringComparison.Ordinal) || fullName.StartsWith("\\", StringComparison.Ordinal)) return false;
            if (fullName.IndexOf(':') >= 0) return false;
            for (int i = 0; i < fullName.Length; i++) {
                char c = fullName[i];
                if (Char.IsControl(c) || DeviceSettings.IsBidiChar(c)) return false;
            }
            string norm = fullName.Replace('\\', '/');
            string[] parts = norm.Split('/');
            for (int i = 0; i < parts.Length; i++) {
                string p = parts[i];
                if (p == ".." || p == ".") return false;
                if (p.Length > 0 && p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            }
            return true;
        }

        // Strip supporter tokens, leases, offline 2FA secrets, VIP QQ metadata, and webhook URLs from portable archives.
        internal static void StripSensitiveCredentials(AudioBindings settings) {
            if (settings == null) return;
            settings.SupporterToken = null;
            settings.SupporterActivationLease = null;
            settings.SupporterOffline2faTag = null;
            settings.SupporterOffline2faSecret = null;
            settings.SupporterLastQqNumber = null;
            settings.SupporterVipGroupId = null;
            settings.SupporterVipGroupName = null;
            if (settings.WebhookAlert != null) {
                settings.WebhookAlert.Url = null;
                settings.WebhookAlert.Enabled = false;
            }
        }

        // Preserve this PC's already-activated credentials and webhook endpoint when restoring a portable backup.
        internal static void PreserveLocalCredentials(AudioBindings restored, AudioBindings localCurrent) {
            if (restored == null) return;
            StripSensitiveCredentials(restored);
            if (localCurrent == null) return;
            restored.SupporterToken = localCurrent.SupporterToken;
            restored.SupporterActivationLease = localCurrent.SupporterActivationLease;
            restored.SupporterOffline2faTag = localCurrent.SupporterOffline2faTag;
            restored.SupporterOffline2faSecret = localCurrent.SupporterOffline2faSecret;
            restored.SupporterLastQqNumber = localCurrent.SupporterLastQqNumber;
            restored.SupporterVipGroupId = localCurrent.SupporterVipGroupId;
            restored.SupporterVipGroupName = localCurrent.SupporterVipGroupName;
            if (localCurrent.WebhookAlert != null && !String.IsNullOrWhiteSpace(localCurrent.WebhookAlert.Url)) {
                if (restored.WebhookAlert == null) restored.WebhookAlert = localCurrent.WebhookAlert.Clone();
                else {
                    restored.WebhookAlert.Template = localCurrent.WebhookAlert.Template;
                    restored.WebhookAlert.Url = localCurrent.WebhookAlert.Url;
                    restored.WebhookAlert.Enabled = localCurrent.WebhookAlert.Enabled;
                }
            }
        }

        internal static bool ExportBackup(string destinationZipPath, out ConfigBackupSummary summary, out string error) {
            summary = new ConfigBackupSummary();
            error = null;
            if (String.IsNullOrWhiteSpace(destinationZipPath)) {
                error = "未指定备份文件路径。";
                return false;
            }
            string destFull;
            try { destFull = Path.GetFullPath(destinationZipPath); }
            catch (Exception ex) { error = "备份路径无效：" + ex.Message; return false; }

            string dir = Path.GetDirectoryName(destFull);
            if (String.IsNullOrEmpty(dir)) { error = "备份目录无效。"; return false; }
            Directory.CreateDirectory(dir);
            string tempZip = Path.Combine(dir, ".mfbackup-" + Guid.NewGuid().ToString("N") + ".tmp");

            try {
                var portable = DeviceSettings.Current.Clone();
                StripSensitiveCredentials(portable);
                var cardFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var iconFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (portable.DeviceCustomCardImages != null && portable.DeviceCustomCardImages.Count > 0) {
                    var rewritten = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var kv in portable.DeviceCustomCardImages) {
                        if (String.IsNullOrWhiteSpace(kv.Key) || String.IsNullOrWhiteSpace(kv.Value)) continue;
                        if (File.Exists(kv.Value) && !CustomDeviceCardImageStore.HasReparsePointComponent(kv.Value)) {
                            string fileName = Path.GetFileName(kv.Value);
                            if (IsSafeArchiveEntryName(CardFolder + fileName)) {
                                cardFiles[fileName] = kv.Value;
                                rewritten[kv.Key] = CardPrefix + fileName;
                            }
                        }
                    }
                    portable.DeviceCustomCardImages = rewritten;
                }

                if (portable.DeviceCustomIcons != null && portable.DeviceCustomIcons.Count > 0) {
                    var rewritten = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var kv in portable.DeviceCustomIcons) {
                        if (String.IsNullOrWhiteSpace(kv.Key) || String.IsNullOrWhiteSpace(kv.Value)) continue;
                        if (File.Exists(kv.Value)) {
                            FileAttributes attrs = File.GetAttributes(kv.Value);
                            if ((attrs & FileAttributes.ReparsePoint) == 0) {
                                string fileName = Path.GetFileName(kv.Value);
                                if (IsSafeArchiveEntryName(IconFolder + fileName)) {
                                    iconFiles[fileName] = kv.Value;
                                    rewritten[kv.Key] = IconPrefix + fileName;
                                }
                            }
                        }
                    }
                    portable.DeviceCustomIcons = rewritten;
                }

                byte[] settingsBytes;
                using (var ms = new MemoryStream()) {
                    new DataContractJsonSerializer(typeof(AudioBindings)).WriteObject(ms, portable);
                    settingsBytes = ms.ToArray();
                }

                int skinJsonCount = 0;
                int skinPngCount = 0;
                var skinFiles = UserAssetPackArchive.CollectSafeSkinFiles(SkinPluginLauncher.UserSkinsDirectory, out skinJsonCount, out skinPngCount);
                var themeFiles = UserAssetPackArchive.CollectSafeThemeFiles(UserAssetPackArchive.CustomThemesDirectory);

                summary.CardImageCount = cardFiles.Count;
                summary.IconCount = iconFiles.Count;
                summary.SkinCount = skinJsonCount;
                summary.ShowcaseCount = portable.ShowcaseDevices != null ? portable.ShowcaseDevices.Count : 0;

                var manifest = new ConfigBackupManifest {
                    Schema = 1,
                    AppVersion = AppRuntime.Version,
                    ExportedUtc = DateTime.UtcNow.ToString("o"),
                    CardImageCount = cardFiles.Count,
                    IconCount = iconFiles.Count,
                    SkinCount = skinJsonCount
                };

                using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, false, Encoding.UTF8)) {
                    WriteBytesEntry(zip, "audio-settings.json", settingsBytes);
                    using (var ms = new MemoryStream()) {
                        new DataContractJsonSerializer(typeof(ConfigBackupManifest)).WriteObject(ms, manifest);
                        WriteBytesEntry(zip, "manifest.json", ms.ToArray());
                    }
                    foreach (var kv in cardFiles) WriteFileEntry(zip, CardFolder + kv.Key, kv.Value, MaxSingleEntryBytes);
                    foreach (var kv in iconFiles) WriteFileEntry(zip, IconFolder + kv.Key, kv.Value, MaxSingleEntryBytes);
                    for (int i = 0; i < skinFiles.Count; i++) {
                        long limit = skinFiles[i].Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? MaxSkinEntryBytes : MaxSingleEntryBytes;
                        WriteFileEntry(zip, SkinFolder + skinFiles[i].Key, skinFiles[i].Value, limit);
                    }
                    for (int i = 0; i < themeFiles.Count; i++) {
                        WriteFileEntry(zip, ThemeFolder + themeFiles[i].Key, themeFiles[i].Value, MaxSingleEntryBytes);
                    }
                }

                AtomicText.ReplaceFile(tempZip, destFull);
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("config_backup", "export_err:" + ex.GetType().Name);
                error = "导出备份失败：" + ex.Message;
                return false;
            } finally {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); }
                catch (Exception ex) { SafeDiagnostic.Transition("config_backup", "cleanup_tmp_export:" + ex.GetType().Name); }
            }
        }

        static void WriteBytesEntry(ZipArchive zip, string entryName, byte[] data) {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using (var es = entry.Open()) es.Write(data, 0, data.Length);
        }

        static void WriteFileEntry(ZipArchive zip, string entryName, string sourcePath, long maxBytes) {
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

        internal static bool ImportBackup(string sourceZipPath, out AudioBindings restoredBindings, out ConfigBackupSummary summary, out string error) {
            restoredBindings = null;
            summary = new ConfigBackupSummary();
            error = null;
            if (String.IsNullOrWhiteSpace(sourceZipPath) || !File.Exists(sourceZipPath)) {
                error = "所选备份文件不存在。";
                return false;
            }
            FileAttributes zipAttrs = File.GetAttributes(sourceZipPath);
            if ((zipAttrs & FileAttributes.Directory) != 0 || (zipAttrs & FileAttributes.ReparsePoint) != 0) {
                error = "不支持符号链接或目录作为备份包。";
                return false;
            }

            string stageDir = Path.Combine(DeviceSettings.DataDirectory, ".restore-" + Guid.NewGuid().ToString("N"));
            try {
                Directory.CreateDirectory(stageDir);
                long totalBytes = 0;
                int entryCount = 0;
                bool hasSettings = false;

                using (var fs = new FileStream(sourceZipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, false, Encoding.UTF8)) {
                    if (zip.Entries.Count > MaxEntryCount) {
                        error = "备份包包含文件数量超过安全上限（" + MaxEntryCount + "）。";
                        return false;
                    }
                    string stageRoot = Path.GetFullPath(stageDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    for (int i = 0; i < zip.Entries.Count; i++) {
                        var entry = zip.Entries[i];
                        if (String.IsNullOrEmpty(entry.Name)) continue; // directory entry
                        if (!IsSafeArchiveEntryName(entry.FullName)) {
                            error = "备份包包含不安全的路径条目，已拒绝恢复。";
                            return false;
                        }
                        entryCount++;
                        string normEntry = entry.FullName.Replace('\\', '/');
                        long singleLimit = (normEntry.StartsWith(SkinFolder, StringComparison.OrdinalIgnoreCase) && normEntry.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) ? MaxSkinEntryBytes : MaxSingleEntryBytes;
                        string outPath = Path.GetFullPath(Path.Combine(stageDir, normEntry.Replace('/', Path.DirectorySeparatorChar)));
                        if (!outPath.StartsWith(stageRoot, StringComparison.OrdinalIgnoreCase)) {
                            error = "备份包路径越界，已拒绝恢复。";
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
                                if (written > singleLimit || totalBytes > MaxTotalUncompressedBytes) {
                                    error = "备份包解压体积超过安全上限，已拒绝恢复。";
                                    return false;
                                }
                                os.Write(buf, 0, read);
                            }
                        }
                        if (String.Equals(normEntry, "audio-settings.json", StringComparison.OrdinalIgnoreCase)) hasSettings = true;
                    }
                }

                if (!hasSettings) {
                    error = "备份包缺少 audio-settings.json，无法恢复。";
                    return false;
                }

                // Remap portable image paths before invoking DeviceSettings.LoadBindings/Validate
                string stagedSettingsPath = Path.Combine(stageDir, "audio-settings.json");
                string settingsText = File.ReadAllText(stagedSettingsPath, Encoding.UTF8);
                if (settingsText.IndexOf("@managed-card", StringComparison.Ordinal) >= 0 || settingsText.IndexOf("@managed-icon", StringComparison.Ordinal) >= 0) {
                    // Use temporary tolerant deserialization via DataContractJsonSerializer
                    AudioBindings rawLoaded;
                    using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(settingsText))) {
                        rawLoaded = new DataContractJsonSerializer(typeof(AudioBindings)).ReadObject(ms) as AudioBindings;
                    }
                    if (rawLoaded == null) {
                        error = "备份包中的配置文件损坏。";
                        return false;
                    }
                    string targetCardDir = CustomDeviceCardImageStore.ManagedCardImagesDirectory;
                    if (!String.IsNullOrEmpty(targetCardDir) && rawLoaded.DeviceCustomCardImages != null) {
                        Directory.CreateDirectory(targetCardDir);
                        var mapped = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var kv in rawLoaded.DeviceCustomCardImages) {
                            if (String.IsNullOrWhiteSpace(kv.Key) || String.IsNullOrWhiteSpace(kv.Value)) continue;
                            if (kv.Value.StartsWith(CardPrefix, StringComparison.OrdinalIgnoreCase)) {
                                string fName = Path.GetFileName(kv.Value.Substring(CardPrefix.Length));
                                string src = Path.Combine(stageDir, CardFolder.TrimEnd('/'), fName);
                                if (IsSafeArchiveEntryName(CardFolder + fName) && File.Exists(src) && CustomDeviceCardImageStore.IsSupportedImportExtension(fName)) {
                                    string dst = Path.Combine(targetCardDir, fName);
                                    File.Copy(src, dst, true);
                                    mapped[kv.Key] = dst;
                                    summary.CardImageCount++;
                                }
                            } else if (File.Exists(kv.Value)) {
                                mapped[kv.Key] = kv.Value;
                            }
                        }
                        rawLoaded.DeviceCustomCardImages = mapped;
                    }
                    string targetIconDir = Path.Combine(DeviceSettings.DataDirectory, "custom-device-icons");
                    if (rawLoaded.DeviceCustomIcons != null) {
                        Directory.CreateDirectory(targetIconDir);
                        var mappedIcons = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var kv in rawLoaded.DeviceCustomIcons) {
                            if (String.IsNullOrWhiteSpace(kv.Key) || String.IsNullOrWhiteSpace(kv.Value)) continue;
                            if (kv.Value.StartsWith(IconPrefix, StringComparison.OrdinalIgnoreCase)) {
                                string fName = Path.GetFileName(kv.Value.Substring(IconPrefix.Length));
                                string src = Path.Combine(stageDir, IconFolder.TrimEnd('/'), fName);
                                if (IsSafeArchiveEntryName(IconFolder + fName) && File.Exists(src)) {
                                    string dst = Path.Combine(targetIconDir, fName);
                                    File.Copy(src, dst, true);
                                    mappedIcons[kv.Key] = dst;
                                    summary.IconCount++;
                                }
                            } else if (File.Exists(kv.Value)) {
                                mappedIcons[kv.Key] = kv.Value;
                            }
                        }
                        rawLoaded.DeviceCustomIcons = mappedIcons;
                    }
                    using (var ms = new MemoryStream()) {
                        new DataContractJsonSerializer(typeof(AudioBindings)).WriteObject(ms, rawLoaded);
                        File.WriteAllBytes(stagedSettingsPath, ms.ToArray());
                    }
                }

                // Strictly validate restored config via standard DeviceSettings loader
                restoredBindings = DeviceSettings.LoadBindings(stagedSettingsPath);
                summary.ShowcaseCount = restoredBindings.ShowcaseDevices != null ? restoredBindings.ShowcaseDevices.Count : 0;

                // Restore custom JSON skins and accompanying relative PNG assets safely
                string stagedSkinsDir = Path.Combine(stageDir, SkinFolder.TrimEnd('/'));
                if (Directory.Exists(stagedSkinsDir)) {
                    string targetSkinsDir = SkinPluginLauncher.UserSkinsDirectory;
                    if (!String.IsNullOrEmpty(targetSkinsDir) && !SkinPluginLauncher.HasReparsePointInPath(targetSkinsDir)) {
                        Directory.CreateDirectory(targetSkinsDir);
                        string targetSkinRoot = Path.GetFullPath(targetSkinsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        string srcSkinRoot = Path.GetFullPath(stagedSkinsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        string[] jsons = Directory.GetFiles(stagedSkinsDir, "*.json", SearchOption.TopDirectoryOnly);
                        for (int i = 0; i < jsons.Length; i++) {
                            string name = Path.GetFileName(jsons[i]);
                            if (!IsSafeArchiveEntryName(SkinFolder + name)) continue;
                            File.Copy(jsons[i], Path.Combine(targetSkinsDir, name), true);
                            summary.SkinCount++;
                        }
                        string[] pngs = Directory.GetFiles(stagedSkinsDir, "*.png", SearchOption.AllDirectories);
                        for (int i = 0; i < pngs.Length; i++) {
                            string full = Path.GetFullPath(pngs[i]);
                            if (!full.StartsWith(srcSkinRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            string rel = full.Substring(srcSkinRoot.Length).Replace('\\', '/');
                            if (!UserAssetPackArchive.IsSafeRelativePath(rel, UserAssetPackArchive.MaxRelativeDepth) || !UserAssetPackArchive.HasPngMagic(full)) continue;
                            string dst = Path.GetFullPath(Path.Combine(targetSkinsDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                            if (!dst.StartsWith(targetSkinRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            Directory.CreateDirectory(Path.GetDirectoryName(dst));
                            if (SkinPluginLauncher.HasReparsePointInPath(dst)) continue;
                            File.Copy(full, dst, true);
                        }
                    }
                }

                // Restore reserved custom themes directory safely
                string stagedThemesDir = Path.Combine(stageDir, ThemeFolder.TrimEnd('/'));
                if (Directory.Exists(stagedThemesDir)) {
                    string targetThemesDir = UserAssetPackArchive.CustomThemesDirectory;
                    if (!String.IsNullOrEmpty(targetThemesDir) && !SkinPluginLauncher.HasReparsePointInPath(targetThemesDir)) {
                        Directory.CreateDirectory(targetThemesDir);
                        string targetThemeRoot = Path.GetFullPath(targetThemesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        string srcThemeRoot = Path.GetFullPath(stagedThemesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        string[] files = Directory.GetFiles(stagedThemesDir, "*", SearchOption.AllDirectories);
                        for (int i = 0; i < files.Length; i++) {
                            string full = Path.GetFullPath(files[i]);
                            if (!full.StartsWith(srcThemeRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            string rel = full.Substring(srcThemeRoot.Length).Replace('\\', '/');
                            string ext = Path.GetExtension(rel).ToLowerInvariant();
                            if (!UserAssetPackArchive.IsSafeRelativePath(rel, UserAssetPackArchive.MaxRelativeDepth) || (ext != ".json" && ext != ".png" && ext != ".theme")) continue;
                            if (ext == ".png" && !UserAssetPackArchive.HasPngMagic(full)) continue;
                            string dst = Path.GetFullPath(Path.Combine(targetThemesDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                            if (!dst.StartsWith(targetThemeRoot, StringComparison.OrdinalIgnoreCase)) continue;
                            Directory.CreateDirectory(Path.GetDirectoryName(dst));
                            if (SkinPluginLauncher.HasReparsePointInPath(dst)) continue;
                            File.Copy(full, dst, true);
                        }
                    }
                }

                // Preserve previous config once before overwriting
                string currentPath = DeviceSettings.SettingsPath;
                if (File.Exists(currentPath)) {
                    string bakPath = Path.Combine(DeviceSettings.DataDirectory, "audio-settings.pre-restore.bak");
                    try { File.Copy(currentPath, bakPath, true); }
                    catch (Exception ex) { SafeDiagnostic.Transition("config_backup", "pre_bak_err:" + ex.GetType().Name); }
                }

                PreserveLocalCredentials(restoredBindings, DeviceSettings.Current);
                DeviceSettings.SaveConfiguration(restoredBindings);
                CustomDeviceCardImageStore.ClearCache();
                CustomDeviceIconStore.ClearCache();
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("config_backup", "import_err:" + ex.GetType().Name);
                error = "恢复备份失败：" + ex.Message;
                return false;
            } finally {
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); }
                catch (Exception ex) { SafeDiagnostic.Transition("config_backup", "cleanup_stage:" + ex.GetType().Name); }
            }
        }
    }
}
