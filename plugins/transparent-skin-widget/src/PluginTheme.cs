using System;
using System.Windows.Forms;

namespace MyFinderSkinWidget {
    // What a window should look like right now. Tone (day or night) is independent of the supporter tier.
    internal struct PluginAppearance {
        internal bool Dark;
        internal bool HighContrast;

        internal PluginAppearance(bool dark, bool highContrast) {
            Dark = dark;
            HighContrast = highContrast;
        }

        internal static PluginAppearance Night { get { return new PluginAppearance(true, false); } }
        internal static PluginAppearance Day { get { return new PluginAppearance(false, false); } }
        internal CompanionTone Tone { get { return Dark ? CompanionTone.Night : CompanionTone.Day; } }

        internal bool SameAs(PluginAppearance other) {
            return Dark == other.Dark && HighContrast == other.HighContrast;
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
            return new PluginAppearance(ResolveIsDark(settings, snapshot, connection), contrast);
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
