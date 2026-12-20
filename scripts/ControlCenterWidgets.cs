using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    public enum ControlCenterPage { Devices, Appearance, Placement, DesktopPlugins, Reminders, Diagnostics, Settings }

    internal enum DeviceBatteryCapability { Supported, NoBatteryPlaceholder }

    internal static class ControlCenterTokens {
        internal const float RadiusCard = 10f;
        internal const float RadiusControl = 6f;
        internal const float RadiusBadge = 10f;
        internal const int SidebarWidth = 188;
        internal const int ButtonHeight = 30;
        internal const int InputHeight = 30;
        internal const int DividerInset = 20;

        internal static float ScaleFor(Control control, float fallback = 1f) {
            float safeFallback = (Single.IsNaN(fallback) || Single.IsInfinity(fallback) || fallback < 1f) ? 1f : Math.Min(5f, fallback);
            float s = control != null ? DialogDpi.Scale(control) : safeFallback;
            if (Single.IsNaN(s) || Single.IsInfinity(s) || s < 1f) s = safeFallback;
            return Math.Min(5f, s);
        }
        static bool HasUnsafeUrlChar(char c) {
            if (Char.IsControl(c) || Char.IsWhiteSpace(c) || c == '\\') return true;
            if (c == '\u061C' || c == '\u200E' || c == '\u200F' || c == '\u2028' || c == '\u2029') return true;
            if (c >= '\u202A' && c <= '\u202E') return true;
            if (c >= '\u2066' && c <= '\u2069') return true;
            return false;
        }
        internal static bool TryParseSafeWebUrl(string url, out Uri uri) {
            uri = null;
            if (String.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            for (int i = 0; i < trimmed.Length; i++) {
                if (HasUnsafeUrlChar(trimmed[i])) return false;
            }
            Uri parsed;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out parsed)) return false;
            if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
            if (!String.IsNullOrEmpty(parsed.UserInfo) || String.IsNullOrEmpty(parsed.Host)) return false;
            uri = parsed;
            return true;
        }
        internal static bool IsSafeWebUrl(string url) {
            Uri uri;
            return TryParseSafeWebUrl(url, out uri);
        }
        internal static void SafeOpenWebUrl(string url) {
            Uri uri;
            if (!TryParseSafeWebUrl(url, out uri)) {
                SafeDiagnostic.Transition("control_center", "blocked_unsafe_url");
                return;
            }
            try {
                using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })) { }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "open_url_err:" + ex.GetType().Name);
            }
        }
        internal static void SafeCopyToClipboard(string text) {
            if (String.IsNullOrEmpty(text)) return;
            try {
                Clipboard.SetText(text);
            } catch (ExternalException ex) {
                SafeDiagnostic.Transition("control_center", "clipboard_err:" + ex.GetType().Name);
            } catch (System.Threading.ThreadStateException ex) {
                SafeDiagnostic.Transition("control_center", "clipboard_err:" + ex.GetType().Name);
            }
        }
        internal static int Px(int logical, float scale) { return (int)Math.Round(logical * scale); }
        internal static float Pxf(float logical, float scale) { return logical * scale; }
        internal static Size Sz(int w, int h, float scale) { return new Size(Px(w, scale), Px(h, scale)); }
        internal static Padding Pad(int all, float scale) { int v = Px(all, scale); return new Padding(v); }
        internal static Padding Pad(int l, int t, int r, int b, float scale) { return new Padding(Px(l, scale), Px(t, scale), Px(r, scale), Px(b, scale)); }

        static double Luma(Color c) {
            Func<int, double> f = delegate(int v) { double x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); };
            return 0.2126 * f(c.R) + 0.7152 * f(c.G) + 0.0722 * f(c.B);
        }

        internal static double Contrast(Color a, Color b) {
            double x = Luma(a), y = Luma(b);
            if (x < y) { double t = x; x = y; y = t; }
            return (x + 0.05) / (y + 0.05);
        }

        // Secondary (caption) text: slightly lifted in dark mode and guaranteed >= 4.5:1 (WCAG AA) on every control-center surface.
        internal static Color SecondaryText(ThemePalette p, bool dark) {
            if (VisualDesign.HighContrast) return p.Muted;
            Color c = dark ? ThemePalette.Blend(p.Muted, p.Foreground, 38) : p.Muted;
            for (int i = 0; i < 14; i++) {
                if (Contrast(c, p.Card) >= 4.6 && Contrast(c, p.WindowBackground) >= 4.6 && Contrast(c, p.RaisedSurface) >= 4.6) break;
                c = ThemePalette.Blend(c, dark ? Color.White : Color.Black, 22);
            }
            return c;
        }

        internal static string SymbolForKind(string kind) {
            if (kind == "mouse" || kind == "headset" || kind == "speaker" || kind == "keyboard" || kind == "gamepad" || kind == "earbuds" || kind == "phone") return kind;
            return "power";
        }

        // Resolve the nearest opaque ancestor surface color so g.Clear() on rounded WinForms controls never paints black corners when a wrapper panel is Transparent.
        internal static Color OpaqueHostColor(Control control, Color fallback) {
            for (var p = control != null ? control.Parent : null; p != null; p = p.Parent) {
                var host = p as SurfacePanel;
                if (host != null && host.SurfaceColor.HasValue && host.SurfaceColor.Value.A == 255) return host.SurfaceColor.Value;
                if (p.BackColor.A == 255) return p.BackColor;
            }
            if (control != null && control.BackColor.A == 255) return control.BackColor;
            return fallback.A == 255 ? fallback : SystemColors.Control;
        }
    }

    internal static class ControlCenterIconLoader {
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DestroyIcon(IntPtr hIcon);

        internal static Icon LoadWindowIcon(out bool ownsIcon) {
            ownsIcon = false;
            try {
                string exe = Application.ExecutablePath;
                if (!String.IsNullOrEmpty(exe) && File.Exists(exe)) {
                    string baseName = Path.GetFileName(exe);
                    if (String.Equals(baseName, "AtkMouseBattery.exe", StringComparison.OrdinalIgnoreCase)) {
                        var extracted = Icon.ExtractAssociatedIcon(exe);
                        if (extracted != null) { ownsIcon = true; return extracted; }
                    }
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "exe_icon_err:" + ex.GetType().Name);
            }

            try {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                for (int i = 0; i < 4 && !String.IsNullOrEmpty(dir); i++) {
                    string candidate = Path.Combine(dir, @"assets\app-icon.ico");
                    if (File.Exists(candidate)) {
                        ownsIcon = true;
                        return new Icon(candidate, new Size(32, 32));
                    }
                    dir = Path.GetDirectoryName(dir);
                }
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "ico_file_err:" + ex.GetType().Name);
            }

            // Crisp vector fallback matching assets/app-icon.ico when running inside standalone test EXEs
            ownsIcon = true;
            return RenderBrandIcon(32);
        }

        internal static Icon RenderBrandIcon(int size) {
            using (var bmp = new Bitmap(size, size)) {
                using (var g = Graphics.FromImage(bmp)) {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    DrawBrandGlyph(g, new RectangleF(1, 1, size - 2, size - 2), true);
                }
                IntPtr hIcon = bmp.GetHicon();
                try {
                    using (var temp = Icon.FromHandle(hIcon)) return (Icon)temp.Clone();
                } finally {
                    DestroyIcon(hIcon);
                }
            }
        }

        internal static void DrawBrandGlyph(Graphics g, RectangleF r, bool darkSurface) {
            float rad = Math.Max(4f, r.Width * 0.24f);
            Color bg = darkSurface ? Color.FromArgb(28, 33, 41) : Color.FromArgb(24, 30, 38);
            CompactRenderer.Fill(g, r, bg, rad);
            using (var borderPath = VisualDesign.RoundRect(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f, rad))
            using (var borderPen = new Pen(Color.FromArgb(90, 255, 255, 255), 1f)) {
                g.DrawPath(borderPen, borderPath);
            }
            float pad = r.Width * 0.22f;
            var ring = new RectangleF(r.X + pad, r.Y + pad, r.Width - pad * 2f, r.Height - pad * 2f);
            float stroke = Math.Max(2f, r.Width * 0.11f);
            using (var trackPen = new Pen(Color.FromArgb(70, 255, 255, 255), stroke)) g.DrawEllipse(trackPen, ring);
            using (var arcPen = new Pen(Color.FromArgb(74, 214, 146), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                g.DrawArc(arcPen, ring, -90f, 285f);
            }
            float dot = Math.Max(2.5f, r.Width * 0.14f);
            using (var dotBrush = new SolidBrush(Color.FromArgb(238, 244, 248))) {
                g.FillEllipse(dotBrush, r.X + (r.Width - dot) / 2f, r.Y + (r.Height - dot) / 2f, dot, dot);
            }
        }
    }

    internal sealed class ControlCenterDeviceItem {
        internal string Key;
        internal string Name;
        internal string Kind;
        internal string Transport;
        internal string StateText;
        internal string VerificationText;
        internal string NoBatteryReason;
        internal DeviceBatteryCapability Capability;
        internal BatteryView Battery;
        internal WirelessCard Card;
        internal UnadaptedDevice Unadapted;
        internal string NoBatteryHideKey;
        internal bool HiddenFromNoBatteryList;
        internal bool CanRename;
        internal bool CanHide;
        internal bool Hidden;
        internal bool CanPinTray;
        internal bool PinnedTray;
        internal bool CanStopFamily;
        internal bool HasWritableDpi;
        internal bool CanEditDpiValue;
        internal int DpiMin = 100;
        internal int DpiMax = 20000;
        internal int DpiStep = 50;
        internal int[] DpiStages;
        internal int[] HardwareDpiStages;
        internal bool HasCustomDpiStages;
        internal int ActiveDpiIndex;
        internal int? CurrentDpi;
        internal string DpiTargetToken;
        internal WirelessBudsInfo Buds;
        internal bool IsNativeMouse;
        internal bool IsNativeHeadset;
        internal bool IsAudioOnly;
        internal DateTime LastReadingUtc;
    }

    internal sealed class ControlCenterSearchSettingItem {
        internal string Title;
        internal string Subtitle;
        internal string Keywords;
        internal ControlCenterPage Page;
        internal bool OpenFeedback;
    }

    internal static class ControlCenterSearchIndex {
        static readonly ControlCenterSearchSettingItem[] Items = new[] {
            new ControlCenterSearchSettingItem { Title = "开机自启", Subtitle = "设置 · 登录 Windows 时自动在托盘启动", Keywords = "开机自启 自启动 登录启动 startup autostart boot kzq", Page = ControlCenterPage.Settings },
            new ControlCenterSearchSettingItem { Title = "外观主题与深浅色", Subtitle = "外观 · 跟随系统 / 浅色 / 深色与视觉风格", Keywords = "外观 主题 深色 浅色 暗黑 跟随系统 配色 theme dark light appearance zt wg", Page = ControlCenterPage.Appearance },
            new ControlCenterSearchSettingItem { Title = "微动效与流畅度", Subtitle = "外观 · 充电流光、充满打勾与减少动态效果", Keywords = "微动效 动画 充电流光 流畅 减少动态效果 animation micro motion wdx dh", Page = ControlCenterPage.Appearance },
            new ControlCenterSearchSettingItem { Title = "电量语义配色模式", Subtitle = "外观 · 极简中性色或红黄绿语义高亮", Keywords = "电量颜色 语义 配色 中性 色彩 semantic color", Page = ControlCenterPage.Appearance },
            new ControlCenterSearchSettingItem { Title = "任务栏电量浮层", Subtitle = "显示位置 · 任务栏原生/点阵/圆环常驻电量与多屏切换", Keywords = "任务栏 浮层 常驻 原生 点阵 圆环 透明 副屏 多屏 双屏 显示器 taskbar overlay monitor rwl fc", Page = ControlCenterPage.Placement },
            new ControlCenterSearchSettingItem { Title = "桌面小组件", Subtitle = "显示位置 · 胶囊/双环/贴边隐藏与鼠标穿透", Keywords = "桌面小组件 悬浮窗 贴边 隐藏 穿透 胶囊 双环 边缘条 widget desktop xzj", Page = ControlCenterPage.Placement },
            new ControlCenterSearchSettingItem { Title = "托盘图标与分组排序", Subtitle = "显示位置 · 托盘多图标与主图标固定设备", Keywords = "托盘 图标 任务栏图标 固定 分组 排序 tray icon tp", Page = ControlCenterPage.Placement },
            new ControlCenterSearchSettingItem { Title = "桌面透明皮肤插件", Subtitle = "桌面插件 · 10 套透明皮肤与独立运行开关", Keywords = "桌面插件 皮肤 透明皮肤 赛博 像素 极简 独立插件 skin plugin pf", Page = ControlCenterPage.DesktopPlugins },
            new ControlCenterSearchSettingItem { Title = "桌面插件随主程序自启", Subtitle = "桌面插件 · 启动时自动拉起已选透明皮肤", Keywords = "插件自启 皮肤自启 联动 skin autostart", Page = ControlCenterPage.DesktopPlugins },
            new ControlCenterSearchSettingItem { Title = "本地只读 API 与插件通信", Subtitle = "桌面插件 · 127.0.0.1 只读快照与 SSE 事件推送", Keywords = "api 本地接口 端口 sse 插件通信 localapi", Page = ControlCenterPage.DesktopPlugins },
            new ControlCenterSearchSettingItem { Title = "低电量提醒与阈值", Subtitle = "提醒 · 电量低于阈值时气泡/弹窗提示", Keywords = "低电量 提醒 阈值 通知 弹窗 充满提醒 low battery notify alert tx", Page = ControlCenterPage.Reminders },
            new ControlCenterSearchSettingItem { Title = "全屏游戏免打扰 / 暂停轮询", Subtitle = "提醒 · 全屏游戏或观影时自动静默省电", Keywords = "全屏 游戏 免打扰 暂停轮询 省电 fullscreen game pause qp", Page = ControlCenterPage.Reminders },
            new ControlCenterSearchSettingItem { Title = "音频输出与麦克风快捷键", Subtitle = "设置 · 扬声器/耳机切换与麦克风静音热键", Keywords = "音频 扬声器 耳机 麦克风 静音 快捷键 热键 混音 audio speaker mic hotkey yp", Page = ControlCenterPage.Settings },
            new ControlCenterSearchSettingItem { Title = "应用独立输出路由", Subtitle = "设置 · 为游戏、音乐等程序分别指定耳机或扬声器输出", Keywords = "分应用 独立输出 路由 游戏 耳机 听歌 音响 混音 app route audio output ly", Page = ControlCenterPage.Settings },
            new ControlCenterSearchSettingItem { Title = "切换默认音频输入 / 麦克风", Subtitle = "设置 · 在耳机麦、桌面麦等音频输入设备间一键切换", Keywords = "音频输入 麦克风 切换 输入设备 麦 语音 input microphone mic qh", Page = ControlCenterPage.Settings },
            new ControlCenterSearchSettingItem { Title = "主面板常驻应用音量", Subtitle = "设置 · 在托盘主面板底部直接常驻最多 2 个发声应用滑块", Keywords = "常驻 应用音量 混音器 滑块 主面板 inline mixer volume yyyl", Page = ControlCenterPage.Settings },
            new ControlCenterSearchSettingItem { Title = "板载 DPI 档位快捷切换与自定义档位", Subtitle = "设置 / 设备 · 自定义 1–6 个快捷 DPI 档位与实时同步", Keywords = "dpi 灵敏度 档位 鼠标切换 自定义 3档 数量 同步 custom stages", Page = ControlCenterPage.Settings },
            new ControlCenterSearchSettingItem { Title = "记住上次电量与刷新频率", Subtitle = "设置 · 休眠缓存显示与后台轮询秒数", Keywords = "记住 缓存 休眠 离线 刷新 轮询 间隔 cache remember interval", Page = ControlCenterPage.Settings },
            new ControlCenterSearchSettingItem { Title = "检查更新与包含测试版更新", Subtitle = "设置 · 在线检查更新、开启包含测试版更新与网盘下载", Keywords = "更新 版本 测试版 beta 包含测试版更新 提醒测试版更新 检查更新 正式版 网盘 夸克 百度 uc 迅雷 xunlei update download gx", Page = ControlCenterPage.Settings },
            new ControlCenterSearchSettingItem { Title = "托盘弹窗布局与字号", Subtitle = "外观 · 紧凑/网格布局与大字号辅助模式", Keywords = "布局 紧凑 网格 列表 字号 大字体 layout grid font", Page = ControlCenterPage.Appearance },
            new ControlCenterSearchSettingItem { Title = "设备总览与电量续航趋势", Subtitle = "设备 · 24 小时 / 7 天曲线与设备改名", Keywords = "设备 电量 趋势 续航 改名 名称 鼠标 键盘 耳机 手柄 device sb", Page = ControlCenterPage.Devices },
            new ControlCenterSearchSettingItem { Title = "诊断日志与外设适配资料导出", Subtitle = "诊断与反馈 · 脱敏 HID 报告与读取器健康状态", Keywords = "诊断 日志 导出 hid 适配资料 读取器 diagnostics zd", Page = ControlCenterPage.Diagnostics },
            new ControlCenterSearchSettingItem { Title = "申请新设备适配 / 反馈问题", Subtitle = "诊断与反馈 · 一键附带脱敏外设资料提交反馈", Keywords = "反馈 问题 申请适配 不支持 新设备 bug feedback fk", Page = ControlCenterPage.Diagnostics, OpenFeedback = true }
        };

        internal static List<ControlCenterSearchSettingItem> Search(string query, int maxResults = 6) {
            var results = new List<ControlCenterSearchSettingItem>();
            string trimmed = (query ?? "").Trim();
            if (trimmed.Length == 0) {
                int take = Math.Min(maxResults, 5);
                for (int i = 0; i < take && i < Items.Length; i++) results.Add(Items[i]);
                return results;
            }
            string lower = trimmed.ToLowerInvariant();
            string[] tokens = lower.Split(new[] { ' ', '\t', '　' }, StringSplitOptions.RemoveEmptyEntries);
            var scored = new List<KeyValuePair<int, ControlCenterSearchSettingItem>>();
            for (int i = 0; i < Items.Length; i++) {
                var item = Items[i];
                string t = (item.Title ?? "").ToLowerInvariant();
                string s = (item.Subtitle ?? "").ToLowerInvariant();
                string k = (item.Keywords ?? "").ToLowerInvariant();
                string combined = t + " " + s + " " + k;
                int total = 0;
                bool allMatch = true;
                for (int j = 0; j < tokens.Length; j++) {
                    string tok = tokens[j];
                    int score = ScoreToken(tok, t, s, k, combined);
                    if (score <= 0) { allMatch = false; break; }
                    total += score;
                }
                if (allMatch && total > 0) scored.Add(new KeyValuePair<int, ControlCenterSearchSettingItem>(total, item));
            }
            scored.Sort(delegate(KeyValuePair<int, ControlCenterSearchSettingItem> a, KeyValuePair<int, ControlCenterSearchSettingItem> b) {
                return b.Key.CompareTo(a.Key);
            });
            for (int i = 0; i < scored.Count && results.Count < maxResults; i++) results.Add(scored[i].Value);
            return results;
        }

        static int ScoreToken(string tok, string title, string subtitle, string keywords, string combined) {
            if (title.StartsWith(tok, StringComparison.Ordinal)) return 120;
            if (title.IndexOf(tok, StringComparison.Ordinal) >= 0) return 90;
            if (keywords.IndexOf(tok, StringComparison.Ordinal) >= 0) return 70;
            if (subtitle.IndexOf(tok, StringComparison.Ordinal) >= 0) return 55;
            if (tok.Length >= 2 && IsSubsequence(tok, title)) return 45;
            if (tok.Length >= 2 && IsSubsequence(tok, combined)) return 25;
            return 0;
        }

        static bool IsSubsequence(string needle, string haystack) {
            int ni = 0;
            for (int hi = 0; hi < haystack.Length && ni < needle.Length; hi++) {
                if (haystack[hi] == needle[ni]) ni++;
            }
            return ni == needle.Length;
        }
    }

    internal sealed class ControlCenterController : IDisposable {
        readonly TrayContext owner;
        readonly Action<string> copyText;
        readonly Action<string> openLink;
        ControlCenterForm active;
        bool disposed;

        internal ControlCenterController(TrayContext owner, Action<string> copyText = null, Action<string> openLink = null) {
            this.owner = owner;
            this.copyText = copyText ?? ControlCenterTokens.SafeCopyToClipboard;
            this.openLink = openLink ?? ControlCenterTokens.SafeOpenWebUrl;
        }

        internal bool IsOpen { get { return !disposed && active != null && !active.IsDisposed; } }
        internal ControlCenterForm ActiveForm { get { return IsOpen ? active : null; } }

        internal void Show(ControlCenterPage page = ControlCenterPage.Devices) {
            if (disposed) return;
            if (active != null && !active.IsDisposed) {
                active.SelectPage(page);
                DialogVisibility.RestoreAndActivate(active);
                return;
            }
            var form = new ControlCenterForm(owner, page, copyText, openLink);
            form.FormClosed += delegate {
                if (active == form) active = null;
            };
            active = form;
            form.Show();
            DialogVisibility.RestoreAndActivate(form);
        }

        internal void Activate() {
            if (IsOpen) DialogVisibility.RestoreAndActivate(active);
        }

        internal void NotifyDataChanged() {
            if (IsOpen) active.RefreshData();
        }

        internal void NotifyThemeChanged() {
            if (IsOpen) active.RefreshTheme();
        }

        internal void CloseAndDispose() {
            var form = active;
            active = null;
            if (form != null && !form.IsDisposed) {
                form.Close();
                if (!form.IsDisposed) form.Dispose();
            }
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            CloseAndDispose();
        }
    }

    // Rounded Fluent/Linear surface card without jagged Region clipping or AntiAlias edge artifacts.
    internal sealed class ControlCenterCard : Panel {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly float dpi;
        internal Color? AccentBorderColor { get; set; }

        internal ControlCenterCard(ThemePalette palette, bool dark, Padding padding, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            int rim = ControlCenterTokens.Px(2, this.dpi);
            Padding = new Padding(padding.Left + rim, padding.Top + rim, padding.Right + rim, padding.Bottom + rim);
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
            ForeColor = palette.Foreground;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e) {
            // Paint entire background cleanly inside OnPaint using g.Clear() first to avoid GDI+ AntiAlias edge bleed.
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color outerBg = ControlCenterTokens.OpaqueHostColor(this, palette.WindowBackground);
            g.Clear(outerBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float lw = Width / scale, lh = Height / scale;

                var rect = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                Color fill = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
                CompactRenderer.Fill(g, rect, fill, ControlCenterTokens.RadiusCard);

                if (!VisualDesign.HighContrast && AccentBorderColor.HasValue) {
                    using (var rimPen = new Pen(Color.FromArgb(dark ? 68 : 48, AccentBorderColor.Value), 1f)) {
                        g.DrawLine(rimPen, rect.Left + ControlCenterTokens.RadiusCard, rect.Top + 1f, rect.Right - ControlCenterTokens.RadiusCard, rect.Top + 1f);
                    }
                } else if (!VisualDesign.HighContrast && dark) {
                    using (var rimPen = new Pen(Color.FromArgb(22, 255, 255, 255), 1f)) {
                        g.DrawLine(rimPen, rect.Left + ControlCenterTokens.RadiusCard, rect.Top + 1f, rect.Right - ControlCenterTokens.RadiusCard, rect.Top + 1f);
                    }
                }

                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, ControlCenterTokens.RadiusCard)) {
                    if (VisualDesign.HighContrast || rect.Height < 8f) {
                        Color solid = VisualDesign.HighContrast ? palette.Foreground : palette.Border;
                        using (var pen = new Pen(solid, 1f)) g.DrawPath(pen, path);
                    } else {
                        Color baseBorder = AccentBorderColor.HasValue ? AccentBorderColor.Value : palette.Border;
                        Color topBorder = AccentBorderColor.HasValue
                            ? Color.FromArgb(dark ? 172 : 182, baseBorder)
                            : (dark ? ThemePalette.Blend(baseBorder, Color.White, 34) : Color.FromArgb(165, baseBorder));
                        Color botBorder = AccentBorderColor.HasValue
                            ? Color.FromArgb(dark ? 102 : 118, baseBorder)
                            : Color.FromArgb(dark ? 155 : 120, baseBorder);
                        using (var grad = new LinearGradientBrush(rect, topBorder, botBorder, LinearGradientMode.Vertical))
                        using (var pen = new Pen(grad, 1f)) {
                            g.DrawPath(pen, path);
                        }
                    }
                }
            } finally { g.Restore(st); }
        }
    }

    internal enum ControlCenterButtonVariant { Secondary, Primary, Danger, Quiet, Segment }

    internal sealed class ControlCenterButton : Control {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly ControlCenterButtonVariant variant;
        readonly string symbolName;
        readonly Font labelFont;
        readonly float dpi;
        readonly SpringChannel hoverT = new SpringChannel(0f, SpringParams.Gentle);
        object motionHandle;
        bool hovered, pressed;
        // Segment variant: the button paints its slice of a shared connected frame (see CreateTaskbarOffsetStepper).
        internal Control FrameOwner;
        internal bool SegmentLast;
        internal bool StaticText;

        internal void MakeStatic() {
            StaticText = true;
            TabStop = false;
            Cursor = Cursors.Default;
            AccessibleRole = AccessibleRole.StaticText;
        }

        internal ControlCenterButton(string text, ThemePalette palette, bool dark, Font font, ControlCenterButtonVariant variant = ControlCenterButtonVariant.Secondary, string symbolName = null, float dpi = 1f) {
            Text = text ?? "";
            this.palette = palette;
            this.dark = dark;
            this.variant = variant;
            this.symbolName = symbolName;
            this.labelFont = font;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleName = Text;
            AccessibleRole = AccessibleRole.PushButton;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;

            var measured = TextRenderer.MeasureText(Text, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int iconSpace = String.IsNullOrEmpty(symbolName) ? 0 : ControlCenterTokens.Px(18, this.dpi);
            Size = new Size(Math.Max(ControlCenterTokens.Px(68, this.dpi), measured.Width + iconSpace + ControlCenterTokens.Px(24, this.dpi)), ControlCenterTokens.Px(ControlCenterTokens.ButtonHeight, this.dpi));
        }

        void Trigger() {
            if (!Enabled || StaticText || IsDisposed || Disposing) return;
            OnClick(EventArgs.Empty);
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = hoverT.Step(dt);
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        protected override void OnMouseEnter(EventArgs e) {
            hovered = !StaticText;
            hoverT.SetTarget(hovered ? 1f : 0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!hoverT.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseEnter(e);
        }
        protected override void OnMouseLeave(EventArgs e) {
            hovered = false; pressed = false;
            hoverT.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!hoverT.Settled) EnsureMotion();
            Invalidate();
            base.OnMouseLeave(e);
        }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left && Enabled && !StaticText) { pressed = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) {
            bool fire = e.Button == MouseButtons.Left && pressed && Enabled && ClientRectangle.Contains(e.Location);
            if (e.Button == MouseButtons.Left) {
                pressed = false;
                Invalidate();
            }
            base.OnMouseUp(e);
            if (fire) Trigger();
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { pressed = false; Invalidate(); base.OnLostFocus(e); }
        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; Trigger(); }
            base.OnKeyDown(e);
        }

        float LabelLogicalPx(float scale) {
            if (labelFont.Unit == GraphicsUnit.Pixel) return labelFont.Size / scale;
            return labelFont.SizeInPoints * 1.33f;
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            g.Clear(hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 4f || lh <= 4f) return;
                float labelPx = LabelLogicalPx(scale);

                if (variant == ControlCenterButtonVariant.Segment) { PaintSegment(g, scale, lw, lh, labelPx); return; }
                if (variant == ControlCenterButtonVariant.Quiet) { PaintQuiet(g, hostBg, lw, lh, labelPx); return; }
                var rect = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                if (pressed && Enabled && !StaticText && SharedMotionDriver.MotionEnabled) {
                    g.TranslateTransform(0f, 0.7f);
                }
                float ht = pressed ? 1f : Math.Max(0f, Math.Min(1f, hoverT.Value));
                Color fill, fg, border;
                if (VisualDesign.HighContrast) {
                    fill = pressed || hovered ? SystemColors.Highlight : SystemColors.Window;
                    fg = !Enabled ? SystemColors.GrayText : (pressed || hovered ? SystemColors.HighlightText : SystemColors.WindowText);
                    border = SystemColors.WindowText;
                } else if (variant == ControlCenterButtonVariant.Primary) {
                    fill = !Enabled ? palette.Track : palette.Selected;
                    fg = !Enabled ? palette.Muted : palette.SelectedForeground;
                    border = fill;
                    if (Enabled && (hovered || pressed || ht > 0.01f)) {
                        var ov = palette.Interaction(pressed);
                        int a = (int)Math.Round(ov.A * ht);
                        if (a > 0) fill = ThemePalette.Blend(fill, ov, a);
                    }
                } else if (variant == ControlCenterButtonVariant.Danger) {
                    Color red = ThemePalette.LevelColor(10, dark);
                    fill = !Enabled ? palette.Card : (pressed ? Color.FromArgb(dark ? 42 : 28, red) : ht > 0.01f ? Color.FromArgb((int)Math.Round((dark ? 28 : 18) * ht), red) : palette.Card);
                    fg = !Enabled ? palette.Muted : red;
                    border = !Enabled ? palette.Border : Color.FromArgb(dark ? 95 : 85, red);
                } else {
                    fill = !Enabled ? palette.Card : palette.RaisedSurface;
                    fg = !Enabled ? palette.Muted : palette.Foreground;
                    border = palette.Border;
                    if (Enabled && (hovered || pressed || ht > 0.01f)) {
                        var ov = palette.Interaction(pressed);
                        int a = (int)Math.Round(ov.A * ht);
                        if (a > 0) fill = ThemePalette.Blend(fill, ov, a);
                    }
                }

                CompactRenderer.Fill(g, rect, fill, ControlCenterTokens.RadiusControl);
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, ControlCenterTokens.RadiusControl))
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, path);

                if (!String.IsNullOrEmpty(symbolName)) {
                    var textSize = TextRenderer.MeasureText(Text, labelFont, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    float totalW = 13f + 6f + textSize.Width / scale;
                    float sx = Math.Max(8f, (lw - totalW) / 2f);
                    CompactRenderer.DrawSymbol(g, symbolName, new RectangleF(sx, (lh - 13f) / 2f, 13f, 13f), fg);
                    CompactRenderer.DrawLabel(g, Text, new RectangleF(sx + 18f, 0, Math.Max(20f, lw - sx - 24f), lh), labelPx, variant == ControlCenterButtonVariant.Primary, fg, StringAlignment.Near);
                } else {
                    CompactRenderer.DrawLabel(g, Text, new RectangleF(6, 0, lw - 12, lh), labelPx, variant == ControlCenterButtonVariant.Primary, fg, StringAlignment.Center);
                }

                if (Focused && ShowFocusCues) {
                    CompactRenderer.Outline(g, rect, palette.Accent, 1f);
                }
            } finally { g.Restore(st); }
        }

        void PaintSegment(Graphics g, float scale, float lw, float lh, float labelPx) {
            Control frame = FrameOwner ?? Parent;
            Color outer = ControlCenterTokens.OpaqueHostColor(frame ?? this, BackColor);
            g.Clear(outer);
            bool hc = VisualDesign.HighContrast;
            bool active = Enabled && !StaticText && (hovered || pressed);
            Color fill = hc ? SystemColors.Window : palette.RaisedSurface;
            Color border = hc ? SystemColors.WindowText : palette.Border;
            var shape = new RectangleF(-Left / scale + 0.5f, -Top / scale + 0.5f, (frame == null ? Width : frame.Width) / scale - 1f, (frame == null ? Height : frame.Height) / scale - 1f);
            if (shape.Width <= 2f || shape.Height <= 2f) return;
            using (var path = VisualDesign.RoundRect(shape.X, shape.Y, shape.Width, shape.Height, ControlCenterTokens.RadiusControl)) {
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                if (active) {
                    var state = g.Save();
                    g.SetClip(path, CombineMode.Intersect);
                    Color ov = hc ? SystemColors.Highlight : ThemePalette.Blend(fill, palette.Interaction(pressed), palette.Interaction(pressed).A);
                    using (var b = new SolidBrush(ov)) g.FillRectangle(b, 0, 0, lw, lh);
                    g.Restore(state);
                }
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, path);
            }
            if (!SegmentLast) {
                using (var pen = new Pen(hc ? SystemColors.WindowText : Color.FromArgb(150, palette.Border), 1f)) g.DrawLine(pen, lw - 0.5f, 6f, lw - 0.5f, lh - 6f);
            }
            Color fg = hc ? (!Enabled ? SystemColors.GrayText : (active ? SystemColors.HighlightText : SystemColors.WindowText))
                : (!Enabled ? Color.FromArgb(125, palette.Muted) : palette.Foreground);
            CompactRenderer.DrawLabel(g, Text, new RectangleF(4, 0, Math.Max(10f, lw - 8f), lh), labelPx, false, fg, StringAlignment.Center);
            if (Focused && ShowFocusCues && !StaticText) CompactRenderer.Outline(g, new RectangleF(2.5f, 2.5f, lw - 5f, lh - 5f), hc ? SystemColors.Highlight : palette.Accent, 1f);
        }

        void PaintQuiet(Graphics g, Color hostBg, float lw, float lh, float labelPx) {
            if (lw <= 6f || lh <= 8f) return;
            bool hc = VisualDesign.HighContrast;
            bool active = Enabled && (hovered || pressed);
            var rect = new RectangleF(1f, 3f, lw - 2f, lh - 6f);
            if (active) {
                if (hc) CompactRenderer.Fill(g, rect, SystemColors.Highlight, ControlCenterTokens.RadiusControl);
                else CompactRenderer.Fill(g, rect, palette.Interaction(pressed), ControlCenterTokens.RadiusControl);
            }
            Color fg = hc ? (!Enabled ? SystemColors.GrayText : (active ? SystemColors.HighlightText : SystemColors.WindowText))
                : (!Enabled ? Color.FromArgb(125, palette.Muted) : palette.Foreground);
            CompactRenderer.DrawLabel(g, Text, new RectangleF(4, 0, Math.Max(10f, lw - 8f), lh), labelPx, false, fg, StringAlignment.Center);
            if (Focused && ShowFocusCues) CompactRenderer.Outline(g, rect, hc ? SystemColors.Highlight : palette.Accent, 1f);
        }
    }

    internal enum ControlCenterBadgeTone { Muted, Positive, Accent }

    internal class BufferedPanel : Panel {
        internal BufferedPanel() {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }
    }

    internal sealed class SurfacePanel : BufferedPanel {
        internal Color? SurfaceColor { get; set; }
    }

    internal sealed class ControlCenterBadge : Control {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly ControlCenterBadgeTone tone;
        readonly bool showDot;
        readonly bool plain;
        readonly float fontPx;
        readonly float measuredTextWidth;
        readonly float dpi;
        internal Color? SurfaceColor;

        internal ControlCenterBadge(string text, ThemePalette palette, bool dark, Font font, ControlCenterBadgeTone tone, bool showDot = false, bool plain = false, float dpi = 1f) {
            Text = text ?? "";
            this.palette = palette;
            this.dark = dark;
            this.tone = tone;
            this.plain = plain;
            this.showDot = showDot && !plain;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.fontPx = plain ? (VisualDesign.LargeFont ? 13f : 12f) : (VisualDesign.LargeFont ? 12f : 11f);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;

            bool bold = tone != ControlCenterBadgeTone.Muted;
            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp))
            using (var measureFont = new Font("Microsoft YaHei UI", fontPx, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces }) {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                measuredTextWidth = (float)Math.Ceiling(g.MeasureString(Text, measureFont, Int32.MaxValue, sf).Width) + 2f;
            }
            float dotBlock = this.showDot ? 11f : 0f;
            int padX = 11;
            int logicalH = VisualDesign.LargeFont ? 24 : 22;
            int logicalW = plain
                ? (int)Math.Ceiling(measuredTextWidth) + 2
                : Math.Max(52, (int)Math.Ceiling(measuredTextWidth + dotBlock) + padX * 2);
            Size = ControlCenterTokens.Sz(logicalW, logicalH, this.dpi);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = SurfaceColor.HasValue && SurfaceColor.Value.A == 255 ? SurfaceColor.Value : ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            g.Clear(hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 4f || lh <= 4f) return;

                var rect = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                Color fill, fg, dotColor;
                if (VisualDesign.HighContrast) {
                    fill = SystemColors.Window;
                    fg = SystemColors.WindowText;
                    dotColor = SystemColors.Highlight;
                } else if (tone == ControlCenterBadgeTone.Positive) {
                    dotColor = ThemePalette.LevelColor(90, dark);
                    fill = Color.FromArgb(dark ? 34 : 26, dotColor);
                    fg = dark ? Color.FromArgb(148, 232, 184) : Color.FromArgb(20, 118, 68);
                } else if (tone == ControlCenterBadgeTone.Accent) {
                    dotColor = ThemePalette.LevelColor(40, dark);
                    fill = Color.FromArgb(dark ? 32 : 24, dotColor);
                    fg = dark ? Color.FromArgb(245, 206, 128) : Color.FromArgb(148, 92, 12);
                } else {
                    dotColor = palette.Muted;
                    fill = palette.RaisedSurface;
                    fg = palette.Muted;
                }

                if (plain) {
                    // Pure typography: weight and colour carry the state, no pill and no dot.
                    if (!VisualDesign.HighContrast && tone == ControlCenterBadgeTone.Muted) fg = ControlCenterTokens.SecondaryText(palette, dark);
                    bool plainBold = tone != ControlCenterBadgeTone.Muted;
                    using (var plainFont = new Font("Microsoft YaHei UI", fontPx, plainBold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var plainBrush = new SolidBrush(fg))
                    using (var plainFormat = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
                        g.DrawString(Text, plainFont, plainBrush, new RectangleF(0f, 0f, Math.Max(16f, lw), lh), plainFormat);
                    }
                    return;
                }
                CompactRenderer.Fill(g, rect, fill, rect.Height / 2f);
                if (VisualDesign.HighContrast) {
                    using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, rect.Height / 2f))
                    using (var pen = new Pen(SystemColors.WindowText, 1f)) g.DrawPath(pen, path);
                }

                bool bold = tone != ControlCenterBadgeTone.Muted;
                float dotSize = 6f;
                float gap = 5f;
                float contentW = (showDot ? dotSize + gap : 0f) + measuredTextWidth;
                float startX = Math.Max(6f, (lw - contentW) / 2f);
                if (showDot) {
                    using (var b = new SolidBrush(dotColor)) g.FillEllipse(b, startX, (lh - dotSize) / 2f, dotSize, dotSize);
                    startX += dotSize + gap;
                }
                using (var drawFont = new Font("Microsoft YaHei UI", fontPx, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
                using (var brush = new SolidBrush(fg))
                using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
                    g.DrawString(Text, drawFont, brush, new RectangleF(startX, 0f, Math.Max(16f, lw - startX - 4f), lh), sf);
                }
            } finally { g.Restore(st); }
        }
    }

    // Hybrid Fluent owner-drawn rounded TextBox container wrapping a borderless native TextBox for full IME/accessibility.
    internal sealed class ControlCenterTextBox : Panel {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly TextBox inner;
        readonly float dpi;
        bool hovered, focused;

        internal event EventHandler Committed;

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        const int WM_LBUTTONDOWN = 0x0201;
        const int MK_LBUTTON = 0x0001;

        bool committingOnEnter;

        internal ControlCenterTextBox(string initialText, ThemePalette palette, bool dark, Font font, int width = 196, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            Size = ControlCenterTokens.Sz(width, 32, this.dpi);
            BackColor = palette.Card;
            Cursor = Cursors.IBeam;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            inner = new TextBox {
                BorderStyle = BorderStyle.None,
                Text = initialText ?? "",
                Font = font,
                ShortcutsEnabled = true,
                BackColor = FieldFill(false),
                ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : palette.Foreground,
                Location = new Point(ControlCenterTokens.Px(10, this.dpi), ControlCenterTokens.Px(7, this.dpi)),
                Width = Math.Max(ControlCenterTokens.Px(40, this.dpi), Width - ControlCenterTokens.Px(20, this.dpi))
            };
            inner.GotFocus += delegate {
                if (IsDisposed || Disposing || inner.IsDisposed || inner.Disposing) return;
                focused = true; SyncInnerBack(); Invalidate();
            };
            inner.LostFocus += delegate {
                focused = false;
                if (IsDisposed || Disposing || inner.IsDisposed || inner.Disposing) return;
                SyncInnerBack();
                Invalidate();
                if (!committingOnEnter && Committed != null) Committed(this, EventArgs.Empty);
            };
            inner.MouseEnter += delegate { hovered = true; Invalidate(); };
            inner.MouseLeave += delegate { hovered = false; Invalidate(); };
            inner.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Control && e.KeyCode == Keys.A) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    inner.SelectAll();
                    return;
                }
                if (e.KeyCode == Keys.Enter) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    if (IsDisposed || Disposing || inner.IsDisposed || inner.Disposing) return;
                    if (Committed != null) {
                        committingOnEnter = true;
                        try { Committed(this, EventArgs.Empty); }
                        finally { committingOnEnter = false; }
                    }
                }
            };
            Controls.Add(inner);
            Resize += delegate { PositionInner(); };
            MouseEnter += delegate { hovered = true; Invalidate(); };
            MouseLeave += delegate { hovered = false; Invalidate(); };
            PositionInner();
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (!IsDisposed && !Disposing && !inner.IsDisposed && !inner.Disposing) {
                inner.Focus();
                if (!IsDisposed && !Disposing && !inner.IsDisposed && !inner.Disposing && e.Button == MouseButtons.Left && inner.IsHandleCreated) {
                    int ix = Math.Max(0, Math.Min(Math.Max(0, inner.ClientSize.Width - 1), e.X - inner.Left));
                    int iy = Math.Max(0, Math.Min(Math.Max(0, inner.ClientSize.Height - 1), e.Y - inner.Top));
                    IntPtr lParam = (IntPtr)((iy << 16) | (ix & 0xFFFF));
                    SendMessage(inner.Handle, WM_LBUTTONDOWN, (IntPtr)MK_LBUTTON, lParam);
                }
            }
        }

        Color FieldFill(bool isFocused) {
            if (VisualDesign.HighContrast) return SystemColors.Window;
            if (dark) return isFocused ? ThemePalette.Blend(palette.RaisedSurface, Color.White, 10) : palette.RaisedSurface;
            return Color.White;
        }

        void SyncInnerBack() {
            if (IsDisposed || Disposing || inner == null || inner.IsDisposed || inner.Disposing) return;
            Color c = FieldFill(focused);
            if (inner.BackColor != c) inner.BackColor = c;
        }

        internal string ValueText { get { return inner.Text; } }
        internal TextBox InnerBox { get { return inner; } }

        void PositionInner() {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            int padX = ControlCenterTokens.Px(11, scale);
            int ih = Math.Max(ControlCenterTokens.Px(14, scale), inner.PreferredHeight);
            int y = Math.Max(ControlCenterTokens.Px(4, scale), (Height - ih) / 2);
            inner.SetBounds(padX, y, Math.Max(ControlCenterTokens.Px(40, scale), Width - padX * 2), ih);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            g.Clear(hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 4f || lh <= 4f) return;

                var rect = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                Color fill = FieldFill(focused);
                CompactRenderer.Fill(g, rect, fill, ControlCenterTokens.RadiusControl);

                Color border = VisualDesign.HighContrast
                    ? (focused ? SystemColors.Highlight : SystemColors.WindowText)
                    : (focused ? palette.Selected : hovered ? palette.Muted : Color.FromArgb(dark ? 190 : 180, palette.Border));
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, ControlCenterTokens.RadiusControl))
                using (var pen = new Pen(border, focused ? 1.4f : 1f)) g.DrawPath(pen, path);

                // Fluent bottom accent bar when focused
                if (focused && !VisualDesign.HighContrast) {
                    using (var accentPen = new Pen(palette.Selected, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawLine(accentPen, rect.Left + 5f, rect.Bottom - 0.5f, rect.Right - 5f, rect.Bottom - 0.5f);
                    }
                }
            } finally { g.Restore(st); }
        }
    }

    internal sealed class ControlCenterToggle : Control {
        bool isChecked, hovered, pressed;
        ThemePalette palette;
        bool dark;
        readonly float dpi;
        readonly SpringChannel knobPos = new SpringChannel(0f, SpringParams.Snappy);
        readonly SpringChannel knobSquish = new SpringChannel(0f, SpringParams.Snappy);
        object motionHandle;

        internal event EventHandler Toggled;

        internal ControlCenterToggle(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleRole = AccessibleRole.CheckButton;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor | ControlStyles.StandardDoubleClick, false);
            Size = ControlCenterTokens.Sz(40, 22, this.dpi);
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool a1 = knobPos.Step(dt);
                bool a2 = knobSquish.Step(dt);
                Invalidate();
                bool keep = a1 || a2;
                if (!keep) motionHandle = null;
                return keep;
            });
        }

        internal bool Checked {
            get { return isChecked; }
            set {
                if (isChecked == value) return;
                isChecked = value;
                bool animate = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                knobPos.SetTarget(isChecked ? 1f : 0f, animate);
                if (!knobPos.Settled) EnsureMotion();
                Invalidate();
            }
        }

        internal void ApplyTheme(ThemePalette next, bool isDark, Color surface) {
            palette = next;
            dark = isDark;
            BackColor = VisualDesign.HighContrast ? SystemColors.Window : surface;
            Invalidate();
        }

        void Flip() {
            if (!Enabled) return;
            isChecked = !isChecked;
            bool animate = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
            knobPos.SetTarget(isChecked ? 1f : 0f, animate);
            knobSquish.SetTarget(0f, animate);
            if (!knobPos.Settled || !knobSquish.Settled) EnsureMotion();
            Invalidate();
            if (Toggled != null) Toggled(this, EventArgs.Empty);
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Flip(); }
        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) {
            hovered = false; pressed = false;
            knobSquish.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!knobSquish.Settled) EnsureMotion();
            Invalidate(); base.OnMouseLeave(e);
        }
        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && Enabled) {
                pressed = true;
                knobSquish.SetTarget(1f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                if (!knobSquish.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) {
            pressed = false;
            knobSquish.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!knobSquish.Settled) EnsureMotion();
            Invalidate(); base.OnMouseUp(e);
        }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { pressed = false; knobSquish.Snap(0f); Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; Flip(); }
            base.OnKeyDown(e);
        }
        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            g.Clear(hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 4f || lh <= 4f) return;
                var rect = new RectangleF(1, 1, Math.Max(12, lw - 2), Math.Max(12, lh - 2));
                float radius = rect.Height / 2f;
                float rawT = knobPos.Value;
                float colorT = Math.Max(0f, Math.Min(1f, rawT));
                Color track = !Enabled
                    ? palette.Track
                    : (VisualDesign.HighContrast ? (isChecked ? palette.Selected : palette.Track) : SharedMotionDriver.LerpColor(palette.Track, palette.Selected, colorT));
                if (Enabled && (hovered || pressed) && !VisualDesign.HighContrast) {
                    var overlay = palette.Interaction(pressed);
                    track = ThemePalette.Blend(track, overlay, overlay.A);
                }
                CompactRenderer.Fill(g, rect, track, radius);
                if (VisualDesign.HighContrast) {
                    using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                    using (var pen = new Pen(palette.Foreground, 1)) g.DrawPath(pen, path);
                }
                float inset = 3f;
                float knobSize = Math.Max(6f, rect.Height - inset * 2f);
                float stretch = Math.Max(0f, Math.Min(4f, knobSquish.Value * 3.4f));
                float knobW = knobSize + stretch;
                float travel = Math.Max(0f, (rect.Width - inset * 2f) - knobW);
                float clampedPos = Math.Max(-0.04f, Math.Min(1.04f, rawT));
                float knobX = Math.Max(rect.X + 1.5f, Math.Min(rect.Right - knobW - 1.5f, rect.X + inset + travel * clampedPos));
                var knob = new RectangleF(knobX, rect.Y + inset, knobW, knobSize);
                Color offKnob = VisualDesign.HighContrast ? palette.Foreground : dark ? palette.Muted : Color.White;
                Color knobColor = !Enabled ? palette.Muted : (VisualDesign.HighContrast ? (isChecked ? palette.SelectedForeground : offKnob) : SharedMotionDriver.LerpColor(offKnob, palette.SelectedForeground, colorT));
                CompactRenderer.Fill(g, knob, knobColor, knobSize / 2f);
                if (Enabled && colorT < 0.5f && !dark && !VisualDesign.HighContrast) {
                    using (var kp = VisualDesign.RoundRect(knob.X, knob.Y, knob.Width, knob.Height, knobSize / 2f))
                    using (var pen = new Pen(Color.FromArgb((int)Math.Round(255 * (1f - colorT * 2f)), palette.Border), 1)) g.DrawPath(pen, kp);
                }
                if (Focused && ShowFocusCues) {
                    var focusRect = new RectangleF(0.5f, 0.5f, Math.Max(2f, lw - 1f), Math.Max(2f, lh - 1f));
                    CompactRenderer.Outline(g, focusRect, palette.Accent, 1);
                }
            } finally { g.Restore(st); }
        }
    }

    // Semantic Fluent/Linear navigation sidebar (188px wide) with brand header, icon+label rows, and live status dots.
    internal sealed class ControlCenterRail : Control {
        sealed class RailItem {
            internal ControlCenterPage Page;
            internal string Label;
            internal string Icon;
            internal bool Bottom;
            internal Rectangle Bounds;
        }

        readonly List<RailItem> items = new List<RailItem>();
        ThemePalette palette;
        bool dark;
        float dpi = 1f;
        ControlCenterPage selected = ControlCenterPage.Devices;
        int hovered = -1;
        readonly SpringChannel indicatorY = new SpringChannel(0f, SpringParams.Snappy);
        bool indicatorSeeded;
        object motionHandle;
        SupporterBadgeInfo activeSupporterBadge;

        internal SupporterBadgeInfo ActiveSupporterBadge {
            get { return activeSupporterBadge; }
            set {
                bool same = (activeSupporterBadge == null && value == null)
                    || (activeSupporterBadge != null && value != null
                        && activeSupporterBadge.Nickname == value.Nickname
                        && activeSupporterBadge.BadgeStyle == value.BadgeStyle
                        && activeSupporterBadge.TierCode == value.TierCode);
                if (same) return;
                activeSupporterBadge = value;
                Invalidate();
            }
        }

        internal event EventHandler<ControlCenterPage> PageSelected;

        internal ControlCenterRail(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Width = ControlCenterTokens.Px(ControlCenterTokens.SidebarWidth, this.dpi);
            Dock = DockStyle.Left;
            AccessibleName = "控制中心导航";
            AccessibleRole = AccessibleRole.List;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            items.Add(new RailItem { Page = ControlCenterPage.Devices, Label = Localization.T("nav.devices", "设备"), Icon = "devices", Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Appearance, Label = Localization.T("nav.appearance", "外观"), Icon = "look", Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Placement, Label = Localization.T("nav.placement", "显示位置"), Icon = "place", Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.DesktopPlugins, Label = Localization.T("nav.plugins", "桌面插件"), Icon = "plugins", Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Reminders, Label = Localization.T("nav.alerts", "提醒"), Icon = "remind", Bottom = false });
            items.Add(new RailItem { Page = ControlCenterPage.Diagnostics, Label = Localization.T("nav.diagnostics", "诊断与反馈"), Icon = "diag", Bottom = true });
            items.Add(new RailItem { Page = ControlCenterPage.Settings, Label = Localization.T("nav.settings", "设置"), Icon = "settings", Bottom = true });
            BackColor = palette.RailBackground;
        }

        internal void RefreshLocalizedLabels() {
            for (int i = 0; i < items.Count; i++) {
                var it = items[i];
                if (it.Page == ControlCenterPage.Devices) it.Label = Localization.T("nav.devices", "设备");
                else if (it.Page == ControlCenterPage.Appearance) it.Label = Localization.T("nav.appearance", "外观");
                else if (it.Page == ControlCenterPage.Placement) it.Label = Localization.T("nav.placement", "显示位置");
                else if (it.Page == ControlCenterPage.DesktopPlugins) it.Label = Localization.T("nav.plugins", "桌面插件");
                else if (it.Page == ControlCenterPage.Reminders) it.Label = Localization.T("nav.alerts", "提醒");
                else if (it.Page == ControlCenterPage.Diagnostics) it.Label = Localization.T("nav.diagnostics", "诊断与反馈");
                else if (it.Page == ControlCenterPage.Settings) it.Label = Localization.T("nav.settings", "设置");
            }
            Invalidate();
        }

        internal void ApplyDpi(float scale) {
            dpi = ControlCenterTokens.ScaleFor(null, scale);
            Width = ControlCenterTokens.Px(ControlCenterTokens.SidebarWidth, dpi);
            Invalidate();
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = indicatorY.Step(dt);
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        void SyncIndicatorTarget(bool allowMotion) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            LayoutItems(scale);
            int idx = items.FindIndex(delegate(RailItem it) { return it.Page == selected; });
            if (idx < 0) return;
            float targetCenterY = items[idx].Bounds.Y + items[idx].Bounds.Height / 2f;
            if (!indicatorSeeded || !allowMotion) {
                indicatorY.Snap(targetCenterY);
                indicatorSeeded = true;
            } else {
                indicatorY.SetTarget(targetCenterY, true);
                if (!indicatorY.Settled) EnsureMotion();
            }
        }

        internal ControlCenterPage SelectedPage {
            get { return selected; }
            set {
                if (selected == value) return;
                selected = value;
                SyncIndicatorTarget(SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                Invalidate();
            }
        }

        internal void ApplyTheme(ThemePalette next, bool isDark) {
            palette = next;
            dark = isDark;
            BackColor = palette.RailBackground;
            Invalidate();
        }

        void LayoutItems(float scale) {
            int lw = Math.Max(60, (int)Math.Round(Width / scale));
            int lh = Math.Max(80, (int)Math.Round(Height / scale));
            int padX = 12;
            int itemW = Math.Max(40, lw - padX * 2);
            int itemH = 38;
            int gap = 4;
            int yTop = 74;
            for (int i = 0; i < items.Count; i++) {
                if (!items[i].Bottom) {
                    items[i].Bounds = new Rectangle(padX, yTop, itemW, itemH);
                    yTop += itemH + gap;
                }
            }
            int bottomCount = 0;
            for (int i = 0; i < items.Count; i++) if (items[i].Bottom) bottomCount++;
            int yBot = Math.Max(yTop + 22, lh - 14 - bottomCount * itemH - Math.Max(0, bottomCount - 1) * gap);
            for (int i = 0; i < items.Count; i++) {
                if (items[i].Bottom) {
                    items[i].Bounds = new Rectangle(padX, yBot, itemW, itemH);
                    yBot += itemH + gap;
                }
            }
        }

        int HitIndex(Point p) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            LayoutItems(scale);
            var logical = new Point((int)Math.Round(p.X / scale), (int)Math.Round(p.Y / scale));
            for (int i = 0; i < items.Count; i++) if (items[i].Bounds.Contains(logical)) return i;
            return -1;
        }

        void SelectIndex(int index) {
            if (index < 0 || index >= items.Count) return;
            var next = items[index].Page;
            if (selected == next) return;
            selected = next;
            SyncIndicatorTarget(SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            Invalidate();
            if (PageSelected != null) PageSelected(this, next);
        }

        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }

        protected override bool IsInputKey(Keys keyData) {
            if (keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Home || keyData == Keys.End) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            int current = items.FindIndex(delegate(RailItem item) { return item.Page == selected; });
            if (e.KeyCode == Keys.Down) { e.Handled = true; SelectIndex((current + 1) % items.Count); }
            else if (e.KeyCode == Keys.Up) { e.Handled = true; SelectIndex((current - 1 + items.Count) % items.Count); }
            else if (e.KeyCode == Keys.Home) { e.Handled = true; SelectIndex(0); }
            else if (e.KeyCode == Keys.End) { e.Handled = true; SelectIndex(items.Count - 1); }
            base.OnKeyDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            int next = HitIndex(e.Location);
            if (next != hovered) {
                hovered = next;
                Cursor = hovered >= 0 ? NativeCursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) {
            hovered = -1;
            Cursor = Cursors.Default;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) {
                Focus();
                int idx = HitIndex(e.Location);
                if (idx >= 0) SelectIndex(idx);
            }
            base.OnMouseDown(e);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            LayoutItems(scale);
            var g = e.Graphics;
            g.Clear(palette.RailBackground);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;

                // Subtle inset hairline divider (avoids harsh full-bleed seam against fused Win11 titlebar)
                Color seamColor = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 22 : 16, palette.Foreground);
                using (var pen = new Pen(seamColor, 1f)) g.DrawLine(pen, lw - 1, 14, lw - 1, Math.Max(14, lh - 14));

                // Brand header (top-left logo + title + version chip)
                ControlCenterIconLoader.DrawBrandGlyph(g, new RectangleF(16, 18, 28, 28), dark);
                CompactRenderer.DrawLabel(g, "MyFinder", new RectangleF(52, 16, lw - 64, 18), 14f, true, palette.Foreground, StringAlignment.Near);
                string ver = AppRuntime.Version ?? "1.4";
                if (ver.Length > 14) ver = ver.Substring(0, 14);
                CompactRenderer.DrawLabel(g, "v" + ver, new RectangleF(52, 34, lw - 64, 14), 10.5f, false, palette.Muted, StringAlignment.Near);
                using (var div = new Pen(Color.FromArgb(dark ? 28 : 22, palette.Foreground), 1)) {
                    g.DrawLine(div, 16, 60, lw - 16, 60);
                }

                // Divider before bottom group
                int lastTopBottom = 74;
                int firstBottomY = -1;
                for (int i = 0; i < items.Count; i++) {
                    if (!items[i].Bottom && items[i].Bounds.Bottom > lastTopBottom) lastTopBottom = items[i].Bounds.Bottom;
                    if (items[i].Bottom && firstBottomY < 0) { firstBottomY = items[i].Bounds.Top - 10; }
                }
                if (activeSupporterBadge != null && firstBottomY - lastTopBottom >= 40) {
                    var badgeRect = new RectangleF(12f, firstBottomY - 32f, Math.Max(40f, lw - 24f), 24f);
                    Color accent = VisualDesign.HighContrast ? palette.SelectedForeground : activeSupporterBadge.AccentColor(dark);
                    Color tone = (!VisualDesign.HighContrast && activeSupporterBadge.IsFounder)
                        ? (dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(196, 132, 18))
                        : accent;
                    Color badgeFill = VisualDesign.HighContrast ? palette.Selected : ThemePalette.Blend(palette.RailBackground, tone, activeSupporterBadge.IsFounder ? (dark ? 30 : 20) : (dark ? 24 : 16));
                    Color badgeBorder = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(activeSupporterBadge.IsFounder ? (dark ? 165 : 135) : (dark ? 115 : 95), tone);
                    CompactRenderer.Fill(g, badgeRect, badgeFill, 9f);
                    using (var bp = VisualDesign.RoundRect(badgeRect.X + 0.5f, badgeRect.Y + 0.5f, badgeRect.Width - 1f, badgeRect.Height - 1f, 9f))
                    using (var bpen = new Pen(badgeBorder, activeSupporterBadge.IsFounder && !VisualDesign.HighContrast ? 1.2f : 1f)) {
                        g.DrawPath(bpen, bp);
                    }
                    CompactRenderer.DrawLabel(g, activeSupporterBadge.Glyph, new RectangleF(badgeRect.X + 7f, badgeRect.Y, 16f, badgeRect.Height), 11.5f, true, activeSupporterBadge.IsFounder && !VisualDesign.HighContrast ? tone : accent, StringAlignment.Center);
                    string labelText = activeSupporterBadge.RailText;
                    using (var bf = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                    using (var tb = new SolidBrush(VisualDesign.HighContrast ? palette.SelectedForeground : palette.Foreground)) {
                        g.DrawString(labelText, bf, tb, new RectangleF(badgeRect.X + 24f, badgeRect.Y, Math.Max(20f, badgeRect.Width - 30f), badgeRect.Height), sf);
                    }
                }
                if (firstBottomY > 0) {
                    using (var div = new Pen(Color.FromArgb(dark ? 28 : 22, palette.Foreground), 1)) {
                        g.DrawLine(div, 16, firstBottomY, lw - 16, firstBottomY);
                    }
                }

                int selIdx = -1;
                for (int i = 0; i < items.Count; i++) {
                    var item = items[i];
                    bool isSel = item.Page == selected;
                    if (isSel) selIdx = i;
                    bool isHov = i == hovered;
                    var rect = new RectangleF(item.Bounds.X, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height);
                    if (isSel) {
                        Color fill = VisualDesign.HighContrast ? palette.Selected : palette.RaisedSurface;
                        CompactRenderer.Fill(g, rect, fill, 7f);
                        if (!VisualDesign.HighContrast) {
                            using (var p = VisualDesign.RoundRect(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f, 7f))
                            using (var pen = new Pen(Color.FromArgb(dark ? 32 : 42, palette.Border), 1f)) g.DrawPath(pen, p);
                        }
                    } else if (isHov) {
                        Color hovFill = VisualDesign.HighContrast ? SystemColors.Highlight : Color.FromArgb(dark ? 14 : 12, palette.Foreground);
                        CompactRenderer.Fill(g, rect, hovFill, 7f);
                    }
                    if (isSel && Focused && ShowFocusCues) {
                        CompactRenderer.Outline(g, rect, palette.Accent, 1f);
                    }

                    Color fg = isSel
                        ? (VisualDesign.HighContrast ? palette.SelectedForeground : palette.Foreground)
                        : (isHov ? (VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Foreground) : palette.Muted);
                    DrawRailIcon(g, item.Icon, new RectangleF(rect.X + 12f, rect.Y + (rect.Height - 16f) / 2f, 16f, 16f), fg);
                    CompactRenderer.DrawLabel(g, item.Label, new RectangleF(rect.X + 36f, rect.Y, rect.Width - 44f, rect.Height), 13f, isSel, fg, StringAlignment.Near);
                }

                // WinUI 3 elastic sliding selection bar with subtle velocity-coupled vertical stretch
                if (selIdx >= 0) {
                    var selBounds = items[selIdx].Bounds;
                    float targetCy = selBounds.Y + selBounds.Height / 2f;
                    if (!indicatorSeeded) { indicatorY.Snap(targetCy); indicatorSeeded = true; }
                    else if (indicatorY.Settled && Math.Abs(indicatorY.Target - targetCy) > 0.5f) { indicatorY.Snap(targetCy); }
                    float cy = indicatorY.Value;
                    float stretch = SharedMotionDriver.MotionEnabled ? Math.Min(12f, Math.Abs(indicatorY.Velocity) * 0.011f) : 0f;
                    float barH = 16f + stretch;
                    var bar = new RectangleF(selBounds.X, cy - barH / 2f, 3f, barH);
                    CompactRenderer.Fill(g, bar, VisualDesign.HighContrast ? palette.SelectedForeground : palette.Accent, 1.5f);
                }
            } finally { g.Restore(st); }
        }

        static void DrawRailIcon(Graphics g, string kind, RectangleF r, Color color) {
            if (kind == "settings") {
                CompactRenderer.DrawSymbol(g, "settings", r, color);
                return;
            }
            using (var pen = new Pen(color, 1.5f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var brush = new SolidBrush(color)) {
                float x = r.X, y = r.Y, w = r.Width, h = r.Height;
                if (kind == "devices") {
                    using (var p = VisualDesign.RoundRect(x + 1, y + 2, w - 2, h - 6.5f, 2)) g.DrawPath(pen, p);
                    g.DrawLine(pen, x + w * 0.5f, y + h - 4.5f, x + w * 0.5f, y + h - 1.5f);
                    g.DrawLine(pen, x + 4.5f, y + h - 1.5f, x + w - 4.5f, y + h - 1.5f);
                } else if (kind == "look") {
                    g.DrawEllipse(pen, x + 1.5f, y + 1.5f, w - 3, h - 3);
                    g.FillEllipse(brush, x + 4.5f, y + 6.5f, 2.3f, 2.3f);
                    g.FillEllipse(brush, x + 7.5f, y + 4.2f, 2.3f, 2.3f);
                    g.FillEllipse(brush, x + 10.2f, y + 7.2f, 2.3f, 2.3f);
                } else if (kind == "place") {
                    using (var p = VisualDesign.RoundRect(x + 1, y + 2, w - 2, h - 4, 2)) g.DrawPath(pen, p);
                    g.DrawLine(pen, x + 1, y + h - 5.5f, x + w - 1, y + h - 5.5f);
                    g.DrawLine(pen, x + w - 6.5f, y + h - 3.5f, x + w - 3, y + h - 3.5f);
                } else if (kind == "plugins") {
                    using (var p1 = VisualDesign.RoundRect(x + 1.5f, y + 1.5f, 5.5f, 5.5f, 1.5f)) g.DrawPath(pen, p1);
                    using (var p2 = VisualDesign.RoundRect(x + 9f, y + 1.5f, 5.5f, 5.5f, 1.5f)) g.DrawPath(pen, p2);
                    using (var p3 = VisualDesign.RoundRect(x + 1.5f, y + 9f, 5.5f, 5.5f, 1.5f)) g.DrawPath(pen, p3);
                    using (var p4 = VisualDesign.RoundRect(x + 9f, y + 9f, 5.5f, 5.5f, 1.5f)) g.DrawPath(pen, p4);
                } else if (kind == "remind") {
                    g.DrawArc(pen, x + 3.5f, y + 2f, w - 7, 8, 180, 180);
                    g.DrawLine(pen, x + 3.5f, y + 6f, x + 3.5f, y + 11.5f);
                    g.DrawLine(pen, x + w - 3.5f, y + 6f, x + w - 3.5f, y + 11.5f);
                    g.DrawLine(pen, x + 2f, y + 12f, x + w - 2f, y + 12f);
                    g.DrawArc(pen, x + w * 0.5f - 2, y + 12f, 4, 2.8f, 0, 180);
                } else {
                    g.DrawLines(pen, new[] {
                        new PointF(x + 1, y + h * 0.55f),
                        new PointF(x + 4f, y + h * 0.55f),
                        new PointF(x + 6.5f, y + 3.5f),
                        new PointF(x + 9.5f, y + h - 3.5f),
                        new PointF(x + 12f, y + h * 0.55f),
                        new PointF(x + w - 1, y + h * 0.55f)
                    });
                }
            }
        }
    }

    internal sealed class ControlCenterHeroRing : Control {
        ThemePalette palette;
        bool dark;
        int? percent;
        bool fresh;
        bool charging;
        int warningThreshold = 20;
        readonly float dpi;

        internal ControlCenterHeroRing(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            Size = ControlCenterTokens.Sz(96, 96, this.dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;
        }

        internal void UpdateValue(ThemePalette next, bool isDark, int? pct, bool isFresh, bool isCharging = false, int threshold = 20) {
            palette = next;
            dark = isDark;
            percent = pct;
            fresh = isFresh;
            charging = isCharging && isFresh;
            warningThreshold = Math.Max(5, Math.Min(50, threshold));
            BackColor = palette.Card;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            DialogPaint.Background(this, e, hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                float pad = 7.5f;
                var ring = new RectangleF(pad, pad, Math.Max(20, lw - pad * 2), Math.Max(20, lh - pad * 2));
                using (var trackPen = new Pen(VisualDesign.HighContrast ? palette.Foreground : palette.Track, VisualDesign.HighContrast ? 2f : 6f)) {
                    g.DrawEllipse(trackPen, ring);
                }
                // Static low-battery threshold tick mark on the track (only when device has a battery reading).
                if (!VisualDesign.HighContrast && percent.HasValue && warningThreshold > 0 && warningThreshold < 100) {
                    double rad = (-90.0 + 360.0 * warningThreshold / 100.0) * Math.PI / 180.0;
                    float rcx = ring.X + ring.Width / 2f, rcy = ring.Y + ring.Height / 2f, radR = ring.Width / 2f;
                    float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);
                    Color tickCol = Color.FromArgb(dark ? 150 : 140, ThemePalette.LevelColor(10, dark));
                    using (var tickPen = new Pen(tickCol, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawLine(tickPen, rcx + cos * (radR - 4.2f), rcy + sin * (radR - 4.2f), rcx + cos * (radR + 4.2f), rcy + sin * (radR + 4.2f));
                    }
                }
                Color accent = percent.HasValue && fresh
                    ? (charging ? ThemePalette.LevelColor(100, dark) : ThemePalette.LevelColor(percent, dark))
                    : palette.Muted;
                if (percent.HasValue) {
                    float sweep = 360f * Math.Max(0, Math.Min(100, percent.Value)) / 100f;
                    if (sweep > 0.5f) {
                        using (var arcPen = new Pen(accent, 7f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                            g.DrawArc(arcPen, ring, -90f, sweep);
                        }
                    }
                }
                string text = percent.HasValue ? percent.Value.ToString() : "—";
                float digitSize = percent.HasValue ? (charging ? (VisualDesign.LargeFont ? 22f : 20.5f) : (VisualDesign.LargeFont ? 25f : 23f)) : 18f;
                using (var font = new Font("Segoe UI", digitSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var pctFont = new Font("Segoe UI", Math.Max(10.5f, digitSize * 0.48f), FontStyle.Regular, GraphicsUnit.Pixel))
                using (var brush = new SolidBrush(percent.HasValue ? (fresh ? accent : palette.Muted) : palette.Muted))
                using (var mutedBrush = new SolidBrush(charging ? accent : palette.Muted))
                using (var fmt = StringFormat.GenericTypographic) {
                    var numSize = g.MeasureString(text, font, 200, fmt);
                    if (percent.HasValue) {
                        var unitSize = g.MeasureString("%", pctFont, 60, fmt);
                        float boltW = charging ? 11f : 0f;
                        float totalW = boltW + numSize.Width + 1.5f + unitSize.Width;
                        float x = (lw - totalW) / 2f;
                        float y = (lh - numSize.Height) / 2f;
                        if (charging) {
                            CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(x - 1f, (lh - 12f) / 2f, 11f, 12f), accent);
                            x += boltW;
                        }
                        // Baseline-align "%" with main digits using exact FontFamily ascent metrics.
                        float numAscent = font.Size * font.FontFamily.GetCellAscent(font.Style) / font.FontFamily.GetEmHeight(font.Style);
                        float pctAscent = pctFont.Size * pctFont.FontFamily.GetCellAscent(pctFont.Style) / pctFont.FontFamily.GetEmHeight(pctFont.Style);
                        g.DrawString(text, font, brush, x, y, fmt);
                        g.DrawString("%", pctFont, mutedBrush, x + numSize.Width + 1.5f, y + (numAscent - pctAscent), fmt);
                    } else {
                        g.DrawString(text, font, brush, (lw - numSize.Width) / 2f, (lh - numSize.Height) / 2f, fmt);
                    }
                }
            } finally { g.Restore(st); }
        }
    }

    // Interactive GDI+ 24h / 7d battery trend sparkline chart with charging bands, threshold reference, gap breaks & hover tooltip.
    internal sealed class ControlCenterHistoryChart : Control {
        readonly ThemePalette palette;
        readonly bool dark;
        readonly float dpi;
        List<BatteryHistoryPoint> points;
        long windowMs;
        long nowMs;
        Color lineColor;
        int warningThreshold;
        int hoverIndex = -1;

        internal int PointCount { get { return points.Count; } }
        internal int WindowHours { get { return windowMs > 30L * 3600 * 1000 ? 168 : 24; } }

        internal ControlCenterHistoryChart(ThemePalette palette, bool dark, Color secondary, float dpi = 1f)
            : this(palette, dark, dpi, new List<BatteryHistoryPoint>(), 24L * 3600 * 1000, DateTime.UtcNow, palette.Accent, 20) {
        }

        internal static List<BatteryHistoryPoint> FilterValidPoints(IList<BatteryHistoryPoint> src) {
            var clean = new List<BatteryHistoryPoint>();
            if (src == null) return clean;
            bool gap = false;
            for (int i = 0; i < src.Count; i++) {
                var point = src[i];
                if (point == null) {
                    gap = true;
                    continue;
                }
                if (gap && clean.Count > 0) {
                    point = point.Clone();
                    point.IsSegmentStart = true;
                }
                clean.Add(point);
                gap = false;
            }
            return clean;
        }

        internal ControlCenterHistoryChart(ThemePalette palette, bool dark, float dpi, List<BatteryHistoryPoint> points, long windowMs, DateTime nowUtc, Color lineColor, int warningThreshold = 20) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.points = FilterValidPoints(points);
            this.windowMs = Math.Max(3600000L, windowMs);
            this.nowMs = BatteryHistoryStore.ToUnixMs(nowUtc);
            this.lineColor = lineColor;
            this.warningThreshold = Math.Max(5, Math.Min(50, warningThreshold));
            Height = ControlCenterTokens.Px(128, this.dpi);
            BackColor = palette.Card;
            Name = "DeviceBatteryHistoryChart";
            Cursor = Cursors.Cross;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        internal void SetData(List<BatteryHistoryPoint> nextPoints, int nextWindowHours, DateTime nextNowUtc, int? nextCurrentPercent, bool nextCharging, int nextWarningThreshold = 20) {
            points = FilterValidPoints(nextPoints);
            windowMs = (nextWindowHours > 24 ? 168L : 24L) * 3600L * 1000L;
            nowMs = BatteryHistoryStore.ToUnixMs(nextNowUtc);
            lineColor = nextCharging
                ? ThemePalette.LevelColor(100, dark)
                : (nextCurrentPercent.HasValue ? ThemePalette.LevelColor(nextCurrentPercent, dark) : palette.Accent);
            warningThreshold = Math.Max(5, Math.Min(50, nextWarningThreshold));
            hoverIndex = -1;
            Invalidate();
        }

        internal void SetHoverSampleIndexForTest(int index) {
            hoverIndex = (index >= 0 && index < points.Count) ? index : -1;
            Invalidate();
        }

        RectangleF PlotRect(float lw, float lh) {
            return new RectangleF(38f, 12f, Math.Max(40f, lw - 50f), Math.Max(36f, lh - 34f));
        }

        internal static List<List<int>> SplitSegmentIndices(IList<BatteryHistoryPoint> src, long gapBreakMs) {
            var segments = new List<List<int>>();
            if (src == null || src.Count == 0) return segments;
            List<int> curSeg = null;
            int prevIdx = -1;
            for (int i = 0; i < src.Count; i++) {
                var pt = src[i];
                if (pt == null) {
                    if (curSeg != null && curSeg.Count > 0) {
                        segments.Add(curSeg);
                        curSeg = null;
                    }
                    prevIdx = -1;
                    continue;
                }
                bool breakHere = curSeg == null || prevIdx < 0
                    || pt.IsSegmentStart
                    || (pt.TimestampMs - src[prevIdx].TimestampMs) > gapBreakMs;
                if (breakHere) {
                    if (curSeg != null && curSeg.Count > 0) segments.Add(curSeg);
                    curSeg = new List<int> { i };
                } else {
                    curSeg.Add(i);
                }
                prevIdx = i;
            }
            if (curSeg != null && curSeg.Count > 0) segments.Add(curSeg);
            return segments;
        }

        internal static List<int[]> ComputeChargingRuns(IList<BatteryHistoryPoint> src, long gapBreakMs) {
            var runs = new List<int[]>();
            if (src == null || src.Count == 0) return runs;
            int runStart = -1;
            int prevIdx = -1;
            for (int i = 0; i < src.Count; i++) {
                var pt = src[i];
                if (pt == null) {
                    if (runStart >= 0 && prevIdx >= runStart) {
                        runs.Add(new[] { runStart, prevIdx });
                        runStart = -1;
                    }
                    prevIdx = -1;
                    continue;
                }
                bool hasBreak = prevIdx >= 0 && (pt.IsSegmentStart || (pt.TimestampMs - src[prevIdx].TimestampMs) > gapBreakMs);
                if (hasBreak && runStart >= 0) {
                    runs.Add(new[] { runStart, prevIdx });
                    runStart = -1;
                }
                if (pt.Charging) {
                    if (runStart < 0) runStart = i;
                } else if (runStart >= 0) {
                    runs.Add(new[] { runStart, prevIdx });
                    runStart = -1;
                }
                prevIdx = i;
            }
            if (runStart >= 0 && prevIdx >= runStart) {
                runs.Add(new[] { runStart, prevIdx });
            }
            return runs;
        }

        PointF[] ComputePlotPoints(RectangleF plot) {
            int n = points.Count;
            if (n == 0) return new PointF[0];
            long startMs = nowMs - windowMs;
            if (n >= 2 && points[0].TimestampMs > startMs) {
                long span = Math.Max(60000L, points[n - 1].TimestampMs - points[0].TimestampMs);
                if (span < windowMs / 3) startMs = points[0].TimestampMs;
            }
            long endMs = Math.Max(nowMs, points[n - 1].TimestampMs);
            long denom = Math.Max(60000L, endMs - startMs);
            var coords = new PointF[n];
            for (int i = 0; i < n; i++) {
                float fx = Math.Max(0f, Math.Min(1f, (float)((points[i].TimestampMs - startMs) / (double)denom)));
                float fy = 1f - Math.Max(0, Math.Min(100, points[i].Percent)) / 100f;
                coords[i] = new PointF(plot.Left + fx * plot.Width, plot.Top + fy * plot.Height);
            }
            return coords;
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (points.Count >= 2) {
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                float lx = e.X / scale;
                var plot = PlotRect(Width / scale, Height / scale);
                var coords = ComputePlotPoints(plot);
                int best = -1;
                float bestDist = 26f;
                for (int i = 0; i < coords.Length; i++) {
                    float d = Math.Abs(coords[i].X - lx);
                    if (d < bestDist) { bestDist = d; best = i; }
                }
                if (best != hoverIndex) { hoverIndex = best; Invalidate(); }
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) {
            if (hoverIndex != -1) { hoverIndex = -1; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            DialogPaint.Background(this, e, hostBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw < 48f || lh < 40f) return;
                var plot = PlotRect(lw, lh);
                if (plot.Width < 8f || plot.Height < 8f) return;
                Color muted = ControlCenterTokens.SecondaryText(palette, dark);

                // Subtle rounded plot background + horizontal reference gridlines (100 / 50 / 0%)
                Color plotBg = VisualDesign.HighContrast ? SystemColors.Window : Color.FromArgb(dark ? 16 : 10, palette.Foreground);
                CompactRenderer.Fill(g, new RectangleF(plot.Left - 2f, plot.Top - 4f, plot.Width + 4f, plot.Height + 8f), plotBg, 7f);

                using (var gridPen = new Pen(VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 34 : 30, palette.Foreground), 1f)) {
                    gridPen.DashStyle = DashStyle.Dot;
                    int[] marks = { 100, 50, 0 };
                    for (int i = 0; i < marks.Length; i++) {
                        float gy = plot.Top + (1f - marks[i] / 100f) * plot.Height;
                        g.DrawLine(gridPen, plot.Left, gy, plot.Right, gy);
                        CompactRenderer.DrawLabel(g, marks[i] + "%", new RectangleF(0, gy - 7f, plot.Left - 5f, 14f), 9.5f, false, muted, StringAlignment.Far);
                    }
                }

                if (points.Count < 2) {
                    CompactRenderer.DrawLabel(g, "正在记录电量曲线，使用一段时间后自动展示趋势与续航估算", new RectangleF(plot.Left + 6f, plot.Top, plot.Width - 12f, plot.Height), 11.5f, false, muted, StringAlignment.Center);
                    return;
                }

                var coords = ComputePlotPoints(plot);
                Color stroke = VisualDesign.HighContrast ? palette.Foreground : lineColor;
                Color chargeCol = ThemePalette.LevelColor(100, dark);
                long gapBreakMs = windowMs > 30L * 3600 * 1000 ? 8L * 3600 * 1000 : 4L * 3600 * 1000;

                // 1. Translucent emerald vertical bands for charging intervals
                if (!VisualDesign.HighContrast) {
                    var chargingRuns = ComputeChargingRuns(points, gapBreakMs);
                    using (var bandBrush = new SolidBrush(Color.FromArgb(dark ? 24 : 18, chargeCol))) {
                        for (int r = 0; r < chargingRuns.Count; r++) {
                            int runStart = chargingRuns[r][0];
                            int runEnd = chargingRuns[r][1];
                            float bx = Math.Max(plot.Left, coords[runStart].X - 2f);
                            float bw = Math.Max(4f, coords[runEnd].X - coords[runStart].X + 4f);
                            g.FillRectangle(bandBrush, bx, plot.Top, Math.Min(bw, plot.Right - bx), plot.Height);
                        }
                    }
                }

                // 2. Low-battery warning threshold horizontal reference line + tag
                if (warningThreshold > 0 && warningThreshold < 100) {
                    float ty = plot.Top + (1f - warningThreshold / 100f) * plot.Height;
                    Color warnCol = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 145 : 155, ThemePalette.LevelColor(10, dark));
                    using (var warnPen = new Pen(warnCol, 1f) { DashStyle = DashStyle.Dash }) {
                        g.DrawLine(warnPen, plot.Left, ty, plot.Right, ty);
                    }
                    CompactRenderer.DrawLabel(g, warningThreshold + "%", new RectangleF(plot.Right - 30f, ty - 13f, 28f, 12f), 8.5f, true, warnCol, StringAlignment.Far);
                }

                // 3. Contract C: split polyline strictly at IsSegmentStart (START) flags or offline gaps — NEVER draw lines across gaps.
                var segIndices = SplitSegmentIndices(points, gapBreakMs);

                using (var linePen = new Pen(stroke, 2f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                using (var startRingPen = new Pen(stroke, 1.5f))
                using (var cardFill = new SolidBrush(palette.Card)) {
                    for (int s = 0; s < segIndices.Count; s++) {
                        var idxs = segIndices[s];
                        if (idxs.Count >= 2) {
                            var arr = new PointF[idxs.Count];
                            for (int k = 0; k < idxs.Count; k++) arr[k] = coords[idxs[k]];
                            if (!VisualDesign.HighContrast) {
                                using (var area = new GraphicsPath()) {
                                    area.AddLines(arr);
                                    area.AddLine(arr[arr.Length - 1].X, plot.Bottom, arr[0].X, plot.Bottom);
                                    area.CloseFigure();
                                    using (var grad = new LinearGradientBrush(new RectangleF(plot.Left, plot.Top, plot.Width, Math.Max(4f, plot.Height + 2f)),
                                        Color.FromArgb(dark ? 66 : 48, stroke), Color.FromArgb(0, stroke), LinearGradientMode.Vertical)) {
                                        g.FillPath(grad, area);
                                    }
                                }
                            }
                            g.DrawLines(linePen, arr);
                            if (s > 0 && points[idxs[0]].IsSegmentStart) {
                                var sp = arr[0];
                                g.FillEllipse(cardFill, sp.X - 2.6f, sp.Y - 2.6f, 5.2f, 5.2f);
                                g.DrawEllipse(startRingPen, sp.X - 2.6f, sp.Y - 2.6f, 5.2f, 5.2f);
                            }
                        } else if (idxs.Count == 1) {
                            var sp = coords[idxs[0]];
                            using (var dot = new SolidBrush(stroke)) g.FillEllipse(dot, sp.X - 2.5f, sp.Y - 2.5f, 5f, 5f);
                        }
                    }
                }

                // Highlight charging points with small emerald dots
                using (var cb = new SolidBrush(chargeCol)) {
                    int step = Math.Max(1, coords.Length / 28);
                    for (int i = 0; i < coords.Length; i += step) {
                        if (points[i].Charging) g.FillEllipse(cb, coords[i].X - 2.3f, coords[i].Y - 2.3f, 4.6f, 4.6f);
                    }
                }

                // X-axis edge time labels
                DateTime firstLocal = BatteryHistoryStore.FromUnixMs(points[0].TimestampMs).ToLocalTime();
                DateTime lastLocal = BatteryHistoryStore.FromUnixMs(points[points.Count - 1].TimestampMs).ToLocalTime();
                string fmt = windowMs > 30L * 3600 * 1000 ? "MM/dd HH:mm" : "HH:mm";
                CompactRenderer.DrawLabel(g, firstLocal.ToString(fmt), new RectangleF(plot.Left, plot.Bottom + 5f, 90f, 14f), 9.5f, false, muted, StringAlignment.Near);
                CompactRenderer.DrawLabel(g, lastLocal.ToString(fmt), new RectangleF(plot.Right - 90f, plot.Bottom + 5f, 90f, 14f), 9.5f, false, muted, StringAlignment.Far);

                // Hover crosshair + tooltip pill
                if (hoverIndex >= 0 && hoverIndex < coords.Length) {
                    var hp = coords[hoverIndex];
                    var hpt = points[hoverIndex];
                    using (var crossPen = new Pen(Color.FromArgb(dark ? 110 : 95, palette.Foreground), 1f) { DashStyle = DashStyle.Dash }) {
                        g.DrawLine(crossPen, hp.X, plot.Top, hp.X, plot.Bottom);
                    }
                    using (var outer = new SolidBrush(palette.Card))
                    using (var inner = new SolidBrush(hpt.Charging ? chargeCol : stroke)) {
                        g.FillEllipse(outer, hp.X - 4.5f, hp.Y - 4.5f, 9f, 9f);
                        g.FillEllipse(inner, hp.X - 3f, hp.Y - 3f, 6f, 6f);
                    }
                    string tip = BatteryHistoryStore.FromUnixMs(hpt.TimestampMs).ToLocalTime().ToString(fmt) + " · " + hpt.Percent + "%" + (hpt.Charging ? " 充电中" : "");
                    float tipW = Math.Min(plot.Width, Math.Max(82f, tip.Length * 7.2f + 14f));
                    float tipH = 20f;
                    float tipX = Math.Max(plot.Left, Math.Min(plot.Right - tipW, hp.X - tipW / 2f));
                    float tipY = hp.Y > plot.Top + 26f ? hp.Y - tipH - 7f : hp.Y + 8f;
                    var tipRect = new RectangleF(tipX, tipY, tipW, tipH);
                    CompactRenderer.Fill(g, tipRect, VisualDesign.HighContrast ? SystemColors.Highlight : palette.RaisedSurface, 6f);
                    using (var tp = VisualDesign.RoundRect(tipRect.X, tipRect.Y, tipRect.Width, tipRect.Height, 6f))
                    using (var border = new Pen(VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Border, 1f)) g.DrawPath(border, tp);
                    CompactRenderer.DrawLabel(g, tip, tipRect, 10.5f, true, VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Foreground, StringAlignment.Center);
                }
            } finally { g.Restore(st); }
        }
    }

    // Multi-device overview grid card (MyFinder 5-theme native, Hero Ring + DPI chip + 24h mini sparkline + quick menu).
    internal sealed class ControlCenterOverviewCard : Control {
        readonly ControlCenterDeviceItem item;
        ThemePalette palette;
        bool dark;
        readonly float dpi;
        readonly int warningThreshold;
        readonly string etaText;
        readonly string muteLabel;
        readonly List<BatteryHistoryPoint> sparkPoints;
        readonly long nowMs;
        readonly Action<ControlCenterDeviceItem> onOpenDetail;
        readonly Action<ControlCenterDeviceItem, Control, Point> onContextMenu;
        readonly Action<ControlCenterDeviceItem> onToggleHidden;
        readonly Action<ControlCenterDeviceItem, string> onDropCardImage;
        readonly bool isSelected;
        readonly bool suppressInteractiveChrome;
        readonly bool animateHideExit;
        readonly Action<bool> onHideAnimStateChanged;
        readonly SpringChannel hoverT = new SpringChannel(0f, SpringParams.Gentle);
        readonly SpringChannel eyeHoverT = new SpringChannel(0f, SpringParams.Snappy);
        readonly SpringChannel menuHoverT = new SpringChannel(0f, SpringParams.Snappy);
        const float HideExitDuration = 0.24f;
        object motionHandle;
        bool hovered, hoveredMenu, hoveredEye, eyeTipShown, dragOverImage;
        bool hideAnimating;
        float hideAnimElapsed;
        Bitmap previewCardBitmap;
        bool previewCardHasTransparency;
        string previewCardFitOverride;
        ToolTip eyeTip;
        MouseButtons pressedButton;

        internal bool IsHideAnimating { get { return hideAnimating; } }
        internal float HideAnimProgress { get { return hideAnimating ? Math.Max(0f, Math.Min(1f, hideAnimElapsed / HideExitDuration)) : 0f; } }

        internal ControlCenterOverviewCard(
            ControlCenterDeviceItem item,
            ThemePalette palette,
            bool dark,
            float dpi,
            int warningThreshold,
            string etaText,
            string muteLabel,
            List<BatteryHistoryPoint> sparkPoints,
            DateTime nowUtc,
            Action<ControlCenterDeviceItem> onOpenDetail,
            Action<ControlCenterDeviceItem, Control, Point> onContextMenu,
            bool isSelected = false,
            Action<ControlCenterDeviceItem> onToggleHidden = null,
            Action<ControlCenterDeviceItem, string> onDropCardImage = null,
            Bitmap previewCardBitmap = null,
            bool previewCardHasTransparency = false,
            string previewCardFitOverride = null,
            bool suppressInteractiveChrome = false,
            bool animateHideExit = false,
            Action<bool> onHideAnimStateChanged = null) {
            this.item = item;
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.warningThreshold = Math.Max(5, Math.Min(50, warningThreshold));
            this.etaText = etaText;
            this.muteLabel = muteLabel;
            this.sparkPoints = ControlCenterHistoryChart.FilterValidPoints(sparkPoints);
            this.nowMs = BatteryHistoryStore.ToUnixMs(nowUtc);
            this.onOpenDetail = onOpenDetail;
            this.onContextMenu = onContextMenu;
            this.onToggleHidden = onToggleHidden;
            this.onDropCardImage = onDropCardImage;
            this.isSelected = isSelected;
            this.previewCardBitmap = previewCardBitmap;
            this.previewCardHasTransparency = previewCardHasTransparency;
            this.previewCardFitOverride = previewCardFitOverride;
            this.suppressInteractiveChrome = suppressInteractiveChrome;
            this.animateHideExit = animateHideExit;
            this.onHideAnimStateChanged = onHideAnimStateChanged;
            this.eyeTip = suppressInteractiveChrome ? null : new ToolTip { InitialDelay = 250, ReshowDelay = 120, AutoPopDelay = 3000 };
            Name = "OverviewCard-" + (item != null ? item.Key : "");
            TabStop = !suppressInteractiveChrome;
            AccessibleRole = AccessibleRole.PushButton;
            AccessibleName = item != null ? (item.Name ?? item.Key ?? "") : "";
            Size = ControlCenterTokens.Sz(216, 222, this.dpi);
            Margin = ControlCenterTokens.Pad(0, 0, 12, 12, this.dpi);
            Cursor = suppressInteractiveChrome ? Cursors.Default : NativeCursors.Hand;
            AllowDrop = onDropCardImage != null && !suppressInteractiveChrome;
            BackColor = palette.WindowBackground;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        internal void SetPreviewCardImage(Bitmap bmp, bool hasTransparency, string fitOverride) {
            previewCardBitmap = bmp;
            previewCardHasTransparency = hasTransparency;
            previewCardFitOverride = fitOverride;
            Invalidate();
        }

        internal void SetPreviewTheme(ThemePalette nextPalette, bool nextDark) {
            if (nextPalette == null) return;
            palette = nextPalette;
            dark = nextDark;
            BackColor = palette.WindowBackground;
            Invalidate();
        }

        internal static string ExtractSupportedDroppedImagePath(IDataObject data) {
            if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return null;
            var files = data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length != 1) return null;
            string norm = CustomDeviceCardImageStore.NormalizeCardImagePath(files[0], true);
            if (norm == null) return null;
            try {
                return File.Exists(norm) ? norm : null;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("control_center", "drop_stat_err:" + ex.GetType().Name);
                return null;
            }
        }

        protected override void OnDragEnter(DragEventArgs drgevent) {
            if (AllowDrop && item != null && ExtractSupportedDroppedImagePath(drgevent != null ? drgevent.Data : null) != null) {
                drgevent.Effect = DragDropEffects.Copy;
                if (!dragOverImage) { dragOverImage = true; Invalidate(); }
            } else if (drgevent != null) {
                drgevent.Effect = DragDropEffects.None;
            }
            base.OnDragEnter(drgevent);
        }

        protected override void OnDragLeave(EventArgs e) {
            if (dragOverImage) { dragOverImage = false; Invalidate(); }
            base.OnDragLeave(e);
        }

        protected override void OnDragDrop(DragEventArgs drgevent) {
            bool wasDrag = dragOverImage;
            dragOverImage = false;
            if (wasDrag) Invalidate();
            string path = AllowDrop && item != null ? ExtractSupportedDroppedImagePath(drgevent != null ? drgevent.Data : null) : null;
            if (path != null && onDropCardImage != null) {
                onDropCardImage(item, path);
            }
            base.OnDragDrop(drgevent);
        }

        internal RectangleF EyeButtonRect() {
            return new RectangleF(8f, 8f, 30f, 30f);
        }

        RectangleF MenuButtonRect(float lw) {
            return new RectangleF(lw - 38f, 8f, 30f, 30f);
        }

        bool CanPlayInteractiveExitAnimation() {
            if (!animateHideExit || suppressInteractiveChrome || item == null || item.Hidden) return false;
            if (!SharedMotionDriver.MotionEnabled || !IsHandleCreated || !Visible) return false;
            var hostForm = FindForm();
            return hostForm == null || hostForm.Opacity > 0.01;
        }

        void StartHideExitAnimation(bool invokeOnTimer) {
            if (hideAnimating || item == null || onToggleHidden == null) return;
            hideAnimating = true;
            hideAnimElapsed = 0f;
            hovered = false;
            hoveredEye = false;
            hoveredMenu = false;
            UpdateEyeTooltip(false);
            if (onHideAnimStateChanged != null) onHideAnimStateChanged(true);
            if (invokeOnTimer) EnsureMotion();
            Invalidate();
        }

        void FinishHideExitAnimation(bool synchronousCallback) {
            bool wasAnimating = hideAnimating;
            hideAnimating = false;
            hideAnimElapsed = HideExitDuration;
            if (wasAnimating && onHideAnimStateChanged != null) onHideAnimStateChanged(false);
            var target = item;
            var cb = onToggleHidden;
            if (target == null || cb == null || IsDisposed) return;
            if (synchronousCallback || !IsHandleCreated) {
                cb(target);
            } else {
                try {
                    BeginInvoke((MethodInvoker)delegate {
                        if (!IsDisposed) cb(target);
                    });
                } catch (InvalidOperationException ex) {
                    SafeDiagnostic.Transition("control_center", "hide_anim_invoke:" + ex.GetType().Name);
                }
            }
        }

        internal bool StepHideExitForTest(float dt) {
            if (item == null || onToggleHidden == null) return false;
            if (!hideAnimating) StartHideExitAnimation(false);
            hideAnimElapsed += Math.Max(0.001f, Math.Min(0.08f, dt));
            if (hideAnimElapsed >= HideExitDuration) {
                FinishHideExitAnimation(true);
                return false;
            }
            Invalidate();
            return true;
        }

        void UpdateEyeTooltip(bool active) {
            if (eyeTip == null || IsDisposed) return;
            if (active && item != null && item.CanHide && IsHandleCreated && Visible && !hideAnimating) {
                if (!eyeTipShown) {
                    eyeTipShown = true;
                    eyeTip.SetToolTip(this, item.Hidden ? "恢复在主面板显示" : "在主面板隐藏此设备");
                }
            } else if (eyeTipShown) {
                eyeTipShown = false;
                eyeTip.Hide(this);
                eyeTip.SetToolTip(this, null);
            }
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool active = hoverT.Step(dt) | eyeHoverT.Step(dt) | menuHoverT.Step(dt);
                if (hideAnimating) {
                    hideAnimElapsed += Math.Min(0.05f, Math.Max(0.001f, dt));
                    if (hideAnimElapsed >= HideExitDuration) {
                        motionHandle = null;
                        Invalidate();
                        FinishHideExitAnimation(false);
                        return false;
                    }
                    active = true;
                }
                Invalidate();
                if (!active) motionHandle = null;
                return active;
            });
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (suppressInteractiveChrome || hideAnimating) { base.OnMouseMove(e); return; }
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var pt = new PointF(e.X / scale, e.Y / scale);
            bool nextEye = onToggleHidden != null && item != null && item.CanHide && EyeButtonRect().Contains(pt);
            bool nextMenu = !nextEye && MenuButtonRect(Width / scale).Contains(pt);
            if (!hovered || nextMenu != hoveredMenu || nextEye != hoveredEye) {
                hovered = true;
                hoveredEye = nextEye;
                hoveredMenu = nextMenu;
                UpdateEyeTooltip(hoveredEye);
                bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                hoverT.SetTarget(1f, anim);
                eyeHoverT.SetTarget(nextEye ? 1f : 0f, anim);
                menuHoverT.SetTarget(nextMenu ? 1f : 0f, anim);
                if (!hoverT.Settled || !eyeHoverT.Settled || !menuHoverT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) {
            pressedButton = MouseButtons.None;
            if (hovered || hoveredMenu || hoveredEye) {
                hovered = false; hoveredMenu = false; hoveredEye = false;
                UpdateEyeTooltip(false);
                bool anim = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                hoverT.SetTarget(0f, anim);
                eyeHoverT.SetTarget(0f, anim);
                menuHoverT.SetTarget(0f, anim);
                if (!hoverT.Settled || !eyeHoverT.Settled || !menuHoverT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseLeave(e);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { pressedButton = MouseButtons.None; Invalidate(); base.OnLostFocus(e); }

        protected override bool IsInputKey(Keys keyData) {
            return keyData == Keys.Enter || keyData == Keys.Space || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (!hideAnimating && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) && item != null && onOpenDetail != null) {
                e.Handled = true;
                onOpenDetail(item);
            }
            base.OnKeyDown(e);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                if (motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
                if (hideAnimating) {
                    hideAnimating = false;
                    if (onHideAnimStateChanged != null) onHideAnimStateChanged(false);
                }
                if (eyeTip != null) { eyeTip.Dispose(); eyeTip = null; }
            }
            base.Dispose(disposing);
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (!suppressInteractiveChrome && !hideAnimating && (e.Button == MouseButtons.Left || e.Button == MouseButtons.Right)) {
                pressedButton = e.Button;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            MouseButtons downBtn = pressedButton;
            pressedButton = MouseButtons.None;
            if (!suppressInteractiveChrome && !hideAnimating && downBtn == e.Button && ClientRectangle.Contains(e.Location) && item != null) {
                float scale = ControlCenterTokens.ScaleFor(this, dpi);
                var pt = new PointF(e.X / scale, e.Y / scale);
                if (e.Button == MouseButtons.Right) {
                    if (onContextMenu != null) onContextMenu(item, this, e.Location);
                } else if (e.Button == MouseButtons.Left) {
                    if (onToggleHidden != null && item.CanHide && EyeButtonRect().Contains(pt)) {
                        UpdateEyeTooltip(false);
                        if (CanPlayInteractiveExitAnimation()) StartHideExitAnimation(true);
                        else onToggleHidden(item);
                    } else if (MenuButtonRect(Width / scale).Contains(pt)) {
                        if (onContextMenu != null) onContextMenu(item, this, new Point(e.X, e.Y + 4));
                    } else if (onOpenDetail != null) {
                        onOpenDetail(item);
                    }
                }
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color outerBg = ControlCenterTokens.OpaqueHostColor(this, palette.WindowBackground);
            g.Clear(outerBg);
            if (item == null) return;
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            if (!hideAnimating) {
                PaintCardSurface(g, scale, false, false);
                return;
            }
            float t = HideAnimProgress;
            float inv = 1f - t;
            float ease = 1f - inv * inv * inv; // CubicOut
            float dy = -10f * ease * scale;
            int bw = Math.Max(1, Width), bh = Math.Max(1, Height);
            using (var offBmp = new Bitmap(bw, bh, PixelFormat.Format32bppArgb)) {
                using (var bg = Graphics.FromImage(offBmp)) {
                    bg.Clear(Color.Transparent);
                    PaintCardSurface(bg, scale, true, true);
                }
                float s = 1f - 0.065f * ease;
                float drawW = bw * s;
                float drawH = bh * s;
                float drawX = (bw - drawW) / 2f;
                float drawY = (bh - drawH) / 2f + dy;
                var dst = new RectangleF(drawX, drawY, drawW, drawH);
                var prevInterp = g.InterpolationMode;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var ia = new ImageAttributes()) {
                    var cm = new ColorMatrix { Matrix33 = Math.Max(0f, Math.Min(1f, 1f - ease)) };
                    ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    g.DrawImage(offBmp, new[] { new PointF(dst.Left, dst.Top), new PointF(dst.Right, dst.Top), new PointF(dst.Left, dst.Bottom) },
                        new RectangleF(0f, 0f, bw, bh), GraphicsUnit.Pixel, ia);
                }
                g.InterpolationMode = prevInterp;
            }
            // Subtle accent ripple expanding from the eye button center during hide exit
            var eyeR = EyeButtonRect();
            float rCx = (eyeR.X + eyeR.Width / 2f) * scale;
            float rCy = (eyeR.Y + eyeR.Height / 2f) * scale + dy * 0.5f;
            float radius = (11f + 12f * ease) * scale;
            int rAlpha = Math.Max(0, Math.Min(255, (int)Math.Round(135f * (1f - ease))));
            if (rAlpha > 2) {
                using (var rPen = new Pen(Color.FromArgb(rAlpha, VisualDesign.HighContrast ? palette.Foreground : palette.Accent), Math.Max(1f, 1.8f * scale * (1f - 0.35f * ease)))) {
                    g.DrawEllipse(rPen, rCx - radius, rCy - radius, radius * 2f, radius * 2f);
                }
            }
        }

        void PaintCardSurface(Graphics g, float scale, bool forceEyeOff, bool forOffscreenFade) {
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = forOffscreenFade ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                var rect = new RectangleF(1f, 1f, Math.Max(20f, lw - 2f), Math.Max(20f, lh - 2f));
                bool isFresh = item.Battery != null && item.Battery.Fresh;
                bool isCharging = isFresh && item.Battery.Charging;
                bool isOffline = item.Battery != null && !isFresh && item.Battery.Percent.HasValue;
                Color chargeCol = ThemePalette.LevelColor(100, dark);
                Color secondary = ControlCenterTokens.SecondaryText(palette, dark);

                // Card surface + smooth spring hover tint
                float ht = Math.Max(0f, Math.Min(1f, hoverT.Value));
                Color hoverBlend = ThemePalette.Blend(palette.Card, palette.Foreground, dark ? 14 : 8);
                Color fill = VisualDesign.HighContrast
                    ? SystemColors.Window
                    : SharedMotionDriver.LerpColor(palette.Card, hoverBlend, ht);
                if (isCharging && !VisualDesign.HighContrast) {
                    fill = ThemePalette.Blend(fill, chargeCol, dark ? 14 : 9);
                }
                CompactRenderer.Fill(g, rect, fill, 12f);
                if (!VisualDesign.HighContrast) {
                    Color rim = isCharging ? Color.FromArgb(dark ? 68 : 46, chargeCol) : Color.FromArgb(dark ? 22 : 12, Color.White);
                    using (var rimPen = new Pen(rim, 1f)) g.DrawLine(rimPen, rect.Left + 12f, rect.Top + 1f, rect.Right - 12f, rect.Top + 1f);
                }
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 12f)) {
                    if (VisualDesign.HighContrast) {
                        using (var pen = new Pen(palette.Foreground, isSelected ? 2f : 1f)) g.DrawPath(pen, path);
                    } else if (isSelected) {
                        Color selBorder = isCharging ? chargeCol : palette.Accent;
                        using (var pen = new Pen(Color.FromArgb(dark ? 210 : 195, selBorder), 1.5f)) g.DrawPath(pen, path);
                    } else {
                        Color baseB = isCharging ? chargeCol : palette.Border;
                        Color topB = isCharging ? Color.FromArgb(dark ? 170 : 180, baseB) : (dark ? ThemePalette.Blend(baseB, Color.White, 34) : Color.FromArgb(165, baseB));
                        Color botB = isCharging ? Color.FromArgb(dark ? 98 : 112, baseB) : Color.FromArgb(dark ? 150 : 118, baseB);
                        using (var grad = new LinearGradientBrush(rect, topB, botB, LinearGradientMode.Vertical))
                        using (var pen = new Pen(grad, 1f)) {
                            if (item.Hidden) pen.DashStyle = DashStyle.Dash;
                            g.DrawPath(pen, path);
                        }
                    }
                    if (Focused && ShowFocusCues) {
                        using (var fp = new Pen(VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent, 1.5f)) g.DrawPath(fp, path);
                    }
                }

                // Top area: Dual-mode stage (Custom product image + floating high-contrast battery pill, OR default 88x88 Hero Ring)
                int? pct = item.Battery != null ? item.Battery.Percent : (int?)null;
                Color accent = pct.HasValue && isFresh ? (isCharging ? chargeCol : ThemePalette.LevelColor(pct, dark)) : palette.Muted;
                var stageRect = new RectangleF(10f, 10f, Math.Max(40f, lw - 20f), 94f);
                bool dimmedImage = isOffline || item.Hidden;
                bool drewCardImage = previewCardBitmap != null
                    ? CustomDeviceCardImageStore.TryDrawBitmapInStage(g, previewCardBitmap, previewCardHasTransparency, stageRect, 8f, previewCardFitOverride, dark, palette, isCharging, dimmedImage)
                    : (!String.IsNullOrEmpty(item.Key) && CustomDeviceCardImageStore.TryDrawCardImage(g, item.Key, stageRect, 8f, null, dark, palette, isCharging, dimmedImage));

                if (drewCardImage) {
                    DrawFloatingBatteryPill(g, stageRect, pct, isFresh, isCharging, accent, secondary);
                } else {
                    // Centered Hero Ring (88x88)
                    float ringSize = 88f;
                    var ringBox = new RectangleF((lw - ringSize) / 2f, 14f, ringSize, ringSize);
                    var ring = new RectangleF(ringBox.X + 7f, ringBox.Y + 7f, ringSize - 14f, ringSize - 14f);
                    using (var trackPen = new Pen(VisualDesign.HighContrast ? palette.Foreground : palette.Track, VisualDesign.HighContrast ? 2f : 5.6f)) {
                        g.DrawEllipse(trackPen, ring);
                    }
                    if (!VisualDesign.HighContrast && pct.HasValue && warningThreshold > 0 && warningThreshold < 100) {
                        double rad = (-90.0 + 360.0 * warningThreshold / 100.0) * Math.PI / 180.0;
                        float rcx = ring.X + ring.Width / 2f, rcy = ring.Y + ring.Height / 2f, radR = ring.Width / 2f;
                        float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);
                        using (var tickPen = new Pen(Color.FromArgb(dark ? 145 : 135, ThemePalette.LevelColor(10, dark)), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                            g.DrawLine(tickPen, rcx + cos * (radR - 3.8f), rcy + sin * (radR - 3.8f), rcx + cos * (radR + 3.8f), rcy + sin * (radR + 3.8f));
                        }
                    }
                    if (pct.HasValue) {
                        float sweep = 360f * Math.Max(0, Math.Min(100, pct.Value)) / 100f;
                        if (sweep > 0.5f) {
                            using (var arcPen = new Pen(accent, 6.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(arcPen, ring, -90f, sweep);
                        }
                    }
                    string pctTxt = pct.HasValue ? pct.Value.ToString() : "—";
                    float dSize = pct.HasValue ? (isCharging ? 19.5f : 22.5f) : 17f;
                    using (var font = new Font("Segoe UI", dSize, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var pctFont = new Font("Segoe UI", Math.Max(10f, dSize * 0.48f), FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var brush = new SolidBrush(pct.HasValue ? (isFresh ? accent : palette.Muted) : palette.Muted))
                    using (var uBrush = new SolidBrush(isCharging ? accent : palette.Muted))
                    using (var fmt = StringFormat.GenericTypographic) {
                        var numSz = g.MeasureString(pctTxt, font, 160, fmt);
                        if (pct.HasValue) {
                            var unitSz = g.MeasureString("%", pctFont, 50, fmt);
                            float boltW = isCharging ? 10.5f : 0f;
                            float totalW = boltW + numSz.Width + 1.5f + unitSz.Width;
                            float x = ringBox.X + (ringSize - totalW) / 2f;
                            float y = ringBox.Y + (ringSize - numSz.Height) / 2f;
                            if (isCharging) {
                                CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(x - 1f, ringBox.Y + (ringSize - 11.5f) / 2f, 10.5f, 11.5f), accent);
                                x += boltW;
                            }
                            float numAsc = font.Size * font.FontFamily.GetCellAscent(font.Style) / font.FontFamily.GetEmHeight(font.Style);
                            float pctAsc = pctFont.Size * pctFont.FontFamily.GetCellAscent(pctFont.Style) / pctFont.FontFamily.GetEmHeight(pctFont.Style);
                            g.DrawString(pctTxt, font, brush, x, y, fmt);
                            g.DrawString("%", pctFont, uBrush, x + numSz.Width + 1.5f, y + (numAsc - pctAsc), fmt);
                        } else {
                            g.DrawString(pctTxt, font, brush, ringBox.X + (ringSize - numSz.Width) / 2f, ringBox.Y + (ringSize - numSz.Height) / 2f, fmt);
                        }
                    }
                }

                // Draw top-left eye and top-right "⋯" after stage image so controls remain crisp above any custom image
                if (!suppressInteractiveChrome) {
                    if (onToggleHidden != null && item.CanHide) {
                        var eyeR = EyeButtonRect();
                        bool eyeOff = item.Hidden || forceEyeOff;
                        float et = Math.Max(0f, Math.Min(1f, eyeHoverT.Value));
                        if (VisualDesign.HighContrast) {
                            CompactRenderer.Fill(g, eyeR, SystemColors.Window, 9f);
                            using (var ep = VisualDesign.RoundRect(eyeR.X, eyeR.Y, eyeR.Width, eyeR.Height, 9f))
                            using (var epen = new Pen(eyeOff || hoveredEye ? palette.Accent : palette.Foreground, hoveredEye ? 1.5f : 1f)) g.DrawPath(epen, ep);
                        } else if (eyeOff) {
                            Color pillBg = Color.FromArgb(dark ? (48 + (int)(22 * et)) : (30 + (int)(18 * et)), palette.Accent);
                            Color pillBorder = Color.FromArgb(dark ? (115 + (int)(45 * et)) : (88 + (int)(42 * et)), palette.Accent);
                            CompactRenderer.Fill(g, eyeR, pillBg, 9f);
                            using (var ep = VisualDesign.RoundRect(eyeR.X, eyeR.Y, eyeR.Width, eyeR.Height, 9f))
                            using (var epen = new Pen(pillBorder, 1f)) g.DrawPath(epen, ep);
                        } else if (drewCardImage) {
                            Color imgBg = Color.FromArgb(dark ? (192 + (int)(32 * et)) : (216 + (int)(26 * et)), palette.Card);
                            Color imgBorder = et > 0.05f
                                ? Color.FromArgb((int)(110 * et), palette.Accent)
                                : Color.FromArgb(dark ? 68 : 48, palette.Border);
                            CompactRenderer.Fill(g, eyeR, imgBg, 9f);
                            using (var ep = VisualDesign.RoundRect(eyeR.X, eyeR.Y, eyeR.Width, eyeR.Height, 9f))
                            using (var epen = new Pen(imgBorder, 1f)) g.DrawPath(epen, ep);
                        } else {
                            int bgA = (dark ? 16 : 10) + (int)Math.Round((dark ? 20 : 16) * et);
                            Color trayBg = Color.FromArgb(bgA, palette.Foreground);
                            Color trayBorder = et > 0.05f
                                ? SharedMotionDriver.LerpColor(Color.FromArgb(dark ? 42 : 28, palette.Border), Color.FromArgb(dark ? 120 : 95, palette.Accent), et)
                                : Color.FromArgb(dark ? 42 : 28, palette.Border);
                            CompactRenderer.Fill(g, eyeR, trayBg, 9f);
                            using (var ep = VisualDesign.RoundRect(eyeR.X, eyeR.Y, eyeR.Width, eyeR.Height, 9f))
                            using (var epen = new Pen(trayBorder, 1f)) g.DrawPath(epen, ep);
                        }
                        Color eyeFg = VisualDesign.HighContrast
                            ? (eyeOff || hoveredEye ? palette.Accent : palette.Foreground)
                            : (eyeOff
                                ? palette.Accent
                                : SharedMotionDriver.LerpColor(Color.FromArgb(hovered || drewCardImage ? 232 : 195, secondary), palette.Foreground, et));
                        CompactRenderer.DrawSymbol(g, eyeOff ? "eye-off" : "eye", new RectangleF(eyeR.X + 6.5f, eyeR.Y + 6.5f, 17f, 17f), eyeFg);
                    }

                    var menuR = MenuButtonRect(lw);
                    float mt = Math.Max(0f, Math.Min(1f, menuHoverT.Value));
                    if (VisualDesign.HighContrast) {
                        if (drewCardImage || hoveredMenu) {
                            CompactRenderer.Fill(g, menuR, SystemColors.Window, 9f);
                        }
                    } else if (drewCardImage) {
                        Color imgMenuBg = Color.FromArgb(dark ? (192 + (int)(32 * mt)) : (216 + (int)(26 * mt)), palette.Card);
                        CompactRenderer.Fill(g, menuR, imgMenuBg, 9f);
                    } else if (mt > 0.02f) {
                        CompactRenderer.Fill(g, menuR, Color.FromArgb((int)Math.Round((dark ? 28 : 18) * mt), palette.Foreground), 9f);
                    }
                    Color menuFg = SharedMotionDriver.LerpColor(Color.FromArgb(hovered || drewCardImage ? 230 : 185, secondary), palette.Foreground, mt);
                    CompactRenderer.DrawSymbol(g, "more", new RectangleF(menuR.X + 7f, menuR.Y + 7f, 16f, 16f), menuFg);
                }

                // Centered Icon badge + Device Name (measured precisely so short and long names stay optically centered)
                float titleY = 109f;
                float iconBoxSize = 24f;
                float maxNameW = Math.Max(60f, lw - 52f);
                float measuredNameW;
                using (var nf = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var nfmt = StringFormat.GenericTypographic) {
                    measuredNameW = Math.Min(maxNameW, Math.Max(32f, g.MeasureString(item.Name ?? "", nf, (int)maxNameW, nfmt).Width + 4f));
                }
                float rowW = iconBoxSize + 7f + measuredNameW;
                float rowX = Math.Max(12f, (lw - rowW) / 2f);
                var iconBox = new RectangleF(rowX, titleY, iconBoxSize, iconBoxSize);
                Color tileFill = isCharging && !VisualDesign.HighContrast ? ThemePalette.Blend(palette.RaisedSurface, chargeCol, dark ? 28 : 18) : palette.RaisedSurface;
                CompactRenderer.Fill(g, iconBox, tileFill, 6f);
                if (!VisualDesign.HighContrast) {
                    using (var tp = VisualDesign.RoundRect(iconBox.X, iconBox.Y, iconBox.Width, iconBox.Height, 6f))
                    using (var tpen = new Pen(isCharging ? Color.FromArgb(dark ? 95 : 110, chargeCol) : Color.FromArgb(dark ? 45 : 35, palette.Border), 1f)) g.DrawPath(tpen, tp);
                }
                Color symCol = isCharging ? chargeCol : (isFresh && ThemePalette.IsLow(item.Battery, warningThreshold) ? ThemePalette.LevelColor(10, dark) : (isOffline ? Color.FromArgb(160, secondary) : palette.Foreground));
                CompactRenderer.DrawDeviceIcon(g, item.Key, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF(iconBox.X + 4.5f, iconBox.Y + 4.5f, 15f, 15f), symCol, isOffline);
                CompactRenderer.DrawLabel(g, item.Name, new RectangleF(iconBox.Right + 7f, titleY + 1f, Math.Max(40f, lw - iconBox.Right - 14f), 22f), 13.5f, true, isOffline ? secondary : palette.Foreground, StringAlignment.Near);

                // Status pill / offline recency + MyFinder DPI badge
                float metaY = 139f;
                if (isCharging) {
                    bool wiredChg = item.Battery.WiredCharging;
                    string pillText = wiredChg ? "⚡ 已插线充电" : "⚡ 充电中";
                    float pw = wiredChg ? 86f : 66f;
                    var pr = new RectangleF((lw - pw) / 2f, metaY, pw, 20f);
                    CompactRenderer.Fill(g, pr, Color.FromArgb(dark ? 42 : 30, chargeCol), 10f);
                    CompactRenderer.DrawLabel(g, pillText, pr, 11f, true, chargeCol, StringAlignment.Center);
                } else {
                    string statusLine;
                    if (isOffline) {
                        string ago = BatteryEstimate.FormatTimeAgo(item.LastReadingUtc, DateTime.UtcNow);
                        string offBase = item.Kind == "headset" ? "已关机" : "休眠或已关机";
                        statusLine = !String.IsNullOrEmpty(ago) ? offBase + " · " + ago : offBase;
                    } else {
                        statusLine = item.StateText ?? item.Transport;
                    }
                    CompactRenderer.DrawLabel(g, statusLine, new RectangleF(12f, metaY, lw - 24f, 18f), 11.5f, false, secondary, StringAlignment.Center);
                }

                // Secondary line: ETA / DPI / Mute state
                string sub2 = null;
                if (!String.IsNullOrEmpty(muteLabel)) sub2 = muteLabel;
                else if (!isCharging && !String.IsNullOrEmpty(etaText)) sub2 = etaText + (item.CurrentDpi.HasValue ? " · " + item.CurrentDpi.Value + " DPI" : "");
                else if (item.CurrentDpi.HasValue) sub2 = item.CurrentDpi.Value + " DPI · " + item.Transport;
                else if (isFresh) sub2 = item.Transport;
                if (!String.IsNullOrEmpty(sub2)) {
                    CompactRenderer.DrawLabel(g, sub2, new RectangleF(12f, 162f, lw - 24f, 16f), 10.5f, false, Color.FromArgb(dark ? 170 : 185, secondary), StringAlignment.Center);
                }

                // Bottom 24h mini sparkline with subtle area fill & dashed sleep-gap bridges
                var sparkR = new RectangleF(14f, lh - 36f, lw - 28f, 24f);
                Color sparkCol = VisualDesign.HighContrast ? palette.Foreground : (isCharging ? chargeCol : (isFresh && pct.HasValue ? ThemePalette.LevelColor(pct, dark) : palette.Muted));
                if (sparkPoints.Count >= 2 && sparkR.Width > 20f && sparkR.Height > 8f) {
                    long winMs = 24L * 3600 * 1000;
                    long startMs = nowMs - winMs;
                    if (sparkPoints[0].TimestampMs > startMs) startMs = sparkPoints[0].TimestampMs;
                    long endMs = Math.Max(nowMs, sparkPoints[sparkPoints.Count - 1].TimestampMs);
                    long denom = Math.Max(60000L, endMs - startMs);
                    var pts = new PointF[sparkPoints.Count];
                    for (int i = 0; i < sparkPoints.Count; i++) {
                        float fx = Math.Max(0f, Math.Min(1f, (float)((sparkPoints[i].TimestampMs - startMs) / (double)denom)));
                        float fy = 1f - Math.Max(0, Math.Min(100, sparkPoints[i].Percent)) / 100f;
                        pts[i] = new PointF(sparkR.Left + fx * sparkR.Width, sparkR.Top + 2f + fy * (sparkR.Height - 4f));
                    }
                    const long SparkGapMs = 4L * 3600 * 1000;
                    var segIdxs = ControlCenterHistoryChart.SplitSegmentIndices(sparkPoints, SparkGapMs);
                    using (var spPen = new Pen(Color.FromArgb(isOffline ? 120 : 225, sparkCol), 1.8f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        for (int s = 0; s < segIdxs.Count; s++) {
                            var segIds = segIdxs[s];
                            if (segIds.Count >= 2) {
                                var arr = new PointF[segIds.Count];
                                for (int k = 0; k < segIds.Count; k++) arr[k] = pts[segIds[k]];
                                if (!VisualDesign.HighContrast) {
                                    using (var area = new GraphicsPath()) {
                                        area.AddLines(arr);
                                        area.AddLine(arr[arr.Length - 1].X, sparkR.Bottom, arr[0].X, sparkR.Bottom);
                                        area.CloseFigure();
                                        using (var grad = new LinearGradientBrush(sparkR, Color.FromArgb(dark ? 44 : 32, sparkCol), Color.FromArgb(0, sparkCol), LinearGradientMode.Vertical)) {
                                            g.FillPath(grad, area);
                                        }
                                    }
                                }
                                g.DrawLines(spPen, arr);
                            } else if (segIds.Count == 1) {
                                var p0 = pts[segIds[0]];
                                using (var dot = new SolidBrush(Color.FromArgb(isOffline ? 120 : 225, sparkCol))) {
                                    g.FillEllipse(dot, p0.X - 2f, p0.Y - 2f, 4f, 4f);
                                }
                            }
                        }
                    }
                } else {
                    using (var basePen = new Pen(Color.FromArgb(dark ? 55 : 48, sparkCol), 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        float yLine = sparkR.Bottom - 5f;
                        g.DrawLine(basePen, sparkR.Left, yLine, sparkR.Right, yLine);
                    }
                }

                if (dragOverImage) {
                    using (var dropOverlay = VisualDesign.RoundRect(rect.X + 4f, rect.Y + 4f, rect.Width - 8f, rect.Height - 8f, 10f)) {
                        Color wash = VisualDesign.HighContrast
                            ? Color.FromArgb(200, SystemColors.Window)
                            : Color.FromArgb(dark ? 190 : 210, palette.Card);
                        using (var wb = new SolidBrush(wash)) g.FillPath(wb, dropOverlay);
                        using (var dp = new Pen(VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent, 2f) { DashStyle = DashStyle.Dash }) {
                            g.DrawPath(dp, dropOverlay);
                        }
                    }
                    string dropText = Localization.T("card_img.drop.hint", "松开设为设备图片");
                    var chipR = new RectangleF(rect.X + 18f, rect.Y + (rect.Height - 28f) / 2f, Math.Max(60f, rect.Width - 36f), 28f);
                    CompactRenderer.Fill(g, chipR, VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent, 8f);
                    CompactRenderer.DrawLabel(g, dropText, chipR, 12f, true, VisualDesign.HighContrast ? SystemColors.HighlightText : palette.SelectedForeground, StringAlignment.Center);
                }
            } finally { g.Restore(st); }
        }

        void DrawFloatingBatteryPill(Graphics g, RectangleF stageRect, int? pct, bool isFresh, bool isCharging, Color accent, Color secondary) {
            string txt = pct.HasValue ? (pct.Value.ToString() + "%") : "—";
            float leadW = isCharging ? 10.5f : (pct.HasValue ? 6.5f : 0f);
            float gapW = leadW > 0f ? 4f : 0f;
            float txtW;
            using (var pf = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var pfmt = StringFormat.GenericTypographic) {
                txtW = g.MeasureString(txt, pf, 80, pfmt).Width;
            }
            float pillW = Math.Min(stageRect.Width - 12f, Math.Max(34f, leadW + gapW + txtW + 14f));
            float pillH = 22f;
            float pillX = Math.Max(stageRect.Left + 6f, stageRect.Right - pillW - 6f);
            float pillY = stageRect.Bottom - pillH - 6f;
            var pillRect = new RectangleF(pillX, pillY, pillW, pillH);

            Color pillFill = VisualDesign.HighContrast
                ? SystemColors.Window
                : Color.FromArgb(dark ? 222 : 238, dark ? Color.FromArgb(20, 22, 26) : Color.White);
            CompactRenderer.Fill(g, pillRect, pillFill, 11f);
            using (var pp = VisualDesign.RoundRect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height, 11f))
            using (var ppen = new Pen(VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 185 : 165, accent), VisualDesign.HighContrast ? 1.5f : 1f)) {
                g.DrawPath(ppen, pp);
            }

            float contentW = leadW + gapW + txtW;
            float cx = pillRect.X + Math.Max(6f, (pillRect.Width - contentW) / 2f);
            if (isCharging) {
                CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(cx, pillRect.Y + (pillH - 11f) / 2f, 10f, 11f), accent);
                cx += leadW + gapW;
            } else if (pct.HasValue) {
                using (var dot = new SolidBrush(accent)) {
                    g.FillEllipse(dot, cx, pillRect.Y + (pillH - 6f) / 2f, 6f, 6f);
                }
                cx += leadW + gapW;
            }
            Color txtCol = VisualDesign.HighContrast
                ? palette.Foreground
                : (isFresh ? (dark ? Color.White : Color.FromArgb(22, 24, 28)) : secondary);
            using (var pf = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var tb = new SolidBrush(txtCol))
            using (var sfmt = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center }) {
                g.DrawString(txt, pf, tb, new RectangleF(cx - 1f, pillRect.Y, Math.Max(10f, pillRect.Right - cx - 2f), pillH), sfmt);
            }
        }
    }

    // Detail hero banner product image thumbnail (synchronizes with custom overview card image).
    internal sealed class ControlCenterHeroImageShowcase : Control {
        readonly string deviceKey;
        readonly ThemePalette palette;
        readonly bool dark;
        readonly float dpi;
        readonly bool isCharging;
        readonly bool dimmed;
        readonly Action onClick;
        readonly Action<string> onDropCardImage;
        bool hovered, dragOverImage;
        MouseButtons pressedButton;
        ToolTip tip;

        internal ControlCenterHeroImageShowcase(
            string deviceKey,
            ThemePalette palette,
            bool dark,
            float dpi,
            bool isCharging,
            bool dimmed,
            Action onClick,
            Action<string> onDropCardImage = null) {
            this.deviceKey = deviceKey;
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.isCharging = isCharging;
            this.dimmed = dimmed;
            this.onClick = onClick;
            this.onDropCardImage = onDropCardImage;
            Name = "DeviceHeroCardImage";
            TabStop = onClick != null;
            AccessibleRole = AccessibleRole.PushButton;
            AccessibleName = Localization.T("menu.custom_card_image.adjust", "调整图片显示方式");
            Size = ControlCenterTokens.Sz(136, 96, this.dpi);
            Cursor = onClick != null ? NativeCursors.Hand : Cursors.Default;
            AllowDrop = onDropCardImage != null;
            BackColor = palette.Card;
            tip = new ToolTip { InitialDelay = 250, ReshowDelay = 120, AutoPopDelay = 3000 };
            tip.SetToolTip(this, Localization.T("card_img.hero.tip", "点击调整显示方式或拖入新图片更换"));
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void Dispose(bool disposing) {
            if (disposing && tip != null) { tip.Dispose(); tip = null; }
            base.Dispose(disposing);
        }

        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { pressedButton = MouseButtons.None; hovered = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) pressedButton = MouseButtons.Left; base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) {
            MouseButtons b = pressedButton;
            pressedButton = MouseButtons.None;
            if (b == MouseButtons.Left && ClientRectangle.Contains(e.Location) && onClick != null) onClick();
            base.OnMouseUp(e);
        }
        protected override void OnDragEnter(DragEventArgs drgevent) {
            if (AllowDrop && ControlCenterOverviewCard.ExtractSupportedDroppedImagePath(drgevent != null ? drgevent.Data : null) != null) {
                drgevent.Effect = DragDropEffects.Copy;
                if (!dragOverImage) { dragOverImage = true; Invalidate(); }
            } else if (drgevent != null) {
                drgevent.Effect = DragDropEffects.None;
            }
            base.OnDragEnter(drgevent);
        }
        protected override void OnDragLeave(EventArgs e) { if (dragOverImage) { dragOverImage = false; Invalidate(); } base.OnDragLeave(e); }
        protected override void OnDragDrop(DragEventArgs drgevent) {
            bool wasDrag = dragOverImage;
            dragOverImage = false;
            if (wasDrag) Invalidate();
            string path = AllowDrop ? ControlCenterOverviewCard.ExtractSupportedDroppedImagePath(drgevent != null ? drgevent.Data : null) : null;
            if (path != null && onDropCardImage != null) onDropCardImage(path);
            base.OnDragDrop(drgevent);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(ControlCenterTokens.OpaqueHostColor(this, palette.Card));
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float lw = Width / scale, lh = Height / scale;
                var rect = new RectangleF(1f, 1f, Math.Max(12f, lw - 2f), Math.Max(12f, lh - 2f));
                Color fill = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, palette.RaisedSurface, hovered ? 85 : 55);
                CompactRenderer.Fill(g, rect, fill, 8f);
                var imgRect = new RectangleF(4f, 4f, Math.Max(8f, lw - 8f), Math.Max(8f, lh - 8f));
                CustomDeviceCardImageStore.TryDrawCardImage(g, deviceKey, imgRect, 6f, null, dark, palette, isCharging, dimmed);
                using (var border = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 8f))
                using (var pen = new Pen(dragOverImage || hovered ? (VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent) : Color.FromArgb(dark ? 55 : 42, palette.Border), dragOverImage ? 1.8f : 1f)) {
                    if (dragOverImage) pen.DashStyle = DashStyle.Dash;
                    g.DrawPath(pen, border);
                }
            } finally { g.Restore(st); }
        }
    }

    // Live interactive preview dialog for custom device card image import and fit selection.
    internal sealed class CustomCardImagePreviewDialog : ThemedDialog {
        readonly ControlCenterDeviceItem item;
        readonly ThemePalette palette;
        readonly string themeStyleKey;
        readonly float uiScale;
        readonly int warningThreshold;
        readonly Func<string> pickFileOverride;
        readonly Action<string> openLink;
        readonly Panel previewStageFrame;
        readonly ControlCenterOverviewCard previewCard;
        readonly ThemedSegments fitSeg;
        readonly ThemedSegments themeSeg;
        readonly Label errorLabel;
        readonly Label dropHintLabel;
        readonly ThemedButton confirmBtn;
        internal Action<string> CopyExtractCodeOverride { get; set; }
        Bitmap preparedBitmap;
        bool preparedHasTransparency;
        bool ownsPreparedBitmap;
        bool imageChanged;
        bool updatingFitUi;
        bool updatingThemeUi;
        bool previewDark;
        string selectedFit;

        internal Bitmap PreparedBitmap { get { return preparedBitmap; } }
        internal bool PreparedHasTransparency { get { return preparedHasTransparency; } }
        internal string SelectedFit { get { return selectedFit; } }
        internal bool ImageChanged { get { return imageChanged; } }
        internal bool ResetRequested { get; private set; }
        internal bool PreviewDark { get { return previewDark; } }

        internal CustomCardImagePreviewDialog(
            ControlCenterDeviceItem item,
            ThemePalette palette,
            bool dark,
            float uiScale,
            int warningThreshold,
            string etaText,
            string muteLabel,
            List<BatteryHistoryPoint> sparkPoints,
            DateTime nowUtc,
            Bitmap initialBitmap,
            bool initialHasTransparency,
            string initialFit,
            bool ownsInitialBitmap = true,
            Func<string> pickFileOverride = null,
            bool allowReset = false,
            string themeStyleKey = "ocean",
            Action<string> openLink = null) : base(dark) {
            this.item = item;
            this.themeStyleKey = String.IsNullOrWhiteSpace(themeStyleKey) ? "ocean" : themeStyleKey;
            this.palette = palette ?? ThemePalette.For(this.themeStyleKey, dark);
            this.previewDark = dark;
            this.uiScale = ControlCenterTokens.ScaleFor(null, uiScale);
            this.warningThreshold = warningThreshold;
            this.preparedBitmap = initialBitmap;
            this.preparedHasTransparency = initialHasTransparency;
            this.ownsPreparedBitmap = ownsInitialBitmap;
            this.selectedFit = AudioBindings.NormalizeCardImageFit(initialFit) ?? (initialHasTransparency ? "contain" : "cover");
            this.pickFileOverride = pickFileOverride;
            this.openLink = openLink;

            Text = Localization.T("card_img.preview.title", "预览设备卡片图片");
            ClientSize = new Size(576, 424);
            AllowDrop = true;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty, AllowDrop = true };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var sub = Caption(Localization.Format("card_img.preview.subtitle", "确认「{0}」在控制中心卡片中的展示效果，可切换适配方式或更换图片", item != null ? item.Name : ""), false, true);
            sub.MaximumSize = new Size(528, 0);
            sub.Margin = new Padding(0, 0, 0, 12);

            var bodySplit = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 10), AllowDrop = true };
            bodySplit.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bodySplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bodySplit.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            previewCard = new ControlCenterOverviewCard(
                item,
                this.palette,
                dark,
                this.uiScale,
                this.warningThreshold,
                etaText,
                muteLabel,
                sparkPoints,
                nowUtc,
                null,
                null,
                true,
                null,
                null,
                this.preparedBitmap,
                this.preparedHasTransparency,
                this.selectedFit,
                true);
            previewCard.Name = "PreviewOverviewCard";
            previewCard.Margin = Padding.Empty;
            previewCard.AllowDrop = true;

            previewStageFrame = new Panel {
                Name = "PreviewStageFrame",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(10),
                Margin = new Padding(0, 0, 16, 0),
                BackColor = this.palette.WindowBackground,
                AllowDrop = true
            };
            previewStageFrame.Controls.Add(previewCard);

            var rightCol = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8, Margin = Padding.Empty, AllowDrop = true };
            rightCol.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightCol.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var fitLbl = Caption(Localization.T("card_img.preview.fit_label", "显示方式"), false, false, true);
            fitSeg = new ThemedSegments(Theme) { Name = "PreviewFitSegments", Dock = DockStyle.Top, Margin = new Padding(0, 4, 0, 6) };
            fitSeg.AddOption("contain", Localization.T("card_img.preview.fit_contain", "完整显示"), "contain");
            fitSeg.AddOption("cover", Localization.T("card_img.preview.fit_cover", "铺满裁切"), "cover");
            SyncFitSegmentSelection();
            fitSeg.SelectedIndexChanged += delegate {
                if (updatingFitUi) return;
                string v = fitSeg.SelectedValue;
                if (!String.IsNullOrEmpty(v)) {
                    selectedFit = v;
                    previewCard.SetPreviewCardImage(preparedBitmap, preparedHasTransparency, selectedFit);
                }
            };

            var fitHint = Caption(Localization.T("card_img.preview.fit_hint", "透明抠图推荐「完整显示」，桌面实拍推荐「铺满裁切」"), false, true);
            fitHint.MaximumSize = new Size(260, 0);
            fitHint.Margin = new Padding(0, 0, 0, 10);

            var themeLbl = Caption(Localization.T("card_img.preview.theme_label", "预览背景"), false, false, true);
            themeSeg = new ThemedSegments(Theme) { Name = "PreviewThemeSegments", Dock = DockStyle.Top, Margin = new Padding(0, 4, 0, 10) };
            themeSeg.AddOption("light", Localization.T("card_img.preview.theme_light", "浅色"), "light");
            themeSeg.AddOption("dark", Localization.T("card_img.preview.theme_dark", "深色"), "dark");
            SyncThemeSegmentSelection();
            themeSeg.SelectedIndexChanged += delegate {
                if (updatingThemeUi) return;
                string v = themeSeg.SelectedValue;
                if (!String.IsNullOrEmpty(v)) {
                    SetPreviewDark(String.Equals(v, "dark", StringComparison.OrdinalIgnoreCase));
                }
            };

            var actionRow = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            var repickBtn = new ThemedButton(Theme, ThemedButtonKind.Secondary) {
                Name = "PreviewRepickButton",
                Text = Localization.T("card_img.preview.repick", "重新选图…"),
                AutoSize = true,
                Margin = new Padding(0, 0, 8, 6)
            };
            repickBtn.Click += delegate { PickAnotherImage(); };

            var packBtn = new ThemedButton(Theme, ThemedButtonKind.Secondary) {
                Name = "PreviewMaterialPackButton",
                Text = Localization.T("card_img.preview.pack_btn", "获取官方素材包 ▾"),
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            packBtn.Click += delegate {
                UpdateCloudMirrorMenu.Show(
                    packBtn,
                    OpenOfficialPackUrl,
                    CustomDeviceCardImageStore.OfficialCardImagePackMirrors,
                    CopyOfficialPackExtractCode);
            };
            actionRow.Controls.Add(repickBtn);
            actionRow.Controls.Add(packBtn);

            dropHintLabel = Caption(Localization.T("card_img.preview.drop_hint", "也可直接将新图片拖入此窗口替换预览"), false, true);
            dropHintLabel.Name = "PreviewDropHintLabel";
            dropHintLabel.MaximumSize = new Size(260, 0);
            dropHintLabel.Margin = new Padding(0, 0, 0, 6);

            errorLabel = Caption("", false, true);
            errorLabel.Name = "PreviewErrorLabel";
            errorLabel.ForeColor = Theme.Error;
            errorLabel.MaximumSize = new Size(260, 0);
            errorLabel.Visible = false;

            rightCol.Controls.Add(fitLbl, 0, 0);
            rightCol.Controls.Add(fitSeg, 0, 1);
            rightCol.Controls.Add(fitHint, 0, 2);
            rightCol.Controls.Add(themeLbl, 0, 3);
            rightCol.Controls.Add(themeSeg, 0, 4);
            rightCol.Controls.Add(actionRow, 0, 5);
            rightCol.Controls.Add(dropHintLabel, 0, 6);
            rightCol.Controls.Add(errorLabel, 0, 7);

            bodySplit.Controls.Add(previewStageFrame, 0, 0);
            bodySplit.Controls.Add(rightCol, 1, 0);

            var buttons = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = Padding.Empty
            };
            confirmBtn = new ThemedButton(Theme, ThemedButtonKind.Primary) {
                Name = "PreviewConfirmButton",
                Text = Localization.T("card_img.preview.confirm", "确认应用"),
                DialogResult = DialogResult.OK,
                AutoSize = true,
                Enabled = this.preparedBitmap != null
            };
            var cancelBtn = new ThemedButton(Theme) {
                Name = "PreviewCancelButton",
                Text = Localization.T("card_img.preview.cancel", "取消"),
                DialogResult = DialogResult.Cancel,
                AutoSize = true
            };
            buttons.Controls.AddRange(new Control[] { confirmBtn, cancelBtn });
            if (allowReset) {
                var resetBtn = new ThemedButton(Theme, ThemedButtonKind.Secondary) {
                    Name = "PreviewResetButton",
                    Text = Localization.T("card_img.preview.reset", "恢复默认"),
                    AutoSize = true,
                    Margin = new Padding(0, 0, 8, 0)
                };
                resetBtn.Click += delegate {
                    ResetRequested = true;
                    DialogResult = DialogResult.OK;
                    Close();
                };
                buttons.Controls.Add(resetBtn);
            }

            layout.Controls.Add(sub, 0, 0);
            layout.Controls.Add(bodySplit, 0, 1);
            layout.Controls.Add(buttons, 0, 2);
            Controls.Add(layout);
            WirePreviewDropHandlers(this);
            WirePreviewDropHandlers(layout);
            WirePreviewDropHandlers(bodySplit);
            WirePreviewDropHandlers(previewStageFrame);
            WirePreviewDropHandlers(previewCard);
            WirePreviewDropHandlers(rightCol);
            AcceptButton = confirmBtn;
            CancelButton = cancelBtn;
            ConfigureLayout(layout, buttons, delegate(int w) {
                int cardH = previewCard.Height + previewStageFrame.Padding.Vertical + previewStageFrame.Margin.Vertical;
                return sub.GetPreferredSize(new Size(w, 0)).Height + sub.Margin.Vertical + Math.Max(272, cardH) + 20;
            });
        }

        void WirePreviewDropHandlers(Control target) {
            if (target == null) return;
            target.DragEnter += OnPreviewDragEnter;
            target.DragDrop += OnPreviewDragDrop;
        }

        void OnPreviewDragEnter(object sender, DragEventArgs e) {
            e.Effect = ControlCenterOverviewCard.ExtractSupportedDroppedImagePath(e.Data) != null
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }

        void OnPreviewDragDrop(object sender, DragEventArgs e) {
            TryHandleDroppedData(e.Data);
        }

        internal bool TryHandleDroppedData(IDataObject data) {
            string path = ControlCenterOverviewCard.ExtractSupportedDroppedImagePath(data);
            if (String.IsNullOrEmpty(path)) return false;
            return TryLoadPreviewFile(path);
        }

        void SyncThemeSegmentSelection() {
            if (themeSeg == null) return;
            updatingThemeUi = true;
            try {
                themeSeg.SelectedIndex = previewDark ? 1 : 0;
            } finally {
                updatingThemeUi = false;
            }
        }

        internal void SetPreviewDark(bool isDark) {
            previewDark = isDark;
            var nextPal = ThemePalette.For(themeStyleKey, isDark);
            previewCard.SetPreviewTheme(nextPal, isDark);
            if (previewStageFrame != null) previewStageFrame.BackColor = nextPal.WindowBackground;
            SyncThemeSegmentSelection();
        }

        void SyncFitSegmentSelection() {
            updatingFitUi = true;
            try {
                fitSeg.SelectedIndex = String.Equals(selectedFit, "cover", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            } finally {
                updatingFitUi = false;
            }
        }

        void OpenOfficialPackUrl(string url) {
            if (this.openLink != null) this.openLink(url);
            else ControlCenterTokens.SafeOpenWebUrl(url);
        }

        void CopyOfficialPackExtractCode(string code) {
            if (String.IsNullOrEmpty(code)) return;
            if (CopyExtractCodeOverride != null) CopyExtractCodeOverride(code);
            else UpdateCloudMirrorMenu.CopyExtractCodeSafely(code);
            if (dropHintLabel != null && !dropHintLabel.IsDisposed) {
                dropHintLabel.Text = Localization.Format("card_img.pack.extract_copied", "已复制素材库提取码（{0}），正在打开网盘…", code);
            }
        }

        internal ContextMenuStrip CreatePackMirrorMenu() {
            return UpdateCloudMirrorMenu.Create(
                OpenOfficialPackUrl,
                CustomDeviceCardImageStore.OfficialCardImagePackMirrors,
                CopyOfficialPackExtractCode);
        }

        void PickAnotherImage() {
            string chosen = null;
            if (pickFileOverride != null) {
                chosen = pickFileOverride();
            } else {
                using (var dlg = new OpenFileDialog()) {
                    dlg.Title = Localization.T("card_img.dialog.title", "选择设备卡片图片（.png / .jpg / .bmp）");
                    dlg.Filter = Localization.T("card_img.dialog.filter", "图片文件 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp");
                    dlg.CheckFileExists = true;
                    dlg.Multiselect = false;
                    if (dlg.ShowDialog(this) == DialogResult.OK) chosen = dlg.FileName;
                }
            }
            if (!String.IsNullOrWhiteSpace(chosen)) {
                TryLoadPreviewFile(chosen);
            }
        }

        internal bool TryLoadPreviewFile(string path) {
            Bitmap nextBmp;
            bool nextTrans;
            string err;
            if (!CustomDeviceCardImageStore.TryPreparePreview(path, out nextBmp, out nextTrans, out err) || nextBmp == null) {
                errorLabel.Text = err ?? Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效");
                errorLabel.Visible = true;
                return false;
            }
            if (ownsPreparedBitmap && preparedBitmap != null && !ReferenceEquals(preparedBitmap, nextBmp)) {
                preparedBitmap.Dispose();
            }
            preparedBitmap = nextBmp;
            ownsPreparedBitmap = true;
            preparedHasTransparency = nextTrans;
            imageChanged = true;
            selectedFit = nextTrans ? "contain" : "cover";
            SyncFitSegmentSelection();
            errorLabel.Visible = false;
            confirmBtn.Enabled = true;
            previewCard.SetPreviewCardImage(preparedBitmap, preparedHasTransparency, selectedFit);
            return true;
        }

        protected override void Dispose(bool disposing) {
            if (disposing && ownsPreparedBitmap && preparedBitmap != null) {
                preparedBitmap.Dispose();
                preparedBitmap = null;
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class ControlCenterSwatchCard : Control {
        readonly string styleKey;
        readonly string styleName;
        readonly bool isNew;
        readonly float dpi;
        ThemePalette hostPalette;
        bool dark;
        bool selected, hovered;

        internal event EventHandler Chosen;

        internal ControlCenterSwatchCard(string styleKey, string styleName, bool isNew, ThemePalette hostPalette, bool dark, float dpi = 1f) {
            this.styleKey = styleKey;
            this.styleName = styleName;
            this.isNew = isNew;
            this.hostPalette = hostPalette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleName = styleName + "配色";
            AccessibleRole = AccessibleRole.RadioButton;
            Size = ControlCenterTokens.Sz(92, 76, this.dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = hostPalette.Card;
        }

        internal string StyleKey { get { return styleKey; } }

        internal void UpdateState(ThemePalette nextHost, bool isDark, bool isSelected) {
            hostPalette = nextHost;
            dark = isDark;
            selected = isSelected;
            BackColor = hostPalette.Card;
            Invalidate();
        }

        void Activate() { if (Chosen != null) Chosen(this, EventArgs.Empty); }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Activate(); }
        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; Activate(); }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(BackColor);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 18f || lh <= 4f) return;
                var card = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                Color fill = hovered && !VisualDesign.HighContrast ? hostPalette.RaisedSurface : hostPalette.Card;
                CompactRenderer.Fill(g, card, fill, 8f);
                // Only the chosen swatch keeps a crisp outline; the others fade to a hairline so five cards do not read as five boxes.
                Color border = selected || VisualDesign.HighContrast ? hostPalette.Foreground : Color.FromArgb(dark ? 70 : 90, hostPalette.Border);
                using (var path = VisualDesign.RoundRect(card.X, card.Y, card.Width, card.Height, 8f))
                using (var pen = new Pen(border, selected ? 1.5f : 1f)) g.DrawPath(pen, path);

                var preview = ThemePalette.For(styleKey, dark);
                var chips = new RectangleF(8, 8, lw - 16, 34);
                if (!VisualDesign.HighContrast) {
                    float third = chips.Width / 3f;
                    using (var clip = VisualDesign.RoundRect(chips.X, chips.Y, chips.Width, chips.Height, 5f)) {
                        var state = g.Save();
                        g.SetClip(clip);
                        using (var b1 = new SolidBrush(preview.WindowBackground)) g.FillRectangle(b1, chips.X, chips.Y, third + 1, chips.Height);
                        using (var b2 = new SolidBrush(preview.Track)) g.FillRectangle(b2, chips.X + third, chips.Y, third + 1, chips.Height);
                        Color c3 = styleKey == "graphite" ? ThemePalette.LevelColorFor("graphite", 90, dark) : preview.Accent;
                        using (var b3 = new SolidBrush(c3)) g.FillRectangle(b3, chips.X + third * 2, chips.Y, third + 2, chips.Height);
                        g.Restore(state);
                    }
                    using (var borderPath = VisualDesign.RoundRect(chips.X, chips.Y, chips.Width, chips.Height, 5f))
                    using (var pen = new Pen(Color.FromArgb(40, hostPalette.Border), 1f)) g.DrawPath(pen, borderPath);
                } else {
                    using (var pen = new Pen(hostPalette.Foreground, 1))
                    using (var path = VisualDesign.RoundRect(chips.X, chips.Y, chips.Width, chips.Height, 5f)) g.DrawPath(pen, path);
                }
                string caption = styleName;
                CompactRenderer.DrawLabel(g, caption, new RectangleF(4, 46, lw - 8, 20), 12f, selected, selected ? hostPalette.Foreground : ControlCenterTokens.SecondaryText(hostPalette, dark), StringAlignment.Center);
                if (Focused && ShowFocusCues) CompactRenderer.Outline(g, card, hostPalette.Accent, 1);
            } finally { g.Restore(st); }
        }
    }

    internal sealed class ControlCenterSkinGalleryCard : Control {
        readonly SkinPluginEntry entry;
        readonly ThemePalette palette;
        readonly bool dark;
        readonly bool selected;
        readonly bool pluginRunning;
        readonly float dpi;
        bool hovered;

        internal event EventHandler Chosen;

        internal ControlCenterSkinGalleryCard(SkinPluginEntry entry, ThemePalette palette, bool dark, bool selected, bool pluginRunning, float dpi = 1f) {
            this.entry = entry;
            this.palette = palette;
            this.dark = dark;
            this.selected = selected;
            this.pluginRunning = pluginRunning;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleName = (entry.DisplayName ?? entry.FileName) + "桌面插件皮肤";
            AccessibleRole = AccessibleRole.RadioButton;
            Name = "SkinGalleryCard_" + Path.GetFileNameWithoutExtension(entry.FileName ?? "skin");
            Height = ControlCenterTokens.Px(106, this.dpi);
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.WindowBackground;
        }

        internal string SkinFileName { get { return entry.FileName; } }

        void Activate() { if (Chosen != null) Chosen(this, EventArgs.Empty); }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Activate(); }
        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; Activate(); }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(palette.WindowBackground);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;

                var card = new RectangleF(1f, 1f, Math.Max(20f, lw - 2f), Math.Max(20f, lh - 2f));
                Color surface = VisualDesign.HighContrast
                    ? (selected ? palette.Selected : palette.Card)
                    : (hovered ? palette.RaisedSurface : palette.Card);
                CompactRenderer.Fill(g, card, surface, 11f);

                Color emerald = ThemePalette.LevelColor(90, dark);
                if (selected && !VisualDesign.HighContrast) {
                    Color tint = pluginRunning ? emerald : palette.Accent;
                    CompactRenderer.Fill(g, card, Color.FromArgb(dark ? 20 : 12, tint), 11f);
                }

                Color borderColor = selected
                    ? (VisualDesign.HighContrast ? palette.SelectedForeground : (pluginRunning ? Color.FromArgb(dark ? 195 : 210, emerald) : Color.FromArgb(dark ? 175 : 190, palette.Accent)))
                    : (VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(hovered ? (dark ? 96 : 112) : (dark ? 54 : 68), palette.Border));
                using (var borderPath = VisualDesign.RoundRect(card.X, card.Y, card.Width, card.Height, 11f))
                using (var borderPen = new Pen(borderColor, selected ? 1.6f : 1f)) {
                    g.DrawPath(borderPen, borderPath);
                }

                var thumbRect = new RectangleF(12f, 12f, 108f, Math.Max(48f, lh - 24f));
                DrawMiniPreview(g, thumbRect, entry.FileName ?? "", dark, palette);

                float textX = thumbRect.Right + 13f;
                float textRight = lw - 12f;
                float textW = Math.Max(40f, textRight - textX);

                string badgeText = selected
                    ? (pluginRunning ? "运行中" : "已选用")
                    : (entry.IsUserCustom ? "自定义" : null);
                float badgeW = 0f;
                if (!String.IsNullOrEmpty(badgeText)) {
                    bool showLiveDot = selected && pluginRunning && !VisualDesign.HighContrast;
                    badgeW = showLiveDot ? 58f : 48f;
                    var badgeRect = new RectangleF(textRight - badgeW, 12f, badgeW, 20f);
                    Color badgeBg = selected
                        ? (pluginRunning
                            ? Color.FromArgb(dark ? 42 : 26, emerald)
                            : Color.FromArgb(dark ? 34 : 18, palette.Accent))
                        : Color.FromArgb(dark ? 32 : 18, palette.Foreground);
                    Color badgeFg = selected
                        ? (pluginRunning ? emerald : palette.Foreground)
                        : ControlCenterTokens.SecondaryText(palette, dark);
                    if (VisualDesign.HighContrast) {
                        badgeBg = palette.Card;
                        badgeFg = palette.Foreground;
                    }
                    CompactRenderer.Fill(g, badgeRect, badgeBg, 10f);
                    if (!VisualDesign.HighContrast && selected) {
                        using (var bp = VisualDesign.RoundRect(badgeRect.X, badgeRect.Y, badgeRect.Width, badgeRect.Height, 10f))
                        using (var pen = new Pen(Color.FromArgb(dark ? 72 : 54, pluginRunning ? emerald : palette.Accent), 0.9f)) {
                            g.DrawPath(pen, bp);
                        }
                    }
                    if (showLiveDot) {
                        using (var dotB = new SolidBrush(emerald)) {
                            g.FillEllipse(dotB, badgeRect.X + 8f, badgeRect.Y + 7f, 5.5f, 5.5f);
                        }
                        CompactRenderer.DrawLabel(g, badgeText, new RectangleF(badgeRect.X + 15f, badgeRect.Y, badgeRect.Width - 19f, badgeRect.Height), 10.5f, true, badgeFg, StringAlignment.Center);
                    } else {
                        CompactRenderer.DrawLabel(g, badgeText, badgeRect, 10.5f, true, badgeFg, StringAlignment.Center);
                    }
                }

                Color titleColor = VisualDesign.HighContrast && selected ? palette.SelectedForeground : palette.Foreground;
                Color secColor = VisualDesign.HighContrast && selected ? palette.SelectedForeground : ControlCenterTokens.SecondaryText(palette, dark);
                string title = String.IsNullOrWhiteSpace(entry.DisplayName) ? Path.GetFileNameWithoutExtension(entry.FileName ?? "") : entry.DisplayName;
                float titleW = Math.Max(30f, textW - (badgeW > 0f ? badgeW + 6f : 0f));
                CompactRenderer.DrawLabel(g, title, new RectangleF(textX, 11f, titleW, 21f), 13.5f, true, titleColor, StringAlignment.Near);

                // Subtle micro-pill tag chip
                string tag = String.IsNullOrWhiteSpace(entry.Tag) ? (entry.IsUserCustom ? "自定义 JSON" : "内置皮肤") : entry.Tag;
                using (var tagFont = new Font("Microsoft YaHei UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel)) {
                    SizeF tagSz = g.MeasureString(tag, tagFont);
                    float chipW = Math.Min(textW, Math.Max(48f, tagSz.Width + 10f));
                    var chipRect = new RectangleF(textX, 35f, chipW, 18f);
                    if (!VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, chipRect, Color.FromArgb(dark ? 20 : 12, palette.Foreground), 5f);
                        using (var cp = VisualDesign.RoundRect(chipRect.X, chipRect.Y, chipRect.Width, chipRect.Height, 5f))
                        using (var pen = new Pen(Color.FromArgb(dark ? 28 : 20, palette.Foreground), 0.8f)) {
                            g.DrawPath(pen, cp);
                        }
                    }
                    CompactRenderer.DrawLabel(g, tag, chipRect, 11f, false, secColor, StringAlignment.Center);
                }

                string desc = String.IsNullOrWhiteSpace(entry.Description) ? entry.FileName : entry.Description;
                using (var descFont = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var descBrush = new SolidBrush(secColor))
                using (var sf = new StringFormat(StringFormatFlags.LineLimit) { Trimming = StringTrimming.EllipsisWord }) {
                    g.DrawString(desc, descFont, descBrush, new RectangleF(textX, 58f, textW, Math.Max(30f, lh - 66f)), sf);
                }

                if (Focused && ShowFocusCues) {
                    CompactRenderer.Outline(g, card, palette.Accent, 1f);
                }
            } finally { g.Restore(st); }
        }

        static void DrawMiniPreview(Graphics g, RectangleF r, string fileName, bool dark, ThemePalette hostPalette) {
            if (VisualDesign.HighContrast) {
                using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 8f))
                using (var pen = new Pen(hostPalette.Foreground, 1f)) {
                    g.DrawPath(pen, p);
                }
                CompactRenderer.DrawLabel(g, "UI", r, 12f, true, hostPalette.Foreground, StringAlignment.Center);
                return;
            }
            string key = (fileName ?? "").ToLowerInvariant();
            using (var clip = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 8f)) {
                var state = g.Save();
                g.SetClip(clip);

                if (key == "bento-glass.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(20, 32, 54), Color.FromArgb(10, 15, 28), 145f)) {
                        g.FillRectangle(bg, r);
                    }
                    // Top header bar + mini status pill
                    using (var dot = new SolidBrush(Color.FromArgb(52, 211, 153))) g.FillEllipse(dot, r.X + 7f, r.Y + 7f, 4f, 4f);
                    CompactRenderer.Fill(g, new RectangleF(r.X + 14f, r.Y + 7.5f, 22f, 3f), Color.FromArgb(170, 241, 245, 249), 1.5f);
                    CompactRenderer.Fill(g, new RectangleF(r.Right - 36f, r.Y + 5.5f, 29f, 7f), Color.FromArgb(54, 56, 189, 248), 3.5f);

                    Color[] rings = { Color.FromArgb(52, 211, 153), Color.FromArgb(56, 189, 248), Color.FromArgb(251, 113, 133), Color.FromArgb(52, 211, 153) };
                    float[] sweeps = { 320f, 210f, 55f, 270f };
                    float tw = (r.Width - 18f) / 2f;
                    float th = (r.Height - 25f) / 2f;
                    for (int i = 0; i < 4; i++) {
                        float cx = r.X + 6f + (i % 2) * (tw + 6f);
                        float cy = r.Y + 16f + (i / 2) * (th + 4.5f);
                        CompactRenderer.Fill(g, new RectangleF(cx, cy, tw, th), Color.FromArgb(26, 255, 255, 255), 5f);
                        using (var tileBorder = VisualDesign.RoundRect(cx, cy, tw, th, 5f))
                        using (var bp = new Pen(Color.FromArgb(30, 255, 255, 255), 0.7f)) g.DrawPath(bp, tileBorder);
                        using (var pTrack = new Pen(Color.FromArgb(44, 255, 255, 255), 2.1f))
                        using (var pArc = new Pen(rings[i], 2.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                            var rr = new RectangleF(cx + 5.5f, cy + (th - 14f) / 2f, 14f, 14f);
                            g.DrawEllipse(pTrack, rr);
                            g.DrawArc(pArc, rr, -90f, sweeps[i]);
                        }
                        CompactRenderer.Fill(g, new RectangleF(cx + 24f, cy + th * 0.34f, Math.Max(8f, tw - 30f), 3f), Color.FromArgb(195, 241, 245, 249), 1.5f);
                        CompactRenderer.Fill(g, new RectangleF(cx + 24f, cy + th * 0.58f, Math.Max(6f, tw - 35f), 2.2f), Color.FromArgb(115, 148, 163, 184), 1f);
                    }
                } else if (key == "daylight-glass.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(212, 229, 248), Color.FromArgb(236, 244, 254), 145f)) {
                        g.FillRectangle(bg, r);
                    }
                    var inner = new RectangleF(r.X + 6f, r.Y + 5f, r.Width - 12f, r.Height - 10f);
                    CompactRenderer.Fill(g, inner, Color.FromArgb(238, 255, 255, 255), 7f);
                    using (var ip = VisualDesign.RoundRect(inner.X, inner.Y, inner.Width, inner.Height, 7f))
                    using (var pen = new Pen(Color.FromArgb(42, 100, 116, 139), 0.8f)) g.DrawPath(pen, ip);
                    using (var dot = new SolidBrush(Color.FromArgb(16, 185, 129))) g.FillEllipse(dot, inner.X + 7f, inner.Y + 6.5f, 4f, 4f);
                    CompactRenderer.Fill(g, new RectangleF(inner.X + 14f, inner.Y + 7f, 28f, 3f), Color.FromArgb(200, 15, 23, 42), 1.5f);
                    Color[] bars = { Color.FromArgb(16, 185, 129), Color.FromArgb(2, 132, 199), Color.FromArgb(220, 38, 38) };
                    float[] pcts = { 0.88f, 0.58f, 0.22f };
                    for (int i = 0; i < 3; i++) {
                        float y = inner.Y + 15f + i * 17f;
                        CompactRenderer.Fill(g, new RectangleF(inner.X + 6f, y, inner.Width - 12f, 14f), Color.FromArgb(248, 250, 252), 4f);
                        CompactRenderer.Fill(g, new RectangleF(inner.X + 9f, y + 3f, 8f, 8f), Color.FromArgb(226, 232, 240), 2.5f);
                        CompactRenderer.Fill(g, new RectangleF(inner.X + 20f, y + 3.5f, 30f, 2.6f), Color.FromArgb(190, 15, 23, 42), 1.2f);
                        CompactRenderer.Fill(g, new RectangleF(inner.X + 20f, y + 8.5f, inner.Width - 32f, 3f), Color.FromArgb(226, 232, 240), 1.5f);
                        CompactRenderer.Fill(g, new RectangleF(inner.X + 20f, y + 8.5f, (inner.Width - 32f) * pcts[i], 3f), bars[i], 1.5f);
                    }
                } else if (key == "nothing-matrix.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(22, 23, 27), Color.FromArgb(13, 14, 17), 180f)) g.FillRectangle(bg, r);
                    using (var red = new SolidBrush(Color.FromArgb(225, 29, 72))) g.FillEllipse(red, r.X + 8f, r.Y + 8f, 4.5f, 4.5f);
                    CompactRenderer.Fill(g, new RectangleF(r.X + 16f, r.Y + 8.5f, 34f, 3f), Color.FromArgb(145, 161, 161, 170), 1.5f);
                    using (var dotB = new SolidBrush(Color.FromArgb(90, 255, 255, 255))) {
                        for (int dr = 0; dr < 2; dr++) for (int dc = 0; dc < 5; dc++) g.FillEllipse(dotB, r.Right - 28f + dc * 4.2f, r.Y + 7f + dr * 4.2f, 2f, 2f);
                    }
                    using (var div = new Pen(Color.FromArgb(28, 255, 255, 255), 0.8f)) g.DrawLine(div, r.X + 8f, r.Y + 18f, r.Right - 8f, r.Y + 18f);
                    Color[] rowColors = { Color.FromArgb(248, 250, 252), Color.FromArgb(56, 189, 248) };
                    int[] litCounts = { 9, 6 };
                    for (int row = 0; row < 2; row++) {
                        float ry = r.Y + 24f + row * 25f;
                        CompactRenderer.Fill(g, new RectangleF(r.X + 7f, ry, r.Width - 14f, 21f), Color.FromArgb(16, 255, 255, 255), 5f);
                        CompactRenderer.Fill(g, new RectangleF(r.X + 11f, ry + 4.5f, 36f, 2.8f), Color.FromArgb(190, 244, 244, 245), 1.2f);
                        for (int col = 0; col < 10; col++) {
                            Color segCol = col < litCounts[row] ? rowColors[row] : Color.FromArgb(34, 255, 255, 255);
                            CompactRenderer.Fill(g, new RectangleF(r.X + 11f + col * 8.6f, ry + 11.5f, 6.2f, 5f), segCol, 2f);
                        }
                    }
                } else if (key == "analog-rack.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(241, 239, 233), Color.FromArgb(224, 220, 210), 180f)) g.FillRectangle(bg, r);
                    using (var orange = new SolidBrush(Color.FromArgb(234, 88, 12))) g.FillEllipse(orange, r.X + 7f, r.Y + 7f, 4f, 4f);
                    CompactRenderer.Fill(g, new RectangleF(r.X + 14f, r.Y + 7.5f, 34f, 2.8f), Color.FromArgb(165, 68, 64, 60), 1f);
                    CompactRenderer.Fill(g, new RectangleF(r.Right - 22f, r.Y + 5.5f, 15f, 7f), Color.FromArgb(234, 88, 12), 2f);
                    using (var div = new Pen(Color.FromArgb(36, 28, 25, 23), 0.8f)) g.DrawLine(div, r.X + 7f, r.Y + 16f, r.Right - 7f, r.Y + 16f);
                    Color[] dialCols = { Color.FromArgb(41, 37, 36), Color.FromArgb(234, 88, 12), Color.FromArgb(220, 38, 38) };
                    float[] dialSw = { 200f, 130f, 45f };
                    float cw = (r.Width - 20f) / 3f;
                    for (int i = 0; i < 3; i++) {
                        float cx = r.X + 6f + i * (cw + 4f);
                        CompactRenderer.Fill(g, new RectangleF(cx, r.Y + 21f, cw, r.Height - 27f), Color.FromArgb(185, 255, 255, 255), 5f);
                        float d = Math.Min(22f, cw - 6f);
                        var dial = new RectangleF(cx + (cw - d) / 2f, r.Y + 28f, d, d);
                        using (var track = new Pen(Color.FromArgb(44, 28, 25, 23), 2.4f))
                        using (var arc = new Pen(dialCols[i], 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                            g.DrawArc(track, dial, 155f, 230f);
                            g.DrawArc(arc, dial, 155f, dialSw[i]);
                        }
                        CompactRenderer.Fill(g, new RectangleF(cx + 4f, r.Bottom - 15f, cw - 8f, 3f), Color.FromArgb(110, 41, 37, 36), 1f);
                    }
                } else if (key == "cyber-telemetry.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(6, 20, 34), Color.FromArgb(3, 11, 20), 180f)) g.FillRectangle(bg, r);
                    using (var cyanPen = new Pen(Color.FromArgb(34, 211, 238), 1.6f)) {
                        float m = 5f, arm = 9f;
                        g.DrawLine(cyanPen, r.X + m, r.Y + m, r.X + m + arm, r.Y + m);
                        g.DrawLine(cyanPen, r.X + m, r.Y + m, r.X + m, r.Y + m + arm);
                        g.DrawLine(cyanPen, r.Right - m - arm, r.Y + m, r.Right - m, r.Y + m);
                        g.DrawLine(cyanPen, r.Right - m, r.Y + m, r.Right - m, r.Y + m + arm);
                        g.DrawLine(cyanPen, r.X + m, r.Bottom - m, r.X + m + arm, r.Bottom - m);
                        g.DrawLine(cyanPen, r.X + m, r.Bottom - m - arm, r.X + m, r.Bottom - m);
                        g.DrawLine(cyanPen, r.Right - m - arm, r.Bottom - m, r.Right - m, r.Bottom - m);
                        g.DrawLine(cyanPen, r.Right - m, r.Bottom - m - arm, r.Right - m, r.Bottom - m);
                    }
                    CompactRenderer.Fill(g, new RectangleF(r.X + 12f, r.Y + 11f, 36f, 2.5f), Color.FromArgb(200, 34, 211, 238), 1f);
                    Color[] cCols = { Color.FromArgb(34, 211, 238), Color.FromArgb(251, 191, 36), Color.FromArgb(244, 63, 94) };
                    int[] cLits = { 8, 5, 2 };
                    for (int row = 0; row < 3; row++) {
                        float ry = r.Y + 20f + row * 17.5f;
                        CompactRenderer.Fill(g, new RectangleF(r.X + 11f, ry, r.Width - 22f, 14f), Color.FromArgb(115, 12, 35, 56), 2.5f);
                        CompactRenderer.Fill(g, new RectangleF(r.X + 11f, ry + 2f, 2.2f, 10f), cCols[row], 1f);
                        for (int s = 0; s < 8; s++) {
                            Color sc = s < cLits[row] ? cCols[row] : Color.FromArgb(34, 34, 211, 238);
                            CompactRenderer.Fill(g, new RectangleF(r.X + 17f + s * 9.5f, ry + 7.5f, 7f, 3.8f), sc, 1f);
                        }
                    }
                } else if (key == "mond-minimal.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(34, 58, 86), Color.FromArgb(148, 112, 98), 145f)) {
                        g.FillRectangle(bg, r);
                    }
                    float half = r.Width * 0.5f;
                    CompactRenderer.DrawLabel(g, "94%", new RectangleF(r.X + 3f, r.Y + 14f, half - 5f, 26f), 17f, false, Color.White, StringAlignment.Center);
                    CompactRenderer.Fill(g, new RectangleF(r.X + (half - 20f) / 2f, r.Y + 42f, 20f, 2f), Color.FromArgb(52, 211, 153), 1f);
                    CompactRenderer.DrawLabel(g, "MOUSE", new RectangleF(r.X + 3f, r.Y + 48f, half - 5f, 14f), 8f, true, Color.FromArgb(230, 255, 255, 255), StringAlignment.Center);

                    using (var div = new Pen(Color.FromArgb(125, 255, 255, 255), 0.9f)) {
                        g.DrawLine(div, r.X + half, r.Y + 18f, r.X + half, r.Bottom - 18f);
                    }

                    CompactRenderer.DrawLabel(g, "58%", new RectangleF(r.X + half + 2f, r.Y + 14f, half - 5f, 26f), 17f, false, Color.White, StringAlignment.Center);
                    CompactRenderer.Fill(g, new RectangleF(r.X + half + (half - 20f) / 2f, r.Y + 42f, 20f, 2f), Color.FromArgb(125, 211, 252), 1f);
                    CompactRenderer.DrawLabel(g, "AUDIO", new RectangleF(r.X + half + 2f, r.Y + 48f, half - 5f, 14f), 8f, true, Color.FromArgb(230, 255, 255, 255), StringAlignment.Center);
                } else if (key == "glass-minimal.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(32, 41, 58), Color.FromArgb(19, 25, 38), 135f)) {
                        g.FillRectangle(bg, r);
                    }
                    CompactRenderer.Fill(g, new RectangleF(r.X + 8f, r.Y + 27f, r.Width - 16f, 26f), Color.FromArgb(175, 15, 23, 42), 13f);
                    using (var dot1 = new SolidBrush(Color.FromArgb(52, 211, 153))) g.FillEllipse(dot1, r.X + 16f, r.Y + 37f, 6f, 6f);
                    using (var dot2 = new SolidBrush(Color.FromArgb(56, 189, 248))) g.FillEllipse(dot2, r.X + 56f, r.Y + 37f, 6f, 6f);
                    CompactRenderer.DrawLabel(g, "94%", new RectangleF(r.X + 24f, r.Y + 31f, 30f, 18f), 10f, true, Color.White, StringAlignment.Near);
                    CompactRenderer.DrawLabel(g, "58%", new RectangleF(r.X + 64f, r.Y + 31f, 30f, 18f), 10f, true, Color.White, StringAlignment.Near);
                } else if (key == "neon-hud-rings.json") {
                    using (var bg = new SolidBrush(Color.FromArgb(12, 16, 28))) g.FillRectangle(bg, r);
                    Color[] neon = { Color.FromArgb(52, 211, 153), Color.FromArgb(34, 211, 238), Color.FromArgb(245, 158, 11) };
                    for (int i = 0; i < 3; i++) {
                        var rr = new RectangleF(r.X + 12f + i * 30f, r.Y + 27f, 24f, 24f);
                        using (var pt = new Pen(Color.FromArgb(38, 255, 255, 255), 2.4f)) g.DrawEllipse(pt, rr);
                        using (var p = new Pen(neon[i], 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(p, rr, -90f, 285f - i * 65f);
                    }
                } else if (key == "vertical-bars-card.json") {
                    using (var bg = new SolidBrush(Color.FromArgb(20, 24, 34))) g.FillRectangle(bg, r);
                    float[] hs = { 42f, 30f, 18f };
                    Color[] cs = { Color.FromArgb(52, 211, 153), Color.FromArgb(96, 165, 250), Color.FromArgb(251, 191, 36) };
                    for (int i = 0; i < 3; i++) {
                        float x = r.X + 22f + i * 26f;
                        CompactRenderer.Fill(g, new RectangleF(x, r.Y + 15f, 13f, 50f), Color.FromArgb(38, 255, 255, 255), 4f);
                        CompactRenderer.Fill(g, new RectangleF(x, r.Y + 65f - hs[i], 13f, hs[i]), cs[i], 4f);
                    }
                } else if (key == "desktop-corner-grid.json") {
                    using (var bg = new SolidBrush(Color.FromArgb(18, 22, 30))) g.FillRectangle(bg, r);
                    for (int i = 0; i < 4; i++) {
                        float x = r.X + 9f + (i % 2) * 47f;
                        float y = r.Y + 13f + (i / 2) * 29f;
                        CompactRenderer.Fill(g, new RectangleF(x, y, 42f, 23f), Color.FromArgb(32, 255, 255, 255), 5f);
                        CompactRenderer.Fill(g, new RectangleF(x + 5f, y + 6f, 22f, 2.5f), Color.FromArgb(175, 226, 232, 240), 1f);
                        CompactRenderer.Fill(g, new RectangleF(x + 5f, y + 15f, 29f - i * 4f, 3.2f), i == 3 ? Color.FromArgb(245, 158, 11) : Color.FromArgb(52, 211, 153), 1.5f);
                    }
                } else if (key == "supporter-amber-glass.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(44, 30, 16), Color.FromArgb(18, 13, 10), 135f)) {
                        g.FillRectangle(bg, r);
                    }
                    CompactRenderer.Fill(g, new RectangleF(r.X + 6f, r.Y + 7f, r.Width - 12f, r.Height - 14f), Color.FromArgb(38, 254, 243, 199), 8f);
                    using (var border = new Pen(Color.FromArgb(120, 245, 158, 11), 1f))
                    using (var gp = VisualDesign.RoundRect(r.X + 6f, r.Y + 7f, r.Width - 12f, r.Height - 14f, 8f)) {
                        g.DrawPath(border, gp);
                    }
                    CompactRenderer.DrawLabel(g, "✦ AMBER", new RectangleF(r.X + 12f, r.Y + 13f, r.Width - 24f, 12f), 6.5f, true, Color.FromArgb(252, 211, 77), StringAlignment.Near);
                    CompactRenderer.Fill(g, new RectangleF(r.X + 12f, r.Y + 30f, r.Width - 24f, 5f), Color.FromArgb(42, 255, 255, 255), 2.5f);
                    CompactRenderer.Fill(g, new RectangleF(r.X + 12f, r.Y + 30f, (r.Width - 24f) * 0.78f, 5f), Color.FromArgb(245, 158, 11), 2.5f);
                    CompactRenderer.Fill(g, new RectangleF(r.X + 12f, r.Y + 42f, r.Width - 24f, 5f), Color.FromArgb(42, 255, 255, 255), 2.5f);
                    CompactRenderer.Fill(g, new RectangleF(r.X + 12f, r.Y + 42f, (r.Width - 24f) * 0.56f, 5f), Color.FromArgb(251, 191, 36), 2.5f);
                    CompactRenderer.DrawLabel(g, "92%  ·  64%", new RectangleF(r.X + 12f, r.Y + 54f, r.Width - 24f, 13f), 7f, true, Color.FromArgb(235, 254, 243, 199), StringAlignment.Near);
                } else if (key == "supporter-aurora-pulse.json") {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(14, 34, 44), Color.FromArgb(9, 17, 28), 135f)) {
                        g.FillRectangle(bg, r);
                    }
                    CompactRenderer.Fill(g, new RectangleF(r.X + 6f, r.Y + 7f, r.Width - 12f, r.Height - 14f), Color.FromArgb(34, 255, 255, 255), 8f);
                    using (var aurora = new LinearGradientBrush(new RectangleF(r.X + 10f, r.Y + 12f, r.Width - 20f, 4f), Color.FromArgb(52, 211, 153), Color.FromArgb(56, 189, 248), 0f)) {
                        g.FillRectangle(aurora, r.X + 10f, r.Y + 12f, r.Width - 20f, 3.5f);
                    }
                    float[] widths = { 0.84f, 0.62f, 0.45f };
                    Color[] segColors = { Color.FromArgb(52, 211, 153), Color.FromArgb(45, 212, 191), Color.FromArgb(56, 189, 248) };
                    for (int i = 0; i < 3; i++) {
                        float yy = r.Y + 24f + i * 15f;
                        CompactRenderer.Fill(g, new RectangleF(r.X + 12f, yy, r.Width - 24f, 5.5f), Color.FromArgb(38, 255, 255, 255), 2.5f);
                        CompactRenderer.Fill(g, new RectangleF(r.X + 12f, yy, (r.Width - 24f) * widths[i], 5.5f), segColors[i], 2.5f);
                    }
                    using (var border = new Pen(Color.FromArgb(95, 56, 189, 248), 1f))
                    using (var gp = VisualDesign.RoundRect(r.X + 6f, r.Y + 7f, r.Width - 12f, r.Height - 14f, 8f)) {
                        g.DrawPath(border, gp);
                    }
                } else if (key == "supporter-sakura-bloom.json" || key == "supporter-starlit-ink.json") {
                    bool sakura = key == "supporter-sakura-bloom.json";
                    Color top = sakura ? Color.FromArgb(42, 21, 32) : Color.FromArgb(11, 16, 36);
                    Color bottom = sakura ? Color.FromArgb(26, 20, 38) : Color.FromArgb(20, 26, 56);
                    Color accent = sakura ? Color.FromArgb(244, 114, 182) : Color.FromArgb(252, 211, 77);
                    Color soft = sakura ? Color.FromArgb(251, 207, 232) : Color.FromArgb(253, 230, 138);
                    using (var bg = new LinearGradientBrush(r, top, bottom, 135f)) {
                        g.FillRectangle(bg, r);
                    }
                    CompactRenderer.Fill(g, new RectangleF(r.X + 6f, r.Y + 7f, r.Width - 12f, r.Height - 14f), Color.FromArgb(34, 255, 255, 255), 8f);
                    using (var border = new Pen(Color.FromArgb(110, accent), 1f))
                    using (var gp = VisualDesign.RoundRect(r.X + 6f, r.Y + 7f, r.Width - 12f, r.Height - 14f, 8f)) {
                        g.DrawPath(border, gp);
                    }
                    CompactRenderer.DrawLabel(g, sakura ? "❀ SAKURA" : "★ STARLIT", new RectangleF(r.X + 12f, r.Y + 13f, r.Width - 24f, 12f), 6.5f, true, soft, StringAlignment.Near);
                    for (int i = 0; i < 3; i++) {
                        float yy = r.Y + 30f + i * 13f;
                        CompactRenderer.Fill(g, new RectangleF(r.X + 12f, yy, r.Width - 24f, 5f), Color.FromArgb(38, 255, 255, 255), 2.5f);
                        CompactRenderer.Fill(g, new RectangleF(r.X + 12f, yy, (r.Width - 24f) * (0.8f - i * 0.2f), 5f), i == 0 ? accent : soft, 2.5f);
                    }
                } else {
                    using (var bg = new LinearGradientBrush(r, Color.FromArgb(24, 32, 48), Color.FromArgb(15, 23, 42), 135f)) {
                        g.FillRectangle(bg, r);
                    }
                    CompactRenderer.DrawLabel(g, "{ JSON }", r, 12f, true, Color.FromArgb(125, 211, 252), StringAlignment.Center);
                }
                g.Restore(state);
            }
            using (var borderPath = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 8f))
            using (var pen = new Pen(Color.FromArgb(dark ? 48 : 34, hostPalette.Foreground), 1f)) {
                g.DrawPath(pen, borderPath);
            }
        }
    }

    internal sealed class ControlCenterLivePreview : Control {
        readonly TrayContext owner;
        readonly float dpi;
        ThemePalette palette;
        bool dark;

        internal ControlCenterLivePreview(TrayContext owner, ThemePalette palette, bool dark, float dpi = 1f) {
            this.owner = owner;
            this.palette = palette;
            this.dark = dark;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            Size = ControlCenterTokens.Sz(300, 340, this.dpi);
            BackColor = palette.WindowBackground;
        }

        internal void ApplyTheme(ThemePalette next, bool isDark) {
            palette = next;
            dark = isDark;
            BackColor = palette.WindowBackground;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(palette.WindowBackground);
            float dpiScale = ControlCenterTokens.ScaleFor(this, dpi);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var layout = WirelessLayout.Build(owner, 0, Math.Max(220, (int)Math.Round(Height / dpiScale) - 24));
            var size = layout.Size;
            float availW = Math.Max(100f * dpiScale, Width - 18f * dpiScale);
            float availH = Math.Max(100f * dpiScale, Height - 18f * dpiScale);
            float scale = Math.Min(dpiScale, Math.Min(availW / Math.Max(1, size.Width), availH / Math.Max(1, size.Height)));
            float drawW = size.Width * scale;
            float drawH = size.Height * scale;
            float ox = Math.Max(8f * dpiScale, (Width - drawW) / 2f);
            float oy = 8f * dpiScale;
            float pad = 5f * dpiScale;
            var frame = new RectangleF(ox - pad, oy - pad, drawW + pad * 2f, drawH + pad * 2f);
            float radius = ControlCenterTokens.RadiusCard * dpiScale;
            // Frameless stage: a faint surface tint carries the real panel card, so the preview shows one outline instead of nested strokes.
            if (VisualDesign.HighContrast) {
                CompactRenderer.Fill(g, frame, palette.WindowBackground, radius);
                using (var border = VisualDesign.RoundRect(frame.X, frame.Y, frame.Width, frame.Height, radius))
                using (var pen = new Pen(palette.Border, Math.Max(1f, dpiScale))) g.DrawPath(pen, border);
            } else {
                CompactRenderer.Fill(g, frame, ThemePalette.Blend(palette.WindowBackground, palette.Foreground, dark ? 16 : 13), radius);
            }
            var state = g.Save();
            g.TranslateTransform(ox, oy);
            g.ScaleTransform(scale, scale);
            try {
                CompactRenderer.PaintWireless(g, owner, layout, dark, new PanelFeedback(), 1f);
            } catch (Exception) {
                CompactRenderer.DrawLabel(g, "实时预览暂不可用", new RectangleF(0, 0, size.Width, 40), 12f, false, ControlCenterTokens.SecondaryText(palette, dark), StringAlignment.Center);
            }
            g.Restore(state);
        }
    }

    internal sealed class ControlCenterPlacementPreview : Control {
        internal static readonly string[] BackdropPresetLabels = { "深色", "浅色", "彩色主题栏", "透明花纹" };

        readonly float dpi;
        ThemePalette palette;
        bool dark;
        int selectedMode;
        int backdropPreset;
        string trayIconStyle = "number";
        AudioBindings previewSettings;
        readonly MicroAnimationController previewAnim = new MicroAnimationController();
        readonly Timer animTimer;
        readonly System.Diagnostics.Stopwatch animClock = new System.Diagnostics.Stopwatch();
        double lastAnimMs;
        float lastSpotP;
        float lastEventT;
        int animCycleIndex;
        string activeAnimCaption;

        internal ControlCenterPlacementPreview(ThemePalette palette, bool dark, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.backdropPreset = dark ? 0 : 1;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.previewSettings = new AudioBindings();
            Size = ControlCenterTokens.Sz(600, 152, this.dpi);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;
            animClock.Start();
            animTimer = new Timer { Interval = 16 };
            animTimer.Tick += delegate { StepPreviewAnimation(); };
            SyncPreviewSlots(false);
        }

        internal int BackdropPreset { get { return backdropPreset; } }
        internal bool IsPreviewAnimating { get { return animTimer != null && animTimer.Enabled; } }
        internal string ActiveAnimCaption { get { return activeAnimCaption; } }

        internal void UpdatePreview(ThemePalette next, bool isDark, int mode, string iconStyle = null) {
            palette = next;
            dark = isDark;
            selectedMode = mode;
            if (!String.IsNullOrEmpty(iconStyle)) trayIconStyle = TrayConfiguration.NormalizeTrayIconStyle(iconStyle);
            BackColor = palette.Card;
            Invalidate();
        }

        internal void UpdateLiveState(ThemePalette next, bool isDark, int mode, AudioBindings settings, string trayStyleOverride = null) {
            palette = next;
            dark = isDark;
            selectedMode = mode;
            previewSettings = settings != null ? settings.Clone() : new AudioBindings();
            if (!String.IsNullOrEmpty(trayStyleOverride)) {
                trayIconStyle = TrayConfiguration.NormalizeTrayIconStyle(trayStyleOverride);
            } else {
                trayIconStyle = TrayConfiguration.NormalizeTrayIconStyle(previewSettings.TrayIconStyle);
            }
            BackColor = palette.Card;
            if (!animTimer.Enabled) {
                SyncPreviewSlots(false);
            }
            Invalidate();
        }

        internal void SetBackdropPreset(int preset) {
            int clamped = Math.Max(0, Math.Min(3, preset));
            if (backdropPreset == clamped) return;
            backdropPreset = clamped;
            Invalidate();
        }

        internal string TriggerNextPreviewAnimation() {
            var pref = previewSettings ?? new AudioBindings();
            var tb = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
            string layoutMode = TaskbarOverlaySettings.NormalizeLayoutMode(tb.LayoutMode);
            double nowMs = animClock.Elapsed.TotalMilliseconds;
            int maxDev = Math.Max(1, Math.Min(TaskbarOverlaySettings.MaxAllowedDevices, tb.MaxDevices));
            int step = animCycleIndex % 5;
            animCycleIndex++;

            if (step == 0) {
                var baseItems = BuildSampleTaskbarItems(maxDev, true, false, 65);
                previewAnim.ResetImmediate(baseItems, style, tb.ShowIcons, layoutMode);
                var chargeItems = BuildSampleTaskbarItems(maxDev, true, true, 65);
                previewAnim.SyncItems(chargeItems, style, tb.ShowIcons, true, nowMs, null, layoutMode);
                activeAnimCaption = "演示 · 插入充电";
            } else if (step == 1) {
                int pairCount = Math.Max(2, maxDev);
                var twoItems = BuildSampleTaskbarItems(pairCount, true, false, 88);
                previewAnim.ResetImmediate(twoItems, style, tb.ShowIcons, layoutMode);
                var oneItem = BuildSampleTaskbarItems(pairCount, false, false, 88);
                previewAnim.SyncItems(oneItem, style, tb.ShowIcons, true, nowMs, null, layoutMode);
                activeAnimCaption = "演示 · 设备断开收起";
            } else if (step == 2) {
                int pairCount = Math.Max(2, maxDev);
                var oneItem = BuildSampleTaskbarItems(pairCount, false, false, 88);
                previewAnim.ResetImmediate(oneItem, style, tb.ShowIcons, layoutMode);
                var twoItems = BuildSampleTaskbarItems(pairCount, true, false, 88);
                previewAnim.SyncItems(twoItems, style, tb.ShowIcons, true, nowMs, null, layoutMode);
                activeAnimCaption = "演示 · 外设重新连接";
            } else if (step == 3) {
                var items = BuildSampleTaskbarItems(maxDev, true, false, 92);
                previewAnim.ResetImmediate(items, style, tb.ShowIcons, layoutMode);
                previewAnim.TriggerEvent(MicroAnimEventType.FirstAdapt, "demo_mouse", nowMs);
                activeAnimCaption = "演示 · 新设备首次适配";
            } else {
                var chargingItems = BuildSampleTaskbarItems(maxDev, true, true, 99);
                previewAnim.ResetImmediate(chargingItems, style, tb.ShowIcons, layoutMode);
                var fullItems = BuildSampleTaskbarItems(maxDev, true, true, 100);
                previewAnim.SyncItems(fullItems, style, tb.ShowIcons, true, nowMs, null, layoutMode);
                activeAnimCaption = "演示 · 电量已充满";
            }

            lastAnimMs = nowMs;
            lastSpotP = 0f;
            lastEventT = 0f;
            if (IsHandleCreated && !IsDisposed) {
                animTimer.Start();
            } else {
                // Allow headless unit tests to advance a frame without a message loop.
                previewAnim.Step(0.016f, nowMs + 16.0, style, tb.ShowIcons, out lastSpotP, out lastEventT, layoutMode);
            }
            Invalidate();
            return activeAnimCaption;
        }

        void SyncPreviewSlots(bool animate) {
            var pref = previewSettings ?? new AudioBindings();
            var tb = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            int maxDev = Math.Max(1, Math.Min(TaskbarOverlaySettings.MaxAllowedDevices, tb.MaxDevices));
            var items = BuildSampleTaskbarItems(maxDev, true, false, 100, !tb.HideOfflineDevices);
            string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
            string layoutMode = TaskbarOverlaySettings.NormalizeLayoutMode(tb.LayoutMode);
            if (animate) {
                previewAnim.SyncItems(items, style, tb.ShowIcons, true, animClock.Elapsed.TotalMilliseconds, null, layoutMode);
            } else {
                previewAnim.ResetImmediate(items, style, tb.ShowIcons, layoutMode);
                lastSpotP = 0f;
                lastEventT = 0f;
            }
        }

        void StepPreviewAnimation() {
            if (IsDisposed || Disposing) {
                animTimer.Stop();
                return;
            }
            var pref = previewSettings ?? new AudioBindings();
            var tb = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
            string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
            string layoutMode = TaskbarOverlaySettings.NormalizeLayoutMode(tb.LayoutMode);
            double nowMs = animClock.Elapsed.TotalMilliseconds;
            float dt = (float)((nowMs - lastAnimMs) / 1000.0);
            lastAnimMs = nowMs;
            previewAnim.Step(dt, nowMs, style, tb.ShowIcons, out lastSpotP, out lastEventT, layoutMode);
            if (!previewAnim.IsAnimating) {
                animTimer.Stop();
                activeAnimCaption = null;
                lastSpotP = 0f;
                lastEventT = 0f;
            }
            Invalidate();
        }

        static List<TaskbarOverlayRenderer.Item> BuildSampleTaskbarItems(int maxDevices, bool includeSecond, bool firstCharging, int firstPercent, bool showSleepingSample = false) {
            var all = new[] {
                new TaskbarOverlayRenderer.Item { Id = "demo_mouse", Name = "ATK A9 Air+", Kind = "mouse", Percent = firstPercent, Fresh = true, Charging = firstCharging, Low = firstPercent <= 20 },
                new TaskbarOverlayRenderer.Item { Id = "demo_headset", Name = "Cloud III", Kind = "headset", Percent = 39, Fresh = !showSleepingSample, Charging = false, Low = false },
                new TaskbarOverlayRenderer.Item { Id = "demo_kb", Name = "NuPhy Air75", Kind = "keyboard", Percent = 72, Fresh = true, Charging = false, Low = false },
                new TaskbarOverlayRenderer.Item { Id = "demo_pad", Name = "Switch Pro", Kind = "gamepad", Percent = 84, Fresh = true, Charging = false, Low = false },
                new TaskbarOverlayRenderer.Item { Id = "demo_m2", Name = "GPW4", Kind = "mouse", Percent = 61, Fresh = true, Charging = false, Low = false },
                new TaskbarOverlayRenderer.Item { Id = "demo_h2", Name = "G735", Kind = "headset", Percent = 18, Fresh = true, Charging = false, Low = true }
            };
            var list = new List<TaskbarOverlayRenderer.Item>();
            int limit = Math.Max(1, Math.Min(all.Length, maxDevices));
            for (int i = 0; i < limit; i++) {
                if (!includeSecond && i == 1) continue;
                list.Add(all[i]);
            }
            return list;
        }

        static List<DesktopWidgetEntry> BuildSampleWidgetEntries(int maxDevices, bool firstCharging) {
            var all = new[] {
                new DesktopWidgetEntry { Id = "demo_mouse", Name = "ATK A9 Air+", Kind = "mouse", Percent = firstCharging ? 65 : 100, Fresh = true, Charging = firstCharging, Low = false },
                new DesktopWidgetEntry { Id = "demo_headset", Name = "Cloud III", Kind = "headset", Percent = 39, Fresh = true, Charging = false, Low = false },
                new DesktopWidgetEntry { Id = "demo_kb", Name = "NuPhy Air75", Kind = "keyboard", Percent = 72, Fresh = true, Charging = false, Low = false },
                new DesktopWidgetEntry { Id = "demo_pad", Name = "Switch Pro", Kind = "gamepad", Percent = 84, Fresh = true, Charging = false, Low = false },
                new DesktopWidgetEntry { Id = "demo_m2", Name = "GPW4", Kind = "mouse", Percent = 61, Fresh = true, Charging = false, Low = false },
                new DesktopWidgetEntry { Id = "demo_h2", Name = "G735", Kind = "headset", Percent = 18, Fresh = true, Charging = false, Low = true }
            };
            int limit = Math.Max(1, Math.Min(all.Length, maxDevices));
            var list = new List<DesktopWidgetEntry>(limit);
            for (int i = 0; i < limit; i++) list.Add(all[i]);
            return list;
        }

        internal static BackdropSample SimulatedWallpaperSample(int preset) {
            if (preset == 1) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 212, 224, 238),
                    RelativeLuminance = 0.74,
                    SpatialVariance = 0.004,
                    IsDarkBackdrop = false,
                    IsHighVariance = false,
                    FromScreenSample = true
                };
            }
            if (preset == 2) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 22, 62, 114),
                    RelativeLuminance = 0.052,
                    SpatialVariance = 0.006,
                    IsDarkBackdrop = true,
                    IsHighVariance = false,
                    FromScreenSample = true,
                    AccentColorized = true
                };
            }
            if (preset == 3) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 118, 128, 142),
                    RelativeLuminance = 0.24,
                    SpatialVariance = 0.088,
                    IsDarkBackdrop = true,
                    IsHighVariance = true,
                    FromScreenSample = true
                };
            }
            return new BackdropSample {
                AverageColor = Color.FromArgb(255, 28, 34, 44),
                RelativeLuminance = 0.018,
                SpatialVariance = 0.003,
                IsDarkBackdrop = true,
                IsHighVariance = false,
                FromScreenSample = true
            };
        }

        internal static BackdropSample SimulatedTaskbarSample(int preset) {
            if (preset == 1) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 242, 244, 248),
                    RelativeLuminance = 0.90,
                    SpatialVariance = 0.001,
                    IsDarkBackdrop = false,
                    IsHighVariance = false,
                    FromScreenSample = true
                };
            }
            if (preset == 2) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 16, 76, 138),
                    RelativeLuminance = 0.068,
                    SpatialVariance = 0.002,
                    IsDarkBackdrop = true,
                    IsHighVariance = false,
                    FromScreenSample = true,
                    AccentColorized = true
                };
            }
            if (preset == 3) {
                return new BackdropSample {
                    AverageColor = Color.FromArgb(255, 108, 118, 132),
                    RelativeLuminance = 0.21,
                    SpatialVariance = 0.072,
                    IsDarkBackdrop = true,
                    IsHighVariance = true,
                    FromScreenSample = true
                };
            }
            return new BackdropSample {
                AverageColor = Color.FromArgb(255, 24, 26, 30),
                RelativeLuminance = 0.012,
                SpatialVariance = 0.001,
                IsDarkBackdrop = true,
                IsHighVariance = false,
                FromScreenSample = true
            };
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            g.Clear(palette.Card);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 40f || lh <= 56f) return;
                var box = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                var pref = previewSettings ?? new AudioBindings();
                var wallSample = SimulatedWallpaperSample(backdropPreset);
                var tbSample = SimulatedTaskbarSample(backdropPreset);
                bool tbIsDark = tbSample.IsDarkBackdrop;

                using (var clip = VisualDesign.RoundRect(box.X, box.Y, box.Width, box.Height, ControlCenterTokens.RadiusCard)) {
                    var state = g.Save();
                    g.SetClip(clip);

                    // 1. Simulated wallpaper matching the chosen preset
                    if (backdropPreset == 1) {
                        using (var bg = new LinearGradientBrush(box, Color.FromArgb(228, 236, 246), Color.FromArgb(196, 212, 230), 145f)) g.FillRectangle(bg, box);
                    } else if (backdropPreset == 2) {
                        using (var bg = new LinearGradientBrush(box, Color.FromArgb(26, 68, 124), Color.FromArgb(14, 34, 68), 145f)) g.FillRectangle(bg, box);
                    } else if (backdropPreset == 3) {
                        using (var bg = new LinearGradientBrush(box, Color.FromArgb(34, 42, 58), Color.FromArgb(218, 224, 234), 25f)) g.FillRectangle(bg, box);
                        // High-variance geometric stripes so scrim / contrast behavior is unmistakably visible
                        for (int sx = -20; sx < (int)lw + 40; sx += 26) {
                            using (var stripe = new SolidBrush(Color.FromArgb(82, (sx / 26) % 2 == 0 ? Color.FromArgb(250, 250, 252) : Color.FromArgb(22, 26, 36)))) {
                                g.FillPolygon(stripe, new[] {
                                    new PointF(sx, 0f),
                                    new PointF(sx + 13f, 0f),
                                    new PointF(sx - 24f, lh),
                                    new PointF(sx - 37f, lh)
                                });
                            }
                        }
                    } else {
                        using (var bg = new LinearGradientBrush(box, Color.FromArgb(38, 46, 60), Color.FromArgb(20, 24, 32), 145f)) g.FillRectangle(bg, box);
                    }

                    // 2. Desktop widget live preview (Tab 1)
                    if (selectedMode == 1) {
                        var dwCfg = pref.DesktopWidget != null ? pref.DesktopWidget.Clone() : new DesktopWidgetSettings();
                        bool demoCharging = animTimer.Enabled && previewAnim.ActiveEvent == MicroAnimEventType.Charge;
                        var entries = BuildSampleWidgetEntries(dwCfg.MaxDevices, demoCharging);
                        string edge = DesktopWidgetGeometry.NormalizeEdge(dwCfg.DockEdge);
                        Size collapsed = DesktopWidgetGeometry.CollapsedLogicalSize(dwCfg.Style, entries.Count, false, "none", false, dwCfg.HiddenStyle);
                        float desktopH = Math.Max(16f, lh - 40f);
                        float maxW = Math.Max(40f, lw - 32f);
                        float fitScale = collapsed.Width > maxW ? Math.Max(0.1f, maxW / collapsed.Width) : 1f;
                        float drawW = collapsed.Width * fitScale;
                        float drawH = collapsed.Height * fitScale;
                        float wx = lw - drawW - 22f;
                        float wy = Math.Max(12f, (desktopH - drawH) * 0.45f);
                        if (edge == "left") { wx = 12f; }
                        else if (edge == "right") { wx = lw - drawW - 12f; }
                        else if (edge == "top") { wx = (lw - drawW) * 0.5f; wy = 10f; }
                        else if (edge == "bottom") { wx = (lw - drawW) * 0.5f; wy = Math.Max(10f, desktopH - drawH - 8f); }

                        bool previewWidgetDark = String.Equals(pref.Theme, "dark", StringComparison.OrdinalIgnoreCase)
                            ? true
                            : (String.Equals(pref.Theme, "light", StringComparison.OrdinalIgnoreCase) ? false : wallSample.IsDarkBackdrop);
                        var dwPal = ThemePalette.Current(previewWidgetDark);
                        var dwState = g.Save();
                        g.TranslateTransform(wx, wy);
                        if (fitScale < 0.999f) g.ScaleTransform(fitScale, fitScale);
                        DesktopWidgetRenderer.Paint(
                            g,
                            new SizeF(collapsed.Width, collapsed.Height),
                            entries,
                            dwPal,
                            previewWidgetDark,
                            dwCfg,
                            false,
                            false,
                            false,
                            null,
                            DesktopWidgetExpandedHit.Empty,
                            false,
                            wallSample,
                            pref.BatterySemanticColorMode);
                        g.Restore(dwState);

                        // Also show edge-hidden handle preview when AutoHideOnEdge is active
                        if (dwCfg.AutoHideOnEdge) {
                            string previewEdge = edge == "none" ? "right" : edge;
                            Size hiddenSz = DesktopWidgetGeometry.CollapsedLogicalSize(dwCfg.Style, entries.Count, false, previewEdge, true, dwCfg.HiddenStyle);
                            float hx = previewEdge == "left" ? 0f : (previewEdge == "right" ? lw - hiddenSz.Width : (lw - hiddenSz.Width) * 0.5f);
                            float hy = previewEdge == "top" ? 0f : (previewEdge == "bottom" ? desktopH - hiddenSz.Height : Math.Max(10f, (desktopH - hiddenSz.Height) * 0.5f));
                            var hiddenCfg = dwCfg.Clone();
                            hiddenCfg.DockEdge = previewEdge;
                            var hsState = g.Save();
                            g.TranslateTransform(hx, hy);
                            DesktopWidgetRenderer.Paint(
                                g,
                                new SizeF(hiddenSz.Width, hiddenSz.Height),
                                entries,
                                dwPal,
                                previewWidgetDark,
                                hiddenCfg,
                                false,
                                false,
                                true,
                                null,
                                DesktopWidgetExpandedHit.Empty,
                                false,
                                wallSample,
                                pref.BatterySemanticColorMode);
                            g.Restore(hsState);
                        }
                    }

                    // 3. Simulated taskbar strip
                    var tb = new RectangleF(0, lh - 40, lw, 40);
                    Color tbFill = backdropPreset == 3
                        ? Color.FromArgb(148, 28, 32, 42)
                        : Color.FromArgb(242, tbSample.AverageColor.R, tbSample.AverageColor.G, tbSample.AverageColor.B);
                    using (var tbBrush = new SolidBrush(tbFill)) g.FillRectangle(tbBrush, tb);
                    using (var topLine = new Pen(Color.FromArgb(tbIsDark ? 34 : 24, tbIsDark ? Color.White : Color.Black), 1f)) {
                        g.DrawLine(topLine, 0, lh - 40, lw, lh - 40);
                    }
                    float cx = Math.Min(lw * 0.36f, lw / 2f - 62f);
                    for (int i = 0; i < 4; i++) {
                        CompactRenderer.Fill(g, new RectangleF(cx + i * 22f, lh - 28f, 16f, 16f), Color.FromArgb(tbIsDark ? 48 : 34, tbIsDark ? Color.White : Color.Black), 4f);
                    }
                    Color tbFg = tbIsDark ? Color.FromArgb(238, 240, 244) : Color.FromArgb(28, 32, 38);
                    CompactRenderer.DrawLabel(g, "11:58\n2026/12/03", new RectangleF(lw - 78, lh - 38, 68, 36), 10f, false, tbFg, StringAlignment.Far);

                    // 4. Taskbar overlay live preview (Tab 2)
                    if (selectedMode == 2) {
                        var tbCfg = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
                        string style = MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle);
                        string layoutMode = TaskbarOverlaySettings.NormalizeLayoutMode(tbCfg.LayoutMode);
                        string semMode = MicroAnimationEngine.NormalizeSemanticMode(pref.BatterySemanticColorMode);
                        string surfaceMode = BackdropColorSampler.NormalizeSurfaceMode(tbCfg.SurfaceMode);
                        float pillW = Math.Max(layoutMode == "stacked" ? 48f : 74f, previewAnim.CurrentPillWidth);
                        float maxAvailW = Math.Max(90f, lw - 102f);
                        bool isLarge = String.Equals(TaskbarOverlaySettings.NormalizeScaleMode(tbCfg.ScaleMode), "large", StringComparison.Ordinal);
                        float desiredScale = isLarge ? 1.18f : 1f;
                        float pillScale = Math.Min(desiredScale, maxAvailW / pillW);
                        float scaledW = pillW * pillScale;
                        float pillH = layoutMode == "stacked" ? 30f : 28f;
                        float pillX = lw - 86f - scaledW;
                        float pillY = lh - 20f - (pillH * pillScale) * 0.5f;

                        var pState = g.Save();
                        g.TranslateTransform(pillX, pillY);
                        if (Math.Abs(pillScale - 1f) > 0.001f) g.ScaleTransform(pillScale, pillScale);
                        previewAnim.PaintHorizontalTaskbarPill(
                            g,
                            new RectangleF(0f, 0f, pillW, pillH),
                            style,
                            semMode,
                            tbCfg.ShowIcons,
                            tbSample,
                            surfaceMode,
                            tbCfg.OpacityPercent,
                            animClock.Elapsed.TotalMilliseconds,
                            lastSpotP,
                            lastEventT,
                            tbCfg.CustomBackgroundColor,
                            tbCfg.CustomTextColor,
                            layoutMode,
                            TaskbarOverlaySettings.NormalizeEarbudsDisplayMode(tbCfg.EarbudsDisplayMode),
                            TaskbarOverlaySettings.NormalizeOfflineDisplayMode(tbCfg.OfflineDisplayMode));
                        g.Restore(pState);
                    } else if (selectedMode == 0) {
                        // 5. Tray icon live preview (Tab 0) adapting to simulated taskbar backdrop
                        string style = TrayConfiguration.NormalizeTrayIconStyle(trayIconStyle);
                        if (style == "badge") {
                            var badge = new RectangleF(lw - 114, lh - 30, 22, 20);
                            CompactRenderer.Fill(g, badge, TrayGlyph.BadgeFill(85, false), 5f);
                            CompactRenderer.DrawLabel(g, "85", badge, 11f, true, Color.White, StringAlignment.Center);
                        } else if (style == "minimal") {
                            var rect = new RectangleF(lw - 116, lh - 30, 26, 20);
                            CompactRenderer.DrawLabel(g, "85", rect, 12.5f, true, TrayGlyph.LevelColor(85, tbIsDark), StringAlignment.Center);
                        } else if (style == "device_number") {
                            var iconBox = new RectangleF(lw - 111, lh - 34, 14, 10);
                            CompactRenderer.DrawSymbol(g, "mouse", iconBox, tbFg);
                            var pill = new RectangleF(lw - 115, lh - 22, 22, 13);
                            CompactRenderer.Fill(g, pill, TrayGlyph.BadgeFill(85, false), 3.5f);
                            CompactRenderer.DrawLabel(g, "85", pill, 9.5f, true, Color.White, StringAlignment.Center);
                        } else if (style == "device") {
                            var iconBox = new RectangleF(lw - 113, lh - 31, 18, 13);
                            CompactRenderer.DrawSymbol(g, "mouse", iconBox, tbFg);
                            var track = new RectangleF(lw - 114, lh - 15, 20, 4);
                            CompactRenderer.Fill(g, track, Color.FromArgb(90, TrayGlyph.LevelColor(null, tbIsDark)), 1.5f);
                            CompactRenderer.Fill(g, new RectangleF(track.X, track.Y, track.Width * 0.85f, track.Height), TrayGlyph.LevelColor(85, tbIsDark), 1.5f);
                        } else {
                            var circle = new RectangleF(lw - 114, lh - 30, 20, 20);
                            using (var fill = new SolidBrush(TrayGlyph.NumberFill(85, false))) g.FillEllipse(fill, circle);
                            CompactRenderer.DrawLabel(g, "85", circle, 10.5f, true, Color.FromArgb(12, 17, 21), StringAlignment.Center);
                        }
                    }

                    // 6. Subtle top-left live caption badge during animation demo
                    if (!String.IsNullOrEmpty(activeAnimCaption)) {
                        var capRect = new RectangleF(10f, 10f, 142f, 22f);
                        CompactRenderer.Fill(g, capRect, Color.FromArgb(204, 18, 20, 26), 6f);
                        using (var cPen = new Pen(Color.FromArgb(120, 255, 255, 255), 1f))
                        using (var cPath = VisualDesign.RoundRect(capRect.X, capRect.Y, capRect.Width, capRect.Height, 6f)) g.DrawPath(cPen, cPath);
                        CompactRenderer.DrawLabel(g, activeAnimCaption, capRect, 10.5f, true, Color.FromArgb(240, 244, 248), StringAlignment.Center);
                    }

                    g.Restore(state);
                }
                using (var pen = new Pen(palette.Border, 1))
                using (var path = VisualDesign.RoundRect(box.X, box.Y, box.Width, box.Height, ControlCenterTokens.RadiusCard)) g.DrawPath(pen, path);
            } finally { g.Restore(st); }
        }

        protected override void OnVisibleChanged(EventArgs e) {
            base.OnVisibleChanged(e);
            if (!Visible && animTimer != null && animTimer.Enabled) {
                animTimer.Stop();
            }
        }

        protected override void OnHandleDestroyed(EventArgs e) {
            if (animTimer != null && animTimer.Enabled) {
                animTimer.Stop();
            }
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing) {
            if (disposing && animTimer != null) {
                animTimer.Stop();
                animTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class ControlCenterSegments : Control {
        // Remembers last thumb rect per segment group signature so even controls recreated
        // by RebuildCurrentPage() glide smoothly from the previous selection to the new one.
        static readonly Dictionary<string, RectangleF> LastThumbBySignature = new Dictionary<string, RectangleF>(StringComparer.Ordinal);
        readonly string[] labels;
        readonly string signature;
        int selectedIndex;
        readonly Action<int> onSelect;
        readonly ThemePalette palette;
        readonly Font font, boldFont;
        readonly float dpi;
        readonly RectangleF[] rects;
        readonly float[] naturalWidths;
        readonly int naturalTotalWidth;
        readonly SpringChannel thumbX = new SpringChannel(0f, SpringParams.Smooth);
        readonly SpringChannel thumbW = new SpringChannel(0f, SpringParams.Smooth);
        float layoutScale;
        bool thumbSeeded;
        object motionHandle;
        int hovered = -1;

        internal ControlCenterSegments(string[] labels, int selectedIndex, Action<int> onSelect, ThemePalette palette, Font font, Font boldFont, float dpi = 1f) {
            this.labels = labels ?? new string[0];
            this.signature = String.Join("|", this.labels);
            this.selectedIndex = selectedIndex;
            this.onSelect = onSelect;
            this.palette = palette;
            this.font = font;
            this.boldFont = boldFont;
            this.dpi = ControlCenterTokens.ScaleFor(null, dpi);
            this.rects = new RectangleF[this.labels.Length];
            this.naturalWidths = new float[this.labels.Length];
            TabStop = true;
            AccessibleRole = AccessibleRole.Grouping;
            AccessibleName = this.labels.Length > 0 ? String.Join(" / ", this.labels) : "";
            Cursor = NativeCursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;

            int h = ControlCenterTokens.Px(VisualDesign.LargeFont ? 34 : ControlCenterTokens.ButtonHeight, this.dpi);
            float sum = 3f;
            for (int i = 0; i < this.labels.Length; i++) {
                var sz = TextRenderer.MeasureText(this.labels[i] ?? "", boldFont, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                naturalWidths[i] = Math.Max(40f, sz.Width / this.dpi + 18f);
                sum += naturalWidths[i] + 2f;
            }
            naturalTotalWidth = ControlCenterTokens.Px((int)Math.Ceiling(sum + 2f), this.dpi);
            Size = new Size(naturalTotalWidth, h);
            LayoutSegments(SegmentScale());
            SeedThumbFromHistory();
        }

        void EnsureMotion() {
            if (motionHandle != null || IsDisposed) return;
            motionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing) { motionHandle = null; return false; }
                bool a1 = thumbX.Step(dt);
                bool a2 = thumbW.Step(dt);
                Invalidate();
                bool keep = a1 || a2;
                if (!keep) motionHandle = null;
                return keep;
            });
        }

        void RememberCurrentThumb() {
            if (selectedIndex < 0 || selectedIndex >= rects.Length) return;
            if (LastThumbBySignature.Count > 64) LastThumbBySignature.Clear();
            LastThumbBySignature[signature] = rects[selectedIndex];
        }

        void SeedThumbFromHistory() {
            if (selectedIndex < 0 || selectedIndex >= rects.Length) return;
            var cur = rects[selectedIndex];
            RectangleF prev;
            if (SharedMotionDriver.MotionEnabled && LastThumbBySignature.TryGetValue(signature, out prev) &&
                (Math.Abs(prev.X - cur.X) > 1f || Math.Abs(prev.Width - cur.Width) > 1f)) {
                thumbX.Snap(prev.X);
                thumbW.Snap(prev.Width);
                thumbX.SetTarget(cur.X, true);
                thumbW.SetTarget(cur.Width, true);
                thumbSeeded = true;
                RememberCurrentThumb();
                EnsureMotion();
            } else {
                thumbX.Snap(cur.X);
                thumbW.Snap(cur.Width);
                thumbSeeded = true;
                RememberCurrentThumb();
            }
        }

        internal int SelectedIndex { get { return selectedIndex; } }

        internal void SetSelectedIndex(int idx) {
            if (selectedIndex == idx) return;
            RememberCurrentThumb();
            selectedIndex = idx;
            if (selectedIndex >= 0 && selectedIndex < rects.Length) {
                var target = rects[selectedIndex];
                bool animate = SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible;
                if (!thumbSeeded || !animate) {
                    thumbX.Snap(target.X);
                    thumbW.Snap(target.Width);
                    thumbSeeded = true;
                } else {
                    thumbX.SetTarget(target.X, true);
                    thumbW.SetTarget(target.Width, true);
                    if (!thumbX.Settled || !thumbW.Settled) EnsureMotion();
                }
                RememberCurrentThumb();
            }
            Invalidate();
        }

        internal int NaturalWidth { get { return naturalTotalWidth; } }

        internal void FitMaxWidth(int maxWidth) {
            float scale = EnsureSegmentScale();
            int target = Math.Max(ControlCenterTokens.Px(120, scale), Math.Min(naturalTotalWidth, maxWidth));
            if (Width != target) {
                Width = target;
                LayoutSegments(SegmentScale());
                if (selectedIndex >= 0 && selectedIndex < rects.Length && thumbX.Settled && thumbW.Settled) {
                    thumbX.Snap(rects[selectedIndex].X);
                    thumbW.Snap(rects[selectedIndex].Width);
                }
                Invalidate();
            }
        }

        float SegmentScale() {
            var host = FindForm();
            return host != null && host.IsHandleCreated ? ControlCenterTokens.ScaleFor(this, dpi) : dpi;
        }

        float EnsureSegmentScale() {
            float scale = SegmentScale();
            if (layoutScale != scale) LayoutSegments(scale);
            return scale;
        }

        void LayoutSegments(float scale) {
            if (layoutScale != scale) thumbSeeded = false;
            layoutScale = scale;
            if (labels.Length == 0) return;
            float lw = Width / scale, lh = Height / scale;
            if (lw <= 6f || lh <= 6f) {
                for (int i = 0; i < rects.Length; i++) rects[i] = RectangleF.Empty;
                return;
            }
            float gapTotal = Math.Max(0, labels.Length - 1) * 2f;
            float avail = Math.Max(8f, lw - 6f - gapTotal);
            float totalNat = 0f;
            for (int i = 0; i < naturalWidths.Length; i++) totalNat += naturalWidths[i];
            float shrink = totalNat > 0f && avail < totalNat ? (avail / totalNat) : 1f;
            float minSeg = Math.Min(22f, avail / labels.Length);
            float x = 3f;
            float segH = Math.Max(4f, lh - 6f);
            float rightLimit = lw - 3f;
            for (int i = 0; i < labels.Length; i++) {
                float w = (float)Math.Floor(naturalWidths[i] * shrink);
                if (i == labels.Length - 1 && shrink < 1f) w = rightLimit - x;
                w = Math.Max(minSeg, w);
                float remaining = Math.Max(1f, rightLimit - x - (labels.Length - 1 - i) * (minSeg + 2f));
                if (shrink < 1f && w > remaining) w = remaining;
                rects[i] = new RectangleF(x, 3f, w, segH);
                x += rects[i].Width + 2f;
            }
        }

        protected override bool IsInputKey(Keys keyData) {
            if (keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Home || keyData == Keys.End) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (Enabled && labels.Length > 0) {
                int next = selectedIndex;
                if (e.KeyCode == Keys.Left) next = Math.Max(0, (selectedIndex < 0 ? 0 : selectedIndex) - 1);
                else if (e.KeyCode == Keys.Right) next = Math.Min(labels.Length - 1, Math.Max(0, selectedIndex + 1));
                else if (e.KeyCode == Keys.Home) next = 0;
                else if (e.KeyCode == Keys.End) next = labels.Length - 1;
                if (next >= 0 && next < labels.Length && next != selectedIndex) {
                    e.Handled = true;
                    SetSelectedIndex(next);
                    if (onSelect != null) onSelect(next);
                }
            }
            if (!IsDisposed && !Disposing) base.OnKeyDown(e);
        }

        protected override void OnResize(EventArgs e) {
            base.OnResize(e);
            LayoutSegments(SegmentScale());
            if (selectedIndex >= 0 && selectedIndex < rects.Length && thumbX.Settled && thumbW.Settled) {
                thumbX.Snap(rects[selectedIndex].X);
                thumbW.Snap(rects[selectedIndex].Width);
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }

        int Hit(Point p) {
            float scale = EnsureSegmentScale();
            float lx = p.X / scale, ly = p.Y / scale;
            for (int i = 0; i < rects.Length; i++) if (rects[i].Contains(lx, ly)) return i;
            return -1;
        }

        protected override void OnEnabledChanged(EventArgs e) {
            base.OnEnabledChanged(e);
            if (!Enabled) hovered = -1;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (!Enabled) return;
            int next = Hit(e.Location);
            if (next != hovered) { hovered = next; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hovered = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (!Enabled) return;
            if (e.Button == MouseButtons.Left) {
                int idx = Hit(e.Location);
                if (idx >= 0) {
                    SetSelectedIndex(idx);
                    if (onSelect != null) onSelect(idx);
                }
            }
            if (!IsDisposed && !Disposing) base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color hostBg = ControlCenterTokens.OpaqueHostColor(this, palette.Card);
            g.Clear(hostBg);
            float scale = EnsureSegmentScale();
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = Width / scale, lh = Height / scale;
                if (lw <= 6f || lh <= 6f) return;
                var outer = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                CompactRenderer.Fill(g, outer, palette.RaisedSurface, 7f);
                using (var path = VisualDesign.RoundRect(outer.X, outer.Y, outer.Width, outer.Height, 7f))
                using (var pen = new Pen(Enabled ? palette.Border : Color.FromArgb(95, palette.Border), 1)) g.DrawPath(pen, path);

                // Hover pill underneath the sliding active thumb
                for (int i = 0; i < labels.Length; i++) {
                    if (Enabled && i == hovered && i != selectedIndex && rects[i].Width > 1f && rects[i].Height > 1f) {
                        var overlay = palette.Interaction(false);
                        CompactRenderer.Fill(g, rects[i], ThemePalette.Blend(palette.RaisedSurface, overlay, overlay.A), 5f);
                    }
                }

                // Sliding elastic active thumb
                if (selectedIndex >= 0 && selectedIndex < rects.Length && rects[selectedIndex].Width > 1f && rects[selectedIndex].Height > 1f) {
                    var targetR = rects[selectedIndex];
                    if (!thumbSeeded) { thumbX.Snap(targetR.X); thumbW.Snap(targetR.Width); thumbSeeded = true; }
                    float tx = Math.Max(2f, Math.Min(lw - 4f, thumbX.Value));
                    float tw = Math.Max(2f, Math.Min(lw - tx - 2f, thumbW.Value));
                    var thumbRect = new RectangleF(tx, targetR.Y, tw, targetR.Height);
                    Color selFill = Enabled ? palette.Selected : ThemePalette.Blend(palette.RaisedSurface, palette.Selected, 110);
                    CompactRenderer.Fill(g, thumbRect, selFill, 5f);
                }

                for (int i = 0; i < labels.Length; i++) {
                    bool active = i == selectedIndex;
                    bool hov = Enabled && i == hovered && !active;
                    Color fg = !Enabled
                        ? Color.FromArgb(135, palette.Muted)
                        : (active ? palette.SelectedForeground : hov ? palette.Foreground : palette.Muted);
                    CompactRenderer.DrawLabel(g, labels[i], rects[i], VisualDesign.LargeFont ? 13f : 12f, active, fg, StringAlignment.Center);
                }
                if (Focused && ShowFocusCues) {
                    CompactRenderer.Outline(g, outer, VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent, 1f);
                }
            } finally { g.Restore(st); }
        }
    }


    internal sealed class SupporterTokenDialog : ThemedDialog {
        internal readonly TextBox Input;
        readonly Label statusLabel;
        internal SupporterBadgeInfo VerifiedBadge { get; private set; }
        internal string NormalizedToken { get; private set; }

        internal SupporterTokenDialog(bool dark, string existingToken = null) : base(dark) {
            Text = "激活支持者小勋章";
            ClientSize = new Size(440, 236);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var card = new ThemedSection(Theme) { Name = "SupporterTokenCard", Dock = DockStyle.Fill };
            var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var hint = Caption("请粘贴 MF-SUP1. 开头的离线感谢码（纯本地验签，不联网、可跨设备使用）：", false, true);
            hint.Margin = new Padding(0, 0, 0, 8);
            Input = new TextBox {
                Name = "SupporterTokenInput",
                AccessibleName = "支持者感谢码",
                Multiline = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                Height = 76,
                MaxLength = SupporterBadgeVerifier.MaxTokenLength,
                Text = existingToken ?? ""
            };
            var box = new ThemedTextBox(Theme, Input) { Dock = DockStyle.Fill, Margin = Padding.Empty };
            content.Controls.Add(hint, 0, 0);
            content.Controls.Add(box, 0, 1);
            card.Controls.Add(content);

            statusLabel = Caption("", false, true);
            statusLabel.Name = "SupporterTokenStatus";
            statusLabel.ForeColor = Theme.Error;
            statusLabel.Margin = new Padding(0, 6, 0, 4);
            statusLabel.Visible = false;

            var buttons = new FlowLayoutPanel {
                AutoSize = true,
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = Padding.Empty
            };
            var confirm = new ThemedButton(Theme, ThemedButtonKind.Primary) { Name = "SupporterTokenConfirm", Text = "验证并激活", AutoSize = true, TabIndex = 2 };
            var cancel = new ThemedButton(Theme) { Name = "SupporterTokenCancel", Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, TabIndex = 3 };
            confirm.Click += delegate {
                SupporterBadgeInfo badge;
                string err;
                if (!SupporterBadgeVerifier.TryVerify(Input.Text, out badge, out err)) {
                    statusLabel.Text = err;
                    statusLabel.Visible = true;
                    return;
                }
                VerifiedBadge = badge;
                NormalizedToken = SupporterBadgeVerifier.NormalizeTokenInput(Input.Text);
                DialogResult = DialogResult.OK;
                Close();
            };
            Input.TextChanged += delegate {
                if (statusLabel.Visible) statusLabel.Visible = false;
            };
            buttons.Controls.AddRange(new Control[] { confirm, cancel });

            layout.Controls.Add(card, 0, 0);
            layout.Controls.Add(statusLabel, 0, 1);
            layout.Controls.Add(buttons, 0, 2);
            Controls.Add(layout);
            AcceptButton = confirm;
            CancelButton = cancel;
            ActiveControl = Input;
            ConfigureLayout(layout, buttons, delegate(int width) { return card.Padding.Vertical + card.Margin.Vertical + 120; });
        }
    }
}
