using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using MyFinderSkinWidget;

static partial class SkinWidgetTests {
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetGuiResources(IntPtr process, int flags);

    static ApiSnapshot CompanionSnapshot(string tier, int percent, bool charging, bool online) {
        var snap = new ApiSnapshot {
            Schema = 1,
            VisualPreferences = new ApiVisualPreferences(),
            Devices = new List<ApiDeviceSnapshot> {
                new ApiDeviceSnapshot { Id = "h", Name = "Headset", Kind = "headset", Capability = "battery", Percent = 40, Online = online },
                new ApiDeviceSnapshot { Id = "m", Name = "Mouse", Kind = "mouse", Capability = "battery", Percent = percent, Charging = charging, Online = online, Low = percent <= 15 }
            },
            Audio = new ApiAudioState { Available = true, OutputMuted = false, VolumePercent = 40, MicAvailable = true, MicMuted = false }
        };
        if (tier != "free") {
            snap.SupporterSession = new ApiSupporterSession {
                Tier = tier, Ticket = new string('a', 32), Pid = 1234, VerifiedServerPid = 1234, HostVerified = true, RemainingSeconds = 300,
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(300).ToString("o"), ReceivedAtUtc = DateTime.UtcNow, ReceivedAtStopwatch = Stopwatch.GetTimestamp()
            };
        }
        return snap;
    }

    static CompanionViewState CompanionState(string tier, int percent = 60, bool charging = false, bool online = true) {
        return new CompanionViewState { Connection = ApiConnectionState.Connected, Snapshot = CompanionSnapshot(tier, percent, charging, online) };
    }

    static int PixelDifferences(Bitmap a, Bitmap b) {
        if (a.Size != b.Size) return Int32.MaxValue;
        int diff = 0;
        for (int y = 0; y < a.Height; y += 2)
            for (int x = 0; x < a.Width; x += 2)
                if (a.GetPixel(x, y) != b.GetPixel(x, y)) diff++;
        return diff;
    }

    static Bitmap CompanionShot(string id, CompanionViewState state, int character = 0) {
        using (var window = CompanionHost.Create(null, new CompanionSettings { Id = id, Character = character })) {
            window.UtcNow = delegate { return FixedMinute; };
            window.UpdateState(state);
            window.UtcNow = delegate { return DateTime.UtcNow; };
            window.RefreshView();
            window.UtcNow = delegate { return FixedMinute; };
            return window.RenderPreview(1f);
        }
    }

    static readonly DateTime FixedMinute = new DateTime(2026, 12, 25, 4, 30, 5, DateTimeKind.Utc);

