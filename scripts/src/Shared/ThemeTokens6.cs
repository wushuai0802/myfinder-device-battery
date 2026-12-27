using System;
using System.Collections.Generic;
using System.Drawing;

// Shared zero-DLL UI foundation (v2.3). Compiled directly into BOTH AtkMouseBattery.exe and
// MyFinderSkinWidget.exe by csc.exe (.NET Framework 4.x, C# 5). Keep this file C# 5 only:
// no ?. / $"" / nameof / expression-bodied members / out var / tuples / pattern matching.
namespace MyFinder.SharedUi {
    internal enum ThemeTone { Day = 0, Night = 1 }

    internal enum ThemeTier { Free = 0, Donor = 1 }

    // Colour slots ported 1:1 from the frozen S1-Style-Preview-v2 CSS custom properties
    // (.app-window[data-style][data-theme]). Border slots carry the colour of the CSS border
    // shorthand; their widths live in ThemeMetric.*BorderWidth. "0"/"none" borders are transparent.
    internal enum ThemeColor {
        WindowBackground,
        RailBackground,
        BarBackground,
        CanvasBackground,
        Ink,
        SubInk,
        Rule,
        Accent,
        Ok,
        OkGraphic,
        OkInk,
        OkSoft,
        Blue,
        BlueInk,
        Warn,
        WarnInk,
        WindowBorder,
        BarDivider,
        RailDivider,
        CardBackground,
        CardBorder,
        CardSelectedBackground,
        CardSelectedBorder,
        WellBackground,
        WellBorder,
        SegmentActiveBackground,
        SegmentActiveInk,
        SegmentActiveBorder,
        StepActiveBackground,
        StepActiveInk,
        StepActiveBorder,
        ButtonBackground,
        ButtonBorder,
        SearchBackground,
        SearchBorder,
        KbdBackground,
        KbdBorder,
        ChipBackground,
        ChipBorder,
        SummaryBackground,
        SummaryBorder,
        RailActiveBackground,
        RailActiveBorder,
        CounterBackground,
        CounterInk,
        TrackBackground,
        SparkBackground,
        SparkBorder,
        SwitchBackground,
        SwitchBorder,
        SwitchOnBackground,
        SwitchKnob,
        HonorBackground,
        HonorBorder,
        HonorTitle,
        CrestBackground,
        Count
    }

    // Metrics in device-independent pixels at 96 DPI (multiply by the DPI scale before use).
    internal enum ThemeMetric {
        WindowRadius,
        CardRadius,
        SegmentRadius,
        SegmentButtonRadius,
        ButtonRadius,
        SearchRadius,
        ChipRadius,
        RailItemRadius,
        HonorRadius,
        ScopeRadius,
        MeterBarHeight,
        MeterBarRadius,
        SwitchTravel,
        WindowBorderWidth,
        CardBorderWidth,
        CardSelectedBorderWidth,
        SegmentActiveBorderWidth,
        SwitchBorderWidth,
        Count
    }

    internal sealed class ThemeTokenRow {
        internal readonly string Key;
        internal readonly ThemeTone Tone;
        internal readonly bool Elevated;
        internal readonly uint[] Colors;
        internal readonly float[] Metrics;

        internal ThemeTokenRow(string key, ThemeTone tone, bool elevated, uint[] colors, float[] metrics) {
            Key = key;
            Tone = tone;
            Elevated = elevated;
            Colors = colors;
            Metrics = metrics;
        }
    }

    // Base linear-gradient layer of a CSS gradient token (start/end stop + CSS angle in degrees).
    internal sealed class ThemeGradient {
        internal readonly int Row;
        internal readonly ThemeColor Slot;
        internal readonly Color Start;
        internal readonly Color End;
        internal readonly float AngleDegrees;

        internal ThemeGradient(int row, ThemeColor slot, uint start, uint end, float angleDegrees) {
            Row = row;
            Slot = slot;
            Start = Color.FromArgb(unchecked((int)start));
            End = Color.FromArgb(unchecked((int)end));
            AngleDegrees = angleDegrees;
        }
    }

    // One resolved theme x tone. Immutable and safe to share across threads.
    internal sealed class ThemeTokenSet {
        readonly ThemeTokenRow row;
        readonly Color[] colors;
        internal readonly int RowIndex;

        internal ThemeTokenSet(ThemeTokenRow row, int rowIndex) {
            this.row = row;
            RowIndex = rowIndex;
            colors = new Color[(int)ThemeColor.Count];
            for (int i = 0; i < colors.Length; i++) colors[i] = Color.FromArgb(unchecked((int)row.Colors[i]));
        }

        internal string Key { get { return row.Key; } }
        internal ThemeTone Tone { get { return row.Tone; } }
        internal bool IsNight { get { return row.Tone == ThemeTone.Night; } }
        // True when S1 draws card/window shadows (mica, leica, neumorphic, retro); nordic/nothing are flat.
        internal bool Elevated { get { return row.Elevated; } }
        internal ThemeTier Tier { get { return ThemeTokens6.TierOf(row.Key); } }

