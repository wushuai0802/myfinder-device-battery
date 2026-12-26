using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using AtkBattery;

namespace AtkBatteryTray {
    // Bounded, lock-free-on-disk cache for per-device custom icons (.ico / .png).
    // Strictly validates file size, magic headers, and pixel bounds before decoding
    // so corrupt or oversized files safely fall back to built-in vector symbols with zero GDI leaks.
    internal static class CustomDeviceIconStore {
        internal const int MaxFileBytes = 2 * 1024 * 1024;
        internal const int MaxDimensionPx = 2048;
        internal const int CachedCanvasPx = 64;
        internal const int MaxCacheEntries = 48;
        static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(5);
        internal static TimeSpan StatRefreshTtl = TimeSpan.FromMilliseconds(1500);

        [DllImport("user32.dll")]
        static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, System.Text.StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);
        const uint FILE_NAME_NORMALIZED = 0x0;

        static bool IsOpenedHandleLocalNonNetwork(Microsoft.Win32.SafeHandles.SafeFileHandle handle) {
            if (handle == null || handle.IsInvalid) return false;
            try {
                var sb = new System.Text.StringBuilder(512);
                uint len = GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                if (len == 0) return true;
                if (len >= sb.Capacity) {
                    if (len > 4096) return true;
                    sb = new System.Text.StringBuilder((int)len + 1);
                    len = GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                    if (len == 0 || len >= sb.Capacity) return true;
                }
                string finalPath = sb.ToString(0, (int)len);
                // Mapped network drives resolve to \\?\UNC\... after opening; allow them once the
                // caller supplied an explicit drive-letter path.
                if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
                if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) finalPath = finalPath.Substring(4);
                if (finalPath.StartsWith(@"\\", StringComparison.Ordinal)) return true;
                return IsLocalNonNetworkDrive(finalPath);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_icon", "final_path_err:" + ex.GetType().Name);
                return true;
            }
        }

        internal static Func<string, bool> CloudPlaceholderOverride;

        internal static bool IsAllowedLeafReparsePoint(string path, FileAttributes attrs, bool allowCloudFileReparse) {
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
            catch (Exception) { return true; }
            // Check only the target leaf itself (not ancestor directories) so users whose Pictures,
            // Documents, or AppData directory sits behind an NTFS junction can still load/import icons.
            try {
                FileAttributes attrs = File.GetAttributes(full);
                return (attrs & FileAttributes.ReparsePoint) != 0 && !IsAllowedLeafReparsePoint(full, attrs, true);
            } catch (FileNotFoundException) {
                return false;
            } catch (DirectoryNotFoundException) {
                return false;
            } catch (Exception) {
                return true;
            }
        }

        sealed class CacheEntry {
            internal string PathKey;
            internal long LastWriteTicks;
            internal long FileLength;
            internal Bitmap ScaledBitmap;
            internal bool Failed;
            internal DateTime CheckedUtc;
            internal long LastUsedSeq;
        }

        static readonly object Gate = new object();
        static readonly Dictionary<string, CacheEntry> Cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        static long usageCounter;
        static long cacheRevision;

        static CustomDeviceIconStore() {
            AppDomain.CurrentDomain.ProcessExit += delegate { ClearCache(); };
            AppDomain.CurrentDomain.DomainUnload += delegate { ClearCache(); };
        }

        internal static long CacheRevision {
            get { lock (Gate) { return cacheRevision; } }
        }

        internal static int ActiveCacheCount {
            get { lock (Gate) { return Cache.Count; } }
        }

        internal static uint GetProcessGdiHandleCount() {
            try { return GetGuiResources(GetCurrentProcess(), 0); }
            catch (Exception ex) { SafeDiagnostic.Transition("custom_icon", "gdi_count_err:" + ex.GetType().Name); return 0; }
        }

        internal static bool IsSupportedExtension(string path) {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string ext;
            try { ext = Path.GetExtension(path.Trim()); }
            catch (ArgumentException) { return false; }
            return String.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
                || String.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase);
        }

        internal static string NormalizeIconPath(string path) {
            if (String.IsNullOrWhiteSpace(path)) return null;
            string trimmed = path.Trim();
            if (trimmed.Length < 4 || trimmed.Length > 260) return null;
            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
            foreach (char c in trimmed) {
                if (Char.IsControl(c)) return null;
            }
            // Reject UNC (\\server\share), device namespace (\\?\, \\.\) and relative paths; allow drive-letter local paths only.
            if (trimmed[0] == '\\' || trimmed[0] == '/') return null;
            if (!((trimmed[0] >= 'A' && trimmed[0] <= 'Z') || (trimmed[0] >= 'a' && trimmed[0] <= 'z'))
                || trimmed[1] != ':' || (trimmed[2] != '\\' && trimmed[2] != '/')) {
                return null;
            }
            if (!IsSupportedExtension(trimmed)) return null;
            try {
                string full = Path.GetFullPath(trimmed);
                if (String.IsNullOrEmpty(full) || full.StartsWith(@"\\", StringComparison.Ordinal)) return null;
                return full;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_icon", "norm_err:" + ex.GetType().Name);
                return null;
            }
        }

        static bool IsLocalNonNetworkDrive(string normPath) {
            try {
                string root = Path.GetPathRoot(normPath);
                if (String.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                var di = new DriveInfo(root);
                // Allow mapped network drives (DriveType.Network) when addressed via a drive letter;
                // direct UNC paths (\\server\share) remain blocked by NormalizeIconPath.
                return di.DriveType != DriveType.NoRootDirectory;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_icon", "drive_err:" + ex.GetType().Name);
                return false;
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
                cacheRevision++;
            }
        }

        internal static void InvalidatePath(string path) {
            string norm = NormalizeIconPath(path);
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
            }
        }

        internal static string ManagedIconsDirectory {
            get {
                try { return Path.Combine(DeviceSettings.DataDirectory, "custom-icons"); }
                catch (Exception ex) { SafeDiagnostic.Transition("custom_icon", "managed_dir_err:" + ex.GetType().Name); return null; }
            }
        }

        internal static bool IsManagedIconPath(string path) {
            string norm = NormalizeIconPath(path);
            string dir = ManagedIconsDirectory;
            if (String.IsNullOrEmpty(norm) || String.IsNullOrEmpty(dir)) return false;
            try {
                string fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return norm.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_icon", "managed_check_err:" + ex.GetType().Name);
                return false;
            }
        }

        static string ComputeSafeIconFileName(string deviceKey) {
            string normKey = AudioBindings.NormalizeDevicePreferenceKey(deviceKey) ?? "device";
            using (var sha = System.Security.Cryptography.SHA256.Create()) {
                byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(normKey));
                var sb = new System.Text.StringBuilder(20);
                for (int i = 0; i < 10; i++) sb.Append(hash[i].ToString("x2"));
                return "icon-" + sb.ToString() + ".png";
            }
        }

        // Validates, decodes, and persists a clean 64x64 local PNG inside <DataDirectory>\custom-icons\
        // so user custom icons survive restarts even if the original file is moved, deleted, or OneDrive-dehydrated (#2006).
        internal static bool ImportIconForDevice(string deviceKey, string sourcePath, out string managedPath, out string error) {
            managedPath = null;
            error = null;
            string norm = NormalizeIconPath(sourcePath);
            if (norm == null) {
                error = Localization.T("icon.err.format", "仅支持本地 .ico 或 .png 图标文件");
                return false;
            }
            string dir = ManagedIconsDirectory;
            if (String.IsNullOrEmpty(dir)) {
                error = Localization.T("icon.err.read", "无法读取所选图标文件");
                return false;
            }
            Bitmap bmp = null;
            try {
                if (!TryDecodeScaledBitmap(norm, out bmp, out error, true) || bmp == null) return false;
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, ComputeSafeIconFileName(deviceKey));
                if (HasReparsePointComponent(target)) {
                    error = Localization.T("icon.err.read", "无法读取所选图标文件");
                    return false;
                }
                string temp = Path.Combine(dir, ".icon-" + Guid.NewGuid().ToString("N") + ".tmp");
                try {
                    bmp.Save(temp, ImageFormat.Png);
                    if (HasReparsePointComponent(target)) {
                        error = Localization.T("icon.err.read", "无法读取所选图标文件");
                        return false;
                    }
                    AtkBattery.AtomicText.ReplaceFile(temp, target);
                } finally {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception ex) { SafeDiagnostic.Transition("custom_icon", "import_tmp_clean_err:" + ex.GetType().Name); }
                }
                managedPath = NormalizeIconPath(target);
                InvalidatePath(managedPath);
                return managedPath != null;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_icon", "import_err:" + ex.GetType().Name);
                error = Localization.T("icon.err.read", "无法读取所选图标文件");
                return false;
            } finally {
                if (bmp != null) bmp.Dispose();
            }
        }

        internal static void DeleteManagedIconIfUnreferenced(string iconPath, AudioBindings currentBindings) {
            if (!IsManagedIconPath(iconPath)) return;
            string norm = NormalizeIconPath(iconPath);
            if (norm == null) return;
            if (currentBindings != null && currentBindings.DeviceCustomIcons != null) {
                foreach (var kv in currentBindings.DeviceCustomIcons) {
                    string other = NormalizeIconPath(kv.Value);
                    if (other != null && String.Equals(other, norm, StringComparison.OrdinalIgnoreCase)) return;
                }
            }
            InvalidatePath(norm);
            try {
                if (HasReparsePointComponent(norm)) return;
                if (File.Exists(norm) && (File.GetAttributes(norm) & FileAttributes.Directory) == 0) File.Delete(norm);
            }
            catch (Exception ex) { SafeDiagnostic.Transition("custom_icon", "managed_delete_err:" + ex.GetType().Name); }
        }

        internal static bool ValidateIconFile(string path, out string error) {
            error = null;
            string norm = NormalizeIconPath(path);
            if (norm == null) {
                error = Localization.T("icon.err.format", "仅支持本地 .ico 或 .png 图标文件");
                return false;
            }
            Bitmap bmp = null;
            try {
                if (!TryDecodeScaledBitmap(norm, out bmp, out error, false)) return false;
                return bmp != null;
            } finally {
                if (bmp != null) bmp.Dispose();
            }
        }

        internal static bool TryDrawCustomIcon(Graphics g, string deviceKey, RectangleF rect, bool dimmed = false, bool circularClip = false) {
            if (g == null || String.IsNullOrWhiteSpace(deviceKey) || rect.Width <= 0f || rect.Height <= 0f) return false;
            AudioBindings pref;
            try { pref = DeviceSettings.Current; }
            catch (Exception ex) { SafeDiagnostic.Transition("custom_icon", "pref_err:" + ex.GetType().Name); return false; }
            string iconPath = pref == null ? null : pref.CustomIconForDevice(deviceKey);
            if (String.IsNullOrEmpty(iconPath) && pref != null) {
                string partner = DeviceMergeHelper.PartnerId(pref, deviceKey);
                if (!String.IsNullOrEmpty(partner)) iconPath = pref.CustomIconForDevice(partner);
            }
            if (String.IsNullOrEmpty(iconPath)) return false;
            return TryDrawIconFromPath(g, iconPath, rect, dimmed, circularClip);
        }

        internal static bool TryDrawIconFromPath(Graphics g, string iconPath, RectangleF rect, bool dimmed = false, bool circularClip = false) {
            if (g == null || String.IsNullOrWhiteSpace(iconPath) || rect.Width <= 0f || rect.Height <= 0f) return false;
            string norm = NormalizeIconPath(iconPath);
            if (norm == null) return false;

            lock (Gate) {
                Bitmap bmp = GetOrLoadLocked(norm);
                if (bmp == null) return false;
                var prevInterp = g.InterpolationMode;
                var prevPixel = g.PixelOffsetMode;
                var saved = circularClip ? g.Save() : null;
                try {
                    if (circularClip) {
                        using (var clipPath = new GraphicsPath()) {
                            clipPath.AddEllipse(rect);
                            g.SetClip(clipPath, CombineMode.Intersect);
                        }
                    }
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    if (dimmed) {
                        using (var attrs = new ImageAttributes()) {
                            var cm = new ColorMatrix();
                            cm.Matrix33 = 0.48f;
                            attrs.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                            PointF[] destPoints = new PointF[] {
                                new PointF(rect.Left, rect.Top),
                                new PointF(rect.Right, rect.Top),
                                new PointF(rect.Left, rect.Bottom)
                            };
                            g.DrawImage(bmp, destPoints, new RectangleF(0f, 0f, bmp.Width, bmp.Height), GraphicsUnit.Pixel, attrs);
                        }
                    } else {
                        g.DrawImage(bmp, rect);
                    }
                    return true;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("custom_icon", "draw_err:" + ex.GetType().Name);
                    return false;
                } finally {
                    if (saved != null) g.Restore(saved);
                    g.InterpolationMode = prevInterp;
                    g.PixelOffsetMode = prevPixel;
                }
            }
        }

        static bool WithinTtl(DateTime now, DateTime checkedUtc, TimeSpan ttl) {
            return now >= checkedUtc && (now - checkedUtc) < ttl;
        }

        static Bitmap GetOrLoadLocked(string normPath) {
            DateTime now = DateTime.UtcNow;
            CacheEntry existing;
            if (Cache.TryGetValue(normPath, out existing) && existing != null) {
                existing.LastUsedSeq = ++usageCounter;
                if (!existing.Failed && existing.ScaledBitmap != null && WithinTtl(now, existing.CheckedUtc, StatRefreshTtl)) {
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
                SafeDiagnostic.Transition("custom_icon", "stat_err:" + ex.GetType().Name);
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
                    Failed = true,
                    CheckedUtc = now,
                    LastUsedSeq = ++usageCounter
                });
                return null;
            }

            Bitmap decoded;
            string err;
            bool ok = TryDecodeScaledBitmap(normPath, out decoded, out err);
            PutEntryLocked(new CacheEntry {
                PathKey = normPath,
                LastWriteTicks = ticks,
                FileLength = length,
                ScaledBitmap = ok ? decoded : null,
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
                Cache.Remove(victimKey);
            }
        }

        static bool TryReadBoundedBytes(string path, out byte[] data, out string error, bool allowCloudFileReparse = false) {
            data = null;
            error = null;
            try {
                if (!IsLocalNonNetworkDrive(path)) {
                    error = Localization.T("icon.err.format", "仅支持本地 .ico 或 .png 图标文件");
                    return false;
                }
                if (HasReparsePointComponent(path, allowCloudFileReparse)) {
                    error = Localization.T("icon.err.format", "仅支持本地 .ico 或 .png 图标文件");
                    return false;
                }
                if (!File.Exists(path)) {
                    error = Localization.T("icon.err.missing", "所选图标文件不存在");
                    return false;
                }
                var fi = new FileInfo(path);
                if ((fi.Attributes & FileAttributes.Directory) != 0) {
                    error = Localization.T("icon.err.format", "仅支持本地 .ico 或 .png 图标文件");
                    return false;
                }
                if (!IsAllowedLeafReparsePoint(path, fi.Attributes, allowCloudFileReparse)) {
                    error = Localization.T("icon.err.format", "仅支持本地 .ico 或 .png 图标文件");
                    return false;
                }
                if (fi.Length <= 0) {
                    error = Localization.T("icon.err.empty", "图标文件为空或已损坏");
                    return false;
                }
                if (fi.Length > MaxFileBytes) {
                    error = Localization.T("icon.err.too_large", "图标文件过大（上限 2 MB）");
                    return false;
                }
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var ms = new MemoryStream((int)Math.Min(Math.Max(fi.Length, 4096), MaxFileBytes))) {
                    // Always validate the opened handle itself to close pre-open symlink/network TOCTOU windows.
                    if (!IsOpenedHandleLocalNonNetwork(fs.SafeFileHandle)) {
                        error = Localization.T("icon.err.format", "仅支持本地 .ico 或 .png 图标文件");
                        return false;
                    }
                    if (fs.Length <= 0) {
                        error = Localization.T("icon.err.empty", "图标文件为空或已损坏");
                        return false;
                    }
                    if (fs.Length > MaxFileBytes) {
                        error = Localization.T("icon.err.too_large", "图标文件过大（上限 2 MB）");
                        return false;
                    }
                    byte[] buf = new byte[8192];
                    int read;
                    while ((read = fs.Read(buf, 0, buf.Length)) > 0) {
                        if (ms.Length + read > MaxFileBytes) {
                            error = Localization.T("icon.err.too_large", "图标文件过大（上限 2 MB）");
                            return false;
                        }
                        ms.Write(buf, 0, read);
                    }
                    if (ms.Length == 0) {
                        error = Localization.T("icon.err.empty", "图标文件为空或已损坏");
                        return false;
                    }
                    data = ms.ToArray();
                    return true;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("custom_icon", "read_err:" + ex.GetType().Name);
                error = Localization.T("icon.err.read", "无法读取所选图标文件");
                return false;
            }
        }

        static bool TryValidatePngHeader(byte[] bytes, out string error) {
            error = null;
            if (bytes == null || bytes.Length < 24) {
                error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                return false;
            }
            if (bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
                || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A) {
                error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                return false;
            }
            if (bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R') {
                error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                return false;
            }
            uint w = ((uint)bytes[16] << 24) | ((uint)bytes[17] << 16) | ((uint)bytes[18] << 8) | bytes[19];
            uint h = ((uint)bytes[20] << 24) | ((uint)bytes[21] << 16) | ((uint)bytes[22] << 8) | bytes[23];
            if (w == 0 || h == 0 || w > MaxDimensionPx || h > MaxDimensionPx) {
                error = Localization.T("icon.err.dimensions", "图标分辨率超出安全范围（上限 2048×2048）");
                return false;
            }
            return true;
        }

        static bool IsPngSignature(byte[] bytes, int offset, int length) {
            return bytes != null && length >= 8 && offset >= 0 && offset + 8 <= bytes.Length
                && bytes[offset] == 0x89 && bytes[offset + 1] == 0x50 && bytes[offset + 2] == 0x4E && bytes[offset + 3] == 0x47
                && bytes[offset + 4] == 0x0D && bytes[offset + 5] == 0x0A && bytes[offset + 6] == 0x1A && bytes[offset + 7] == 0x0A;
        }

        static bool TryValidateIcoEntries(byte[] bytes, out byte[] embeddedPngSlice, out string error) {
            embeddedPngSlice = null;
            error = null;
            if (bytes == null || bytes.Length < 22) {
                error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                return false;
            }
            ushort reserved = (ushort)(bytes[0] | (bytes[1] << 8));
            ushort type = (ushort)(bytes[2] | (bytes[3] << 8));
            ushort count = (ushort)(bytes[4] | (bytes[5] << 8));
            if (reserved != 0 || (type != 1 && type != 2) || count == 0 || count > 64) {
                error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                return false;
            }
            long dirEnd = 6L + (long)count * 16L;
            if (bytes.Length < dirEnd) {
                error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                return false;
            }

            int bestScore = int.MaxValue;
            int bestBpp = -1;
            int bestOffset = -1;
            int bestSize = -1;
            bool bestIsPng = false;
            bool anyEntryValid = false;

            for (int i = 0; i < count; i++) {
                int pos = 6 + i * 16;
                int w = bytes[pos] == 0 ? 256 : bytes[pos];
                int h = bytes[pos + 1] == 0 ? 256 : bytes[pos + 1];
                int bpp = bytes[pos + 6] | (bytes[pos + 7] << 8);
                uint sizeU = (uint)bytes[pos + 8] | ((uint)bytes[pos + 9] << 8) | ((uint)bytes[pos + 10] << 16) | ((uint)bytes[pos + 11] << 24);
                uint offU = (uint)bytes[pos + 12] | ((uint)bytes[pos + 13] << 8) | ((uint)bytes[pos + 14] << 16) | ((uint)bytes[pos + 15] << 24);
                long endPos = (long)offU + (long)sizeU;
                if (offU < (ulong)dirEnd || sizeU == 0 || endPos > bytes.Length || sizeU > MaxFileBytes) {
                    error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                    return false;
                }
                int off = (int)offU;
                int sz = (int)sizeU;
                bool isPng = IsPngSignature(bytes, off, sz);
                if (isPng) {
                    byte[] slice = new byte[sz];
                    Buffer.BlockCopy(bytes, off, slice, 0, sz);
                    string pngErr;
                    if (!TryValidatePngHeader(slice, out pngErr)) {
                        error = pngErr;
                        return false;
                    }
                } else {
                    if (sz < 40) {
                        error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                        return false;
                    }
                    uint biSize = (uint)bytes[off] | ((uint)bytes[off + 1] << 8) | ((uint)bytes[off + 2] << 16) | ((uint)bytes[off + 3] << 24);
                    int biWidth = bytes[off + 4] | (bytes[off + 5] << 8) | (bytes[off + 6] << 16) | (bytes[off + 7] << 24);
                    int biHeight = bytes[off + 8] | (bytes[off + 9] << 8) | (bytes[off + 10] << 16) | (bytes[off + 11] << 24);
                    long absH = Math.Abs((long)biHeight);
                    if (biSize < 40 || biWidth <= 0 || biWidth > MaxDimensionPx || absH <= 0 || absH > (long)MaxDimensionPx * 2L) {
                        error = Localization.T("icon.err.dimensions", "图标分辨率超出安全范围（上限 2048×2048）");
                        return false;
                    }
                }
                anyEntryValid = true;
                int score = Math.Abs(Math.Max(w, h) - CachedCanvasPx);
                if (score < bestScore || (score == bestScore && bpp > bestBpp)) {
                    bestScore = score;
                    bestBpp = bpp;
                    bestOffset = off;
                    bestSize = sz;
                    bestIsPng = isPng;
                }
            }

            if (!anyEntryValid) {
                error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                return false;
            }
            if (bestIsPng && bestOffset >= 0 && bestSize > 0) {
                embeddedPngSlice = new byte[bestSize];
                Buffer.BlockCopy(bytes, bestOffset, embeddedPngSlice, 0, bestSize);
            }
            return true;
        }

        static Bitmap RenderScaledSquare(Image source) {
            if (source == null || source.Width <= 0 || source.Height <= 0 || source.Width > MaxDimensionPx || source.Height > MaxDimensionPx) {
                return null;
            }
            var canvas = new Bitmap(CachedCanvasPx, CachedCanvasPx, PixelFormat.Format32bppPArgb);
            try {
                using (var g = Graphics.FromImage(canvas)) {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float scale = Math.Min((float)CachedCanvasPx / source.Width, (float)CachedCanvasPx / source.Height);
                    float drawW = Math.Max(1f, source.Width * scale);
                    float drawH = Math.Max(1f, source.Height * scale);
                    float dx = (CachedCanvasPx - drawW) / 2f;
                    float dy = (CachedCanvasPx - drawH) / 2f;
                    g.DrawImage(source, new RectangleF(dx, dy, drawW, drawH));
                }
                return canvas;
            } catch (Exception ex) {
                canvas.Dispose();
                SafeDiagnostic.Transition("custom_icon", "scale_err:" + ex.GetType().Name);
                return null;
            }
        }

        static bool TryDecodeScaledBitmap(string normPath, out Bitmap scaled, out string error, bool allowCloudFileReparse = false) {
            scaled = null;
            byte[] bytes;
            if (!TryReadBoundedBytes(normPath, out bytes, out error, allowCloudFileReparse)) return false;

            string ext = Path.GetExtension(normPath);
            bool isIco = String.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase);
            if (isIco) {
                byte[] embeddedPng;
                if (!TryValidateIcoEntries(bytes, out embeddedPng, out error)) return false;
                if (embeddedPng != null) {
                    try {
                        using (var ms = new MemoryStream(embeddedPng, false))
                        using (var img = Image.FromStream(ms, true, false)) {
                            if (img == null || img.Width <= 0 || img.Height <= 0 || img.Width > MaxDimensionPx || img.Height > MaxDimensionPx) {
                                error = Localization.T("icon.err.dimensions", "图标分辨率超出安全范围（上限 2048×2048）");
                                return false;
                            }
                            scaled = RenderScaledSquare(img);
                        }
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("custom_icon", "ico_png_decode_err:" + ex.GetType().Name);
                        error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                        return false;
                    }
                } else {
                    try {
                        using (var ms = new MemoryStream(bytes, false))
                        using (var icon = new Icon(ms, CachedCanvasPx, CachedCanvasPx))
                        using (var rawBmp = icon.ToBitmap()) {
                            if (rawBmp == null || rawBmp.Width <= 0 || rawBmp.Height <= 0 || rawBmp.Width > MaxDimensionPx || rawBmp.Height > MaxDimensionPx) {
                                error = Localization.T("icon.err.dimensions", "图标分辨率超出安全范围（上限 2048×2048）");
                                return false;
                            }
                            scaled = RenderScaledSquare(rawBmp);
                        }
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("custom_icon", "ico_decode_err:" + ex.GetType().Name);
                        error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                        return false;
                    }
                }
            } else {
                if (!TryValidatePngHeader(bytes, out error)) return false;
                try {
                    using (var ms = new MemoryStream(bytes, false))
                    using (var img = Image.FromStream(ms, true, false)) {
                        if (img == null || img.Width <= 0 || img.Height <= 0 || img.Width > MaxDimensionPx || img.Height > MaxDimensionPx) {
                            error = Localization.T("icon.err.dimensions", "图标分辨率超出安全范围（上限 2048×2048）");
                            return false;
                        }
                        scaled = RenderScaledSquare(img);
                    }
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("custom_icon", "png_decode_err:" + ex.GetType().Name);
                    error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                    return false;
                }
            }

            if (scaled == null) {
                error = Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效");
                return false;
            }
            return true;
        }
    }
}