    static void PumpFor(int ms) {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(5); }
    }

    static void PumpUntil(Func<bool> done, int timeoutMs) {
        var clock = Stopwatch.StartNew();
        while (!done() && clock.ElapsedMilliseconds < timeoutMs) { Application.DoEvents(); Thread.Sleep(5); }
    }

    static void CompanionTierGatingAndAntiTamper() {
        string[] tiers = { "free", "supporter", "coffee", "founder" };
        int[][] expected = { new[] { 0, 0, 2, 2 }, new[] { 0, 1, 1, 3 }, new[] { 0, 0, 2, 2 }, new[] { 0, 1, 1, 3 } };
        for (int i = 0; i < CompanionIds.All.Length; i++) {
            string id = CompanionIds.All[i];
            int top = expected[i][3];
            for (int t = 0; t < tiers.Length; t++) {
                var ent = CompanionEntitlement.Resolve(id, CompanionSnapshot(tiers[t], 60, false, true), ApiConnectionState.Connected, DateTime.UtcNow);
                Check(ent.VariantRank == expected[i][t] && !ent.IsTrial, id + " at " + tiers[t] + " resolves to variant " + expected[i][t]);
            }
            var trial = CompanionEntitlement.Resolve(id, CompanionSnapshot("trial", 60, false, true), ApiConnectionState.Connected, DateTime.UtcNow);
            Check(trial.IsTrial && trial.VariantRank == top && trial.TrialBadge.StartsWith("典藏试装 · 0", StringComparison.Ordinal), id + " trial previews the top variant with a countdown badge");

            var forged = CompanionSnapshot("founder", 60, false, true);
            Check(CompanionEntitlement.Resolve(id, forged, ApiConnectionState.Offline, DateTime.UtcNow).VariantRank == 0, id + " downgrades when disconnected");
            forged.SupporterSession.Ticket = "";
            Check(CompanionEntitlement.Resolve(id, forged, ApiConnectionState.Connected, DateTime.UtcNow).VariantRank == 0, id + " rejects a missing ticket");
            forged = CompanionSnapshot("founder", 60, false, true);
            forged.SupporterSession.ExpiresAtUtc = DateTime.UtcNow.AddHours(-1).ToString("o");
            Check(CompanionEntitlement.Resolve(id, forged, ApiConnectionState.Connected, DateTime.UtcNow).VariantRank == 0, id + " rejects an expired ticket");
            forged = CompanionSnapshot("free", 60, false, true);
            forged.SupporterSession = new ApiSupporterSession { Tier = "free", TierRank = 3, Ticket = new string('a', 32), Pid = 1, ExpiresAtUtc = DateTime.UtcNow.AddHours(1).ToString("o") };
            Check(CompanionEntitlement.Resolve(id, forged, ApiConnectionState.Connected, DateTime.UtcNow).VariantRank == 0, id + " ignores a forged tierRank");
            forged = CompanionSnapshot("trial", 60, false, true);
            forged.SupporterSession.RemainingSeconds = 0;
            Check(CompanionEntitlement.Resolve(id, forged, ApiConnectionState.Connected, DateTime.UtcNow).VariantRank == 0, id + " drops to free when the trial runs out");

            // P1-2: unverified ticket, PID mismatch, and zero paid grace margin all fail closed
            forged = CompanionSnapshot("founder", 60, false, true);
            forged.SupporterSession.HostVerified = false;
            Check(CompanionEntitlement.Resolve(id, forged, ApiConnectionState.Connected, DateTime.UtcNow).VariantRank == 0, id + " rejects unverified host ticket");
            forged = CompanionSnapshot("trial", 60, false, true);
            forged.SupporterSession.Pid = 9999;
            Check(CompanionEntitlement.Resolve(id, forged, ApiConnectionState.Connected, DateTime.UtcNow).VariantRank == 0, id + " rejects trial with mismatched server PID");
            forged = CompanionSnapshot("founder", 60, false, true);
            forged.SupporterSession.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1).ToString("o");
            Check(CompanionEntitlement.Resolve(id, forged, ApiConnectionState.Connected, DateTime.UtcNow).VariantRank == 0, id + " enforces strict expiry with zero 5-minute grace margin");
        }

        string path = Path.Combine(outputDir, "companion-tamper.json");
        File.WriteAllText(path, "{\"Schema\":1,\"Tier\":\"founder\",\"Companions\":[{\"Id\":\"flip-clock-vu\",\"Enabled\":true,\"VariantRank\":3,\"Tier\":\"founder\",\"AnchorXRatio\":9,\"Character\":77},{\"Id\":\"evil\",\"Enabled\":true},{\"Id\":\"flip-clock-vu\",\"Enabled\":false}]}");
        var loaded = PluginSettings.Load(path);
        Check(loaded.Companions.Count == 4 && loaded.Companions[0].Enabled && loaded.Companions[0].AnchorXRatio == 1.0 && loaded.Companions[0].Character == 0, "settings normalise to the four known forms with clamped values");
        using (var window = CompanionHost.Create(null, loaded.Companions[0])) {
            window.UpdateState(CompanionState("free"));
            Check(window.Entitlement.VariantRank == 0, "edited settings.json cannot raise the tier");
        }
        File.WriteAllText(path, "{\"Schema\":1,\"SkinName\":\"bento-glass.json\"}");
        loaded = PluginSettings.Load(path);
        Check(loaded.Companions.Count == 4 && loaded.Companions.TrueForAll(delegate(CompanionSettings c) { return !c.Enabled; }), "settings written before this feature load with every form disabled");
        loaded.Companions[3].Enabled = true;
        loaded.Companions[3].Character = 1;
        loaded.Companions[3].AnchorXRatio = 0.25;
        PluginSettings.SaveAtomic(path, loaded);
        loaded = PluginSettings.Load(path);
        Check(loaded.Companions[3].Enabled && loaded.Companions[3].Character == 1 && loaded.Companions[3].AnchorXRatio == 0.25, "form switch, position and character persist");

        // P7 6-character support (0..5 preserved, out-of-range clamped safely to 0)
        for (int ch = 0; ch <= 5; ch++) {
            var norm = CompanionSettings.NormalizeList(new List<CompanionSettings> { new CompanionSettings { Id = CompanionIds.Pixel, Character = ch } });
            Check(CompanionSettings.Find(norm, CompanionIds.Pixel).Character == ch, "CompanionSettings.NormalizeList preserves character " + ch);
        }
        foreach (int badCh in new[] { -1, 6, 77 }) {
            var norm = CompanionSettings.NormalizeList(new List<CompanionSettings> { new CompanionSettings { Id = CompanionIds.Pixel, Character = badCh } });
            Check(CompanionSettings.Find(norm, CompanionIds.Pixel).Character == 0, "CompanionSettings.NormalizeList resets out-of-range character " + badCh + " to 0");
        }
    }

    // Every variant of every form, in both tones: distinct, inside its window, and on one cached chassis.
    static void CompanionDayAndNight() {
        string[] tiers = { "free", "supporter", "coffee", "founder" };
        int variants = 0;
        foreach (string id in CompanionIds.All) {
            foreach (string tier in tiers) {
                var shots = new Bitmap[2];
                try {
                    foreach (bool night in new[] { false, true }) {
                        bool dark = night;
                        using (var window = CompanionHost.Create(null, new CompanionSettings { Id = id })) {
                            window.AppearanceSource = delegate { return new PluginAppearance(dark, false); };
                            window.UtcNow = delegate { return DateTime.UtcNow; };
                            window.UpdateState(CompanionState(tier));
                            window.UtcNow = delegate { return FixedMinute; };
                            var shot = window.RenderPreview(1f);
                            shots[dark ? 1 : 0] = shot;
                            int edge = 0, solid = 0;
                            for (int x = 0; x < shot.Width; x++) { if (shot.GetPixel(x, 0).A > 96) edge++; if (shot.GetPixel(x, shot.Height - 1).A > 96) edge++; if (shot.GetPixel(x, shot.Height / 2).A > 150) solid++; }
                            for (int y = 0; y < shot.Height; y++) { if (shot.GetPixel(0, y).A > 96) edge++; if (shot.GetPixel(shot.Width - 1, y).A > 96) edge++; }
                            Check(edge == 0 && solid > shot.Width / 4, id + "/" + tier + " is drawn inside its window, dark=" + dark + " (" + edge + " edge px)");
                            int builds = window.ChassisBuilds;
                            using (var again = window.RenderPreview(1f)) Check(PixelDifferences(shot, again) == 0 && window.ChassisBuilds == builds, id + "/" + tier + " repaints from the same chassis, dark=" + dark);
                        }
                    }
                    Check(PixelDifferences(shots[0], shots[1]) > 300, id + "/" + tier + " looks different in Day and Night");
                    variants++;
                } finally {
                    foreach (var shot in shots) if (shot != null) shot.Dispose();
                }
            }
        }
        Check(variants == 16, "all forms were checked at all tiers");

        using (var window = CompanionHost.Create(null, new CompanionSettings { Id = CompanionIds.AcousticConsole, AnchorXRatio = 0.5, AnchorYRatio = 0.5 })) {
            window.UpdateState(CompanionState("free"));
            window.ApplyOptions(false, false, 100);
            window.Show();
            int renders = window.RenderCount, asked = 0;
            Rectangle bounds = window.PhysicalBounds;
            window.CommitResultForTest = delegate { asked++; return false; };
            window.UpdateState(CompanionState("coffee"));
            Check(asked == 1 && window.RenderCount == renders && window.PhysicalBounds == bounds, "a refused companion frame does not count as shown");
            PumpFor(2600);
            Check(asked == 1 + CommitRetry.MaxAttempts, "a refused companion frame is retried " + CommitRetry.MaxAttempts + " times, then left alone (" + asked + ")");
            window.CommitResultForTest = null;
            window.AllowClose();
        }
    }

    static void CompanionRenderingAndWatermark() {
        for (int i = 0; i < CompanionIds.All.Length; i++) {
            string id = CompanionIds.All[i];
            using (var free = CompanionShot(id, CompanionState("free")))
            using (var founder = CompanionShot(id, CompanionState("founder")))
            using (var trial = CompanionShot(id, CompanionState("trial")))
            using (var expired = CompanionShot(id, new CompanionViewState()))
            using (var hi = CompanionHost.Create(null, new CompanionSettings { Id = id })) {
                Check(PixelDifferences(free, founder) > 300, id + " free and top variants look different");
                RectangleF mark = CompanionPaint.WatermarkRect(new SizeF(trial.Width, trial.Height));
                int changed = 0;
                for (int x = (int)mark.X + 8; x < mark.Right - 8; x++) if (trial.GetPixel(x, (int)mark.Y + 3) != founder.GetPixel(x, (int)mark.Y + 3)) changed++;
                Check(trial.Size == founder.Size && changed > 60, id + " trial render carries the watermark");
                Check(expired.Width > 0 && PixelDifferences(expired, founder) > 300, id + " renders a cold-start state without data");
                hi.UpdateState(CompanionState("founder"));
                using (var scaled = hi.RenderPreview(2f)) Check(scaled.Width == founder.Width * 2 && scaled.Height == founder.Height * 2, id + " scales to 200% DPI");
            }
        }
        using (var supporter = CompanionShot(CompanionIds.Figurine, CompanionState("supporter")))
        using (var founder = CompanionShot(CompanionIds.Figurine, CompanionState("founder")))
        using (var retro = CompanionShot(CompanionIds.Pixel, CompanionState("supporter")))
        using (var cat = CompanionShot(CompanionIds.Pixel, CompanionState("founder"), 0))
        using (var astronaut = CompanionShot(CompanionIds.Pixel, CompanionState("founder"), 1)) {
            Check(PixelDifferences(supporter, founder) > 300 && PixelDifferences(retro, cat) > 300 && PixelDifferences(cat, astronaut) > 200, "acrylic, gold, retro, cat and astronaut variants are distinct");
        }

        Check(FlipClockRenderer.VuAngle(null) == -FlipClockRenderer.VuSweep && FlipClockRenderer.VuAngle(50) == 0f && FlipClockRenderer.VuAngle(250) == FlipClockRenderer.VuSweep, "VU needle angle is linear and clamped");
        Size flipTrialSize = FlipClockRenderer.Measure(2);
        RectangleF flipChassis = FlipClockRenderer.ChassisBounds(2);
        RectangleF flipWatermark = CompanionPaint.WatermarkRect(flipTrialSize);
        Check(flipTrialSize.Height == 222 + FlipClockRenderer.TrialClearancePx
            && flipWatermark.Top >= flipChassis.Bottom
            && !flipWatermark.IntersectsWith(flipChassis),
            "FlipClock reserves +22px bottom clearance so trial watermark never overlaps chassis (" + flipChassis.Bottom + " vs " + flipWatermark.Top + ")");
        int? max, average; bool charging;
        CompanionState("free", 80, true).GetOnlineLevels(out max, out average, out charging);
        Check(max == 80 && average == 60 && charging && CompanionState("free").Primary.Id == "m", "VU meter reports max/average and the mouse is the primary device");
        CompanionState("free", 80, false, false).GetOnlineLevels(out max, out average, out charging);
        Check(!max.HasValue && !average.HasValue, "offline devices leave the VU meter at rest");

        Check(PixelCompanionRenderer.ResolveMood(CompanionState("free", 95)) == PixelMood.Happy
            && PixelCompanionRenderer.ResolveMood(CompanionState("free", 50)) == PixelMood.Normal
            && PixelCompanionRenderer.ResolveMood(CompanionState("free", 10)) == PixelMood.Sleepy
            && PixelCompanionRenderer.ResolveMood(CompanionState("free", 10, true)) == PixelMood.Charging
            && PixelCompanionRenderer.ResolveMood(CompanionState("free", 95, false, false)) == PixelMood.Asleep
            && PixelCompanionRenderer.ResolveMood(new CompanionViewState()) == PixelMood.Asleep, "pixel companion mood follows the primary device");
        string[][] sprites = { PixelCompanionRenderer.Slime, PixelCompanionRenderer.Cat, PixelCompanionRenderer.Astronaut };
        for (int i = 0; i < sprites.Length; i++) {
            bool square = sprites[i].Length == 16;
            for (int row = 0; row < sprites[i].Length; row++) square &= sprites[i][row].Length == 16;
            Check(square, "sprite " + i + " is exactly 16x16");
        }
        float[] scales = { 1f, 1.25f, 1.5f, 2f };
        for (int s = 0; s < scales.Length; s++) {
            using (var shot = DibLayeredSurface.RenderToBitmap(PixelCompanionRenderer.LogicalSize, scales[s], delegate(Graphics g, SizeF size) {
                PixelCompanionRenderer.Paint(g, size, CompanionState("founder"), 3, 0);
            })) {
                int zoom = PixelCompanionRenderer.IntegerScale(scales[s]);
                Color outline = Color.FromArgb(255, 44, 32, 40);
                int run = 0, best = 0, first = -1;
                int y0 = (int)Math.Round(PixelCompanionRenderer.GroundY * scales[s]) - 16 * zoom + zoom + zoom / 2;
                for (int x = 0; x < shot.Width; x++) {
                    if (shot.GetPixel(x, y0).ToArgb() == outline.ToArgb()) { run++; best = Math.Max(best, run); if (first < 0) first = x; } else run = 0;
                }
                Check(first >= 0 && best == zoom * 2, "sprite cells stay whole and unblurred at " + scales[s] + "x (" + best + " vs " + zoom * 2 + ")");
            }
        }
    }

    static Bitmap PedestalShot(int rank, string kind, Bitmap device) {
        return DibLayeredSurface.RenderToBitmap(PedestalRenderer.LogicalSize, 1f, delegate(Graphics g, SizeF size) {
            PedestalRenderer.PaintComposite(g, size, rank, kind, device, 4);
        });
    }

    static void StudioDefaultsAndSeating() {
        string[] raw = { "mouse", " Keyboard ", "headset", "earbuds", "tws", "earbud", "gamepad", "Controller", "speaker", "", null };
        string[] kinds = { "mouse", "keyboard", "headset", "earbuds", "earbuds", "earbuds", "gamepad", "gamepad", "unknown", "unknown", "unknown" };
        for (int i = 0; i < raw.Length; i++) Check(PedestalRenderer.NormalizeKind(raw[i]) == kinds[i], "kind " + (raw[i] ?? "null") + " normalises to " + kinds[i]);

        string[] shipped = { "mouse", "keyboard", "headset", "earbuds", "gamepad" };
        for (int i = 0; i < shipped.Length; i++) {
            Bitmap studio = DefaultStudio.Get(shipped[i]);
            Check(studio != null && studio.Width >= 200 && studio.Height >= 150 && studio.GetPixel(0, 0).A == 0, shipped[i] + " studio default is embedded with a transparent background");
            Check(ReferenceEquals(studio, DefaultStudio.Get(shipped[i])), shipped[i] + " studio default is decoded once");
            using (var shot = PedestalShot(0, shipped[i], null))
            using (var empty = PedestalShot(0, "speaker", null)) Check(PixelDifferences(shot, empty) > 1000, shipped[i] + " studio default stands on the pedestal");
        }
        Check(DefaultStudio.Get("unknown") == null, "an unknown kind has no stand-in product image");
        using (var speaker = PedestalShot(3, "speaker", null))
        using (var other = PedestalShot(3, "something-else", null)) Check(PixelDifferences(speaker, other) == 0, "unknown kinds share one empty lit pedestal");

        // Generous transparent margins, as real device photos have, must not leave the device floating.
        using (var padded = new Bitmap(200, 200, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(padded)) {
                using (var faint = new SolidBrush(Color.FromArgb(DeviceFootprint.AlphaThreshold, Color.Blue))) g.FillRectangle(faint, 0, 0, 200, 200);
                g.FillRectangle(Brushes.Red, 60, 40, 80, 100);
            }
            DeviceFootprint foot = DeviceFootprint.Measure(padded);
            Check(foot.Bounds == new Rectangle(60, 40, 80, 100) && foot.ContactLeft == 60 && foot.ContactRight == 140, "alpha bounds ignore faint margins (" + foot.Bounds + ")");
            for (int rank = 0; rank <= 3; rank++) {
                if (rank == 2) continue;
                int midX = PedestalRenderer.LogicalSize.Width / 2;
                RectangleF seat = PedestalRenderer.SeatRect(foot, midX, rank);
                float lid = PedestalRenderer.LidCenterY(rank);
                using (var shot = PedestalShot(rank, "mouse", padded)) {
                    int lowest = -1, highest = -1;
                    for (int y = 0; y < shot.Height; y++) {
                        Color c = shot.GetPixel(midX, y);
                        if (c.A == 255 && c.R > 240 && c.G < 12 && c.B < 12) { lowest = y; if (highest < 0) highest = y; }
                    }
                    Check(lowest >= lid && lowest <= lid + 8 && Math.Abs(lowest + 1 - seat.Bottom) <= 1.5f, "variant " + rank + " seats the device on the shelf without a gap (" + lowest + " vs shelf " + lid + ")");
                    // Pure red at every height also proves that the backlight is not painted over the device.
                    Check(highest >= 0 && lowest - highest >= seat.Height - 4, "variant " + rank + " keeps the light behind the device");
                }
            }
        }
        using (var blank = new Bitmap(40, 40, PixelFormat.Format32bppArgb)) {
            Check(DeviceFootprint.Measure(blank).Bounds.IsEmpty, "a fully transparent image has no footprint");
            using (var shot = PedestalShot(1, "mouse", blank))
            using (var plain = PedestalShot(1, "mouse", null)) Check(PixelDifferences(shot, plain) == 0, "a fully transparent image falls back to the studio default");
        }

        var user = new AirPopPayload { EntitlementTier = "free" };
        Check(AirPopRenderer.FormatPlaqueLabel(user) == "", "free Air-Pop shows no plaque");
        string[] tiers = { "supporter", "coffee", "founder", "trial" };
        string[] labels = { "支持者", "咖啡会员", "曜金会员", "典藏试装 · 04:59" };
        SizeF[] cards = { new SizeF(302, 86), new SizeF(318, 114) };
        for (int i = 0; i < tiers.Length; i++) {
            user.EntitlementTier = tiers[i];
            user.MemberNo = "NO.042";
            user.TrialBadgeText = "典藏试装 · 04:59";
            Check(AirPopRenderer.FormatPlaqueLabel(user) == labels[i], tiers[i] + " Air-Pop plaque reads " + labels[i]);
            for (int c = 0; c < cards.Length; c++) {
                RectangleF plaque = AirPopRenderer.PlaqueRect(cards[c], tiers[i]);
                Check(plaque.X > 70f + 60f && plaque.Bottom <= 51f && plaque.Right <= cards[c].Width - 8f && !plaque.IntersectsWith(AirPopRenderer.GetCloseButtonRect(cards[c])), tiers[i] + " plaque clears the photo tile, close button and battery row");
            }
        }

        string skins = Path.Combine(outputDir, "skin-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(skins);
        try {
            string named = Path.Combine(skins, "supporter-amber-glass.json"), unnamed = Path.Combine(skins, "supporter-my_own-skin.json"), broken = Path.Combine(skins, "broken-file.json");
            File.WriteAllText(named, "{\"schema\":1,\"name\":\"鎏金\\u202e磨砂玻璃\"}", new UTF8Encoding(true));
            File.WriteAllText(unnamed, "{\"schema\":1}");
            File.WriteAllText(broken, "{\"name\":");
            Check(SkinPluginContext.SkinDisplayName(named) == "鎏金磨砂玻璃", "the tray menu shows the skin's own name, sanitised");
            Check(SkinPluginContext.SkinDisplayName(unnamed) == "my own skin" && SkinPluginContext.SkinDisplayName(broken) == "broken file" && SkinPluginContext.SkinDisplayName(Path.Combine(skins, "gone.json")) == "gone", "unnamed, broken and missing skins fall back to a tidy file name");
        } finally {
            Directory.Delete(skins, true);
        }

        string cleanErr = SkinPluginContext.SanitizeErrorText(
            "Err C:\\Users\\John Doe\\file.txt | Bearer tok_999 MF-SUP1.abc_123 MFQQ-AA-11 MF2F-BB-22 Cookie: sid=xyz https://ex.test/f?X-Amz-Signature=deadbeef&ok=1\u202e\nend",
            280);
        Check(!cleanErr.Contains("John Doe") && !cleanErr.Contains("tok_999") && !cleanErr.Contains("abc_123") && !cleanErr.Contains("MFQQ-AA-11") && !cleanErr.Contains("MF2F-BB-22") && !cleanErr.Contains("sid=xyz") && !cleanErr.Contains("deadbeef") && !cleanErr.Contains("\u202e") && cleanErr.Contains("[path]") && cleanErr.Contains("[redacted-token]"), "plugin error sanitizer scrubs paths, tokens, cookies and bidi controls");
        string surrogateCut = SkinPluginContext.SanitizeErrorText("abcd\uD83D\uDE00ef", 5);
        Check(surrogateCut.Length == 4 && surrogateCut == "abcd", "plugin error sanitizer never splits a UTF-16 surrogate pair");
        string prevDataDir = Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
        string errDir = Path.Combine(outputDir, "plugin-err-" + Guid.NewGuid().ToString("N"));
        try {
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR", errDir);
            SkinPluginContext.LogPluginError("load", new InvalidOperationException("C:/Users/Alice/cfg.json | Authorization: Bearer secret_123 MF-SUP1.xyz"));
            string logText = File.ReadAllText(Path.Combine(errDir, "skin-plugin-errors.log"), Encoding.UTF8);
            Check(logText.Contains("[path]") && logText.Contains("[redacted-token]") && !logText.Contains("Alice") && !logText.Contains("secret_123") && !logText.Contains("MF-SUP1.xyz"), "LogPluginError persists redacted diagnostics");
        } finally {
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR", prevDataDir);
            if (Directory.Exists(errDir)) Directory.Delete(errDir, true);
        }
    }

    static void ConsoleExplainsMissingGrant() {
        string session = Path.Combine(outputDir, "audio-grant-session.json");
        string head = "{\"schema\":1,\"host\":\"127.0.0.1\",\"port\":50123,\"pid\":4321,\"token\":\"0123456789abcdef0123456789abcdef\"";
        File.WriteAllText(session, head + "}");
        Check(CompanionHost.ReadAudioGrant(session) == false, "a session without an audio token means volume control is off");
        File.WriteAllText(session, head + ",\"audioToken\":\"fedcba9876543210fedcba9876543210\"}");
        Check(CompanionHost.ReadAudioGrant(session) == true, "an audio token means volume control is on");
        Check(!CompanionHost.ReadAudioGrant(session + ".missing").HasValue, "an unreadable session leaves the panel unchanged");

        int[] ranks = { 0, 2 };
        for (int i = 0; i < ranks.Length; i++) {
            Size size = ConsoleRenderer.Measure(ranks[i]);
            ConsoleLayout grantLayout = ConsoleLayout.For(ranks[i], null);
            RectangleF strip = ConsoleRenderer.DeniedStripRect(grantLayout);
            Check(!strip.IntersectsWith(ConsoleRenderer.Bounds(ConsoleRegion.MicMute, ranks[i])) && !strip.IntersectsWith(ConsoleRenderer.Bounds(ConsoleRegion.OutputMute, ranks[i])) && strip.Right < size.Width, "variant " + ranks[i] + " grant strip leaves the buttons clear");
            Check(!strip.IntersectsWith(grantLayout.Circle) && !strip.IntersectsWith(grantLayout.Display) && strip.Bottom <= size.Height, "variant " + ranks[i] + " grant strip leaves the output key and display clear");
            if (ranks[i] == 2) Check(!strip.IntersectsWith(CompanionPaint.WatermarkRect(size)), "grant strip clears the trial watermark");
        }

        var settings = new PluginSettings();
        settings.Normalize();
        settings.Companions.ForEach(delegate(CompanionSettings c) { c.Enabled = c.Id == CompanionIds.AcousticConsole; });
        File.WriteAllText(session, head + "}");
        var pending = new Queue<Action>();
        Action drain = delegate {
            PumpUntil(delegate { lock (pending) return pending.Count > 0; }, 2000);
            lock (pending) while (pending.Count > 0) pending.Dequeue()();
        };
        using (var client = new LocalApiClient(session))
        using (var host = new CompanionHost(null, delegate { return client; }, delegate(Action a) { lock (pending) pending.Enqueue(a); return true; })) {
            host.ApplySettings(settings);
            var console = (AcousticConsoleWindow)host.Find(CompanionIds.AcousticConsole);
            Check(!console.ShowsAudioDenied, "no strip before the main app is connected");
            host.UpdateState(CompanionSnapshot("coffee", 60, false, true), ApiConnectionState.Connected);
            using (var before = console.RenderPreview(1f)) {
                drain();
                Check(console.ShowsAudioDenied, "an enabled console without the grant shows the strip");
                using (var after = console.RenderPreview(1f)) Check(PixelDifferences(before, after) > 200, "the grant strip is visible");
                File.WriteAllText(session, head + ",\"audioToken\":\"fedcba9876543210fedcba9876543210\"}");
                host.UpdateState(CompanionSnapshot("coffee", 60, false, true), ApiConnectionState.Connected);
                drain();
                using (var cleared = console.RenderPreview(1f)) Check(!console.ShowsAudioDenied && PixelDifferences(before, cleared) == 0, "the strip disappears once volume control is allowed");
            }
        }
        File.Delete(session);
    }

    static void CompanionPedestalCacheAndImageSafety() {
        StudioDefaultsAndSeating();
        using (var figurine = new FigurineWindow(null, new CompanionSettings { Id = CompanionIds.Figurine })) {
            figurine.UpdateState(CompanionState("founder"));
            for (int i = 0; i < 5; i++) using (figurine.RenderPreview(1f)) { }
            Check(figurine.CompositeBuilds == 1, "repaints reuse one pre-composited pedestal bitmap");
            var state = CompanionState("founder", 33);
            figurine.UpdateState(state);
            using (figurine.RenderPreview(1f)) { }
            Check(figurine.CompositeBuilds == 1, "a battery change does not rebuild the pedestal");
            state.Snapshot.Audio.VolumePercent = 90;
            figurine.UpdateState(state);
            using (figurine.RenderPreview(1f)) { }
            Check(figurine.CompositeBuilds == 2, "the founder rim rebuilds once when the volume step changes");
        }

        string dir = Path.Combine(outputDir, "companion-img-" + Guid.NewGuid().ToString("N"));
        string junction = dir + "-link";
        Directory.CreateDirectory(dir);
        try {
            string png = Path.Combine(dir, "mouse.png");
            using (var bmp = new Bitmap(900, 600, PixelFormat.Format32bppArgb)) {
                using (var g = Graphics.FromImage(bmp)) g.FillEllipse(Brushes.OrangeRed, 100, 100, 700, 400);
                bmp.Save(png, ImageFormat.Png);
            }
            Bitmap loaded;
            string error;
            Check(CompanionImageLoader.TryLoad(png, out loaded, out error) && loaded.Width == 512, "a valid local PNG loads, bounded to 512px");
            loaded.Dispose();
            File.Copy(png, Path.Combine(dir, "mouse.exe"));
            File.WriteAllText(Path.Combine(dir, "fake.png"), new string('x', 200));
            using (var big = new FileStream(Path.Combine(dir, "big.png"), FileMode.Create)) big.SetLength(CompanionImageLoader.MaxFileBytes + 1);
            using (var mklink = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + junction + "\" \"" + dir + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })) mklink.WaitForExit();
            Check(File.Exists(Path.Combine(junction, "mouse.png")), "test junction was created");
            string[] rejected = {
                null, "", "mouse.png", "\\\\server\\share\\mouse.png", "\\\\?\\" + png, "\\\\.\\PhysicalDrive0", "file:///" + png,
                Path.Combine(dir, "sub\\..\\mouse.png"), dir + "\\.\\mouse.png", png + ":stream.png", png.Replace('\\', '/'), png + ".",
                Path.Combine(dir, "mouse.exe"), Path.Combine(dir, "fake.png"), Path.Combine(dir, "big.png"), Path.Combine(dir, "missing.png"),
                Path.Combine(junction, "mouse.png")
            };
            for (int i = 0; i < rejected.Length; i++) {
                Check(!CompanionImageLoader.TryLoad(rejected[i], out loaded, out error) && loaded == null && !String.IsNullOrEmpty(error), "image path rejected: " + (rejected[i] ?? "null"));
            }
            Check(!CompanionImageLoader.IsAcceptablePath(Path.Combine(junction, "mouse.png"), out error) && error == "reparse_point", "a junction in a parent folder is refused");

            using (var plain = CompanionShot(CompanionIds.Figurine, CompanionState("founder")))
            using (var window = new FigurineWindow(null, new CompanionSettings { Id = CompanionIds.Figurine })) {
                window.UpdateState(CompanionState("founder"));
                CompanionImageLoader.TryLoad(png, out loaded, out error);
                window.SetDeviceImage(loaded, "sig");
                using (var withImage = window.RenderPreview(1f)) Check(PixelDifferences(plain, withImage) > 300, "a device image replaces the studio default");
                window.SetDeviceImage(null, "");
                using (var back = window.RenderPreview(1f)) Check(PixelDifferences(plain, back) == 0, "removing the image restores the studio default");
            }
        } finally {
            if (Directory.Exists(junction)) Directory.Delete(junction);
            Directory.Delete(dir, true);
        }
    }

    static void CompanionTimersFreezeAndHost() {
        for (int i = 0; i < CompanionIds.All.Length; i++) {
            string id = CompanionIds.All[i];
            int resting = id == CompanionIds.FlipClock ? 1 : 0;
            using (var window = CompanionHost.Create(null, new CompanionSettings { Id = id, AnchorXRatio = 0.5, AnchorYRatio = 0.5 })) {
                // A pinned mid-minute clock keeps this check independent of when the suite runs.
                DateTime pinned = DateTime.UtcNow.Date.AddHours(4).AddMinutes(30).AddSeconds(5);
                window.UtcNow = delegate { return pinned; };
                window.UpdateState(CompanionState("free"));
                Check(window.ActiveTimerCount == 0, id + " owns no running timer before it is shown");
                window.ApplyOptions(false, false, 100);
                window.Show();
                PumpFor(60);
                Check(window.ActiveTimerCount == resting, id + " static timers = " + resting + " (" + window.ActiveTimerCount + ")");
                int renders = window.RenderCount;
                PumpFor(300);
                Check(renders > 0 && window.RenderCount == renders, id + " does not repaint while static");
                window.SetFrozen(true);
                window.UpdateState(CompanionState("free", 22));
                Check(window.ActiveTimerCount == 0 && window.RenderCount == renders, id + " is fully frozen under a fullscreen window");
                window.SetFrozen(false);
                Check(window.RenderCount > renders && window.ActiveTimerCount == resting, id + " catches up after fullscreen ends");
                window.UtcNow = delegate { return DateTime.UtcNow; };
                window.UpdateState(CompanionState("trial"));
                Check(window.Entitlement.IsTrial && window.ActiveTimerCount >= resting + 1, id + " ticks its countdown only during a trial");
                window.Hide();
                Check(window.ActiveTimerCount == 0, id + " stops every timer when hidden");
                window.AllowClose();
            }
        }

        Check(FlipClockWindow.MillisecondsToNextMinute(new DateTime(2026, 1, 1, 0, 0, 59, 900)) == 115, "clock wakes just after the minute boundary");
        using (var clock = new FlipClockWindow(null, new CompanionSettings { Id = CompanionIds.FlipClock, AnchorXRatio = 0.5, AnchorYRatio = 0.5 })) {
            DateTime now = DateTime.UtcNow;
            clock.UtcNow = delegate { return now; };
            clock.UpdateState(CompanionState("coffee"));
            clock.Show();
            Check(!clock.IsFlipping, "showing the clock does not animate");
            now = now.AddMinutes(1);
            var elapsed = Stopwatch.StartNew();
            clock.RefreshView();
            Check(clock.IsFlipping, "a minute change starts one flap transition");
            PumpUntil(delegate { return !clock.IsFlipping; }, 2000);
            Check(!clock.IsFlipping && elapsed.ElapsedMilliseconds >= FlipClockWindow.FlipMilliseconds - 5 && elapsed.ElapsedMilliseconds < 700, "flap transition ends after 220 ms and stops its timer (" + elapsed.ElapsedMilliseconds + " ms)");
            now = now.AddMinutes(1);
            var calm = CompanionState("coffee");
            calm.Snapshot.VisualPreferences.EnableMicroAnimations = false;
            clock.UpdateState(calm);
            Check(!clock.IsFlipping, "the micro-animation preference disables the flap");
            clock.AllowClose();
        }

        var screen = new Rectangle(0, 0, 1920, 1080);
        Check(FullscreenWatcher.IsFullscreen(screen, screen, false, false, false)
            && !FullscreenWatcher.IsFullscreen(new Rectangle(0, 0, 1920, 1032), screen, false, false, false)
            && !FullscreenWatcher.IsFullscreen(new Rectangle(-8, -8, 1936, 1096), screen, false, true, false)
            && !FullscreenWatcher.IsFullscreen(screen, screen, true, false, true)
            && FullscreenWatcher.IsFullscreen(new Rectangle(0, 0, 800, 600), screen, false, false, true), "fullscreen test separates games from maximised, windowed and shell windows");

        var settings = new PluginSettings();
        settings.Normalize();
        settings.Companions.ForEach(delegate(CompanionSettings c) { c.Enabled = true; });
        using (var host = new CompanionHost(null, delegate { return null; }, delegate(Action a) { a(); return true; })) {
            host.ApplySettings(settings);
            host.UpdateState(CompanionSnapshot("trial", 60, false, true), ApiConnectionState.Connected);
            Check(host.Windows.Count == 4 && host.Fullscreen.Running, "one process hosts all four forms");
            host.Fullscreen.Apply(Rectangle.Empty);
            host.Fullscreen.Apply(Screen.PrimaryScreen.Bounds);
            int active = 0;
            foreach (var w in host.Windows) active += w.ActiveTimerCount;
            Check(active == 0 && new List<CompanionWindow>(host.Windows).TrueForAll(delegate(CompanionWindow w) { return w.Frozen; }), "a fullscreen game freezes every form with zero timers, even during a trial");
            host.Fullscreen.Apply(Rectangle.Empty);
            Check(new List<CompanionWindow>(host.Windows).TrueForAll(delegate(CompanionWindow w) { return !w.Frozen; }), "forms resume when fullscreen ends");
            host.UpdateState(host.Find(CompanionIds.Pixel).State.Snapshot, ApiConnectionState.Offline);
            Check(new List<CompanionWindow>(host.Windows).TrueForAll(delegate(CompanionWindow w) { return w.Entitlement.VariantRank == 0; }), "losing the main app downgrades every form at once");
            settings.Companions.ForEach(delegate(CompanionSettings c) { c.Enabled = false; });
            host.ApplySettings(settings);
            Check(host.Windows.Count == 0 && !host.Fullscreen.Running, "disabling all forms closes the windows and removes the hooks");
        }
    }

    static void CompanionGdiHandleSafety() {
        Process self = Process.GetCurrentProcess();
        IntPtr process = self.Handle;
        Action cycle = delegate {
            for (int i = 0; i < CompanionIds.All.Length; i++) {
                using (var window = CompanionHost.Create(null, new CompanionSettings { Id = CompanionIds.All[i], AnchorXRatio = 0.5, AnchorYRatio = 0.5 })) {
                    window.UpdateState(CompanionState("founder"));
                    window.Show();
                    for (int n = 0; n < 6; n++) window.UpdateState(CompanionState(n % 2 == 0 ? "trial" : "free", 10 + n * 15));
                    window.AllowClose();
                    window.Close();
                }
            }
        };
        cycle();
        GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents();
        int before = GetGuiResources(process, 0), users = GetGuiResources(process, 1);
        for (int i = 0; i < 12; i++) cycle();
        GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents();
        int after = GetGuiResources(process, 0), usersAfter = GetGuiResources(process, 1);
        GC.KeepAlive(self);
        Check(before > 0 && users > 0 && after - before <= 8 && usersAfter - users <= 8, "48 open/render/close cycles leak no GDI or USER handles (" + before + "->" + after + ", " + users + "->" + usersAfter + ")");
    }

    static void CompanionConsoleInputAndClient() {
        ConsoleExplainsMissingGrant();
        ConsoleLayout freeDesk = ConsoleLayout.For(0, null), wideDesk = ConsoleLayout.For(2, null);
        Check(ConsoleRenderer.HitTest(new PointF(40, 38), freeDesk, true) == ConsoleRegion.OutputSwitch && ConsoleRenderer.HitTest(new PointF(117, 38), freeDesk, true) == ConsoleRegion.OutputMute
            && ConsoleRenderer.HitTest(new PointF(202, 38), freeDesk, true) == ConsoleRegion.MicMute && ConsoleRenderer.HitTest(new PointF(72, 38), freeDesk, true) == ConsoleRegion.None
            && ConsoleRenderer.HitTest(new PointF(62, 61), wideDesk, true) == ConsoleRegion.OutputSwitch && ConsoleRenderer.HitTest(new PointF(229, 45), wideDesk, true) == ConsoleRegion.OutputMute
            && ConsoleRenderer.HitTest(new PointF(267, 45), wideDesk, true) == ConsoleRegion.MicMute && ConsoleRenderer.HitTest(new PointF(200, 81), wideDesk, true) == ConsoleRegion.Fader, "console hit regions match each variant");
        Check(ConsoleRenderer.HitTest(new PointF(40, 38), freeDesk, false) == ConsoleRegion.None && ConsoleRenderer.HitTest(new PointF(freeDesk.Circle.X + 2f, freeDesk.Circle.Y + 2f), freeDesk, true) == ConsoleRegion.None,
            "the round key takes no click while switching is unavailable, and never in its corners");
        Check(freeDesk.Speaker.Size == freeDesk.Mic.Size && wideDesk.Speaker.Size == wideDesk.Mic.Size && freeDesk.Bounds(ConsoleRegion.Fader).IsEmpty, "both mute keys are twins and the free console has no fader");
        Check(ConsoleRenderer.DetentStep == 1, "P6 ConsoleRenderer.DetentStep uses 1% precision");
        Check(ConsoleRenderer.VolumeAt(-50, 2) == 0 && ConsoleRenderer.VolumeAt(999, 2) == 100 && ConsoleRenderer.VolumeAt(203, 2) % ConsoleRenderer.DetentStep == 0, "fader clamps and snaps to detents");
        int residual = 0;
        Check(ConsoleRenderer.StepVolumeByWheel(50, -90, ref residual) == 50 && residual == -90
            && ConsoleRenderer.StepVolumeByWheel(50, -160, ref residual) == 48 && residual == -10,
            "negative high-resolution deltas carry signed remainder");
        Check(ConsoleRenderer.StepVolumeByWheel(99, 360) == 100 && ConsoleRenderer.StepVolumeByWheel(1, -360) == 0
            && ConsoleRenderer.StepVolumeByWheel(50, 119) == 50, "multi-notch wheel clamps at endpoints and ignores incomplete notches");
        Check(ConsoleRenderer.StepVolumeByWheel(50, 120) == 51 && ConsoleRenderer.StepVolumeByWheel(50, -120) == 49 && ConsoleRenderer.StepVolumeByWheel(0, -120) == 0 && ConsoleRenderer.StepVolumeByWheel(100, 120) == 100, "wheel step adjusts volume by 1% within 0..100");

        using (var console = new AcousticConsoleWindow(null, new CompanionSettings { Id = CompanionIds.AcousticConsole, AnchorXRatio = 0.5, AnchorYRatio = 0.5 })) {
            var actions = new List<string>();
            console.ActionRequested += delegate(string action, int? volume) { actions.Add(action + (volume.HasValue ? ":" + volume.Value : "")); };
            console.UpdateState(CompanionState("coffee"));
            console.ApplyOptions(true, false, 100);
            console.Show();
            Check((ReadNativeExStyle(console.Handle) & WS_EX_TRANSPARENT) == 0, "the console stays clickable while other widgets are click-through");
            Action<float, float, float, float> click = delegate(float x, float y, float x2, float y2) {
                Func<float, float, IntPtr> pos = delegate(float px, float py) { return new IntPtr(((int)(py * console.DpiScale) << 16) | ((int)(px * console.DpiScale) & 0xFFFF)); };
                SendMessage(console.Handle, 0x0201, new IntPtr(1), pos(x, y));
                SendMessage(console.Handle, 0x0200, new IntPtr(1), pos(x2, y2));
                SendMessage(console.Handle, 0x0202, IntPtr.Zero, pos(x2, y2));
            };
            click(267, 45, 267, 45);
            click(229, 45, 229, 45);
            click(267, 45, 200, 10);
            click(62, 61, 62, 61);
            click(180, 80, 284, 80);
            Check(String.Join(",", actions.ToArray()) == "mic_mute_toggle,mute_toggle,set_volume:100", "clicks and one fader drag map to single whitelisted actions (" + String.Join(",", actions.ToArray()) + ")");
            Check(console.PreviewVolume == 100, "the fader holds its position until the main app confirms");
            console.OnActionFinished(false);
            Check(!console.PreviewVolume.HasValue, "a refused action returns the fader to the real volume");

            // P1-3: offline state disables acoustic-console mute/mic/volume controls
            actions.Clear();
            console.UpdateState(new CompanionViewState { Connection = ApiConnectionState.Offline, Snapshot = CompanionSnapshot("coffee", 60, false, true) });
            click(40, 38, 40, 38);
            click(117, 38, 117, 38);
            click(202, 38, 202, 38);
            Check(actions.Count == 0, "P1-3 offline acoustic-console blocks mute/mic actions");

            // P2-4: tier downgrade mid-fader-drag cancels drag cleanly and NEVER submits 0% volume
            actions.Clear();
            console.UpdateState(CompanionState("coffee"));
            Func<float, float, IntPtr> lpos = delegate(float px, float py) { return new IntPtr(((int)(py * console.DpiScale) << 16) | ((int)(px * console.DpiScale) & 0xFFFF)); };
            SendMessage(console.Handle, 0x0201, new IntPtr(1), lpos(180, 80));
            Check(console.PreviewVolume.HasValue, "fader drag started in coffee tier");
            console.UpdateState(CompanionState("free"));
            SendMessage(console.Handle, 0x0202, IntPtr.Zero, lpos(220, 80));
            Check(actions.Count == 0 && !console.PreviewVolume.HasValue, "P2-4 tier downgrade mid-drag cancels fader without submitting 0% volume");
            int volOut;
            Check(!ConsoleRenderer.TryVolumeAt(200, 0, out volOut), "P2-4 TryVolumeAt rejects empty fader rect in free tier");
            console.AllowClose();
        }
        using (var pixel = new PixelCompanionWindow(null, new CompanionSettings { Id = CompanionIds.Pixel })) {
            // v2.3 P7 roster: 0 slime, 1 panda, 2 crab free; 3 dino supporter; 4 felikit coffee; 5 drakling founder.
            pixel.UpdateState(CompanionState("free"));
            var seen = new List<int>();
            for (int i = 0; i < 4; i++) { pixel.ToggleCharacter(); seen.Add(pixel.Config.Character); }
            Check(String.Join(",", seen.ConvertAll(delegate(int c) { return c.ToString(); }).ToArray()) == "1,2,0,1", "free click cycles the three free characters (" + String.Join(",", seen.ConvertAll(delegate(int c) { return c.ToString(); }).ToArray()) + ")");
            pixel.Config.Character = 0;
            pixel.UpdateState(CompanionState("supporter"));
            seen.Clear();
            for (int i = 0; i < 4; i++) { pixel.ToggleCharacter(); seen.Add(pixel.Config.Character); }
            Check(String.Join(",", seen.ConvertAll(delegate(int c) { return c.ToString(); }).ToArray()) == "1,2,3,0", "supporter unlocks the dino and nothing above it");
            pixel.Config.Character = 0;
            pixel.UpdateState(CompanionState("founder"));
            pixel.ToggleCharacter();
            Check(pixel.Config.Character == 1, "founder click toggles the character");
            seen.Clear();
            for (int i = 0; i < 5; i++) { pixel.ToggleCharacter(); seen.Add(pixel.Config.Character); }
            Check(String.Join(",", seen.ConvertAll(delegate(int c) { return c.ToString(); }).ToArray()) == "2,3,4,5,0", "founder cycles all six characters");
            pixel.Config.Character = 5;
            pixel.UpdateState(CompanionState("coffee"));
            Check(pixel.EffectiveCharacter == 0 && pixel.Config.Character == 5, "a saved founder character shows the slime after a downgrade without being forgotten");
            pixel.UpdateState(CompanionState("trial"));
            Check(pixel.EffectiveCharacter == 5, "a trial previews the whole roster");
        }

        Check(LocalApiClient.BuildAudioActionBody("set_volume", 101) == null && LocalApiClient.BuildAudioActionBody("set_volume", null) == null && LocalApiClient.BuildAudioActionBody("shutdown", null) == null, "client refuses to send unknown or out-of-range actions");
        ApiSnapshot parsed;
        Check(LocalApiClient.BuildAudioActionBody("output_toggle", null) == "{\"action\":\"output_toggle\"}"
            && LocalApiClient.BuildAudioActionBody("output_toggle", 1) == null, "output toggle has no volume argument");
        Check(LocalApiClient.TryParseSnapshot("{\"schema\":1,\"contractVersion\":6,\"safeTopInsetPx\":23,\"capabilities\":[\"output_toggle\"],\"audioControlAuthorized\":true,\"audio\":{\"activeOutput\":\"speaker\",\"headsetAvailable\":true,\"speakerAvailable\":true,\"switchPending\":false}}", out parsed)
            && parsed.SafeTopInsetPx == 23 && parsed.CanToggleOutput, "P6 snapshot authorizes switching");
        parsed.Audio.SwitchPending = true;
        Check(!parsed.CanToggleOutput, "pending switch prevents repeat");
        parsed.Audio.SwitchPending = false;
        parsed.AudioControlAuthorized = false;
        Check(!parsed.CanToggleOutput, "revocation disables switching");
        Check(LocalApiClient.TryParseSnapshot("{\"schema\":1,\"devices\":[],\"audio\":{\"available\":true,\"outputMuted\":null,\"volumePercent\":35,\"micAvailable\":true,\"micMuted\":true,\"revision\":4}}", out parsed)
            && parsed.Audio.VolumePercent == 35 && parsed.Audio.MicMuted == true && !parsed.Audio.OutputMuted.HasValue && parsed.Audio.Revision == 4, "client parses the audio block");
        Check(LocalApiClient.TryParseSnapshot("{\"schema\":1,\"devices\":[]}", out parsed) && parsed.Audio == null, "an older main app without the audio block still parses");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string request = null;
        var server = new Thread(delegate() {
            using (var tcp = listener.AcceptTcpClient())
            using (var stream = tcp.GetStream()) {
                byte[] buf = new byte[4096];
                var text = new StringBuilder();
                while (!text.ToString().EndsWith("}", StringComparison.Ordinal)) {
                    int n = stream.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    text.Append(Encoding.ASCII.GetString(buf, 0, n));
                }
                request = text.ToString();
                byte[] reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"ok\":true}");
                stream.Write(reply, 0, reply.Length);
            }
        }) { IsBackground = true };
        server.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int selfPid = Process.GetCurrentProcess().Id;
        var activeSessionField = typeof(LocalApiClient).GetField("activeSession", BindingFlags.Instance | BindingFlags.NonPublic);
        using (var client = new LocalApiClient(Path.Combine(outputDir, "no-such-session.json"))) {
            Check(!client.TryPostAudioAction("mute_toggle", null), "no request is sent without a verified session");
            // P1-1: missing audioToken refuses without connecting
            activeSessionField.SetValue(client, new ApiSessionInfo { Port = port, Pid = selfPid, Token = "ro-token", AudioToken = null });
            Check(!client.TryPostAudioAction("mute_toggle", null), "P1-1 client refuses audio action when audioToken is absent");
            // P1-3: mismatched port owner PID refuses without connecting and clears activeSession
            activeSessionField.SetValue(client, new ApiSessionInfo { Port = port, Pid = selfPid + 99999, Token = "ro-token", AudioToken = "test-audio-token" });
            Check(!client.TryPostAudioAction("mute_toggle", null) && activeSessionField.GetValue(client) == null, "P1-3 client refuses mismatched PID before sending credentials and clears session");
            // Valid PID + dedicated audioToken succeeds
            activeSessionField.SetValue(client, new ApiSessionInfo { Port = port, Pid = selfPid, Token = "ro-token", AudioToken = "test-audio-token" });
            Check(client.TryPostAudioAction("set_volume", 35), "client treats HTTP 200 as accepted when PID and audioToken match");
        }
        server.Join(2000);
        listener.Stop();
        Check(request != null && request.StartsWith("POST /api/v1/audio-action HTTP/1.1\r\n", StringComparison.Ordinal) && request.Contains("Host: 127.0.0.1:" + port + "\r\n") && request.Contains("Authorization: Bearer test-audio-token\r\n")
            && request.IndexOf("ro-token", StringComparison.Ordinal) < 0
            && request.Contains("Content-Type: application/json\r\n") && request.IndexOf("Origin", StringComparison.OrdinalIgnoreCase) < 0 && request.IndexOf("Referer", StringComparison.OrdinalIgnoreCase) < 0
            && request.EndsWith("{\"action\":\"set_volume\",\"volume\":35}", StringComparison.Ordinal), "client sends the exact strict request shape with dedicated audioToken");

        // P1-2 & P1-3: verify-ticket uses read-only token, re-verifies PID, and fails closed on valid=false or PID mismatch
        var vListener = new TcpListener(IPAddress.Loopback, 0);
        vListener.Start();
        string verifyReq = null;
        var vServer = new Thread(delegate() {
            using (var tcp = vListener.AcceptTcpClient())
            using (var stream = tcp.GetStream()) {
                byte[] buf = new byte[4096];
                var text = new StringBuilder();
                while (!text.ToString().EndsWith("}", StringComparison.Ordinal)) {
                    int n = stream.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    text.Append(Encoding.ASCII.GetString(buf, 0, n));
                }
                verifyReq = text.ToString();
                byte[] reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: 14\r\nConnection: close\r\n\r\n{\"valid\":true}");
                stream.Write(reply, 0, reply.Length);
            }
        }) { IsBackground = true };
        vServer.Start();
        int vPort = ((IPEndPoint)vListener.LocalEndpoint).Port;
        using (var client = new LocalApiClient(Path.Combine(outputDir, "no-such-session-v.json"))) {
            var sess = new ApiSessionInfo { Port = vPort, Pid = selfPid, Token = "ro-verify-token" };
            activeSessionField.SetValue(client, sess);
            var sup = new ApiSupporterSession {
                Tier = "founder", Pid = selfPid, Ticket = new string('b', 32),
                ExpiresAtUnix = 1900000000, ExpiresAtUtc = DateTime.UtcNow.AddHours(1).ToString("o")
            };
            Check(client.TryVerifySupporterTicket(sup), "P1-2 TryVerifySupporterTicket accepts valid=true from matching PID host");
            var mismatchSup = new ApiSupporterSession { Tier = "founder", Pid = selfPid + 1, Ticket = new string('b', 32), ExpiresAtUtc = DateTime.UtcNow.AddHours(1).ToString("o") };
            Check(!client.TryVerifySupporterTicket(mismatchSup), "P1-2 TryVerifySupporterTicket rejects mismatched ticket PID without hitting socket");
        }
        vServer.Join(2000);
        vListener.Stop();
        Check(verifyReq != null && verifyReq.StartsWith("POST /api/v1/verify-ticket HTTP/1.1\r\n", StringComparison.Ordinal)
            && verifyReq.Contains("Authorization: Bearer ro-verify-token\r\n"), "P1-2 verify-ticket sends strict POST with read-only token");

        // P2-2: stale async image load callback is ignored when imageLoadGeneration advances (e.g. ShowDevicePhotos turned off)
        var settings = new PluginSettings();
        settings.Normalize();
        settings.Companions.ForEach(delegate(CompanionSettings c) { c.Enabled = c.Id == CompanionIds.Figurine; });
        var deferredUi = new Queue<Action>();
        var imgListener = new TcpListener(IPAddress.Loopback, 0);
        imgListener.Start();
        string staleImgDir = Path.Combine(outputDir, "stale-img-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staleImgDir);
        string stalePng = Path.Combine(staleImgDir, "dev.png");
        using (var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(bmp)) g.Clear(Color.DeepSkyBlue);
            bmp.Save(stalePng, ImageFormat.Png);
        }
        var imgServed = new ManualResetEventSlim(false);
        var imgServer = new Thread(delegate() {
            using (var tcp = imgListener.AcceptTcpClient())
            using (var stream = tcp.GetStream()) {
                byte[] buf = new byte[4096];
                stream.Read(buf, 0, buf.Length);
                string escaped = stalePng.Replace("\\", "\\\\");
                string body = "{\"path\":\"" + escaped + "\"}";
                byte[] reply = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body);
                stream.Write(reply, 0, reply.Length);
                imgServed.Set();
            }
        }) { IsBackground = true };
        imgServer.Start();
        int imgPort = ((IPEndPoint)imgListener.LocalEndpoint).Port;
        try {
            using (var client = new LocalApiClient(Path.Combine(outputDir, "no-such-session-img.json")))
            using (var host = new CompanionHost(null, delegate { return client; }, delegate(Action a) { lock (deferredUi) deferredUi.Enqueue(a); return true; })) {
                activeSessionField.SetValue(client, new ApiSessionInfo { Port = imgPort, Pid = selfPid, Token = "ro-img-token" });
                host.ApplySettings(settings);
                var snapOn = CompanionSnapshot("founder", 80, false, true);
                snapOn.VisualPreferences.ShowDevicePhotos = true;
                host.UpdateState(snapOn, ApiConnectionState.Connected);
                Check(imgServed.Wait(2000), "P2-2 mock image path server responded");
                PumpUntil(delegate { lock (deferredUi) return deferredUi.Count > 0; }, 2000);
                // Turn off ShowDevicePhotos BEFORE the stale async callback executes on UI thread
                var snapOff = CompanionSnapshot("founder", 80, false, true);
                snapOff.VisualPreferences.ShowDevicePhotos = false;
                host.UpdateState(snapOff, ApiConnectionState.Connected);
                while (true) {
                    Action next;
                    lock (deferredUi) {
                        if (deferredUi.Count == 0) break;
                        next = deferredUi.Dequeue();
                    }
                    next();
                }
                var fig = (FigurineWindow)host.Find(CompanionIds.Figurine);
                Check(fig != null && fig.ImageSignature.Length == 0, "P2-2 stale async image load callback discarded after ShowDevicePhotos disabled");
            }
        } finally {
            imgServer.Join(1000);
            imgListener.Stop();
            if (Directory.Exists(staleImgDir)) Directory.Delete(staleImgDir, true);
        }
    }

    static string uiV2Dir;

    static int CountDifferences(Bitmap a, Bitmap b) {
        if (a.Size != b.Size) return Int32.MaxValue;
        int diff = 0;
        for (int y = 0; y < a.Height; y += 2)
            for (int x = 0; x < a.Width; x += 2)
                if (a.GetPixel(x, y) != b.GetPixel(x, y)) diff++;
        return diff;
    }

    static ApiSnapshot SwitchSnapshot(string tier, string activeOutput, bool pending) {
        var snap = CompanionSnapshot(tier, 60, false, true);
        snap.ContractVersion = 6;
        snap.Capabilities = new[] { "output_toggle" };
        snap.AudioControlAuthorized = true;
        snap.Audio.SpeakerAvailable = true;
        snap.Audio.HeadsetAvailable = true;
        snap.Audio.ActiveOutput = activeOutput;
        snap.Audio.SwitchPending = pending;
        return snap;
    }

    static void ClickLogical(Form window, float dpi, PointF p) {
        IntPtr pos = new IntPtr(((int)(p.Y * dpi) << 16) | ((int)(p.X * dpi) & 0xFFFF));
        SendMessage(window.Handle, 0x0201, new IntPtr(1), pos);
        SendMessage(window.Handle, 0x0202, IntPtr.Zero, pos);
    }

    static void Wheel(Form window, int delta) {
        SendMessage(window.Handle, 0x020A, new IntPtr((delta & 0xFFFF) << 16), IntPtr.Zero);
    }

    static PointF Center(RectangleF r) { return new PointF(r.X + r.Width / 2f, r.Y + r.Height / 2f); }

    // Samples a logical rectangle of a scaled render.
    static int CountPixels(Bitmap bmp, RectangleF logical, float scale, Func<Color, bool> match) {
        int hits = 0;
        for (int y = Math.Max(0, (int)(logical.Y * scale)); y < Math.Min(bmp.Height, (int)(logical.Bottom * scale)); y++)
            for (int x = Math.Max(0, (int)(logical.X * scale)); x < Math.Min(bmp.Width, (int)(logical.Right * scale)); x++)
                if (match(bmp.GetPixel(x, y))) hits++;
        return hits;
    }

    static Bitmap ConsoleShot(ApiSnapshot snapshot, ConsoleLayout layout, bool offered, bool enabled, bool dark) {
        var state = new CompanionViewState { Connection = ApiConnectionState.Connected, Snapshot = snapshot };
        return DibLayeredSurface.RenderToBitmap(ConsoleRenderer.Measure(layout.VariantRank), 2f, delegate(Graphics g, SizeF size) {
            ConsoleRenderer.Paint(g, size, state, layout, null, ConsoleRegion.None, false, offered, enabled, new PluginAppearance(dark, false), null);
        });
    }

    static void ConsoleModeOneAndPedestal() {
        Func<Color, bool> bright = delegate(Color c) { return c.R > 190 && c.G > 170 && c.B > 130; };
        for (int rank = 0; rank <= 3; rank++) {
            ConsoleLayout layout = ConsoleLayout.For(rank, ShellCatalog.Available(ShellCatalog.ConsoleFor(rank)));
            foreach (bool dark in new[] { false, true }) {
                string name = "console rank " + rank + (dark ? " night" : " day");
                var single = SwitchSnapshot("free", "speaker", false);
                single.Audio.HeadsetAvailable = false;
                var noAudio = SwitchSnapshot("free", null, false);
                noAudio.Audio = new ApiAudioState();
                var muted = SwitchSnapshot("free", "headset", false);
                muted.Audio.OutputMuted = true;
                muted.Audio.MicMuted = true;
                using (var headset = ConsoleShot(SwitchSnapshot("free", "headset", false), layout, true, true, dark))
                using (var speaker = ConsoleShot(SwitchSnapshot("free", "speaker", false), layout, true, true, dark))
                using (var locked = ConsoleShot(single, layout, false, false, dark))
                using (var empty = ConsoleShot(noAudio, layout, false, false, dark))
                using (var latched = ConsoleShot(muted, layout, true, true, dark)) {
                    RectangleF glyph = RectangleF.Inflate(layout.Circle, -layout.Circle.Width * 0.18f, -layout.Circle.Height * 0.18f);
                    int lit = CountPixels(speaker, glyph, 2f, bright), dim = CountPixels(locked, glyph, 2f, bright);
                    Check(lit > 60 && dim > lit / 3, name + " keeps the output key painted when switching is unavailable (" + dim + " of " + lit + " px)");
                    Check(CountPixels(empty, glyph, 2f, bright) > 20, name + " never leaves the round cavity empty, even without audio devices");
                    Check(CountDifferences(headset, speaker) > 120, name + " tells headset and speaker apart");
                    RectangleF[] keys = { layout.Speaker, layout.Mic };
                    foreach (RectangleF key in keys) {
                        Func<Color, bool> coral = delegate(Color c) { return c.R > 160 && c.G < 110 && c.B < 90; };
                        Func<Color, bool> green = delegate(Color c) { return c.G > 150 && c.G > c.R + 60 && c.G > c.B + 20; };
                        Check(CountPixels(headset, key, 2f, green) > 10 && CountPixels(headset, key, 2f, coral) == 0 && CountPixels(latched, key, 2f, coral) > 400, name + " mute key shows green when live and coral when latched");
                    }
                }
            }
        }
        bool alert;
        var audio = SwitchSnapshot("free", "headset", false).Audio;
        Check(ConsoleRenderer.StatusText(audio, out alert) == "输出：耳机 · 双路就绪" && !alert, "status names the headset output");
        audio.ActiveOutput = "speaker";
        Check(ConsoleRenderer.StatusText(audio, out alert) == "输出：扬声器 · 双路就绪" && !alert, "status names the speaker output");
        audio.OutputMuted = true;
        Check(ConsoleRenderer.StatusText(audio, out alert) == "系统已静音" && alert, "status reports a muted output");
        audio.MicMuted = true;
        Check(ConsoleRenderer.StatusText(audio, out alert) == "双路已静音" && alert, "status reports both muted");
        audio.OutputMuted = false;
        Check(ConsoleRenderer.StatusText(audio, out alert) == "麦克风已静音" && alert, "status reports a muted microphone");

        // P5: no status dot left of the name. An offline device has no level colour anywhere on the plate either.
        for (int rank = 0; rank <= 3; rank++) {
            ShellSpec shell = ShellCatalog.Available(ShellCatalog.PedestalFor(rank));
            foreach (bool dark in new[] { false, true }) {
                var look = new PluginAppearance(dark, false);
                using (var cache = new PedestalCache())
                using (var shot = DibLayeredSurface.RenderToBitmap(PedestalRenderer.LogicalSize, 2f, delegate(Graphics g, SizeF size) {
                    PedestalRenderer.Paint(g, cache.Get(PedestalRenderer.LogicalSize, 2f, rank, "mouse", null, "", 4, look, shell, rank), CompanionState("free", 80).Primary, rank, look, shell);
                })) {
                    RectangleF plate = shell == null ? new RectangleF(14f, 171.5f, 208f, 50f) : shell.Cavity(ShellCatalog.PedestalLower, PedestalRenderer.ShellRect(shell));
                    int dot = CountPixels(shot, new RectangleF(plate.X + 3f, plate.Y + 4f, plate.Width * 0.6f, plate.Height * 0.5f), 2f, delegate(Color c) { return c.G > c.R + 30 && c.G > c.B + 15; });
                    Check(dot == 0, "pedestal rank " + rank + " draws no green status dot, dark=" + dark + " (" + dot + " px)");
                }
            }
        }
        using (var small = new Bitmap(60, 60, PixelFormat.Format32bppPArgb))
        using (var large = new Bitmap(60, 60, PixelFormat.Format32bppPArgb)) {
            using (var g = Graphics.FromImage(small)) ShellCatalog.DrawBadge(g, 3, new RectangleF(0, 0, 60, 60), 6f, true);
            using (var g = Graphics.FromImage(large)) ShellCatalog.DrawBadge(g, 3, new RectangleF(0, 0, 60, 60), 6f, true, 22f);
            Func<Color, bool> any = delegate(Color c) { return c.A > 40; };
            var beyond = new RectangleF(24.5f, 6f, 10f, 22f);
            Check(CountPixels(small, beyond, 1f, any) == 0 && CountPixels(large, beyond, 1f, any) > 10, "the pedestal badge is drawn at 22 px, the default stays 18 px");
        }
    }

    static void PixelPetPresentation() {
        Size size = PixelCompanionRenderer.LogicalSize;
        Check(PixelCompanionRenderer.Pill.Bottom <= CompanionPaint.WatermarkRect(size).Y, "the status pill clears the trial watermark");
        for (int c = 0; c <= CompanionSettings.MaxCharacterIndex; c++) {
            var sheet = (Bitmap)PixelCompanionRenderer.Sheet(c);
            int feet = 0;
            for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) if (sheet.GetPixel(x, y).A > 16) feet = Math.Max(feet, y + 1);
            Check(feet == PixelCompanionRenderer.SheetFeet[c], ShellCatalog.PetIds[c] + " stands on its own lowest row (" + feet + ")");
        }
        string[] tiers = { "free", "supporter", "coffee", "founder" };
        foreach (bool dark in new[] { false, true }) {
            var look = new PluginAppearance(dark, false);
            var shots = new List<Bitmap>();
            try {
                foreach (string tier in tiers) {
                    using (var window = CompanionHost.Create(null, new CompanionSettings { Id = CompanionIds.Pixel, Character = 0 })) {
                        window.AppearanceSource = delegate { return look; };
                        window.UpdateState(CompanionState(tier, 82));
                        shots.Add(window.RenderPreview(2f));
                    }
                }
                for (int a = 0; a < shots.Count; a++) {
                    for (int b = a + 1; b < shots.Count; b++) Check(CountDifferences(shots[a], shots[b]) > 400, tiers[a] + " and " + tiers[b] + " pets are styled differently, dark=" + dark);
                    // No housing: everything around the pet and beside the pill is see-through.
                    Func<Color, bool> painted = delegate(Color c) { return c.A > 24; };
                    int cage = CountPixels(shots[a], new RectangleF(0, 0, size.Width, 8), 2f, painted) + CountPixels(shots[a], new RectangleF(0, 0, 14, 84), 2f, painted)
                        + CountPixels(shots[a], new RectangleF(size.Width - 14, 0, 14, 84), 2f, painted) + CountPixels(shots[a], new RectangleF(0, 130, size.Width, 18), 2f, painted);
                    Check(cage == 0, tiers[a] + " pet has no housing around it, dark=" + dark + " (" + cage + " px)");
                }
            } finally {
                foreach (Bitmap b in shots) b.Dispose();
            }
        }
    }

    static void SharedUiFoundationWiring() {
        // 1. ThemeTokens6: the six frozen themes, legacy migration, donor gate and day/night parity.
        var snap = CompanionSnapshot("free", 60, false, true);
        snap.VisualPreferences.ThemeStyle = "retro";
        Check(PluginThemeResolver.ResolveThemeKey(snap, ApiConnectionState.Connected) == "retro", "a connected main app's theme is mirrored as reported");
        snap.VisualPreferences.ThemeStyle = "amber";
        Check(PluginThemeResolver.ResolveThemeKey(snap, ApiConnectionState.Connected) == "leica", "legacy amber migrates to leica via ThemeTokens6");
        snap.VisualPreferences.ThemeStyle = "";
        string prevOffline = PluginThemeResolver.OfflineThemeStyleOverrideForTest;
        try {
            PluginThemeResolver.OfflineThemeStyleOverrideForTest = "retro";
            Check(PluginThemeResolver.ResolveThemeKey(snap, ApiConnectionState.Offline) == "nordic", "the settings file alone never unlocks a donor theme");
            var paid = CompanionSnapshot("supporter", 60, false, true);
            paid.VisualPreferences.ThemeStyle = "";
            Check(PluginThemeResolver.ResolveThemeKey(paid, ApiConnectionState.Connected) == "retro", "a verified in-memory ticket unlocks the stored donor theme");
            PluginThemeResolver.OfflineThemeStyleOverrideForTest = "mist";
            Check(PluginThemeResolver.ResolveThemeKey(snap, ApiConnectionState.Offline) == "mica", "legacy mist migrates to mica");
            PluginThemeResolver.OfflineThemeStyleOverrideForTest = "graphite";
            Check(PluginThemeResolver.ResolveThemeKey(snap, ApiConnectionState.Offline) == "nordic", "legacy graphite migrates to nordic");
        } finally {
            PluginThemeResolver.OfflineThemeStyleOverrideForTest = prevOffline;
        }
        Check(!new PluginAppearance(true, false, "nordic").SameAs(new PluginAppearance(true, false, "retro"))
            && new PluginAppearance(true, false, "nordic").SameAs(new PluginAppearance(true, false, null)), "appearance changes with the normalized theme key");
        foreach (string key in MyFinder.SharedUi.ThemeTokens6.Keys) {
            var day = PluginContextMenu.PaletteFor(key, false);
            var night = PluginContextMenu.PaletteFor(key, true);
            Check(day.Card.A == 255 && night.Card.A == 255
                && MyFinder.SharedUi.ThemeTokens6.MeetsAa(day.Foreground, day.Card) && MyFinder.SharedUi.ThemeTokens6.MeetsAa(night.Foreground, night.Card)
                && MyFinder.SharedUi.ThemeTokens6.ContrastRatio(day.Border, day.Card) >= 1.2 && MyFinder.SharedUi.ThemeTokens6.ContrastRatio(night.Border, night.Card) >= 1.2
                && MyFinder.SharedUi.ThemeTokens6.RelativeLuminance(day.Card) > MyFinder.SharedUi.ThemeTokens6.RelativeLuminance(night.Card),
                key + " menu palette is opaque, AA-legible, edged and keeps day/night parity");
        }
        var prevSource = PluginContextMenu.ThemeKeySource;
        var prevDark = PluginContextMenu.DarkOverrideForTest;
        var prevStyle = PluginContextMenu.StyleOverrideForTest;
        try {
            PluginContextMenu.StyleOverrideForTest = null;
            PluginContextMenu.DarkOverrideForTest = false;
            PluginContextMenu.ThemeKeySource = delegate { return "nothing"; };
            bool d, large;
            var pal = PluginContextMenu.ResolvePalette(out d, out large);
            Check(SystemInformation.HighContrast || pal.Card.ToArgb() == PluginContextMenu.PaletteFor("nothing", false).Card.ToArgb(), "the menu follows the plugin's resolved theme");
        } finally {
            PluginContextMenu.ThemeKeySource = prevSource;
            PluginContextMenu.DarkOverrideForTest = prevDark;
            PluginContextMenu.StyleOverrideForTest = prevStyle;
        }

        // 2. NoActivateMenuHost: D2 placement and outside-click watcher routing.
        var screen = new Rectangle(0, 0, 1920, 1080);
        var work = new Rectangle(0, 0, 1920, 1040);
        var menuSize = new Size(220, 300);
        Point at = PluginContextMenu.ComputeShowPoint(new Point(600, 12), menuSize, screen, work, 40);
        Check(at.X == 600 && at.Y >= 44, "a menu opens below the host's safe top inset (bar.Bottom + 4 px): " + at);
        at = PluginContextMenu.ComputeShowPoint(new Point(600, 12), menuSize, screen, work, 0);
        Check(at.Y >= 28, "a top-strip cursor pushes the menu 16 px down: " + at);
        at = PluginContextMenu.ComputeShowPoint(new Point(1900, 1030), menuSize, screen, work, 0);
        Check(at.X <= 1920 - 220 - 2 && at.Y <= 1040 - 300 - 4, "the menu is clamped into the work area: " + at);
        Check(PluginContextMenu.ComputeShowPoint(new Point(600, 500), menuSize, screen, work, 40) == new Point(600, 500), "an ordinary placement is left alone");
        var prevActivator = MyFinder.SharedUi.NoActivateMenuHost.ForegroundActivator;
        int activations = 0;
        try {
            MyFinder.SharedUi.NoActivateMenuHost.ForegroundActivator = delegate(IntPtr hwnd) { activations++; };
            using (var menu = new ContextMenuStrip()) {
                PluginContextMenu.Apply(menu);
                menu.Items.Add(new ToolStripMenuItem("item"));
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                PluginContextMenu.ShowFromNoActivate(menu, new Point(wa.Left + 40, wa.Top + 200), 40);
                Application.DoEvents();
                Check(MyFinder.SharedUi.NoActivateMenuHost.IsAttached(menu) && menu.Visible && activations == 1 && MyFinder.SharedUi.NoActivateMenuHost.ActiveWatcherCount >= 1,
                    "no-activate menus are foregrounded once and watched for outside clicks");
                menu.Close();
                Application.DoEvents();
                Check(MyFinder.SharedUi.NoActivateMenuHost.ActiveWatcherCount == 0, "closing the menu stops its outside-click watcher");
            }
        } finally {
            MyFinder.SharedUi.NoActivateMenuHost.ForegroundActivator = prevActivator;
        }

        // 3. assets/ui-v2 locator: packaged layout first, repository walk second, null when absent.
        Check(uiV2Dir != null && Directory.Exists(uiV2Dir), "assets/ui-v2 is available to the test run (" + uiV2Dir + ")");
        string repoRoot = Path.GetFullPath(Path.Combine(uiV2Dir, Path.Combine("..", "..")));
        if (skinsDir.StartsWith(repoRoot, StringComparison.OrdinalIgnoreCase)) {
            Check(String.Equals(UiV2Assets.Locate(skinsDir), uiV2Dir, StringComparison.OrdinalIgnoreCase), "the dev layout walks up to the repository assets/ui-v2");
        }
        string fakeApp = Path.Combine(outputDir, "fake-app-" + Guid.NewGuid().ToString("N"));
        try {
            string fakeAssets = Path.Combine(fakeApp, Path.Combine("assets", "ui-v2"));
            string fakePlugin = Path.Combine(fakeApp, Path.Combine("plugins", "transparent-skin-widget"));
            Directory.CreateDirectory(fakeAssets);
            Directory.CreateDirectory(fakePlugin);
            Check(String.Equals(UiV2Assets.Locate(fakePlugin), Path.GetFullPath(fakeAssets), StringComparison.OrdinalIgnoreCase), "the packaged layout resolves <pluginExeDir>\\..\\..\\assets\\ui-v2 first");
            string orphan = Path.Combine(outputDir, "orphan-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(orphan);
            Check(UiV2Assets.Locate(orphan) == null || !UiV2Assets.Locate(orphan).StartsWith(outputDir, StringComparison.OrdinalIgnoreCase), "an unrelated folder finds no assets");
            Directory.Delete(orphan, true);
        } finally {
            if (Directory.Exists(fakeApp)) Directory.Delete(fakeApp, true);
        }
        Check(UiV2Assets.Directory == null && ShellCatalog.Available(ShellCatalog.ConsoleFor(3)) == null, "with no folder every surface falls back to its vector renderer");

        Process self = Process.GetCurrentProcess();
        IntPtr process = self.Handle;
        UiV2Assets.SetDirectoryOverride(uiV2Dir);
        try {
            // 4. Every shipped shell, sheet and badge decodes natively through ShellAssetCache (JPEG + alpha mask, PNG-8).
            string[] stems = {
                "p2-pop-s1-titanium-2x", "p2-pop-g1-walnut-2x", "p2-pop-g2-obsidian-2x", "p2-tws-s1-titanium-2x", "p2-tws-g1-walnut-2x", "p2-tws-g2-obsidian-2x",
                "p4-chassis-r3-leica-2x", "p4-chassis-r1-walnut-2x", "p4-chassis-r2-obsidian-2x",
                "p5-cardframe-s1-titanium-2x", "p5-cardframe-g1-walnut-2x", "p5-cardframe-g2-obsidian-2x",
                "p6-console-5cav-c1-silver-2x", "p6-console-5cav-c2-walnut-2x", "p6-console-5cav-c3-obsidian-2x"
            };
            for (int i = 0; i < stems.Length; i++) {
                var bmp = UiV2Assets.TryGet(stems[i]) as Bitmap;
                Check(bmp != null && bmp.GetPixel(0, 0).A == 0 && bmp.GetPixel(bmp.Width - 1, bmp.Height - 1).A == 0 && bmp.GetPixel(bmp.Width / 2, bmp.Height / 2).A == 255,
                    stems[i] + " composes JPEG + alpha into a transparent-cornered shell");
            }
            for (int tier = 1; tier <= 3; tier++) {
                ShellSpec[] specs = { ShellCatalog.ConsoleFor(tier), ShellCatalog.ClockFor(tier), ShellCatalog.PedestalFor(tier), ShellCatalog.AirPopFor(tier, false), ShellCatalog.AirPopFor(tier, true) };
                foreach (ShellSpec spec in specs) {
                    Image img = UiV2Assets.TryGet(spec.Stem);
                    bool inside = img != null && img.Width == spec.Source.Width && img.Height == spec.Source.Height;
                    foreach (Rectangle cavity in spec.Cavities) inside &= new Rectangle(Point.Empty, spec.Source).Contains(cavity);
                    Check(inside, spec.Stem + " matches its manifest size and every cavity lies inside it");
                }
                Check(UiV2Assets.TryGet(ShellCatalog.BadgeStem(tier)) != null, "B1 18 px titanium badge for tier " + tier + " decodes");
            }
            for (int c = 0; c <= CompanionSettings.MaxCharacterIndex; c++) {
                Image sheet = PixelCompanionRenderer.Sheet(c);
                Check(sheet != null && sheet.Width == 384 && sheet.Height == 256, ShellCatalog.PetIds[c] + " voxel sheet is a 6 x 4 grid of 64 px frames");
            }
            Check(UiV2Assets.TryGet("p6-no-such-shell") == null && UiV2Assets.CachedCount <= UiV2Assets.CacheEntries, "missing files fall back and the shell cache stays bounded (" + UiV2Assets.CachedCount + ")");

            // 5. Tier -> material on P4 / P5 / P6 (supporter, coffee, founder, trial previews founder; free stays vector).
            string[] tiers = { "free", "supporter", "coffee", "founder", "trial" };
            int[] material = { -1, 0, 1, 2, 2 };
            string[] clockStems = { "p4-chassis-r3-leica-2x", "p4-chassis-r1-walnut-2x", "p4-chassis-r2-obsidian-2x" };
            string[] pedestalStems = { "p5-cardframe-s1-titanium-2x", "p5-cardframe-g1-walnut-2x", "p5-cardframe-g2-obsidian-2x" };
            string[] consoleStems = { "p6-console-5cav-c1-silver-2x", "p6-console-5cav-c2-walnut-2x", "p6-console-5cav-c3-obsidian-2x" };
            var shots = new List<Bitmap>();
            try {
                for (int t = 0; t < tiers.Length; t++) {
                    var state = CompanionState(tiers[t]);
                    using (var clock = (FlipClockWindow)CompanionHost.Create(null, new CompanionSettings { Id = CompanionIds.FlipClock }))
                    using (var figurine = (FigurineWindow)CompanionHost.Create(null, new CompanionSettings { Id = CompanionIds.Figurine }))
                    using (var console = (AcousticConsoleWindow)CompanionHost.Create(null, new CompanionSettings { Id = CompanionIds.AcousticConsole })) {
                        clock.UtcNow = delegate { return FixedMinute; };
                        clock.UpdateState(state);
                        figurine.UpdateState(state);
                        console.UpdateState(state);
                        if (material[t] < 0) {
                            Check(clock.Shell == null && figurine.Shell == null && console.DeskLayout.Shell == null && clock.LayoutRank == 0 && console.LayoutRank == 0, "free companions keep the vector chassis");
                        } else {
                            Check(clock.Shell != null && clock.Shell.Stem == clockStems[material[t]] && clock.LayoutRank == 2 && clock.Measure(clock.LayoutRank).Height == 222 + FlipClockRenderer.TrialClearancePx,
                                tiers[t] + " flip clock wears " + clockStems[material[t]] + " with the +22 px trial clearance");
                            Check(figurine.Shell != null && figurine.Shell.Stem == pedestalStems[material[t]], tiers[t] + " pedestal wears " + pedestalStems[material[t]]);
                            Check(console.DeskLayout.Shell != null && console.DeskLayout.Shell.Stem == consoleStems[material[t]] && console.LayoutRank == 2, tiers[t] + " console wears " + consoleStems[material[t]]);
                            RectangleF shellRect = FlipClockRenderer.ShellRect(clock.Shell);
                            Check(shellRect.Bottom <= FlipClockRenderer.Measure(2).Height - FlipClockRenderer.TrialClearancePx + 0.5f, tiers[t] + " clock shell stays clear of the trial watermark band");
                            Check(PedestalRenderer.ShellRect(figurine.Shell).Bottom <= CompanionPaint.WatermarkRect(PedestalRenderer.LogicalSize).Y, tiers[t] + " card frame stays clear of the trial watermark");
                            ConsoleLayout desk = console.DeskLayout;
                            RectangleF plate = desk.ShellRect;
                            Check(desk.Bounds(ConsoleRegion.OutputSwitch) == desk.Shell.Cavity(0, plate) && desk.Display == desk.Shell.Cavity(1, plate) && desk.Bounds(ConsoleRegion.OutputMute) == desk.Shell.Cavity(2, plate)
                                && desk.Bounds(ConsoleRegion.MicMute) == desk.Shell.Cavity(3, plate) && desk.Slot == desk.Shell.Cavity(4, plate), tiers[t] + " maps switch, display, output mute, mic mute and fader to cavities 0-4");
                            Check(Math.Abs(desk.Circle.Width - desk.Circle.Height) < 0.1f && Math.Abs(plate.Width / plate.Height - desk.Shell.Aspect) < 0.01f && plate.Bottom <= CompanionPaint.WatermarkRect(ConsoleRenderer.Measure(2)).Y,
                                tiers[t] + " shell keeps its proportions, a round key and the watermark clearance");
                            ConsoleRegion[] regions = { ConsoleRegion.MicMute, ConsoleRegion.OutputMute, ConsoleRegion.OutputSwitch, ConsoleRegion.Fader };
                            for (int a = 0; a < regions.Length; a++) {
                                for (int b = a + 1; b < regions.Length; b++) Check(!desk.Bounds(regions[a]).IntersectsWith(desk.Bounds(regions[b])), tiers[t] + " shell cavities " + regions[a] + "/" + regions[b] + " never overlap");
                                Check(ConsoleRenderer.HitTest(Center(desk.Bounds(regions[a])), desk, true) == regions[a], tiers[t] + " shell hit-test finds " + regions[a]);
                            }
                        }
                        shots.Add(clock.RenderPreview(1f));
                        shots.Add(figurine.RenderPreview(1f));
                        shots.Add(console.RenderPreview(1f));
                    }
                }
                Check(CountDifferences(shots[0], shots[3]) > 2000 && CountDifferences(shots[3], shots[6]) > 1000 && CountDifferences(shots[6], shots[9]) > 1000, "each paid tier's P4 chassis renders visibly different from the next");
                Check(CountDifferences(shots[1], shots[4]) > 2000 && CountDifferences(shots[2], shots[5]) > 1000, "P5 / P6 shells replace the vector chassis");
                int sheetW = 0, sheetH = 0;
                for (int i = 0; i < shots.Count; i++) { sheetW = Math.Max(sheetW, shots[i].Width); sheetH = Math.Max(sheetH, shots[i].Height); }
                using (var sheet = new Bitmap(sheetW * 3 + 40, (sheetH + 10) * tiers.Length + 10))
                using (var g = Graphics.FromImage(sheet)) {
                    g.Clear(Color.FromArgb(255, 92, 98, 110));
                    for (int i = 0; i < shots.Count; i++) g.DrawImageUnscaled(shots[i], 10 + (i % 3) * (sheetW + 10), 10 + (i / 3) * (sheetH + 10));
                    string file = Path.Combine(outputDir, "v23-shell-companions.png");
                    sheet.Save(file, ImageFormat.Png);
                    Check(new FileInfo(file).Length > 4096, "rendered the v2.3 shell companion showcase");
                }
            } finally {
                foreach (Bitmap b in shots) b.Dispose();
            }

            ConsoleModeOneAndPedestal();
            PixelPetPresentation();

            // 6. P6 output switch and 1% wheel detents, in the shell desk, the vector desk and the free console.
            using (var console = new AcousticConsoleWindow(null, new CompanionSettings { Id = CompanionIds.AcousticConsole, AnchorXRatio = 0.02, AnchorYRatio = 0.02 })) {
                var actions = new List<string>();
                console.ActionRequested += delegate(string action, int? volume) { actions.Add(action + (volume.HasValue ? ":" + volume.Value : "")); };
                console.UpdateState(new CompanionViewState { Connection = ApiConnectionState.Connected, Snapshot = SwitchSnapshot("supporter", "speaker", false) });
                console.ApplyOptions(false, false, 100);
                console.Show();
                Check(console.DeskLayout.Shell != null && console.OutputSwitchOffered && console.OutputSwitchEnabled, "a supporter desk offers the output switch in the silver shell's round cavity");
                ClickLogical(console, console.DpiScale, Center(console.DeskLayout.Bounds(ConsoleRegion.OutputSwitch)));
                Wheel(console, 120);
                Wheel(console, -120);
                Wheel(console, -120);
                Check(String.Join(",", actions.ToArray()) == "output_toggle,set_volume:41,set_volume:40,set_volume:39", "switch click and wheel notches map to single whitelisted actions (" + String.Join(",", actions.ToArray()) + ")");
                Check(console.PreviewVolume == 39, "wheel notches accumulate on the optimistic fader position");
                actions.Clear();
                Wheel(console, 30); Wheel(console, 60); Wheel(console, -10);
                Check(actions.Count == 0 && console.PreviewVolume == 39, "fractional wheel input accumulates with direction");
                Wheel(console, 40); Wheel(console, 300); Wheel(console, 60); Wheel(console, -480);
                Check(String.Join(",", actions.ToArray()) == "set_volume:40,set_volume:42,set_volume:43,set_volume:39",
                    "combined detents emit one command per event and preserve the remainder");
                actions.Clear();
                var headsetSnap = SwitchSnapshot("supporter", "headset", true);
                console.UpdateState(new CompanionViewState { Connection = ApiConnectionState.Connected, Snapshot = headsetSnap });
                ClickLogical(console, console.DpiScale, Center(console.DeskLayout.Bounds(ConsoleRegion.OutputSwitch)));
                Check(actions.Count == 0 && console.OutputSwitchOffered && !console.OutputSwitchEnabled, "a pending switch cannot be repeated");
                Check(ConsoleRenderer.ActiveOutputLabel(headsetSnap.Audio) == "切换中" && ConsoleRenderer.ActiveOutputLabel(SwitchSnapshot("supporter", "headset", false).Audio) == "耳机"
                    && ConsoleRenderer.ActiveOutputLabel(SwitchSnapshot("supporter", "speaker", false).Audio) == "扬声器", "the key names the active output and shows no battery");
                var older = SwitchSnapshot("supporter", "speaker", false);
                older.ContractVersion = 5;
                older.Capabilities = null;
                Check(!ConsoleRenderer.OutputSwitchOffered(older), "older main apps without the contract get no switch");
                older.Capabilities = new[] { "output_toggle" };
                older.Audio.HeadsetAvailable = false;
                Check(!ConsoleRenderer.OutputSwitchOffered(older), "the switch needs both a speaker and a headset");
                console.AllowClose();
            }
            UiV2Assets.SetDirectoryOverride(null);
            using (var console = new AcousticConsoleWindow(null, new CompanionSettings { Id = CompanionIds.AcousticConsole, AnchorXRatio = 0.02, AnchorYRatio = 0.02 })) {
                var actions = new List<string>();
                console.ActionRequested += delegate(string action, int? volume) { actions.Add(action + (volume.HasValue ? ":" + volume.Value : "")); };
                console.UpdateState(new CompanionViewState { Connection = ApiConnectionState.Connected, Snapshot = SwitchSnapshot("coffee", "speaker", false) });
                console.ApplyOptions(false, false, 100);
                console.Show();
                RectangleF sw = ConsoleRenderer.Bounds(ConsoleRegion.OutputSwitch, 2);
                Check(console.DeskLayout.Shell == null && !sw.IntersectsWith(ConsoleRenderer.Bounds(ConsoleRegion.OutputMute, 2)) && !sw.IntersectsWith(ConsoleRenderer.Bounds(ConsoleRegion.MicMute, 2))
                    && !sw.IntersectsWith(ConsoleRenderer.Bounds(ConsoleRegion.Fader, 2)), "the vector desk's round switch clears every other control");
                ClickLogical(console, console.DpiScale, Center(sw));
                Wheel(console, 120);
                Check(String.Join(",", actions.ToArray()) == "output_toggle,set_volume:41", "the vector desk wires the same switch and wheel (" + String.Join(",", actions.ToArray()) + ")");
                console.OnActionFinished(false);
                console.UpdateState(CompanionState("free"));
                actions.Clear();
                Wheel(console, 120);
                ClickLogical(console, console.DpiScale, Center(console.DeskLayout.Circle));
                Check(actions.Count == 1 && actions[0] == "set_volume:41" && !console.OutputSwitchOffered, "the free console takes wheel detents, and its round key is inert without two outputs");
                actions.Clear();
                console.UpdateState(new CompanionViewState { Connection = ApiConnectionState.Connected, Snapshot = SwitchSnapshot("free", "speaker", false) });
                ClickLogical(console, console.DpiScale, Center(console.DeskLayout.Bounds(ConsoleRegion.OutputSwitch)));
                ClickLogical(console, console.DpiScale, Center(console.DeskLayout.Bounds(ConsoleRegion.OutputMute)));
                ClickLogical(console, console.DpiScale, Center(console.DeskLayout.Bounds(ConsoleRegion.MicMute)));
                Check(String.Join(",", actions.ToArray()) == "output_toggle,mute_toggle,mic_mute_toggle", "all three free keys raise their own action (" + String.Join(",", actions.ToArray()) + ")");
                actions.Clear();
                var revoked = SwitchSnapshot("free", "speaker", false);
                revoked.AudioControlAuthorized = false;
                console.UpdateState(new CompanionViewState { Connection = ApiConnectionState.Connected, Snapshot = revoked });
                ClickLogical(console, console.DpiScale, Center(console.DeskLayout.Circle));
                Check(actions.Count == 0 && console.OutputSwitchOffered, "a revoked audio grant blocks the output switch");
                console.AllowClose();
            }
            UiV2Assets.SetDirectoryOverride(uiV2Dir);

            // 7. P7 baked voxel sheets: crisp nearest-neighbour cells, event-driven animation that stops by itself.
            Image panda = PixelCompanionRenderer.Sheet(1);
            using (var crisp = DibLayeredSurface.RenderToBitmap(PixelCompanionRenderer.LogicalSize, 2f, delegate(Graphics g, SizeF size) {
                PixelCompanionRenderer.BlitSheet(g, panda, 1, 0, 0);
            })) {
                int side = PixelCompanionRenderer.SheetSide(2f), zoom = side / PixelCompanionRenderer.SheetCell;
                int x0 = (int)Math.Round((PixelCompanionRenderer.LogicalSize.Width * 2f - side) / 2f), y0 = (int)Math.Round(PixelCompanionRenderer.GroundY * 2f - PixelCompanionRenderer.SheetFeet[1] * zoom);
                int blocks = 0, broken = 0, opaque = 0;
                for (int y = y0; y < y0 + side; y += zoom) {
                    for (int x = x0; x < x0 + side; x += zoom) {
                        Color c = crisp.GetPixel(x, y);
                        if (c.A > 0) opaque++;
                        blocks++;
                        if (crisp.GetPixel(x + 1, y) != c || crisp.GetPixel(x, y + 1) != c || crisp.GetPixel(x + 1, y + 1) != c) broken++;
                    }
                }
                Check(zoom == 3 && opaque > 200 && broken == 0, "voxel cells stay whole 3 x 3 blocks at 200% (" + broken + "/" + blocks + " broken, " + opaque + " opaque)");
            }
            using (var slimeShot = CompanionShot(CompanionIds.Pixel, CompanionState("founder"), 0))
            using (var drakShot = CompanionShot(CompanionIds.Pixel, CompanionState("founder"), 5))
            using (var lockedShot = CompanionShot(CompanionIds.Pixel, CompanionState("supporter"), 5))
            using (var supporterSlime = CompanionShot(CompanionIds.Pixel, CompanionState("supporter"), 0)) {
                Check(CountDifferences(slimeShot, drakShot) > 150, "the founder drakling renders from its own sheet");
                Check(CountDifferences(lockedShot, supporterSlime) == 0, "a locked character shows the slime");
            }
            using (var pixel = new PixelCompanionWindow(null, new CompanionSettings { Id = CompanionIds.Pixel, AnchorXRatio = 0.02, AnchorYRatio = 0.02 })) {
                pixel.UpdateState(CompanionState("founder", 60));
                pixel.ApplyOptions(false, false, 100);
                pixel.Show();
                PumpFor(40);
                Check(!pixel.IsAnimating && pixel.ActiveTimerCount == 0, "the pixel companion rests on a static frame with no timer");
                int renders = pixel.RenderCount;
                pixel.UpdateState(CompanionState("founder", 95));
                Check(pixel.IsAnimating && pixel.ActiveTimerCount == 1, "a mood change plays one short sheet animation");
                var clock = Stopwatch.StartNew();
                PumpUntil(delegate { return !pixel.IsAnimating; }, 3000);
                Check(!pixel.IsAnimating && clock.ElapsedMilliseconds < 2500 && pixel.ActiveTimerCount == 0 && pixel.AnimationFrame == 0 && pixel.RenderCount > renders + 3,
                    "the animation stops by itself and returns to the rest frame (" + clock.ElapsedMilliseconds + " ms)");
                renders = pixel.RenderCount;
                PumpFor(300);
                Check(pixel.RenderCount == renders, "no repaint while resting");
                var calm = CompanionState("founder", 10);
                calm.Snapshot.VisualPreferences.ReducedMotion = true;
                pixel.UpdateState(calm);
                Check(!pixel.IsAnimating, "reduced motion suppresses the reaction");
                pixel.SetFrozen(true);
                pixel.UpdateState(CompanionState("founder", 95));
                Check(!pixel.IsAnimating && pixel.ActiveTimerCount == 0, "a frozen companion never animates");
                pixel.SetFrozen(false);
                pixel.AllowClose();
            }

            // 8. P2 Air-Pop shells: material per tier, close hotspot inside the glass panel, free stays themed vector.
            var pop = new AirPopPayload { EventType = "device_connected", DeviceId = "g", DeviceName = "DualSense", DeviceKind = "gamepad", Percent = 72, EntitlementTier = "supporter" };
            Size popSize = AirPopRenderer.ComputeLogicalSize(pop);
            var popLayout = AirPopRenderer.ComputeLayout(popSize, pop);
            RectangleF popPanel = popLayout.Shell == null ? RectangleF.Empty : popLayout.Shell.Cavity(ShellCatalog.PopPanel, popLayout.Card);
            Check(popLayout.Shell != null && popLayout.Shell.Stem == "p2-pop-s1-titanium-2x" && popPanel.Contains(popLayout.Close) && popPanel.Contains(popLayout.Plaque)
                && AirPopRenderer.GetCloseButtonRect(popSize, pop) == popLayout.Close, "supporter Air-Pop wears titanium with its close hotspot and plaque inside the glass panel");
            var buds = new AirPopPayload { EventType = "charging_started", DeviceId = "b", DeviceName = "Buds", DeviceKind = "earbuds", EntitlementTier = "founder", Buds = new ApiBudsSnapshot { Left = 80, Right = 70, Case = 50 } };
            var budsLayout = AirPopRenderer.ComputeLayout(AirPopRenderer.ComputeLogicalSize(buds), buds);
            Check(budsLayout.Shell != null && budsLayout.Shell.Stem == "p2-tws-g2-obsidian-2x" && budsLayout.RingY + 44f <= budsLayout.Shell.Cavity(ShellCatalog.PopPanel, budsLayout.Card).Bottom + 1f
                && budsLayout.TextX + budsLayout.RingStep * 2f + 58f <= budsLayout.Shell.Cavity(ShellCatalog.PopPanel, budsLayout.Card).Right,
                "founder TWS Air-Pop wears obsidian and its three rings fit the panel");
            var freePop = new AirPopPayload { EventType = "device_connected", DeviceId = "g", DeviceName = "DualSense", DeviceKind = "gamepad", Percent = 72, EntitlementTier = "free" };
            Check(AirPopRenderer.ComputeLayout(popSize, freePop).Shell == null && AirPopRenderer.GetCloseButtonRect(popSize, freePop) == AirPopRenderer.GetCloseButtonRect(popSize), "free Air-Pop keeps the vector card");
            using (var popShot = DibLayeredSurface.RenderToBitmap(popSize, 1f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, pop, false, 0f, new PluginAppearance(false, false, "nordic")); }))
            using (var freeDay = DibLayeredSurface.RenderToBitmap(popSize, 1f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, freePop, false, 0f, new PluginAppearance(false, false, "nordic")); }))
            using (var freeRetro = DibLayeredSurface.RenderToBitmap(popSize, 1f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, freePop, false, 0f, new PluginAppearance(false, false, "retro")); }))
            using (var freeNight = DibLayeredSurface.RenderToBitmap(popSize, 1f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, freePop, false, 0f, new PluginAppearance(true, false, "retro")); })) {
                Check(popShot.GetPixel(popSize.Width / 2, popSize.Height / 2).A > 200 && CountDifferences(popShot, freeDay) > 1500, "the titanium shell replaces the vector card");
                Check(CountDifferences(freeDay, freeRetro) > 400 && CountDifferences(freeRetro, freeNight) > 1500, "free Air-Pop follows the ThemeTokens6 theme and tone");
            }
            // The charging bolt is a vector icon in the charge colour, beside the status line and under a charging bud.
            Check(PluginText.T("已接通电源 · 充电中").IndexOf('\u26A1') < 0, "the plugged-in line carries no emoji");
            var plugged = new AirPopPayload { EventType = "charging_started", DeviceId = "g", DeviceName = "DualSense", DeviceKind = "gamepad", Percent = 72, Charging = true, EntitlementTier = "free" };
            var plugLayout = AirPopRenderer.ComputeLayout(popSize, plugged);
            var caseIdle = new AirPopPayload { EventType = "device_connected", DeviceId = "b", DeviceName = "Buds", DeviceKind = "earbuds", EntitlementTier = "free", Buds = new ApiBudsSnapshot { Left = 80, Right = 70, Case = 50 } };
            var caseCharging = new AirPopPayload { EventType = "device_connected", DeviceId = "b", DeviceName = "Buds", DeviceKind = "earbuds", EntitlementTier = "free", Buds = new ApiBudsSnapshot { Left = 80, Right = 70, Case = 50, LeftCharging = true } };
            Size budSize = AirPopRenderer.ComputeLogicalSize(caseIdle);
            var budLayout = AirPopRenderer.ComputeLayout(budSize, caseIdle);
            using (var shot = DibLayeredSurface.RenderToBitmap(popSize, 2f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, plugged, false, 0f, PluginAppearance.Night); }))
            using (var idle = DibLayeredSurface.RenderToBitmap(budSize, 2f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, caseIdle, false, 0f, PluginAppearance.Night); }))
            using (var charge = DibLayeredSurface.RenderToBitmap(budSize, 2f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, caseCharging, false, 0f, PluginAppearance.Night); })) {
                Func<Color, bool> green = delegate(Color c) { return c.G > 150 && c.G > c.R + 60 && c.G > c.B + 20; };
                Check(CountPixels(shot, new RectangleF(plugLayout.TextX, plugLayout.SubY + 1f, 12f, 14f), 2f, green) > 12, "the plugged-in card draws the vector bolt");
                var foot = new RectangleF(budLayout.TextX + 29f, budLayout.RingY + 31f, 16f, 12f);
                Check(CountPixels(charge, foot, 2f, green) > 8 && CountPixels(idle, foot, 2f, green) == 0, "only a charging bud draws the bolt beside its label");
            }
            var gallery = new List<Bitmap>();
            try {
                string[] popTiers = { "supporter", "coffee", "founder" };
                foreach (string tier in popTiers) {
                    var single = new AirPopPayload { EventType = "device_connected", DeviceId = "g", DeviceName = "DualSense", DeviceKind = "gamepad", Percent = 72, EntitlementTier = tier, MemberNo = "NO.042" };
                    var tws = new AirPopPayload { EventType = "charging_started", DeviceId = "b", DeviceName = "Buds Pro", DeviceKind = "earbuds", EntitlementTier = tier, MemberNo = "NO.042", Buds = new ApiBudsSnapshot { Left = 80, Right = 64, Case = 35, CaseCharging = true } };
                    gallery.Add(DibLayeredSurface.RenderToBitmap(AirPopRenderer.ComputeLogicalSize(single), 1f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, single, false, 0f, new PluginAppearance(false, false, "nordic")); }));
                    gallery.Add(DibLayeredSurface.RenderToBitmap(AirPopRenderer.ComputeLogicalSize(tws), 1f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, tws, true, 0f, new PluginAppearance(true, false, "nordic")); }));
                    var desk = new CompanionViewState { Connection = ApiConnectionState.Connected, Snapshot = SwitchSnapshot(tier, tier == "coffee" ? "headset" : "speaker", false) };
                    ConsoleLayout layout = ConsoleLayout.For(2, ShellCatalog.Available(ShellCatalog.ConsoleFor(ShellCatalog.RankForTier(tier))));
                    gallery.Add(DibLayeredSurface.RenderToBitmap(ConsoleRenderer.Measure(2), 1f, delegate(Graphics g, SizeF size) { ConsoleRenderer.Paint(g, size, desk, layout, null, ConsoleRegion.None, false, true, true, new PluginAppearance(tier == "founder", false, "nordic"), null); }));
                }
                for (int c = 0; c <= CompanionSettings.MaxCharacterIndex; c++) {
                    int character = c;
                    gallery.Add(DibLayeredSurface.RenderToBitmap(PixelCompanionRenderer.LogicalSize, 1f, delegate(Graphics g, SizeF size) { PixelCompanionRenderer.Paint(g, size, CompanionState("founder", 60 + character * 7, character == 2), character % 4, character, new PluginAppearance(character % 2 == 1, false, "nordic"), null, 0, false); }));
                }
                int cellW = 0, cellH = 0;
                foreach (Bitmap b in gallery) { cellW = Math.Max(cellW, b.Width); cellH = Math.Max(cellH, b.Height); }
                using (var sheet = new Bitmap(cellW * 3 + 40, (cellH + 10) * ((gallery.Count + 2) / 3) + 10))
                using (var g = Graphics.FromImage(sheet)) {
                    g.Clear(Color.FromArgb(255, 92, 98, 110));
                    for (int i = 0; i < gallery.Count; i++) g.DrawImageUnscaled(gallery[i], 10 + (i % 3) * (cellW + 10), 10 + (i / 3) * (cellH + 10));
                    string file = Path.Combine(outputDir, "v23-shell-airpop-console-pets.png");
                    sheet.Save(file, ImageFormat.Png);
                    Check(new FileInfo(file).Length > 4096, "rendered the v2.3 Air-Pop / console / pixel showcase");
                }
            } finally {
                foreach (Bitmap b in gallery) b.Dispose();
            }

            // 9. Shell and day/night render cycles leak no GDI or USER handles.
            Action cycle = delegate {
                string[] cycleTiers = { "supporter", "coffee", "founder" };
                for (int i = 0; i < CompanionIds.All.Length; i++) {
                    using (var window = CompanionHost.Create(null, new CompanionSettings { Id = CompanionIds.All[i], AnchorXRatio = 0.5, AnchorYRatio = 0.5, Character = 4 })) {
                        bool dark = false;
                        window.AppearanceSource = delegate { return new PluginAppearance(dark, false, "leica"); };
                        window.UpdateState(CompanionState("founder"));
                        window.Show();
                        for (int n = 0; n < 6; n++) {
                            dark = n % 2 == 0;
                            window.UpdateState(CompanionState(cycleTiers[n % 3], 20 + n * 12));
                        }
                        window.AllowClose();
                        window.Close();
                    }
                }
                foreach (string tier in cycleTiers) {
                    pop.EntitlementTier = tier;
                    using (var b = DibLayeredSurface.RenderToBitmap(popSize, 1.5f, delegate(Graphics g, SizeF size) { AirPopRenderer.Paint(g, size, pop, false, 0.3f, new PluginAppearance(tier == "coffee", false, "mica")); })) GC.KeepAlive(b);
                }
            };
            cycle();
            GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents();
            int gdiBefore = GetGuiResources(process, 0), userBefore = GetGuiResources(process, 1);
            for (int i = 0; i < 8; i++) cycle();
            GC.Collect(); GC.WaitForPendingFinalizers(); Application.DoEvents();
            int gdiAfter = GetGuiResources(process, 0), userAfter = GetGuiResources(process, 1);
            Console.WriteLine("  shell + day/night cycles: GDI " + gdiBefore + "->" + gdiAfter + ", USER " + userBefore + "->" + userAfter + ", shells cached " + UiV2Assets.CachedCount + ", loads " + UiV2Assets.LoadCount);
            Check(gdiBefore > 0 && userBefore > 0 && gdiAfter - gdiBefore <= 0 && userAfter - userBefore <= 0, "32 shell/day-night open-render-close cycles leak no GDI or USER handles");
        } finally {
            UiV2Assets.SetDirectoryOverride(null);
            GC.KeepAlive(self);
        }
        Check(UiV2Assets.CachedCount == 0 && UiV2Assets.DisposedCount > 0, "dropping the folder disposes every cached shell deterministically");
    }
}
