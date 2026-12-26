using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using AtkBattery;

namespace AtkBatteryTray {
    // Bounded, lock-free-on-disk cache and preprocessor for per-device custom card display images
    // (.png / .jpg / .jpeg / .bmp). Completely independent from CustomDeviceIconStore (64x64 small icons).
    internal static class CustomDeviceCardImageStore {
        internal const int MaxFileBytes = 10 * 1024 * 1024;
        // Shown in every "get the official asset pack" menu; change only here when the library grows.
        internal const string OfficialCardImagePackCount = "480+";
        internal const string OfficialCardImagePackUrl = "https://pan.quark.cn/s/018a9a78cdc8";
        internal static readonly CloudMirrorLink[] OfficialCardImagePackMirrors = new[] {
            new CloudMirrorLink("quark", "夸克网盘", "https://pan.quark.cn/s/018a9a78cdc8"),
            new CloudMirrorLink("baidu", "百度网盘", "https://pan.baidu.com/s/1abpEt_Xmo9ompO5c0cfQpg?pwd=j358", "j358"),
            new CloudMirrorLink("uc", "UC 网盘", "https://drive.uc.cn/s/dfac4eaa66bb4?public=1"),
            new CloudMirrorLink("xunlei", "迅雷网盘", "https://pan.xunlei.com/s/VP9DghgphqGqpcv6IelIwHx9A1?pwd=8u8j", "8u8j"),
        };
        internal const int MaxDimensionPx = 4096;
        internal const long MaxInputPixels = 16L * 1024L * 1024L;
        internal const int MaxStoredLongEdgePx = 512;
        internal const int MaxCacheEntries = 24;
        internal const int MaxRenderCacheEntries = 24;
        static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(5);
        internal static TimeSpan StatRefreshTtl = TimeSpan.FromMilliseconds(1500);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, System.Text.StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);
        const uint FILE_NAME_NORMALIZED = 0x0;

        internal static Func<string, bool> CloudPlaceholderOverride;

        sealed class CacheEntry {
            internal string PathKey;
            internal long LastWriteTicks;
            internal long FileLength;
            internal Bitmap ScaledBitmap;
            internal bool HasTransparency;
            internal bool Failed;
            internal DateTime CheckedUtc;
            internal long LastUsedSeq;
        }

        sealed class RenderCacheEntry {
            internal string Key;
            internal string SourcePathKey;
            internal Bitmap Bitmap;
            internal long LastUsedSeq;
        }

        static readonly object Gate = new object();
        static readonly Dictionary<string, CacheEntry> Cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, RenderCacheEntry> RenderCache = new Dictionary<string, RenderCacheEntry>(StringComparer.OrdinalIgnoreCase);
        static long usageCounter;
        static long renderUsageCounter;
        static long cacheRevision;

        static CustomDeviceCardImageStore() {
            AppDomain.CurrentDomain.ProcessExit += delegate { ClearCache(); };
            AppDomain.CurrentDomain.DomainUnload += delegate { ClearCache(); };
        }

        internal static long CacheRevision {
            get { lock (Gate) { return cacheRevision; } }
        }

        internal static int ActiveCacheCount {
            get { lock (Gate) { return Cache.Count; } }
        }

        internal static int ActiveRenderCacheCount {
            get { lock (Gate) { return RenderCache.Count; } }
        }

        internal static uint GetProcessGdiHandleCount() {
            try { return GetGuiResources(GetCurrentProcess(), 0); }
            catch (Exception ex) { SafeDiagnostic.Transition("custom_card_image", "gdi_count_err:" + ex.GetType().Name); return 0; }
        }

