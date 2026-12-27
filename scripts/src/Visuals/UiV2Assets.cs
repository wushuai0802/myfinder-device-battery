using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using AtkBattery;
using MyFinder.SharedUi;

namespace AtkBatteryTray {
    // One bounded cache for the UI thread and off-screen poster exports. Keep the lock through
    // painting so an LRU eviction cannot dispose an image still in use by the other renderer.
    internal sealed class UiV2Assets : IDisposable {
        internal static readonly UiV2Assets Shared = new UiV2Assets(AppDomain.CurrentDomain.BaseDirectory);
        readonly ShellAssetCache cache = new ShellAssetCache(24, 6 * 1024 * 1024);
        readonly HashSet<string> missing = new HashSet<string>(StringComparer.Ordinal);
        readonly string directory;

        static UiV2Assets() {
            AppDomain.CurrentDomain.ProcessExit += delegate { Shared.Dispose(); };
            AppDomain.CurrentDomain.DomainUnload += delegate { Shared.Dispose(); };
        }

        internal UiV2Assets(string baseDirectory) {
            directory = FindDirectory(baseDirectory);
        }

        internal static string FindDirectory(string start) {
            if (String.IsNullOrEmpty(start)) return null;
            try {
                for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent) {
                    string path = Path.Combine(dir.FullName, "assets", "ui-v2");
                    if (Directory.Exists(path)) return path;
                    if (File.Exists(Path.Combine(dir.FullName, "release.json"))) break;
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("ui_v2", "path:" + ex.GetType().Name);
            }
            return null;
        }

        internal static string ShellMaterial(SupporterBadgeInfo badge) {
            switch (SupporterEntitlements.TierRank(badge)) {
                case SupporterEntitlements.RankFounder: return "g2-obsidian";
                case SupporterEntitlements.RankCoffee: return "g1-walnut";
                case SupporterEntitlements.RankSupporter: return "s1-titanium";
                default: return null;
            }
        }

        // P1 has a separate fixed dial on its leading end. The main app lays out equal-sized
        // live device slots, including a real ring per device. Mirror the trailing bezel over
        // the unused dial once on decode, keeping a continuous dark well behind every slot.
        static void PrepareShell(Bitmap shell, bool strip) {
            if (strip) shell.RotateFlip(RotateFlipType.Rotate270FlipNone);
            int half = shell.Width / 2;
            using (var cap = shell.Clone(new Rectangle(shell.Width - half, 0, half, shell.Height), PixelFormat.Format32bppArgb)) {
                cap.RotateFlip(RotateFlipType.RotateNoneFlipX);
                using (var g = Graphics.FromImage(shell)) {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImageUnscaled(cap, 0, 0);
                }
            }
        }

        Image Load(string stem, bool shell) {
            Image image = cache.TryGet(stem);
            if (image != null || missing.Contains(stem)) return image;
            Bitmap loaded = ShellAssetCache.LoadUiV2(directory, stem);
            try {
                if (shell) PrepareShell(loaded, stem.StartsWith("p1-strip-", StringComparison.Ordinal));
                cache.Add(stem, loaded);
                return loaded;
            } catch {
                loaded.Dispose();
                throw;
            }
        }

        internal bool TryDraw(Graphics g, string stem, RectangleF bounds) {
            return Draw(g, stem, bounds, false, false);
        }

        internal bool TryDrawShell(Graphics g, RectangleF bounds, string shape, bool vertical, SupporterBadgeInfo badge,
            string surface, int opacity, string customBackground, string customText) {
            if (VisualDesign.HighContrast || opacity != 100 || surface != "card" ||
                !String.IsNullOrEmpty(customBackground) || !String.IsNullOrEmpty(customText)) return false;
            string material = ShellMaterial(badge);
            if (material == null) return false;
            return Draw(g, "p1-" + shape + "-" + material + "-2x", bounds, true, vertical);
        }

        bool Draw(Graphics g, string stem, RectangleF bounds, bool shell, bool vertical) {
            if (directory == null || g == null || VisualDesign.HighContrast || bounds.Width < 1f || bounds.Height < 1f) return false;
            lock (cache) {
                try {
                    Image image = Load(stem, shell);
                    if (image == null) return false;
                    var state = g.Save();
                    try {
                        if (shell) {
                            if (vertical) {
                                g.TranslateTransform(bounds.Right, bounds.Top);
                                g.RotateTransform(90f);
                                bounds = new RectangleF(0, 0, bounds.Height, bounds.Width);
                            }
                            int cap = Math.Min(image.Width / 3, (int)Math.Round(image.Height * 0.55));
                            ThreeSlicePainter.Draw(g, image, Rectangle.Round(bounds), new ThreeSliceSpec(cap, cap));
                        } else {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(image, bounds);
                        }
                        return true;
                    } finally { g.Restore(state); }
                } catch (Exception ex) {
                    if (missing.Add(stem)) SafeDiagnostic.Transition("ui_v2", stem + ":" + ex.GetType().Name);
                    return false;
                }
            }
        }

        public void Dispose() {
            lock (cache) cache.Dispose();
        }
    }
}
