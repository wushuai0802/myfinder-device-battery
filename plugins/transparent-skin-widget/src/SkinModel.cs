using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MyFinderSkinWidget {
    [DataContract]
    internal sealed class ApiBudsSnapshot {
        [DataMember(Name = "left")] public int? Left;
        [DataMember(Name = "right")] public int? Right;
        [DataMember(Name = "case")] public int? Case;
        [DataMember(Name = "leftCharging")] public bool LeftCharging;
        [DataMember(Name = "rightCharging")] public bool RightCharging;
        [DataMember(Name = "caseCharging")] public bool CaseCharging;
        [DataMember(Name = "leftInCase")] public bool LeftInCase;
        [DataMember(Name = "rightInCase")] public bool RightInCase;

        internal bool HasAnyReading {
            get { return Left.HasValue || Right.HasValue || Case.HasValue; }
        }
    }

    [DataContract]
    internal sealed class ApiDpiSnapshot {
        // Strictly read-only display value from LocalApiServer Contract A/B.
        [DataMember(Name = "current")] public int? Current;
    }

    [DataContract]
    internal sealed class ApiDeviceSnapshot {
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "kind")] public string Kind;
        [DataMember(Name = "transport")] public string Transport;
        [DataMember(Name = "capability")] public string Capability;
        [DataMember(Name = "percent")] public int? Percent;
        [DataMember(Name = "fresh")] public bool Fresh;
        [DataMember(Name = "charging")] public bool Charging;
        [DataMember(Name = "approximate")] public bool Approximate;
        [DataMember(Name = "low")] public bool Low;
        [DataMember(Name = "online")] public bool Online;
        [DataMember(Name = "connectionState")] public string ConnectionState;
        [DataMember(Name = "confirmedAtUtc")] public string ConfirmedAtUtc;
        [DataMember(Name = "buds")] public ApiBudsSnapshot Buds;
        [DataMember(Name = "dpi")] public ApiDpiSnapshot Dpi;
        // Changes with the user's card image; 0 means there is none, null means the main app is too old to say.
        [DataMember(Name = "imageRevision")] public int? ImageRevision;
    }

    [DataContract]
    internal sealed class ApiVisualPreferences {
        [DataMember(Name = "language")] public string Language = "zh-CN";
        [DataMember(Name = "style")] public string Style = "native";
        [DataMember(Name = "semanticColorMode")] public string SemanticColorMode = "neutral";
        [DataMember(Name = "enableMicroAnimations")] public bool EnableMicroAnimations = true;
        [DataMember(Name = "taskbarSurfaceMode")] public string TaskbarSurfaceMode = "auto";
        [DataMember(Name = "widgetSurfaceMode")] public string WidgetSurfaceMode = "auto";
        [DataMember(Name = "showDevicePhotos")] public bool ShowDevicePhotos;
        // Empty when the main app predates the theme contract; the plugin then resolves the theme itself.
        [DataMember(Name = "themeMode")] public string ThemeMode = "";
        [DataMember(Name = "resolvedTheme")] public string ResolvedTheme = "";
        [DataMember(Name = "themeStyle")] public string ThemeStyle = "";
        [DataMember(Name = "highContrast")] public bool HighContrast;
        [DataMember(Name = "reducedMotion")] public bool ReducedMotion;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Style = "native";
            SemanticColorMode = "neutral";
            EnableMicroAnimations = true;
            TaskbarSurfaceMode = "auto";
            WidgetSurfaceMode = "auto";
            ShowDevicePhotos = false;
            ThemeMode = "";
            ResolvedTheme = "";
            ThemeStyle = "";
            HighContrast = false;
            ReducedMotion = false;
        }

        [OnDeserialized]
        void OnDeserialized(StreamingContext context) {
            Normalize();
        }

        internal void Normalize() {
            Language = String.Equals((Language ?? "").Trim(), "en-US", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";
            Style = String.IsNullOrWhiteSpace(Style) ? "native" : Style.Trim().ToLowerInvariant();
            SemanticColorMode = SkinColorParser.NormalizeSemanticColorMode(SemanticColorMode);
            TaskbarSurfaceMode = String.IsNullOrWhiteSpace(TaskbarSurfaceMode) ? "auto" : TaskbarSurfaceMode.Trim().ToLowerInvariant();
            WidgetSurfaceMode = String.IsNullOrWhiteSpace(WidgetSurfaceMode) ? "auto" : WidgetSurfaceMode.Trim().ToLowerInvariant();
            ThemeMode = (ThemeMode ?? "").Trim().ToLowerInvariant();
            ThemeStyle = (ThemeStyle ?? "").Trim().ToLowerInvariant();
            ResolvedTheme = (ResolvedTheme ?? "").Trim().ToLowerInvariant();
            if (ResolvedTheme != "light" && ResolvedTheme != "dark") ResolvedTheme = "";
        }
    }

    [DataContract]
    internal sealed class ApiMicroEvent {
        [DataMember(Name = "schema")] public int Schema;
        [DataMember(Name = "type")] public string Type;
        [DataMember(Name = "deviceId")] public string DeviceId;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "kind")] public string Kind;
        [DataMember(Name = "percent")] public int? Percent;
        [DataMember(Name = "charging")] public bool Charging;
        [DataMember(Name = "timestampUtc")] public string TimestampUtc;
    }

    [DataContract]
    internal sealed class ApiSupporterSession {
        [DataMember(Name = "tier")] public string Tier = "free";
        [DataMember(Name = "tierRank")] public int TierRank;
        [DataMember(Name = "ticket")] public string Ticket = "";
        [DataMember(Name = "remainingSeconds")] public int RemainingSeconds;
        [DataMember(Name = "expiresAtUnix")] public long ExpiresAtUnix;
        [DataMember(Name = "expiresAtUtc")] public string ExpiresAtUtc = "";
        [DataMember(Name = "badgeText")] public string BadgeText = "";
        [DataMember(Name = "memberNo")] public string MemberNo = "";
        [DataMember(Name = "style")] public string Style = "";
        [DataMember(Name = "pid")] public int Pid;

        // Local monotonic anchor & host-verification state captured when the SSE snapshot arrived (never serialized).
        internal DateTime ReceivedAtUtc = DateTime.MinValue;
        internal long ReceivedAtStopwatch;
        internal int VerifiedServerPid;
        internal bool HostVerified;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Tier = "free";
            TierRank = 0;
            Ticket = "";
            RemainingSeconds = 0;
            ExpiresAtUnix = 0;
            ExpiresAtUtc = "";
            BadgeText = "";
            MemberNo = "";
            Style = "";
            Pid = 0;
            ReceivedAtUtc = DateTime.MinValue;
            ReceivedAtStopwatch = 0;
            VerifiedServerPid = 0;
            HostVerified = false;
        }
    }

    [DataContract]
    internal sealed class ApiSnapshot {
        [DataMember(Name = "contractVersion")] public int ContractVersion;
        [DataMember(Name = "capabilities")] public string[] Capabilities;
        [DataMember(Name = "safeTopInsetPx")] public int SafeTopInsetPx;
        internal bool CanToggleOutput {
            get {
                return AudioControlAuthorized == true && ContractVersion >= 6 && Capabilities != null &&
                    Array.IndexOf(Capabilities, "output_toggle") >= 0 && Audio != null && !Audio.SwitchPending &&
                    ((Audio.ActiveOutput != "speaker" && Audio.SpeakerAvailable) ||
                     (Audio.ActiveOutput != "headset" && Audio.HeadsetAvailable));
            }
        }
        [DataMember(Name = "schema")] public int Schema;
        [DataMember(Name = "generatedAtUtc")] public string GeneratedAtUtc;
        [DataMember(Name = "appVersion")] public string AppVersion;
        [DataMember(Name = "deviceCount")] public int DeviceCount;
        [DataMember(Name = "visualPreferences")] public ApiVisualPreferences VisualPreferences;
        [DataMember(Name = "supporterSession")] public ApiSupporterSession SupporterSession;
        [DataMember(Name = "devices")] public List<ApiDeviceSnapshot> Devices;
        [DataMember(Name = "audio")] public ApiAudioState Audio;
        [DataMember(Name = "snapshotSeq")] public long SnapshotSeq;
        [DataMember(Name = "audioControlAuthorized")] public bool? AudioControlAuthorized;
        [DataMember(Name = "audioAuthEpoch")] public long AudioAuthEpoch;

        // The connection this snapshot arrived on; stamped by LocalApiClient, never serialized.
        internal long SessionGeneration;
    }

    [DataContract]
    internal sealed class ApiAudioState {
        [DataMember(Name = "activeOutput")] public string ActiveOutput;
        [DataMember(Name = "speakerAvailable")] public bool SpeakerAvailable;
        [DataMember(Name = "headsetAvailable")] public bool HeadsetAvailable;
        [DataMember(Name = "switchPending")] public bool SwitchPending;
        [DataMember(Name = "available")] public bool Available;
        [DataMember(Name = "outputMuted")] public bool? OutputMuted;
        [DataMember(Name = "volumePercent")] public int? VolumePercent;
        [DataMember(Name = "micAvailable")] public bool MicAvailable;
        [DataMember(Name = "micMuted")] public bool? MicMuted;
        // Bumped by the host when a reading arrives after an accepted audio action.
        [DataMember(Name = "revision")] public long Revision;
    }

    // OpenUI-inspired semantic design tokens (declarative color & surface variables, zero scripts).
    [DataContract]
    internal sealed class SkinTokens {
        [DataMember(Name = "surface")] public string Surface;
        [DataMember(Name = "surfaceElevated")] public string SurfaceElevated;
        [DataMember(Name = "surfaceSubtle")] public string SurfaceSubtle;
        [DataMember(Name = "border")] public string Border;
        [DataMember(Name = "borderStrong")] public string BorderStrong;
        [DataMember(Name = "textPrimary")] public string TextPrimary;
        [DataMember(Name = "textSecondary")] public string TextSecondary;
        [DataMember(Name = "textMuted")] public string TextMuted;
        [DataMember(Name = "accent")] public string Accent;
        [DataMember(Name = "accentSoft")] public string AccentSoft;
        [DataMember(Name = "success")] public string Success;
        [DataMember(Name = "warning")] public string Warning;
        [DataMember(Name = "danger")] public string Danger;
        [DataMember(Name = "charging")] public string Charging;
        [DataMember(Name = "glassHighlight")] public string GlassHighlight;
        [DataMember(Name = "glassInnerRim")] public string GlassInnerRim;
        // Schema v1.3
        [DataMember(Name = "track")] public string Track;
        [DataMember(Name = "halo")] public string Halo;

        static string Pick(string over, string under) { return String.IsNullOrWhiteSpace(over) ? under : over; }

        // Field by field: the tone block wins, the shared tokens fill the gaps.
        internal static SkinTokens Overlay(SkinTokens over, SkinTokens under, bool dark) {
            over = over ?? new SkinTokens();
            under = under ?? new SkinTokens();
            return new SkinTokens {
                Surface = Pick(over.Surface, under.Surface),
                SurfaceElevated = Pick(over.SurfaceElevated, under.SurfaceElevated),
                SurfaceSubtle = Pick(over.SurfaceSubtle, under.SurfaceSubtle),
                Border = Pick(over.Border, under.Border),
                BorderStrong = Pick(over.BorderStrong, under.BorderStrong),
                TextPrimary = Pick(over.TextPrimary, under.TextPrimary),
                TextSecondary = Pick(over.TextSecondary, under.TextSecondary),
                TextMuted = Pick(over.TextMuted, under.TextMuted),
                Accent = Pick(over.Accent, under.Accent),
                AccentSoft = Pick(over.AccentSoft, under.AccentSoft),
                Success = Pick(over.Success, under.Success),
                Warning = Pick(over.Warning, under.Warning),
                Danger = Pick(over.Danger, under.Danger),
                Charging = Pick(over.Charging, under.Charging),
                GlassHighlight = Pick(over.GlassHighlight, under.GlassHighlight),
                GlassInnerRim = Pick(over.GlassInnerRim, under.GlassInnerRim),
                Track = Pick(Pick(over.Track, under.Track), dark ? "#FFFFFF1C" : "#0F172A1A"),
                Halo = Pick(Pick(over.Halo, under.Halo), dark ? "#020617C8" : "#FFFFFFD8")
            };
        }

        internal bool TryGetToken(string name, out string rawValue) {
            rawValue = null;
            if (String.IsNullOrWhiteSpace(name)) return false;
            string k = name.Trim().ToLowerInvariant();
            switch (k) {
                case "surface": rawValue = Surface; break;
                case "surfaceelevated": rawValue = SurfaceElevated; break;
                case "surfacesubtle": rawValue = SurfaceSubtle; break;
                case "border": rawValue = Border; break;
                case "borderstrong": rawValue = BorderStrong; break;
                case "textprimary": rawValue = TextPrimary; break;
                case "textsecondary": rawValue = TextSecondary; break;
                case "textmuted": rawValue = TextMuted; break;
                case "accent": rawValue = Accent; break;
                case "accentsoft": rawValue = AccentSoft; break;
                case "success": rawValue = Success; break;
                case "warning": rawValue = Warning; break;
                case "danger": rawValue = Danger; break;
                case "charging": rawValue = Charging; break;
                case "glasshighlight": rawValue = GlassHighlight; break;
                case "glassinnerrim": rawValue = GlassInnerRim; break;
                case "track": rawValue = Track; break;
                case "halo": rawValue = Halo; break;
                default: return false;
            }
            return !String.IsNullOrWhiteSpace(rawValue);
        }
    }

    [DataContract]
    internal sealed class SkinColorStop {
        [DataMember(Name = "at")] public int At;
        [DataMember(Name = "color")] public string Color;
    }

    // Schema v1.3: a multi-stop specular ring around the card. Offsets are 0-100.
    [DataContract]
    internal sealed class SkinBorderGradient {
        [DataMember(Name = "angle")] public float Angle;
        [DataMember(Name = "width")] public float Width;
        [DataMember(Name = "stops")] public List<SkinColorStop> Stops;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Angle = 34f;
            Width = 1.1f;
        }
    }

    // Schema v1.3: shade cast inside a recess.
    [DataContract]
    internal sealed class SkinInnerShadow {
        [DataMember(Name = "dx")] public float Dx;
        [DataMember(Name = "dy")] public float Dy;
        [DataMember(Name = "blur")] public float Blur;
        [DataMember(Name = "color")] public string Color;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Dy = 1.5f;
            Blur = 3f;
        }
    }

    [DataContract]
    internal sealed class SkinCanvas {
        [DataMember(Name = "width")] public int Width;
        [DataMember(Name = "height")] public int Height;
        [DataMember(Name = "padding")] public int Padding;
        [DataMember(Name = "cornerRadius")] public float CornerRadius;
        [DataMember(Name = "background")] public string Background;
        [DataMember(Name = "backgroundEnd")] public string BackgroundEnd;
        [DataMember(Name = "gradientAngle")] public float GradientAngle;
        [DataMember(Name = "innerHighlightColor")] public string InnerHighlightColor;
        [DataMember(Name = "innerRimColor")] public string InnerRimColor;
        [DataMember(Name = "borderColor")] public string BorderColor;
        [DataMember(Name = "borderWidth")] public float BorderWidth;
        [DataMember(Name = "borderGradient")] public SkinBorderGradient BorderGradient;
        [DataMember(Name = "shadowOpacity")] public int ShadowOpacity;
        [DataMember(Name = "texture")] public string Texture;
        [DataMember(Name = "textureOpacity")] public float TextureOpacity;
        [DataMember(Name = "effect")] public string Effect;
        [DataMember(Name = "prismBorder")] public bool PrismBorder;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Padding = 10;
            CornerRadius = 14f;
            Background = "transparent";
            BackgroundEnd = null;
            GradientAngle = 135f;
            InnerHighlightColor = null;
            InnerRimColor = null;
            BorderColor = "transparent";
            BorderWidth = 0f;
            ShadowOpacity = 0;
            Texture = "none";
            TextureOpacity = 0.16f;
            Effect = "none";
            PrismBorder = false;
        }
    }

    [DataContract]
    internal sealed class SkinLayout {
        [DataMember(Name = "mode")] public string Mode;
        [DataMember(Name = "itemWidth")] public int ItemWidth;
        [DataMember(Name = "itemHeight")] public int ItemHeight;
        [DataMember(Name = "gap")] public int Gap;
        [DataMember(Name = "columns")] public int Columns;
        [DataMember(Name = "maxDevices")] public int MaxDevices;
        [DataMember(Name = "headerHeight")] public int HeaderHeight;
        [DataMember(Name = "footerHeight")] public int FooterHeight;
        [DataMember(Name = "filterKinds")] public List<string> FilterKinds;
        [DataMember(Name = "emptyText")] public string EmptyText;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Mode = "horizontal";
            ItemWidth = 108;
            ItemHeight = 36;
            Gap = 10;
            Columns = 2;
            MaxDevices = 4;
            HeaderHeight = 0;
            FooterHeight = 0;
            EmptyText = "暂无在线外设";
        }
    }

    [DataContract]
    internal sealed class SkinElement {
        [DataMember(Name = "type")] public string Type;
        [DataMember(Name = "anchor")] public string Anchor;
        [DataMember(Name = "x")] public float X;
        [DataMember(Name = "y")] public float Y;
        [DataMember(Name = "width")] public float Width;
        [DataMember(Name = "height")] public float Height;
        [DataMember(Name = "cornerRadius")] public float CornerRadius;
        [DataMember(Name = "fill")] public string Fill;
        [DataMember(Name = "fillEnd")] public string FillEnd;
        [DataMember(Name = "gradientAngle")] public float GradientAngle;
        [DataMember(Name = "stroke")] public string Stroke;
        [DataMember(Name = "strokeWidth")] public float StrokeWidth;
        [DataMember(Name = "color")] public string Color;
        [DataMember(Name = "trackColor")] public string TrackColor;
        [DataMember(Name = "lowColor")] public string LowColor;
        [DataMember(Name = "chargingColor")] public string ChargingColor;
        [DataMember(Name = "colorStops")] public List<SkinColorStop> ColorStops;
        [DataMember(Name = "text")] public string Text;
        [DataMember(Name = "fontFamily")] public string FontFamily;
        [DataMember(Name = "fontSize")] public float FontSize;
        [DataMember(Name = "bold")] public bool Bold;
        [DataMember(Name = "align")] public string Align;
        [DataMember(Name = "haloColor")] public string HaloColor;
        [DataMember(Name = "haloWidth")] public float HaloWidth;
        [DataMember(Name = "direction")] public string Direction;
        [DataMember(Name = "segments")] public int Segments;
        [DataMember(Name = "segmentGap")] public float SegmentGap;
        [DataMember(Name = "startAngle")] public float StartAngle;
        [DataMember(Name = "sweepAngle")] public float SweepAngle;
        [DataMember(Name = "ticks")] public int Ticks;
        [DataMember(Name = "armLength")] public float ArmLength;
        [DataMember(Name = "cols")] public int Cols;
        [DataMember(Name = "rows")] public int Rows;
        [DataMember(Name = "dotSize")] public float DotSize;
        [DataMember(Name = "dotGap")] public float DotGap;
        [DataMember(Name = "icon")] public string Icon;
        [DataMember(Name = "src")] public string Src;
        [DataMember(Name = "visibleWhen")] public string VisibleWhen;
        [DataMember(Name = "opacity")] public float Opacity;
        // Schema v1.3
        [DataMember(Name = "innerShadow")] public SkinInnerShadow InnerShadow;
        [DataMember(Name = "lip")] public bool Lip;
        [DataMember(Name = "barStyle")] public string BarStyle;
        [DataMember(Name = "valueSource")] public string ValueSource;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Anchor = "topLeft";
            FontFamily = "Segoe UI";
            FontSize = 13f;
            Align = "left";
            Direction = "ltr";
            GradientAngle = 90f;
            Segments = 0;
            SegmentGap = 3f;
            StartAngle = -90f;
            SweepAngle = 360f;
            Ticks = 0;
            ArmLength = 12f;
            Cols = 6;
            Rows = 3;
            DotSize = 2.5f;
            DotGap = 4f;
            VisibleWhen = "any";
            Opacity = 1f;
            StrokeWidth = 1f;
            HaloWidth = 0f;
        }
    }

    [DataContract]
    internal sealed class SkinDocument {
        [DataMember(Name = "$schema")] public string SchemaRef;
        [DataMember(Name = "schema")] public int Schema;
        [DataMember(Name = "schemaVersion")] public string SchemaVersion;
        [DataMember(Name = "minTier")] public string MinTier;
        [DataMember(Name = "tier")] public string Tier;
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "category")] public string Category;
        [DataMember(Name = "tag")] public string Tag;
        [DataMember(Name = "author")] public string Author;
        [DataMember(Name = "description")] public string Description;
        [DataMember(Name = "tokens")] public SkinTokens Tokens;
        [DataMember(Name = "lightTokens")] public SkinTokens LightTokens;
        [DataMember(Name = "darkTokens")] public SkinTokens DarkTokens;
        [DataMember(Name = "canvas")] public SkinCanvas Canvas;
        [DataMember(Name = "layout")] public SkinLayout Layout;
        [DataMember(Name = "elements")] public List<SkinElement> Elements;
        [DataMember(Name = "deviceTemplate")] public List<SkinElement> DeviceTemplate;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Schema = 1;
            SchemaVersion = null;
            MinTier = null;
            Tier = "free";
            Category = "card";
            Tokens = null;
            Canvas = new SkinCanvas();
            Layout = new SkinLayout();
            Elements = new List<SkinElement>();
            DeviceTemplate = new List<SkinElement>();
        }

        // Set by the loader for schemaVersion 1.3 and later.
        internal bool IsV13;
        internal bool IsAdaptive { get { return IsV13 && (LightTokens != null || DarkTokens != null); } }

        // Skins older than v1.3 keep their own token block untouched.
        internal SkinTokens EffectiveTokens(bool dark) {
            return IsV13 ? SkinTokens.Overlay(dark ? DarkTokens : LightTokens, Tokens, dark || !IsAdaptive) : Tokens;
        }
    }

    internal sealed class LoadedSkin : IDisposable {
        static int nextSerial;
        // Identifies this load, so cached artwork of an edited skin file is never reused.
        internal readonly int Serial = System.Threading.Interlocked.Increment(ref nextSerial);
        internal SkinDocument Document;
        internal string SourcePath;
        internal string SkinDirectory;
        internal bool IsBuiltIn;
        internal readonly Dictionary<string, Bitmap> Images = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        internal readonly List<string> Warnings = new List<string>();

        public void Dispose() {
            foreach (var pair in Images) {
                if (pair.Value != null) pair.Value.Dispose();
            }
            Images.Clear();
        }
    }

    internal static class SkinColorParser {
        // Strict CSS hex format: #RRGGBB or #RRGGBBAA, plus named semantic tokens.
        internal static bool TryParseHex(string raw, out Color color) {
            color = Color.Transparent;
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (String.Equals(s, "transparent", StringComparison.OrdinalIgnoreCase)) {
                color = Color.Transparent;
                return true;
            }
            if (s[0] != '#') return false;
            string hex = s.Substring(1);
            if (hex.Length == 6) {
                int r, g, b;
                if (TryHexByte(hex, 0, out r) && TryHexByte(hex, 2, out g) && TryHexByte(hex, 4, out b)) {
                    color = Color.FromArgb(255, r, g, b);
                    return true;
                }
                return false;
            }
            if (hex.Length == 8) {
                // CSS #RRGGBBAA
                int r, g, b, a;
                if (TryHexByte(hex, 0, out r) && TryHexByte(hex, 2, out g) && TryHexByte(hex, 4, out b) && TryHexByte(hex, 6, out a)) {
                    color = Color.FromArgb(a, r, g, b);
                    return true;
                }
                return false;
            }
            return false;
        }

        internal static string NormalizeSemanticColorMode(string raw) {
            if (String.Equals(raw, "tricolor", StringComparison.OrdinalIgnoreCase)) return "tricolor";
            if (String.Equals(raw, "mono", StringComparison.OrdinalIgnoreCase)) return "mono";
            return "neutral";
        }

        internal static bool IsSemanticToken(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim().ToLowerInvariant();
            return s == "auto" || s == "level" || s == "charging" || s == "low";
        }

        internal static bool IsDesignTokenReference(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.Length < 2 || s.Length > 32 || s[0] != '$') return false;
            for (int i = 1; i < s.Length; i++) {
                char c = s[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')) return false;
            }
            return true;
        }

        internal static string ExpandDesignToken(string raw, SkinTokens tokens) {
            if (!IsDesignTokenReference(raw)) return raw;
            string key = raw.Trim().Substring(1);
            string resolved;
            if (tokens != null && tokens.TryGetToken(key, out resolved) && !IsDesignTokenReference(resolved)) {
                return resolved;
            }
            switch (key.ToLowerInvariant()) {
                case "surface": return "#12161FE4";
                case "surfaceelevated": return "#1C2332EC";
                case "surfacesubtle": return "#FFFFFF12";
                case "border": return "#FFFFFF24";
                case "borderstrong": return "#FFFFFF42";
                case "textprimary": return "#F8FAFCFF";
                case "textsecondary": return "#CBD5E1E6";
                case "textmuted": return "#94A3B8CC";
                case "accent": return "#38BDF8FF";
                case "accentsoft": return "#38BDF824";
                case "success": return "#22C55EFF";
                case "warning": return "#F59E0BFF";
                case "danger": return "#EF4444FF";
                case "charging": return "#34D399FF";
                case "glasshighlight": return "#FFFFFF34";
                case "glassinnerrim": return "#FFFFFF18";
                default: return null;
            }
        }

        internal static bool TryParseColorOrToken(string raw, SkinTokens tokens, out Color color) {
            color = Color.Transparent;
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string expanded = ExpandDesignToken(raw, tokens);
            if (String.IsNullOrWhiteSpace(expanded)) return false;
            return TryParseHex(expanded, out color);
        }

        internal static Color Resolve(string raw, ApiDeviceSnapshot dev, List<SkinColorStop> stops, Color fallback, SkinTokens tokens = null) {
            if (dev != null && stops != null && stops.Count > 0 && dev.Percent.HasValue) {
                int pct = Math.Max(0, Math.Min(100, dev.Percent.Value));
                Color? matched = null;
                int bestAt = Int32.MaxValue;
                for (int i = 0; i < stops.Count; i++) {
                    var st = stops[i];
                    Color c;
                    if (st != null && pct <= st.At && st.At < bestAt && TryParseColorOrToken(st.Color, tokens, out c)) {
                        bestAt = st.At;
                        matched = c;
                    }
                }
                if (matched.HasValue) return matched.Value;
            }

            if (String.IsNullOrWhiteSpace(raw)) return fallback;
            string expanded = ExpandDesignToken(raw, tokens);
            if (String.IsNullOrWhiteSpace(expanded)) return fallback;
            string s = expanded.Trim();
            if (IsSemanticToken(s)) {
                return ResolveSemantic(s.ToLowerInvariant(), dev, fallback);
            }
            Color parsed;
            return TryParseHex(s, out parsed) ? parsed : fallback;
        }

        static Color ResolveSemantic(string token, ApiDeviceSnapshot dev, Color fallback) {
            if (token == "charging") return Color.FromArgb(255, 56, 189, 248);
            if (token == "low") return Color.FromArgb(255, 239, 68, 68);
            if (dev == null) return fallback;
            if (token == "auto" && dev.Charging) return Color.FromArgb(255, 56, 189, 248);
            if (!dev.Online || !dev.Percent.HasValue) return Color.FromArgb(200, 148, 163, 184);
            int p = dev.Percent.Value;
            if (dev.Low || p <= 15) return Color.FromArgb(255, 239, 68, 68);
            if (p <= 35) return Color.FromArgb(255, 245, 158, 11);
            return Color.FromArgb(255, 34, 197, 94);
        }

        static bool TryHexByte(string hex, int offset, out int value) {
            return Int32.TryParse(hex.Substring(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }
    }

    internal static class SkinSecurity {
        internal const int MaxJsonBytes = 256 * 1024;
        internal const int MaxElements = 64;
        internal const int MaxDevices = 8;
        internal const int MaxExpandedPrimitives = 256;
        internal const int MaxExpandedSubPrimitives = 1024;
        internal const int MaxCanvasDimension = 2048;
        internal const int MaxHeaderHeight = 240;
        internal const int MaxFooterHeight = 120;
        internal const int MaxBarSegments = 32;
        internal const int MaxRingTicks = 60;
        internal const int MaxDotCols = 24;
        internal const int MaxDotRows = 16;
        internal const float MaxHaloWidth = 6f;
        internal const int MaxImageFileBytes = 2 * 1024 * 1024;
        internal const int MaxImageDimension = 2048;
        internal const long MaxImagePixels = 4000000L;
        internal const long MaxSkinDecodedBytes = 32L * 1024L * 1024L;

        static readonly string[] ReservedDeviceNames = {
            "CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9",
            "LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9"
        };

        const uint GENERIC_READ = 0x80000000;
        const uint FILE_SHARE_READ = 0x00000001;
        const uint FILE_SHARE_WRITE = 0x00000002;
        const uint FILE_SHARE_DELETE = 0x00000004;
        const uint OPEN_EXISTING = 3;
        const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
        // Exact Microsoft winnt.h IO_REPARSE_TAG_CLOUD* tags: 0x9000001A .. 0x9000F01A.
        const uint IoReparseTagCloudMask = 0xFFFF0FFFu;
        const uint IoReparseTagCloudExact = 0x9000001Au;
        static readonly IntPtr InvalidFindHandle = new IntPtr(-1);
        internal const int MaxColorStops = 32;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Win32FindDataW {
            public uint dwFileAttributes;
            public uint ftCreationTimeLow;
            public uint ftCreationTimeHigh;
            public uint ftLastAccessTimeLow;
            public uint ftLastAccessTimeHigh;
            public uint ftLastWriteTimeLow;
            public uint ftLastWriteTimeHigh;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BY_HANDLE_FILE_INFORMATION {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern SafeFileHandle CreateFile(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr FindFirstFileW(string lpFileName, out Win32FindDataW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool FindClose(IntPtr hFindFile);

        internal static bool IsCloudPlaceholderReparsePoint(string path) {
            string trimmed = (path ?? "").TrimEnd('\\', '/');
            if (trimmed.Length <= 2) return false;
            Win32FindDataW data;
            IntPtr handle = FindFirstFileW(trimmed, out data);
            if (handle == IntPtr.Zero || handle == InvalidFindHandle) return false;
            try {
                return (data.dwReserved0 & IoReparseTagCloudMask) == IoReparseTagCloudExact;
            } finally {
                FindClose(handle);
            }
        }

        internal static bool IsFinite(float value) {
            return !Single.IsNaN(value) && !Single.IsInfinity(value);
        }

        internal static bool IsSafeRelativeAssetPath(string relativePath) {
            if (String.IsNullOrWhiteSpace(relativePath)) return false;
            string p = relativePath.Trim();
            if (p.Length > 180) return false;
            if (p.StartsWith("\\", StringComparison.Ordinal) || p.StartsWith("/", StringComparison.Ordinal)) return false;
            if (p.IndexOf(':') >= 0) return false; // Blocks drive letters and NTFS ADS (file.png:stream)
            if (p.IndexOf('\0') >= 0) return false;
            string[] parts = p.Split(new[] { '/', '\\' });
            for (int i = 0; i < parts.Length; i++) {
                string seg = parts[i];
                if (String.IsNullOrEmpty(seg) || seg == "." || seg == "..") return false;
                if (seg.EndsWith(".", StringComparison.Ordinal) || seg.EndsWith(" ", StringComparison.Ordinal)) return false;
                string upper = seg.ToUpperInvariant();
                int dotIdx = upper.IndexOf('.');
                string baseName = dotIdx >= 0 ? upper.Substring(0, dotIdx) : upper;
                if (Array.IndexOf(ReservedDeviceNames, baseName) >= 0) return false;
            }
            return true;
        }

        internal static bool IsLeafReparsePoint(string path) {
            if (String.IsNullOrWhiteSpace(path)) return true;
            string full;
            try {
                full = Path.GetFullPath(path).TrimEnd('\\', '/');
            } catch (Exception) {
                return true;
            }
            try {
                FileAttributes attr = File.GetAttributes(full);
                return (attr & FileAttributes.ReparsePoint) != 0 && !IsCloudPlaceholderReparsePoint(full);
            } catch (FileNotFoundException) {
                return false;
            } catch (DirectoryNotFoundException) {
                return false;
            } catch (Exception) {
                return true;
            }
        }

        static bool HasReparseSegmentInsideRoot(string fullRoot, string relativePath) {
            string current = fullRoot;
            string[] parts = relativePath.Replace('/', '\\').Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++) {
                current = Path.Combine(current, parts[i]);
                if (IsLeafReparsePoint(current)) return true;
            }
            return false;
        }

        internal static bool TryReadBoundedRegularFile(string path, int maxBytes, out byte[] data, out string error) {
            data = null;
            error = null;
            if (String.IsNullOrWhiteSpace(path) || maxBytes <= 0) {
                error = "文件路径或大小上限无效";
                return false;
            }
            if (IsLeafReparsePoint(path)) {
                error = "拒绝符号链接/重解析点路径";
                return false;
            }
            bool isCloud = IsCloudPlaceholderReparsePoint(path);
            uint openFlags = isCloud ? 0u : FILE_FLAG_OPEN_REPARSE_POINT;
            using (var handle = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, openFlags, IntPtr.Zero)) {
                if (handle.IsInvalid) {
                    error = "文件不存在或无法打开";
                    return false;
                }
                BY_HANDLE_FILE_INFORMATION info;
                if (!GetFileInformationByHandle(handle, out info)) {
                    error = "无法读取文件属性";
                    return false;
                }
                if ((info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0 ||
                    (!isCloud && (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)) {
                    error = "拒绝目录或符号链接/重解析点文件";
                    return false;
                }
                using (var fs = new FileStream(handle, FileAccess.Read, 4096, false))
                using (var ms = new MemoryStream()) {
                    byte[] buffer = new byte[8192];
                    int total = 0;
                    while (true) {
                        int want = Math.Min(buffer.Length, (maxBytes + 1) - total);
                        int read = fs.Read(buffer, 0, want);
                        if (read <= 0) break;
                        total += read;
                        if (total > maxBytes) {
                            error = "文件大小超出限制";
                            return false;
                        }
                        ms.Write(buffer, 0, read);
                    }
                    if (total == 0) {
                        error = "文件为空";
                        return false;
                    }
                    data = ms.ToArray();
                    return true;
                }
            }
        }

        internal static bool TryLoadSafePng(string skinRootDir, string relativePath, ref long decodedBytesUsed, out Bitmap bitmap, out string error) {
            bitmap = null;
            error = null;
            if (String.IsNullOrWhiteSpace(skinRootDir)) {
                error = "皮肤目录路径为空";
                return false;
            }
            if (!IsSafeRelativeAssetPath(relativePath)) {
                error = "非法图片路径（仅允许皮肤目录内相对路径）: " + relativePath;
                return false;
            }
            string fullRoot;
            string combined;
            try {
                fullRoot = Path.GetFullPath(skinRootDir).TrimEnd('\\', '/');
                combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', '\\')));
            } catch (Exception) {
                error = "非法皮肤路径: " + relativePath;
                return false;
            }
            if (!combined.StartsWith(fullRoot + "\\", StringComparison.OrdinalIgnoreCase)) {
                error = "图片路径越界逃逸皮肤目录: " + relativePath;
                return false;
            }
            if (HasReparseSegmentInsideRoot(fullRoot, relativePath)) {
                error = "拒绝符号链接/重解析点路径: " + relativePath;
                return false;
            }

            string canonicalRoot = null;
            using (var dirHandle = CreateFile(fullRoot, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero)) {
                if (dirHandle.IsInvalid) { error = "无法打开皮肤目录句柄"; return false; }
                canonicalRoot = ResolveFinalPath(dirHandle);
            }

            byte[] bytes;
            bool isCloud = IsCloudPlaceholderReparsePoint(combined);
            uint openFlags = isCloud ? 0u : FILE_FLAG_OPEN_REPARSE_POINT;
            using (var handle = CreateFile(combined, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, openFlags, IntPtr.Zero)) {
                if (handle.IsInvalid) {
                    error = "找不到皮肤图片: " + relativePath;
                    return false;
                }
                BY_HANDLE_FILE_INFORMATION info;
                if (!GetFileInformationByHandle(handle, out info)) {
                    error = "无法读取图片属性: " + relativePath;
                    return false;
                }
                if ((info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0 ||
                    (!isCloud && (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)) {
                    error = "拒绝目录或符号链接/重解析点图片: " + relativePath;
                    return false;
                }
                string canonicalFile = ResolveFinalPath(handle);
                if (!String.IsNullOrEmpty(canonicalRoot) && !String.IsNullOrEmpty(canonicalFile) &&
                    !canonicalFile.StartsWith(canonicalRoot.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) {
                    error = "图片真实路径超出皮肤目录边界: " + relativePath;
                    return false;
                }
                using (var fs = new FileStream(handle, FileAccess.Read, 4096, false))
                using (var ms = new MemoryStream()) {
                    byte[] buffer = new byte[8192];
                    int total = 0;
                    while (true) {
                        int want = Math.Min(buffer.Length, (MaxImageFileBytes + 1) - total);
                        int read = fs.Read(buffer, 0, want);
                        if (read <= 0) break;
                        total += read;
                        if (total > MaxImageFileBytes) {
                            error = "图片大小超出限制 (<= 2 MiB): " + relativePath;
                            return false;
                        }
                        ms.Write(buffer, 0, read);
                    }
                    if (total <= 24) {
                        error = "图片大小超出限制 (<= 2 MiB): " + relativePath;
                        return false;
                    }
                    bytes = ms.ToArray();
                }
            }

            int w, h;
            if (!TryReadPngDimensions(bytes, out w, out h)) {
                error = "仅支持合法 PNG 图片格式: " + relativePath;
                return false;
            }
            if (w <= 0 || h <= 0 || w > MaxImageDimension || h > MaxImageDimension || (long)w * h > MaxImagePixels) {
                error = "PNG 尺寸超限 (" + w + "x" + h + "，上限 2048x2048 且总像素 <= 4M): " + relativePath;
                return false;
            }
            long decodedCost = (long)w * h * 4L;
            if (decodedBytesUsed + decodedCost > MaxSkinDecodedBytes) {
                error = "皮肤总图片解码内存超出 32 MB 预算: " + relativePath;
                return false;
            }

            try {
                using (var ms = new MemoryStream(bytes, false))
                using (var raw = new Bitmap(ms)) {
                    if (raw.Width != w || raw.Height != h) {
                        error = "PNG 解码尺寸与 IHDR 不一致: " + relativePath;
                        return false;
                    }
                    Bitmap clone = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppPArgb);
                    try {
                        using (var g = Graphics.FromImage(clone)) {
                            g.DrawImageUnscaled(raw, 0, 0);
                        }
                        decodedBytesUsed += decodedCost;
                        bitmap = clone;
                        clone = null;
                        return true;
                    } finally {
                        if (clone != null) clone.Dispose();
                    }
                }
            } catch (Exception ex) {
                error = "PNG 解码失败 (" + ex.GetType().Name + "): " + relativePath;
                return false;
            }
        }

        internal static bool TryReadPngDimensions(byte[] data, out int width, out int height) {
            width = 0;
            height = 0;
            if (data == null || data.Length < 24) return false;
            if (data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47 ||
                data[4] != 0x0D || data[5] != 0x0A || data[6] != 0x1A || data[7] != 0x0A) return false;
            if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R') return false;
            width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
            height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
            return width > 0 && height > 0;
        }

        static string ResolveFinalPath(SafeFileHandle handle) {
            int capacity = 512;
            for (int attempt = 0; attempt < 2; attempt++) {
                var sb = new StringBuilder(capacity);
                uint len = GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, 0);
                if (len == 0) return null;
                if (len < (uint)sb.Capacity) return sb.ToString();
                if (len >= 4096) return null;
                capacity = (int)len + 1;
            }
            return null;
        }

        internal static string TruncateSurrogateSafe(string value, int maxLen) {
            if (String.IsNullOrEmpty(value) || maxLen <= 0) return "";
            if (value.Length <= maxLen) return value;
            int cut = maxLen;
            if (cut > 0 && Char.IsHighSurrogate(value[cut - 1])) cut--;
            return cut <= 0 ? "" : value.Substring(0, cut);
        }

        internal static string SanitizeUntrustedText(string raw, int maxLen) {
            if (String.IsNullOrEmpty(raw) || maxLen <= 0) return "";
            var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
            for (int i = 0; i < raw.Length && sb.Length < maxLen; i++) {
                char c = raw[i];
                if (Char.IsControl(c)) continue;
                if ((c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') || c == '\u200E' || c == '\u200F') continue;
                if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < raw.Length && Char.IsLowSurrogate(raw[i + 1])) {
                        if (sb.Length + 2 > maxLen) break;
                        sb.Append(c);
                        sb.Append(raw[++i]);
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(c)) continue;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }
    }

    internal static class SkinLoader {
        static readonly string[] ValidLayoutModes = { "horizontal", "vertical", "grid", "absolute" };
        static readonly string[] ValidElementTypes = { "rect", "pill", "text", "bar", "ring", "icon", "image", "line", "brackets", "dots", "haze" };
        static readonly string[] ValidAnchors = { "topleft", "topright", "bottomleft", "bottomright" };
        static readonly string[] ValidVisibleWhen = { "any", "online", "offline", "charging", "notcharging", "low", "notfirst", "hasbuds", "nobuds", "hasdpi", "nodpi" };
        static readonly string[] ValidBarStyles = { "flat", "tube", "segments" };
        static readonly string[] ValidValueSources = { "percent", "budsleft", "budsright", "budscase" };
        static readonly string[] ValidCanvasTextures = { "none", "noise", "ceramic", "brushedmetal", "carbon", "acousticmesh", "splitflap" };
        static readonly string[] ValidCanvasEffects = { "none", "champagnegold", "prismsweep", "starpetals", "hudreticle", "acousticwave", "holoprism", "splitflaprail", "neobrutalframe" };

        internal static bool TryLoadFromFile(string path, out LoadedSkin skin, out string error) {
            skin = null;
            error = null;
            if (String.IsNullOrWhiteSpace(path)) {
                error = "皮肤文件不存在: " + path;
                return false;
            }
            byte[] raw;
            try {
                string readErr;
                if (!SkinSecurity.TryReadBoundedRegularFile(path, SkinSecurity.MaxJsonBytes, out raw, out readErr)) {
                    error = "无法读取皮肤文件: " + readErr;
                    return false;
                }
            } catch (Exception ex) {
                error = "无法读取皮肤文件: " + ex.Message;
                return false;
            }

            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            return TryLoadFromBytes(raw, path, dir, out skin, out error);
        }

        internal static bool TryLoadFromBytes(byte[] raw, string sourcePath, string skinDir, out LoadedSkin skin, out string error) {
            skin = null;
            error = null;
            if (raw == null || raw.Length == 0 || raw.Length > SkinSecurity.MaxJsonBytes) {
                error = "皮肤 JSON 大小不合法";
                return false;
            }
            int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
            SkinDocument doc;
            try {
                var ser = new DataContractJsonSerializer(typeof(SkinDocument));
                using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                    doc = ser.ReadObject(ms) as SkinDocument;
                }
            } catch (Exception ex) {
                error = "皮肤 JSON 解析失败: " + ex.Message;
                return false;
            }
            if (doc == null) { error = "皮肤 JSON 为空"; return false; }

            var warnings = new List<string>();
            if (!ValidateAndNormalize(doc, warnings, out error)) {
                return false;
            }

            var loaded = new LoadedSkin {
                Document = doc,
                SourcePath = sourcePath,
                SkinDirectory = skinDir
            };
            loaded.Warnings.AddRange(warnings);

            try {
                long decodedBudget = 0;
                var allElements = new List<SkinElement>();
                if (doc.Elements != null) allElements.AddRange(doc.Elements);
                if (doc.DeviceTemplate != null) allElements.AddRange(doc.DeviceTemplate);
                for (int i = 0; i < allElements.Count; i++) {
                    var el = allElements[i];
                    if (el == null || !String.Equals(el.Type, "image", StringComparison.OrdinalIgnoreCase)) continue;
                    if (String.IsNullOrWhiteSpace(el.Src) || String.IsNullOrWhiteSpace(skinDir)) continue;
                    if (loaded.Images.ContainsKey(el.Src)) continue;
                    Bitmap bmp;
                    string imgErr;
                    if (SkinSecurity.TryLoadSafePng(skinDir, el.Src, ref decodedBudget, out bmp, out imgErr)) {
                        loaded.Images[el.Src] = bmp;
                    } else {
                        loaded.Warnings.Add(imgErr);
                    }
                }
            } catch {
                loaded.Dispose();
                throw;
            }

            skin = loaded;
            return true;
        }

        internal static int EstimateElementSubPrimitives(SkinElement el) {
            if (el == null) return 0;
            string t = (el.Type ?? "").Trim().ToLowerInvariant();
            if (t == "bar" && el.Segments > 0) return Math.Min(SkinSecurity.MaxBarSegments, el.Segments) * (el.BarStyle == "segments" ? 2 : 1);
            if (t == "bar" && el.BarStyle == "tube") return 8;
            if (el.InnerShadow != null) return 6;
            if (t == "ring" && el.Ticks > 0) return 1 + Math.Min(SkinSecurity.MaxRingTicks, el.Ticks);
            if (t == "dots") return Math.Max(1, Math.Min(SkinSecurity.MaxDotCols, el.Cols)) * Math.Max(1, Math.Min(SkinSecurity.MaxDotRows, el.Rows));
            if (t == "brackets") return 8;
            return 1;
        }

        static bool ValidateAndNormalize(SkinDocument doc, List<string> warnings, out string error) {
            error = null;
            bool isV12 = false;
            if (!String.IsNullOrWhiteSpace(doc.SchemaVersion)) {
                string sv = SkinSecurity.SanitizeUntrustedText(doc.SchemaVersion, 16).Trim();
                if (sv != "1" && sv != "1.0" && sv != "1.1" && sv != "1.2" && sv != "1.3") {
                    if (sv.StartsWith("1.", StringComparison.Ordinal)) {
                        warnings.Add("schemaVersion 前向降级兼容: " + sv);
                        isV12 = true;
                        doc.IsV13 = true;
                    } else {
                        error = "不支持的皮肤 Schema 版本: " + sv;
                        return false;
                    }
                } else {
                    doc.IsV13 = sv == "1.3";
                    isV12 = sv == "1.2" || doc.IsV13;
                }
                doc.SchemaVersion = sv;
            }
            if (doc.Schema != 1 && !(doc.Schema == 0 && isV12)) {
                error = "不支持的皮肤 Schema 版本（仅支持 schema: 1 或 schemaVersion: 1.2 / 1.3）";
                return false;
            }
            if (doc.Schema == 0) doc.Schema = 1;
            string normMinTier = SkinEntitlementGate.NormalizeMinTier(doc.MinTier);
            string normLegacyTier = SkinEntitlementGate.NormalizeMinTier(doc.Tier);
            if (!String.IsNullOrWhiteSpace(doc.MinTier)) {
                doc.MinTier = normMinTier;
                doc.Tier = normMinTier;
            } else {
                doc.MinTier = normLegacyTier;
                doc.Tier = normLegacyTier;
            }

            string cleanId = SkinSecurity.SanitizeUntrustedText(doc.Id ?? "", 48);
            if (String.IsNullOrWhiteSpace(doc.Name)) {
                string fallbackName = cleanId.Length > 0 ? cleanId : "custom-skin";
                if (fallbackName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && fallbackName.Length > 5) {
                    fallbackName = fallbackName.Substring(0, fallbackName.Length - 5);
                }
                doc.Name = fallbackName;
            }
            doc.Name = SkinSecurity.SanitizeUntrustedText(doc.Name, 48);
            if (doc.Name.Length == 0) doc.Name = "custom-skin";
            doc.Id = cleanId.Length > 0 ? cleanId : doc.Name;
            doc.Category = SkinSecurity.SanitizeUntrustedText(String.IsNullOrWhiteSpace(doc.Category) ? "card" : doc.Category, 24).ToLowerInvariant();
            doc.Tag = SkinSecurity.SanitizeUntrustedText(doc.Tag ?? "", 32);
            doc.Author = SkinSecurity.SanitizeUntrustedText(doc.Author ?? "", 48);
            doc.Description = SkinSecurity.SanitizeUntrustedText(doc.Description ?? "", 160);
            if (doc.Canvas == null) doc.Canvas = new SkinCanvas();
            if (doc.Layout == null) doc.Layout = new SkinLayout();
            if (doc.Elements == null) doc.Elements = new List<SkinElement>();
            if (doc.DeviceTemplate == null) doc.DeviceTemplate = new List<SkinElement>();

            if (!doc.IsV13) DropV13Fields(doc);
            if (!ValidateTokens(doc.Tokens, "tokens", out error)) return false;
            if (!ValidateTokens(doc.LightTokens, "lightTokens", out error)) return false;
            if (!ValidateTokens(doc.DarkTokens, "darkTokens", out error)) return false;
            // Both tones know the same token names, so one of them is enough to check references.
            SkinTokens tokens = doc.EffectiveTokens(true);

            // Strict finite float check on canvas
            if (!SkinSecurity.IsFinite(doc.Canvas.CornerRadius) || !SkinSecurity.IsFinite(doc.Canvas.BorderWidth) || !SkinSecurity.IsFinite(doc.Canvas.GradientAngle) || !SkinSecurity.IsFinite(doc.Canvas.TextureOpacity)) {
                error = "canvas 包含非法的 NaN/Infinity 数值";
                return false;
            }
            doc.Canvas.Padding = Math.Max(0, Math.Min(64, doc.Canvas.Padding));
            doc.Canvas.CornerRadius = Math.Max(0f, Math.Min(128f, doc.Canvas.CornerRadius));
            doc.Canvas.BorderWidth = Math.Max(0f, Math.Min(8f, doc.Canvas.BorderWidth));
            doc.Canvas.ShadowOpacity = Math.Max(0, Math.Min(100, doc.Canvas.ShadowOpacity));
            doc.Canvas.TextureOpacity = Math.Max(0f, Math.Min(0.65f, doc.Canvas.TextureOpacity));

            string tex = (doc.Canvas.Texture ?? "none").Trim().ToLowerInvariant();
            if (Array.IndexOf(ValidCanvasTextures, tex) < 0) {
                warnings.Add("canvas.texture 未知，已前向降级为 none: " + doc.Canvas.Texture);
                tex = "none";
            }
            doc.Canvas.Texture = tex;

            string eff = (doc.Canvas.Effect ?? "none").Trim().ToLowerInvariant();
            if (Array.IndexOf(ValidCanvasEffects, eff) < 0) {
                warnings.Add("canvas.effect 未知，已前向降级为 none: " + doc.Canvas.Effect);
                eff = "none";
            }
            doc.Canvas.Effect = eff;

            Color tmp;
            if (!String.IsNullOrWhiteSpace(doc.Canvas.Background) && !SkinColorParser.TryParseColorOrToken(doc.Canvas.Background, tokens, out tmp)) {
                error = "canvas.background 颜色格式无效（请使用 #RRGGBB、#RRGGBBAA、transparent 或 $token）: " + doc.Canvas.Background;
                return false;
            }
            if (!String.IsNullOrWhiteSpace(doc.Canvas.BackgroundEnd) && !SkinColorParser.TryParseColorOrToken(doc.Canvas.BackgroundEnd, tokens, out tmp)) {
                error = "canvas.backgroundEnd 颜色格式无效: " + doc.Canvas.BackgroundEnd;
                return false;
            }
            if (!String.IsNullOrWhiteSpace(doc.Canvas.InnerHighlightColor) && !SkinColorParser.TryParseColorOrToken(doc.Canvas.InnerHighlightColor, tokens, out tmp)) {
                error = "canvas.innerHighlightColor 颜色格式无效: " + doc.Canvas.InnerHighlightColor;
                return false;
            }
            if (!String.IsNullOrWhiteSpace(doc.Canvas.InnerRimColor) && !SkinColorParser.TryParseColorOrToken(doc.Canvas.InnerRimColor, tokens, out tmp)) {
                error = "canvas.innerRimColor 颜色格式无效: " + doc.Canvas.InnerRimColor;
                return false;
            }
            if (!String.IsNullOrWhiteSpace(doc.Canvas.BorderColor) && !SkinColorParser.TryParseColorOrToken(doc.Canvas.BorderColor, tokens, out tmp)) {
                error = "canvas.borderColor 颜色格式无效: " + doc.Canvas.BorderColor;
                return false;
            }
            if (!ValidateBorderGradient(doc.Canvas.BorderGradient, tokens, out error)) return false;

            string mode = (doc.Layout.Mode ?? "horizontal").Trim().ToLowerInvariant();
            if (Array.IndexOf(ValidLayoutModes, mode) < 0) {
                error = "layout.mode 无效（可选 horizontal / vertical / grid / absolute）: " + doc.Layout.Mode;
                return false;
            }
            doc.Layout.Mode = mode;
            doc.Layout.ItemWidth = Math.Max(24, Math.Min(640, doc.Layout.ItemWidth > 0 ? doc.Layout.ItemWidth : 108));
            doc.Layout.ItemHeight = Math.Max(18, Math.Min(320, doc.Layout.ItemHeight > 0 ? doc.Layout.ItemHeight : 36));
            doc.Layout.Gap = Math.Max(0, Math.Min(48, doc.Layout.Gap));
            doc.Layout.Columns = Math.Max(1, Math.Min(4, doc.Layout.Columns > 0 ? doc.Layout.Columns : 2));
            doc.Layout.MaxDevices = Math.Max(1, Math.Min(SkinSecurity.MaxDevices, doc.Layout.MaxDevices > 0 ? doc.Layout.MaxDevices : 4));
            doc.Layout.HeaderHeight = Math.Max(0, Math.Min(SkinSecurity.MaxHeaderHeight, doc.Layout.HeaderHeight));
            doc.Layout.FooterHeight = Math.Max(0, Math.Min(SkinSecurity.MaxFooterHeight, doc.Layout.FooterHeight));
            if (String.IsNullOrWhiteSpace(doc.Layout.EmptyText)) doc.Layout.EmptyText = "暂无在线外设";
            doc.Layout.EmptyText = SkinSecurity.SanitizeUntrustedText(doc.Layout.EmptyText, 64);

            if (mode == "absolute") {
                if (doc.Canvas.Width < 32 || doc.Canvas.Width > SkinSecurity.MaxCanvasDimension ||
                    doc.Canvas.Height < 20 || doc.Canvas.Height > SkinSecurity.MaxCanvasDimension) {
                    if (isV12) {
                        doc.Canvas.Width = Math.Max(32, Math.Min(SkinSecurity.MaxCanvasDimension, doc.Canvas.Width > 0 ? doc.Canvas.Width : 240));
                        doc.Canvas.Height = Math.Max(20, Math.Min(SkinSecurity.MaxCanvasDimension, doc.Canvas.Height > 0 ? doc.Canvas.Height : 64));
                        warnings.Add("absolute 模式尺寸已自动钳位至合法范围");
                    } else {
                        error = "absolute 模式要求 canvas.width (32..2048) 与 canvas.height (20..2048)";
                        return false;
                    }
                }
            } else {
                doc.Canvas.Width = Math.Max(0, Math.Min(SkinSecurity.MaxCanvasDimension, doc.Canvas.Width));
                doc.Canvas.Height = Math.Max(0, Math.Min(SkinSecurity.MaxCanvasDimension, doc.Canvas.Height));
            }

            int totalTemplates = doc.Elements.Count + doc.DeviceTemplate.Count;
            if (totalTemplates == 0) {
                error = "皮肤至少需要定义一个 elements 或 deviceTemplate 元素";
                return false;
            }
            if (totalTemplates > SkinSecurity.MaxElements) {
                error = "皮肤元素总数超过上限 (" + SkinSecurity.MaxElements + ")";
                return false;
            }
            int worstPrimitives = doc.Elements.Count + doc.DeviceTemplate.Count * doc.Layout.MaxDevices;
            if (worstPrimitives > SkinSecurity.MaxExpandedPrimitives) {
                error = "皮肤展开后图元数量超过安全上限 (" + worstPrimitives + " > " + SkinSecurity.MaxExpandedPrimitives + ")";
                return false;
            }

            if (!ValidateElementList(doc.Elements, "elements", tokens, isV12, doc.IsV13, warnings, out error)) return false;
            if (!ValidateElementList(doc.DeviceTemplate, "deviceTemplate", tokens, isV12, doc.IsV13, warnings, out error)) return false;

            // Global sub-primitive DoS budget check (accounts for bar.segments, ring.ticks, dots cols*rows, brackets)
            int rootSubCost = 0;
            for (int i = 0; i < doc.Elements.Count; i++) rootSubCost += EstimateElementSubPrimitives(doc.Elements[i]);
            int tplSubCost = 0;
            for (int i = 0; i < doc.DeviceTemplate.Count; i++) tplSubCost += EstimateElementSubPrimitives(doc.DeviceTemplate[i]);
            int totalSubPrimitives = rootSubCost + tplSubCost * doc.Layout.MaxDevices;
            if (totalSubPrimitives > SkinSecurity.MaxExpandedSubPrimitives) {
                error = "皮肤展开后子图元总预算超限 (" + totalSubPrimitives + " > " + SkinSecurity.MaxExpandedSubPrimitives + ")";
                return false;
            }
            return true;
        }

        // Earlier schemas ignored these names, so a skin that declares an earlier version keeps rendering as it did.
        static void DropV13Fields(SkinDocument doc) {
            doc.LightTokens = null;
            doc.DarkTokens = null;
            doc.Canvas.BorderGradient = null;
            if (doc.Tokens != null) {
                doc.Tokens.Track = null;
                doc.Tokens.Halo = null;
            }
            foreach (var list in new[] { doc.Elements, doc.DeviceTemplate }) {
                foreach (var el in list) {
                    if (el == null) continue;
                    el.InnerShadow = null;
                    el.Lip = false;
                    el.BarStyle = null;
                    el.ValueSource = null;
                }
            }
        }

        static bool ValidateBorderGradient(SkinBorderGradient ring, SkinTokens tokens, out string error) {
            error = null;
            if (ring == null) return true;
            if (!SkinSecurity.IsFinite(ring.Angle) || !SkinSecurity.IsFinite(ring.Width)) {
                error = "canvas.borderGradient 包含非法的 NaN/Infinity 数值";
                return false;
            }
            ring.Width = Math.Max(0.5f, Math.Min(4f, ring.Width));
            if (ring.Stops == null || ring.Stops.Count < 2 || ring.Stops.Count > 8) {
                error = "canvas.borderGradient.stops 需要 2 到 8 个色标";
                return false;
            }
            int last = ring.Stops.Count - 1;
            for (int i = 0; i <= last; i++) {
                var stop = ring.Stops[i];
                Color c;
                if (stop == null || !SkinColorParser.TryParseColorOrToken(stop.Color, tokens, out c)) {
                    error = "canvas.borderGradient.stops[" + i + "].color 无效";
                    return false;
                }
                if ((i == 0 && stop.At != 0) || (i == last && stop.At != 100) || (i > 0 && stop.At <= ring.Stops[i - 1].At)) {
                    error = "canvas.borderGradient.stops 必须从 0 递增到 100";
                    return false;
                }
            }
            return true;
        }

        static bool ValidateTokens(SkinTokens tokens, string block, out string error) {
            error = null;
            if (tokens == null) return true;
            string[] names = {
                "surface", "surfaceElevated", "surfaceSubtle", "border", "borderStrong",
                "textPrimary", "textSecondary", "textMuted", "accent", "accentSoft",
                "success", "warning", "danger", "charging", "glassHighlight", "glassInnerRim", "track", "halo"
            };
            for (int i = 0; i < names.Length; i++) {
                string raw;
                if (!tokens.TryGetToken(names[i], out raw)) continue;
                Color c;
                if (!SkinColorParser.TryParseHex(raw, out c)) {
                    error = block + "." + names[i] + " 颜色格式无效（请使用 #RRGGBB、#RRGGBBAA 或 transparent）: " + raw;
                    return false;
                }
            }
            return true;
        }

        static bool ValidateElementList(List<SkinElement> list, string field, SkinTokens tokens, bool allowForwardDegrade, bool isV13, List<string> warnings, out string error) {
            error = null;
            for (int i = 0; i < list.Count; i++) {
                var el = list[i];
                if (el == null) { error = field + "[" + i + "] 不能为空"; return false; }
                string t = (el.Type ?? "").Trim().ToLowerInvariant();
                if (Array.IndexOf(ValidElementTypes, t) < 0 || (t == "haze" && !isV13)) {
                    if (allowForwardDegrade && !String.IsNullOrWhiteSpace(t)) {
                        warnings.Add(field + "[" + i + "].type 未知，已前向静默降级忽略: " + el.Type);
                        el.Type = "noop";
                        continue;
                    }
                    error = field + "[" + i + "].type 无效: " + el.Type;
                    return false;
                }
                el.Type = t;

                if (!SkinSecurity.IsFinite(el.X) || !SkinSecurity.IsFinite(el.Y) || !SkinSecurity.IsFinite(el.Width) || !SkinSecurity.IsFinite(el.Height) ||
                    !SkinSecurity.IsFinite(el.CornerRadius) || !SkinSecurity.IsFinite(el.GradientAngle) || !SkinSecurity.IsFinite(el.StrokeWidth) ||
                    !SkinSecurity.IsFinite(el.FontSize) || !SkinSecurity.IsFinite(el.HaloWidth) || !SkinSecurity.IsFinite(el.SegmentGap) ||
                    !SkinSecurity.IsFinite(el.StartAngle) || !SkinSecurity.IsFinite(el.SweepAngle) || !SkinSecurity.IsFinite(el.ArmLength) ||
                    !SkinSecurity.IsFinite(el.DotSize) || !SkinSecurity.IsFinite(el.DotGap) || !SkinSecurity.IsFinite(el.Opacity)) {
                    error = field + "[" + i + "] 包含非法的 NaN/Infinity 数值";
                    return false;
                }

                string anc = (el.Anchor ?? "topLeft").Trim().ToLowerInvariant();
                if (Array.IndexOf(ValidAnchors, anc) < 0) {
                    warnings.Add(field + "[" + i + "].anchor 未知，已回退为 topLeft: " + el.Anchor);
                    anc = "topleft";
                }
                el.Anchor = anc;

                el.X = Math.Max(-SkinSecurity.MaxCanvasDimension, Math.Min(SkinSecurity.MaxCanvasDimension, el.X));
                el.Y = Math.Max(-SkinSecurity.MaxCanvasDimension, Math.Min(SkinSecurity.MaxCanvasDimension, el.Y));
                el.Width = Math.Max(0f, Math.Min(SkinSecurity.MaxCanvasDimension, el.Width));
                el.Height = Math.Max(0f, Math.Min(SkinSecurity.MaxCanvasDimension, el.Height));
                el.Opacity = Math.Max(0f, Math.Min(1f, el.Opacity));
                el.HaloWidth = Math.Max(0f, Math.Min(SkinSecurity.MaxHaloWidth, el.HaloWidth));
                el.FontSize = Math.Max(7f, Math.Min(96f, el.FontSize > 0 ? el.FontSize : 13f));
                el.StrokeWidth = Math.Max(0.5f, Math.Min(16f, el.StrokeWidth > 0 ? el.StrokeWidth : 1f));
                el.CornerRadius = Math.Max(0f, Math.Min(128f, el.CornerRadius));
                el.Segments = Math.Max(0, Math.Min(SkinSecurity.MaxBarSegments, el.Segments));
                el.SegmentGap = Math.Max(1f, Math.Min(12f, el.SegmentGap > 0f ? el.SegmentGap : 3f));
                el.Ticks = Math.Max(0, Math.Min(SkinSecurity.MaxRingTicks, el.Ticks));
                el.ArmLength = Math.Max(4f, Math.Min(48f, el.ArmLength > 0f ? el.ArmLength : 12f));
                el.Cols = Math.Max(1, Math.Min(SkinSecurity.MaxDotCols, el.Cols > 0 ? el.Cols : 6));
                el.Rows = Math.Max(1, Math.Min(SkinSecurity.MaxDotRows, el.Rows > 0 ? el.Rows : 3));
                el.DotSize = Math.Max(1f, Math.Min(8f, el.DotSize > 0f ? el.DotSize : 2.5f));
                el.DotGap = Math.Max(1f, Math.Min(16f, el.DotGap > 0f ? el.DotGap : 4f));

                string vw = (el.VisibleWhen ?? "any").Trim().ToLowerInvariant();
                if (Array.IndexOf(ValidVisibleWhen, vw) < 0) {
                    warnings.Add(field + "[" + i + "].visibleWhen 未知，已回退为 any: " + el.VisibleWhen);
                    vw = "any";
                }
                el.VisibleWhen = vw;

                if (el.BarStyle != null) {
                    string style = el.BarStyle.Trim().ToLowerInvariant();
                    if (Array.IndexOf(ValidBarStyles, style) < 0) {
                        warnings.Add(field + "[" + i + "].barStyle 未知，已回退为 flat: " + el.BarStyle);
                        style = "flat";
                    }
                    el.BarStyle = style;
                }
                if (el.ValueSource != null) {
                    string source = el.ValueSource.Trim().ToLowerInvariant();
                    if (Array.IndexOf(ValidValueSources, source) < 0) {
                        warnings.Add(field + "[" + i + "].valueSource 未知，已回退为 percent: " + el.ValueSource);
                        source = "percent";
                    }
                    el.ValueSource = source;
                }
                if (el.InnerShadow != null) {
                    var shade = el.InnerShadow;
                    if (!SkinSecurity.IsFinite(shade.Dx) || !SkinSecurity.IsFinite(shade.Dy) || !SkinSecurity.IsFinite(shade.Blur)) {
                        error = field + "[" + i + "].innerShadow 包含非法的 NaN/Infinity 数值";
                        return false;
                    }
                    shade.Dx = Math.Max(-12f, Math.Min(12f, shade.Dx));
                    shade.Dy = Math.Max(-12f, Math.Min(12f, shade.Dy));
                    shade.Blur = Math.Max(0f, Math.Min(12f, shade.Blur));
                    if (!ValidateOptionalColor(shade.Color, field + "[" + i + "].innerShadow.color", tokens, out error)) return false;
                }

                if (!ValidateOptionalColor(el.Fill, field + "[" + i + "].fill", tokens, out error)) return false;
                if (!ValidateOptionalColor(el.FillEnd, field + "[" + i + "].fillEnd", tokens, out error)) return false;
                if (!ValidateOptionalColor(el.Stroke, field + "[" + i + "].stroke", tokens, out error)) return false;
                if (!ValidateOptionalColor(el.Color, field + "[" + i + "].color", tokens, out error)) return false;
                if (!ValidateOptionalColor(el.TrackColor, field + "[" + i + "].trackColor", tokens, out error)) return false;
                if (!ValidateOptionalColor(el.LowColor, field + "[" + i + "].lowColor", tokens, out error)) return false;
                if (!ValidateOptionalColor(el.ChargingColor, field + "[" + i + "].chargingColor", tokens, out error)) return false;
                if (!ValidateOptionalColor(el.HaloColor, field + "[" + i + "].haloColor", tokens, out error)) return false;
                el.FontFamily = SkinSecurity.SanitizeUntrustedText(String.IsNullOrWhiteSpace(el.FontFamily) ? "Segoe UI" : el.FontFamily, 64);
                if (el.FontFamily.Length == 0) el.FontFamily = "Segoe UI";
                if (el.ColorStops != null) {
                    if (el.ColorStops.Count > SkinSecurity.MaxColorStops) {
                        error = field + "[" + i + "].colorStops 数量超过上限 (" + SkinSecurity.MaxColorStops + ")";
                        return false;
                    }
                    for (int s = 0; s < el.ColorStops.Count; s++) {
                        var stop = el.ColorStops[s];
                        Color c;
                        if (stop == null || !SkinColorParser.TryParseColorOrToken(stop.Color, tokens, out c)) {
                            error = field + "[" + i + "].colorStops[" + s + "].color 无效";
                            return false;
                        }
                    }
                }
            }
            return true;
        }

        static bool ValidateOptionalColor(string raw, string path, SkinTokens tokens, out string error) {
            error = null;
            if (String.IsNullOrWhiteSpace(raw)) return true;
            if (SkinColorParser.IsSemanticToken(raw)) return true;
            Color c;
            if (!SkinColorParser.TryParseColorOrToken(raw, tokens, out c)) {
                error = path + " 颜色格式无效（请使用 #RRGGBB、#RRGGBBAA、transparent、$token 或 auto/level/charging/low）: " + raw;
                return false;
            }
            return true;
        }
    }

    // Anti-rename 4-tier supporter entitlement evaluator:
    // free (0) < supporter (1) < coffee (2) < founder (3); trial provides visual preview only with mandatory watermark.
    internal struct SkinEntitlementDecision {
        internal string EffectiveTier; // "free" | "trial" | "supporter" | "coffee" | "founder"
        internal int EffectiveRank;    // 0..3 (trial uses 0 permanent rank)
        internal string RequiredTier;  // "free" | "supporter" | "coffee" | "founder"
        internal int RequiredRank;     // 0..3
        internal bool RequiresCollectorEntitlement;
        internal bool CollectorFeaturesActive;
        internal bool DowngradedToStaticGlass;
        internal int TrialRemainingSeconds;
        internal string TrialBadgeText;
        internal string MemberNo;
    }

    internal static class SkinEntitlementGate {
        static readonly string[] LegacySupporterClassicIds = {
            "supporter-amber-glass",
            "supporter-aurora-pulse",
            "supporter-sakura-bloom",
            "supporter-starlit-ink",
            "supporter-obsidian-carbon",
            "supporter-cyber-hud"
        };

        internal static string NormalizeMinTier(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "free";
            string t = raw.Trim().ToLowerInvariant();
            if (t == "founder") return "founder";
            if (t == "coffee") return "coffee";
            if (t == "supporter" || t == "collector") return "supporter";
            return "free";
        }

        internal static int TierRank(string tier) {
            string t = NormalizeMinTier(tier);
            if (t == "founder") return 3;
            if (t == "coffee") return 2;
            if (t == "supporter") return 1;
            return 0;
        }

        internal static string TierFromRank(int rank) {
            if (rank >= 3) return "founder";
            if (rank == 2) return "coffee";
            if (rank == 1) return "supporter";
            return "free";
        }

        internal static bool IsLegacySupporterClassic(LoadedSkin skin) {
            // Only built-in skins from the read-only package may qualify for legacy classic compatibility;
            // user custom skins can never spoof a classic ID/filename to elevate privileged nodes.
            if (skin == null || !skin.IsBuiltIn) return false;
            return IsLegacySupporterClassic(skin.Document, skin.SourcePath);
        }

        internal static bool IsLegacySupporterClassic(SkinDocument doc, string sourcePath) {
            if (doc != null && !String.IsNullOrWhiteSpace(doc.Id)) {
                string id = doc.Id.Trim().ToLowerInvariant();
                if (Array.IndexOf(LegacySupporterClassicIds, id) >= 0) return true;
            }
            if (!String.IsNullOrWhiteSpace(sourcePath)) {
                string stem = Path.GetFileNameWithoutExtension(sourcePath) ?? "";
                if (Array.IndexOf(LegacySupporterClassicIds, stem.ToLowerInvariant()) >= 0) return true;
            }
            return false;
        }

        internal static int RequiredRankForTexture(string texture) {
            if (String.IsNullOrWhiteSpace(texture)) return 0;
            string t = texture.Trim().ToLowerInvariant();
            if (t == "acousticmesh") return 3; // founder exclusive
            if (t == "carbon") return 1; // supporter+ (v2.3 P3: carbon weave ships on the supporter obsidian card)
            if (t == "brushedmetal" || t == "splitflap") return 2; // coffee+
            return 0; // none, noise, ceramic
        }

        internal static int RequiredRankForEffect(string effect) {
            if (String.IsNullOrWhiteSpace(effect)) return 0;
            string e = effect.Trim().ToLowerInvariant();
            if (e == "none" || e.Length == 0) return 0;
            if (e == "holoprism" || e == "acousticwave" || e == "champagnegold") return 3; // founder 18K gold / holo
            if (e == "splitflaprail" || e == "neobrutalframe") return 2; // coffee+
            return 1; // prismsweep, starpetals, hudreticle
        }

        internal static bool IsCollectorTexture(string texture) {
            return RequiredRankForTexture(texture) > 0;
        }

        internal static bool IsCollectorEffect(string effect) {
            return RequiredRankForEffect(effect) > 0;
        }

        internal static int RequiredRankForSkin(LoadedSkin skin) {
            if (skin == null || skin.Document == null) return 0;
            var doc = skin.Document;
            int rank = Math.Max(TierRank(doc.MinTier), TierRank(doc.Tier));

            if (!String.IsNullOrEmpty(doc.Id) && doc.Id.StartsWith("supporter-", StringComparison.OrdinalIgnoreCase)) {
                rank = Math.Max(rank, 1);
            }
            if (!String.IsNullOrEmpty(skin.SourcePath)) {
                string fn = Path.GetFileName(skin.SourcePath) ?? "";
                if (fn.StartsWith("supporter-", StringComparison.OrdinalIgnoreCase)) {
                    rank = Math.Max(rank, 1);
                }
            }

            // Guarantee 100% zero regression for built-in legacy supporter 6 classic skins (always supporter = 1),
            // while NEVER letting a spoofed user custom skin or coffee/founder node bypass its real minTier.
            bool isLegacyClassic = IsLegacySupporterClassic(skin) && rank <= 1;
            if (doc.Canvas != null) {
                int texRank = RequiredRankForTexture(doc.Canvas.Texture);
                int effRank = RequiredRankForEffect(doc.Canvas.Effect);
                int prismRank = doc.Canvas.PrismBorder ? 3 : 0;
                int nodeRank = Math.Max(texRank, Math.Max(effRank, prismRank));
                if (isLegacyClassic && nodeRank <= 1) {
                    rank = Math.Max(rank, nodeRank > 0 ? 1 : 0);
                } else {
                    rank = Math.Max(rank, nodeRank);
                }
            }
            return rank;
        }

        internal static bool SkinRequestsCollectorEntitlement(LoadedSkin skin) {
            return RequiredRankForSkin(skin) > 0;
        }

        internal static string FormatTrialBadge(int remainingSeconds) {
            int s = Math.Max(0, remainingSeconds);
            string mm = (s / 60).ToString("00", CultureInfo.InvariantCulture);
            string ss = (s % 60).ToString("00", CultureInfo.InvariantCulture);
            return PluginText.T("典藏试装 · ") + mm + ":" + ss;
        }

        internal const double MaxPaidTicketLifetimeSeconds = 12.0 * 3600.0;
        internal static Func<long> StopwatchTimestampProvider;

        static long CurrentStopwatchTimestamp() {
            var provider = StopwatchTimestampProvider;
            return provider != null ? provider() : System.Diagnostics.Stopwatch.GetTimestamp();
        }

        internal static bool HasValidMemoryTicket(ApiSnapshot snapshot, DateTime nowUtc, out string tier, out int remainingSeconds, out string badgeText) {
            string memberNo;
            int rank;
            return HasValidMemoryTicket(snapshot, nowUtc, out tier, out rank, out remainingSeconds, out badgeText, out memberNo);
        }

        internal static bool HasValidMemoryTicket(ApiSnapshot snapshot, DateTime nowUtc, out string tier, out int tierRank, out int remainingSeconds, out string badgeText, out string memberNo) {
            tier = "free";
            tierRank = 0;
            remainingSeconds = 0;
            badgeText = "";
            memberNo = "";
            if (snapshot == null || snapshot.SupporterSession == null) return false;
            var sess = snapshot.SupporterSession;
            string rawTier = (sess.Tier ?? "").Trim().ToLowerInvariant();
            if (rawTier != "supporter" && rawTier != "coffee" && rawTier != "founder" && rawTier != "trial") return false;
            if (String.IsNullOrWhiteSpace(sess.Ticket) || sess.Ticket.Trim().Length < 16) return false;
            // All non-free tiers (including trial) require host ticket verification and strict PID binding to the verified listener.
            if (!sess.HostVerified || sess.Pid <= 0 || sess.VerifiedServerPid <= 0 || sess.Pid != sess.VerifiedServerPid) return false;

            DateTime expiresUtc = DateTime.MinValue;
            bool hasExpiry = !String.IsNullOrWhiteSpace(sess.ExpiresAtUtc)
                && DateTime.TryParse(sess.ExpiresAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out expiresUtc);
            if (!hasExpiry) return false;

            if (rawTier == "supporter" || rawTier == "coffee" || rawTier == "founder") {
                // No grace margin past expiresAtUtc, plus monotonic Stopwatch ceiling to block system clock rollback attacks.
                if (nowUtc > expiresUtc) return false;
                if (sess.ReceivedAtStopwatch > 0 && System.Diagnostics.Stopwatch.Frequency > 0) {
                    long swNow = CurrentStopwatchTimestamp();
                    double monoElapsed = Math.Max(0.0, (double)(swNow - sess.ReceivedAtStopwatch) / System.Diagnostics.Stopwatch.Frequency);
                    double maxLifetime = MaxPaidTicketLifetimeSeconds;
                    if (sess.ReceivedAtUtc != DateTime.MinValue) {
                        double initialWindow = (expiresUtc - sess.ReceivedAtUtc).TotalSeconds;
                        if (initialWindow <= 0.0) return false;
                        maxLifetime = Math.Min(maxLifetime, initialWindow);
                    }
                    if (monoElapsed > maxLifetime) return false;
                }
                tier = rawTier;
                tierRank = TierRank(rawTier);
                memberNo = SkinSecurity.SanitizeUntrustedText(sess.MemberNo ?? "", 16);
                return true;
            }

            // Trial tier: enforce strict monotonic Stopwatch countdown plus wall-clock cap (immune to rollback).
            int rem = Math.Max(0, sess.RemainingSeconds);
            if (sess.ReceivedAtStopwatch > 0 && System.Diagnostics.Stopwatch.Frequency > 0) {
                long swNow = CurrentStopwatchTimestamp();
                double monoElapsed = Math.Max(0.0, (double)(swNow - sess.ReceivedAtStopwatch) / System.Diagnostics.Stopwatch.Frequency);
                rem = Math.Max(0, rem - (int)Math.Floor(monoElapsed));
            } else if (sess.ReceivedAtUtc != DateTime.MinValue) {
                double elapsed = Math.Max(0.0, (nowUtc - sess.ReceivedAtUtc).TotalSeconds);
                rem = Math.Max(0, rem - (int)Math.Floor(elapsed));
            }
            int wallRem = Math.Max(0, (int)Math.Ceiling((expiresUtc - nowUtc).TotalSeconds));
            rem = Math.Min(rem, wallRem);
            if (rem <= 0) return false;
            tier = "trial";
            tierRank = 0;
            remainingSeconds = rem;
            badgeText = FormatTrialBadge(rem);
            return true;
        }

        // Time until the current ticket stops counting, by whichever of the wall and monotonic clocks runs out first.
        // Null when there is no valid ticket, so callers arm a timer only while one can expire.
        internal static int? MillisecondsToExpiry(ApiSnapshot snapshot, DateTime nowUtc) {
            string tier, badge, memberNo;
            int rank, remaining;
            if (!HasValidMemoryTicket(snapshot, nowUtc, out tier, out rank, out remaining, out badge, out memberNo)) return null;
            double left = remaining * 1000.0;
            if (tier != "trial") {
                var sess = snapshot.SupporterSession;
                DateTime expiresUtc = DateTime.Parse(sess.ExpiresAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                left = (expiresUtc - nowUtc).TotalMilliseconds;
                if (sess.ReceivedAtStopwatch > 0 && System.Diagnostics.Stopwatch.Frequency > 0) {
                    double used = Math.Max(0.0, (CurrentStopwatchTimestamp() - sess.ReceivedAtStopwatch) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                    left = Math.Min(left, MaxPaidTicketLifetimeSeconds * 1000.0 - used);
                    if (sess.ReceivedAtUtc != DateTime.MinValue) left = Math.Min(left, (expiresUtc - sess.ReceivedAtUtc).TotalMilliseconds - used);
                }
            }
            return (int)Math.Max(250.0, Math.Min(MaxPaidTicketLifetimeSeconds * 1000.0, left + 100.0));
        }

        internal static SkinEntitlementDecision Evaluate(LoadedSkin skin, ApiSnapshot snapshot, ApiConnectionState connectionState, DateTime nowUtc) {
            int requiredRank = RequiredRankForSkin(skin);
            string requiredTier = TierFromRank(requiredRank);
            bool requires = requiredRank > 0;
            string tier = "free";
            int effectiveRank = 0;
            int rem = 0;
            string badge = "";
            string memberNo = "";
            bool hasTicket = connectionState == ApiConnectionState.Connected && HasValidMemoryTicket(snapshot, nowUtc, out tier, out effectiveRank, out rem, out badge, out memberNo);
            bool isTrial = hasTicket && tier == "trial" && rem > 0;
            bool meetsTier = hasTicket && (isTrial || effectiveRank >= requiredRank);
            bool collectorActive = requires ? meetsTier : (hasTicket && (isTrial || effectiveRank > 0));
            bool downgraded = requires && !meetsTier;
            return new SkinEntitlementDecision {
                EffectiveTier = hasTicket ? tier : "free",
                EffectiveRank = hasTicket ? effectiveRank : 0,
                RequiredTier = requiredTier,
                RequiredRank = requiredRank,
                RequiresCollectorEntitlement = requires,
                CollectorFeaturesActive = collectorActive,
                DowngradedToStaticGlass = downgraded,
                TrialRemainingSeconds = isTrial ? rem : 0,
                TrialBadgeText = isTrial ? badge : "",
                MemberNo = memberNo
            };
        }
    }

    internal static class SkinTemplateEngine {
        internal static bool MatchesCondition(string visibleWhen, ApiDeviceSnapshot dev, int deviceIndex = 0) {
            string mode = (visibleWhen ?? "any").Trim().ToLowerInvariant();
            if (mode == "any" || mode.Length == 0) return true;
            if (mode == "notfirst") return deviceIndex > 0;
            if (dev == null) return mode == "offline";
            if (mode == "online") return dev.Online;
            if (mode == "offline") return !dev.Online;
            if (mode == "charging") return dev.Charging;
            if (mode == "notcharging") return !dev.Charging;
            if (mode == "low") return dev.Low || (dev.Percent.HasValue && dev.Percent.Value <= 15);
            if (mode == "hasbuds") return dev.Buds != null && dev.Buds.HasAnyReading;
            if (mode == "nobuds") return dev.Buds == null || !dev.Buds.HasAnyReading;
            if (mode == "hasdpi") return dev.Dpi != null && dev.Dpi.Current.HasValue && dev.Dpi.Current.Value > 0;
            if (mode == "nodpi") return dev.Dpi == null || !dev.Dpi.Current.HasValue || dev.Dpi.Current.Value <= 0;
            return true;
        }

        internal static string Expand(string template, ApiDeviceSnapshot dev, ApiSnapshot snap, int deviceIndex = 0) {
            if (String.IsNullOrEmpty(template)) return "";
            if (template.Length > 512) template = template.Substring(0, 512);
            var sb = new StringBuilder(Math.Min(template.Length + 16, 128));
            int i = 0;
            while (i < template.Length && sb.Length < 128) {
                char c = template[i];
                if (c == '{') {
                    if (i + 1 < template.Length && template[i + 1] == '{') {
                        sb.Append('{');
                        i += 2;
                        continue;
                    }
                    // Bounded single-pass search prevents quadratic blowup on unclosed '{' sequences.
                    int searchLen = Math.Min(32, template.Length - (i + 1));
                    int close = searchLen > 0 ? template.IndexOf('}', i + 1, searchLen) : -1;
                    if (close > i + 1) {
                        string key = template.Substring(i + 1, close - i - 1);
                        if (key.IndexOf('{') < 0) {
                            sb.Append(ResolveToken(key, dev, snap, deviceIndex));
                            i = close + 1;
                            continue;
                        }
                    }
                } else if (c == '}' && i + 1 < template.Length && template[i + 1] == '}') {
                    sb.Append('}');
                    i += 2;
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return SkinSecurity.SanitizeUntrustedText(sb.ToString(), 96);
        }

        static string ResolveToken(string key, ApiDeviceSnapshot dev, ApiSnapshot snap, int deviceIndex) {
            string safeName = dev != null ? SkinSecurity.SanitizeUntrustedText(dev.Name ?? PluginText.T("设备"), 32) : "";
            string shortName = safeName.Length > 10 ? (SkinSecurity.TruncateSurrogateSafe(safeName, 9) + "…") : safeName;
            string kind = dev != null ? (dev.Kind ?? "device").ToLowerInvariant() : "device";
            string kindLabel = kind == "mouse" ? PluginText.T("鼠标") : kind == "keyboard" ? PluginText.T("键盘") : (kind == "headset" || kind == "earbuds") ? PluginText.T("耳机") : (kind == "mic" || kind == "microphone") ? PluginText.T("麦克风") : kind == "speaker" ? PluginText.T("音箱") : kind == "gamepad" ? PluginText.T("手柄") : PluginText.T("外设");
            string kindUpper = kind == "mouse" ? "MOUSE" : kind == "keyboard" ? "KEYBD" : (kind == "headset" || kind == "speaker") ? "AUDIO" : kind == "earbuds" ? "BUDS" : (kind == "mic" || kind == "microphone") ? "MIC" : kind == "gamepad" ? "PAD" : "DEV";
            string pctNum = (dev != null && dev.Percent.HasValue) ? dev.Percent.Value.ToString(CultureInfo.InvariantCulture) : "--";
            string pctText = (dev != null && dev.Percent.HasValue) ? (dev.Percent.Value.ToString(CultureInfo.InvariantCulture) + "%") : "--";
            string status = dev == null ? PluginText.T("离线") : dev.Charging ? PluginText.T("充电中") : !dev.Online ? PluginText.T("离线") : dev.Low ? PluginText.T("低电量") : PluginText.T("在线");
            string rawTransport = dev != null ? SkinSecurity.SanitizeUntrustedText(dev.Transport ?? "", 16) : "";
            string transportShort = FormatShortTransport(rawTransport);

            int onlineCount = 0;
            int chargingCount = 0;
            int? minPercent = null;
            if (snap != null && snap.Devices != null) {
                for (int i = 0; i < snap.Devices.Count; i++) {
                    var d = snap.Devices[i];
                    if (d == null || String.Equals(d.Capability, "none", StringComparison.OrdinalIgnoreCase)) continue;
                    if (d.Online) onlineCount++;
                    if (d.Charging) chargingCount++;
                    if (d.Percent.HasValue && (!minPercent.HasValue || d.Percent.Value < minPercent.Value)) {
                        minPercent = d.Percent.Value;
                    }
                }
            }

            switch (key) {
                case "name": return safeName;
                case "nameUpper": return safeName.ToUpperInvariant();
                case "shortName": return shortName;
                case "percent": return pctNum;
                case "percentText": return pctText;
                case "kind": return kind;
                case "kindLabel": return kindLabel;
                case "kindUpper": return kindUpper;
                case "transport": return rawTransport;
                case "transportShort": return transportShort;
                case "status": return status;
                case "chargingIcon": return (dev != null && dev.Charging) ? "⚡" : "";
                case "deviceCount": return snap != null ? snap.DeviceCount.ToString(CultureInfo.InvariantCulture) : "0";
                case "onlineCount": return onlineCount.ToString(CultureInfo.InvariantCulture);
                case "onlineCount2": return onlineCount.ToString("00", CultureInfo.InvariantCulture);
                case "chargingCount": return chargingCount.ToString(CultureInfo.InvariantCulture);
                case "minPercentText": return minPercent.HasValue ? (minPercent.Value.ToString(CultureInfo.InvariantCulture) + "%") : "--";
                case "index": return (deviceIndex + 1).ToString("00", CultureInfo.InvariantCulture);
                case "appVersion": return snap != null ? SkinSecurity.SanitizeUntrustedText(snap.AppVersion ?? "", 24) : "";
                case "budsLeft": return FormatBudPercent(dev != null ? dev.Buds : null, 0);
                case "budsRight": return FormatBudPercent(dev != null ? dev.Buds : null, 1);
                case "budsCase": return FormatBudPercent(dev != null ? dev.Buds : null, 2);
                case "budsSummary": return FormatBudsSummary(dev != null ? dev.Buds : null);
                case "dpi": return FormatDpi(dev != null ? dev.Dpi : null, false);
                case "dpiText": return FormatDpi(dev != null ? dev.Dpi : null, true);
                case "detailLine": return FormatDetailLine(dev, transportShort, status);
                default: return "{" + key + "}";
            }
        }

        static string FormatBudPercent(ApiBudsSnapshot buds, int slot) {
            if (buds == null) return "--";
            int? val = slot == 0 ? buds.Left : slot == 1 ? buds.Right : buds.Case;
            if (!val.HasValue) return "--";
            int clamped = Math.Max(0, Math.Min(100, val.Value));
            return clamped.ToString(CultureInfo.InvariantCulture) + "%";
        }

        static string FormatBudsSummary(ApiBudsSnapshot buds) {
            if (buds == null || !buds.HasAnyReading) return "";
            var parts = new List<string>(3);
            if (buds.Left.HasValue) {
                int v = Math.Max(0, Math.Min(100, buds.Left.Value));
                parts.Add("L" + v.ToString(CultureInfo.InvariantCulture) + (buds.LeftCharging ? "⚡" : ""));
            }
            if (buds.Right.HasValue) {
                int v = Math.Max(0, Math.Min(100, buds.Right.Value));
                parts.Add("R" + v.ToString(CultureInfo.InvariantCulture) + (buds.RightCharging ? "⚡" : ""));
            }
            if (buds.Case.HasValue) {
                int v = Math.Max(0, Math.Min(100, buds.Case.Value));
                parts.Add("C" + v.ToString(CultureInfo.InvariantCulture) + (buds.CaseCharging ? "⚡" : ""));
            }
            return String.Join(" ", parts.ToArray());
        }

        static string FormatDpi(ApiDpiSnapshot dpi, bool withUnit) {
            if (dpi == null || !dpi.Current.HasValue || dpi.Current.Value <= 0) return "";
            int clamped = Math.Min(100000, dpi.Current.Value);
            string num = clamped.ToString(CultureInfo.InvariantCulture);
            return withUnit ? (num + " DPI") : num;
        }

        static string FormatDetailLine(ApiDeviceSnapshot dev, string transportShort, string status) {
            if (dev != null && dev.Buds != null && dev.Buds.HasAnyReading) {
                return FormatBudsSummary(dev.Buds);
            }
            string dpiText = FormatDpi(dev != null ? dev.Dpi : null, true);
            if (!String.IsNullOrEmpty(dpiText)) {
                return transportShort + " · " + dpiText;
            }
            return transportShort + " · " + status;
        }

        static string FormatShortTransport(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return "WL";
            string s = raw.Trim().ToLowerInvariant();
            if (s.IndexOf("2.4", StringComparison.Ordinal) >= 0) return "2.4G";
            if (s.IndexOf("blue", StringComparison.Ordinal) >= 0 || s.IndexOf("ble", StringComparison.Ordinal) >= 0 || s.IndexOf("蓝牙", StringComparison.Ordinal) >= 0) return "BLE";
            if (s.IndexOf("usb", StringComparison.Ordinal) >= 0 || s.IndexOf("wired", StringComparison.Ordinal) >= 0 || s.IndexOf("有线", StringComparison.Ordinal) >= 0) return "USB";
            return raw.Length > 5 ? SkinSecurity.TruncateSurrogateSafe(raw, 5).ToUpperInvariant() : raw.ToUpperInvariant();
        }
    }
}