        internal Color this[ThemeColor slot] { get { return colors[(int)slot]; } }
        internal float this[ThemeMetric metric] { get { return row.Metrics[(int)metric]; } }
        internal Color Get(ThemeColor slot) { return colors[(int)slot]; }
        internal float Metric(ThemeMetric metric) { return row.Metrics[(int)metric]; }
        internal float Metric(ThemeMetric metric, float dpiScale) { return row.Metrics[(int)metric] * (dpiScale > 0f ? dpiScale : 1f); }

        internal Color Ink { get { return Get(ThemeColor.Ink); } }
        internal Color SubInk { get { return Get(ThemeColor.SubInk); } }
        internal Color Accent { get { return Get(ThemeColor.Accent); } }
        internal Color Card { get { return Get(ThemeColor.CardBackground); } }
        internal Color Window { get { return Get(ThemeColor.WindowBackground); } }

        // Opaque window colour (translucent tokens are composited over the tone's base).
        internal Color OpaqueWindow {
            get {
                Color baseColor = IsNight ? Color.FromArgb(255, 16, 18, 22) : Color.FromArgb(255, 255, 255, 255);
                return ThemeTokens6.Composite(Window, baseColor);
            }
        }

        // What text actually sits on: the card colour composited over the opaque window colour.
        internal Color OpaqueSurface { get { return ThemeTokens6.Composite(Card, OpaqueWindow); } }

        // Returns the CSS gradient behind a slot, or null when the S1 token is a flat colour.
        internal ThemeGradient GradientOf(ThemeColor slot) { return ThemeTokens6.FindGradient(RowIndex, slot); }
    }

    internal static class ThemeTokens6 {
        internal const string Nordic = "nordic";
        internal const string Mica = "mica";
        internal const string Leica = "leica";
        internal const string Neumorphic = "neumorphic";
        internal const string Nothing = "nothing";
        internal const string Retro = "retro";
        internal const string DefaultKey = Nordic;

        // Frozen order: the three free themes first, then the three donor themes.
        internal static readonly string[] Keys = { Nordic, Mica, Leica, Neumorphic, Nothing, Retro };
        internal static readonly string[] FreeKeys = { Nordic, Mica, Leica };
        internal static readonly string[] DonorKeys = { Neumorphic, Nothing, Retro };

        // Legacy v2.2 ThemePalette keys -> v2.3 six-theme keys. Legacy users always land on a FREE theme
        // (never silently upgraded into a donor theme) with the closest material/accent family:
        //   ocean    (blue accent, white cards)        -> nordic (clean minimal, blue/graphite ink)
        //   native   (Windows 11 native surfaces)      -> mica   (Win11 Mica translucent glass)
        //   amber    (warm amber accent)               -> leica  (black titanium + brass accent)
        //   mist     (teal / cyan fog)                 -> mica   (glacier blue-green light field)
        //   graphite (monochrome ink accent)           -> nordic (monochrome graphite #18202C accent)
        // Anything else (null, empty, unknown) -> nordic. Current six keys pass through unchanged.
        internal static readonly string[] LegacyKeys = { "ocean", "native", "amber", "mist", "graphite" };
        internal static readonly string[] LegacyTargets = { Nordic, Mica, Leica, Mica, Nordic };

