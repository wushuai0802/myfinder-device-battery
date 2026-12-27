using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.Serialization;

namespace MyFinderSkinWidget {
    internal static class CompanionIds {
        internal const string FlipClock = "flip-clock-vu";
        internal const string Figurine = "figurine-pedestal";
        internal const string AcousticConsole = "acoustic-console";
        internal const string Pixel = "pixel-companion";
        internal static readonly string[] All = { FlipClock, Figurine, AcousticConsole, Pixel };

        internal static bool IsKnown(string id) {
            return Array.IndexOf(All, id) >= 0;
        }

        internal static string Label(string id) {
            if (id == FlipClock) return PluginText.T("翻页时钟 · 双针电量表");
            if (id == Figurine) return PluginText.T("晶透装备展匣");
            if (id == AcousticConsole) return PluginText.T("声学微控台");
            if (id == Pixel) return PluginText.T("像素能量伙伴");
            return id ?? "";
        }

        internal static PointF DefaultAnchor(string id) {
            if (id == FlipClock) return new PointF(0.03f, 0.05f);
            if (id == Figurine) return new PointF(0.97f, 0.62f);
            if (id == AcousticConsole) return new PointF(0.5f, 0.94f);
            return new PointF(0.97f, 0.95f);
        }

        // Ascending tier ranks at which a form gains a richer variant. Rank 0 is always available.
        internal static int[] VariantRanks(string id) {
            if (id == FlipClock || id == AcousticConsole) return new[] { 2 };
            return new[] { 1, 3 };
        }
    }

    [DataContract]
    internal sealed class CompanionSettings {
        internal const int MaxCharacterIndex = 5;

        [DataMember(Order = 1)] public string Id = "";
        [DataMember(Order = 2)] public bool Enabled;
        [DataMember(Order = 3)] public double AnchorXRatio = -1;
        [DataMember(Order = 4)] public double AnchorYRatio = -1;
        [DataMember(Order = 5)] public string MonitorDeviceName = "";
        [DataMember(Order = 6)] public int Character;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Id = "";
            AnchorXRatio = -1;
            AnchorYRatio = -1;
            MonitorDeviceName = "";
        }

        static double NormalizeRatio(double value, double fallback) {
            if (Double.IsNaN(value) || Double.IsInfinity(value) || value < 0) return fallback;
            return Math.Min(1.0, value);
        }

        // Always yields exactly one entry per known form, dropping unknown and duplicate ids.
        internal static List<CompanionSettings> NormalizeList(List<CompanionSettings> source) {
            var result = new List<CompanionSettings>(CompanionIds.All.Length);
            for (int i = 0; i < CompanionIds.All.Length; i++) {
                string id = CompanionIds.All[i];
                CompanionSettings item = Find(source, id) ?? new CompanionSettings { Id = id };
                PointF def = CompanionIds.DefaultAnchor(id);
                item.AnchorXRatio = NormalizeRatio(item.AnchorXRatio, def.X);
                item.AnchorYRatio = NormalizeRatio(item.AnchorYRatio, def.Y);
                item.MonitorDeviceName = SkinSecurity.SanitizeUntrustedText(item.MonitorDeviceName ?? "", 64);
                item.Character = (item.Character >= 0 && item.Character <= MaxCharacterIndex) ? item.Character : 0;
                result.Add(item);
            }
            return result;
        }

