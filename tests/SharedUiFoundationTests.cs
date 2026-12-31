using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;
using MyFinder.SharedUi;

// Standalone tests for scripts/src/Shared (v2.3 shared zero-DLL UI foundation).
// Compile (C# 5, .NET Framework 4.x csc.exe) together with scripts/src/Shared/*.cs:
//   csc /nologo /target:exe /platform:x64 /optimize+ /main:SharedUiFoundationTests
//       /reference:System.Windows.Forms.dll /reference:System.Drawing.dll
//       /out:<temp>\SharedUiFoundationTests.exe scripts\src\Shared\*.cs tests\SharedUiFoundationTests.cs
// Run:  SharedUiFoundationTests.exe <repo root>
internal static class SharedUiFoundationTests {
    const uint GrGdiObjects = 0;
    const uint GrUserObjects = 1;
    const long UiV2BudgetBytes = 1150000L;
    const int ExpectedUiV2Assets = 58;

    [DllImport("user32.dll")]
    static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);

    static int passed;
    static int failed;
    static readonly List<string> Failures = new List<string>();
    static string repoRoot;

    static void Check(bool condition, string name) {
        if (condition) {
            passed++;
        } else {
            failed++;
            Failures.Add(name);
            Console.WriteLine("FAIL: " + name);
        }
    }

    [STAThread]
    static int Main(string[] args) {
        repoRoot = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
        var sections = new List<KeyValuePair<string, Action>>();
        sections.Add(new KeyValuePair<string, Action>("ThemeTokens6", TestThemes));
        sections.Add(new KeyValuePair<string, Action>("VectorIconRegistry", TestIcons));
        sections.Add(new KeyValuePair<string, Action>("ThreeSlicePainter", TestThreeSlice));
        sections.Add(new KeyValuePair<string, Action>("ShellAssetCache", TestShellCache));
        sections.Add(new KeyValuePair<string, Action>("NoActivateMenuHost", TestMenuHost));
        sections.Add(new KeyValuePair<string, Action>("MotionPolicy", TestMotionPolicy));
        sections.Add(new KeyValuePair<string, Action>("UiV2Assets", TestAssets));
        sections.Add(new KeyValuePair<string, Action>("StudioShellAndSettings", TestStudioShellAndSettings));
        foreach (KeyValuePair<string, Action> s in sections) {
            int before = passed + failed;
            try {
                s.Value();
            } catch (Exception ex) {
                Check(false, s.Key + " threw " + ex.GetType().Name + ": " + ex.Message);
            }
            Console.WriteLine("  " + s.Key + ": " + (passed + failed - before) + " checks");
        }
        Console.WriteLine("SharedUiFoundationTests: " + passed + " passed, " + failed + " failed, " + (passed + failed) + " total");
        return failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ ThemeTokens6
    static void TestThemes() {
        Check(ThemeTokens6.Count == 6, "six frozen themes");
        Check(ThemeTokens6.All.Count == 12, "6 themes x Day/Night = 12 token sets");
        string[] expected = { "nordic", "mica", "leica", "neumorphic", "nothing", "retro" };
        for (int i = 0; i < expected.Length; i++) Check(ThemeTokens6.Keys[i] == expected[i], "theme order " + expected[i]);
        double minInk = 99.0;
        string minInkName = "";
        foreach (string key in ThemeTokens6.Keys) {
            foreach (ThemeTone tone in new[] { ThemeTone.Day, ThemeTone.Night }) {
                ThemeTokenSet t = ThemeTokens6.Get(key, tone);
                string name = key + "/" + tone;
                Check(t != null && t.Key == key && t.Tone == tone, name + " resolves");
                bool allColors = true;
                for (int c = 0; c < (int)ThemeColor.Count; c++) {
                    Color col = t[(ThemeColor)c];
                    if (col.IsEmpty) allColors = false;
                }
                Check(allColors, name + " all " + (int)ThemeColor.Count + " colour slots resolve");
                bool metricsOk = true;
                for (int m = 0; m < (int)ThemeMetric.Count; m++) {
                    float v = t[(ThemeMetric)m];
                    if (v < 0f || v > 64f || float.IsNaN(v)) metricsOk = false;
                }
                Check(metricsOk, name + " metrics in range");
                Check(t.Ink.A == 255 && t.SubInk.A == 255 && t.Accent.A == 255, name + " ink/sub/accent opaque");
                Check(t.Metric(ThemeMetric.CardRadius, 1.5f) == t[ThemeMetric.CardRadius] * 1.5f, name + " DPI-scaled metric");
                double inkSurface = ThemeTokens6.ContrastRatio(t.Ink, t.OpaqueSurface);
                double inkWindow = ThemeTokens6.ContrastRatio(t.Ink, t.OpaqueWindow);
                double subSurface = ThemeTokens6.ContrastRatio(t.SubInk, t.OpaqueSurface);
                if (inkSurface < minInk) { minInk = inkSurface; minInkName = name; }
                Check(inkSurface >= 4.5, name + " primary text on surface >= 4.5:1 (" + inkSurface.ToString("0.00") + ")");
                Check(inkWindow >= 4.5, name + " primary text on window >= 4.5:1 (" + inkWindow.ToString("0.00") + ")");
                Check(subSurface >= 4.5, name + " secondary text on surface >= 4.5:1 (" + subSurface.ToString("0.00") + ")");
                Check(t.IsNight == (tone == ThemeTone.Night), name + " tone flag");
                Check(ReferenceEquals(ThemeTokens6.Get(key.ToUpperInvariant(), tone == ThemeTone.Night), t), name + " case-insensitive lookup");
            }
        }
        Console.WriteLine("    min primary text contrast: " + minInk.ToString("0.00") + ":1 (" + minInkName + ")");

        // Tier entitlements: 3 free / 3 donor.
        int free = 0, donor = 0;
        foreach (string key in ThemeTokens6.Keys) {
            if (ThemeTokens6.TierOf(key) == ThemeTier.Free) free++; else donor++;
        }
        Check(free == 3 && donor == 3, "3 free + 3 donor themes");
        foreach (string key in new[] { "nordic", "mica", "leica" }) {
            Check(ThemeTokens6.TierOf(key) == ThemeTier.Free && ThemeTokens6.IsEntitled(key, false), key + " free + entitled without donation");
        }
        foreach (string key in new[] { "neumorphic", "nothing", "retro" }) {
            Check(ThemeTokens6.TierOf(key) == ThemeTier.Donor, key + " donor tier");
            Check(!ThemeTokens6.IsEntitled(key, false) && ThemeTokens6.IsEntitled(key, true), key + " requires donor entitlement");
            Check(ThemeTokens6.ResolveEntitled(key, false) == "nordic" && ThemeTokens6.ResolveEntitled(key, true) == key, key + " entitlement fallback");
        }
        Check(ThemeTokens6.Get("retro", false).Tier == ThemeTier.Donor, "token set exposes tier");

        // Legacy 5 -> 6 migration.
        string[] legacy = { "ocean", "native", "amber", "mist", "graphite" };
        string[] target = { "nordic", "mica", "leica", "mica", "nordic" };
        for (int i = 0; i < legacy.Length; i++) {
            string a = ThemeTokens6.MigrateLegacy(legacy[i]);
            string b = ThemeTokens6.MigrateLegacy(" " + legacy[i].ToUpperInvariant() + " ");
            Check(a == target[i] && b == target[i], "legacy " + legacy[i] + " -> " + target[i]);
            Check(ThemeTokens6.Normalize(legacy[i]) == target[i], "Normalize legacy " + legacy[i]);
            Check(ThemeTokens6.TierOf(a) == ThemeTier.Free, "legacy " + legacy[i] + " never lands on a donor theme");
            Check(ThemeTokens6.IsLegacyKey(legacy[i]), "IsLegacyKey " + legacy[i]);
        }
        Check(ThemeTokens6.MigrateLegacy(null) == "nordic", "legacy null -> nordic");
        Check(ThemeTokens6.MigrateLegacy("") == "nordic", "legacy empty -> nordic");
        Check(ThemeTokens6.MigrateLegacy("solarized") == "nordic", "legacy unknown -> nordic");
        Check(ThemeTokens6.Normalize("high-contrast") == "nordic", "Normalize unknown -> nordic");
        foreach (string key in ThemeTokens6.Keys) Check(ThemeTokens6.MigrateLegacy(key) == key, "current key passes through: " + key);
        Check(!ThemeTokens6.IsKnown("ocean") && ThemeTokens6.IsKnown("Retro"), "IsKnown current vs legacy");

        // WCAG helper sanity.
        Check(Math.Abs(ThemeTokens6.ContrastRatio(Color.Black, Color.White) - 21.0) < 0.01, "contrast black/white = 21");
        Check(Math.Abs(ThemeTokens6.ContrastRatio(Color.Gray, Color.Gray) - 1.0) < 1e-9, "contrast same colour = 1");
        Check(Math.Abs(ThemeTokens6.RelativeLuminance(Color.White) - 1.0) < 1e-9, "white luminance = 1");
        Check(ThemeTokens6.MeetsAa(Color.FromArgb(0x59, 0x59, 0x59), Color.White), "#595959 on white passes AA");
        Check(!ThemeTokens6.MeetsAa(Color.FromArgb(0x99, 0x99, 0x99), Color.White), "#999 on white fails AA");
        Check(ThemeTokens6.BestInk(Color.White, Color.Black, Color.White) == Color.Black, "BestInk on white");

        // Gradients: mica/leica/neumorphic gradients retained; nordic is flat.
        Check(ThemeTokens6.GradientCount >= 40, "gradient tokens retained (" + ThemeTokens6.GradientCount + ")");
        Check(ThemeTokens6.Get("mica", false).GradientOf(ThemeColor.WindowBackground) != null, "mica day window gradient");
        Check(ThemeTokens6.Get("nordic", false).GradientOf(ThemeColor.WindowBackground) == null, "nordic flat window");
        // Spot-check frozen S1-v2 values.
        Check(ThemeTokens6.Get("nordic", false).Ink.ToArgb() == unchecked((int)0xFF141A23), "S1 nordic day --ink #141A23");
        Check(ThemeTokens6.Get("retro", false).Window.ToArgb() == unchecked((int)0xFFE3E7E6), "S1 retro day --win-bg #E3E7E6 (canonical over P1 #e3e6e4)");
        Check(ThemeTokens6.Get("nothing", true).Accent.ToArgb() == unchecked((int)0xFFFF5538), "S1 nothing night --accent #FF5538");
        Check(ThemeTokens6.Get("leica", false)[ThemeMetric.CardRadius] == 8f, "S1 leica --card-radius 8px");
    }

    // ------------------------------------------------------------------ VectorIconRegistry
    static int CountInk(Bitmap bmp, out long alphaSum) {
        int n = 0;
        alphaSum = 0;
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try {
            var row = new byte[rect.Width * 4];
            for (int y = 0; y < rect.Height; y++) {
                Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                for (int i = 3; i < row.Length; i += 4) {
                    if (row[i] != 0) { n++; alphaSum += row[i]; }
                }
            }
        } finally {
            bmp.UnlockBits(data);
        }
        return n;
    }

    static void TestIcons() {
        Check(VectorIconRegistry.Count == 60, "60 icons registered (" + VectorIconRegistry.Count + ")");
        Check(VectorIconRegistry.IdsIn(IconCategory.Ui).Count == 20, "ui = 20");
        Check(VectorIconRegistry.IdsIn(IconCategory.Hardware).Count == 18, "hw = 18");
        Check(VectorIconRegistry.IdsIn(IconCategory.Rail).Count == 10, "rail = 10");
        Check(VectorIconRegistry.IdsIn(IconCategory.System).Count == 12, "sys = 12");
        string[] d1 = {
            "sun", "moon", "theme-auto", "search", "close", "refresh", "copy", "check", "check-circle", "alert-circle",
            "info-circle", "eye", "eye-off", "pin", "pin-filled", "plus", "more", "grip", "lock", "unlock",
            "mouse", "keyboard", "headset", "earbuds", "gamepad", "speaker", "speaker-off", "mic", "mic-off", "output-switch",
            "phone", "bolt", "power", "dongle-24g", "bluetooth", "usb-c", "battery-ok", "battery-low",
            "rail-devices", "rail-scenes", "rail-studio", "rail-look", "rail-place", "rail-taskbar", "rail-plugins", "rail-remind", "rail-diagnostics", "rail-settings",
            "monitor", "gpu", "cpu", "pc-case", "dock", "lightbar", "audio-interface", "mixer", "window", "download", "chevron-right", "back"
        };
        Check(d1.Length == 60, "D1 id list has 60 entries");
        foreach (string id in d1) Check(VectorIconRegistry.Contains(id), "D1 icon present: " + id);
        Check(!VectorIconRegistry.Contains("emoji-star") && !VectorIconRegistry.Contains(null), "unknown ids rejected");
        Check(VectorIconRegistry.ForDeviceKind("Controller") == "gamepad" && VectorIconRegistry.ForDeviceKind("tws") == "earbuds" && VectorIconRegistry.ForDeviceKind("toaster") == null, "device kind mapping");

        using (var bmp = new Bitmap(40, 40, PixelFormat.Format32bppArgb))
        using (Graphics g = Graphics.FromImage(bmp)) {
            Check(!VectorIconRegistry.Draw(g, "nope", new RectangleF(0, 0, 40, 40), Color.Black, IconRenderMode.Outline), "Draw unknown -> false");
            Check(!VectorIconRegistry.Draw(g, "sun", new RectangleF(0, 0, 0, 40), Color.Black, IconRenderMode.Outline), "Draw empty bounds -> false");
            foreach (string id in VectorIconRegistry.Ids) {
                long outlineAlpha, duoAlpha;
                g.Clear(Color.Transparent);
                bool ok1 = VectorIconRegistry.Draw(g, id, new RectangleF(0, 0, 40, 40), Color.FromArgb(255, 20, 26, 35), IconRenderMode.Outline);
                int outline = CountInk(bmp, out outlineAlpha);
                g.Clear(Color.Transparent);
                bool ok2 = VectorIconRegistry.Draw(g, id, new RectangleF(0, 0, 40, 40), Color.FromArgb(255, 20, 26, 35), IconRenderMode.Duotone);
                int duo = CountInk(bmp, out duoAlpha);
                Check(ok1 && outline > 20, "outline renders pixels: " + id + " (" + outline + ")");
                Check(ok2 && duo > 20, "duotone renders pixels: " + id + " (" + duo + ")");
                Check(duoAlpha >= outlineAlpha, "duotone >= outline ink: " + id);
                using (var path = VectorIconRegistry.BuildPath(id, new RectangleF(0, 0, 20, 20))) {
                    RectangleF b = path.GetBounds();
                    Check(b.Width > 0 && b.Height > 0 && b.Left >= 0.5f && b.Right <= 19.5f && b.Top >= 0.5f && b.Bottom <= 19.5f, "geometry inside 20x20 grid: " + id);
                }
            }
        }
        foreach (string id in new[] { "gamepad", "earbuds", "speaker", "mic", "bolt", "sun", "moon" }) {
            using (Bitmap r = VectorIconRegistry.Render(id, 14, Color.White, IconRenderMode.Duotone)) {
                long a;
                Check(r.Width == 14 && CountInk(r, out a) > 0, "Render 14px: " + id);
            }
        }

        // GDI leak gate: 500 rounds x 60 icons x 2 modes after warm-up.
        IntPtr proc = Process.GetCurrentProcess().Handle;
        // Meter sanity: a real HFONT must move the GDI counter, proving the probe is live.
        uint meter0 = GetGuiResources(proc, GrGdiObjects);
        using (var font = new Font("Segoe UI", 9f)) {
            IntPtr hfont = font.ToHfont();
            uint meter1 = GetGuiResources(proc, GrGdiObjects);
            DeleteObject(hfont);
            uint meter2 = GetGuiResources(proc, GrGdiObjects);
            Check(meter1 > meter0 && meter2 == meter0, "GetGuiResources GDI meter is live (" + meter0 + " -> " + meter1 + " -> " + meter2 + ")");
        }
        Action<int> loop = delegate(int rounds) {
            for (int r = 0; r < rounds; r++) {
                using (var bmp = new Bitmap(24, 24, PixelFormat.Format32bppPArgb))
                using (Graphics g = Graphics.FromImage(bmp)) {
                    foreach (string id in VectorIconRegistry.Ids) {
                        VectorIconRegistry.Draw(g, id, new RectangleF(2, 2, 20, 20), Color.Black, IconRenderMode.Outline);
                        VectorIconRegistry.Draw(g, id, new RectangleF(2, 2, 20, 20), Color.Black, IconRenderMode.Duotone);
                    }
                }
            }
        };
        loop(20);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        uint gdi0 = GetGuiResources(proc, GrGdiObjects);
        uint user0 = GetGuiResources(proc, GrUserObjects);
        var sw = Stopwatch.StartNew();
        loop(500);
        sw.Stop();
        uint gdiNoGc = GetGuiResources(proc, GrGdiObjects);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        uint gdi1 = GetGuiResources(proc, GrGdiObjects);
        uint user1 = GetGuiResources(proc, GrUserObjects);
        int gdiDelta = (int)gdi1 - (int)gdi0;
        int gdiDeltaNoGc = (int)gdiNoGc - (int)gdi0;
        int userDelta = (int)user1 - (int)user0;
        Console.WriteLine("    GDI leak gate: 500 rounds x 120 draws in " + sw.ElapsedMilliseconds + " ms; GDI " + gdi0 + " -> " + gdi1 + " (delta " + gdiDelta + ", pre-GC delta " + gdiDeltaNoGc + "), USER delta " + userDelta);
        Check(gdiDeltaNoGc <= 0, "no GDI handle growth before GC (delta " + gdiDeltaNoGc + ")");
        Check(gdiDelta <= 0, "GDI handle delta <= 0 after 500 rounds (" + gdiDelta + ")");
        Check(userDelta <= 0, "USER handle delta <= 0 after 500 rounds (" + userDelta + ")");
    }

    // ------------------------------------------------------------------ ThreeSlicePainter
    static string UiV2Dir { get { return Path.Combine(repoRoot, "assets", "ui-v2"); } }

    static void TestThreeSlice() {
        var spec = new ThreeSliceSpec(193, 64);
        var src = new Size(512, 112);
        ThreeSlicePainter.Layout wide = ThreeSlicePainter.ComputeLayout(src, spec, new Rectangle(10, 5, 900, 56));
        Check(wide.LeftDest.Width == 97 && wide.RightDest.Width == 32, "caps keep aspect at half height (97/32)");
        Check(wide.LeftDest.Width + wide.MidDest.Width + wide.RightDest.Width == 900, "layout covers full width");
        Check(wide.MidDest.Left == wide.LeftDest.Right && wide.RightDest.Left == wide.MidDest.Right, "layout is gap/overlap free");
        ThreeSlicePainter.Layout narrow = ThreeSlicePainter.ComputeLayout(src, spec, new Rectangle(0, 0, 100, 112));
        Check(narrow.LeftDest.Width + narrow.RightDest.Width == 100 && narrow.MidDest.Width == 0, "narrow dest squeezes caps without overlap");
        Check(narrow.LeftDest.Width > narrow.RightDest.Width, "narrow squeeze keeps cap proportion");
        ThreeSlicePainter.Layout hiDpi = ThreeSlicePainter.ComputeLayout(src, spec, new Rectangle(0, 0, 1200, 168));
        Check(hiDpi.LeftDest.Width == 290 && hiDpi.RightDest.Width == 96, "150% DPI caps scale uniformly (290/96)");
        ThreeSlicePainter.Layout leftOnly = ThreeSlicePainter.ComputeLayout(src, new ThreeSliceSpec(193, 0), new Rectangle(0, 0, 50, 112));
        Check(leftOnly.LeftDest.Width == 50 && leftOnly.RightDest.Width == 0, "left-only cap clamps to dest");

        Bitmap shell = null;
        try {
            shell = ShellAssetCache.LoadUiV2(UiV2Dir, "p1-bar-s1-titanium-2x");
            Check(shell.Width == 512 && shell.Height == 112, "P1 bar-s1 shell loads (512x112)");
            int draws = 0;
            bool threw = false;
            int[] widths = { 1, 10, 60, 100, 160, 257, 300, 512, 640, 900, 1600 };
            int[] heights = { 28, 56, 84, 112, 168 };
            foreach (int h in heights) {
                foreach (int w in widths) {
                    foreach (int feather in new[] { 0, 4 }) {
                        foreach (ThreeSliceMidMode mode in new[] { ThreeSliceMidMode.Stretch, ThreeSliceMidMode.Tile }) {
                            try {
                                using (var target = new Bitmap(w + 8, h + 8, PixelFormat.Format32bppPArgb))
                                using (Graphics g = Graphics.FromImage(target)) {
                                    var s = new ThreeSliceSpec(193, 64);
                                    s.FeatherPx = feather;
                                    s.MidMode = mode;
                                    if (mode == ThreeSliceMidMode.Tile) { s.MidX = 260; s.MidWidth = 72; }
                                    ThreeSlicePainter.Draw(g, shell, new Rectangle(4, 4, w, h), s);
                                    draws++;
                                }
                            } catch (Exception ex) {
                                threw = true;
                                Console.WriteLine("    3-slice draw failed w=" + w + " h=" + h + ": " + ex.Message);
                            }
                        }
                    }
                }
            }
            Check(!threw && draws == widths.Length * heights.Length * 4, "3-slice draws " + draws + " width/height/feather/mode variants without exception");
            using (var target = new Bitmap(900, 56, PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(target)) {
                g.Clear(Color.Transparent);
                var s = new ThreeSliceSpec(193, 64);
                s.FeatherPx = 3;
                ThreeSlicePainter.Draw(g, shell, new Rectangle(0, 0, 900, 56), s);
                int maxMidAlpha = 0;
                for (int y = 0; y < 56; y++) maxMidAlpha = Math.Max(maxMidAlpha, target.GetPixel(450, y).A);
                Color corner = target.GetPixel(0, 0);
                Color farRight = target.GetPixel(899, 0);
                Check(maxMidAlpha > 200, "stretched middle column renders opaque shell rim (max A=" + maxMidAlpha + ")");
                Check(corner.A == 0 && farRight.A == 0, "caps keep transparent outer corners");
            }
            ThreeSlicePainter.Draw(null, shell, new Rectangle(0, 0, 10, 10), spec);
            Check(true, "null graphics is a no-op");
        } finally {
            if (shell != null) shell.Dispose();
        }
    }

    static bool IsDisposedBitmap(Bitmap b) {
        try {
            int w = b.Width;
            return w < 0;
        } catch (ArgumentException) {
            return true;
        }
    }

    static void TestShellCache() {
        var created = new List<Bitmap>();
        Func<int, Bitmap> make = delegate(int size) {
            var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            created.Add(b);
            return b;
        };
        using (var cache = new ShellAssetCache(3)) {
            cache.Add("a", make(8));
            cache.Add("b", make(8));
            cache.Add("c", make(8));
            Check(cache.TryGet("a") != null, "LRU touch a");
            cache.Add("d", make(8));
            Check(cache.Count == 3 && !cache.Contains("b") && cache.Contains("a"), "LRU evicts least recently used (b)");
            Check(IsDisposedBitmap(created[1]), "evicted bitmap disposed");
            Check(!IsDisposedBitmap(created[0]), "retained bitmap alive");
            cache.Add("e", make(8));
            Check(!cache.Contains("c") && IsDisposedBitmap(created[2]), "second eviction disposes c");
            Check(cache.EvictedCount == 2 && cache.DisposedCount == 2, "eviction counters (2/2)");
            Bitmap replacement = make(8);
            cache.Add("a", replacement);
            Check(IsDisposedBitmap(created[0]) && ReferenceEquals(cache.TryGet("a"), replacement), "replacing a key disposes the old image");
            int loads = 0;
            Image x1 = cache.GetOrAdd("x", delegate { loads++; return make(4); });
            Image x2 = cache.GetOrAdd("x", delegate { loads++; return make(4); });
            Check(loads == 1 && ReferenceEquals(x1, x2), "GetOrAdd loads once");
            Check(cache.Remove("x") && !cache.Contains("x"), "Remove");
            Check(cache.TotalBytes == cache.Count * 8 * 8 * 4, "byte accounting");
        }
        int alive = 0;
        foreach (Bitmap b in created) if (!IsDisposedBitmap(b)) alive++;
        Check(alive == 0, "Dispose() releases every cached bitmap (" + alive + " alive)");
        var disposedCache = new ShellAssetCache(2);
        disposedCache.Dispose();
        bool threw = false;
        try { disposedCache.TryGet("a"); } catch (ObjectDisposedException) { threw = true; }
        Check(threw, "TryGet after Dispose throws ObjectDisposedException");
        disposedCache.Dispose();
        Check(true, "double Dispose is safe");

        using (var budget = new ShellAssetCache(10, 64L * 64L * 4L * 2L)) {
            var big = new List<Bitmap>();
            for (int i = 0; i < 4; i++) {
                var b = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
                big.Add(b);
                budget.Add("k" + i, b);
            }
            Check(budget.Count == 2 && budget.TotalBytes <= 64L * 64L * 4L * 2L, "byte budget bounds the cache");
            Check(IsDisposedBitmap(big[0]) && IsDisposedBitmap(big[1]) && !IsDisposedBitmap(big[3]), "byte budget disposes oldest");
        }
        bool argThrew = false;
        try { new ShellAssetCache(0).Dispose(); } catch (ArgumentOutOfRangeException) { argThrew = true; }
        Check(argThrew, "capacity must be positive");
    }

    // ------------------------------------------------------------------ NoActivateMenuHost
    static void TestMenuHost() {
        var screen = new Rectangle(0, 0, 1920, 1080);
        var work = new Rectangle(0, 0, 1920, 1040);
        Point p = NoActivateMenuHost.ComputeSafeTopLevelLocation(new Rectangle(1850, 1000, 200, 300), new Point(1850, 1000), screen, work, null, true);
        Check(p.X == 1718 && p.Y == 736, "clamps bottom-right overflow into work area (" + p + ")");
        p = NoActivateMenuHost.ComputeSafeTopLevelLocation(new Rectangle(100, 5, 220, 300), new Point(100, 10), screen, work, new Rectangle(0, 0, 1920, 32), true);
        Check(p.Y == 36, "stays below detected top bar: bar.Bottom + 4 (" + p.Y + ")");
        p = NoActivateMenuHost.ComputeSafeTopLevelLocation(new Rectangle(100, 5, 220, 300), new Point(100, 30), screen, work, null, true);
        Check(p.Y == 46, "top-strip cursor pushes menu 16px below cursor (" + p.Y + ")");
        p = NoActivateMenuHost.ComputeSafeTopLevelLocation(new Rectangle(100, 5, 220, 300), new Point(100, 10), screen, work, new Rectangle(0, 0, 1920, 400), true);
        Check(p.Y == 26, "implausible (too tall) top bar is ignored (" + p.Y + ")");
        p = NoActivateMenuHost.ComputeSafeTopLevelLocation(new Rectangle(100, 100, 220, 2000), new Point(100, 100), screen, work, new Rectangle(0, 0, 1920, 32), true);
        Check(p.Y == 2, "taller-than-work-area menu pins to work top (" + p.Y + ")");
        var left = new Rectangle(-1920, 0, 1920, 1080);
        p = NoActivateMenuHost.ComputeSafeTopLevelLocation(new Rectangle(-50, 500, 300, 200), new Point(-50, 500), left, left, null, false);
        Check(p.X == -302 && p.Y == 500, "negative-coordinate monitor clamps (" + p + ")");
        var topTaskbarWork = new Rectangle(0, 48, 1920, 1032);
        p = NoActivateMenuHost.ComputeSafeTopLevelLocation(new Rectangle(300, 10, 200, 200), new Point(300, 20), screen, topTaskbarWork, null, false);
        Check(p.Y == 50, "top taskbar work area respected (" + p.Y + ")");

        var rng = new Random(20261227);
        int fuzzOk = 0;
        const int fuzz = 3000;
        for (int i = 0; i < fuzz; i++) {
            int top = rng.Next(0, 80);
            var w = new Rectangle(rng.Next(-2000, 2000), rng.Next(-200, 200) , rng.Next(800, 3000), rng.Next(600, 1600));
            var scr = new Rectangle(w.X, w.Y - top, w.Width, w.Height + top + rng.Next(0, 60));
            var menu = new Rectangle(rng.Next(scr.Left - 400, scr.Right + 400), rng.Next(scr.Top - 400, scr.Bottom + 400), rng.Next(80, 500), rng.Next(40, 700));
            Rectangle? bar = rng.Next(2) == 0 ? (Rectangle?)new Rectangle(scr.Left, scr.Top, scr.Width, rng.Next(16, 96)) : null;
            var cur = new Point(menu.X, menu.Y);
            Point r = NoActivateMenuHost.ComputeSafeTopLevelLocation(menu, cur, scr, w, bar, rng.Next(2) == 0);
            bool fitsW = menu.Width + 4 <= w.Width;
            bool fitsH = menu.Height + 6 <= w.Height;
            bool ok = r.X >= w.Left + 2 && r.Y >= w.Top + 2;
            if (fitsW) ok &= r.X + menu.Width <= w.Right - 2;
            if (fitsH) ok &= r.Y + menu.Height <= w.Bottom - 4;
            if (bar.HasValue && fitsH && bar.Value.Bottom + 4 + menu.Height <= w.Bottom - 4) ok &= r.Y >= bar.Value.Bottom + 4;
            if (ok) fuzzOk++;
        }
        Check(fuzzOk == fuzz, "fuzz: " + fuzzOk + "/" + fuzz + " placements inside work area and below top bar");

        var open = new List<Rectangle> { new Rectangle(100, 100, 200, 300), new Rectangle(300, 150, 180, 200) };
        Check(!NoActivateMenuHost.IsOutside(new Point(150, 150), open) && !NoActivateMenuHost.IsOutside(new Point(350, 200), open), "inside menu or open submenu is not outside");
        Check(NoActivateMenuHost.IsOutside(new Point(50, 50), open) && NoActivateMenuHost.IsOutside(new Point(1, 1), null), "outside click detected");
        Check(NoActivateMenuHost.IsPlausibleTopBar(new Rectangle(0, 0, 1920, 32), screen) && !NoActivateMenuHost.IsPlausibleTopBar(new Rectangle(0, 500, 1920, 32), screen), "top bar plausibility");
        var cp = new CreateParams();
        NoActivateMenuHost.ApplyNoActivate(cp);
        Check((cp.ExStyle & NoActivateMenuHost.WsExNoActivate) != 0, "ApplyNoActivate sets WS_EX_NOACTIVATE");
        Check(NoActivateMenuHost.ApplyNoActivate(null) == null, "ApplyNoActivate(null) is safe");

        var menuStrip = new ContextMenuStrip();
        menuStrip.Items.Add("one");
        NoActivateMenuHost.Attach(menuStrip);
        NoActivateMenuHost.Attach(menuStrip);
        Check(NoActivateMenuHost.IsAttached(menuStrip), "Attach is idempotent");
        Check(NoActivateMenuHost.CollectOpenBounds(menuStrip).Count == 0, "closed menu has no open bounds");
        menuStrip.Dispose();
        Check(!NoActivateMenuHost.IsAttached(menuStrip) && NoActivateMenuHost.ActiveWatcherCount == 0, "Dispose detaches menu and watchers");
        NoActivateMenuHost.ShowFromNoActivateWindow(null, Point.Empty);
        Check(true, "ShowFromNoActivateWindow(null) is a no-op");
        Rectangle? none = NoActivateMenuHost.TryDetectTopBarBounds(IntPtr.Zero, new Point(10, 500), screen);
        Check(!none.HasValue, "top-bar probe skipped when cursor is far from the top edge");
    }

    static void TestMotionPolicy() {
        Check(MotionPolicy.ParseTier("minimal") == VisualTactileTier.Minimal && MotionPolicy.ParseTier(" VIVID ") == VisualTactileTier.Vivid, "ParseTier known modes");
        Check(MotionPolicy.ParseTier(null) == VisualTactileTier.Standard && MotionPolicy.ParseTier("turbo") == VisualTactileTier.Standard, "ParseTier default standard");
        Check(MotionPolicy.KeyOf(VisualTactileTier.Vivid) == "vivid" && MotionPolicy.KeyOf(VisualTactileTier.Minimal) == "minimal" && MotionPolicy.KeyOf(VisualTactileTier.Standard) == "standard", "KeyOf round trip");
        MotionPolicy vivid = MotionPolicy.Create("vivid", false, true);
        Check(vivid.EffectiveTier == VisualTactileTier.Vivid && vivid.AllowsAmbientEffects && vivid.FrameIntervalMs == 16 && vivid.DurationMs(180) == 180, "vivid with animations on");
        MotionPolicy reduced = MotionPolicy.Create("vivid", true, true);
        Check(reduced.EffectiveTier == VisualTactileTier.Minimal && !reduced.AllowsMotion && reduced.DurationMs(180) == 0 && reduced.FrameIntervalMs == 0, "ReducedMotion forces minimal");
        MotionPolicy sysOff = MotionPolicy.Create("standard", false, false);
        Check(sysOff.EffectiveTier == VisualTactileTier.Minimal && sysOff.RequestedTier == VisualTactileTier.Standard, "SPI_GETCLIENTAREAANIMATION off forces minimal");
        MotionPolicy standard = MotionPolicy.Create(null, false, true);
        Check(standard.EffectiveTier == VisualTactileTier.Standard && standard.AllowsMotion && !standard.AllowsAmbientEffects && standard.EffectiveKey == "standard", "standard default");
        MotionPolicy.SystemAnimationProbe = delegate { return false; };
        Check(MotionPolicy.Resolve("vivid", false).EffectiveTier == VisualTactileTier.Minimal, "probe seam honoured");
        MotionPolicy.SystemAnimationProbe = null;
        bool sys = MotionPolicy.QueryClientAreaAnimation();
        MotionPolicy live = MotionPolicy.Resolve("standard", false);
        VisualTactileTier t = live.EffectiveTier;
        Check(t == VisualTactileTier.Minimal || t == VisualTactileTier.Standard || t == VisualTactileTier.Vivid, "live Resolve returns a valid tier (" + MotionPolicy.KeyOf(t) + ", SPI animations=" + sys + ")");
        Check(live.SystemAnimationsEnabled == sys, "live policy reflects SPI_GETCLIENTAREAANIMATION");
    }

    // ------------------------------------------------------------------ assets/ui-v2
    static bool CornersTransparent(Bitmap b) {
        return b.GetPixel(0, 0).A == 0 && b.GetPixel(b.Width - 1, 0).A == 0
            && b.GetPixel(0, b.Height - 1).A == 0 && b.GetPixel(b.Width - 1, b.Height - 1).A == 0;
    }

    static void TestAssets() {
        string dir = UiV2Dir;
        Check(Directory.Exists(dir), "assets/ui-v2 exists");
        string[] pngs = Directory.GetFiles(dir, "*.png");
        string[] jpgs = Directory.GetFiles(dir, "*.jpg");
        int primaryPng = 0, alphaPng = 0, decodedPng = 0, cornerPng = 0, indexed = 0;
        long totalBytes = 0;
        foreach (string f in pngs) {
            totalBytes += new FileInfo(f).Length;
            bool isAlpha = f.EndsWith(".alpha.png", StringComparison.OrdinalIgnoreCase);
            if (isAlpha) alphaPng++; else primaryPng++;
            byte[] head = new byte[26];
            using (var fs = File.OpenRead(f)) fs.Read(head, 0, head.Length);
            if (head[24] == 8 && head[25] == 3) indexed++;
            using (var b = new Bitmap(f)) {
                if (b.Width > 0 && b.Height > 0) decodedPng++;
                if (CornersTransparent(b)) cornerPng++;
                else Console.WriteLine("    corner alpha != 0: " + Path.GetFileName(f));
            }
        }
        Check(pngs.Length > 0 && decodedPng == pngs.Length, "all " + pngs.Length + " PNGs decode via System.Drawing.Bitmap");
        Check(cornerPng == pngs.Length, "all PNGs have 4-corner A == 0 (" + cornerPng + "/" + pngs.Length + ")");
        Check(indexed == pngs.Length, "all PNGs are 8-bit indexed PNG-8 (" + indexed + "/" + pngs.Length + ")");

        int pairs = 0, pairCorners = 0, pairOpaque = 0;
        foreach (string j in jpgs) {
            totalBytes += new FileInfo(j).Length;
            string alpha = j.Substring(0, j.Length - 4) + ".alpha.png";
            Check(File.Exists(alpha), "JPEG has alpha mask: " + Path.GetFileName(j));
            using (var raw = new Bitmap(j)) {
                Check(raw.Width > 0 && raw.Height > 0, "JPEG decodes: " + Path.GetFileName(j));
            }
            using (Bitmap composed = ShellAssetCache.LoadJpegWithAlpha(j, alpha)) {
                pairs++;
                if (composed.PixelFormat != PixelFormat.Format32bppPArgb) {
                    Check(false, "LoadJpegWithAlpha returns Format32bppPArgb: " + Path.GetFileName(j));
                }
                if (CornersTransparent(composed)) pairCorners++;
                if (composed.GetPixel(composed.Width / 2, composed.Height / 2).A > 0) pairOpaque++;
                var premulRect = new Rectangle(0, 0, composed.Width, composed.Height);
                BitmapData pd = composed.LockBits(premulRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try {
                    int rowBytes = premulRect.Width * 4;
                    var row = new byte[rowBytes];
                    bool validPremul = true;
                    for (int y = 0; y < premulRect.Height && validPremul; y++) {
                        Marshal.Copy(new IntPtr(pd.Scan0.ToInt64() + (long)y * pd.Stride), row, 0, rowBytes);
                        for (int x = 0; x < rowBytes; x += 4) {
                            byte a = row[x + 3];
                            if (row[x] > a || row[x + 1] > a || row[x + 2] > a) { validPremul = false; break; }
                        }
                    }
                    Check(validPremul, "LoadJpegWithAlpha premultiplied RGB <= A: " + Path.GetFileName(j));
                } finally {
                    composed.UnlockBits(pd);
                }
            }
        }
        using (Bitmap p1Shell = ShellAssetCache.LoadUiV2(dir, "p1-bar-s1-titanium-2x")) {
            Check(p1Shell.PixelFormat == PixelFormat.Format32bppPArgb, "LoadUiV2 JPEG+alpha returns Format32bppPArgb");
        }
        using (Bitmap badgePng = ShellAssetCache.LoadUiV2(dir, "b1-titanium-18-bolt-2x")) {
            Check(badgePng.PixelFormat == PixelFormat.Format32bppPArgb, "LoadUiV2 PNG-8 returns Format32bppPArgb");
        }
        Check(pairs == jpgs.Length && alphaPng == jpgs.Length, "every JPEG pairs with exactly one alpha mask (" + pairs + ")");
        Check(pairCorners == pairs, "composited JPEG+alpha corners A == 0 (" + pairCorners + "/" + pairs + ")");
        Check(pairOpaque == pairs, "composited JPEG+alpha centres visible (" + pairOpaque + "/" + pairs + ")");
        Check(primaryPng + jpgs.Length == ExpectedUiV2Assets, "58 runtime assets (" + primaryPng + " PNG-8 + " + jpgs.Length + " JPEG/alpha)");
        Check(totalBytes <= UiV2BudgetBytes, "assets/ui-v2 footprint " + totalBytes + " B <= " + UiV2BudgetBytes + " B");
        Check(File.Exists(Path.Combine(dir, "manifest.json")) && File.Exists(Path.Combine(dir, "BUDGET.md")), "manifest.json + BUDGET.md present");
        string manifest = File.ReadAllText(Path.Combine(dir, "manifest.json"));
        int listed = 0;
        int idx = 0;
        while ((idx = manifest.IndexOf("\"sourceSha256\"", idx, StringComparison.Ordinal)) >= 0) { listed++; idx++; }
        Check(listed == ExpectedUiV2Assets, "manifest lists 58 assets (" + listed + ")");
        Console.WriteLine("    ui-v2: " + primaryPng + " PNG-8 + " + jpgs.Length + " JPEG/alpha pairs, " + totalBytes + " B");
    }

    // ------------------------------------------------------------------ Studio shell + settings
    static void TestStudioShellAndSettings() {
        var bounds = new RectangleF(0, 0, 200, 36);
        var prevHc = VisualDesign.HighContrastOverride;
        string tempDir = Path.Combine(Path.GetTempPath(), "myfinder-shared-shell-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try {
            VisualDesign.HighContrastOverride = false;
            using (var cache = new UiV2Assets(repoRoot))
            using (var bmp = new Bitmap(216, 60, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp)) {
                string[] tiers = { "supporter", "coffee", "founder" };
                foreach (string tier in tiers) {
                    var badge = new SupporterBadgeInfo("test", "star", tier, tier, "2026-12-28");
                    g.Clear(Color.Transparent);
                    bool drawn = cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 86, null, null);
                    Check(drawn, "TryDrawShell allows card + opacity 86 for " + tier);
                    Color center = bmp.GetPixel(100, 18);
                    Check(center.A > 0 && center.A < 250, "TryDrawShell applies partial opacity for " + tier + " (A=" + center.A + ")");
                    Check(bmp.GetPixel(210, 50).A == 0, "TryDrawShell stays inside bounds for " + tier);
                    using (var matrix = g.Transform) Check(matrix.IsIdentity, "TryDrawShell restores transform for " + tier);

                    Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 86, null, null, false),
                        "TryDrawShell respects useStudioShell=false for " + tier);
                    Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "transparent", 86, null, null),
                        "TryDrawShell yields to transparent mode for " + tier);
                    Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "auto_blend", 86, null, null),
                        "#4531 TryDrawShell yields to auto_blend for " + tier);
                    Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 0, null, null),
                        "TryDrawShell yields to opacity 0 for " + tier);
                    Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 86, "#112233", null),
                        "TryDrawShell yields to customBackground for " + tier);
                    Check(!cache.TryDrawShell(g, bounds, "bar", false, badge, "card", 86, null, "#EEEEEE"),
                        "TryDrawShell yields to customText for " + tier);
                }
                Check(!cache.TryDrawShell(g, bounds, "bar", false, null, "card", 86, null, null),
                    "TryDrawShell returns false for free badge");

                var paid = new SupporterBadgeInfo("test", "star", "founder", "founder", "2026-12-28");
                VisualDesign.HighContrastOverride = true;
                Check(!cache.TryDrawShell(g, bounds, "bar", false, paid, "card", 86, null, null),
                    "TryDrawShell returns false in HighContrast");
                VisualDesign.HighContrastOverride = false;
            }

            // Legacy JSON without DisableStudioShell defaults to UseStudioShell == true; false persists.
            string cfgPath = Path.Combine(tempDir, "settings.json");
            var defaults = new AudioBindings();
            Check(defaults.DesktopWidget.UseStudioShell && !defaults.DesktopWidget.DisableStudioShell,
                "DesktopWidgetSettings defaults to UseStudioShell=true");
            Check(defaults.TaskbarOverlay.UseStudioShell && !defaults.TaskbarOverlay.DisableStudioShell,
                "TaskbarOverlaySettings defaults to UseStudioShell=true");

            File.WriteAllText(cfgPath, "{\"SchemaVersion\":1,\"DesktopWidget\":{\"Enabled\":true,\"Style\":\"capsule\"},\"TaskbarOverlay\":{\"Enabled\":true,\"MaxDevices\":2}}");
            var legacyLoaded = DeviceSettings.LoadBindings(cfgPath);
            Check(legacyLoaded.DesktopWidget.UseStudioShell && !legacyLoaded.DesktopWidget.DisableStudioShell,
                "Legacy DesktopWidget JSON defaults UseStudioShell=true");
            Check(legacyLoaded.TaskbarOverlay.UseStudioShell && !legacyLoaded.TaskbarOverlay.DisableStudioShell,
                "Legacy TaskbarOverlay JSON defaults UseStudioShell=true");

            legacyLoaded.DesktopWidget.UseStudioShell = false;
            legacyLoaded.TaskbarOverlay.UseStudioShell = false;
            Check(legacyLoaded.DesktopWidget.DisableStudioShell && legacyLoaded.TaskbarOverlay.DisableStudioShell,
                "UseStudioShell setter updates DisableStudioShell");
            var cloned = legacyLoaded.Clone();
            Check(!cloned.DesktopWidget.UseStudioShell && cloned.DesktopWidget.DisableStudioShell
                && !cloned.TaskbarOverlay.UseStudioShell && cloned.TaskbarOverlay.DisableStudioShell,
                "Clone preserves DisableStudioShell");

            DeviceSettings.SaveBindings(cfgPath, cloned);
            var reloaded = DeviceSettings.LoadBindings(cfgPath);
            Check(!reloaded.DesktopWidget.UseStudioShell && reloaded.DesktopWidget.DisableStudioShell,
                "DesktopWidget DisableStudioShell persists across save/load");
            Check(!reloaded.TaskbarOverlay.UseStudioShell && reloaded.TaskbarOverlay.DisableStudioShell,
                "TaskbarOverlay DisableStudioShell persists across save/load");
        } finally {
            VisualDesign.HighContrastOverride = prevHc;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
