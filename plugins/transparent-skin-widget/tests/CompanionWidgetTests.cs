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
                int y0 = (int)Math.Round(58f * scales[s] - 8 * zoom) + zoom + zoom / 2;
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
        string[] labels = { "✦ 支持者", "咖啡会员", "★ 曜金会员", "典藏试装 · 04:59" };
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
            RectangleF strip = ConsoleRenderer.DeniedStripRect(ranks[i]);
            Check(!strip.IntersectsWith(ConsoleRenderer.Bounds(ConsoleRegion.MicMute, ranks[i])) && !strip.IntersectsWith(ConsoleRenderer.Bounds(ConsoleRegion.OutputMute, ranks[i])) && strip.Right < size.Width, "variant " + ranks[i] + " grant strip leaves the buttons clear");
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
        Check(ConsoleRenderer.HitTest(new PointF(40, 30), 0) == ConsoleRegion.OutputMute && ConsoleRenderer.HitTest(new PointF(120, 30), 0) == ConsoleRegion.MicMute
            && ConsoleRenderer.HitTest(new PointF(60, 60), 2) == ConsoleRegion.MicMute && ConsoleRenderer.HitTest(new PointF(266, 36), 2) == ConsoleRegion.OutputMute
            && ConsoleRenderer.HitTest(new PointF(200, 80), 2) == ConsoleRegion.Fader && ConsoleRenderer.HitTest(new PointF(200, 80), 0) == ConsoleRegion.None, "console hit regions match each variant");
        Check(ConsoleRenderer.DetentStep == 1, "P6 ConsoleRenderer.DetentStep uses 1% precision");
        Check(ConsoleRenderer.VolumeAt(-50, 2) == 0 && ConsoleRenderer.VolumeAt(999, 2) == 100 && ConsoleRenderer.VolumeAt(203, 2) % ConsoleRenderer.DetentStep == 0, "fader clamps and snaps to detents");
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
            click(60, 60, 60, 60);
            click(266, 36, 266, 36);
            click(60, 60, 200, 10);
            click(180, 80, 284, 80);
            Check(String.Join(",", actions.ToArray()) == "mic_mute_toggle,mute_toggle,set_volume:100", "clicks and one fader drag map to single whitelisted actions (" + String.Join(",", actions.ToArray()) + ")");
            Check(console.PreviewVolume == 100, "the fader holds its position until the main app confirms");
            console.OnActionFinished(false);
            Check(!console.PreviewVolume.HasValue, "a refused action returns the fader to the real volume");

            // P1-3: offline state disables acoustic-console mute/mic/volume controls
            actions.Clear();
            console.UpdateState(new CompanionViewState { Connection = ApiConnectionState.Offline, Snapshot = CompanionSnapshot("coffee", 60, false, true) });
            click(40, 30, 40, 30);
            click(120, 30, 120, 30);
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
            pixel.UpdateState(CompanionState("supporter"));
            pixel.ToggleCharacter();
            Check(pixel.Config.Character == 0, "character switching is locked below founder");
            pixel.UpdateState(CompanionState("founder"));
            pixel.ToggleCharacter();
            Check(pixel.Config.Character == 1, "founder click toggles the character");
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
}
