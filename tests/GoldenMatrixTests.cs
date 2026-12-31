using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using AtkBattery;
using AtkBatteryTray;
using MyFinder.SharedUi;

// Golden UI screenshot regression matrix: 6 frozen themes x P1-P7 surfaces x 6 DPI scales = 252 cells.
// Compares deterministic 8x8 premultiplied-RGBA area-averaged signatures against tests/fixtures/golden-ui-matrix.json.
static class GoldenMatrixTests {
    const int GridDim = 8;
    const double MaxMeanAbsDiff = 0.005; // 0.5% normalized RGBA delta ceiling per cell
    static readonly float[] DpiScales = { 1.0f, 1.25f, 1.5f, 1.75f, 2.0f, 2.5f };
    static readonly string[] Surfaces = { "P1", "P2", "P3", "P4", "P5", "P6", "P7" };

    static int checks;
    static int failures;

    [DataContract]
    sealed class MatrixCell {
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "theme")] public string Theme;
        [DataMember(Name = "tone")] public string Tone;
        [DataMember(Name = "surface")] public string Surface;
        [DataMember(Name = "dpi")] public float Dpi;
        [DataMember(Name = "width")] public int Width;
        [DataMember(Name = "height")] public int Height;
        [DataMember(Name = "opaqueRatio")] public double OpaqueRatio;
        [DataMember(Name = "grid")] public int[] Grid; // 8*8*4 premultiplied BGRA averages (0..255)
    }

    [DataContract]
    sealed class MatrixBaseline {
        [DataMember(Name = "schema")] public int Schema;
        [DataMember(Name = "gridDim")] public int GridDim;
        [DataMember(Name = "cellCount")] public int CellCount;
        [DataMember(Name = "cells")] public List<MatrixCell> Cells;
    }

    static void Check(bool condition, string message) {
        checks++;
        if (condition) return;
        failures++;
        Console.WriteLine("FAIL " + message);
    }

    static string SurfaceAssetStem(string surface, string theme) {
        switch (surface) {
            case "P1":
                return theme == "retro" ? "p1-bar-g1-walnut-2x" : (theme == "nothing" ? "p1-bar-g2-obsidian-2x" : "p1-bar-s1-titanium-2x");
            case "P2":
                return theme == "retro" ? "p2-pop-g1-walnut-2x" : (theme == "nothing" ? "p2-pop-g2-obsidian-2x" : "p2-pop-s1-titanium-2x");
            case "P4":
                return theme == "leica" ? "p4-chassis-r3-leica-2x" : (theme == "retro" ? "p4-chassis-r1-walnut-2x" : "p4-chassis-r2-obsidian-2x");
            case "P5":
                return theme == "retro" ? "p5-cardframe-g1-walnut-2x" : (theme == "nothing" ? "p5-cardframe-g2-obsidian-2x" : "p5-cardframe-s1-titanium-2x");
            case "P6":
                return theme == "retro" ? "p6-console-5cav-c2-walnut-2x" : (theme == "nothing" ? "p6-console-5cav-c3-obsidian-2x" : "p6-console-5cav-c1-silver-2x");
            case "P7":
                if (theme == "nordic") return "p7-pet-panda-voxel64-sheet";
                if (theme == "mica") return "p7-pet-slime-voxel64-sheet";
                if (theme == "leica") return "p7-pet-crab-voxel64-sheet";
                if (theme == "neumorphic") return "p7-pet-dino-voxel64-sheet";
                if (theme == "nothing") return "p7-pet-drakling-voxel64-sheet";
                return "p7-pet-felikit-voxel64-sheet";
            default:
                return null;
        }
    }

    static Size LogicalSizeFor(string surface) {
        switch (surface) {
            case "P1": return new Size(168, 36);
            case "P2": return new Size(200, 66);
            case "P3": return new Size(180, 74);
            case "P4": return new Size(204, 138);
            case "P5": return new Size(142, 162);
            case "P6": return new Size(192, 72);
            case "P7": return new Size(96, 64);
            default: return new Size(120, 60);
        }
    }

    static Bitmap RenderCell(string uiV2Dir, Dictionary<string, Bitmap> assetCache, string theme, ThemeTone tone, string surface, float dpi) {
        ThemeTokenSet tokens = ThemeTokens6.Get(theme, tone);
        Size logical = LogicalSizeFor(surface);
        string stem = SurfaceAssetStem(surface, theme);
        Bitmap asset = null;
        if (stem != null && !assetCache.TryGetValue(stem, out asset)) {
            asset = ShellAssetCache.LoadUiV2(uiV2Dir, stem);
            assetCache[stem] = asset;
        }

        return LayeredSurface.RenderToBitmap(logical, dpi, delegate(Graphics g, SizeF sz) {
            RectangleF rect = new RectangleF(0f, 0f, sz.Width, sz.Height);
            if (asset != null) {
                if (surface == "P7") {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImage(asset, rect, new RectangleF(0f, 0f, 64f, 64f), GraphicsUnit.Pixel);
                } else {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(asset, rect);
                }
            }
            if (surface == "P3" || surface == "P2" || surface == "P5") {
                using (var bg = new SolidBrush(Color.FromArgb(surface == "P3" ? 245 : 70, tokens.OpaqueSurface))) {
                    g.FillRectangle(bg, 6f, 6f, sz.Width - 12f, sz.Height - 12f);
                }
                using (var pen = new Pen(tokens.Accent, 2f)) {
                    g.DrawRectangle(pen, 6f, 6f, sz.Width - 12f, sz.Height - 12f);
                }
            }
            // Deterministic battery bar indicator reflecting theme tokens (no font/ClearType variance across CI nodes).
            float padX = 10f;
            float barY = sz.Height - 14f;
            float barW = Math.Max(16f, sz.Width - padX * 2f);
            using (var track = new SolidBrush(Color.FromArgb(140, tokens.SubInk))) {
                g.FillRectangle(track, padX, barY, barW, 5f);
            }
            using (var fill = new SolidBrush(tokens.Accent)) {
                g.FillRectangle(fill, padX, barY, barW * 0.72f, 5f);
            }
            using (var badge = new SolidBrush(tokens.Ink)) {
                g.FillEllipse(badge, sz.Width - 18f, 8f, 8f, 8f);
            }
        });
    }

    static MatrixCell SignatureOf(Bitmap bmp, string theme, ThemeTone tone, string surface, float dpi) {
        int w = bmp.Width;
        int h = bmp.Height;
        int[] grid = new int[GridDim * GridDim * 4];
        long opaqueCount = 0;
        var rect = new Rectangle(0, 0, w, h);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try {
            int rowBytes = w * 4;
            var row = new byte[rowBytes];
            long[] sums = new long[GridDim * GridDim * 4];
            long[] counts = new long[GridDim * GridDim];
            for (int y = 0; y < h; y++) {
                int gy = (int)((long)y * GridDim / h);
                Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, rowBytes);
                for (int x = 0; x < w; x++) {
                    int gx = (int)((long)x * GridDim / w);
                    int ci = gy * GridDim + gx;
                    int px = x * 4;
                    int gi = ci * 4;
                    sums[gi] += row[px];
                    sums[gi + 1] += row[px + 1];
                    sums[gi + 2] += row[px + 2];
                    sums[gi + 3] += row[px + 3];
                    counts[ci]++;
                    if (row[px + 3] > 0) opaqueCount++;
                }
            }
            for (int i = 0; i < GridDim * GridDim; i++) {
                long c = Math.Max(1L, counts[i]);
                for (int ch = 0; ch < 4; ch++) {
                    grid[i * 4 + ch] = (int)((sums[i * 4 + ch] + c / 2L) / c);
                }
            }
        } finally {
            bmp.UnlockBits(data);
        }

        string toneName = tone == ThemeTone.Day ? "day" : "night";
        return new MatrixCell {
            Id = String.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3:0.00}", theme, toneName, surface, dpi),
            Theme = theme,
            Tone = toneName,
            Surface = surface,
            Dpi = dpi,
            Width = w,
            Height = h,
            OpaqueRatio = Math.Round((double)opaqueCount / Math.Max(1, w * h), 4),
            Grid = grid
        };
    }

    static double NormalizedMeanAbsDiff(MatrixCell a, MatrixCell b) {
        if (a == null || b == null || a.Grid == null || b.Grid == null || a.Grid.Length != b.Grid.Length) return 1.0;
        long totalAbs = 0;
        for (int i = 0; i < a.Grid.Length; i++) {
            totalAbs += Math.Abs(a.Grid[i] - b.Grid[i]);
        }
        return (double)totalAbs / (a.Grid.Length * 255.0);
    }

    [STAThread]
    static int Main(string[] args) {
        bool updateBaseline = false;
        string outputDir = Directory.GetCurrentDirectory();
        foreach (string arg in args) {
            if (arg == "--update-baseline") updateBaseline = true;
            else if (!String.IsNullOrWhiteSpace(arg)) outputDir = Path.GetFullPath(arg);
        }

        string repoRoot = Directory.GetCurrentDirectory();
        string uiV2Dir = UiV2Assets.FindDirectory(repoRoot);
        if (uiV2Dir == null) {
            Console.WriteLine("FAIL assets/ui-v2 directory not found from " + repoRoot);
            return 1;
        }
        string baselinePath = Path.Combine(repoRoot, "tests", "fixtures", "golden-ui-matrix.json");

        var assetCache = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
        var cells = new List<MatrixCell>(ThemeTokens6.Keys.Length * Surfaces.Length * DpiScales.Length);
        try {
            // Determinism self-check (2 identical renders => 0.000% diff).
            using (Bitmap r1 = RenderCell(uiV2Dir, assetCache, "nordic", ThemeTone.Day, "P1", 1.5f))
            using (Bitmap r2 = RenderCell(uiV2Dir, assetCache, "nordic", ThemeTone.Day, "P1", 1.5f)) {
                double selfDiff = NormalizedMeanAbsDiff(
                    SignatureOf(r1, "nordic", ThemeTone.Day, "P1", 1.5f),
                    SignatureOf(r2, "nordic", ThemeTone.Day, "P1", 1.5f));
                Check(selfDiff == 0.0, "golden renderer is strictly deterministic (diff=" + selfDiff.ToString("F6", CultureInfo.InvariantCulture) + ")");
            }

            for (int ti = 0; ti < ThemeTokens6.Keys.Length; ti++) {
                string theme = ThemeTokens6.Keys[ti];
                ThemeTone tone = (ti % 2 == 0) ? ThemeTone.Day : ThemeTone.Night;
                for (int si = 0; si < Surfaces.Length; si++) {
                    string surface = Surfaces[si];
                    for (int di = 0; di < DpiScales.Length; di++) {
                        float dpi = DpiScales[di];
                        using (Bitmap bmp = RenderCell(uiV2Dir, assetCache, theme, tone, surface, dpi)) {
                            Check(bmp.PixelFormat == PixelFormat.Format32bppPArgb, "cell uses Format32bppPArgb: " + theme + "/" + surface + "@" + dpi);
                            MatrixCell cell = SignatureOf(bmp, theme, tone, surface, dpi);
                            Check(cell.OpaqueRatio > 0.05, "cell has visible rendered pixels: " + cell.Id + " (opaque=" + cell.OpaqueRatio + ")");
                            cells.Add(cell);
                        }
                    }
                }
            }
        } finally {
            foreach (var kv in assetCache) {
                if (kv.Value != null) kv.Value.Dispose();
            }
        }

        Check(cells.Count == 252, "matrix covers 6 themes x P1-P7 x 6 DPI = 252 cells (actual=" + cells.Count + ")");
        var serializer = new DataContractJsonSerializer(typeof(MatrixBaseline));

        if (updateBaseline) {
            Directory.CreateDirectory(Path.GetDirectoryName(baselinePath));
            var baseline = new MatrixBaseline {
                Schema = 1,
                GridDim = GridDim,
                CellCount = cells.Count,
                Cells = cells
            };
            using (var ms = new MemoryStream()) {
                serializer.WriteObject(ms, baseline);
                File.WriteAllText(baselinePath, Encoding.UTF8.GetString(ms.ToArray()) + "\n", new UTF8Encoding(false));
            }
            Console.WriteLine("Updated golden baseline: " + baselinePath + " (" + cells.Count + " cells)");
            Console.WriteLine("GoldenMatrixTests: " + (checks - failures) + "/" + checks + " passed, " + failures + " failed.");
            return failures == 0 ? 0 : 1;
        }

        if (!File.Exists(baselinePath)) {
            Console.WriteLine("FAIL missing golden baseline: " + baselinePath + " (run tests/Run-GoldenMatrix.ps1 -UpdateBaseline)");
            return 1;
        }

        MatrixBaseline expected;
        using (var fs = File.OpenRead(baselinePath)) {
            expected = (MatrixBaseline)serializer.ReadObject(fs);
        }
        Check(expected != null && expected.Schema == 1 && expected.GridDim == GridDim && expected.Cells != null, "baseline schema valid");
        var byId = new Dictionary<string, MatrixCell>(StringComparer.Ordinal);
        if (expected != null && expected.Cells != null) {
            foreach (var c in expected.Cells) byId[c.Id] = c;
        }

        double maxDiff = 0.0;
        int compared = 0;
        foreach (var actual in cells) {
            MatrixCell target;
            if (!byId.TryGetValue(actual.Id, out target)) {
                Check(false, "missing baseline cell: " + actual.Id);
                continue;
            }
            Check(actual.Width == target.Width && actual.Height == target.Height, "dimension matches baseline for " + actual.Id);
            double diff = NormalizedMeanAbsDiff(actual, target);
            if (diff > maxDiff) maxDiff = diff;
            Check(diff <= MaxMeanAbsDiff,
                String.Format(CultureInfo.InvariantCulture, "golden diff <= 0.5% for {0} (actual={1:P3})", actual.Id, diff));
            compared++;
        }

        Directory.CreateDirectory(outputDir);
        string report = String.Format(
            CultureInfo.InvariantCulture,
            "{{\"passed\":{0},\"cells\":{1},\"compared\":{2},\"maxDiff\":{3:F6},\"threshold\":{4:F6},\"checks\":{5},\"failures\":{6}}}\n",
            failures == 0 ? "true" : "false", cells.Count, compared, maxDiff, MaxMeanAbsDiff, checks, failures);
        File.WriteAllText(Path.Combine(outputDir, "golden-matrix-report.json"), report, new UTF8Encoding(false));
        Console.WriteLine(String.Format(CultureInfo.InvariantCulture, "GoldenMatrixTests: {0}/{1} passed, {2} failed (compared={3}, maxDiff={4:P3}).", checks - failures, checks, failures, compared, maxDiff));
        return failures == 0 ? 0 : 1;
    }
}