        // Canonical S1-Style-Preview-v2 values. P1-Taskbar-Widget-Studio-v3 carried a drifted copy of the
        // retro/neumorphic palette (e.g. retro --t-bg #e3e6e4 vs S1 --win-bg #E3E7E6); S1-v2 wins everywhere.
        // Row index = themeIndex * 2 + (Night ? 1 : 0). Gradient tokens store the average of their base
        // linear-gradient stops as the flat fallback; the gradient itself is in Gradients.
        static readonly ThemeTokenRow[] Rows = {
            // nordic / Day (S1-Style-Preview-v2 [data-style="nordic"][data-theme="light"])
            new ThemeTokenRow("nordic", ThemeTone.Day, false, new uint[] {
                0xFFFAFBFD, 0xFFF2F4F7, 0xFFFAFBFD, 0xFFFAFBFD, 0xFF141A23, 0xFF526071, 0xFFE1E6EE, 0xFF18202C,
                0xFF12805C, 0xFF0E7A56, 0xFF0E6649, 0xFFE6F3ED, 0xFF1B6EC2, 0xFF135091, 0xFFC25114, 0xFF993C0B,
                0xFFD8DFE9, 0xFFE1E6EE, 0xFFE1E6EE, 0xFFFFFFFF, 0xFFE1E6EE, 0xFFFFFFFF, 0xFF18202C, 0xFFF1F4F8,
                0xFFE1E6EE, 0xFFFFFFFF, 0xFF141A23, 0xFFD3DBE6, 0xFF18202C, 0xFFFFFFFF, 0xFF18202C, 0xFFFFFFFF,
                0xFFD6DEE8, 0xFFFFFFFF, 0xFFDCE2EB, 0xFFF2F4F7, 0xFFDCE2EB, 0xFFFFFFFF, 0xFFDCE2EB, 0xFFF2F4F7,
                0xFFE1E6EE, 0xFFE6EBF2, 0x00000000, 0xFFDCE3EC, 0xFF141A23, 0xFFE7ECF2, 0xFFF6F8FB, 0xFFE6EBF2,
                0xFFD8DFE9, 0x00000000, 0xFF18202C, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFDCE2EB, 0xFF141A23, 0xFFF3EFE4 },
                new float[] { 12f, 8f, 6f, 4f, 6f, 6f, 6f, 6f, 8f, 5f, 3f, 2f, 18f, 1f, 1f, 1.5f, 1f, 0f }),
            // nordic / Night (S1-Style-Preview-v2 [data-style="nordic"][data-theme="dark"])
            new ThemeTokenRow("nordic", ThemeTone.Night, false, new uint[] {
                0xFF161A20, 0xFF121519, 0xFF161A20, 0xFF161A20, 0xFFF1F5F9, 0xFF96A4B6, 0xFF2A313C, 0xFFEDF2F7,
                0xFF38C996, 0xFF38C996, 0xFF57DBAC, 0xFF172E28, 0xFF6CB4FF, 0xFF8CC6FF, 0xFFED8645, 0xFFFFA56B,
                0xFF2A313C, 0xFF242A34, 0xFF242A34, 0xFF1C2128, 0xFF2A313C, 0xFF1F252E, 0xFFE2E8F0, 0xFF12161C,
                0xFF2A313C, 0xFF242B35, 0xFFF8FAFC, 0xFF394352, 0xFFEDF2F7, 0xFF121519, 0xFFEDF2F7, 0xFF1C2128,
                0xFF303846, 0xFF121519, 0xFF2A313C, 0xFF1E242D, 0xFF303846, 0xFF1C2128, 0xFF303846, 0xFF12161C,
                0xFF2A313C, 0xFF212731, 0x00000000, 0xFF2C3442, 0xFFF1F5F9, 0xFF2B333F, 0xFF13171D, 0xFF262C36,
                0xFF313946, 0x00000000, 0xFFEDF2F7, 0xFF121519, 0xFF1C2128, 0xFF2A313C, 0xFFF1F5F9, 0xFF29261E },
                new float[] { 12f, 8f, 6f, 4f, 6f, 6f, 6f, 6f, 8f, 5f, 3f, 2f, 18f, 1f, 1f, 1.5f, 1f, 0f }),
            // mica / Day (S1-Style-Preview-v2 [data-style="mica"][data-theme="light"])
            new ThemeTokenRow("mica", ThemeTone.Day, true, new uint[] {
                0xFFDAE8F2, 0x9EF2F7FD, 0x8FF6FAFF, 0x00000000, 0xFF121D2D, 0xFF2B3B52, 0x1A12243E, 0xFF0B65BA,
                0xFF0E8F64, 0xFF0E805A, 0xFF095C40, 0x240E8F64, 0xFF156BC2, 0xFF0E4A88, 0xFFC55218, 0xFF91380B,
                0x00000000, 0xB8FFFFFF, 0xADFFFFFF, 0xBCF8FCFF, 0x00000000, 0xD4F6FBFF, 0x00000000, 0x70FFFFFF,
                0x00000000, 0xEBFFFFFF, 0xFF121D2D, 0x00000000, 0xF2FFFFFF, 0xFF0B65BA, 0x00000000, 0xADFFFFFF,
                0x00000000, 0xA8FFFFFF, 0x00000000, 0xC7FFFFFF, 0x00000000, 0xADFFFFFF, 0x00000000, 0x9EFFFFFF,
                0x00000000, 0xDBFFFFFF, 0x00000000, 0x210B65BA, 0xFF0A549B, 0x1A12243E, 0x85FFFFFF, 0x00000000,
                0x2912243E, 0x00000000, 0xFF0E8F64, 0xFFFFFFFF, 0xB8FFFFFF, 0x00000000, 0xFF6F4B14, 0x2ED4A24C },
                new float[] { 16f, 14f, 9f, 7f, 8f, 8f, 8f, 8f, 11f, 8f, 6f, 6f, 18f, 0f, 0f, 0f, 0f, 0f }),
            // mica / Night (S1-Style-Preview-v2 [data-style="mica"][data-theme="dark"])
            new ThemeTokenRow("mica", ThemeTone.Night, true, new uint[] {
                0xFF0F1822, 0x9E121924, 0x8F121924, 0x00000000, 0xFFF2F7FC, 0xFFADC0D4, 0x17FFFFFF, 0xFF7CC2FF,
                0xFF3DD8A6, 0xFF3DD8A6, 0xFF6BE8C0, 0x2E3DD8A6, 0xFF70B8FF, 0xFF9DD0FF, 0xFFF28E4F, 0xFFFFB382,
                0x00000000, 0x17FFFFFF, 0x14FFFFFF, 0xA41E2837, 0x00000000, 0xB8212E41, 0x00000000, 0x0FFFFFFF,
                0x00000000, 0x24FFFFFF, 0xFFF8FAFC, 0x00000000, 0x337CC2FF, 0xFFB7DCFF, 0x00000000, 0x14FFFFFF,
                0x00000000, 0x730A0F16, 0x00000000, 0x1AFFFFFF, 0x00000000, 0x17FFFFFF, 0x00000000, 0x14FFFFFF,
                0x00000000, 0x1FFFFFFF, 0x00000000, 0x2E7CC2FF, 0xFFA8D4FF, 0x1AFFFFFF, 0x700C121C, 0x00000000,
                0x24FFFFFF, 0x00000000, 0xFF1B8562, 0xFFF4F8FC, 0x14FFFFFF, 0x00000000, 0xFFEED091, 0x2ED4A24C },
                new float[] { 16f, 14f, 9f, 7f, 8f, 8f, 8f, 8f, 11f, 8f, 6f, 6f, 18f, 0f, 0f, 0f, 0f, 0f }),
            // leica / Day (S1-Style-Preview-v2 [data-style="leica"][data-theme="light"])
            new ThemeTokenRow("leica", ThemeTone.Day, true, new uint[] {
                0xFFECEFF4, 0xFFE2E6EC, 0xFFEAECEF, 0xFFECEFF4, 0xFF171B22, 0xFF47505E, 0xFFCFD6E0, 0xFF8E6420,
                0xFF13825C, 0xFF0F7A55, 0xFF0F6748, 0xFFE0EFE9, 0xFF1C64AE, 0xFF144A82, 0xFFB84C14, 0xFF923B0E,
                0xFFC2CAD6, 0xFFC9D1DC, 0xFFC9D1DC, 0xFFF6F8FB, 0xFFC4CCD9, 0xFFFAF8F6, 0xFF8E6420, 0xFFE3E7EE,
                0xFFC6CEDB, 0xFFF6F7FA, 0xFF171B22, 0xFFB7C1CF, 0xFF232832, 0xFFF8DFAA, 0xFF1B1F27, 0xFFF6F7FA,
                0xFFC2CAD6, 0xFFF6F8FB, 0xFFC2CAD6, 0xFFE5E9F0, 0xFFC2CAD6, 0xFFF6F7FA, 0xFFC2CAD6, 0xFFF7F8FA,
                0xFFC6CEDB, 0xFFF6F8FA, 0xFFC4CCD8, 0xFF1D222B, 0xFFF7DDA4, 0xFFD5DCE6, 0xFFF5F7FA, 0xFFCBD3DF,
                0xFFD5DCE6, 0x00000000, 0xFF1D222B, 0xFFD8B472, 0xFF1D2028, 0xFF8E6420, 0xFFF3D79B, 0x29C99E52 },
                new float[] { 8f, 8f, 5f, 3f, 5f, 5f, 5f, 5f, 6f, 5f, 5f, 2f, 16f, 1f, 1f, 1.5f, 1f, 0f }),
            // leica / Night (S1-Style-Preview-v2 [data-style="leica"][data-theme="dark"])
            new ThemeTokenRow("leica", ThemeTone.Night, true, new uint[] {
                0xFF14171C, 0xFF101216, 0xFF13161B, 0xFF14171C, 0xFFF2F4F7, 0xFFA2ABB8, 0xFF2A303A, 0xFFD4AC62,
                0xFF3AD19E, 0xFF3AD19E, 0xFF64DFB6, 0xFF172B26, 0xFF6BB4FA, 0xFF92C9FF, 0xFFE88342, 0xFFFFA870,
                0xFF2F3540, 0xFF252A33, 0xFF252A33, 0xFF1E2128, 0xFF313743, 0xFF20232A, 0xFFC99E52, 0xFF12151A,
                0xFF2A303A, 0xFF282D37, 0xFFF5F7FA, 0xFF454D5C, 0xFF2E261B, 0xFFF6DBA0, 0xFFB88B3E, 0xFF21262E,
                0xFF343B47, 0xFF0F1216, 0xFF2C323D, 0xFF1E222A, 0xFF343B47, 0xFF21262E, 0xFF343B47, 0xFF1B1F26,
                0xFF2F3540, 0xFF212121, 0xFF6E5830, 0xFF352D20, 0xFFF6DBA0, 0xFF111318, 0xFF111419, 0xFF2B313B,
                0xFF111419, 0x00000000, 0xFF4A3714, 0xFFE8C682, 0xFF1D1E1E, 0xFF9B7432, 0xFFF3D79B, 0x29C99E52 },
                new float[] { 8f, 8f, 5f, 3f, 5f, 5f, 5f, 5f, 6f, 5f, 5f, 2f, 16f, 1f, 1f, 1.5f, 1f, 0f }),
            // neumorphic / Day (S1-Style-Preview-v2 [data-style="neumorphic"][data-theme="light"])
            new ThemeTokenRow("neumorphic", ThemeTone.Day, true, new uint[] {
                0xFFE8EEF5, 0xFFE4EBF3, 0xFFE8EEF5, 0xFFE8EEF5, 0xFF1A2332, 0xFF46556B, 0x171E304A, 0xFF0C5EAB,
                0xFF139B6D, 0xFF0E805A, 0xFF0C6B4B, 0xFFDAEBE5, 0xFF1D72C8, 0xFF135091, 0xFFC95B1C, 0xFF9B3E0D,
                0x00000000, 0x0F1E304A, 0x0F1E304A, 0xFFEAF0F6, 0x00000000, 0xFFECF2F8, 0x00000000, 0xFFE1E8F1,
                0x00000000, 0xFFEEF3FA, 0xFF142030, 0x00000000, 0xFFE4EEFA, 0xFF0C5EAB, 0x00000000, 0xFFEAF0F6,
                0x00000000, 0xFFE0E7F0, 0x00000000, 0xFFECF1F7, 0x00000000, 0xFFEAF0F6, 0x00000000, 0xFFE1E8F1,
                0x00000000, 0xFFECF2F8, 0x00000000, 0xFFD9E4F1, 0xFF0F5B9E, 0xFFDCE4EE, 0xFFE0E7F0, 0x00000000,
                0xFFDCE4EE, 0x00000000, 0xFF139B6D, 0xFFF2F6FA, 0xFFEAEFF6, 0x00000000, 0xFF7A5316, 0xFFEAE1CE },
                new float[] { 16f, 14f, 10f, 7f, 9f, 9f, 9f, 10f, 12f, 9f, 9f, 6f, 18f, 0f, 0f, 0f, 0f, 0f }),
            // neumorphic / Night (S1-Style-Preview-v2 [data-style="neumorphic"][data-theme="dark"])
            new ThemeTokenRow("neumorphic", ThemeTone.Night, true, new uint[] {
                0xFF1D222B, 0xFF1B2028, 0xFF1D222B, 0xFF1D222B, 0xFFF1F5FA, 0xFF9AA7B8, 0x0FFFFFFF, 0xFF6EB5FF,
                0xFF3DD6A2, 0xFF3DD6A2, 0xFF57E2B2, 0xFF1B332E, 0xFF6CB4FF, 0xFF8CC6FF, 0xFFF08B4B, 0xFFFFA56B,
                0x00000000, 0x0BFFFFFF, 0x0BFFFFFF, 0xFF1E232C, 0x00000000, 0xFF1F2630, 0x00000000, 0xFF171B22,
                0x00000000, 0xFF222834, 0xFFF5F8FC, 0x00000000, 0xFF222C3A, 0xFF88C6FF, 0x00000000, 0xFF1E242E,
                0x00000000, 0xFF161A21, 0x00000000, 0xFF232934, 0x00000000, 0xFF1E242E, 0x00000000, 0xFF171B22,
                0x00000000, 0xFF202630, 0x00000000, 0xFF1F344C, 0xFF8CC6FF, 0xFF151920, 0xFF161A21, 0x00000000,
                0xFF161A21, 0x00000000, 0xFF1B8562, 0xFFE8EEF6, 0xFF1E242E, 0x00000000, 0xFFE9C67F, 0xFF2E2920 },
                new float[] { 16f, 14f, 10f, 7f, 9f, 9f, 9f, 10f, 12f, 9f, 9f, 6f, 18f, 0f, 0f, 0f, 0f, 0f }),
            // nothing / Day (S1-Style-Preview-v2 [data-style="nothing"][data-theme="light"])
            new ThemeTokenRow("nothing", ThemeTone.Day, false, new uint[] {
                0xFFF3F4F6, 0xFFE9ECEF, 0xFFF3F4F6, 0xFFF3F4F6, 0xFF111317, 0xFF47505C, 0xFFCFD5DD, 0xFFD6361D,
                0xFF0E8358, 0xFF0E8358, 0xFF0B6544, 0xFFE0F1EA, 0xFF1562BA, 0xFF0F4A8E, 0xFFD6361D, 0xFFAA2612,
                0xFFC3CAD3, 0xFFCFD5DD, 0xFFCFD5DD, 0xFFFFFFFF, 0xFFC6CDD6, 0xFFFFFFFF, 0xFF111317, 0xFFE6E9EE,
                0xFFCBD1D9, 0xFF111317, 0xFFFFFFFF, 0xFF111317, 0xFF111317, 0xFFFFFFFF, 0xFF111317, 0xFFFFFFFF,
                0xFFC2C9D2, 0xFFFFFFFF, 0xFFC2C9D2, 0xFFE9ECEF, 0xFFC2C9D2, 0xFFFFFFFF, 0xFFC2C9D2, 0xFFFFFFFF,
                0xFFC6CDD6, 0xFFDDE1E7, 0x00000000, 0xFF111317, 0xFFFFFFFF, 0xFFDFE3E9, 0xFFF8F9FA, 0xFFCFD5DD,
                0xFFCFD5DD, 0xFFB5BDC8, 0xFFD6361D, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFC2C9D2, 0xFF111317, 0xFFEAECEF },
                new float[] { 8f, 4f, 3f, 2f, 3f, 3f, 3f, 3f, 3f, 3f, 10f, 1f, 16f, 1f, 1f, 1.5f, 1f, 1f }),
            // nothing / Night (S1-Style-Preview-v2 [data-style="nothing"][data-theme="dark"])
            new ThemeTokenRow("nothing", ThemeTone.Night, false, new uint[] {
                0xFF0E1013, 0xFF0A0C0E, 0xFF0E1013, 0xFF0E1013, 0xFFF3F5F8, 0xFF9CA5B4, 0xFF252A33, 0xFFFF5538,
                0xFF2EE59D, 0xFF2EE59D, 0xFF57ECB2, 0xFF102B22, 0xFF63B3FF, 0xFF8CC7FF, 0xFFFF5538, 0xFFFF826C,
                0xFF2A303A, 0xFF222730, 0xFF222730, 0xFF15181D, 0xFF2A303A, 0xFF181C22, 0xFFF3F5F8, 0xFF0B0D10,
                0xFF262B34, 0xFFF3F5F8, 0xFF0B0D10, 0xFFF3F5F8, 0xFFF3F5F8, 0xFF0B0D10, 0xFFF3F5F8, 0xFF15181D,
                0xFF2D333E, 0xFF0A0C0E, 0xFF2A303A, 0xFF1B1F26, 0xFF303744, 0xFF15181D, 0xFF2D333E, 0xFF15181D,
                0xFF2A303A, 0xFF1D2128, 0x00000000, 0xFFF3F5F8, 0xFF0B0D10, 0xFF252A33, 0xFF0B0D10, 0xFF252A33,
                0xFF252A33, 0xFF363E4B, 0xFFFF5538, 0xFFF3F5F8, 0xFF15181D, 0xFF2A303A, 0xFFF3F5F8, 0xFF232730 },
                new float[] { 8f, 4f, 3f, 2f, 3f, 3f, 3f, 3f, 3f, 3f, 10f, 1f, 16f, 1f, 1f, 1.5f, 1f, 1f }),
            // retro / Day (S1-Style-Preview-v2 [data-style="retro"][data-theme="light"])
            new ThemeTokenRow("retro", ThemeTone.Day, true, new uint[] {
                0xFFE3E7E6, 0xFFD5DADA, 0xFFDCE1E0, 0xFFE3E7E6, 0xFF1A2220, 0xFF475451, 0xFFBDC5C4, 0xFF1F634C,
                0xFF1F6B51, 0xFF176148, 0xFF17523E, 0xFFD6E7E0, 0xFF235D8E, 0xFF1A486F, 0xFFB84228, 0xFF92311C,
                0xFFB0B9B8, 0xFFBCC4C3, 0xFFB7C0BF, 0xFFF4F6F5, 0xFFB4BCBB, 0xFFF7F9F8, 0xFF1F634C, 0xFFD2D8D7,
                0xFFB0B9B8, 0xFFF6F8F7, 0xFF1A2220, 0xFFAEB7B6, 0xFF236850, 0xFFFFFFFF, 0xFF164736, 0xFFF4F6F5,
                0xFFAEB7B6, 0xFFF4F6F5, 0xFFB0B9B8, 0xFFE3E7E6, 0xFFAEB7B6, 0xFFF4F6F5, 0xFFAEB7B6, 0xFFF4F6F5,
                0xFFB4BCBB, 0xFFF4F6F5, 0xFFA8B2B1, 0xFF236850, 0xFFFFFFFF, 0xFFD5DCDB, 0xFFE9EDEC, 0xFFBCC4C3,
                0xFFC8D0CF, 0xFF9FA9A8, 0xFF236850, 0xFFF6F8F7, 0xFFF4F6F5, 0xFFAEB7B6, 0xFF1A2220, 0xFFEAE4D3 },
                new float[] { 10f, 10f, 7f, 5f, 6f, 6f, 6f, 6f, 8f, 6f, 8f, 4f, 16f, 1f, 1f, 1.5f, 1f, 1f }),
            // retro / Night (S1-Style-Preview-v2 [data-style="retro"][data-theme="dark"])
            new ThemeTokenRow("retro", ThemeTone.Night, true, new uint[] {
                0xFF1C2024, 0xFF15181B, 0xFF191C20, 0xFF1C2024, 0xFFEDF0F2, 0xFF9CA6B0, 0xFF323840, 0xFF42C9A4,
                0xFF3CC29E, 0xFF3CC29E, 0xFF64DBBB, 0xFF1B302B, 0xFF6AAEEB, 0xFF92C6F5, 0xFFEE6A4B, 0xFFFF947B,
                0xFF353C45, 0xFF2D333B, 0xFF2A3038, 0xFF262B31, 0xFF3A424C, 0xFF2A3037, 0xFF3CC29E, 0xFF14171A,
                0xFF2E343C, 0xFF323942, 0xFFF2F5F7, 0xFF48525E, 0xFF207A62, 0xFFFFFFFF, 0xFF134F3F, 0xFF2B3138,
                0xFF404853, 0xFF14171A, 0xFF313740, 0xFF262B31, 0xFF3D4550, 0xFF2B3138, 0xFF404853, 0xFF262B31,
                0xFF3A424C, 0xFF2D333B, 0xFF434C57, 0xFF207A62, 0xFFFFFFFF, 0xFF16191D, 0xFF181B1F, 0xFF313740,
                0xFF16191D, 0xFF363D46, 0xFF207A62, 0xFFEDF2F6, 0xFF262B31, 0xFF3A424C, 0xFFEDF0F2, 0xFF322C20 },
                new float[] { 10f, 10f, 7f, 5f, 6f, 6f, 6f, 6f, 8f, 6f, 8f, 4f, 16f, 1f, 1f, 1.5f, 1f, 1f }),
        };

