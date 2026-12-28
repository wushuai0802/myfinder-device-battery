# Regenerate the embedded picker art with the application's own GDI+ surfaces.
# Only fixed sample data and repository artwork are used. No tray or device startup.
param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'scripts\Manifest.Common.ps1')
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'assets\themes' }
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$python = Join-Path $root 'engine\runtime\python.exe'
if (-not (Test-Path -LiteralPath $python -PathType Leaf)) {
    $python = (Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
}

$generator = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using AtkBatteryTray;
using MyFinder.SharedUi;

static class ThemePreviewGenerator {
    const int Width = 520, Height = 292, Scale = 2;

    static void Label(Graphics g, string text, RectangleF rect, float size, Color ink,
        bool bold = false, StringAlignment align = StringAlignment.Near) {
        using (var font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(ink))
        using (var format = new StringFormat(StringFormat.GenericTypographic)) {
            format.Alignment = align;
            format.LineAlignment = StringAlignment.Center;
            format.FormatFlags |= StringFormatFlags.NoWrap;
            g.DrawString(text, font, brush, rect, format);
        }
    }

    static void Rail(Graphics g, ThemePalette p) {
        using (var brush = new SolidBrush(p.Tokens[ThemeColor.RailBackground]))
            g.FillRectangle(brush, 0, 0, 132, Height);
        using (var pen = new Pen(p.Tokens[ThemeColor.RailDivider])) {
            g.DrawLine(pen, 132, 0, 132, Height);
            g.DrawLine(pen, 14, 57, 118, 57);
            g.DrawLine(pen, 14, 227, 118, 227);
        }
        ControlCenterIconLoader.DrawBrandGlyph(g, new RectangleF(13, 16, 29, 29), p.Tokens.IsNight);
        Label(g, "MyFinder", new RectangleF(49, 10, 82, 40), 16, p.Foreground, true);
        string[] names = { "Devices", "Scenes", "Studio", "Settings" };
        string[] icons = { "rail-devices", "rail-scenes", "rail-studio", "rail-settings" };
        for (int i = 0; i < names.Length; i++) {
            float y = i == 3 ? 238 : 69 + 47 * i;
            if (i == 0) {
                ThemeSurfaceRenderer.DrawRailItem(g, new RectangleF(9, y, 114, 40), p);
                float bar = p.ThemeKey == ThemeTokens6.Leica ? 2.5f : 3f;
                CompactRenderer.Fill(g, new RectangleF(9, y + 10, bar, 20), p.Accent,
                    p.ThemeKey == ThemeTokens6.Nothing ? 0f : 1.5f);
            }
            Color ink = i == 0 ? p.Foreground : p.Muted;
            VectorIconRegistry.Draw(g, icons[i], new RectangleF(19, y + 9, 22, 22), ink,
                i == 0 ? IconRenderMode.Duotone : IconRenderMode.Outline);
            Label(g, names[i], new RectangleF(48, y, 75, 40), 16, ink, i == 0);
        }
    }

    static void Toolbar(Graphics g, ThemePalette p) {
        var search = ThemeSurfaceRenderer.DrawSearch(g, new RectangleF(148, 16, 236, 38), p);
        float cy = search.Y + search.Height / 2;
        VectorIconRegistry.Draw(g, "search", new RectangleF(159, cy - 11, 22, 22), p.Muted, IconRenderMode.Outline);
        Label(g, "Search devices", new RectangleF(189, cy - 16, 184, 32), 16, p.Muted);
        var button = ThemeSurfaceRenderer.DrawButton(g, new RectangleF(396, 16, 108, 38), p, p.Selected);
        cy = button.Y + button.Height / 2;
        VectorIconRegistry.Draw(g, "refresh", new RectangleF(407, cy - 10, 20, 20), p.SelectedForeground, IconRenderMode.Outline);
        Label(g, "Refresh", new RectangleF(432, cy - 16, 70, 32), 15, p.SelectedForeground, true);
    }

    static void Device(Graphics g, ThemePalette p, int x, Bitmap photo, string name, int level) {
        var face = ThemeSurfaceRenderer.DrawCard(g, new RectangleF(x, 67, 172, 161), p, prominent: true);
        float cx = face.X + face.Width / 2;
        Label(g, name, new RectangleF(face.X, face.Y + 7, face.Width, 26), 17, p.Foreground, true, StringAlignment.Center);
        float scale = Math.Min((face.Width - 32) / photo.Width, (face.Height - 75) / photo.Height);
        float w = photo.Width * scale, h = photo.Height * scale;
        var art = new RectangleF(cx - w / 2, face.Y + 35, w, h);
        using (var path = new GraphicsPath()) {
            path.AddEllipse(cx - w * .52f, art.Bottom - 8, w * 1.04f, 15);
            using (var shade = new PathGradientBrush(path)) {
                shade.CenterColor = Color.FromArgb(p.Tokens.IsNight ? 120 : 56, Color.Black);
                shade.SurroundColors = new[] { Color.Transparent };
                g.FillPath(shade, path);
            }
        }
        g.DrawImage(photo, art);
        Label(g, level.ToString(CultureInfo.InvariantCulture) + "%", new RectangleF(face.X + 14, face.Bottom - 38, 62, 32),
            23, p.Foreground, true);
        float thickness = Math.Max(5f, p.Tokens.Metric(ThemeMetric.MeterBarHeight));
        var bar = new RectangleF(face.X + 76, face.Bottom - 21 - thickness / 2, face.Width - 92, thickness);
        CompactRenderer.Fill(g, bar, p.Track, p.MeterBarRadius);
        bar.Width *= level / 100f;
        CompactRenderer.Fill(g, bar, ThemePalette.LevelColorFor(p.ThemeKey, level, p.Tokens.IsNight), p.MeterBarRadius);
    }

    static void Segments(Graphics g, ThemePalette p) {
        ThemeSurfaceRenderer.DrawWell(g, new RectangleF(148, 240, 356, 38), p);
        string[] labels = { "Overview", "Battery", "History" };
        for (int i = 0; i < labels.Length; i++) {
            var tab = new RectangleF(152 + i * 116, 244, 116, 30);
            if (i == 0) ThemeSurfaceRenderer.DrawSegment(g, tab, p, true);
            Label(g, labels[i], tab, 15, i == 0 ? p.Tokens[ThemeColor.SegmentActiveInk] : p.Muted,
                i == 0, StringAlignment.Center);
        }
    }

    static void Render(string path, ThemePalette p, Bitmap mouse, Bitmap headset) {
        using (var scene = new Bitmap(Width * Scale, Height * Scale, PixelFormat.Format32bppRgb))
        using (var image = new Bitmap(360, 202, PixelFormat.Format32bppRgb)) {
            // Pin the offscreen canvas and text settings independently of desktop scaling.
            scene.SetResolution(96f, 96f);
            image.SetResolution(96f, 96f);
            using (var g = Graphics.FromImage(scene)) {
                g.PageUnit = GraphicsUnit.Pixel;
                g.ScaleTransform(Scale, Scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.TextContrast = 4;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                ThemeSurfaceRenderer.DrawCanvas(g, new RectangleF(0, 0, Width, Height), p);
                Rail(g, p);
                Toolbar(g, p);
                Device(g, p, 148, mouse, "ATK A9 Air+", 82);
                Device(g, p, 332, headset, "Cloud III", 64);
                Segments(g, p);
            }
            using (var g = Graphics.FromImage(image))
            using (var wrap = new ImageAttributes()) {
                wrap.SetWrapMode(WrapMode.TileFlipXY);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(scene, new Rectangle(0, 0, image.Width, image.Height), 0, 0,
                    scene.Width, scene.Height, GraphicsUnit.Pixel, wrap);
            }
            image.Save(path, ImageFormat.Png);
        }
    }

    static void Main(string[] args) {
        VisualDesign.HighContrastOverride = false;
        using (var mouse = new Bitmap(Path.Combine(args[1], "default-mouse.png")))
        using (var headset = new Bitmap(Path.Combine(args[1], "default-headset.png"))) {
            foreach (string style in ThemeTokens6.Keys) foreach (bool dark in new[] { false, true }) {
                string file = "theme-" + style + (dark ? "-dark.png" : "-light.png");
                Render(Path.Combine(args[0], file), ThemePalette.For(style, dark), mouse, headset);
            }
        }
    }
}
'@

$work = Join-Path ([IO.Path]::GetTempPath()) ('myfinder-theme-previews-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $source = Join-Path $work 'ThemePreviewGenerator.cs'
    $exe = Join-Path $work 'ThemePreviewGenerator.exe'
    Set-Content -LiteralPath $source -Value $generator -Encoding ASCII
    $app = @(Get-DeviceBatteryCSharpSources $root | ForEach-Object { $_.FullName })
    $refs = @('/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:Accessibility.dll',
        '/reference:System.Runtime.Serialization.dll', '/reference:System.IO.Compression.dll', '/reference:System.IO.Compression.FileSystem.dll')
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /nowarn:0649 /main:ThemePreviewGenerator $refs ("/out:" + $exe) $source $app
    if ($LASTEXITCODE) { throw 'Theme preview generator compile failed.' }
    & $exe $work (Join-Path $root 'plugins\transparent-skin-widget\assets\defaults')
    if ($LASTEXITCODE) { throw 'Theme preview render failed.' }

    # Use the repository's deterministic PNG-8 codec, with no third-party packages.
    $encode = @'
import runpy, sys
from pathlib import Path

codec = runpy.run_path(sys.argv[1])
files = sorted(Path(sys.argv[2]).glob("theme-*.png"))
if len(files) != 12:
    raise ValueError("Expected 12 previews")
total = 0
for path in files:
    w, h, rgba = codec["decode_png_rgba"](path.read_bytes())
    palette, indices = codec["quantize"](w, h, rgba, 256)
    png = codec["encode_png8"](w, h, palette, indices)
    path.write_bytes(png)
    print(path.name, len(png))
    total += len(png)
print("Total bytes:", total)
if total > 260000:
    raise ValueError("Theme preview budget exceeded")
'@
    $encode | & $python -X utf8 -I -B - (Join-Path $PSScriptRoot 'prepare_v23_ui_assets.py') $work
    if ($LASTEXITCODE) { throw 'Theme preview PNG encoding failed.' }
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    Get-ChildItem -LiteralPath $work -File -Filter 'theme-*.png' | Copy-Item -Destination $OutputDirectory -Force
} finally {
    $dir = Get-Item -LiteralPath $work
    if ($dir.FullName -eq $work -and -not ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
