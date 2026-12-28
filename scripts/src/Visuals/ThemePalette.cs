using System;
using System.Drawing;
using AtkBattery;
using MyFinder.SharedUi;

namespace AtkBatteryTray {
    // Shared panel/dialog colors. TrayGlyph keeps its theme-independent badge.
    internal sealed class ThemePalette {
        internal readonly Color Card,Border,Foreground,Muted,Track,Accent,Selected,SelectedForeground;
        internal readonly string StyleKey;
        internal readonly ThemeTokenSet Tokens;
        internal string ThemeKey { get { return Tokens.Key; } }
        internal float CardRadius { get { return Tokens.Metric(ThemeMetric.CardRadius); } }
        internal float ButtonRadius { get { return Tokens.Metric(ThemeMetric.ButtonRadius); } }
        internal float SegmentRadius { get { return Tokens.Metric(ThemeMetric.SegmentRadius); } }
        internal float SegmentButtonRadius { get { return Tokens.Metric(ThemeMetric.SegmentButtonRadius); } }
        internal float MeterBarRadius { get { return Tokens.Metric(ThemeMetric.MeterBarRadius); } }
        internal float RailItemRadius { get { return Tokens.Metric(ThemeMetric.RailItemRadius); } }
        internal float CardBorderWidth { get { return Tokens.Metric(ThemeMetric.CardBorderWidth); } }
        internal bool Elevated { get { return Tokens.Elevated; } }
        internal bool HasCardBorder { get { return CardBorderWidth > 0f && Tokens[ThemeColor.CardBorder].A > 0; } }
        readonly bool dark;
        internal static readonly string[] Keys = ThemeTokens6.Keys;
        static readonly string[] Names = { "Nordic", "Mica", "Leica", "Neumorphic", "Nothing", "Retro" };
        static readonly ThemePalette[] Palettes = Array.ConvertAll(
            new System.Collections.Generic.List<ThemeTokenSet>(ThemeTokens6.All).ToArray(),
            delegate(ThemeTokenSet set) { return new ThemePalette(set); });
        readonly Color window, rail, raised, segment, ok, warn;

        ThemePalette(ThemeTokenSet set) {
            Tokens = set;
            StyleKey = set.Key;
            dark = set.IsNight;
            // WinForms BackColor and GDI text need opaque surfaces, including translucent Mica.
            window = set.OpaqueWindow;
            Card = set.OpaqueSurface;
            rail = ThemeTokens6.Composite(set[ThemeColor.RailBackground], window);
            raised = ThemeTokens6.Composite(set[ThemeColor.WellBackground], Card);
            segment = ThemeTokens6.Composite(set[ThemeColor.SegmentActiveBackground], Card);
            // Border is also used by dividers. A card outline requires HasCardBorder.
            Color line = set[ThemeColor.CardBorder];
            Border = ThemeTokens6.Composite(line.A == 0 ? set[ThemeColor.Rule] : line, Card);
            Foreground = set.Ink;
            Muted = set.SubInk;
            Track = ThemeTokens6.Composite(set[ThemeColor.TrackBackground], Card);
            Accent = set.Accent;
            Selected = Accent;
            SelectedForeground = ThemeTokens6.BestInk(Selected, Color.Black, Color.White);
            ok = set[ThemeColor.OkGraphic];
            warn = set[ThemeColor.Warn];
        }
        ThemePalette(string style, bool night) {
            Tokens = ThemeTokens6.Get(style, night);
            dark = night;
            StyleKey="high-contrast";
            Card=SystemColors.Window;Border=SystemColors.WindowText;Foreground=SystemColors.WindowText;Muted=SystemColors.GrayText;
            Track=SystemColors.Control;Accent=SystemColors.Highlight;Selected=SystemColors.Highlight;SelectedForeground=SystemColors.HighlightText;
        }
        static Color Rgb(int rgb){return Color.FromArgb(unchecked((int)0xff000000)|rgb);}
        internal static string Normalize(string style) { return ThemeTokens6.MigrateLegacy(style); }
        internal static string Name(string style) {
            string key = Normalize(style);
            return Localization.T("appearance.palette." + key, Names[Array.IndexOf(Keys, key)]);
        }

