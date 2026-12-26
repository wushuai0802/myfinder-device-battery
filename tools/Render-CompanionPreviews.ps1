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

    static void SaveTone(string dir, string name, Size size, PluginAppearance look, Action<Graphics, SizeF, PluginAppearance> tonePaint) {
        string path = Path.Combine(dir, name + ".png");
        Action<Graphics, SizeF> paint = delegate(Graphics g, SizeF s) { tonePaint(g, s, look); };
        using (Bitmap shot = DibLayeredSurface.RenderToBitmap(size, Scale, paint))
        using (Bitmap flat = shot.Clone(new Rectangle(0, 0, shot.Width, shot.Height), PixelFormat.Format32bppArgb)) {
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
    & $exe $OutputDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Companion preview generator failed.' }
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