        static readonly ThemeGradient[] Gradients = {
            new ThemeGradient(2, ThemeColor.WindowBackground, 0xFFD5E4F3, 0xFFD4E6EB, 135f),
            new ThemeGradient(2, ThemeColor.CardBackground, 0xD6FFFFFF, 0xA3F2F8FF, 162f),
            new ThemeGradient(2, ThemeColor.CardSelectedBackground, 0xEBFFFFFF, 0xBDEEF7FF, 162f),
            new ThemeGradient(3, ThemeColor.WindowBackground, 0xFF0D141F, 0xFF0E1B22, 135f),
            new ThemeGradient(3, ThemeColor.CardBackground, 0xB8263144, 0x8F161E2A, 162f),
            new ThemeGradient(3, ThemeColor.CardSelectedBackground, 0xCC2A3A52, 0xA3182230, 162f),
            new ThemeGradient(4, ThemeColor.CardBackground, 0xFFFCFDFF, 0xFFEFF2F7, 180f),
            new ThemeGradient(4, ThemeColor.CardSelectedBackground, 0xFFFFFFFF, 0xFFF4F2EC, 180f),
            new ThemeGradient(4, ThemeColor.SegmentActiveBackground, 0xFFFFFFFF, 0xFFECEFF4, 180f),
            new ThemeGradient(4, ThemeColor.StepActiveBackground, 0xFF2B313C, 0xFF1B1F27, 180f),
            new ThemeGradient(4, ThemeColor.ButtonBackground, 0xFFFFFFFF, 0xFFECEFF4, 180f),
            new ThemeGradient(4, ThemeColor.ChipBackground, 0xFFFFFFFF, 0xFFECEFF4, 180f),
            new ThemeGradient(4, ThemeColor.RailActiveBackground, 0xFFFFFFFF, 0xFFEDF0F5, 180f),
            new ThemeGradient(4, ThemeColor.SwitchKnob, 0xFFF7E3B0, 0xFFB88635, 145f),
            new ThemeGradient(4, ThemeColor.HonorBackground, 0xFF252931, 0xFF15181E, 135f),
            new ThemeGradient(5, ThemeColor.CardBackground, 0xFF22262E, 0xFF191C22, 180f),
            new ThemeGradient(5, ThemeColor.CardSelectedBackground, 0xFF262930, 0xFF1B1D23, 180f),
            new ThemeGradient(5, ThemeColor.SegmentActiveBackground, 0xFF2E333E, 0xFF232730, 180f),
            new ThemeGradient(5, ThemeColor.StepActiveBackground, 0xFF352D20, 0xFF262016, 180f),
            new ThemeGradient(5, ThemeColor.ButtonBackground, 0xFF262B34, 0xFF1C2027, 180f),
            new ThemeGradient(5, ThemeColor.ChipBackground, 0xFF262B34, 0xFF1C2027, 180f),
            new ThemeGradient(5, ThemeColor.RailActiveBackground, 0xFF272622, 0xFF1B1C20, 180f),
            new ThemeGradient(5, ThemeColor.SwitchKnob, 0xFFFCE7B5, 0xFFD4A44E, 145f),
            new ThemeGradient(5, ThemeColor.HonorBackground, 0xFF242320, 0xFF16181D, 135f),
            new ThemeGradient(6, ThemeColor.CardBackground, 0xFFF1F5FA, 0xFFE3EAF2, 145f),
            new ThemeGradient(6, ThemeColor.CardSelectedBackground, 0xFFF4F8FC, 0xFFE5ECF5, 145f),
            new ThemeGradient(6, ThemeColor.SegmentActiveBackground, 0xFFF5F9FD, 0xFFE6EDF6, 145f),
            new ThemeGradient(6, ThemeColor.StepActiveBackground, 0xFFEBF3FC, 0xFFDDE8F8, 145f),
            new ThemeGradient(6, ThemeColor.ButtonBackground, 0xFFF2F6FB, 0xFFE3EAF2, 145f),
            new ThemeGradient(6, ThemeColor.ChipBackground, 0xFFF2F6FB, 0xFFE3EAF2, 145f),
            new ThemeGradient(6, ThemeColor.RailActiveBackground, 0xFFF3F7FC, 0xFFE4ECF5, 145f),
            new ThemeGradient(6, ThemeColor.SwitchKnob, 0xFFFFFFFF, 0xFFE6EDF5, 145f),
            new ThemeGradient(6, ThemeColor.HonorBackground, 0xFFF2F6FB, 0xFFE1E8F1, 145f),
            new ThemeGradient(7, ThemeColor.CardBackground, 0xFF222833, 0xFF191E26, 145f),
            new ThemeGradient(7, ThemeColor.CardSelectedBackground, 0xFF242B37, 0xFF1A2029, 145f),
            new ThemeGradient(7, ThemeColor.SegmentActiveBackground, 0xFF262D3A, 0xFF1E242E, 145f),
            new ThemeGradient(7, ThemeColor.StepActiveBackground, 0xFF273242, 0xFF1D2532, 145f),
            new ThemeGradient(7, ThemeColor.ButtonBackground, 0xFF232A35, 0xFF1A1F28, 145f),
            new ThemeGradient(7, ThemeColor.ChipBackground, 0xFF232A35, 0xFF1A1F28, 145f),
            new ThemeGradient(7, ThemeColor.RailActiveBackground, 0xFF242B37, 0xFF1C212A, 145f),
            new ThemeGradient(7, ThemeColor.SwitchKnob, 0xFFF4F8FC, 0xFFDCE5EF, 145f),
            new ThemeGradient(7, ThemeColor.HonorBackground, 0xFF242B36, 0xFF191E26, 145f),
        };