        internal static bool IsSupportedImportExtension(string path) {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string ext;
            try { ext = Path.GetExtension(path.Trim()); }
            catch (ArgumentException) { return false; }
            return String.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
                || String.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
                || String.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase)
                || String.Equals(ext, ".bmp", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsWebpExtension(string path) {
            if (String.IsNullOrWhiteSpace(path)) return false;
            try { return String.Equals(Path.GetExtension(path.Trim()), ".webp", StringComparison.OrdinalIgnoreCase); }
            catch (ArgumentException) { return false; }
        }

        static bool IsAllowedLeafReparsePoint(string path, FileAttributes attrs, bool allowCloudFileReparse) {
            if ((attrs & FileAttributes.ReparsePoint) == 0) return true;
            if (!allowCloudFileReparse) return false;
            var fn = CloudPlaceholderOverride;
            return fn != null ? fn(path) : AdaptationEvidence.IsCloudPlaceholderReparsePoint(path);
        }

        internal static bool HasReparsePointComponent(string path, bool skipLeaf = false) {
            if (String.IsNullOrWhiteSpace(path)) return true;
            if (skipLeaf) return false;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception ex) { SafeDiagnostic.Transition("custom_card_image", "reparse_path_err:" + ex.GetType().Name); return true; }
            try {
                FileAttributes attrs = File.GetAttributes(full);
                return (attrs & FileAttributes.ReparsePoint) != 0 && !IsAllowedLeafReparsePoint(full, attrs, true);
            } catch (FileNotFoundException) {
                return false;
            } catch (DirectoryNotFoundException) {
                return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "reparse_attr_err:" + ex.GetType().Name);
                return true;
            }
        }

        internal static string NormalizeCardImagePath(string path, bool forImport = false) {
            if (String.IsNullOrWhiteSpace(path)) return null;
            string trimmed = path.Trim();
            if (trimmed.Length < 4 || trimmed.Length > 260) return null;
            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
            foreach (char c in trimmed) {
                if (Char.IsControl(c)) return null;
            }
            if (trimmed[0] == '\\' || trimmed[0] == '/') return null;
            if (!((trimmed[0] >= 'A' && trimmed[0] <= 'Z') || (trimmed[0] >= 'a' && trimmed[0] <= 'z'))
                || trimmed[1] != ':' || (trimmed[2] != '\\' && trimmed[2] != '/')) {
                return null;
            }
            if (forImport) {
                if (!IsSupportedImportExtension(trimmed)) return null;
            } else {
                try {
                    string ext = Path.GetExtension(trimmed);
                    if (!String.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
                        && !String.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
                        && !String.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase)
                        && !String.Equals(ext, ".bmp", StringComparison.OrdinalIgnoreCase)) {
                        return null;
                    }
                } catch (ArgumentException) {
                    return null;
                }
            }
            try {
                string full = Path.GetFullPath(trimmed);
                if (String.IsNullOrEmpty(full) || full.StartsWith(@"\\", StringComparison.Ordinal)) return null;
                return full;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "norm_err:" + ex.GetType().Name);
                return null;
            }
        }

        static bool IsLocalNonNetworkDrive(string normPath) {
            try {
                string root = Path.GetPathRoot(normPath);
                if (String.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                var di = new DriveInfo(root);
                return di.DriveType != DriveType.NoRootDirectory;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "drive_err:" + ex.GetType().Name);
                return false;
            }
        }

        static bool IsOpenedHandleLocalNonNetwork(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string expectedDrivePath) {
            if (handle == null || handle.IsInvalid) return false;
            try {
                var sb = new System.Text.StringBuilder(512);
                uint len = GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                if (len == 0) return IsLocalNonNetworkDrive(expectedDrivePath);
                if (len >= sb.Capacity) {
                    if (len > 4096) return false;
                    sb = new System.Text.StringBuilder((int)len + 1);
                    len = GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                    if (len == 0 || len >= sb.Capacity) return IsLocalNonNetworkDrive(expectedDrivePath);
                }
                string finalPath = sb.ToString(0, (int)len);
                if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
                if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) finalPath = finalPath.Substring(4);
                if (finalPath.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                return IsLocalNonNetworkDrive(finalPath);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "final_path_err:" + ex.GetType().Name);
                return true;
            }
        }

        internal static void ClearCache() {
            lock (Gate) {
                foreach (var entry in Cache.Values) {
                    if (entry != null && entry.ScaledBitmap != null) {
                        entry.ScaledBitmap.Dispose();
                        entry.ScaledBitmap = null;
                    }
                }
                Cache.Clear();
                ClearRenderCacheLocked(null);
                cacheRevision++;
            }
        }

        internal static void InvalidatePath(string path) {
            string norm = NormalizeCardImagePath(path);
            if (norm == null) return;
            lock (Gate) {
                CacheEntry existing;
                if (Cache.TryGetValue(norm, out existing)) {
                    if (existing != null && existing.ScaledBitmap != null) {
                        existing.ScaledBitmap.Dispose();
                        existing.ScaledBitmap = null;
                    }
                    Cache.Remove(norm);
                    cacheRevision++;
                }
                ClearRenderCacheLocked(norm);
            }
        }

        static void ClearRenderCacheLocked(string sourcePathKey) {
            if (RenderCache.Count == 0) return;
            if (sourcePathKey == null) {
                foreach (var rc in RenderCache.Values) {
                    if (rc != null && rc.Bitmap != null) {
                        rc.Bitmap.Dispose();
                        rc.Bitmap = null;
                    }
                }
                RenderCache.Clear();
                return;
            }
            List<string> removeKeys = null;
            foreach (var kv in RenderCache) {
                if (kv.Value != null && String.Equals(kv.Value.SourcePathKey, sourcePathKey, StringComparison.OrdinalIgnoreCase)) {
                    if (removeKeys == null) removeKeys = new List<string>();
                    removeKeys.Add(kv.Key);
                }
            }
            if (removeKeys == null) return;
            for (int i = 0; i < removeKeys.Count; i++) {
                string key = removeKeys[i];
                RenderCacheEntry rc;
                if (RenderCache.TryGetValue(key, out rc) && rc != null && rc.Bitmap != null) {
                    rc.Bitmap.Dispose();
                    rc.Bitmap = null;
                }
                RenderCache.Remove(key);
            }
        }

        internal static string ManagedCardImagesDirectory {
            get {
                try { return Path.Combine(DeviceSettings.DataDirectory, "custom-card-images"); }
                catch (Exception ex) { SafeDiagnostic.Transition("custom_card_image", "managed_dir_err:" + ex.GetType().Name); return null; }
            }
        }

        internal static bool IsManagedCardImagePath(string path) {
            string norm = NormalizeCardImagePath(path);
            string dir = ManagedCardImagesDirectory;
            if (String.IsNullOrEmpty(norm) || String.IsNullOrEmpty(dir)) return false;
            try {
                string fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return norm.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "managed_check_err:" + ex.GetType().Name);
                return false;
            }
        }

        static string ComputeSafeCardImageFileName(string deviceKey) {
            string normKey = AudioBindings.NormalizeDevicePreferenceKey(deviceKey) ?? "device";
            using (var sha = System.Security.Cryptography.SHA256.Create()) {
                byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(normKey));
                var sb = new System.Text.StringBuilder(20);
                for (int i = 0; i < 10; i++) sb.Append(hash[i].ToString("x2"));
                return "card-" + sb.ToString() + ".png";
            }
        }

        internal static string ResolveCardImagePath(AudioBindings pref, string deviceKey) {
            if (pref == null || String.IsNullOrWhiteSpace(deviceKey)) return null;
            string path = pref.CustomCardImageForDevice(deviceKey);
            if (String.IsNullOrEmpty(path)) {
                string partner = DeviceMergeHelper.PartnerId(pref, deviceKey);
                if (!String.IsNullOrEmpty(partner)) path = pref.CustomCardImageForDevice(partner);
            }
            return path;
        }

        internal static string ResolveCardImageFit(AudioBindings pref, string deviceKey) {
            if (pref == null || String.IsNullOrWhiteSpace(deviceKey)) return null;
            string fit = pref.CustomCardImageFitForDevice(deviceKey);
            if (String.IsNullOrEmpty(fit)) {
                string partner = DeviceMergeHelper.PartnerId(pref, deviceKey);
                if (!String.IsNullOrEmpty(partner)) fit = pref.CustomCardImageFitForDevice(partner);
            }
            return fit;
        }

        internal static bool HasCustomCardImage(string deviceKey) {
            if (String.IsNullOrWhiteSpace(deviceKey)) return false;
            try { return !String.IsNullOrEmpty(ResolveCardImagePath(DeviceSettings.Current, deviceKey)); }
            catch (Exception ex) { SafeDiagnostic.Transition("custom_card_image", "has_err:" + ex.GetType().Name); return false; }
        }

        internal static bool TryPreparePreview(string sourcePath, out Bitmap previewBitmap, out bool hasTransparency, out string error) {
            previewBitmap = null;
            hasTransparency = false;
            if (IsWebpExtension(sourcePath)) {
                error = Localization.T("card_img.err.webp", "暂不支持 WebP 格式，请转为 PNG 或 JPG 图片后再试");
                return false;
            }
            string norm = NormalizeCardImagePath(sourcePath, true);
            if (norm == null) {
                error = Localization.T("card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件");
                return false;
            }
            return TryDecodeAndNormalizeBitmap(norm, true, out previewBitmap, out hasTransparency, out error, true);
        }

        internal static bool TryLoadManagedForPreview(string managedPath, out Bitmap previewBitmap, out bool hasTransparency, out string error) {
            previewBitmap = null;
            hasTransparency = false;
            string norm = NormalizeCardImagePath(managedPath);
            if (norm == null) {
                error = Localization.T("card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件");
                return false;
            }
            return TryDecodeAndNormalizeBitmap(norm, false, out previewBitmap, out hasTransparency, out error, true);
        }

        internal static bool ImportPreparedBitmapForDevice(string deviceKey, Bitmap preparedBitmap, out string managedPath, out string error) {
            managedPath = null;
            error = null;
            if (preparedBitmap == null || preparedBitmap.Width <= 0 || preparedBitmap.Height <= 0) {
                error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                return false;
            }
            string dir = ManagedCardImagesDirectory;
            if (String.IsNullOrEmpty(dir)) {
                error = Localization.T("card_img.err.read", "无法读取所选设备图片");
                return false;
            }
            try {
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, ComputeSafeCardImageFileName(deviceKey));
                if (HasReparsePointComponent(target)) {
                    error = Localization.T("card_img.err.read", "无法读取所选设备图片");
                    return false;
                }
                string temp = Path.Combine(dir, ".card-" + Guid.NewGuid().ToString("N") + ".tmp");
                try {
                    preparedBitmap.Save(temp, ImageFormat.Png);
                    if (HasReparsePointComponent(target)) {
                        error = Localization.T("card_img.err.read", "无法读取所选设备图片");
                        return false;
                    }
                    AtomicText.ReplaceFile(temp, target);
                } finally {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception ex) { SafeDiagnostic.Transition("custom_card_image", "import_tmp_clean_err:" + ex.GetType().Name); }
                }
                managedPath = NormalizeCardImagePath(target);
                InvalidatePath(managedPath);
                return managedPath != null;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "import_err:" + ex.GetType().Name);
                error = Localization.T("card_img.err.read", "无法读取所选设备图片");
                return false;
            }
        }

        internal static bool ImportCardImageForDevice(string deviceKey, string sourcePath, out string managedPath, out bool hasTransparency, out string error) {
            managedPath = null;
            hasTransparency = false;
            Bitmap prepared = null;
            try {
                if (!TryPreparePreview(sourcePath, out prepared, out hasTransparency, out error) || prepared == null) return false;
                return ImportPreparedBitmapForDevice(deviceKey, prepared, out managedPath, out error);
            } finally {
                if (prepared != null) prepared.Dispose();
            }
        }

        internal static void DeleteManagedCardImageIfUnreferenced(string imagePath, AudioBindings currentBindings) {
            if (!IsManagedCardImagePath(imagePath)) return;
            string norm = NormalizeCardImagePath(imagePath);
            if (norm == null) return;
            if (currentBindings != null && currentBindings.DeviceCustomCardImages != null) {
                foreach (var kv in currentBindings.DeviceCustomCardImages) {
                    string other = NormalizeCardImagePath(kv.Value);
                    if (other != null && String.Equals(other, norm, StringComparison.OrdinalIgnoreCase)) return;
                }
            }
            InvalidatePath(norm);
            try {
                if (HasReparsePointComponent(norm)) return;
                if (File.Exists(norm) && (File.GetAttributes(norm) & FileAttributes.Directory) == 0) File.Delete(norm);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "managed_delete_err:" + ex.GetType().Name);
            }
        }

        internal static bool TryDrawCompactThumbnail(Graphics g, string deviceKey, RectangleF rect, bool dimmed = false, bool circularClip = false) {
            if (g == null || String.IsNullOrWhiteSpace(deviceKey) || rect.Width <= 2f || rect.Height <= 2f) return false;
            AudioBindings pref;
            try { pref = DeviceSettings.Current; }
            catch (Exception ex) { SafeDiagnostic.Transition("custom_card_image", "thumb_pref_err:" + ex.GetType().Name); return false; }
            string imagePath = ResolveCardImagePath(pref, deviceKey);
            if (String.IsNullOrEmpty(imagePath)) return false;
            string norm = NormalizeCardImagePath(imagePath);
            if (norm == null) return false;
            lock (Gate) {
                bool hasTransparency;
                Bitmap bmp = GetOrLoadLocked(norm, out hasTransparency);
                if (bmp == null) return false;
                CacheEntry entry;
                string renderKeyPrefix = null;
                if (Cache.TryGetValue(norm, out entry) && entry != null) {
                    renderKeyPrefix = norm + "|" + entry.LastWriteTicks + "|" + entry.FileLength;
                }
                var prevInterp = g.InterpolationMode;
                var prevPixel = g.PixelOffsetMode;
                var prevSmooth = g.SmoothingMode;
                var saved = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    if (!hasTransparency) {
                        if (circularClip) {
                            using (var clipPath = new GraphicsPath()) {
                                clipPath.AddEllipse(rect);
                                g.SetClip(clipPath, CombineMode.Intersect);
                                float scale = Math.Max(rect.Width / Math.Max(1f, bmp.Width), rect.Height / Math.Max(1f, bmp.Height));
                                float dw = bmp.Width * scale, dh = bmp.Height * scale;
                                DrawBitmapWithOptionalDim(g, bmp, new RectangleF(rect.X + (rect.Width - dw) / 2f, rect.Y + (rect.Height - dh) / 2f, dw, dh), dimmed, renderKeyPrefix, norm);
                            }
                            g.Restore(saved);
                            saved = g.Save();
                            using (var rimPen = new Pen(Color.FromArgb(30, 128, 128, 128), 1.0f)) {
                                g.DrawEllipse(rimPen, rect);
                            }
                        } else {
                            float r = Math.Min(6f, Math.Min(rect.Width, rect.Height) * 0.22f);
                            using (var clipPath = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, r)) {
                                g.SetClip(clipPath, CombineMode.Intersect);
                                float scale = Math.Max(rect.Width / Math.Max(1f, bmp.Width), rect.Height / Math.Max(1f, bmp.Height));
                                float dw = bmp.Width * scale, dh = bmp.Height * scale;
                                DrawBitmapWithOptionalDim(g, bmp, new RectangleF(rect.X + (rect.Width - dw) / 2f, rect.Y + (rect.Height - dh) / 2f, dw, dh), dimmed, renderKeyPrefix, norm);
                            }
                            g.Restore(saved);
                            saved = g.Save();
                            using (var rimPath = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, r))
                            using (var rimPen = new Pen(Color.FromArgb(30, 128, 128, 128), 1.0f)) {
                                g.DrawPath(rimPen, rimPath);
                            }
                        }
                    } else {
                        float pad = rect.Width <= 20f ? 0f : 1f;
                        float aw = Math.Max(2f, rect.Width - pad * 2f);
                        float ah = Math.Max(2f, rect.Height - pad * 2f);
                        float scale = Math.Min(aw / Math.Max(1f, bmp.Width), ah / Math.Max(1f, bmp.Height));
                        float dw = Math.Max(2f, bmp.Width * scale);
                        float dh = Math.Max(2f, bmp.Height * scale);
                        DrawBitmapWithOptionalDim(g, bmp, new RectangleF(rect.X + (rect.Width - dw) / 2f, rect.Y + (rect.Height - dh) / 2f, dw, dh), dimmed, renderKeyPrefix, norm);
                    }
                    return true;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("custom_card_image", "thumb_draw_err:" + ex.GetType().Name);
                    return false;
                } finally {
                    g.Restore(saved);
                    g.InterpolationMode = prevInterp;
                    g.PixelOffsetMode = prevPixel;
                    g.SmoothingMode = prevSmooth;
                }
            }
        }

        internal static bool TryDrawImageFileForPoster(Graphics g, string imagePath, RectangleF stageRect, string fitMode, float cornerRadius) {
            if (g == null || String.IsNullOrWhiteSpace(imagePath) || stageRect.Width <= 4f || stageRect.Height <= 4f) return false;
            string norm = NormalizeCardImagePath(imagePath);
            if (norm == null) return false;
            lock (Gate) {
                bool hasTransparency;
                Bitmap bmp = GetOrLoadLocked(norm, out hasTransparency);
                if (bmp == null) return false;
                string normFit = AudioBindings.NormalizeCardImageFit(fitMode);
                bool useCover = String.Equals(normFit, "cover", StringComparison.OrdinalIgnoreCase)
                    || (normFit == null && !hasTransparency);
                var saved = g.Save();
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    if (useCover) {
                        using (var clipPath = VisualDesign.RoundRect(stageRect.X, stageRect.Y, stageRect.Width, stageRect.Height, cornerRadius)) {
                            g.SetClip(clipPath, CombineMode.Intersect);
                            float scale = Math.Max(stageRect.Width / Math.Max(1f, bmp.Width), stageRect.Height / Math.Max(1f, bmp.Height));
                            float dw = bmp.Width * scale, dh = bmp.Height * scale;
                            g.DrawImage(bmp, new RectangleF(stageRect.X + (stageRect.Width - dw) / 2f, stageRect.Y + (stageRect.Height - dh) / 2f, dw, dh));
                        }
                    } else {
                        float pad = hasTransparency ? 6f : 2f;
                        float aw = Math.Max(4f, stageRect.Width - pad * 2f);
                        float ah = Math.Max(4f, stageRect.Height - pad * 2f);
                        float scale = Math.Min(aw / Math.Max(1f, bmp.Width), ah / Math.Max(1f, bmp.Height));
                        float dw = Math.Max(4f, bmp.Width * scale);
                        float dh = Math.Max(4f, bmp.Height * scale);
                        g.DrawImage(bmp, new RectangleF(stageRect.X + (stageRect.Width - dw) / 2f, stageRect.Y + (stageRect.Height - dh) / 2f, dw, dh));
                    }
                    return true;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("custom_card_image", "poster_draw_err:" + ex.GetType().Name);
                    return false;
                } finally {
                    g.Restore(saved);
                }
            }
        }

        internal static bool TryDrawCardImage(Graphics g, string deviceKey, RectangleF stageRect, float cornerRadius, string fitOverride, bool dark, ThemePalette palette, bool isCharging, bool dimmed = false, float hoverParallax = 0f) {
            if (g == null || String.IsNullOrWhiteSpace(deviceKey) || stageRect.Width <= 2f || stageRect.Height <= 2f) return false;
            AudioBindings pref;
            try { pref = DeviceSettings.Current; }
            catch (Exception ex) { SafeDiagnostic.Transition("custom_card_image", "pref_err:" + ex.GetType().Name); return false; }
            string imagePath = ResolveCardImagePath(pref, deviceKey);
            if (String.IsNullOrEmpty(imagePath)) return false;
            string effectiveFit = !String.IsNullOrEmpty(fitOverride) ? fitOverride : ResolveCardImageFit(pref, deviceKey);
            string norm = NormalizeCardImagePath(imagePath);
            if (norm == null) return false;
            lock (Gate) {
                bool hasTransparency;
                Bitmap bmp = GetOrLoadLocked(norm, out hasTransparency);
                if (bmp == null) return false;
                CacheEntry entry;
                string renderKeyPrefix = null;
                if (Cache.TryGetValue(norm, out entry) && entry != null) {
                    renderKeyPrefix = norm + "|" + entry.LastWriteTicks + "|" + entry.FileLength;
                }
                return TryDrawBitmapInStageLocked(g, bmp, hasTransparency, stageRect, cornerRadius, effectiveFit, dark, palette, isCharging, dimmed, renderKeyPrefix, norm, hoverParallax);
            }
        }

        internal static bool TryDrawBitmapInStage(Graphics g, Bitmap bmp, bool hasTransparency, RectangleF stageRect, float cornerRadius, string fitMode, bool dark, ThemePalette palette, bool isCharging, bool dimmed = false, float hoverParallax = 0f) {
            return TryDrawBitmapInStageLocked(g, bmp, hasTransparency, stageRect, cornerRadius, fitMode, dark, palette, isCharging, dimmed, null, null, hoverParallax);
        }

        static bool TryDrawBitmapInStageLocked(Graphics g, Bitmap bmp, bool hasTransparency, RectangleF stageRect, float cornerRadius, string fitMode, bool dark, ThemePalette palette, bool isCharging, bool dimmed, string renderKeyPrefix, string sourcePathKey, float hoverParallax) {
            if (g == null || bmp == null || stageRect.Width <= 2f || stageRect.Height <= 2f) return false;
            if (palette == null) palette = ThemePalette.For("ocean", dark);
            string normFit = AudioBindings.NormalizeCardImageFit(fitMode);
            bool useCover = String.Equals(normFit, "cover", StringComparison.OrdinalIgnoreCase)
                || (normFit == null && !hasTransparency);
            float parallax = (!PopupPages.Reduced && hoverParallax > 0.005f) ? Math.Min(1f, hoverParallax) : 0f;
            float imgLiftY = parallax > 0f ? (-1.5f * parallax) : 0f;

            var prevInterp = g.InterpolationMode;
            var prevPixel = g.PixelOffsetMode;
            var prevSmooth = g.SmoothingMode;
            var saved = g.Save();
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                if (useCover) {
                    using (var clipPath = VisualDesign.RoundRect(stageRect.X, stageRect.Y, stageRect.Width, stageRect.Height, cornerRadius)) {
                        g.SetClip(clipPath, CombineMode.Intersect);
                        float scale = Math.Max(stageRect.Width / Math.Max(1f, bmp.Width), stageRect.Height / Math.Max(1f, bmp.Height));
                        float drawW = bmp.Width * scale;
                        float drawH = bmp.Height * scale;
                        float dx = stageRect.X + (stageRect.Width - drawW) / 2f;
                        float dy = stageRect.Y + (stageRect.Height - drawH) / 2f + imgLiftY;
                        DrawBitmapWithOptionalDim(g, bmp, new RectangleF(dx, dy, drawW, drawH), dimmed, renderKeyPrefix, sourcePathKey);
                        g.Restore(saved);
                        saved = g.Save();
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        if (!VisualDesign.HighContrast) {
                            Color rim = isCharging
                                ? Color.FromArgb(dark ? 88 : 96, ThemePalette.LevelColor(100, dark))
                                : Color.FromArgb(dark ? 52 : 42, palette.Border);
                            using (var pen = new Pen(rim, 1f)) g.DrawPath(pen, clipPath);
                        } else {
                            using (var pen = new Pen(palette.Foreground, 1f)) g.DrawPath(pen, clipPath);
                        }
                    }
                } else {
                    float pad = hasTransparency ? 5f : 2f;
                    float availW = Math.Max(4f, stageRect.Width - pad * 2f);
                    float availH = Math.Max(4f, stageRect.Height - pad * 2f - (hasTransparency ? 4f : 0f));
                    float scale = Math.Min(availW / Math.Max(1f, bmp.Width), availH / Math.Max(1f, bmp.Height));
                    float drawW = Math.Max(2f, bmp.Width * scale);
                    float drawH = Math.Max(2f, bmp.Height * scale);
                    float dx = stageRect.X + (stageRect.Width - drawW) / 2f;
                    float dy = stageRect.Y + (stageRect.Height - drawH) / 2f - (hasTransparency ? 2f : 0f) + imgLiftY;
                    var dest = new RectangleF(dx, dy, drawW, drawH);

                    if (hasTransparency && !VisualDesign.HighContrast) {
                        DrawStageSpotlight(g, stageRect, cornerRadius, dark, isCharging, parallax);
                    } else if (!hasTransparency) {
                        float subRadius = Math.Min(cornerRadius, Math.Min(drawW, drawH) * 0.25f);
                        using (var clipPath = VisualDesign.RoundRect(dest.X, dest.Y, dest.Width, dest.Height, subRadius)) {
                            g.SetClip(clipPath, CombineMode.Intersect);
                            DrawBitmapWithOptionalDim(g, bmp, dest, dimmed, renderKeyPrefix, sourcePathKey);
                            g.Restore(saved);
                            saved = g.Save();
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            Color rim = Color.FromArgb(dark ? 54 : 42, palette.Border);
                            using (var pen = new Pen(rim, 1f)) g.DrawPath(pen, clipPath);
                            return true;
                        }
                    }
                    DrawBitmapWithOptionalDim(g, bmp, dest, dimmed, renderKeyPrefix, sourcePathKey);
                }
                return true;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "draw_err:" + ex.GetType().Name);
                return false;
            } finally {
                g.Restore(saved);
                g.InterpolationMode = prevInterp;
                g.PixelOffsetMode = prevPixel;
                g.SmoothingMode = prevSmooth;
            }
        }

        // Light mode: crisp cool-white micro-gradient stage + 12-14px soft oval contact shadow (zero muddy gray fog).
        // Dark mode: dual-layer radial spotlight (outer ambient wash + inner specular core) + subtle grounding shadow.
        static void DrawStageSpotlight(Graphics g, RectangleF stageRect, float cornerRadius, bool dark, bool isCharging, float parallax) {
            Color chargeCol = ThemePalette.LevelColor(100, dark);
            float shadowShiftY = parallax > 0f ? (0.8f * parallax) : 0f;
            var saved = g.Save();
            try {
                using (var stageClip = VisualDesign.RoundRect(stageRect.X, stageRect.Y, stageRect.Width, stageRect.Height, Math.Max(4f, cornerRadius))) {
                    g.SetClip(stageClip, CombineMode.Intersect);
                    if (!dark) {
                        Color topCol = isCharging
                            ? Color.FromArgb(245, 252, 248)
                            : Color.FromArgb(248, 250, 253);
                        Color botCol = isCharging
                            ? Color.FromArgb(232, 246, 239)
                            : Color.FromArgb(237, 241, 248);
                        using (var stageBrush = new LinearGradientBrush(stageRect, topCol, botCol, LinearGradientMode.Vertical)) {
                            g.FillPath(stageBrush, stageClip);
                        }
                        using (var topGlint = new Pen(Color.FromArgb(210, Color.White), 1f)) {
                            g.DrawLine(topGlint, stageRect.X + 8f, stageRect.Y + 0.8f, stageRect.Right - 8f, stageRect.Y + 0.8f);
                        }
                        // Crisp 12-14px oval contact shadow directly beneath the product silhouette
                        float shadowW = Math.Max(40f, Math.Min(stageRect.Width * 0.64f, 118f)) * (1f - 0.05f * parallax);
                        float shadowH = 13f;
                        var contactRect = new RectangleF(
                            stageRect.X + (stageRect.Width - shadowW) / 2f,
                            stageRect.Bottom - shadowH - 5f + shadowShiftY,
                            shadowW,
                            shadowH);
                        using (var cp = new GraphicsPath()) {
                            cp.AddEllipse(contactRect);
                            using (var cpgb = new PathGradientBrush(cp)) {
                                int centerAlpha = Math.Max(14, (int)Math.Round(28f - 6f * parallax));
                                cpgb.CenterColor = Color.FromArgb(centerAlpha, 18, 28, 44);
                                cpgb.SurroundColors = new Color[] { Color.Transparent };
                                g.FillPath(cpgb, cp);
                            }
                        }
                    } else {
                        // Layer 1: Wide outer radial ambient wash
                        float outerW = Math.Min(stageRect.Width * 0.92f, 174f);
                        float outerH = Math.Min(stageRect.Height * 0.88f, 86f);
                        var outerRect = new RectangleF(
                            stageRect.X + (stageRect.Width - outerW) / 2f,
                            stageRect.Y + (stageRect.Height - outerH) * 0.50f + shadowShiftY * 0.4f,
                            outerW,
                            outerH);
                        Color outerGlow = isCharging
                            ? Color.FromArgb(46, chargeCol)
                            : Color.FromArgb(24, 175, 206, 255);
                        using (var gp1 = new GraphicsPath()) {
                            gp1.AddEllipse(outerRect);
                            using (var pgb1 = new PathGradientBrush(gp1)) {
                                pgb1.CenterColor = outerGlow;
                                pgb1.SurroundColors = new Color[] { Color.Transparent };
                                g.FillPath(pgb1, gp1);
                            }
                        }
                        // Layer 2: Focused inner radial key spotlight
                        float innerW = Math.Min(stageRect.Width * 0.56f, 108f);
                        float innerH = Math.Min(stageRect.Height * 0.56f, 54f);
                        var innerRect = new RectangleF(
                            stageRect.X + (stageRect.Width - innerW) / 2f,
                            stageRect.Y + (stageRect.Height - innerH) * 0.44f - shadowShiftY * 0.3f,
                            innerW,
                            innerH);
                        Color innerGlow = isCharging
                            ? Color.FromArgb(54, chargeCol)
                            : Color.FromArgb(34, Color.White);
                        using (var gp2 = new GraphicsPath()) {
                            gp2.AddEllipse(innerRect);
                            using (var pgb2 = new PathGradientBrush(gp2)) {
                                pgb2.CenterColor = innerGlow;
                                pgb2.SurroundColors = new Color[] { Color.Transparent };
                                g.FillPath(pgb2, gp2);
                            }
                        }
                        // Subtle dark contact shadow for spatial grounding
                        float shadowW = Math.Max(36f, Math.Min(stageRect.Width * 0.58f, 106f));
                        var contactRect = new RectangleF(
                            stageRect.X + (stageRect.Width - shadowW) / 2f,
                            stageRect.Bottom - 16f + shadowShiftY,
                            shadowW,
                            12f);
                        using (var cp = new GraphicsPath()) {
                            cp.AddEllipse(contactRect);
                            using (var cpgb = new PathGradientBrush(cp)) {
                                cpgb.CenterColor = Color.FromArgb(52, Color.Black);
                                cpgb.SurroundColors = new Color[] { Color.Transparent };
                                g.FillPath(cpgb, cp);
                            }
                        }
                    }
                }
            } finally {
                g.Restore(saved);
            }
        }

        static Bitmap GetOrCreatePrescaledLocked(Bitmap src, string renderKeyPrefix, string sourcePathKey, int devW, int devH, bool dimmed) {
            if (String.IsNullOrEmpty(renderKeyPrefix) || devW <= 0 || devH <= 0 || devW > 1024 || devH > 1024) {
                return null;
            }
            string key = renderKeyPrefix + "|" + devW + "x" + devH + "|" + (dimmed ? "1" : "0");
            RenderCacheEntry existing;
            if (RenderCache.TryGetValue(key, out existing) && existing != null && existing.Bitmap != null) {
                existing.LastUsedSeq = ++renderUsageCounter;
                return existing.Bitmap;
            }

            Bitmap scaled = null;
            try {
                scaled = new Bitmap(devW, devH, PixelFormat.Format32bppPArgb);
                scaled.SetResolution(96f, 96f);
                using (var sg = Graphics.FromImage(scaled)) {
                    sg.Clear(Color.Transparent);
                    sg.CompositingQuality = CompositingQuality.HighQuality;
                    sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    sg.SmoothingMode = SmoothingMode.HighQuality;
                    sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    if (dimmed) {
                        using (var attrs = new ImageAttributes()) {
                            var cm = new ColorMatrix();
                            cm.Matrix33 = 0.55f;
                            attrs.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                            PointF[] destPoints = new PointF[] {
                                new PointF(0f, 0f),
                                new PointF(devW, 0f),
                                new PointF(0f, devH)
                            };
                            sg.DrawImage(src, destPoints, new RectangleF(0f, 0f, src.Width, src.Height), GraphicsUnit.Pixel, attrs);
                        }
                    } else {
                        sg.DrawImage(src, new RectangleF(0f, 0f, devW, devH), new RectangleF(0f, 0f, src.Width, src.Height), GraphicsUnit.Pixel);
                    }
                }
            } catch (Exception ex) {
                if (scaled != null) scaled.Dispose();
                SafeDiagnostic.Transition("custom_card_image", "prescale_err:" + ex.GetType().Name);
                return null;
            }

            RenderCacheEntry old;
            if (RenderCache.TryGetValue(key, out old) && old != null && old.Bitmap != null) {
                old.Bitmap.Dispose();
                old.Bitmap = null;
            }
            RenderCache[key] = new RenderCacheEntry {
                Key = key,
                SourcePathKey = sourcePathKey,
                Bitmap = scaled,
                LastUsedSeq = ++renderUsageCounter
            };
            while (RenderCache.Count > MaxRenderCacheEntries) {
                string victimKey = null;
                long oldest = long.MaxValue;
                foreach (var kv in RenderCache) {
                    if (String.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
                    long seq = kv.Value == null ? 0 : kv.Value.LastUsedSeq;
                    if (seq < oldest) {
                        oldest = seq;
                        victimKey = kv.Key;
                    }
                }
                if (victimKey == null) break;
                RenderCacheEntry victim = RenderCache[victimKey];
                if (victim != null && victim.Bitmap != null) {
                    victim.Bitmap.Dispose();
                    victim.Bitmap = null;
                }
                RenderCache.Remove(victimKey);
            }
            return scaled;
        }

        static void DrawBitmapWithOptionalDim(Graphics g, Bitmap bmp, RectangleF dest, bool dimmed, string renderKeyPrefix, string sourcePathKey) {
            if (!String.IsNullOrEmpty(renderKeyPrefix)) {
                try {
                    using (var mat = g.Transform) {
                        float[] el = mat.Elements;
                        if (Math.Abs(el[1]) < 0.001f && Math.Abs(el[2]) < 0.001f && el[0] > 0.1f && el[3] > 0.1f) {
                            int devW = Math.Max(1, (int)Math.Round(dest.Width * el[0]));
                            int devH = Math.Max(1, (int)Math.Round(dest.Height * el[3]));
                            if (devW <= 1024 && devH <= 1024) {
                                Bitmap prescaled = GetOrCreatePrescaledLocked(bmp, renderKeyPrefix, sourcePathKey, devW, devH, dimmed);
                                if (prescaled != null) {
                                    var prevComp = g.CompositingQuality;
                                    var prevInterp = g.InterpolationMode;
                                    var prevPixel = g.PixelOffsetMode;
                                    try {
                                        g.CompositingQuality = CompositingQuality.HighSpeed;
                                        g.InterpolationMode = InterpolationMode.Bilinear;
                                        g.PixelOffsetMode = PixelOffsetMode.Default;
                                        g.DrawImage(prescaled, dest);
                                        return;
                                    } finally {
                                        g.CompositingQuality = prevComp;
                                        g.InterpolationMode = prevInterp;
                                        g.PixelOffsetMode = prevPixel;
                                    }
                                }
                            }
                        }
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("custom_card_image", "prescale_draw_err:" + ex.GetType().Name);
                }
            }

            if (dimmed) {
                using (var attrs = new ImageAttributes()) {
                    var cm = new ColorMatrix();
                    cm.Matrix33 = 0.55f;
                    attrs.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    PointF[] destPoints = new PointF[] {
                        new PointF(dest.Left, dest.Top),
                        new PointF(dest.Right, dest.Top),
                        new PointF(dest.Left, dest.Bottom)
                    };
                    g.DrawImage(bmp, destPoints, new RectangleF(0f, 0f, bmp.Width, bmp.Height), GraphicsUnit.Pixel, attrs);
                }
            } else {
                g.DrawImage(bmp, dest);
            }
        }

        static bool WithinTtl(DateTime now, DateTime checkedUtc, TimeSpan ttl) {
            return now >= checkedUtc && (now - checkedUtc) < ttl;
        }

        static Bitmap GetOrLoadLocked(string normPath, out bool hasTransparency) {
            hasTransparency = false;
            DateTime now = DateTime.UtcNow;
            CacheEntry existing;
            if (Cache.TryGetValue(normPath, out existing) && existing != null) {
                existing.LastUsedSeq = ++usageCounter;
                if (!existing.Failed && existing.ScaledBitmap != null && WithinTtl(now, existing.CheckedUtc, StatRefreshTtl)) {
                    hasTransparency = existing.HasTransparency;
                    return existing.ScaledBitmap;
                }
                if (existing.Failed && WithinTtl(now, existing.CheckedUtc, NegativeCacheTtl)) {
                    return null;
                }
            }

            if (!IsLocalNonNetworkDrive(normPath)) {
                PutEntryLocked(new CacheEntry {
                    PathKey = normPath,
                    LastWriteTicks = 0,
                    FileLength = -1,
                    ScaledBitmap = null,
                    HasTransparency = false,
                    Failed = true,
                    CheckedUtc = now,
                    LastUsedSeq = ++usageCounter
                });
                return null;
            }

            long ticks = 0;
            long length = -1;
            bool exists = false;
            try {
                if (!HasReparsePointComponent(normPath)) {
                    var fi = new FileInfo(normPath);
                    if (fi.Exists && IsAllowedLeafReparsePoint(normPath, fi.Attributes, true)) {
                        exists = true;
                        ticks = fi.LastWriteTimeUtc.Ticks;
                        length = fi.Length;
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "stat_err:" + ex.GetType().Name);
                exists = false;
            }

            if (existing != null) {
                if (!exists) {
                    if (existing.ScaledBitmap != null) {
                        existing.ScaledBitmap.Dispose();
                        existing.ScaledBitmap = null;
                        cacheRevision++;
                    }
                    existing.Failed = true;
                    existing.LastWriteTicks = 0;
                    existing.FileLength = -1;
                    existing.CheckedUtc = now;
                    return null;
                }
                if (!existing.Failed && existing.ScaledBitmap != null && existing.LastWriteTicks == ticks && existing.FileLength == length) {
                    existing.CheckedUtc = now;
                    hasTransparency = existing.HasTransparency;
                    return existing.ScaledBitmap;
                }
                if (existing.Failed && existing.LastWriteTicks == ticks && existing.FileLength == length && WithinTtl(now, existing.CheckedUtc, NegativeCacheTtl)) {
                    return null;
                }
                if (existing.ScaledBitmap != null) {
                    existing.ScaledBitmap.Dispose();
                    existing.ScaledBitmap = null;
                }
            }

            if (!exists) {
                PutEntryLocked(new CacheEntry {
                    PathKey = normPath,
                    LastWriteTicks = 0,
                    FileLength = -1,
                    ScaledBitmap = null,
                    HasTransparency = false,
                    Failed = true,
                    CheckedUtc = now,
                    LastUsedSeq = ++usageCounter
                });
                return null;
            }

            Bitmap decoded;
            string err;
            bool ok = TryDecodeAndNormalizeBitmap(normPath, false, out decoded, out hasTransparency, out err, false);
            PutEntryLocked(new CacheEntry {
                PathKey = normPath,
                LastWriteTicks = ticks,
                FileLength = length,
                ScaledBitmap = ok ? decoded : null,
                HasTransparency = ok && hasTransparency,
                Failed = !ok || decoded == null,
                CheckedUtc = now,
                LastUsedSeq = ++usageCounter
            });
            return ok ? decoded : null;
        }

        static void PutEntryLocked(CacheEntry entry) {
            CacheEntry old;
            if (Cache.TryGetValue(entry.PathKey, out old) && old != null && old.ScaledBitmap != null && !ReferenceEquals(old.ScaledBitmap, entry.ScaledBitmap)) {
                old.ScaledBitmap.Dispose();
                old.ScaledBitmap = null;
            }
            ClearRenderCacheLocked(entry.PathKey);
            Cache[entry.PathKey] = entry;
            while (Cache.Count > MaxCacheEntries) {
                string victimKey = null;
                long oldestSeq = long.MaxValue;
                foreach (var kv in Cache) {
                    if (String.Equals(kv.Key, entry.PathKey, StringComparison.OrdinalIgnoreCase)) continue;
                    long seq = kv.Value == null ? 0 : kv.Value.LastUsedSeq;
                    if (seq < oldestSeq) {
                        oldestSeq = seq;
                        victimKey = kv.Key;
                    }
                }
                if (victimKey == null) break;
                CacheEntry victim = Cache[victimKey];
                if (victim != null && victim.ScaledBitmap != null) {
                    victim.ScaledBitmap.Dispose();
                    victim.ScaledBitmap = null;
                }
                ClearRenderCacheLocked(victimKey);
                Cache.Remove(victimKey);
            }
            cacheRevision++;
        }

        static bool TryReadBoundedBytes(string path, out byte[] data, out string error, bool allowCloudFileReparse) {
            data = null;
            error = null;
            try {
                if (!IsLocalNonNetworkDrive(path)) {
                    error = Localization.T("card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件");
                    return false;
                }
                if (HasReparsePointComponent(path, allowCloudFileReparse)) {
                    error = Localization.T("card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件");
                    return false;
                }
                if (!File.Exists(path)) {
                    error = Localization.T("card_img.err.missing", "所选设备图片不存在");
                    return false;
                }
                var fi = new FileInfo(path);
                if ((fi.Attributes & FileAttributes.Directory) != 0) {
                    error = Localization.T("card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件");
                    return false;
                }
                if (!IsAllowedLeafReparsePoint(path, fi.Attributes, allowCloudFileReparse)) {
                    error = Localization.T("card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件");
                    return false;
                }
                if (fi.Length <= 0) {
                    error = Localization.T("card_img.err.empty", "图片文件为空或已损坏");
                    return false;
                }
                if (fi.Length > MaxFileBytes) {
                    error = Localization.T("card_img.err.too_large", "设备图片过大（上限 10 MB）");
                    return false;
                }
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var ms = new MemoryStream((int)Math.Min(Math.Max(fi.Length, 4096), MaxFileBytes))) {
                    if (!IsOpenedHandleLocalNonNetwork(fs.SafeFileHandle, path)) {
                        error = Localization.T("card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件");
                        return false;
                    }
                    if (fs.Length <= 0) {
                        error = Localization.T("card_img.err.empty", "图片文件为空或已损坏");
                        return false;
                    }
                    if (fs.Length > MaxFileBytes) {
                        error = Localization.T("card_img.err.too_large", "设备图片过大（上限 10 MB）");
                        return false;
                    }
                    byte[] buf = new byte[8192];
                    int read;
                    while ((read = fs.Read(buf, 0, buf.Length)) > 0) {
                        if (ms.Length + read > MaxFileBytes) {
                            error = Localization.T("card_img.err.too_large", "设备图片过大（上限 10 MB）");
                            return false;
                        }
                        ms.Write(buf, 0, read);
                    }
                    if (ms.Length == 0) {
                        error = Localization.T("card_img.err.empty", "图片文件为空或已损坏");
                        return false;
                    }
                    data = ms.ToArray();
                    return true;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "read_err:" + ex.GetType().Name);
                error = Localization.T("card_img.err.read", "无法读取所选设备图片");
                return false;
            }
        }

        static bool AreDimensionsSafe(long width, long height, out string error) {
            error = null;
            if (width <= 0 || height <= 0 || width > MaxDimensionPx || height > MaxDimensionPx || width * height > MaxInputPixels) {
                error = Localization.T("card_img.err.dimensions", "图片分辨率超出安全范围（单边上限 4096 像素）");
                return false;
            }
            return true;
        }

        static bool TryValidateImageHeader(string normPath, byte[] bytes, out string error) {
            error = null;
            if (bytes == null || bytes.Length < 12) {
                error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                return false;
            }
            string ext = Path.GetExtension(normPath);
            if (String.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)) {
                return TryValidatePngHeader(bytes, out error);
            }
            if (String.Equals(ext, ".bmp", StringComparison.OrdinalIgnoreCase)) {
                return TryValidateBmpHeader(bytes, out error);
            }
            if (String.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
                || String.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase)) {
                return TryValidateJpegHeader(bytes, out error);
            }
            error = Localization.T("card_img.err.format", "仅支持本地 PNG、JPG 或 BMP 图片文件");
            return false;
        }

        static bool TryValidatePngHeader(byte[] bytes, out string error) {
            error = null;
            if (bytes.Length < 24
                || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
                || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A
                || bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R') {
                error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                return false;
            }
            uint w = ((uint)bytes[16] << 24) | ((uint)bytes[17] << 16) | ((uint)bytes[18] << 8) | bytes[19];
            uint h = ((uint)bytes[20] << 24) | ((uint)bytes[21] << 16) | ((uint)bytes[22] << 8) | bytes[23];
            return AreDimensionsSafe(w, h, out error);
        }

        static bool TryValidateBmpHeader(byte[] bytes, out string error) {
            error = null;
            if (bytes.Length < 26 || bytes[0] != (byte)'B' || bytes[1] != (byte)'M') {
                error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                return false;
            }
            uint dibSize = (uint)bytes[14] | ((uint)bytes[15] << 8) | ((uint)bytes[16] << 16) | ((uint)bytes[17] << 24);
            if (dibSize < 40) {
                if (dibSize == 12 && bytes.Length >= 26) {
                    int os2W = bytes[18] | (bytes[19] << 8);
                    int os2H = bytes[20] | (bytes[21] << 8);
                    return AreDimensionsSafe(os2W, os2H, out error);
                }
                error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                return false;
            }
            int w = bytes[18] | (bytes[19] << 8) | (bytes[20] << 16) | (bytes[21] << 24);
            int h = bytes[22] | (bytes[23] << 8) | (bytes[24] << 16) | (bytes[25] << 24);
            return AreDimensionsSafe(w, Math.Abs((long)h), out error);
        }

        static bool TryValidateJpegHeader(byte[] bytes, out string error) {
            error = null;
            if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8) {
                error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                return false;
            }
            int pos = 2;
            while (pos + 1 < bytes.Length) {
                if (bytes[pos] != 0xFF) {
                    pos++;
                    continue;
                }
                while (pos < bytes.Length && bytes[pos] == 0xFF) pos++;
                if (pos >= bytes.Length) break;
                byte marker = bytes[pos++];
                if (marker == 0xD9 || marker == 0xDA) break;
                if (marker == 0x00 || marker == 0x01 || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                if (pos + 1 >= bytes.Length) break;
                int segLen = (bytes[pos] << 8) | bytes[pos + 1];
                if (segLen < 2 || pos + segLen > bytes.Length) break;
                bool isSof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isSof && segLen >= 7 && pos + 6 < bytes.Length) {
                    int h = (bytes[pos + 3] << 8) | bytes[pos + 4];
                    int w = (bytes[pos + 5] << 8) | bytes[pos + 6];
                    return AreDimensionsSafe(w, h, out error);
                }
                pos += segLen;
            }
            error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
            return false;
        }

        static RotateFlipType ReadOrientation(Image image) {
            try {
                const int orientationId = 0x0112;
                if (Array.IndexOf(image.PropertyIdList, orientationId) < 0) return RotateFlipType.RotateNoneFlipNone;
                var item = image.GetPropertyItem(orientationId);
                if (item == null || item.Value == null || item.Value.Length < 2) return RotateFlipType.RotateNoneFlipNone;
                int value = BitConverter.ToUInt16(item.Value, 0);
                switch (value) {
                    case 2: return RotateFlipType.RotateNoneFlipX;
                    case 3: return RotateFlipType.Rotate180FlipNone;
                    case 4: return RotateFlipType.Rotate180FlipX;
                    case 5: return RotateFlipType.Rotate90FlipX;
                    case 6: return RotateFlipType.Rotate90FlipNone;
                    case 7: return RotateFlipType.Rotate270FlipX;
                    case 8: return RotateFlipType.Rotate270FlipNone;
                    default: return RotateFlipType.RotateNoneFlipNone;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "orientation_err:" + ex.GetType().Name);
                return RotateFlipType.RotateNoneFlipNone;
            }
        }

        static void InspectAlphaAndBounds(Bitmap bmp, out bool hasTransparency, out Rectangle opaqueBounds, out bool completelyTransparent) {
            int w = bmp.Width;
            int h = bmp.Height;
            hasTransparency = false;
            completelyTransparent = false;
            opaqueBounds = new Rectangle(0, 0, w, h);

            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                int stride = Math.Abs(data.Stride);
                int totalBytes = stride * h;
                byte[] buffer = new byte[totalBytes];
                Marshal.Copy(data.Scan0, buffer, 0, totalBytes);

                long transparentPixels = 0;
                long borderTransparent = 0;
                int minX = w, minY = h, maxX = -1, maxY = -1;
                for (int y = 0; y < h; y++) {
                    int rowBase = data.Stride >= 0 ? y * stride : (h - 1 - y) * stride;
                    bool isBorderY = (y == 0 || y == h - 1);
                    for (int x = 0; x < w; x++) {
                        byte a = buffer[rowBase + x * 4 + 3];
                        if (a < 245) {
                            transparentPixels++;
                            if (isBorderY || x == 0 || x == w - 1) borderTransparent++;
                        }
                        if (a > 12) {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }

                if (maxX < minX || maxY < minY) {
                    completelyTransparent = true;
                    return;
                }
                hasTransparency = borderTransparent > Math.Max(1L, (w + h) / 2L)
                    || transparentPixels * 50L >= (long)w * h;
                if (hasTransparency) {
                    opaqueBounds = Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
                }
            } finally {
                bmp.UnlockBits(data);
            }
        }

        static Bitmap NormalizeTrimAndScale(Image source, bool allowTrim, out bool hasTransparency, out bool completelyTransparent) {
            hasTransparency = false;
            completelyTransparent = false;
            var orientation = ReadOrientation(source);
            var clean = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
            try {
                clean.SetResolution(96f, 96f);
                using (var g = Graphics.FromImage(clean)) {
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(source, 0, 0, source.Width, source.Height);
                }
                if (orientation != RotateFlipType.RotateNoneFlipNone) {
                    clean.RotateFlip(orientation);
                }

                Rectangle srcBounds;
                InspectAlphaAndBounds(clean, out hasTransparency, out srcBounds, out completelyTransparent);
                if (completelyTransparent) return null;

                Rectangle cropRect = (allowTrim && hasTransparency)
                    ? srcBounds
                    : new Rectangle(0, 0, clean.Width, clean.Height);

                int cw = cropRect.Width;
                int ch = cropRect.Height;
                int longEdge = Math.Max(cw, ch);
                int outW = cw;
                int outH = ch;
                if (longEdge > MaxStoredLongEdgePx) {
                    double ratio = (double)MaxStoredLongEdgePx / longEdge;
                    outW = Math.Max(1, (int)Math.Round(cw * ratio));
                    outH = Math.Max(1, (int)Math.Round(ch * ratio));
                }

                var result = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
                try {
                    result.SetResolution(96f, 96f);
                    using (var g = Graphics.FromImage(result)) {
                        g.Clear(Color.Transparent);
                        g.CompositingQuality = CompositingQuality.HighQuality;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(clean, new Rectangle(0, 0, outW, outH), cropRect, GraphicsUnit.Pixel);
                    }
                    return result;
                } catch {
                    result.Dispose();
                    throw;
                }
            } finally {
                clean.Dispose();
            }
        }

        static bool TryDecodeAndNormalizeBitmap(string normPath, bool isImport, out Bitmap scaled, out bool hasTransparency, out string error, bool allowCloudFileReparse) {
            scaled = null;
            hasTransparency = false;
            byte[] bytes;
            if (!TryReadBoundedBytes(normPath, out bytes, out error, allowCloudFileReparse)) return false;
            if (!TryValidateImageHeader(normPath, bytes, out error)) return false;

            try {
                using (var ms = new MemoryStream(bytes, false))
                using (var img = Image.FromStream(ms, false, true)) {
                    if (img == null || !AreDimensionsSafe(img.Width, img.Height, out error)) {
                        if (String.IsNullOrEmpty(error)) error = Localization.T("card_img.err.dimensions", "图片分辨率超出安全范围（单边上限 4096 像素）");
                        return false;
                    }
                    bool completelyTransparent;
                    scaled = NormalizeTrimAndScale(img, isImport, out hasTransparency, out completelyTransparent);
                    if (completelyTransparent) {
                        error = Localization.T("card_img.err.blank", "所选图片完全透明，没有可显示的设备内容");
                        return false;
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_card_image", "decode_err:" + ex.GetType().Name);
                error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                return false;
            }

            if (scaled == null) {
                error = Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                return false;
            }
            return true;
        }
    }
}