        // For() is also used to preview locked swatches. Only the active style requires entitlement.
        internal static ThemePalette For(string style, bool dark) {
            if (VisualDesign.HighContrast) return new ThemePalette(style, dark);
            return Palettes[ThemeTokens6.Get(style, dark).RowIndex];
        }
        internal static string ActiveStyle() {
            string style = DeviceSettings.ReadFastVisual().ThemeStyle;
            if (!ThemeTokens6.IsDonorOnly(style)) return Normalize(style);
            return ThemeTokens6.ResolveEntitled(style, SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current) != null);
        }
        internal static ThemePalette Current(bool dark) { return For(ActiveStyle(), dark); }
        internal Color WindowBackground { get { return VisualDesign.HighContrast ? SystemColors.Window : window; } }
        internal Color RailBackground { get { return VisualDesign.HighContrast ? SystemColors.Control : rail; } }
        internal Color RaisedSurface { get { return VisualDesign.HighContrast ? SystemColors.Control : raised; } }
        internal Color Interaction(bool pressed){return VisualDesign.HighContrast?Selected:Color.FromArgb(pressed?(dark?30:19):(dark?18:10),Foreground);}
        internal Color IconFill {get{return VisualDesign.HighContrast?Track:Color.FromArgb(dark?9:5,Foreground);}}
        internal Color SyncFill {get{return VisualDesign.HighContrast?Card:Color.FromArgb(225,Card);}}
        internal Color Knob {get{return VisualDesign.HighContrast?SystemColors.Window:dark?Foreground:Color.White;}}
        internal static Color LevelColorFor(string style,int? percent,bool dark) {
            if(VisualDesign.HighContrast)return percent.HasValue?SystemColors.WindowText:SystemColors.GrayText;
            var palette = For(style, dark);
            if (!percent.HasValue) return palette.Muted;
            // There is no critical/red slot in S1. Retain the battery alert colour for <20%.
            if (percent.Value < 20) return dark ? TrayGlyph.LevelColor(percent, true) : Rgb(0xC92A22);
            return percent.Value < 50 ? palette.warn : palette.ok;
        }
        internal static Color LevelColor(int? percent,bool dark) {
            return LevelColorFor(ActiveStyle(),percent,dark);
        }
        internal static bool IsLow(BatteryView reading,int threshold){
            if(reading==null||!reading.Fresh||!reading.Percent.HasValue)return false;
            int effective=reading.Approximate&&!reading.ExternalChargeSpike&&threshold<34?34:threshold;
            return reading.Percent.Value<=effective;
        }
        internal static Color WarningOverlay(bool dark){return VisualDesign.HighContrast?Color.Transparent:Color.FromArgb(dark?26:16,LevelColor(0,dark));}
        internal static Color Blend(Color background,Color foreground,int alpha) {
            return Color.FromArgb((background.R*(255-alpha)+foreground.R*alpha+127)/255,(background.G*(255-alpha)+foreground.G*alpha+127)/255,(background.B*(255-alpha)+foreground.B*alpha+127)/255);
        }
        internal Color WarningBorder {get{return VisualDesign.HighContrast?Border:Blend(Border,LevelColor(0,dark),80);}}
        internal Color MutedMicrophoneFill {get{return VisualDesign.HighContrast?Track:Color.FromArgb(dark?35:20,LevelColor(0,dark));}}
        internal Color PanelBorder {get{return VisualDesign.HighContrast?Border:Color.FromArgb(dark?18:15,dark?Color.White:Foreground);}}
        internal Color PanelShadowNear {get{return VisualDesign.HighContrast?Color.Transparent:Color.FromArgb(dark?30:12,Color.Black);}}
        internal Color PanelShadowFar {get{return VisualDesign.HighContrast?Color.Transparent:Color.FromArgb(dark?12:5,Color.Black);}}
        internal Color SegmentFill {get{return VisualDesign.HighContrast?Selected:segment;}}
        internal Color SegmentBorder {get{return VisualDesign.HighContrast?Border:PanelBorder;}}
        internal Color SegmentHover {get{return VisualDesign.HighContrast?Selected:Color.FromArgb(dark?15:10,dark?Color.White:Color.Black);}}
        internal Color Charging {get{return VisualDesign.HighContrast?Foreground:LevelColor(100,dark);}}
        internal Color StatusFill(Color ink){return VisualDesign.HighContrast?Track:Blend(Card,ink,dark?35:20);}
        internal Color Tertiary {get{return VisualDesign.HighContrast?SystemColors.GrayText:Blend(Card,Muted,190);}}
    }
}
