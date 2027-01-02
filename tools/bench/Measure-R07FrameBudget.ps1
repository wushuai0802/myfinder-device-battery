<#
.SYNOPSIS
    Runs an isolated R-07 zero-copy LayeredSurface frame-budget benchmark (1.0x / 1.5x / 2.0x DPI).

.DESCRIPTION
    Compiles an x64 harness inside %TEMP% using the repository's real LayeredSurface,
    TaskbarOverlayRenderer, CompactRenderer, and MicroAnimationController sources, then commits
    real CreateDIBSection + UpdateLayeredWindow frames to an off-screen hidden layered HWND.
    Verifies host %LocalAppData% supporter-trial.dat fingerprint is unchanged.
#>
[CmdletBinding()]
param(
    [ValidateRange(10, 100)]
    [int]$WarmupFrames = 30,
    [ValidateRange(50, 1000)]
    [int]$TimedFrames = 300
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repoRoot 'scripts\Manifest.Common.ps1')

function Get-HostFingerprint([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return 'ABSENT' }
    $info = Get-Item -LiteralPath $Path -Force
    $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    return "$($info.Length):$hash"
}

$hostTrial = Join-Path $env:LOCALAPPDATA 'MyFinderDeviceBattery\supporter-trial.dat'
$beforeTrial = Get-HostFingerprint $hostTrial

