# Renders the companion preview thumbnails in assets/companions from the plugin's own drawing code.
# Every variant is written twice: <name>-light.png (day) and <name>-dark.png (night), 32 images in all.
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
    const float Scale = 1.5f;
    static readonly DateTime Shown = new DateTime(2026, 5, 20, 10, 8, 0);

    static CompanionViewState State() {
        return new CompanionViewState {
            Connection = ApiConnectionState.Connected,
            Snapshot = new ApiSnapshot {
                Schema = 1,
                ContractVersion = 6,
                Capabilities = new[] { "output_toggle" },
                AudioControlAuthorized = true,
                VisualPreferences = new ApiVisualPreferences(),
                Devices = new List<ApiDeviceSnapshot> {
                    new ApiDeviceSnapshot { Id = "m", Name = "\u65e0\u7ebf\u9f20\u6807", Kind = "mouse", Capability = "battery", Percent = 82, Online = true },
                    new ApiDeviceSnapshot { Id = "k", Name = "\u65e0\u7ebf\u952e\u76d8", Kind = "keyboard", Capability = "battery", Percent = 64, Online = true }
                },
                Audio = new ApiAudioState { Available = true, OutputMuted = false, VolumePercent = 65, MicAvailable = true, MicMuted = false, SpeakerAvailable = true, HeadsetAvailable = true, ActiveOutput = "headset" }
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
        ShellSpec shell = ShellCatalog.Available(ShellCatalog.ClockFor(rank));
        int layoutRank = shell != null ? 2 : rank;
        Save(dir, name, FlipClockRenderer.Measure(layoutRank), delegate(Graphics g, SizeF s, PluginAppearance look) { FlipClockRenderer.Paint(g, s, State(), layoutRank, Shown, null, 1f, look, null, shell, rank); });
    }

    static void Figurine(string dir, string name, int rank) {
        CompanionViewState state = State();
        ShellSpec shell = ShellCatalog.Available(ShellCatalog.PedestalFor(rank));
        Save(dir, name, PedestalRenderer.LogicalSize, delegate(Graphics g, SizeF s, PluginAppearance look) {
            using (var cache = new PedestalCache()) {
                Bitmap art = cache.Get(PedestalRenderer.LogicalSize, Scale, rank, "mouse", DefaultStudio.Get("mouse"), "studio", PedestalRenderer.RimLevel(state.Audio), look, shell, rank);
                PedestalRenderer.Paint(g, art, state.Primary, rank, look, shell);
            }
        });
    }

    static void ConsolePanel(string dir, string name, int rank) {
        ShellSpec shell = ShellCatalog.Available(ShellCatalog.ConsoleFor(rank));
        ConsoleLayout layout = ConsoleLayout.For(rank, shell);
        Save(dir, name, ConsoleRenderer.Measure(layout.VariantRank), delegate(Graphics g, SizeF s, PluginAppearance look) { ConsoleRenderer.Paint(g, s, State(), layout, null, ConsoleRegion.None, false, true, true, look, null); });
    }

    static void Pixel(string dir, string name, int rank, int character) {
        Save(dir, name, PixelCompanionRenderer.LogicalSize, delegate(Graphics g, SizeF s, PluginAppearance look) { PixelCompanionRenderer.Paint(g, s, State(), rank, character, look, null, 0, false); });
    }

    static int Main(string[] args) {
        string dir = args[0];
        if (args.Length > 1 && Directory.Exists(args[1])) {
            UiV2Assets.SetDirectoryOverride(args[1]);
        }
        Clock(dir, "flip-clock-vu-free", 0);
        Clock(dir, "flip-clock-vu-supporter", 1);
        Clock(dir, "flip-clock-vu-coffee", 2);
        Clock(dir, "flip-clock-vu-founder", 3);
        Figurine(dir, "figurine-pedestal-free", 0);
        Figurine(dir, "figurine-pedestal-supporter", 1);
        Figurine(dir, "figurine-pedestal-coffee", 2);
        Figurine(dir, "figurine-pedestal-founder", 3);
        ConsolePanel(dir, "acoustic-console-free", 0);
        ConsolePanel(dir, "acoustic-console-supporter", 1);
        ConsolePanel(dir, "acoustic-console-coffee", 2);
        ConsolePanel(dir, "acoustic-console-founder", 3);
        // Slime, dino, felikit and drakling: the pet each tier unlocks.
        Pixel(dir, "pixel-companion-free", 0, 0);
        Pixel(dir, "pixel-companion-supporter", 1, 3);
        Pixel(dir, "pixel-companion-coffee", 2, 4);
        Pixel(dir, "pixel-companion-founder", 3, 5);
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
    $sharedSources = @(Get-ChildItem -LiteralPath (Join-Path $root 'scripts\src\Shared') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
    $studio = @(foreach ($kind in 'mouse', 'keyboard', 'headset', 'earbuds', 'gamepad') {
        '/resource:' + (Join-Path $plugin ('assets\defaults\default-' + $kind + '.png')) + ',DefaultStudio.' + $kind
    })
    $exe = Join-Path $work 'CompanionPreviewGenerator.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /warn:0 /main:CompanionPreviewGenerator /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Runtime.Serialization.dll $studio ('/out:' + $exe) $generatorPath $sources $sharedSources
    if ($LASTEXITCODE -ne 0) { throw 'Companion preview generator compile failed.' }
    $uiV2Dir = Join-Path $root 'assets\ui-v2'
    & $exe $work $uiV2Dir
    if ($LASTEXITCODE -ne 0) { throw 'Companion preview generator failed.' }
    $python = Join-Path $root 'engine\runtime\python.exe'
    if (-not (Test-Path -LiteralPath $python -PathType Leaf)) { $python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source }
    # Use the same dependency-free PNG-8 encoder as the loose UI assets. Publish only a complete set.
    $optPy = @'
import runpy, sys
from pathlib import Path

codec = runpy.run_path(sys.argv[1])
previews = sorted(Path(sys.argv[2]).glob("*.png"))
if len(previews) != 32:
    raise ValueError("Expected 32 day/night companion previews, got %d" % len(previews))

def add_accents(w, h, pixels, palette, indices, count):
    """Give small but meaningful colours (status LEDs, meter cells) their own slots; the quantizer averages them away."""
    chosen = bytearray(indices)
    palette = list(palette)
    for _ in range(count):
        buckets = {}
        for i in range(w * h):
            o = i * 4
            if pixels[o + 3] != 255:
                continue
            c, q = pixels[o:o + 3], palette[chosen[i]]
            # Hue error only: a lightness step on brushed metal is not an accent.
            d = [c[k] - q[k] for k in range(3)]
            hue = max(d) - min(d)
            if hue < 40:
                continue
            b = buckets.setdefault((c[0] >> 5, c[1] >> 5, c[2] >> 5), [0, 0, 0, 0, 0])
            b[0] += 1
            b[1] += c[0]
            b[2] += c[1]
            b[3] += c[2]
            b[4] += hue * hue
        if not buckets:
            break
        n, r, g, b, _score = max(buckets.values(), key=lambda v: v[4])
        accent = (r // n, g // n, b // n, 255)
        palette.append(accent)
        slot = len(palette) - 1
        for i in range(w * h):
            o = i * 4
            if pixels[o + 3] == 255:
                q = palette[chosen[i]]
                old = sum((pixels[o + k] - q[k]) ** 2 for k in range(3))
                if sum((pixels[o + k] - accent[k]) ** 2 for k in range(3)) < old:
                    chosen[i] = slot
    return palette, chosen


total = 0
for path in previews:
    w, h, pixels = codec["decode_png_rgba"](path.read_bytes())
    # Keep rich shades on shells and voxel pets; 1.5x previews fit 32 PNG-8 images cleanly inside <= 340 KB.
    if path.name.startswith("pixel-companion-"):
        colors = 40
    elif "-coffee-" in path.name or "-founder-" in path.name or "-supporter-" in path.name:
        colors = 32
    else:
        colors = 24
    accents = 6 if path.name.startswith("acoustic-console-") else 0
    palette, indices = codec["quantize"](w, h, pixels, colors - accents, iterations=5)
    palette, indices = add_accents(w, h, pixels, palette, indices, accents)
    png = codec["encode_png8"](w, h, palette, indices)
    if not codec["corners_transparent_rgba"](*codec["decode_png_rgba"](png)):
        raise ValueError("Opaque corner in " + path.name)
    path.write_bytes(png)
    total += len(png)
print("PNG-8: %d previews, %d bytes" % (len(previews), total))
if total > 340000:
    total = 0
    for path in previews:
        w, h, pixels = codec["decode_png_rgba"](path.read_bytes())
        colors = 32 if path.name.startswith("pixel-companion-") else 24
        palette, indices = codec["quantize"](w, h, pixels, colors, iterations=5)
        png = codec["encode_png8"](w, h, palette, indices)
        if not codec["corners_transparent_rgba"](*codec["decode_png_rgba"](png)):
            raise ValueError("Opaque corner in " + path.name)
        path.write_bytes(png)
        total += len(png)
    print("PNG-8 pass 2: %d previews, %d bytes" % (len(previews), total))
if total > 340000:
    raise ValueError("Companion preview budget exceeded: %d > 340000" % total)
'@
    $optPy | & $python -X utf8 -I -B - (Join-Path $PSScriptRoot 'prepare_v23_ui_assets.py') $work
    if ($LASTEXITCODE -ne 0) { throw 'Companion preview PNG optimization failed.' }
    Get-ChildItem -LiteralPath $work -File -Filter '*.png' | Copy-Item -Destination $OutputDirectory -Force
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