        static readonly ThemeTokenSet[] Sets = BuildSets();

        static ThemeTokenSet[] BuildSets() {
            var sets = new ThemeTokenSet[Rows.Length];
            for (int i = 0; i < Rows.Length; i++) {
                if (Rows[i].Colors.Length != (int)ThemeColor.Count) throw new InvalidOperationException("ThemeTokens6 colour row size mismatch: " + Rows[i].Key);
                if (Rows[i].Metrics.Length != (int)ThemeMetric.Count) throw new InvalidOperationException("ThemeTokens6 metric row size mismatch: " + Rows[i].Key);
                sets[i] = new ThemeTokenSet(Rows[i], i);
            }
            return sets;
        }

        internal static int Count { get { return Keys.Length; } }

        internal static bool IsKnown(string key) {
            return IndexOf(key) >= 0;
        }

        static int IndexOf(string key) {
            if (key == null) return -1;
            string k = key.Trim().ToLowerInvariant();
            for (int i = 0; i < Keys.Length; i++) if (Keys[i] == k) return i;
            return -1;
        }

        // Accepts current keys and legacy v2.2 keys; null/unknown -> nordic. Never throws.
        internal static string Normalize(string key) {
            int idx = IndexOf(key);
            if (idx >= 0) return Keys[idx];
            return MigrateLegacy(key);
        }