$sandbox = Join-Path $env:TEMP ('myfinder-r07-bench-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null

$prevDataDir = $env:MYFINDER_DATA_DIR
$prevSkinDir = $env:MYFINDER_SKIN_DATA_DIR
$env:MYFINDER_DATA_DIR = Join-Path $sandbox 'env-data'
$env:MYFINDER_SKIN_DATA_DIR = Join-Path $sandbox 'env-skin'
New-Item -ItemType Directory -Path $env:MYFINDER_DATA_DIR, $env:MYFINDER_SKIN_DATA_DIR -Force | Out-Null

try {
    $compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework csc.exe is unavailable.' }

    $csPath = Join-Path $sandbox 'R07FrameBench.cs'
    $csCode = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class R07FrameBench {
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const uint GR_GDIOBJECTS = 0;
    const uint GR_USEROBJECTS = 1;

    [DllImport("user32.dll")]
    static extern uint GetGuiResources(IntPtr process, uint flags);

    sealed class OffscreenLayeredHost : Form {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams {
            get {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }
        internal OffscreenLayeredHost() {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-10000, -10000);
            Size = new Size(32, 32);
        }
    }

    struct BenchResult {
        internal string Name;
        internal float Dpi;
        internal int PhysW;
        internal int PhysH;
        internal double P50;
        internal double P95;
        internal double P99;
        internal double Max;
        internal long BufferAllocs;
        internal int GdiDelta;
        internal int UserDelta;
    }

    static double Percentile(double[] sorted, double p) {
        if (sorted.Length == 0) return 0.0;
        double rank = (p / 100.0) * (sorted.Length - 1);
        int lo = (int)Math.Floor(rank);
        int hi = (int)Math.Ceiling(rank);
        if (lo == hi) return Math.Round(sorted[lo], 4);
        double frac = rank - lo;
        return Math.Round(sorted[lo] + frac * (sorted[hi] - sorted[lo]), 4);
    }

    static int Handles(uint kind) {
        using (var proc = Process.GetCurrentProcess()) {
            return (int)GetGuiResources(proc.Handle, kind);
        }
    }

    static BenchResult MeasureCase(string name, float dpi, Size logicalSize, int warmup, int timed, Action<LayeredSurface, IntPtr, Size, float, int> draw) {
        using (var host = new OffscreenLayeredHost())
        using (var surface = new LayeredSurface()) {
            host.CreateControl();
            host.Show();
            Application.DoEvents();
            IntPtr hwnd = host.Handle;
            var phys = LayeredSurface.ComputePhysicalSize(logicalSize, dpi);

            for (int i = 0; i < warmup; i++) {
                draw(surface, hwnd, logicalSize, dpi, i);
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int gdi0 = Handles(GR_GDIOBJECTS);
            int user0 = Handles(GR_USEROBJECTS);

            var samples = new double[timed];
            double ticksToMs = 1000.0 / Stopwatch.Frequency;
            var sw = new Stopwatch();
            for (int i = 0; i < timed; i++) {
                sw.Restart();
                draw(surface, hwnd, logicalSize, dpi, warmup + i);
                sw.Stop();
                samples[i] = sw.ElapsedTicks * ticksToMs;
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int gdi1 = Handles(GR_GDIOBJECTS);
            int user1 = Handles(GR_USEROBJECTS);

            Array.Sort(samples);
            return new BenchResult {
                Name = name,
                Dpi = dpi,
                PhysW = phys.Width,
                PhysH = phys.Height,
                P50 = Percentile(samples, 50),
                P95 = Percentile(samples, 95),
                P99 = Percentile(samples, 99),
                Max = Math.Round(samples[samples.Length - 1], 4),
                BufferAllocs = surface.BufferAllocationCount,
                GdiDelta = gdi1 - gdi0,
                UserDelta = user1 - user0
            };
        }
    }

    static List<TaskbarOverlayRenderer.Item> MakeItems(int count) {
        var list = new List<TaskbarOverlayRenderer.Item> {
            new TaskbarOverlayRenderer.Item { Id = "m1", Name = "ATK A9 Air", Kind = "mouse", Percent = 84, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "k1", Name = "VGN Neon75", Kind = "keyboard", Percent = 62, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "h1", Name = "MCHOSE V9", Kind = "headset", Percent = 18, Fresh = true, Charging = true, Low = true },
            new TaskbarOverlayRenderer.Item { Id = "g1", Name = "Xbox Pad", Kind = "gamepad", Percent = 47, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "m2", Name = "Dareu A950", Kind = "mouse", Percent = 91, Fresh = true },
            new TaskbarOverlayRenderer.Item { Id = "e1", Name = "Buds Pro", Kind = "earbuds", Percent = 75, Fresh = true }
        };
        if (count < list.Count) return list.GetRange(0, count);
        return list;
    }

    static void CommitOrThrow(LayeredSurface surface, IntPtr hwnd, Size logical, float dpi, byte opacity, Action<Graphics, SizeF> paint, string label) {
        bool ok = surface.Commit(hwnd, new Point(-10000, -10000), logical, dpi, opacity, paint);
        if (!ok) throw new InvalidOperationException("LayeredSurface.Commit failed for " + label + " (win32=" + surface.LastWin32Error + ")");
    }

    static string F(double v) { return v.ToString("0.000", CultureInfo.InvariantCulture); }

    [STAThread]
    static int Main(string[] args) {
        int warmup = args.Length > 0 ? Int32.Parse(args[0], CultureInfo.InvariantCulture) : 30;
        int timed = args.Length > 1 ? Int32.Parse(args[1], CultureInfo.InvariantCulture) : 300;
        NativeDisplay.EnableDpiAwareness();

        var prevPref = DeviceSettings.Current;
        var pref = new AudioBindings { Theme = "dark", ThemeStyle = "graphite", RememberReadings = false, PanelLayout = "ring" };
        DeviceSettings.UseTransientConfiguration(pref);

        var darkPal = ThemePalette.For("graphite", true);
        var darkBackdrop = BackdropColorSampler.FromSolidColor(Color.FromArgb(24, 26, 30), false, true, true);
        var items3 = MakeItems(3);
        var items6 = MakeItems(6);
        var results = new List<BenchResult>();
        float[] dpis = new[] { 1.0f, 1.5f, 2.0f };

        try {
            // 1. taskbar_3dev_ring_transparent
            foreach (float dpi in dpis) {
                Size sz = TaskbarOverlayRenderer.ComputeLogicalSize(items3, true, false, 48f, "standard", "ring");
                results.Add(MeasureCase("taskbar_3dev_ring_transparent", dpi, sz, warmup, timed, delegate(LayeredSurface s, IntPtr h, Size l, float d, int i) {
                    CommitOrThrow(s, h, l, d, 255, delegate(Graphics g, SizeF fs) {
                        TaskbarOverlayRenderer.Paint(g, fs, items3, true, darkPal, true, false, darkBackdrop, "transparent", 0, "tricolor", null, null, "sleep_label", "ring");
                    }, "taskbar_3dev_ring_transparent");
                }));
            }

            // 2. taskbar_6dev_matrix_card
            foreach (float dpi in dpis) {
                Size sz = TaskbarOverlayRenderer.ComputeLogicalSize(items6, true, false, 48f, "standard", "matrix");
                results.Add(MeasureCase("taskbar_6dev_matrix_card", dpi, sz, warmup, timed, delegate(LayeredSurface s, IntPtr h, Size l, float d, int i) {
                    CommitOrThrow(s, h, l, d, 255, delegate(Graphics g, SizeF fs) {
                        TaskbarOverlayRenderer.Paint(g, fs, items6, true, darkPal, true, false, darkBackdrop, "card", 100, "tricolor", null, null, "sleep_label", "matrix");
                    }, "taskbar_6dev_matrix_card");
                }));
            }

            // 3. taskbar_6dev_vertical_native
            foreach (float dpi in dpis) {
                Size sz = TaskbarOverlayRenderer.ComputeLogicalSize(items6, true, true, 62f, "standard", "native");
                results.Add(MeasureCase("taskbar_6dev_vertical_native", dpi, sz, warmup, timed, delegate(LayeredSurface s, IntPtr h, Size l, float d, int i) {
                    CommitOrThrow(s, h, l, d, 255, delegate(Graphics g, SizeF fs) {
                        TaskbarOverlayRenderer.Paint(g, fs, items6, true, darkPal, true, true, darkBackdrop, "card", 100, "tricolor", null, null, "sleep_label", "native");
                    }, "taskbar_6dev_vertical_native");
                }));
            }

            // 4. popup_6dev_dark
            using (var owner = new TrayContext(false,
                delegate(bool force) { return new MouseSnapshot { Battery = new BatteryReading { Percent = 84, TimestampUtc = DateTime.UtcNow } }; },
                delegate(int stage) { return null; },
                null, null, false, null, null, null, delegate { return false; }, null, null, null, null,
                delegate(AudioBindings cfg) { DeviceSettings.UseTransientConfiguration(cfg); })) {
                owner.NativeMousePresent = true;
                owner.Current = new BatteryReading { Percent = 84, TimestampUtc = DateTime.UtcNow };
                string nowIso = DateTime.UtcNow.ToString("o");
                owner.WirelessDevices = new[] {
                    new WirelessDevice { Id = "b-kb", Name = "VGN Neon75", Kind = "keyboard", Provider = "fixture", Percent = 62, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso },
                    new WirelessDevice { Id = "b-hs", Name = "MCHOSE V9", Kind = "headset", Provider = "fixture", Percent = 18, Charging = true, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso },
                    new WirelessDevice { Id = "b-gp", Name = "Xbox Pad", Kind = "gamepad", Provider = "fixture", Percent = 47, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso },
                    new WirelessDevice { Id = "b-m2", Name = "Dareu A950", Kind = "mouse", Provider = "fixture", Percent = 91, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso },
                    new WirelessDevice { Id = "b-eb", Name = "Buds Pro", Kind = "earbuds", Provider = "fixture", Percent = 75, Fresh = true, Online = true, ConnectionState = "connected", MeasurementState = "current", ConfirmedAtUtc = nowIso }
                };
                var layout = WirelessLayout.Build(owner, 0, 1000);
                var feedback = new PanelFeedback();
                foreach (float dpi in dpis) {
                    results.Add(MeasureCase("popup_6dev_dark", dpi, layout.Size, warmup, timed, delegate(LayeredSurface s, IntPtr h, Size l, float d, int i) {
                        CommitOrThrow(s, h, l, d, 255, delegate(Graphics g, SizeF fs) {
                            CompactRenderer.PaintWireless(g, owner, layout, true, feedback);
                        }, "popup_6dev_dark");
                    }));
                }
            }

            // 5. microanim_6dev_ring_frosted (2.0x DPI active pulse/phase)
            var micro = new MicroAnimationController();
            micro.ResetImmediate(items6, "ring", true, "standard");
            Size microSz = TaskbarOverlayRenderer.ComputeLogicalSize(items6, true, false, 48f, "standard", "ring");
            results.Add(MeasureCase("microanim_6dev_ring_frosted", 2.0f, microSz, warmup, timed, delegate(LayeredSurface s, IntPtr h, Size l, float d, int i) {
                double phase = (i % 60) / 60.0;
                float hoverX = (float)(l.Width * phase);
                CommitOrThrow(s, h, l, d, 255, delegate(Graphics g, SizeF fs) {
                    micro.PaintHorizontalTaskbarPill(g, new RectangleF(0f, 0f, fs.Width, fs.Height), "ring", "tricolor", true, darkBackdrop, "frosted", 88, phase, hoverX, 0f, null, null, "standard");
                }, "microanim_6dev_ring_frosted");
            }));
        } finally {
            DeviceSettings.UseTransientConfiguration(prevPref);
        }

        double maxP95 = 0.0;
        string worst = "";
        bool zeroRealloc = true;
        foreach (var r in results) {
            if (r.BufferAllocs != 1) zeroRealloc = false;
            if (r.P95 > maxP95) {
                maxP95 = r.P95;
                worst = r.Name + "@" + r.Dpi.ToString("0.0", CultureInfo.InvariantCulture) + "x";
            }
        }
        string rec = maxP95 > 8.33 ? "GO_INVESTIGATE" : "NO_GO";
        var sb = new StringBuilder();
        sb.Append("{\"warmupFrames\":").Append(warmup)
          .Append(",\"timedFrames\":").Append(timed)
          .Append(",\"zeroReallocVerified\":").Append(zeroRealloc.ToString().ToLowerInvariant())
          .Append(",\"maxP95Ms\":").Append(F(maxP95))
          .Append(",\"worstCase\":\"").Append(worst).Append("\"")
          .Append(",\"recommendation\":\"").Append(rec).Append("\"")
          .Append(",\"budgetsMs\":{\"hz60\":16.67,\"hz120\":8.33,\"hz144\":6.94,\"hz240\":4.17}")
          .Append(",\"cases\":[");
        for (int i = 0; i < results.Count; i++) {
            var r = results[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"name\":\"").Append(r.Name).Append("\",\"dpi\":").Append(r.Dpi.ToString("0.0", CultureInfo.InvariantCulture))
              .Append(",\"phys\":\"").Append(r.PhysW).Append('x').Append(r.PhysH).Append("\"")
              .Append(",\"p50Ms\":").Append(F(r.P50))
              .Append(",\"p95Ms\":").Append(F(r.P95))
              .Append(",\"p99Ms\":").Append(F(r.P99))
              .Append(",\"maxMs\":").Append(F(r.Max))
              .Append(",\"bufferAllocs\":").Append(r.BufferAllocs)
              .Append(",\"gdiDelta\":").Append(r.GdiDelta)
              .Append(",\"userDelta\":").Append(r.UserDelta)
              .Append('}');
        }
        sb.Append("]}");
        Console.WriteLine(sb.ToString());
        return 0;
    }
}
'@
    [IO.File]::WriteAllText($csPath, $csCode, (New-Object Text.UTF8Encoding($false)))

    $appSources = @(Get-DeviceBatteryCSharpSources $repoRoot | ForEach-Object { $_.FullName })
    $resources = @('/resource:' + (Join-Path $repoRoot 'engine\device_pack_schema.json') + ',DevicePackSchema')
    foreach ($res in @(@{ Name = 'SupportConfig'; File = 'support-config.json' }, @{ Name = 'SupportWeChatQr'; File = 'wechat-qr.png' })) {
        $resPath = Join-Path (Join-Path $repoRoot 'assets\donate') $res.File
        if (Test-Path -LiteralPath $resPath -PathType Leaf) { $resources += '/resource:' + $resPath + ',' + $res.Name }
    }
    foreach ($preview in @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'assets\companions') -Filter '*.png' -File | Sort-Object Name)) {
        $resources += '/resource:' + $preview.FullName + ',CompanionPreview.' + $preview.Name
    }
    foreach ($preview in @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'assets\themes') -Filter '*.png' -File | Sort-Object Name)) {
        $resources += '/resource:' + $preview.FullName + ',ThemePreview.' + $preview.Name
    }

    $exePath = Join-Path $sandbox 'R07FrameBench.exe'
    & $compiler /nologo /nowarn:0649 /target:exe /platform:x64 /optimize+ /define:MYFINDER_TESTS /main:R07FrameBench `
        /reference:System.Runtime.Serialization.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:Accessibility.dll `
        /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll `
        ("/out:$exePath") $resources $appSources $csPath
    if ($LASTEXITCODE -ne 0) { throw 'Failed to compile R07FrameBench.exe' }

    $rawJson = & $exePath $WarmupFrames $TimedFrames
    if ($LASTEXITCODE -ne 0) { throw "R07FrameBench.exe failed with exit code $LASTEXITCODE" }
    $doc = ($rawJson | Select-Object -Last 1) | ConvertFrom-Json

    $afterTrial = Get-HostFingerprint $hostTrial
    $hostClean = ($afterTrial -ceq $beforeTrial)
    if (-not $hostClean) { throw "BENCH FAIL: Host supporter-trial.dat changed ($beforeTrial -> $afterTrial)" }
    $doc | Add-Member -MemberType NoteProperty -Name hostPollution -Value (-not $hostClean) -Force
    $doc | ConvertTo-Json -Depth 6
} finally {
    $env:MYFINDER_DATA_DIR = $prevDataDir
    $env:MYFINDER_SKIN_DATA_DIR = $prevSkinDir
    if (Test-Path -LiteralPath $sandbox) {
        Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
    }
}