        internal static CompanionSettings Find(List<CompanionSettings> source, string id) {
            if (source == null) return null;
            for (int i = 0; i < source.Count; i++) {
                if (source[i] != null && String.Equals(source[i].Id, id, StringComparison.Ordinal)) return source[i];
            }
            return null;
        }
    }

    // Tier decision for a companion form. Derived only from the live in-memory ticket, never from settings.json.
    internal struct CompanionEntitlement {
        internal int VariantRank;
        // The verified tier itself (0 free, 1 supporter, 2 coffee, 3 founder; a trial previews founder).
        // Picks v2.3 shell materials and unlocked pixel characters; VariantRank still picks the layout.
        internal int TierRank;
        internal bool IsTrial;
        internal string TrialBadge;

        internal static CompanionEntitlement Resolve(string id, ApiSnapshot snapshot, ApiConnectionState connection, DateTime nowUtc) {
            var result = new CompanionEntitlement { TrialBadge = "" };
            if (connection != ApiConnectionState.Connected || snapshot == null || snapshot.SupporterSession == null) return result;
            var sess = snapshot.SupporterSession;
            if (!sess.HostVerified || sess.Pid <= 0 || sess.VerifiedServerPid <= 0 || sess.Pid != sess.VerifiedServerPid) return result;
            string tier, badge, memberNo;
            int rank, remaining;
            if (!SkinEntitlementGate.HasValidMemoryTicket(snapshot, nowUtc, out tier, out rank, out remaining, out badge, out memberNo)) return result;
            int[] ranks = CompanionIds.VariantRanks(id);
            if (tier == "trial") {
                result.IsTrial = true;
                result.TrialBadge = badge;
                result.VariantRank = ranks[ranks.Length - 1];
                result.TierRank = 3;
                return result;
            }
            result.TierRank = Math.Max(0, Math.Min(3, rank));
            for (int i = 0; i < ranks.Length; i++) {
                if (rank >= ranks[i]) result.VariantRank = ranks[i];
            }
            return result;
        }
    }

    internal sealed class CompanionViewState {
        internal ApiSnapshot Snapshot;
        internal ApiConnectionState Connection = ApiConnectionState.WaitingForApi;

        internal bool Connected { get { return Connection == ApiConnectionState.Connected && Snapshot != null; } }

        internal bool MicroAnimations {
            get { return Snapshot == null || Snapshot.VisualPreferences == null || (Snapshot.VisualPreferences.EnableMicroAnimations && !Snapshot.VisualPreferences.ReducedMotion); }
        }

        internal ApiAudioState Audio { get { return Connected ? Snapshot.Audio : null; } }

        static bool HasLevel(ApiDeviceSnapshot dev) {
            return dev != null && dev.Percent.HasValue && !String.Equals(dev.Capability, "none", StringComparison.OrdinalIgnoreCase);
        }

        static int KindOrder(string kind) {
            if (String.Equals(kind, "mouse", StringComparison.OrdinalIgnoreCase)) return 0;
            if (String.Equals(kind, "keyboard", StringComparison.OrdinalIgnoreCase)) return 1;
            if (String.Equals(kind, "headset", StringComparison.OrdinalIgnoreCase)) return 2;
            return 3;
        }

        // Online devices win over offline ones, then mouse > keyboard > headset > everything else.
        internal ApiDeviceSnapshot Primary {
            get {
                if (Snapshot == null || Snapshot.Devices == null) return null;
                ApiDeviceSnapshot best = null;
                int bestScore = Int32.MaxValue;
                for (int i = 0; i < Snapshot.Devices.Count; i++) {
                    var dev = Snapshot.Devices[i];
                    if (!HasLevel(dev)) continue;
                    int score = (dev.Online ? 0 : 10) + KindOrder(dev.Kind);
                    if (score < bestScore) { best = dev; bestScore = score; }
                }
                return best;
            }
        }

        internal void GetOnlineLevels(out int? max, out int? average, out bool charging) {
            max = null;
            average = null;
            charging = false;
            if (!Connected || Snapshot.Devices == null) return;
            int sum = 0, count = 0, top = 0;
            for (int i = 0; i < Snapshot.Devices.Count; i++) {
                var dev = Snapshot.Devices[i];
                if (!HasLevel(dev) || !dev.Online) continue;
                int pct = Math.Max(0, Math.Min(100, dev.Percent.Value));
                sum += pct;
                count++;
                top = Math.Max(top, pct);
                charging |= dev.Charging;
            }
            if (count == 0) return;
            max = top;
            average = (int)Math.Round(sum / (double)count);
        }
    }

    // Independent validation of an image path received over the loopback API. The path is treated as untrusted input.
    internal static class CompanionImageLoader {
        internal const int MaxFileBytes = 8 * 1024 * 1024;
        internal const int MaxSourceSide = 4096;
        internal const int MaxDecodedSide = 512;
        static readonly string[] AllowedExtensions = { ".png", ".jpg", ".jpeg", ".bmp" };

        internal static bool IsAcceptablePath(string path, out string error) {
            error = null;
            if (String.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) { error = "invalid_path"; return false; }
            bool drive = path.Length > 3 && path[1] == ':' && path[2] == '\\'
                && ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'));
            if (!drive) { error = "not_local_absolute"; return false; }
            if (path.IndexOf(':', 2) >= 0) { error = "alternate_stream"; return false; }
            string[] segments = path.Substring(3).Split(new[] { '\\', '/' });
            for (int i = 0; i < segments.Length; i++) {
                if (segments[i].Length == 0 || segments[i] == "." || segments[i] == "..") { error = "traversal"; return false; }
            }
            string full;
            try {
                if (Array.IndexOf(AllowedExtensions, Path.GetExtension(path).ToLowerInvariant()) < 0) { error = "extension"; return false; }
                full = Path.GetFullPath(path);
                DriveType type = new DriveInfo(path.Substring(0, 1)).DriveType;
                if (type == DriveType.Network || type == DriveType.NoRootDirectory || type == DriveType.Unknown) { error = "not_local_drive"; return false; }
            } catch (Exception ex) {
                error = "path_" + ex.GetType().Name;
                return false;
            }
            if (!String.Equals(full, path, StringComparison.OrdinalIgnoreCase)) { error = "not_canonical"; return false; }
            string root = Path.GetPathRoot(full);
            string current = full;
            while (!String.IsNullOrEmpty(current) && !String.Equals(current, root, StringComparison.OrdinalIgnoreCase)) {
                if (SkinSecurity.IsLeafReparsePoint(current)) { error = "reparse_point"; return false; }
                current = Path.GetDirectoryName(current);
            }
            return true;
        }

        internal static bool TryLoad(string path, out Bitmap bitmap, out string error) {
            bitmap = null;
            if (!IsAcceptablePath(path, out error)) return false;
            byte[] data;
            if (!SkinSecurity.TryReadBoundedRegularFile(path, MaxFileBytes, out data, out error)) return false;
            return TryDecode(data, out bitmap, out error);
        }

        static bool HasImageSignature(byte[] d) {
            if (d == null || d.Length < 24) return false;
            bool png = d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47;
            bool jpg = d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF;
            bool bmp = d[0] == 0x42 && d[1] == 0x4D;
            return png || jpg || bmp;
        }

        internal static bool TryDecode(byte[] data, out Bitmap bitmap, out string error) {
            bitmap = null;
            error = null;
            if (!HasImageSignature(data)) { error = "not_an_image"; return false; }
            Bitmap scaled = null;
            try {
                using (var ms = new MemoryStream(data, false))
                using (var source = Image.FromStream(ms, false, false)) {
                    if (source.Width <= 0 || source.Height <= 0 || source.Width > MaxSourceSide || source.Height > MaxSourceSide) { error = "dimensions"; return false; }
                    double ratio = Math.Min(1.0, MaxDecodedSide / (double)Math.Max(source.Width, source.Height));
                    int w = Math.Max(1, (int)Math.Round(source.Width * ratio));
                    int h = Math.Max(1, (int)Math.Round(source.Height * ratio));
                    scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(scaled)) {
                        g.Clear(Color.Transparent);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(source, new Rectangle(0, 0, w, h));
                    }
                }
                bitmap = scaled;
                scaled = null;
                return true;
            } catch (Exception ex) {
                Debug.WriteLine("CompanionImageLoader: " + ex.GetType().Name);
                error = "decode_" + ex.GetType().Name;
                return false;
            } finally {
                if (scaled != null) scaled.Dispose();
            }
        }
    }
}
