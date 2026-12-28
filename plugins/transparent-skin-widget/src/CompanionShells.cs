using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using MyFinder.SharedUi;

namespace MyFinderSkinWidget {
    // Finds assets/ui-v2 and serves its bitmaps through one bounded, process-wide ShellAssetCache.
    // Every caller must treat a null result as "draw the vector fallback": a missing folder, a missing
    // file, an oversized file or an undecodable file never throws out of here.
    internal static class UiV2Assets {
        internal const string FolderName = "ui-v2";
        internal const long MaxAssetFileBytes = 4L * 1024 * 1024;
        internal const int CacheEntries = 12;
        internal const long CacheBytes = 24L * 1024 * 1024;
        static readonly object Gate = new object();
        static readonly ShellAssetCache Cache = new ShellAssetCache(CacheEntries, CacheBytes);
        static readonly HashSet<string> Missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static string directoryOverride;
        static bool overrideActive;
        static string located;
        static bool probed;
        static int loads;

        static UiV2Assets() {
            AppDomain.CurrentDomain.ProcessExit += delegate { Cache.Dispose(); };
            AppDomain.CurrentDomain.DomainUnload += delegate { Cache.Dispose(); };
        }

        internal static int CachedCount { get { return Cache.Count; } }
        internal static int LoadCount { get { lock (Gate) return loads; } }
        internal static int DisposedCount { get { return Cache.DisposedCount; } }

        // Host or test override. Setting any value (including null = "no assets") pins the folder;
        // ClearOverride() restores auto-detection. Either way every cached bitmap is released.
        internal static void SetDirectoryOverride(string directory) {
            lock (Gate) {
                directoryOverride = directory;
                overrideActive = true;
                Missing.Clear();
            }
            Cache.Clear();
        }

        internal static void ClearOverride() {
            lock (Gate) {
                directoryOverride = null;
                overrideActive = false;
                probed = false;
                located = null;
                Missing.Clear();
            }
            Cache.Clear();
        }

        internal static string Directory {
            get {
                lock (Gate) {
                    if (overrideActive) return IsAssetDirectory(directoryOverride) ? directoryOverride : null;
                    if (!probed) {
                        located = Locate(AppDomain.CurrentDomain.BaseDirectory);
                        probed = true;
                    }
                    return located;
                }
            }
        }

        // Packaged layout first (<app>\plugins\<plugin>\MyFinderSkinWidget.exe -> <app>\assets\ui-v2),
        // then a short upward walk for the repository dev/test layout (dist\ -> repo\assets\ui-v2).
        internal static string Locate(string startDir) {
            if (String.IsNullOrWhiteSpace(startDir)) return null;
            try {
                string start = Path.GetFullPath(startDir);
                string packaged = Path.GetFullPath(Path.Combine(Path.Combine(Path.Combine(start, ".."), ".."), Path.Combine("assets", FolderName)));
                if (IsAssetDirectory(packaged)) return packaged;
                string dir = start;
                for (int depth = 0; depth < 6 && !String.IsNullOrEmpty(dir); depth++) {
                    string candidate = Path.Combine(dir, Path.Combine("assets", FolderName));
                    if (IsAssetDirectory(candidate)) return candidate;
                    dir = Path.GetDirectoryName(dir);
                }
            } catch (Exception ex) {
                Debug.WriteLine("UiV2Assets.Locate: " + ex.GetType().Name);
            }
            return null;
        }

        static bool IsAssetDirectory(string dir) {
            return !String.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir);
        }

        internal static bool Has(string stem) { return TryGet(stem) != null; }

        // The returned image belongs to the cache: use it within the current paint and never dispose it.
        internal static Image TryGet(string stem) {
            if (String.IsNullOrEmpty(stem)) return null;
            string dir = Directory;
            if (dir == null) return null;
            lock (Gate) {
                if (Missing.Contains(stem)) return null;
            }
            Image hit = Cache.TryGet(stem);
            if (hit != null) return hit;
            Bitmap loaded = Load(dir, stem);
            if (loaded == null) {
                lock (Gate) Missing.Add(stem);
                return null;
            }
            lock (Gate) loads++;
            Cache.Add(stem, loaded);
            return Cache.TryGet(stem);
        }

