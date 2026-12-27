# Renders the companion preview thumbnails in assets/companions from the plugin's own drawing code.
# Every variant is written twice: <name>-light.png (day) and <name>-dark.png (night), 22 images in all.
# Output is deterministic: fixed time, fixed battery levels, embedded studio images, no user data.
param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$plugin = Join-Path $root 'plugins\transparent-skin-widget'
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'assets\companions' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path

$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework 4.x csc.exe is unavailable.' }

$generator = @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using MyFinderSkinWidget;

static class CompanionPreviewGenerator {
    const float Scale = 2f;
    static readonly DateTime Shown = new DateTime(2026, 5, 20, 10, 8, 0);

    static CompanionViewState State() {
        return new CompanionViewState {
            Connection = ApiConnectionState.Connected,
            Snapshot = new ApiSnapshot {
                Schema = 1,
                VisualPreferences = new ApiVisualPreferences(),
                Devices = new List<ApiDeviceSnapshot> {
                    new ApiDeviceSnapshot { Id = "m", Name = "\u65e0\u7ebf\u9f20\u6807", Kind = "mouse", Capability = "battery", Percent = 82, Online = true },
                    new ApiDeviceSnapshot { Id = "k", Name = "\u65e0\u7ebf\u952e\u76d8", Kind = "keyboard", Capability = "battery", Percent = 64, Online = true }
                },
                Audio = new ApiAudioState { Available = true, OutputMuted = false, VolumePercent = 65, MicAvailable = true, MicMuted = false }
            }
        };
    }

    static void Save(string dir, string name, Size size, Action<Graphics, SizeF, PluginAppearance> paint) {
        SaveTone(dir, name + "-light", size, PluginAppearance.Day, paint);
        SaveTone(dir, name + "-dark", size, PluginAppearance.Night, paint);
    }

    static void NormalizePixels(Bitmap bmp, bool preserveExactRgb) {
        Rectangle rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try {
            int count = data.Width * data.Height;
            int[] px = new int[count];
            for (int y = 0; y < data.Height; y++) {
                IntPtr rowPtr = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
                System.Runtime.InteropServices.Marshal.Copy(rowPtr, px, 0, data.Width);
                for (int x = 0; x < data.Width; x++) {
                    int argb = px[x];
                    int a = (argb >> 24) & 0xFF;
                    if (a == 0) {
                        px[x] = 0;
                    } else if (!preserveExactRgb) {
                        int r = (argb >> 16) & 0xFC;
                        int g = (argb >> 8) & 0xFC;
                        int b = argb & 0xFC;
                        px[x] = (a << 24) | (r << 16) | (g << 8) | b;
                    }
                }
                System.Runtime.InteropServices.Marshal.Copy(px, 0, rowPtr, data.Width);
            }
        } finally {
            bmp.UnlockBits(data);
        }
    }

    static void SaveTone(string dir, string name, Size size, PluginAppearance look, Action<Graphics, SizeF, PluginAppearance> tonePaint) {
        string path = Path.Combine(dir, name + ".png");
        Action<Graphics, SizeF> paint = delegate(Graphics g, SizeF s) { tonePaint(g, s, look); };
        using (Bitmap shot = DibLayeredSurface.RenderToBitmap(size, Scale, paint))
        using (Bitmap flat = shot.Clone(new Rectangle(0, 0, shot.Width, shot.Height), PixelFormat.Format32bppArgb)) {
            NormalizePixels(flat, name.StartsWith("pixel-", StringComparison.OrdinalIgnoreCase));
            flat.SetResolution(96f, 96f);
            flat.Save(path, ImageFormat.Png);
            Console.WriteLine(name + ".png " + flat.Width + "x" + flat.Height + " " + new FileInfo(path).Length);
        }
    }

    static void Clock(string dir, string name, int rank) {
        Save(dir, name, FlipClockRenderer.Measure(rank), delegate(Graphics g, SizeF s, PluginAppearance look) { FlipClockRenderer.Paint(g, s, State(), rank, Shown, null, 1f, look); });
    }

    static void Figurine(string dir, string name, int rank) {
        CompanionViewState state = State();
        Save(dir, name, PedestalRenderer.LogicalSize, delegate(Graphics g, SizeF s, PluginAppearance look) {
            using (var cache = new PedestalCache()) {
                Bitmap art = cache.Get(PedestalRenderer.LogicalSize, Scale, rank, "mouse", DefaultStudio.Get("mouse"), "studio", PedestalRenderer.RimLevel(state.Audio), look);
                PedestalRenderer.Paint(g, art, state.Primary, rank, look);
            }
        });
    }

