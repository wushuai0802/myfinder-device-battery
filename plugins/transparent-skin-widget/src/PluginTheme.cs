using System;
using System.Windows.Forms;
using MyFinder.SharedUi;

namespace MyFinderSkinWidget {
    // What a window should look like right now. Tone (day or night) is independent of the supporter tier.
    internal struct PluginAppearance {
        internal bool Dark;
        internal bool HighContrast;
        // One of the six frozen v2.3 theme keys (ThemeTokens6); null reads as the default (nordic).
        internal string ThemeKey;

        internal PluginAppearance(bool dark, bool highContrast) : this(dark, highContrast, null) { }

        internal PluginAppearance(bool dark, bool highContrast, string themeKey) {
            Dark = dark;
            HighContrast = highContrast;
            ThemeKey = themeKey;
        }

        internal static PluginAppearance Night { get { return new PluginAppearance(true, false); } }
        internal static PluginAppearance Day { get { return new PluginAppearance(false, false); } }
        internal CompanionTone Tone { get { return Dark ? CompanionTone.Night : CompanionTone.Day; } }
        internal string Theme { get { return ThemeTokens6.Normalize(ThemeKey); } }
        // The resolved token row for this theme and tone (day/night parity comes from the same Dark flag).
        internal ThemeTokenSet Tokens { get { return ThemeTokens6.Get(Theme, Dark); } }

        internal bool SameAs(PluginAppearance other) {
            return Dark == other.Dark && HighContrast == other.HighContrast && Theme == other.Theme;
        }
    }

    // The one place that decides between day and night for skins, companions, the pop-up card and the menu.
    // Order: the user's choice in this plugin, then the connected main app, then the main app's settings file, then Windows.
    internal static class PluginThemeResolver {
        internal const string Auto = "auto";
        internal const string Light = "light";
        internal const string Dark = "dark";
        const int WmSettingChange = 0x001A;
        const int WmThemeChanged = 0x031A;

        // Deterministic test seam for the offline branch (null in production).
        internal static bool? OfflineDarkOverrideForTest;

        internal static string NormalizeOverride(string value) {
            string v = (value ?? "").Trim().ToLowerInvariant();
            return v == Light || v == Dark ? v : Auto;
        }

        internal static bool ResolveIsDark(PluginSettings settings, ApiSnapshot snapshot, ApiConnectionState connection) {
            string chosen = settings == null ? Auto : NormalizeOverride(settings.ThemeOverride);
            if (chosen != Auto) return chosen == Dark;
            if (connection == ApiConnectionState.Connected && snapshot != null && snapshot.VisualPreferences != null) {
                string host = snapshot.VisualPreferences.ResolvedTheme;
                if (host == Dark) return true;
                if (host == Light) return false;
            }
            return OfflineDarkOverrideForTest ?? PluginContextMenu.ResolveMainAppDark();
        }

        internal static PluginAppearance Resolve(PluginSettings settings, ApiSnapshot snapshot, ApiConnectionState connection) {
            bool contrast = SystemInformation.HighContrast
                || (connection == ApiConnectionState.Connected && snapshot != null && snapshot.VisualPreferences != null && snapshot.VisualPreferences.HighContrast);
            return new PluginAppearance(ResolveIsDark(settings, snapshot, connection), contrast, ResolveThemeKey(snapshot, connection));
        }

        // Which of the six v2.3 themes the main app shows. A connected main app's own report wins (it already
        // applied its donor gate); otherwise the plugin reads audio-settings.json and, without a verified
        // in-memory ticket, never lands on a donor theme. Legacy v2.2 keys migrate via ThemeTokens6.
        internal static string ResolveThemeKey(ApiSnapshot snapshot, ApiConnectionState connection) {
            bool connected = connection == ApiConnectionState.Connected && snapshot != null;
            if (connected && snapshot.VisualPreferences != null && !String.IsNullOrEmpty(snapshot.VisualPreferences.ThemeStyle)) {
                return ThemeTokens6.Normalize(snapshot.VisualPreferences.ThemeStyle);
            }
            string stored = OfflineThemeStyleOverrideForTest ?? PluginContextMenu.ResolveMainAppThemeStyle();
            return ThemeTokens6.ResolveEntitled(stored, connected && HasDonorTicket(snapshot));
        }

        // Deterministic test seam for the settings-file branch (null in production).
        internal static string OfflineThemeStyleOverrideForTest;

        static bool HasDonorTicket(ApiSnapshot snapshot) {
            string tier, badge, memberNo;
            int rank, remaining;
            return SkinEntitlementGate.HasValidMemoryTicket(snapshot, DateTime.UtcNow, out tier, out rank, out remaining, out badge, out memberNo);
        }

        internal static bool IsAppearanceMessage(int message) {
            return message == WmSettingChange || message == WmThemeChanged;
        }
    }

    // Retries a frame Windows refused, a few times and then not at all. A later state change starts over.
    internal sealed class CommitRetry : IDisposable {
        internal const int MaxAttempts = 3;
        readonly Timer timer = new Timer { Interval = 400 };
        int attempts;

        internal CommitRetry(Action render) {
            timer.Tick += delegate {
                timer.Stop();
                render();
            };
        }

        internal bool Pending { get { return timer.Enabled; } }

        internal void Report(bool committed) {
            timer.Stop();
            if (committed) {
                attempts = 0;
            } else if (attempts < MaxAttempts) {
                attempts++;
                timer.Start();
            } else {
                attempts = 0;
            }
        }

        public void Dispose() { timer.Dispose(); }
    }
}