        internal static string MigrateLegacy(string legacyKey) {
            if (legacyKey == null) return DefaultKey;
            string k = legacyKey.Trim().ToLowerInvariant();
            int current = IndexOf(k);
            if (current >= 0) return Keys[current];
            for (int i = 0; i < LegacyKeys.Length; i++) if (LegacyKeys[i] == k) return LegacyTargets[i];
            return DefaultKey;
        }

        internal static bool IsLegacyKey(string key) {
            if (key == null) return false;
            string k = key.Trim().ToLowerInvariant();
            return Array.IndexOf(LegacyKeys, k) >= 0;
        }

        internal static ThemeTier TierOf(string key) {
            string k = Normalize(key);
            return Array.IndexOf(DonorKeys, k) >= 0 ? ThemeTier.Donor : ThemeTier.Free;
        }

        internal static bool IsDonorOnly(string key) { return TierOf(key) == ThemeTier.Donor; }

        // Entitlement gate: free themes are always available; donor themes need any active donor tier.
        internal static bool IsEntitled(string key, bool hasDonorEntitlement) {
            return TierOf(key) == ThemeTier.Free || hasDonorEntitlement;
        }

        // The theme actually rendered: the requested one when entitled, otherwise nordic.
        internal static string ResolveEntitled(string requestedKey, bool hasDonorEntitlement) {
            string k = Normalize(requestedKey);
            return IsEntitled(k, hasDonorEntitlement) ? k : DefaultKey;
        }