        static bool Acceptable(string path) {
            try {
                if (!File.Exists(path)) return false;
                long length = new FileInfo(path).Length;
                return length > 0 && length <= MaxAssetFileBytes;
            } catch (Exception ex) {
                Debug.WriteLine("UiV2Assets.Acceptable: " + ex.GetType().Name);
                return false;
            }
        }

        static Bitmap Load(string dir, string stem) {
            try {
                string png = Path.Combine(dir, stem + ".png");
                string jpg = Path.Combine(dir, stem + ".jpg");
                string alpha = Path.Combine(dir, stem + ".alpha.png");
                if (Acceptable(png)) return ShellAssetCache.LoadFile(png);
                if (Acceptable(jpg) && Acceptable(alpha)) return ShellAssetCache.LoadJpegWithAlpha(jpg, alpha);
            } catch (Exception ex) {
                SkinPluginContext.LogPluginError("ui_v2_asset_" + stem, ex);
            }
            return null;
        }
    }

    // One photographic shell from assets/ui-v2: its stem, @2x pixel size and the cavities (also in @2x pixels)
    // that live content is laid into. Cavity order is fixed per family (see ShellCatalog constants).
    internal sealed class ShellSpec {
        internal readonly string Stem;
        internal readonly Size Source;
        internal readonly Rectangle[] Cavities;
        // P4 only: the flap faces are dark, so the digits are light.
        internal readonly bool DarkFaces;

        internal ShellSpec(string stem, int width, int height, bool darkFaces, params Rectangle[] cavities) {
            Stem = stem;
            Source = new Size(width, height);
            DarkFaces = darkFaces;
            Cavities = cavities ?? new Rectangle[0];
        }

        internal float Aspect { get { return Source.Width / (float)Math.Max(1, Source.Height); } }

        internal RectangleF Map(Rectangle source, RectangleF dest) {
            float sx = dest.Width / Math.Max(1, Source.Width), sy = dest.Height / Math.Max(1, Source.Height);
            return new RectangleF(dest.X + source.X * sx, dest.Y + source.Y * sy, source.Width * sx, source.Height * sy);
        }

        internal RectangleF Cavity(int index, RectangleF dest) {
            if (index < 0 || index >= Cavities.Length) return RectangleF.Empty;
            return Map(Cavities[index], dest);
        }

        // Largest rectangle with the shell's own aspect inside bounds: top-aligned, horizontally centred.
        internal RectangleF FitInto(RectangleF bounds) {
            float w = bounds.Width, h = w / Aspect;
            if (h > bounds.Height) {
                h = bounds.Height;
                w = h * Aspect;
            }
            return new RectangleF(bounds.X + (bounds.Width - w) / 2f, bounds.Y, w, h);
        }
    }

    // Tier -> shell mapping for every v2.3 surface. tierRank: 1 supporter, 2 coffee, 3 founder (a trial
    // previews the founder material); 0 (free) has no shell and always draws the vector chassis.
    internal static class ShellCatalog {
        // P6 mode 1: round output switch, display, speaker mute, microphone mute, fader slot.
        internal const int ConsoleCircle = 0, ConsoleDisplay = 1, ConsoleSpeaker = 2, ConsoleMic = 3, ConsoleSlot = 4;
        internal const int ClockWindow = 4;
        internal const int PedestalUpper = 0, PedestalLower = 1;
        internal const int PopStage = 0, PopPanel = 1;

        static Rectangle R(int x, int y, int w, int h) { return new Rectangle(x, y, w, h); }

        static readonly ShellSpec[] Consoles = {
            new ShellSpec("p6-console-5cav-c1-silver-2x", 608, 207, false, R(34, 33, 139, 139), R(204, 35, 190, 73), R(412, 35, 73, 73), R(500, 35, 73, 73), R(215, 152, 347, 9)),
            new ShellSpec("p6-console-5cav-c2-walnut-2x", 608, 247, false, R(57, 57, 131, 131), R(225, 58, 161, 64), R(411, 58, 62, 64), R(490, 58, 62, 64), R(223, 167, 331, 11)),
            new ShellSpec("p6-console-5cav-c3-obsidian-2x", 608, 246, false, R(46, 47, 151, 151), R(231, 60, 164, 67), R(416, 62, 65, 64), R(498, 62, 65, 64), R(232, 170, 323, 9))
        };

        static readonly ShellSpec[] Clocks = {
            new ShellSpec("p4-chassis-r3-leica-2x", 680, 407, false, R(113, 77, 89, 90), R(212, 77, 95, 90), R(354, 77, 90, 90), R(453, 77, 95, 90), R(102, 252, 453, 77)),
            new ShellSpec("p4-chassis-r1-walnut-2x", 680, 461, true, R(99, 79, 104, 124), R(206, 79, 104, 124), R(349, 79, 104, 124), R(456, 79, 104, 124), R(92, 281, 477, 89)),
            new ShellSpec("p4-chassis-r2-obsidian-2x", 680, 469, true, R(78, 70, 110, 150), R(196, 70, 110, 150), R(352, 70, 110, 150), R(470, 70, 110, 150), R(80, 288, 520, 84))
        };

        static readonly ShellSpec[] Pedestals = {
            new ShellSpec("p5-cardframe-s1-titanium-2x", 472, 538, false, R(35, 36, 401, 320), R(39, 378, 396, 120)),
            new ShellSpec("p5-cardframe-g1-walnut-2x", 472, 605, false, R(48, 49, 375, 341), R(49, 435, 375, 119)),
            new ShellSpec("p5-cardframe-g2-obsidian-2x", 472, 553, false, R(38, 38, 396, 353), R(38, 418, 396, 97))
        };

        static readonly ShellSpec[] Pops = {
            new ShellSpec("p2-pop-s1-titanium-2x", 680, 221, false, R(26, 27, 167, 166), R(220, 27, 434, 167)),
            new ShellSpec("p2-pop-g1-walnut-2x", 680, 210, false, R(25, 25, 160, 159), R(213, 25, 441, 160)),
            new ShellSpec("p2-pop-g2-obsidian-2x", 680, 234, false, R(38, 40, 160, 157), R(242, 37, 399, 160))
        };

        static readonly ShellSpec[] Tws = {
            new ShellSpec("p2-tws-s1-titanium-2x", 712, 275, false, R(31, 30, 213, 214), R(267, 30, 414, 215)),
            new ShellSpec("p2-tws-g1-walnut-2x", 712, 284, false, R(37, 37, 207, 209), R(280, 37, 394, 209)),
            new ShellSpec("p2-tws-g2-obsidian-2x", 712, 296, false, R(42, 44, 199, 207), R(269, 43, 400, 210))
        };

        internal static readonly string[] PetIds = { "slime", "panda", "crab", "dino", "felikit", "drakling" };

        static ShellSpec Pick(ShellSpec[] family, int tierRank) {
            if (tierRank <= 0) return null;
            return family[Math.Min(3, tierRank) - 1];
        }

        internal static ShellSpec ConsoleFor(int tierRank) { return Pick(Consoles, tierRank); }
        internal static ShellSpec ClockFor(int tierRank) { return Pick(Clocks, tierRank); }
        internal static ShellSpec PedestalFor(int tierRank) { return Pick(Pedestals, tierRank); }
        internal static ShellSpec AirPopFor(int tierRank, bool tws) { return Pick(tws ? Tws : Pops, tierRank); }

        // The spec when its bitmap can actually be drawn right now, otherwise null (vector fallback).
        internal static ShellSpec Available(ShellSpec spec) {
            return spec != null && UiV2Assets.Has(spec.Stem) ? spec : null;
        }

        internal static string BadgeStem(int tierRank) {
            if (tierRank <= 0) return null;
            if (tierRank == 1) return "b1-titanium-18-supporter-2x";
            return tierRank == 2 ? "b1-titanium-18-coffee_tier-2x" : "b1-titanium-18-founder-2x";
        }

        internal static string PetSheetStem(int character) {
            if (character < 0 || character >= PetIds.Length) return null;
            return "p7-pet-" + PetIds[character] + "-voxel64-sheet";
        }

        // Tier rank from the Air-Pop payload's tier string (trial previews founder).
        internal static int RankForTier(string tier) {
            string t = (tier ?? "").Trim().ToLowerInvariant();
            if (t == "founder" || t == "trial") return 3;
            if (t == "coffee") return 2;
            return t == "supporter" ? 1 : 0;
        }

        // Draws the shell into dest. Night dims the photograph a little so it sits with night chassis
        // colours; high contrast adds one solid outline. Returns false (nothing drawn) when unavailable.
        internal static bool Draw(Graphics g, ShellSpec spec, RectangleF dest, PluginAppearance look) {
            if (g == null || spec == null || dest.Width <= 1f || dest.Height <= 1f) return false;
            Image image = UiV2Assets.TryGet(spec.Stem);
            if (image == null) return false;
            GraphicsState state = g.Save();
            try {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                using (var attrs = new ImageAttributes()) {
                    attrs.SetWrapMode(WrapMode.TileFlipXY);
                    if (look.Dark && !look.HighContrast) {
                        const float k = 0.84f;
                        attrs.SetColorMatrix(new ColorMatrix(new[] {
                            new float[] { k, 0, 0, 0, 0 }, new float[] { 0, k, 0, 0, 0 }, new float[] { 0, 0, k, 0, 0 },
                            new float[] { 0, 0, 0, 1, 0 }, new float[] { 0, 0, 0, 0, 1 } }));
                    }
                    g.DrawImage(image, new[] { new PointF(dest.X, dest.Y), new PointF(dest.Right, dest.Y), new PointF(dest.X, dest.Bottom) },
                        new RectangleF(0, 0, image.Width, image.Height), GraphicsUnit.Pixel, attrs);
                }
                if (look.HighContrast) {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var path = CompanionMaterial.Round(RectangleF.Inflate(dest, -1f, -1f), Math.Min(dest.Width, dest.Height) * 0.06f)) {
                        CompanionMaterial.ContrastOutline(g, path, look.Dark);
                    }
                }
            } finally {
                g.Restore(state);
            }
            return true;
        }

        // The titanium tier badge (36 px source, 18 px unless given) in the top-right or top-left corner of a shell.
        internal static void DrawBadge(Graphics g, int tierRank, RectangleF shell, float inset) {
            DrawBadge(g, tierRank, shell, inset, false);
        }

        internal static void DrawBadge(Graphics g, int tierRank, RectangleF shell, float inset, bool topLeft, float badgeSize = 18f) {
            Image badge = UiV2Assets.TryGet(BadgeStem(tierRank));
            if (g == null || badge == null) return;
            GraphicsState state = g.Save();
            try {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float x = topLeft ? shell.X + inset : shell.Right - inset - badgeSize;
                g.DrawImage(badge, new RectangleF(x, shell.Y + inset, badgeSize, badgeSize), new RectangleF(0, 0, badge.Width, badge.Height), GraphicsUnit.Pixel);
            } finally {
                g.Restore(state);
            }
        }

        // Uniform scale that fits (contain) or fills (cover) canonical inside target, centred.
        internal static Matrix FitMatrix(RectangleF canonical, RectangleF target, bool cover) {
            float sx = target.Width / Math.Max(0.01f, canonical.Width), sy = target.Height / Math.Max(0.01f, canonical.Height);
            float s = cover ? Math.Max(sx, sy) : Math.Min(sx, sy);
            float ox = target.X + (target.Width - canonical.Width * s) / 2f - canonical.X * s;
            float oy = target.Y + (target.Height - canonical.Height * s) / 2f - canonical.Y * s;
            return new Matrix(s, 0f, 0f, s, ox, oy);
        }

        // Where a canonical rectangle lands under FitMatrix(canonical -> target, contain).
        internal static RectangleF FitRect(RectangleF canonical, RectangleF target) {
            float s = Math.Min(target.Width / Math.Max(0.01f, canonical.Width), target.Height / Math.Max(0.01f, canonical.Height));
            float w = canonical.Width * s, h = canonical.Height * s;
            return new RectangleF(target.X + (target.Width - w) / 2f, target.Y + (target.Height - h) / 2f, w, h);
        }

        // Runs paint with canonical coordinates mapped onto target (composed with the current transform).
        internal static void PaintMapped(Graphics g, RectangleF canonical, RectangleF target, bool cover, Action<Graphics> paint) {
            GraphicsState state = g.Save();
            try {
                using (Matrix m = FitMatrix(canonical, target, cover)) g.MultiplyTransform(m, MatrixOrder.Prepend);
                paint(g);
            } finally {
                g.Restore(state);
            }
        }
    }
}