    static void ConsolePanel(string dir, string name, int rank) {
        Save(dir, name, ConsoleRenderer.Measure(rank), delegate(Graphics g, SizeF s, PluginAppearance look) { ConsoleRenderer.Paint(g, s, State(), rank, null, ConsoleRegion.None, false, look); });
    }

    static void Pixel(string dir, string name, int rank, int character) {
        Save(dir, name, PixelCompanionRenderer.LogicalSize, delegate(Graphics g, SizeF s, PluginAppearance look) { PixelCompanionRenderer.Paint(g, s, State(), rank, character, look); });
    }

    static int Main(string[] args) {
        string dir = args[0];
        Clock(dir, "flip-clock-vu-free", 0);
        Clock(dir, "flip-clock-vu-coffee", 2);
        Figurine(dir, "figurine-pedestal-free", 0);
        Figurine(dir, "figurine-pedestal-supporter", 1);
        Figurine(dir, "figurine-pedestal-founder", 3);
        ConsolePanel(dir, "acoustic-console-free", 0);
        ConsolePanel(dir, "acoustic-console-coffee", 2);
        Pixel(dir, "pixel-companion-free", 0, 0);
        Pixel(dir, "pixel-companion-supporter", 1, 0);
        Pixel(dir, "pixel-companion-founder-cat", 3, 0);
        Pixel(dir, "pixel-companion-founder-astro", 3, 1);
        return 0;
    }
}
'@

$work = Join-Path $env:TEMP ('myfinder-companion-previews-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $work -Force | Out-Null
try {
    $generatorPath = Join-Path $work 'CompanionPreviewGenerator.cs'
    Set-Content -LiteralPath $generatorPath -Value $generator -Encoding ASCII
    $sources = @(Get-ChildItem -LiteralPath (Join-Path $plugin 'src') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
    $studio = @(foreach ($kind in 'mouse', 'keyboard', 'headset', 'earbuds', 'gamepad') {
        '/resource:' + (Join-Path $plugin ('assets\defaults\default-' + $kind + '.png')) + ',DefaultStudio.' + $kind
    })
    $exe = Join-Path $work 'CompanionPreviewGenerator.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /warn:0 /main:CompanionPreviewGenerator /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Runtime.Serialization.dll $studio ('/out:' + $exe) $generatorPath $sources
    if ($LASTEXITCODE -ne 0) { throw 'Companion preview generator compile failed.' }
    & $exe $work
    if ($LASTEXITCODE -ne 0) { throw 'Companion preview generator failed.' }
    $python = Join-Path $root 'engine\runtime\python.exe'
    if (-not (Test-Path -LiteralPath $python -PathType Leaf)) { $python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source }
    # Use the same dependency-free PNG-8 encoder as the loose UI assets. Publish only a complete set.
    $optPy = @'
import runpy, sys
from pathlib import Path

codec = runpy.run_path(sys.argv[1])
previews = sorted(Path(sys.argv[2]).glob("*.png"))
if len(previews) != 22:
    raise ValueError("Expected 22 day/night companion previews")
total = 0
for path in previews:
    w, h, pixels = codec["decode_png_rgba"](path.read_bytes())
    # Keep more shades on the fine clock lettering, gold trim and pixel art.
    detail = path.name.startswith(("acoustic-console-coffee", "figurine-pedestal-founder",
                                   "flip-clock-vu-coffee-dark", "pixel-companion-founder"))
    palette, indices = codec["quantize"](w, h, pixels, 48 if detail else 32, iterations=5)
    png = codec["encode_png8"](w, h, palette, indices)
    if not codec["corners_transparent_rgba"](*codec["decode_png_rgba"](png)):
        raise ValueError("Opaque corner in " + path.name)
    path.write_bytes(png)
    total += len(png)
print("PNG-8: %d previews, %d bytes" % (len(previews), total))
if total > 320000:
    raise ValueError("Companion preview budget exceeded")
'@
    $optPy | & $python -X utf8 -I -B - (Join-Path $PSScriptRoot 'prepare_v23_ui_assets.py') $work
    if ($LASTEXITCODE -ne 0) { throw 'Companion preview PNG optimization failed.' }
    Get-ChildItem -LiteralPath $work -File -Filter '*.png' | Copy-Item -Destination $OutputDirectory -Force
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