        internal static ThemeTokenSet Get(string key, ThemeTone tone) {
            int idx = IndexOf(Normalize(key));
            if (idx < 0) idx = 0;
            return Sets[idx * 2 + (tone == ThemeTone.Night ? 1 : 0)];
        }

        internal static ThemeTokenSet Get(string key, bool night) { return Get(key, night ? ThemeTone.Night : ThemeTone.Day); }

        internal static IList<ThemeTokenSet> All { get { return Array.AsReadOnly(Sets); } }

        internal static ThemeGradient FindGradient(int rowIndex, ThemeColor slot) {
            for (int i = 0; i < Gradients.Length; i++) {
                if (Gradients[i].Row == rowIndex && Gradients[i].Slot == slot) return Gradients[i];
            }
            return null;
        }

        internal static int GradientCount { get { return Gradients.Length; } }

        // Source-over composite of a (possibly translucent) colour onto an opaque background.
        internal static Color Composite(Color top, Color opaqueBackground) {
            int a = top.A;
            if (a >= 255) return top;
            int ia = 255 - a;
            return Color.FromArgb(255,
                (top.R * a + opaqueBackground.R * ia + 127) / 255,
                (top.G * a + opaqueBackground.G * ia + 127) / 255,
                (top.B * a + opaqueBackground.B * ia + 127) / 255);
        }

        // WCAG 2.x relative luminance (sRGB). Alpha is ignored; composite first for translucent colours.
        internal static double RelativeLuminance(Color c) {
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }

        static double Channel(int v) {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        // WCAG contrast ratio in [1, 21].
        internal static double ContrastRatio(Color a, Color b) {
            double la = RelativeLuminance(a);
            double lb = RelativeLuminance(b);
            double hi = Math.Max(la, lb);
            double lo = Math.Min(la, lb);
            return (hi + 0.05) / (lo + 0.05);
        }

        internal static bool MeetsAa(Color text, Color background) { return ContrastRatio(text, background) >= 4.5; }
        internal static bool MeetsAaLarge(Color text, Color background) { return ContrastRatio(text, background) >= 3.0; }

        // Picks whichever of the two candidates reads better on the background.
        internal static Color BestInk(Color background, Color darkInk, Color lightInk) {
            return ContrastRatio(darkInk, background) >= ContrastRatio(lightInk, background) ? darkInk : lightInk;
        }
    }
}
