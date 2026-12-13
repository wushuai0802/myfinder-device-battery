using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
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
            float safeFallback = (Single.IsNaN(fallback) || Single.IsInfinity(fallback) || fallback < 1f) ? 1f : fallback;
            float s = control != null ? DialogDpi.Scale(control) : safeFallback;
            if (Single.IsNaN(s) || Single.IsInfinity(s) || s < 1f) s = safeFallback;
            return s;
        }
        internal static bool IsSafeWebUrl(string url) {
            if (String.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            for (int i = 0; i < trimmed.Length; i++) {
                if (Char.IsControl(trimmed[i]) || Char.IsWhiteSpace(trimmed[i])) return false;
            }
            Uri uri;
            return Uri.TryCreate(trimmed, UriKind.Absolute, out uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }
        internal static void SafeOpenWebUrl(string url) {
            if (!IsSafeWebUrl(url)) {
                SafeDiagnostic.Transition("control_center", "blocked_unsafe_url");
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.Trim()) { UseShellExecute = true });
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
                if (p.BackColor.A == 255) return p.BackColor;
            }
            if (control != null && control.BackColor.A == 255) return control.BackColor;
            return fallback.A == 255 ? fallback : SystemColors.Control;
        }
    }

    internal static class ControlCenterIconLoader {
        [DllImport("user32.dll", SetLastError = true)]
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
            new ControlCenterSearchSettingItem { Title = "检查更新与包含测试版更新", Subtitle = "设置 · 在线检查更新、开启包含测试版更新与网盘下载", Keywords = "更新 版本 测试版 beta 包含测试版更新 提醒测试版更新 检查更新 正式版 网盘 夸克 百度 uc update download gx", Page = ControlCenterPage.Settings },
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
            this.dpi = Math.Max(1f, dpi);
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
            Color outerBg = Parent != null ? Parent.BackColor : palette.WindowBackground;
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
            this.dpi = Math.Max(1f, dpi);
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
            bool fire = pressed && Enabled && ClientRectangle.Contains(e.Location);
            pressed = false;
            Invalidate();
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
            Color outer = frame != null && frame.Parent != null ? frame.Parent.BackColor : BackColor;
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

    internal sealed class BufferedPanel : Panel {
        internal BufferedPanel() {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }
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
            this.dpi = Math.Max(1f, dpi);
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
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        const int WM_LBUTTONDOWN = 0x0201;
        const int MK_LBUTTON = 0x0001;

        internal ControlCenterTextBox(string initialText, ThemePalette palette, bool dark, Font font, int width = 196, float dpi = 1f) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = Math.Max(1f, dpi);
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
            inner.GotFocus += delegate { focused = true; SyncInnerBack(); Invalidate(); };
            inner.LostFocus += delegate { focused = false; SyncInnerBack(); Invalidate(); if (Committed != null) Committed(this, EventArgs.Empty); };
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
                    if (Committed != null) Committed(this, EventArgs.Empty);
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
            if (!inner.IsDisposed) {
                inner.Focus();
                if (e.Button == MouseButtons.Left && inner.IsHandleCreated) {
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
            this.dpi = Math.Max(1f, dpi);
            TabStop = true;
            Cursor = NativeCursors.Hand;
            AccessibleRole = AccessibleRole.CheckButton;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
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
                    var focusRect = new RectangleF(0.5f, 0.5f, lw - 1, lh - 1);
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
            this.dpi = Math.Max(1f, dpi);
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
            dpi = Math.Max(1f, scale);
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
            this.dpi = Math.Max(1f, dpi);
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

        internal ControlCenterHistoryChart(ThemePalette palette, bool dark, float dpi, List<BatteryHistoryPoint> points, long windowMs, DateTime nowUtc, Color lineColor, int warningThreshold = 20) {
            this.palette = palette;
            this.dark = dark;
            this.dpi = Math.Max(1f, dpi);
            this.points = points ?? new List<BatteryHistoryPoint>();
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
            points = nextPoints ?? new List<BatteryHistoryPoint>();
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
            var curSeg = new List<int> { 0 };
            for (int i = 1; i < src.Count; i++) {
                bool breakHere = src[i] == null || src[i - 1] == null
                    || src[i].IsSegmentStart
                    || (src[i].TimestampMs - src[i - 1].TimestampMs) > gapBreakMs;
                if (breakHere) {
                    segments.Add(curSeg);
                    curSeg = new List<int> { i };
                } else {
                    curSeg.Add(i);
                }
            }
            segments.Add(curSeg);
            return segments;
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
                    using (var bandBrush = new SolidBrush(Color.FromArgb(dark ? 24 : 18, chargeCol))) {
                        int runStart = -1;
                        for (int i = 0; i <= points.Count; i++) {
                            bool isCh = i < points.Count && points[i].Charging && (i == 0 || points[i].TimestampMs - points[i - 1].TimestampMs <= gapBreakMs);
                            if (isCh) {
                                if (runStart < 0) runStart = i;
                            } else if (runStart >= 0) {
                                int runEnd = i - 1;
                                float bx = Math.Max(plot.Left, coords[runStart].X - 2f);
                                float bw = Math.Max(4f, coords[runEnd].X - coords[runStart].X + 4f);
                                g.FillRectangle(bandBrush, bx, plot.Top, Math.Min(bw, plot.Right - bx), plot.Height);
                                runStart = -1;
                            }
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
        readonly ThemePalette palette;
        readonly bool dark;
        readonly float dpi;
        readonly int warningThreshold;
        readonly string etaText;
        readonly string muteLabel;
        readonly List<BatteryHistoryPoint> sparkPoints;
        readonly long nowMs;
        readonly Action<ControlCenterDeviceItem> onOpenDetail;
        readonly Action<ControlCenterDeviceItem, Control, Point> onContextMenu;
        readonly bool isSelected;
        readonly SpringChannel hoverT = new SpringChannel(0f, SpringParams.Gentle);
        object motionHandle;
        bool hovered, hoveredMenu;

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
            bool isSelected = false) {
            this.item = item;
            this.palette = palette;
            this.dark = dark;
            this.dpi = Math.Max(1f, dpi);
            this.warningThreshold = Math.Max(5, Math.Min(50, warningThreshold));
            this.etaText = etaText;
            this.muteLabel = muteLabel;
            this.sparkPoints = sparkPoints ?? new List<BatteryHistoryPoint>();
            this.nowMs = BatteryHistoryStore.ToUnixMs(nowUtc);
            this.onOpenDetail = onOpenDetail;
            this.onContextMenu = onContextMenu;
            this.isSelected = isSelected;
            Name = "OverviewCard-" + item.Key;
            Size = ControlCenterTokens.Sz(216, 222, this.dpi);
            Margin = ControlCenterTokens.Pad(0, 0, 12, 12, this.dpi);
            Cursor = NativeCursors.Hand;
            BackColor = palette.WindowBackground;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        RectangleF MenuButtonRect(float lw) {
            return new RectangleF(lw - 34f, 8f, 26f, 26f);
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

        protected override void OnMouseMove(MouseEventArgs e) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var pt = new PointF(e.X / scale, e.Y / scale);
            bool nextMenu = MenuButtonRect(Width / scale).Contains(pt);
            if (!hovered || nextMenu != hoveredMenu) {
                hovered = true;
                hoveredMenu = nextMenu;
                hoverT.SetTarget(1f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                if (!hoverT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) {
            if (hovered || hoveredMenu) {
                hovered = false; hoveredMenu = false;
                hoverT.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
                if (!hoverT.Settled) EnsureMotion();
                Invalidate();
            }
            base.OnMouseLeave(e);
        }

        protected override void Dispose(bool disposing) {
            if (disposing && motionHandle != null) { SharedMotionDriver.Unsubscribe(motionHandle); motionHandle = null; }
            base.Dispose(disposing);
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var pt = new PointF(e.X / scale, e.Y / scale);
            if (e.Button == MouseButtons.Right) {
                if (onContextMenu != null) onContextMenu(item, this, e.Location);
            } else if (e.Button == MouseButtons.Left) {
                if (MenuButtonRect(Width / scale).Contains(pt)) {
                    if (onContextMenu != null) onContextMenu(item, this, new Point(e.X, e.Y + 4));
                } else if (onOpenDetail != null) {
                    onOpenDetail(item);
                }
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Color outerBg = Parent != null ? Parent.BackColor : palette.WindowBackground;
            g.Clear(outerBg);
            float scale = ControlCenterTokens.ScaleFor(this, dpi);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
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
                        using (var pen = new Pen(grad, 1f)) g.DrawPath(pen, path);
                    }
                }

                // Top-right "⋯" quick menu trigger
                var menuR = MenuButtonRect(lw);
                if (hoveredMenu && !VisualDesign.HighContrast) {
                    CompactRenderer.Fill(g, menuR, Color.FromArgb(dark ? 22 : 16, palette.Foreground), 6f);
                }
                Color menuFg = hoveredMenu ? palette.Foreground : Color.FromArgb(hovered ? 225 : 175, secondary);
                CompactRenderer.DrawSymbol(g, "more", new RectangleF(menuR.X + 6f, menuR.Y + 6f, 14f, 14f), menuFg);

                // Centered Hero Ring (88x88)
                float ringSize = 88f;
                var ringBox = new RectangleF((lw - ringSize) / 2f, 14f, ringSize, ringSize);
                var ring = new RectangleF(ringBox.X + 7f, ringBox.Y + 7f, ringSize - 14f, ringSize - 14f);
                using (var trackPen = new Pen(VisualDesign.HighContrast ? palette.Foreground : palette.Track, VisualDesign.HighContrast ? 2f : 5.6f)) {
                    g.DrawEllipse(trackPen, ring);
                }
                int? pct = item.Battery != null ? item.Battery.Percent : (int?)null;
                if (!VisualDesign.HighContrast && pct.HasValue && warningThreshold > 0 && warningThreshold < 100) {
                    double rad = (-90.0 + 360.0 * warningThreshold / 100.0) * Math.PI / 180.0;
                    float rcx = ring.X + ring.Width / 2f, rcy = ring.Y + ring.Height / 2f, radR = ring.Width / 2f;
                    float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);
                    using (var tickPen = new Pen(Color.FromArgb(dark ? 145 : 135, ThemePalette.LevelColor(10, dark)), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                        g.DrawLine(tickPen, rcx + cos * (radR - 3.8f), rcy + sin * (radR - 3.8f), rcx + cos * (radR + 3.8f), rcy + sin * (radR + 3.8f));
                    }
                }
                Color accent = pct.HasValue && isFresh ? (isCharging ? chargeCol : ThemePalette.LevelColor(pct, dark)) : palette.Muted;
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
            } finally { g.Restore(st); }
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
            this.dpi = Math.Max(1f, dpi);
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
            this.dpi = Math.Max(1f, dpi);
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
            this.dpi = Math.Max(1f, dpi);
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
            this.dpi = Math.Max(1f, dpi);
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
                if (lw <= 4f || lh <= 4f) return;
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
                        float desktopH = lh - 40f;
                        float maxW = lw - 32f;
                        float fitScale = collapsed.Width > maxW ? (maxW / collapsed.Width) : 1f;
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
                                wallSample.IsDarkBackdrop,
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
                            layoutMode);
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
        bool thumbSeeded;
        object motionHandle;
        int hovered = -1;

        internal ControlCenterSegments(string[] labels, int selectedIndex, Action<int> onSelect, ThemePalette palette, Font font, Font boldFont, float dpi = 1f) {
            this.labels = labels;
            this.signature = String.Join("|", labels);
            this.selectedIndex = selectedIndex;
            this.onSelect = onSelect;
            this.palette = palette;
            this.font = font;
            this.boldFont = boldFont;
            this.dpi = Math.Max(1f, dpi);
            this.rects = new RectangleF[labels.Length];
            this.naturalWidths = new float[labels.Length];
            TabStop = true;
            Cursor = NativeCursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Opaque | ControlStyles.SupportsTransparentBackColor, false);
            BackColor = palette.Card;

            int h = ControlCenterTokens.Px(VisualDesign.LargeFont ? 34 : ControlCenterTokens.ButtonHeight, this.dpi);
            float sum = 3f;
            for (int i = 0; i < labels.Length; i++) {
                var sz = TextRenderer.MeasureText(labels[i], boldFont, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                naturalWidths[i] = Math.Max(40f, sz.Width / this.dpi + 18f);
                sum += naturalWidths[i] + 2f;
            }
            naturalTotalWidth = ControlCenterTokens.Px((int)Math.Ceiling(sum + 2f), this.dpi);
            Size = new Size(naturalTotalWidth, h);
            LayoutSegments();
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
            int target = Math.Max(ControlCenterTokens.Px(120, dpi), Math.Min(naturalTotalWidth, maxWidth));
            if (Width != target) {
                Width = target;
                LayoutSegments();
                if (selectedIndex >= 0 && selectedIndex < rects.Length && thumbX.Settled && thumbW.Settled) {
                    thumbX.Snap(rects[selectedIndex].X);
                    thumbW.Snap(rects[selectedIndex].Width);
                }
                Invalidate();
            }
        }

        void LayoutSegments() {
            float lw = Width / dpi, lh = Height / dpi;
            float avail = Math.Max(40f, lw - 6f - Math.Max(0, labels.Length - 1) * 2f);
            float totalNat = 0f;
            for (int i = 0; i < naturalWidths.Length; i++) totalNat += naturalWidths[i];
            float shrink = totalNat > 0f && avail < totalNat ? (avail / totalNat) : 1f;
            float x = 3f;
            float segH = Math.Max(18f, lh - 6f);
            for (int i = 0; i < labels.Length; i++) {
                float w = (float)Math.Floor(naturalWidths[i] * shrink);
                if (i == labels.Length - 1 && shrink < 1f) w = Math.Max(22f, lw - 3f - x);
                rects[i] = new RectangleF(x, 3f, Math.Max(22f, w), segH);
                x += rects[i].Width + 2f;
            }
        }

        protected override void OnResize(EventArgs e) {
            base.OnResize(e);
            LayoutSegments();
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
            float lx = p.X / dpi, ly = p.Y / dpi;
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
            base.OnMouseDown(e);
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
                var outer = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                CompactRenderer.Fill(g, outer, palette.RaisedSurface, 7f);
                using (var path = VisualDesign.RoundRect(outer.X, outer.Y, outer.Width, outer.Height, 7f))
                using (var pen = new Pen(Enabled ? palette.Border : Color.FromArgb(95, palette.Border), 1)) g.DrawPath(pen, path);

                // Hover pill underneath the sliding active thumb
                for (int i = 0; i < labels.Length; i++) {
                    if (Enabled && i == hovered && i != selectedIndex) {
                        var overlay = palette.Interaction(false);
                        CompactRenderer.Fill(g, rects[i], ThemePalette.Blend(palette.RaisedSurface, overlay, overlay.A), 5f);
                    }
                }

                // Sliding elastic active thumb
                if (selectedIndex >= 0 && selectedIndex < rects.Length) {
                    var targetR = rects[selectedIndex];
                    if (!thumbSeeded) { thumbX.Snap(targetR.X); thumbW.Snap(targetR.Width); thumbSeeded = true; }
                    float tx = Math.Max(2f, Math.Min(lw - 4f, thumbX.Value));
                    float tw = Math.Max(18f, Math.Min(lw - tx - 2f, thumbW.Value));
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
            } finally { g.Restore(st); }
        }
    }

    internal sealed class ControlCenterForm : Form {
        readonly TrayContext owner;
        readonly Action<string> copyText;
        readonly Action<string> openLink;
        readonly ControlCenterRail rail;
        readonly Panel pageHost;
        readonly Panel noticeBar;
        readonly Label noticeLabel;
        readonly Timer noticeTimer = new Timer { Interval = 3600 };
        readonly ContextMenuStrip pickerMenu = new ContextMenuStrip();
        readonly Timer skinStateTimer = new Timer { Interval = 650 };
        readonly Timer deferredRefreshTimer = new Timer { Interval = 120 };
        readonly bool ownsWindowIcon;
        readonly Icon windowIcon;
        InlineDpiEditPopup activeInlineDpiPopup;

        internal Func<string> ChooseAdaptationExportPath { get; set; }
        internal Func<System.Diagnostics.ProcessStartInfo, bool> AdaptationExportRunner { get; set; }
        internal Func<bool> PointerPressedReader { get; set; }

        ThemePalette palette;
        DialogTheme dialogTheme;
        bool dark;
        ControlCenterPage currentPage;
        string selectedDeviceKey;
        int selectedPlacementCard;
        int selectedPlacementPreset = -1;
        bool showNoBatteryDevices;
        bool showHiddenNoBatteryDevices;
        bool loadingBounds, closing, rebuilding, deferredDataRefresh, inSizeMove;
        string lastDataSignature;

        Font titleFont, headingFont, bodyFont, subFont, boldFont, subBoldFont;
        Color secondary;
        float uiScale = 1f;

        internal float CurrentDpiScale { get { return uiScale; } }
        int S(int px) { return ControlCenterTokens.Px(px, uiScale); }
        Size Sz(int w, int h) { return ControlCenterTokens.Sz(w, h, uiScale); }
        Padding Sp(int all) { return ControlCenterTokens.Pad(all, uiScale); }
        Padding Sp(int l, int t, int r, int b) { return ControlCenterTokens.Pad(l, t, r, b, uiScale); }

        internal ControlCenterForm(TrayContext owner, ControlCenterPage initialPage, Action<string> copyText, Action<string> openLink) {
            this.owner = owner;
            this.copyText = copyText;
            this.openLink = openLink;
            currentPage = initialPage;

            Text = Localization.T("app.title", "MyFinder 控制中心");
            Name = "MyFinderControlCenterForm";
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = true;
            ShowInTaskbar = true;
            ShowIcon = true;
            KeyPreview = true;
            AutoScaleMode = AutoScaleMode.None;

            windowIcon = ControlCenterIconLoader.LoadWindowIcon(out ownsWindowIcon);
            if (windowIcon != null) Icon = windowIcon;

            uiScale = ResolveInitialDpiScale();
            LoadTheme();
            RebuildFonts();
            MinimumSize = Sz(860, 580);
            ApplyInitialBounds();

            rail = new ControlCenterRail(palette, dark, uiScale);
            rail.SelectedPage = currentPage;
            rail.PageSelected += delegate(object sender, ControlCenterPage page) { SelectPage(page); };

            noticeBar = new Panel { Dock = DockStyle.Bottom, Height = S(32), Visible = false, Padding = Sp(28, 5, 28, 5) };
            ThemedContextMenu.Apply(pickerMenu);
            noticeLabel = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
            noticeBar.Controls.Add(noticeLabel);
            noticeTimer.Tick += delegate { noticeTimer.Stop(); if (!IsDisposed) noticeBar.Visible = false; };
            skinStateTimer.Tick += delegate {
                skinStateTimer.Stop();
                if (!IsDisposed && (currentPage == ControlCenterPage.DesktopPlugins || currentPage == ControlCenterPage.Settings)) RebuildCurrentPage();
            };
            deferredRefreshTimer.Tick += delegate {
                if (IsDisposed || Disposing || closing || !deferredDataRefresh) {
                    deferredRefreshTimer.Stop();
                    return;
                }
                if (ShouldDeferDataRefresh()) return;
                deferredRefreshTimer.Stop();
                RefreshData();
            };

            pageHost = new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = Sp(30, 14, 30, 24) };
            DialogScrollbars.Track(pageHost, dialogTheme);
            pageHost.MouseDown += delegate { if (globalSearchExpanded) CollapseGlobalSearch(); };
            rail.MouseDown += delegate { if (globalSearchExpanded) CollapseGlobalSearch(); };

            InitializeGlobalSearch();

            Controls.Add(pageHost);
            Controls.Add(globalSearchTopStrip);
            Controls.Add(noticeBar);
            Controls.Add(rail);
            Controls.Add(globalSearchDropdown);
            globalSearchDropdown.BringToFront();

            ApplyChromeColors();
            RebuildCurrentPage();
            LayoutGlobalSearch();
            Resize += delegate { LayoutGlobalSearch(); };
            Deactivate += delegate {
                if (capturingHotkeySlot != null) StopHotkeyCapture(true);
                if (globalSearchExpanded) CollapseGlobalSearch();
            };
        }

        float ResolveInitialDpiScale() {
            var saved = DeviceSettings.Current.ControlCenterBounds;
            if (DialogDpi.DeviceDpiReader == DialogDpi.DefaultDeviceDpi && saved != null && saved.HasPosition && saved.Width >= 600 && saved.Height >= 420) {
                int dpi = NativeDisplay.DpiAt(new Point(saved.X + saved.Width / 2, saved.Y + saved.Height / 2));
                if (dpi >= 96) return dpi / 96f;
            }
            return Math.Max(1f, DialogDpi.Scale(this));
        }

        internal ControlCenterPage CurrentPage { get { return currentPage; } }
        internal string SelectedDeviceKey { get { return selectedDeviceKey; } }
        internal Func<string, string> BrowseInstallDirectory { get; set; }
        internal static Func<SupportDonationAssets> SupportAssetsLoaderOverride { get; set; }
        SupportDonationAssets supportAssets;
        readonly ToolTip installTip = new ToolTip();
        string capturingHotkeySlot;
        ControlCenterButton capturingHotkeyButton;
        bool historyShowWeek;
        bool updateBannerDismissed;
        string compatibilitySearchQuery = "";
        string audioBindingScopeKey;

        // Global top-pinned smart search strip & floating results dropdown
        sealed class GlobalSearchOutsideClickFilter : IMessageFilter {
            readonly ControlCenterForm owner;
            internal GlobalSearchOutsideClickFilter(ControlCenterForm owner) { this.owner = owner; }
            public bool PreFilterMessage(ref Message m) {
                if ((m.Msg == 0x0201 || m.Msg == 0x0204) && owner != null && !owner.IsDisposed && owner.globalSearchExpanded) {
                    Point pt = Cursor.Position;
                    bool inBar = owner.globalSearchBar != null && !owner.globalSearchBar.IsDisposed && owner.globalSearchBar.RectangleToScreen(owner.globalSearchBar.ClientRectangle).Contains(pt);
                    bool inDd = owner.globalSearchDropdown != null && !owner.globalSearchDropdown.IsDisposed && owner.globalSearchDropdown.Visible && owner.globalSearchDropdown.RectangleToScreen(owner.globalSearchDropdown.ClientRectangle).Contains(pt);
                    if (!inBar && !inDd) {
                        owner.CollapseGlobalSearch();
                    }
                }
                return false;
            }
        }

        BufferedPanel globalSearchTopStrip;
        BufferedPanel globalSearchBar;
        TextBox globalSearchInput;
        Panel globalSearchDropdown;
        FlowLayoutPanel globalSearchResults;
        Label globalSearchCatalogBadge;
        GlobalSearchOutsideClickFilter globalSearchFilter;
        readonly SpringChannel searchExpandT = new SpringChannel(0f, SpringParams.Smooth);
        object searchMotionHandle;
        bool globalSearchExpanded;
        bool globalSearchHovered;
        bool globalSearchClearHovered;
        Action globalSearchFirstAction;

        internal bool GlobalSearchExpanded { get { return globalSearchExpanded; } }

        void InitializeGlobalSearch() {
            globalSearchTopStrip = new BufferedPanel {
                Name = "GlobalSearchTopStrip",
                Dock = DockStyle.Top,
                Height = S(48),
                BackColor = palette.WindowBackground
            };
            globalSearchTopStrip.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                Color div = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 28 : 22, palette.Border);
                using (var pen = new Pen(div, 1f)) {
                    g.DrawLine(pen, 0, globalSearchTopStrip.Height - 1, globalSearchTopStrip.Width, globalSearchTopStrip.Height - 1);
                }
            };
            globalSearchTopStrip.MouseDown += delegate { if (globalSearchExpanded) CollapseGlobalSearch(); };

            globalSearchBar = new BufferedPanel {
                Name = "GlobalSearchBar",
                Cursor = NativeCursors.Hand
            };
            globalSearchInput = new TextBox {
                Name = "CompatibilitySearchTextBox",
                BorderStyle = BorderStyle.None,
                ShortcutsEnabled = true,
                Visible = false
            };
            globalSearchInput.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Control && e.KeyCode == Keys.A) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    globalSearchInput.SelectAll();
                    return;
                }
                if (e.KeyCode == Keys.Escape) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    CollapseGlobalSearch();
                    return;
                }
                if (e.KeyCode == Keys.Enter) {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    if (globalSearchFirstAction != null) {
                        var act = globalSearchFirstAction;
                        act();
                    }
                }
            };
            globalSearchInput.TextChanged += delegate {
                compatibilitySearchQuery = globalSearchInput.Text ?? "";
                if (!globalSearchExpanded && compatibilitySearchQuery.Length > 0) {
                    ExpandGlobalSearch(false);
                }
                RenderGlobalSearchResults(compatibilitySearchQuery);
                globalSearchBar.Invalidate();
            };
            globalSearchBar.Controls.Add(globalSearchInput);

            globalSearchBar.MouseEnter += delegate { globalSearchHovered = true; globalSearchBar.Invalidate(); };
            globalSearchBar.MouseLeave += delegate { globalSearchHovered = false; globalSearchClearHovered = false; globalSearchBar.Invalidate(); };
            globalSearchBar.MouseMove += delegate(object sender, MouseEventArgs e) {
                bool overClear = globalSearchExpanded && !String.IsNullOrEmpty(globalSearchInput.Text) && e.X >= globalSearchBar.Width - S(34);
                if (overClear != globalSearchClearHovered) {
                    globalSearchClearHovered = overClear;
                    globalSearchBar.Invalidate();
                }
            };
            globalSearchBar.MouseDown += delegate(object sender, MouseEventArgs e) {
                if (e.Button != MouseButtons.Left) return;
                if (!globalSearchExpanded) {
                    ExpandGlobalSearch(true);
                    return;
                }
                if (!String.IsNullOrEmpty(globalSearchInput.Text) && e.X >= globalSearchBar.Width - S(34)) {
                    globalSearchInput.Text = "";
                    globalSearchInput.Focus();
                    return;
                }
                globalSearchInput.Focus();
            };
            globalSearchBar.Paint += delegate(object sender, PaintEventArgs e) { PaintGlobalSearchBar(e.Graphics); };
            globalSearchTopStrip.Controls.Add(globalSearchBar);

            globalSearchDropdown = new BufferedPanel {
                Name = "GlobalSearchDropdown",
                Visible = false,
                Padding = Sp(10, 8, 10, 10)
            };
            globalSearchDropdown.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new RectangleF(1f, 1f, Math.Max(10f, globalSearchDropdown.Width - 2f), Math.Max(10f, globalSearchDropdown.Height - 2f));
                CompactRenderer.Fill(g, rect, palette.Card, S(12));
                Color border = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 160 : 120, palette.Border);
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, S(12)))
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, path);
            };

            var ddHeader = new Panel { Dock = DockStyle.Top, Height = S(30), BackColor = palette.Card, Margin = Padding.Empty };
            int readerCount = CompatibilityCatalog.ReaderCount;
            int familyCount = CompatibilityCatalog.FamilyCount;
            globalSearchCatalogBadge = new Label {
                Name = "GlobalSearchCatalogBadge",
                Text = readerCount > 0
                    ? ("已内置 " + readerCount + " 个读取器 · " + familyCount + " 个方案族（断网可用）")
                    : "全局智能检索（设备 · 设置 · 离线兼容库）",
                Font = subFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoSize = true,
                Location = new Point(S(4), S(6))
            };
            var reqBtn = new ThemedLinkLabel {
                Name = "RequestDeviceSupportButton",
                Text = "申请新设备适配 →",
                Font = subFont,
                AutoSize = true,
                BackColor = palette.Card,
                LinkBehavior = LinkBehavior.HoverUnderline
            };
            reqBtn.Click += delegate {
                CollapseGlobalSearch();
                OpenDeviceSupportFeedback();
            };
            ddHeader.Controls.Add(globalSearchCatalogBadge);
            ddHeader.Controls.Add(reqBtn);
            Action layoutDdHdr = delegate {
                int cw = ddHeader.ClientSize.Width;
                if (cw <= 0) return;
                reqBtn.Location = new Point(Math.Max(S(140), cw - reqBtn.Width - S(4)), S(6));
                globalSearchCatalogBadge.MaximumSize = new Size(Math.Max(S(120), reqBtn.Left - S(12)), S(20));
            };
            ddHeader.Resize += delegate { layoutDdHdr(); };
            layoutDdHdr();

            var resultsScrollHost = new BufferedPanel {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = palette.Card,
                Padding = Sp(0, 4, 0, 0)
            };
            DialogScrollbars.Track(resultsScrollHost, dialogTheme);

            globalSearchResults = new FlowLayoutPanel {
                Name = "CompatibilityResultsPanel",
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            resultsScrollHost.Controls.Add(globalSearchResults);

            globalSearchDropdown.Controls.Add(resultsScrollHost);
            globalSearchDropdown.Controls.Add(ddHeader);
        }

        void EnsureSearchOutsideFilter(bool active) {
            if (active) {
                if (globalSearchFilter == null) {
                    globalSearchFilter = new GlobalSearchOutsideClickFilter(this);
                    Application.AddMessageFilter(globalSearchFilter);
                }
            } else if (globalSearchFilter != null) {
                Application.RemoveMessageFilter(globalSearchFilter);
                globalSearchFilter = null;
            }
        }

        void OpenDeviceSupportFeedback() {
            owner.OpenFeedbackFromHost(this, true, ControlCenterTokens.SafeCopyToClipboard, ControlCenterTokens.SafeOpenWebUrl);
        }

        void EnsureSearchMotion() {
            if (searchMotionHandle != null || IsDisposed) return;
            searchMotionHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                if (IsDisposed || Disposing || closing) { searchMotionHandle = null; return false; }
                bool active = searchExpandT.Step(dt);
                LayoutGlobalSearch();
                if (globalSearchBar != null && !globalSearchBar.IsDisposed) globalSearchBar.Invalidate();
                if (!active) searchMotionHandle = null;
                return active;
            });
        }

        internal void ExpandGlobalSearch(bool focusInput = true) {
            if (globalSearchBar == null || globalSearchBar.IsDisposed) return;
            globalSearchExpanded = true;
            globalSearchBar.Cursor = Cursors.IBeam;
            globalSearchInput.Visible = true;
            EnsureSearchOutsideFilter(true);
            searchExpandT.SetTarget(1f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!searchExpandT.Settled) EnsureSearchMotion();
            LayoutGlobalSearch();
            RenderGlobalSearchResults(globalSearchInput.Text);
            globalSearchDropdown.Visible = true;
            globalSearchDropdown.BringToFront();
            globalSearchBar.Invalidate();
            if (focusInput && globalSearchInput.CanFocus) {
                globalSearchInput.Focus();
                globalSearchInput.SelectionStart = globalSearchInput.Text.Length;
                globalSearchInput.SelectionLength = 0;
            }
        }

        internal void CollapseGlobalSearch() {
            if (globalSearchBar == null || globalSearchBar.IsDisposed) return;
            bool wasExpanded = globalSearchExpanded;
            globalSearchExpanded = false;
            globalSearchClearHovered = false;
            EnsureSearchOutsideFilter(false);
            globalSearchBar.Cursor = NativeCursors.Hand;
            if (globalSearchInput.Focused) pageHost.Focus();
            globalSearchInput.Visible = false;
            globalSearchDropdown.Visible = false;
            searchExpandT.SetTarget(0f, SharedMotionDriver.MotionEnabled && IsHandleCreated && Visible);
            if (!searchExpandT.Settled) EnsureSearchMotion();
            LayoutGlobalSearch();
            globalSearchBar.Invalidate();
            if (wasExpanded && deferredDataRefresh && !ShouldDeferDataRefresh()) {
                RefreshData();
            }
        }

        void ApplyGlobalSearchTheme() {
            if (globalSearchBar == null || globalSearchBar.IsDisposed) return;
            if (globalSearchTopStrip != null && !globalSearchTopStrip.IsDisposed) {
                globalSearchTopStrip.BackColor = palette.WindowBackground;
                globalSearchTopStrip.Height = S(48);
                globalSearchTopStrip.Invalidate();
            }
            globalSearchBar.BackColor = palette.WindowBackground;
            globalSearchInput.Font = subFont;
            globalSearchInput.BackColor = palette.Card;
            globalSearchInput.ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : palette.Foreground;
            globalSearchDropdown.BackColor = palette.Card;
            globalSearchResults.BackColor = palette.Card;
            if (globalSearchCatalogBadge != null) {
                globalSearchCatalogBadge.Font = subFont;
                globalSearchCatalogBadge.ForeColor = secondary;
                globalSearchCatalogBadge.BackColor = palette.Card;
            }
            var reqControls = globalSearchDropdown.Controls.Find("RequestDeviceSupportButton", true);
            if (reqControls != null && reqControls.Length > 0 && reqControls[0] is LinkLabel) {
                var lnk = (LinkLabel)reqControls[0];
                lnk.Font = subFont;
                lnk.BackColor = palette.Card;
                lnk.LinkColor = VisualDesign.HighContrast ? SystemColors.HotTrack : palette.Accent;
                lnk.ActiveLinkColor = palette.Selected;
                lnk.VisitedLinkColor = lnk.LinkColor;
            }
            if (globalSearchDropdown.Visible) {
                RenderGlobalSearchResults(globalSearchInput.Text);
            } else if (globalSearchResults != null && !globalSearchResults.IsDisposed) {
                while (globalSearchResults.Controls.Count > 0) {
                    var old = globalSearchResults.Controls[0];
                    globalSearchResults.Controls.RemoveAt(0);
                    old.Dispose();
                }
            }
            globalSearchBar.Invalidate();
            globalSearchDropdown.Invalidate();
        }

        void LayoutGlobalSearch() {
            if (globalSearchBar == null || globalSearchBar.IsDisposed || rail == null || globalSearchTopStrip == null) return;
            int contentLeft = rail.Right;
            int contentW = Math.Max(S(320), ClientSize.Width - contentLeft);
            int stripW = Math.Max(S(320), globalSearchTopStrip.ClientSize.Width > 0 ? globalSearchTopStrip.ClientSize.Width : contentW);
            int stripH = globalSearchTopStrip.Height > 0 ? globalSearchTopStrip.Height : S(48);
            int collapsedW = Math.Min(S(280), Math.Max(S(210), stripW - S(260)));
            int expandedW = Math.Min(S(480), Math.Max(S(320), stripW - S(64)));
            float expandT = Math.Max(0f, Math.Min(1.04f, searchExpandT.Value));
            int barW = Math.Max(S(180), Math.Min(stripW - S(32), (int)Math.Round(collapsedW + (expandedW - collapsedW) * expandT)));
            int barH = S(globalSearchExpanded || expandT > 0.5f ? 34 : 32);
            int barX = Math.Max(S(16), (stripW - barW) / 2);
            int barY = Math.Max(S(4), (stripH - barH) / 2);
            globalSearchBar.SetBounds(barX, barY, barW, barH);

            int inputLeft = S(34);
            int inputRightPad = S(32);
            int ih = Math.Max(S(16), globalSearchInput.PreferredHeight);
            int iy = Math.Max(S(5), (barH - ih) / 2);
            globalSearchInput.SetBounds(inputLeft, iy, Math.Max(S(80), barW - inputLeft - inputRightPad), ih);

            if (globalSearchDropdown != null && !globalSearchDropdown.IsDisposed) {
                int ddW = Math.Max(barW, Math.Min(S(500), contentW - S(48)));
                int ddX = contentLeft + Math.Max(S(16), (contentW - ddW) / 2);
                int ddY = globalSearchTopStrip.Bottom + S(4);
                int maxH = Math.Max(S(180), Math.Min(S(400), ClientSize.Height - ddY - S(20)));
                int contentH = globalSearchResults.PreferredSize.Height + S(52);
                int ddH = Math.Max(S(116), Math.Min(maxH, contentH));
                globalSearchDropdown.SetBounds(ddX, ddY, ddW, ddH);
            }
        }

        void PaintGlobalSearchBar(Graphics g) {
            g.Clear(palette.WindowBackground);
            float scale = Math.Max(1f, uiScale);
            var st = g.Save();
            g.ScaleTransform(scale, scale);
            try {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                float lw = globalSearchBar.Width / scale;
                float lh = globalSearchBar.Height / scale;
                var rect = new RectangleF(1f, 1f, Math.Max(12f, lw - 2f), Math.Max(12f, lh - 2f));
                float radius = lh / 2f - 1f;

                Color fill;
                Color border;
                if (VisualDesign.HighContrast) {
                    fill = SystemColors.Window;
                    border = globalSearchExpanded ? SystemColors.Highlight : SystemColors.WindowText;
                } else if (globalSearchExpanded) {
                    fill = palette.Card;
                    border = palette.Selected;
                } else {
                    int blendAmt = globalSearchHovered ? 255 : (dark ? 205 : 242);
                    fill = ThemePalette.Blend(palette.WindowBackground, palette.Card, blendAmt);
                    border = Color.FromArgb(globalSearchHovered ? (dark ? 190 : 175) : (dark ? 128 : 118), palette.Border);
                }
                CompactRenderer.Fill(g, rect, fill, radius);
                using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                using (var pen = new Pen(border, globalSearchExpanded ? 1.5f : 1f)) g.DrawPath(pen, path);

                // Crisp search magnifying glass icon
                Color iconCol = VisualDesign.HighContrast
                    ? SystemColors.WindowText
                    : (globalSearchExpanded ? palette.Selected : Color.FromArgb(globalSearchHovered ? 245 : 205, secondary));
                float cx = 15f, cy = lh / 2f - 1f, r = 4.8f;
                using (var pen = new Pen(iconCol, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                    g.DrawEllipse(pen, cx - r, cy - r, r * 2f, r * 2f);
                    g.DrawLine(pen, cx + r * 0.72f, cy + r * 0.72f, cx + r + 3.2f, cy + r + 3.2f);
                }

                if (!globalSearchExpanded) {
                    Color txtCol = VisualDesign.HighContrast
                        ? SystemColors.WindowText
                        : (globalSearchHovered ? palette.Foreground : Color.FromArgb(215, secondary));
                    string hint = String.IsNullOrWhiteSpace(compatibilitySearchQuery) ? "搜索设备、型号或设置…" : compatibilitySearchQuery.Trim();
                    CompactRenderer.DrawLabel(g, hint, new RectangleF(29f, 0f, Math.Max(40f, lw - 82f), lh), 12f, false, txtCol, StringAlignment.Near);
                    // Clean keycap badge on the right
                    var kbdRect = new RectangleF(lw - 48f, (lh - 18f) / 2f, 38f, 18f);
                    if (!VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, kbdRect, Color.FromArgb(dark ? 34 : 18, palette.Foreground), 4.5f);
                        using (var kp = VisualDesign.RoundRect(kbdRect.X, kbdRect.Y, kbdRect.Width, kbdRect.Height, 4.5f))
                        using (var kpen = new Pen(Color.FromArgb(dark ? 52 : 34, palette.Border), 0.9f)) g.DrawPath(kpen, kp);
                    }
                    CompactRenderer.DrawLabel(g, "Ctrl+K", kbdRect, 10f, false, Color.FromArgb(globalSearchHovered ? 235 : 185, secondary), StringAlignment.Center);
                } else if (!String.IsNullOrEmpty(globalSearchInput.Text)) {
                    var clrRect = new RectangleF(lw - 28f, (lh - 20f) / 2f, 20f, 20f);
                    if (globalSearchClearHovered && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, clrRect, Color.FromArgb(dark ? 32 : 20, palette.Foreground), 10f);
                    }
                    Color xCol = globalSearchClearHovered ? palette.Foreground : secondary;
                    using (var xp = new Pen(xCol, 1.4f) { StartCap = LineCap.Round }) {
                        float mx = clrRect.X + clrRect.Width / 2f, my = clrRect.Y + clrRect.Height / 2f;
                        g.DrawLine(xp, mx - 3.5f, my - 3.5f, mx + 3.5f, my + 3.5f);
                        g.DrawLine(xp, mx + 3.5f, my - 3.5f, mx - 3.5f, my + 3.5f);
                    }
                }
            } finally { g.Restore(st); }
        }

        void RenderGlobalSearchResults(string query) {
            if (globalSearchResults == null || globalSearchResults.IsDisposed) return;
            globalSearchFirstAction = null;
            string trimmed = (query ?? "").Trim();
            int rowW = Math.Max(S(260), (globalSearchDropdown != null && globalSearchDropdown.Width > S(120) ? globalSearchDropdown.Width : S(440)) - S(40));

            globalSearchResults.SuspendLayout();
            try {
                while (globalSearchResults.Controls.Count > 0) {
                    var old = globalSearchResults.Controls[0];
                    globalSearchResults.Controls.RemoveAt(0);
                    old.Dispose();
                }

                // 1. Live local devices matching query
                var liveItems = BuildDeviceItems();
                if (trimmed.Length > 0 && liveItems.Count > 0) {
                    string lower = trimmed.ToLowerInvariant();
                    var matchedDevices = new List<ControlCenterDeviceItem>();
                    for (int i = 0; i < liveItems.Count && matchedDevices.Count < 4; i++) {
                        var it = liveItems[i];
                        string devDesc = String.Join(" · ", new[] { it.Transport, it.StateText, it.VerificationText }).Trim(' ', '·');
                        string hay = ((it.Name ?? "") + " " + devDesc + " " + (it.Kind ?? "") + " " + (it.Key ?? "")).ToLowerInvariant();
                        if (hay.IndexOf(lower, StringComparison.Ordinal) >= 0) matchedDevices.Add(it);
                    }
                    if (matchedDevices.Count > 0) {
                        AddGlobalSearchSectionHeading("本机已识别设备");
                        for (int i = 0; i < matchedDevices.Count; i++) {
                            var dev = matchedDevices[i];
                            string pct = dev.Battery != null && dev.Battery.Percent.HasValue ? (" · " + dev.Battery.Percent.Value + "%") : "";
                            string sub = !String.IsNullOrEmpty(dev.StateText)
                                ? ((String.IsNullOrEmpty(dev.Transport) ? "" : dev.Transport + " · ") + dev.StateText)
                                : (dev.NoBatteryReason ?? dev.Transport ?? "设备详情");
                            Action goDev = delegate {
                                CollapseGlobalSearch();
                                if (dev.HiddenFromNoBatteryList) {
                                    showHiddenNoBatteryDevices = true;
                                    showNoBatteryDevices = true;
                                }
                                SelectDeviceKey(dev.Key);
                                SelectPage(ControlCenterPage.Devices);
                                ShowNotice("已定位到设备：" + dev.Name);
                            };
                            if (globalSearchFirstAction == null) globalSearchFirstAction = goDev;
                            globalSearchResults.Controls.Add(CreateGlobalSearchRow(dev.Name + pct, sub, "设备", rowW, goDev));
                        }
                    }
                }

                // 2. Fuzzy setting & feature recommendations
                var settingMatches = ControlCenterSearchIndex.Search(trimmed, trimmed.Length == 0 ? 5 : 6);
                if (settingMatches.Count > 0) {
                    AddGlobalSearchSectionHeading(trimmed.Length == 0 ? "常用设置推荐" : "设置项与功能推荐");
                    for (int i = 0; i < settingMatches.Count; i++) {
                        var sItem = settingMatches[i];
                        Action goSetting = delegate {
                            CollapseGlobalSearch();
                            if (sItem.OpenFeedback) {
                                OpenDeviceSupportFeedback();
                            } else {
                                SelectPage(sItem.Page);
                                ShowNotice("已定位到设置：" + sItem.Title);
                            }
                        };
                        if (globalSearchFirstAction == null) globalSearchFirstAction = goSetting;
                        globalSearchResults.Controls.Add(CreateGlobalSearchRow(sItem.Title, sItem.Subtitle, "设置", rowW, goSetting));
                    }
                }

                // 3. Offline hardware compatibility catalog search
                if (trimmed.Length > 0) {
                    var compatMatches = CompatibilityCatalog.Search(trimmed, 6);
                    if (compatMatches.Count > 0) {
                        AddGlobalSearchSectionHeading("离线硬件兼容库（断网可用）");
                        for (int i = 0; i < compatMatches.Count; i++) {
                            var m = compatMatches[i];
                            string subLine = m.Kind + " · " + m.TransportSummary + " · " + m.VerificationText +
                                (!String.IsNullOrEmpty(m.MatchSummary) ? " · " + (m.MatchSummary.Length > 42 ? m.MatchSummary.Substring(0, 42) + "…" : m.MatchSummary) : "");
                            Action showCompat = delegate {
                                CollapseGlobalSearch();
                                ShowNotice("已支持硬件：" + m.Name + "（" + m.VerificationText + "）");
                            };
                            if (globalSearchFirstAction == null) globalSearchFirstAction = showCompat;
                            globalSearchResults.Controls.Add(CreateGlobalSearchRow(m.Name, subLine, "兼容库", rowW, showCompat));
                        }
                    } else if (globalSearchResults.Controls.Count == 0) {
                        var noneLbl = new Label {
                            Name = "CompatibilityNoMatchLabel",
                            Text = "未找到「" + trimmed + "」相关的设置或已适配硬件 — 点击右上角「申请新设备适配」可一键附带脱敏 VID:PID 提交支持请求。",
                            Font = subFont,
                            ForeColor = secondary,
                            BackColor = palette.Card,
                            AutoSize = true,
                            MaximumSize = new Size(rowW - S(8), S(52)),
                            Margin = Sp(4, 8, 4, 6)
                        };
                        globalSearchResults.Controls.Add(noneLbl);
                    }
                } else {
                    int noBatCount = 0;
                    for (int i = 0; i < liveItems.Count; i++) {
                        if (liveItems[i].Capability == DeviceBatteryCapability.NoBatteryPlaceholder && !liveItems[i].IsAudioOnly) noBatCount++;
                    }
                    string tip = noBatCount > 0
                        ? ("提示：可输入品牌/型号/VID:PID（如 迈从、ATK、258A:002F）或设置关键词（如 开机自启、微动效、任务栏）。检测到 " + noBatCount + " 台未读到电量外设。")
                        : "提示：可输入品牌/型号/VID:PID（如 迈从、ATK、罗技、258A:002F）或设置关键词（如 开机自启、微动效、任务栏、提醒）。";
                    globalSearchResults.Controls.Add(new Label {
                        Text = tip,
                        Font = subFont,
                        ForeColor = secondary,
                        BackColor = palette.Card,
                        AutoSize = true,
                        MaximumSize = new Size(rowW - S(8), S(48)),
                        Margin = Sp(4, 6, 4, 4)
                    });
                }
            } finally {
                globalSearchResults.ResumeLayout(true);
            }
            LayoutGlobalSearch();
        }

        void AddGlobalSearchSectionHeading(string text) {
            globalSearchResults.Controls.Add(new Label {
                Text = text,
                Font = subBoldFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoSize = true,
                Margin = Sp(4, 6, 4, 2)
            });
        }

        Control CreateGlobalSearchRow(string title, string subtitle, string tagText, int rowW, Action onClick) {
            bool rowHovered = false;
            var row = new BufferedPanel {
                Width = rowW,
                Height = S(44),
                BackColor = palette.Card,
                Margin = Sp(0, 1, 0, 1),
                Cursor = NativeCursors.Hand
            };
            row.MouseEnter += delegate { rowHovered = true; row.Invalidate(); };
            row.MouseLeave += delegate { rowHovered = false; row.Invalidate(); };
            row.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left && onClick != null) onClick();
            };
            row.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.Card);
                float scale = Math.Max(1f, uiScale);
                var st = g.Save();
                g.ScaleTransform(scale, scale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = row.Width / scale, lh = row.Height / scale;
                    if (rowHovered) {
                        Color hoverFill = VisualDesign.HighContrast ? SystemColors.Highlight : ThemePalette.Blend(palette.Card, palette.Foreground, dark ? 18 : 10);
                        CompactRenderer.Fill(g, new RectangleF(1f, 1f, lw - 2f, lh - 2f), hoverFill, 7f);
                    }
                    Color fg = VisualDesign.HighContrast && rowHovered ? SystemColors.HighlightText : palette.Foreground;
                    Color subFg = VisualDesign.HighContrast && rowHovered ? SystemColors.HighlightText : secondary;
                    // Crisp vector right-arrow chevron instead of squished tiny text tag
                    float arrowCx = lw - 14f;
                    float arrowCy = lh / 2f;
                    Color arrowCol = VisualDesign.HighContrast && rowHovered
                        ? SystemColors.HighlightText
                        : (rowHovered ? palette.Selected : Color.FromArgb(dark ? 150 : 135, secondary));
                    using (var ap = new Pen(arrowCol, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
                        g.DrawLines(ap, new[] {
                            new PointF(arrowCx - 2.6f, arrowCy - 4.4f),
                            new PointF(arrowCx + 2.0f, arrowCy),
                            new PointF(arrowCx - 2.6f, arrowCy + 4.4f)
                        });
                    }
                    float textW = Math.Max(40f, lw - 34f);
                    CompactRenderer.DrawLabel(g, title, new RectangleF(8f, 4f, textW, 18f), 12.5f, true, fg, StringAlignment.Near);
                    CompactRenderer.DrawLabel(g, subtitle, new RectangleF(8f, 22f, textW, 16f), 10.5f, false, subFg, StringAlignment.Near);
                } finally { g.Restore(st); }
            };
            return row;
        }

        internal void SelectDeviceKey(string key) {
            if (!String.IsNullOrEmpty(key)) selectedDeviceKey = key;
        }

        void LoadTheme() {
            dark = Style.Dark;
            palette = ThemePalette.Current(dark);
            dialogTheme = new DialogTheme(dark);
            secondary = ControlCenterTokens.SecondaryText(palette, dark);
        }

        Font[] RebuildFonts() {
            var oldFonts = new[] { titleFont, headingFont, bodyFont, subFont, boldFont, subBoldFont };
            float scale = uiScale * (VisualDesign.LargeFont ? 1.12f : 1f);
            titleFont = new Font("Microsoft YaHei UI", 20f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            headingFont = new Font("Microsoft YaHei UI", 16f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            bodyFont = new Font("Microsoft YaHei UI", 13.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            // Three body tiers: heading 16 bold / body + label 13.5 (regular or bold) / caption 12 (regular or bold).
            boldFont = new Font("Microsoft YaHei UI", 13.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            subFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            subBoldFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            return oldFonts;
        }

        static void DisposeFonts(Font[] fonts) {
            if (fonts == null) return;
            for (int i = 0; i < fonts.Length; i++) {
                if (fonts[i] != null) fonts[i].Dispose();
            }
        }

        void ApplyChromeColors() {
            BackColor = palette.WindowBackground;
            ForeColor = palette.Foreground;
            pageHost.BackColor = palette.WindowBackground;
            pageHost.ForeColor = palette.Foreground;
            noticeBar.BackColor = palette.RaisedSurface;
            noticeLabel.BackColor = palette.RaisedSurface;
            noticeLabel.ForeColor = palette.Foreground;
            noticeLabel.Font = subFont;
            pickerMenu.Font = subFont;
            rail.ApplyTheme(palette, dark);
            SyncSupporterRail();
            ApplyGlobalSearchTheme();
            if (IsHandleCreated) ThemedTitleBar.Apply(Handle, dialogTheme, palette.WindowBackground);
        }

        internal static Size ResolveMinimumSize(Rectangle workArea) {
            return ResolveMinimumSize(workArea, 1f);
        }

        internal static Size ResolveMinimumSize(Rectangle workArea, float dpiScale) {
            float s = Math.Max(1f, dpiScale);
            int maxW = Math.Min(Math.Max(ControlCenterTokens.Px(480, s), workArea.Width - ControlCenterTokens.Px(24, s)), Math.Max(320, workArea.Width - 24));
            int maxH = Math.Min(Math.Max(ControlCenterTokens.Px(360, s), workArea.Height - ControlCenterTokens.Px(24, s)), Math.Max(240, workArea.Height - 24));
            return new Size(Math.Min(ControlCenterTokens.Px(860, s), maxW), Math.Min(ControlCenterTokens.Px(580, s), maxH));
        }

        internal static Rectangle ClampToWorkArea(Rectangle requested, Rectangle workArea, Size minSize) {
            int w = Math.Max(Math.Min(minSize.Width, workArea.Width), Math.Min(requested.Width, workArea.Width));
            int h = Math.Max(Math.Min(minSize.Height, workArea.Height), Math.Min(requested.Height, workArea.Height));
            int x = Math.Max(workArea.Left, Math.Min(requested.X, workArea.Right - w));
            int y = Math.Max(workArea.Top, Math.Min(requested.Y, workArea.Bottom - h));
            return new Rectangle(x, y, w, h);
        }

        void ApplyInitialBounds() {
            loadingBounds = true;
            try {
                var saved = DeviceSettings.Current.ControlCenterBounds;
                Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
                Rectangle target;
                if (saved != null && saved.HasPosition && saved.Width >= 600 && saved.Height >= 420) {
                    var savedRect = new Rectangle(saved.X, saved.Y, saved.Width, saved.Height);
                    area = Screen.FromRectangle(savedRect).WorkingArea;
                    MinimumSize = ResolveMinimumSize(area, uiScale);
                    target = ClampToWorkArea(savedRect, area, MinimumSize);
                } else {
                    MinimumSize = ResolveMinimumSize(area, uiScale);
                    int w = Math.Min(S(1040), area.Width - Math.Min(S(40), Math.Max(0, area.Width / 10)));
                    int h = Math.Min(S(680), area.Height - Math.Min(S(40), Math.Max(0, area.Height / 10)));
                    target = ClampToWorkArea(new Rectangle(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2, w, h), area, MinimumSize);
                }
                Bounds = target;
            } finally {
                loadingBounds = false;
            }
        }

        void PersistBounds() {
            if (loadingBounds || WindowState != FormWindowState.Normal || Width < S(600) || Height < S(420)) return;
            bool defaults;
            var pref = DeviceSettings.ReadSnapshot(out defaults);
            if (defaults) return;
            var next = new WindowBoundsState { X = Left, Y = Top, Width = Width, Height = Height, HasPosition = true };
            if (pref.ControlCenterBounds != null && pref.ControlCenterBounds.HasPosition &&
                pref.ControlCenterBounds.X == next.X && pref.ControlCenterBounds.Y == next.Y &&
                pref.ControlCenterBounds.Width == next.Width && pref.ControlCenterBounds.Height == next.Height) return;
            pref.ControlCenterBounds = next;
            owner.SavePreferencesIfLoaded(pref);
        }

        internal void ApplyDpiScale(float nextScale, bool rescaleBounds) {
            if (Single.IsNaN(nextScale) || Single.IsInfinity(nextScale) || nextScale < 1f) nextScale = 1f;
            if (Math.Abs(nextScale - uiScale) < 0.01f) return;
            StopHotkeyCapture(false);
            float ratio = nextScale / uiScale;
            uiScale = nextScale;
            Font[] oldFonts = RebuildFonts();
            try {
                if (rail != null) rail.ApplyDpi(uiScale);
                if (noticeBar != null) {
                    noticeBar.Height = S(32);
                    noticeBar.Padding = Sp(28, 5, 28, 5);
                }
                if (pageHost != null) {
                    pageHost.Padding = Sp(30, 14, 30, 24);
                }
                if (IsHandleCreated) {
                    var area = Screen.FromHandle(Handle).WorkingArea;
                    MinimumSize = ResolveMinimumSize(area, uiScale);
                    if (rescaleBounds && WindowState == FormWindowState.Normal) {
                        var scaled = new Rectangle(Left, Top, (int)Math.Round(Width * ratio), (int)Math.Round(Height * ratio));
                        Bounds = ClampToWorkArea(scaled, area, MinimumSize);
                    }
                } else {
                    MinimumSize = Sz(860, 580);
                }
                ApplyChromeColors();
                lastDataSignature = null;
                RebuildCurrentPage();
                LayoutGlobalSearch();
            } finally {
                DisposeFonts(oldFonts);
            }
        }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            ThemedTitleBar.Apply(Handle, dialogTheme, palette.WindowBackground);
            float actual = Math.Max(1f, DialogDpi.Scale(this));
            if (Math.Abs(actual - uiScale) >= 0.01f) {
                ApplyDpiScale(actual, true);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativeSuggestedRect { internal int Left, Top, Right, Bottom; }

        protected override void WndProc(ref Message m) {
            base.WndProc(ref m);
            if (m.Msg == 0x02E0 && IsHandleCreated) {
                int msgDpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                float nextScale = (DialogDpi.DeviceDpiReader == DialogDpi.DefaultDeviceDpi && msgDpi >= 96)
                    ? (msgDpi / 96f)
                    : Math.Max(1f, DialogDpi.Scale(this));
                bool hasSuggested = m.LParam != IntPtr.Zero && WindowState == FormWindowState.Normal;
                ApplyDpiScale(nextScale, !hasSuggested);
                var area = Screen.FromHandle(Handle).WorkingArea;
                MinimumSize = ResolveMinimumSize(area, uiScale);
                if (hasSuggested) {
                    var sr = (NativeSuggestedRect)Marshal.PtrToStructure(m.LParam, typeof(NativeSuggestedRect));
                    int sw = sr.Right - sr.Left, sh = sr.Bottom - sr.Top;
                    if (sw > 0 && sh > 0) {
                        Bounds = ClampToWorkArea(new Rectangle(sr.Left, sr.Top, sw, sh), area, MinimumSize);
                    }
                } else if (WindowState == FormWindowState.Normal && (Width > area.Width || Height > area.Height || Width < MinimumSize.Width || Height < MinimumSize.Height)) {
                    Bounds = ClampToWorkArea(Bounds, area, MinimumSize);
                }
            }
            if (m.Msg == 0x001F && inSizeMove) { // WM_CANCELMODE
                inSizeMove = false;
                if (deferredDataRefresh && !ShouldDeferDataRefresh()) {
                    deferredRefreshTimer.Stop();
                    RefreshData();
                }
            }
            if (m.Msg == 0x0231) {
                inSizeMove = true;
            }
            if (m.Msg == 0x0232) {
                inSizeMove = false;
                if (IsHandleCreated) {
                    float actual = Math.Max(1f, DialogDpi.Scale(this));
                    if (Math.Abs(actual - uiScale) >= 0.01f) ApplyDpiScale(actual, true);
                    var area = Screen.FromHandle(Handle).WorkingArea;
                    MinimumSize = ResolveMinimumSize(area, uiScale);
                    if (WindowState == FormWindowState.Normal && (Width > area.Width || Height > area.Height)) {
                        Bounds = ClampToWorkArea(Bounds, area, MinimumSize);
                    }
                }
                PersistBounds();
                if (deferredDataRefresh && !ShouldDeferDataRefresh()) {
                    deferredRefreshTimer.Stop();
                    RefreshData();
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e) {
            StopHotkeyCapture(false);
            PersistBounds();
            closing = true;
            inSizeMove = false;
            noticeTimer.Stop();
            deferredRefreshTimer.Stop();
            base.OnFormClosing(e);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            if (capturingHotkeySlot != null) {
                return HandleHotkeyCaptureKey(keyData, NativeDisplay.IsWinKeyPressed());
            }
            if (keyData == (Keys.Control | Keys.K)) {
                if (globalSearchExpanded) CollapseGlobalSearch();
                else ExpandGlobalSearch(true);
                return true;
            }
            if (keyData == Keys.Escape && globalSearchExpanded) {
                CollapseGlobalSearch();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (capturingHotkeySlot != null) {
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape) {
                if (globalSearchExpanded) {
                    e.Handled = true;
                    CollapseGlobalSearch();
                    return;
                }
                e.Handled = true;
                Close();
                return;
            }
            base.OnKeyDown(e);
        }

        internal void SelectPage(ControlCenterPage page) {
            StopHotkeyCapture(false);
            if (globalSearchExpanded) CollapseGlobalSearch();
            currentPage = page;
            rail.SelectedPage = page;
            RebuildCurrentPage(true);
        }

        bool IsPointerButtonHeld() {
            if (PointerPressedReader != null) return PointerPressedReader();
            return Visible && IsHandleCreated && ContainsFocus && ((Control.MouseButtons & MouseButtons.Left) != 0);
        }

        bool ShouldDeferDataRefresh() {
            return inSizeMove || ActiveControl is TextBox || capturingHotkeySlot != null || IsPointerButtonHeld();
        }

        internal bool HasDeferredDataRefresh { get { return deferredDataRefresh; } }

        internal void RefreshData() {
            if (IsDisposed || Disposing || closing) return;
            if (InvokeRequired) {
                if (!IsHandleCreated) return;
                try { BeginInvoke((MethodInvoker)RefreshData); }
                catch (InvalidOperationException ex) { SafeDiagnostic.Transition("control_center", "invoke_data_err:" + ex.GetType().Name); }
                return;
            }
            if (rebuilding) return;
            if (ShouldDeferDataRefresh()) {
                deferredDataRefresh = true;
                // Only poll for pointer/size-move release; TextBox and hotkey capture flush on their own exit events.
                bool needsReleasePoll = (IsPointerButtonHeld() || inSizeMove) && !(ActiveControl is TextBox) && capturingHotkeySlot == null;
                if (needsReleasePoll && !deferredRefreshTimer.Enabled) deferredRefreshTimer.Start();
                return;
            }
            string sig = ComputeDataSignature();
            if (sig == lastDataSignature) {
                deferredDataRefresh = false;
                return;
            }
            RebuildCurrentPage();
        }

        internal void RefreshTheme() {
            if (IsDisposed || Disposing || closing) return;
            if (InvokeRequired) {
                if (!IsHandleCreated) return;
                try { BeginInvoke((MethodInvoker)RefreshTheme); }
                catch (InvalidOperationException ex) { SafeDiagnostic.Transition("control_center", "invoke_theme_err:" + ex.GetType().Name); }
                return;
            }
            if (rebuilding) return;
            StopHotkeyCapture(false);
            LoadTheme();
            Font[] oldFonts = RebuildFonts();
            try {
                ApplyChromeColors();
                lastDataSignature = null;
                RebuildCurrentPage();
                LayoutGlobalSearch();
            } finally {
                DisposeFonts(oldFonts);
            }
        }

        string ComputeDataSignature() {
            var pref = DeviceSettings.Current;
            var sb = new System.Text.StringBuilder();
            sb.Append(currentPage).Append('|').Append(selectedDeviceKey ?? "").Append('|').Append(selectedPlacementCard).Append('|');
            sb.Append(pref.Theme).Append('|').Append(pref.ThemeStyle).Append('|').Append(pref.PanelLayout).Append('|').Append(pref.FontSize).Append('|');
            sb.Append(pref.ReducedMotion).Append('|').Append(pref.HideTrayIcon).Append('|').Append(pref.TrayIconStyle).Append('|').Append(pref.TraySource).Append('|').Append(pref.TrayDeviceId ?? "").Append('|');
            if (pref.TrayGroups != null) {
                foreach (var tg in pref.TrayGroups) {
                    if (tg == null) continue;
                    sb.Append("grp:").Append(tg.Id ?? "").Append(':').Append(tg.Name ?? "").Append(':').Append(tg.IconStyle ?? "").Append(':').Append(tg.Source ?? "").Append(':').Append(tg.DeviceId ?? "");
                    if (tg.Members != null) {
                        foreach (string mid in tg.Members) sb.Append(',').Append(mid);
                    }
                    sb.Append(';');
                }
            }
            sb.Append(pref.LowBatteryNotifications).Append('|').Append(pref.WarningThreshold).Append('|')
              .Append(pref.CriticalBatteryNotifications).Append('|').Append(pref.CriticalThreshold).Append('|')
              .Append(pref.ChargingNotifications).Append('|').Append(pref.FullChargeNotifications).Append('|')
              .Append(pref.DeviceSortMode ?? "manual").Append('|').Append(pref.DevicesOverviewLayout ?? "grid").Append('|');
            if (pref.DeviceThresholds != null && pref.DeviceThresholds.Count > 0) {
                var thKeys = new List<string>(pref.DeviceThresholds.Keys);
                thKeys.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string tk in thKeys) sb.Append("th:").Append(tk).Append('=').Append(pref.DeviceThresholds[tk]).Append(';');
            }
            if (pref.MutedNotificationDeviceIds != null && pref.MutedNotificationDeviceIds.Count > 0) {
                var muteKeys = new List<string>(pref.MutedNotificationDeviceIds);
                muteKeys.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string mk in muteKeys) sb.Append("pm:").Append(mk).Append(';');
            }
            sb.Append('|').Append(owner.MuteStateSignature()).Append('|').Append(owner.BatteryHistoryVersion).Append('|').Append(pref.BackgroundSeconds).Append('|').Append(pref.BatteryEstimateMode ?? "").Append('|');
            sb.Append(pref.RememberReadings).Append('|').Append(pref.AutoDetectMoreDevices).Append('|').Append(pref.DpiControlEnabled).Append('|').Append(pref.AutoCheckUpdates).Append('|');
            sb.Append(pref.ShowUpdateBadge).Append('|').Append(pref.IncludeBetaUpdates).Append('|').Append(pref.CheckFeedbackReplies).Append('|');
            sb.Append(pref.SkinPluginAutoStart).Append('|').Append(StartupDiagnostics.StateVersion).Append('|');
            sb.Append(pref.SupporterToken ?? "").Append('|').Append(pref.SupporterBadgeStyle ?? "").Append('|').Append(pref.HideSupporterBadge).Append('|');
            sb.Append(owner.UpdateStatus ?? "").Append('|').Append(owner.UpdateAvailable).Append('|').Append(owner.ShouldOfferUpdateCloudMirrors).Append('|').Append(updateBannerDismissed).Append('|').Append(owner.UpdateFailure ?? "").Append('|').Append(owner.IsAdaptationExportBusy).Append('|');
            sb.Append(pref.SpeakerEndpointId ?? "").Append('|').Append(pref.HeadsetEndpointId ?? "").Append('|').Append(pref.MicrophoneEndpointId ?? "").Append('|').Append(pref.AutoSwitchHeadsetAudio ?? "").Append('|');
            if (pref.AudioHotkeys != null) {
                sb.Append("hk:").Append(pref.AudioHotkeys.ToggleOutput ?? "").Append('|')
                  .Append(pref.AudioHotkeys.SwitchSpeaker ?? "").Append('|')
                  .Append(pref.AudioHotkeys.SwitchHeadset ?? "").Append('|')
                  .Append(owner.AudioHotkeyError("toggle") ?? "").Append('|')
                  .Append(owner.AudioHotkeyError("speaker") ?? "").Append('|')
                  .Append(owner.AudioHotkeyError("headset") ?? "").Append('|')
                  .Append(owner.AudioHotkeyReadinessWarning("toggle") ?? "").Append('|');
            }
            if (owner.Audio != null) {
                sb.Append("aout:").Append(owner.Audio.ActiveOutput ?? "").Append('|').Append(owner.Audio.ConsoleOutputId ?? "").Append('|')
                  .Append(owner.Audio.SpeakerAvailable).Append('|').Append(owner.Audio.HeadsetAvailable).Append('|')
                  .Append(owner.Audio.SpeakerId ?? "").Append('|').Append(owner.Audio.SpeakerName ?? "").Append('|')
                  .Append(owner.Audio.HeadsetId ?? "").Append('|').Append(owner.Audio.HeadsetName ?? "").Append('|');
            }
            if (owner.Audio != null && owner.Audio.Devices != null) {
                sb.Append("aud:").Append(owner.Audio.Devices.Length).Append(':');
                foreach (var ad in owner.Audio.Devices) {
                    if (ad == null) continue;
                    sb.Append(ad.Id ?? "").Append(':').Append(ad.Name ?? "").Append(':').Append(ad.Flow).Append(':').Append(ad.FormFactor).Append(';');
                }
            }
            if (currentPage == ControlCenterPage.Settings) {
                if (pref.AppAudioRoutes != null && pref.AppAudioRoutes.Count > 0) {
                    var rKeys = new List<string>(pref.AppAudioRoutes.Keys);
                    rKeys.Sort(StringComparer.OrdinalIgnoreCase);
                    foreach (string rk in rKeys) sb.Append("ar:").Append(rk).Append('=').Append(pref.AppAudioRoutes[rk] ?? "").Append(';');
                }
                if (owner.Audio != null && owner.Audio.AppSessions != null) {
                    sb.Append("asess:").Append(owner.Audio.AppSessionsLoaded).Append(':').Append(owner.Audio.AppSessions.Length).Append(':');
                    foreach (var s in owner.Audio.AppSessions) {
                        if (s == null) continue;
                        sb.Append(s.Key ?? "").Append('=').Append(s.EndpointId ?? "").Append('/').Append(s.RoutedEndpointId ?? "").Append(';');
                    }
                }
            }
            if (pref.DeviceCustomDpiStages != null && pref.DeviceCustomDpiStages.Count > 0) {
                var dKeys = new List<string>(pref.DeviceCustomDpiStages.Keys);
                dKeys.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string dk in dKeys) {
                    int[] arr = pref.DeviceCustomDpiStages[dk];
                    sb.Append("cdpi:").Append(dk).Append('=').Append(arr == null ? "" : String.Join(",", Array.ConvertAll(arr, delegate(int v) { return v.ToString(); }))).Append(';');
                }
            }
            sb.Append(pref.UpdateInstallDirectory ?? "").Append('|').Append(owner.IsStableInstalled).Append('|');
            if (pref.DesktopWidget != null) {
                var w = pref.DesktopWidget;
                sb.Append(w.Enabled).Append('|').Append(w.Style).Append('|').Append(w.DockEdge).Append('|').Append(w.AutoHideOnEdge).Append('|').Append(w.HiddenStyle ?? "").Append('|').Append(w.TopMost).Append('|').Append(w.FullscreenPolicy).Append('|').Append(w.CompactOnMaximized).Append('|').Append(w.MaxDevices).Append('|').Append(w.BackgroundOpacityPercent).Append('|').Append(w.ClickThrough).Append('|').Append(w.TransparentTextTone ?? "").Append('|').Append(w.SurfaceMode ?? "").Append('|').Append(w.CustomBackgroundColor ?? "").Append('|').Append(w.CustomTextColor ?? "").Append('|');
            }
            sb.Append(pref.LocalApi != null && pref.LocalApi.Enabled).Append('|').Append(owner.LocalApiRunning).Append('|').Append(owner.LocalApiPort).Append('|');
            if (currentPage == ControlCenterPage.DesktopPlugins) {
                sb.Append(owner.SkinWatchdogStatus).Append('|').Append(SkinPluginLauncher.IsRunning()).Append('|').Append(SkinPluginLauncher.ReadOptionsSignature()).Append('|');
            } else if (currentPage == ControlCenterPage.Settings) {
                sb.Append(SkinPluginLauncher.IsRunning()).Append('|');
            }
            if (pref.TaskbarOverlay != null) {
                var tb = pref.TaskbarOverlay;
                sb.Append(tb.Enabled).Append('|').Append(tb.ShowIcons).Append('|').Append(tb.MaxDevices).Append('|').Append(tb.PrioritizeLowestBattery).Append('|').Append(tb.DockSide ?? "").Append('|').Append(tb.OffsetX).Append('|').Append(tb.HideOfflineDevices).Append('|').Append(tb.SurfaceMode ?? "").Append('|').Append(tb.OpacityPercent).Append('|').Append(tb.ScaleMode ?? "").Append('|').Append(tb.LayoutMode ?? "").Append('|').Append(tb.EarbudsDisplayMode ?? "").Append('|').Append(tb.AutoCrowdFallback).Append('|').Append(tb.MirrorOtherMonitors).Append('|').Append(tb.MonitorOverrides != null ? tb.MonitorOverrides.Count : 0).Append('|').Append(tb.MonitorDeviceName ?? "").Append('|').Append(tb.CustomBackgroundColor ?? "").Append('|').Append(tb.CustomTextColor ?? "").Append('|');
            }
            sb.Append(pref.AlwaysShowAudioSwitchCard).Append('|').Append(pref.HideMainPanelVolume).Append('|');
            sb.Append(pref.SuggestDuplicateMerge).Append('|').Append(pref.ManualMergedPairs != null ? pref.ManualMergedPairs.Count : 0).Append('|').Append(pref.DismissedMergePromptKeys != null ? pref.DismissedMergePromptKeys.Count : 0).Append('|');
            if (pref.GamepadVibrationAlert != null) {
                var gv = pref.GamepadVibrationAlert;
                sb.Append("gv:").Append(gv.Enabled).Append(':').Append(gv.PulseCount).Append(':').Append(gv.IntensityPercent).Append(':').Append(gv.DurationMs).Append('|');
            }
            if (pref.LowBatterySoundAlert != null) {
                var ls = pref.LowBatterySoundAlert;
                sb.Append("ls:").Append(ls.Enabled).Append(':').Append(ls.Mode ?? "").Append(':').Append(ls.CustomWavPath ?? "").Append(':').Append(ls.TriggerAtWarning).Append(':').Append(ls.TriggerAtCritical).Append('|');
            }
            sb.Append(pref.PrimaryTrayGroupName ?? "").Append('|');
            sb.Append(pref.TaskbarOverlayStyle ?? "").Append('|').Append(pref.BatterySemanticColorMode ?? "").Append('|').Append(pref.EnableMicroAnimations).Append('|');
            sb.Append(pref.PausePollingInFullscreen).Append('|').Append(pref.OnboardingDismissed).Append('|').Append(audioBindingScopeKey ?? "").Append('|');
            sb.Append(owner.TaskbarOverlayStatusCode).Append('|').Append(owner.TaskbarOverlayStatusMessage ?? "").Append('|').Append(owner.TaskbarOverlayDiagnostic ?? "").Append('|');
            sb.Append(owner.StoppedFamilyDeviceCount).Append('|').Append(owner.IsProbeToggleBusy).Append('|').Append(owner.IsFamilyOpBusy).Append('|');
            sb.Append(owner.GenericReady).Append('|').Append(owner.GenericError ?? "").Append('|').Append(owner.GenericHealthSummary ?? "").Append('|').Append(VendorStepAsideHelper.BuildSignature(VendorStepAsideHelper.Collect(owner.GenericHealth))).Append('|');
            sb.Append(owner.Current != null ? owner.Current.Percent.ToString() + ":" + owner.Current.Charging : "-").Append('|');
            sb.Append(owner.Dpi != null ? owner.Dpi.ActiveStage.ToString() + ":" + (owner.Dpi.Stages != null ? owner.Dpi.Stages.Count : 0) : "-").Append('|');
            sb.Append(owner.IsDpiRefreshing).Append('|').Append(owner.DpiError ?? "").Append('|');
            if (owner.WirelessDevices != null) {
                foreach (var d in owner.WirelessDevices) {
                    if (d == null) continue;
                    sb.Append(d.Key).Append(':').Append(d.Percent.HasValue ? d.Percent.Value.ToString() : "-").Append(':').Append(d.Fresh).Append(':').Append(d.Charging);
                    if (d.Dpi != null) sb.Append(':').Append(d.Dpi.Current.HasValue ? d.Dpi.Current.Value.ToString() : "-");
                    sb.Append(';');
                }
            }
            if (pref.HiddenDeviceIds != null) {
                foreach (string hid in pref.HiddenDeviceIds) sb.Append("hid:").Append(hid).Append(';');
            }
            if (pref.HiddenNoBatteryDeviceIds != null) {
                foreach (string hnb in pref.HiddenNoBatteryDeviceIds) sb.Append("hnb:").Append(hnb).Append(';');
            }
            sb.Append("shnb:").Append(showHiddenNoBatteryDevices).Append('|');
            if (pref.DeviceOrder != null) {
                foreach (string oid in pref.DeviceOrder) sb.Append("ord:").Append(oid).Append(';');
            }
            return sb.ToString();
        }

        internal void ShowExternalNotice(string text) {
            ShowNotice(text);
        }

        internal void ShowNotice(string text) {
            if (IsDisposed || String.IsNullOrEmpty(text)) return;
            noticeLabel.Text = text;
            noticeBar.Visible = true;
            noticeTimer.Stop();
            noticeTimer.Start();
        }

        internal static string BuildNoBatteryHideKey(UnadaptedDevice u) {
            if (u == null) return null;
            string baseKey = String.Format("unadapted:{0:X4}:{1:X4}", u.VendorId & 0xFFFF, u.ProductId & 0xFFFF);
            string clean = UnadaptedDevice.CleanProduct(u.Product);
            if (String.IsNullOrEmpty(clean)) return baseKey;
            uint hash = 2166136261u;
            byte[] utf8 = Encoding.UTF8.GetBytes(clean.ToLowerInvariant());
            for (int i = 0; i < utf8.Length; i++) {
                hash ^= utf8[i];
                hash *= 16777619u;
            }
            return baseKey + ":" + hash.ToString("X8");
        }

        internal List<ControlCenterDeviceItem> BuildDeviceItems() {
            var list = new List<ControlCenterDeviceItem>();
            var pref = DeviceSettings.Current;
            var layout = WirelessLayout.Build(owner, 0, 100000, true);
            var unadapted = owner.UnadaptedDevicesSnapshot;
            Func<int?, int?, UnadaptedDevice> findSameVendorUnadapted = delegate(int? vid, int? excludePid) {
                if (!vid.HasValue || unadapted == null) return null;
                for (int ui = 0; ui < unadapted.Length; ui++) {
                    var u = unadapted[ui];
                    if (u == null || u.VendorId != vid.Value) continue;
                    if (excludePid.HasValue && u.ProductId == excludePid.Value) continue;
                    string prod = (u.Product ?? "").ToLowerInvariant();
                    if (prod.Contains("receiver") || prod.Contains("dongle") || prod.Contains("接收器") || prod.Contains("2.4g") || prod.Contains("wireless")) continue;
                    return u;
                }
                return null;
            };
            foreach (var card in layout.All) {
                if (card == null || card.Id == "empty") continue;
                bool isNoBat = card.AudioOnly;
                var item = new ControlCenterDeviceItem {
                    Key = card.Id,
                    Name = card.Name,
                    Kind = card.Kind ?? "other",
                    Battery = card.Battery,
                    Card = card,
                    IsNativeMouse = card.NativeMouse,
                    IsNativeHeadset = card.NativeHeadset,
                    IsAudioOnly = card.AudioOnly,
                    Hidden = pref.HiddenDeviceIds.Contains(card.Id),
                    PinnedTray = pref.TrayDeviceId == card.Id,
                    CanRename = !card.AudioOnly && (card.NativeMouse || card.NativeHeadset || card.Device != null),
                    CanHide = true,
                    CanPinTray = !card.AudioOnly,
                    Capability = isNoBat ? DeviceBatteryCapability.NoBatteryPlaceholder : DeviceBatteryCapability.Supported
                };
                if (card.AudioOnly) {
                    item.Transport = "仅音频控制";
                    string audioState = card.Subtitle ?? "不提供电池读数";
                    item.StateText = item.Hidden ? audioState + " · 已隐藏" : audioState;
                    item.NoBatteryReason = item.Hidden ? "已隐藏" : "仅音频";
                    item.VerificationText = "系统音频通道";
                } else if (card.NativeMouse) {
                    item.Transport = "2.4 GHz 接收器";
                    var reading = owner.Current ?? owner.LastGood;
                    if (reading != null) item.LastReadingUtc = reading.TimestampUtc;
                    if (card.Battery != null && card.Battery.Fresh) {
                        item.StateText = card.Battery.ExternalChargeSpike
                            ? "外接充电中 · 电压虚高（拔线后更新真实电量）"
                            : (card.Battery.Charging ? card.Battery.ChargingLabel + " · " + card.Battery.TimeText : "在线 · " + card.Battery.TimeText);
                    } else {
                        string offlineText = FormatOfflineState("mouse", item.LastReadingUtc, "暂未取得读数");
                        var wiredCandidate = findSameVendorUnadapted(0x373B, 0x1278);
                        item.StateText = wiredCandidate != null
                            ? offlineText + String.Format(" · 检测到同品牌有线接入 ({0:X4}:{1:X4})，暂未适配有线协议", wiredCandidate.VendorId, wiredCandidate.ProductId)
                            : offlineText;
                    }
                    item.VerificationText = "本项目已实机验证（A 级）";
                    if (pref.DpiControlEnabled && owner.Dpi != null && owner.Dpi.Stages != null && owner.Dpi.Stages.Count > 0) {
                        var arr = new int[owner.Dpi.Stages.Count];
                        for (int i = 0; i < owner.Dpi.Stages.Count; i++) arr[i] = owner.Dpi.Stages[i].XDpi;
                        item.DpiStages = arr;
                        item.ActiveDpiIndex = owner.Dpi.ActiveStage;
                        item.CurrentDpi = owner.Dpi.ActiveStage >= 0 && owner.Dpi.ActiveStage < arr.Length ? (int?)arr[owner.Dpi.ActiveStage] : null;
                        item.HasWritableDpi = owner.CanSetNativeDpi;
                        item.DpiTargetToken = owner.NativeDpiToken;
                    }
                } else if (card.NativeHeadset) {
                    item.Transport = "2.4 GHz 接收器";
                    if (owner.Headset != null) item.LastReadingUtc = owner.Headset.BatteryTimestampUtc;
                    item.StateText = card.Battery != null && card.Battery.Fresh
                        ? (card.Battery.Charging ? "充电中 · " + card.Battery.TimeText : "在线 · " + card.Battery.TimeText)
                        : FormatOfflineState("headset", item.LastReadingUtc, "暂未取得读数");
                    item.VerificationText = "本项目已实机验证（A 级）";
                } else if (card.Device != null) {
                    var dev = card.Device;
                    item.Transport = String.IsNullOrEmpty(dev.Transport) ? "无线设备" : dev.Transport;
                    if (dev.ConfirmedTime != DateTime.MinValue) item.LastReadingUtc = dev.ConfirmedTime;
                    if (card.Battery != null && card.Battery.Fresh && card.Battery.ExternalChargeSpike) {
                        item.StateText = "外接充电中 · 电压虚高（拔线后更新真实电量）";
                    } else if (card.Battery != null && !card.Battery.Fresh && card.Battery.Percent.HasValue) {
                        string offlineText = FormatOfflineState(item.Kind, item.LastReadingUtc, WirelessLayout.Subtitle(dev, card.Battery));
                        var wiredCandidate = (item.Kind == "mouse" || item.Kind == "keyboard") ? findSameVendorUnadapted(dev.VendorId, dev.ProductId) : null;
                        item.StateText = wiredCandidate != null
                            ? offlineText + String.Format(" · 检测到同品牌有线接入 ({0:X4}:{1:X4})，暂未适配有线协议", wiredCandidate.VendorId, wiredCandidate.ProductId)
                            : offlineText;
                    } else {
                        item.StateText = WirelessLayout.Subtitle(dev, card.Battery);
                    }
                    item.VerificationText = dev.FamilyProbe ? "自动识别（实验），待确认" :
                        dev.VerificationLevel == "A" ? "本项目已实机验证（A 级）" :
                        dev.VerificationLevel == "B" ? "多方验证（B 级）" : "C 级，待实机验证";
                    if (card.Battery != null && card.Battery.Approximate && !card.Battery.ExternalChargeSpike) {
                        item.VerificationText += " · 硬件按档位/电压估算";
                    }
                    item.CanStopFamily = dev.CanDisable;
                    item.Buds = dev.Buds;
                    if (pref.DpiControlEnabled && dev.Dpi != null && dev.Dpi.Supported && dev.Dpi.Stages != null && dev.Dpi.Stages.Length > 0) {
                        int[] effectiveStages = WirelessLayout.EffectiveDpiStages(dev, pref);
                        item.DpiStages = effectiveStages.Length > 0 ? effectiveStages : dev.Dpi.Stages;
                        item.HardwareDpiStages = dev.Dpi.Stages;
                        item.HasCustomDpiStages = WirelessLayout.HasCustomDpiStages(dev, pref);
                        item.CurrentDpi = dev.Dpi.Current;
                        item.ActiveDpiIndex = item.HasCustomDpiStages
                            ? (dev.Dpi.Current.HasValue ? Array.IndexOf(item.DpiStages, dev.Dpi.Current.Value) : -1)
                            : ((dev.Dpi.ActiveStageIndex.HasValue && dev.Dpi.ActiveStageIndex.Value >= 0 && dev.Dpi.ActiveStageIndex.Value < item.DpiStages.Length)
                                ? dev.Dpi.ActiveStageIndex.Value
                                : (dev.Dpi.Current.HasValue ? Array.IndexOf(item.DpiStages, dev.Dpi.Current.Value) : -1));
                        item.HasWritableDpi = owner.CanSetWirelessDpi(dev.Id, dev.Dpi.TargetToken);
                        item.CanEditDpiValue = owner.CanEditWirelessDpiValue(dev.Id, dev.Dpi.TargetToken);
                        item.DpiMin = dev.Dpi.EffectiveMinDpi;
                        item.DpiMax = dev.Dpi.EffectiveMaxDpi;
                        item.DpiStep = dev.Dpi.EffectiveStepDpi;
                        item.DpiTargetToken = dev.Dpi.TargetToken;
                    }
                } else {
                    item.Transport = "已隐藏 / 离线";
                    item.StateText = card.Subtitle ?? "设备未连接";
                    item.VerificationText = "—";
                }
                list.Add(item);
            }
            if (unadapted != null) {
                var stepAsideEntries = VendorStepAsideHelper.Collect(owner.GenericHealth);
                for (int i = 0; i < unadapted.Length; i++) {
                    var u = unadapted[i];
                    if (u == null) continue;
                    string clean = UnadaptedDevice.CleanProduct(u.Product);
                    if (String.IsNullOrEmpty(clean)) clean = String.Format("USB 设备 ({0:X4}:{1:X4})", u.VendorId, u.ProductId);
                    var stepAside = stepAsideEntries.Count > 0
                        ? VendorStepAsideHelper.MatchUnadapted(u, stepAsideEntries, CompatibilityCatalog.FindEntryIdsForVidPid)
                        : null;
                    string hideKey = BuildNoBatteryHideKey(u);
                    bool isHiddenNoBat = pref.IsNoBatteryDeviceHidden(hideKey);
                    list.Add(new ControlCenterDeviceItem {
                        Key = String.Format("unadapted:{0:X4}:{1:X4}:{2}", u.VendorId, u.ProductId, i),
                        Name = clean,
                        Kind = "other",
                        Transport = String.Format("USB ({0:X4}:{1:X4})", u.VendorId, u.ProductId),
                        StateText = isHiddenNoBat
                            ? "已从未读电量列表隐藏（不影响诊断导出与后续新协议适配）"
                            : (stepAside != null
                                ? ("检测到 " + stepAside.AppName + " 正在运行，已自动避让（退出后自动显示）")
                                : "已连接（未适配或无电量接口）"),
                        NoBatteryReason = isHiddenNoBat ? "已隐藏" : (stepAside != null ? "官方驱动避让" : "读不到电量"),
                        VerificationText = stepAside != null
                            ? ("已适配设备 · 为避免与官方驱动冲突已自动避让，完全退出 " + stepAside.AppName + " 后自动恢复")
                            : "尚未适配，可在「诊断与反馈」提交资料",
                        Capability = DeviceBatteryCapability.NoBatteryPlaceholder,
                        Unadapted = u,
                        NoBatteryHideKey = hideKey,
                        HiddenFromNoBatteryList = isHiddenNoBat
                    });
                }
            }
            return list;
        }

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        const int WM_SETREDRAW = 0x000B;
        const uint RDW_ERASE = 0x0004;
        const uint RDW_FRAME = 0x0400;
        const uint RDW_INVALIDATE = 0x0001;
        const uint RDW_ALLCHILDREN = 0x0080;

        void SyncSupporterRail() {
            if (rail == null || rail.IsDisposed) return;
            var pref = DeviceSettings.Current;
            rail.ActiveSupporterBadge = (pref != null && !pref.HideSupporterBadge) ? SupporterBadgeVerifier.ResolveActive(pref) : null;
        }

        internal bool ApplySupporterToken(string rawToken, out string error) {
            SupporterBadgeInfo badge;
            if (!SupporterBadgeVerifier.TryVerify(rawToken, out badge, out error)) return false;
            string cleanToken = SupporterBadgeVerifier.NormalizeTokenInput(rawToken);
            UpdatePreference(delegate(AudioBindings p) {
                p.SupporterToken = cleanToken;
                p.SupporterBadgeStyle = badge.BadgeStyle;
                p.HideSupporterBadge = false;
            });
            SyncSupporterRail();
            ShowNotice("已激活支持者小勋章：" + badge.Glyph + " " + badge.Nickname + "（同步解锁典藏桌面皮肤）");
            return true;
        }

        void OpenSupporterTokenDialog() {
            var pref = DeviceSettings.Current;
            using (var dlg = new SupporterTokenDialog(dark, pref != null ? pref.SupporterToken : null)) {
                if (dlg.ShowDialog(this) == DialogResult.OK && dlg.VerifiedBadge != null) {
                    UpdatePreference(delegate(AudioBindings p) {
                        p.SupporterToken = dlg.NormalizedToken;
                        p.SupporterBadgeStyle = dlg.VerifiedBadge.BadgeStyle;
                        p.HideSupporterBadge = false;
                    });
                    SyncSupporterRail();
                    ShowNotice("已激活支持者小勋章：" + dlg.VerifiedBadge.Glyph + " " + dlg.VerifiedBadge.Nickname + "（同步解锁典藏桌面皮肤）");
                }
            }
        }

        void CloseInlineDpiPopup() {
            var pop = activeInlineDpiPopup;
            activeInlineDpiPopup = null;
            if (pop != null && !pop.IsDisposed) {
                try { pop.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("control_center", "close_dpi_popup:" + ex.GetType().Name); }
                try { pop.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("control_center", "dispose_dpi_popup:" + ex.GetType().Name); }
            }
        }

        void RebuildCurrentPage(bool resetScroll = false) {
            if (IsDisposed || closing || rebuilding) return;
            CloseInlineDpiPopup();
            rebuilding = true;
            deferredDataRefresh = false;
            SyncSupporterRail();
            lastDataSignature = ComputeDataSignature();

            Point savedScroll = resetScroll ? Point.Empty : pageHost.AutoScrollPosition;
            bool lockRedraw = pageHost.IsHandleCreated && pageHost.Visible;
            if (lockRedraw) SendMessage(pageHost.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            pageHost.SuspendLayout();
            bool layoutResumed = false;
            try {
                try {
                    while (pageHost.Controls.Count > 0) {
                        var old = pageHost.Controls[0];
                        pageHost.Controls.RemoveAt(0);
                        old.Dispose();
                    }
                    Control content;
                    if (currentPage == ControlCenterPage.Devices) content = BuildDevicesPage();
                    else if (currentPage == ControlCenterPage.Appearance) content = BuildAppearancePage();
                    else if (currentPage == ControlCenterPage.Placement) content = BuildPlacementPage();
                    else if (currentPage == ControlCenterPage.DesktopPlugins) content = BuildDesktopPluginsPage();
                    else if (currentPage == ControlCenterPage.Reminders) content = BuildRemindersPage();
                    else if (currentPage == ControlCenterPage.Diagnostics) content = BuildDiagnosticsPage();
                    else content = BuildSettingsPage();
                    content.Dock = DockStyle.Top;
                    pageHost.Controls.Add(content);
                } finally {
                    pageHost.ResumeLayout(true);
                    layoutResumed = true;
                    if (resetScroll) {
                        pageHost.AutoScrollPosition = Point.Empty;
                    } else if (savedScroll.X != 0 || savedScroll.Y != 0) {
                        pageHost.AutoScrollPosition = new Point(-savedScroll.X, -savedScroll.Y);
                    }
                }
            } finally {
                if (!layoutResumed && !pageHost.IsDisposed) pageHost.ResumeLayout(false);
                rebuilding = false;
                if (lockRedraw && !pageHost.IsDisposed && pageHost.IsHandleCreated) {
                    SendMessage(pageHost.Handle, WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                    RedrawWindow(pageHost.Handle, IntPtr.Zero, IntPtr.Zero, RDW_ERASE | RDW_FRAME | RDW_INVALIDATE | RDW_ALLCHILDREN);
                }
            }
        }

        Panel CreateSpacer(int height, Color? backColor = null) {
            return new Panel { Dock = DockStyle.Top, Height = Math.Max(1, S(height)), BackColor = backColor ?? palette.WindowBackground };
        }

        Panel CreatePageRoot(string title, string subtitle = null, Control headerRight = null) {
            var root = new Panel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = palette.WindowBackground };
            int headH = S(String.IsNullOrEmpty(subtitle) ? 54 : 68);
            var head = new Panel { Dock = DockStyle.Top, Height = headH, BackColor = palette.WindowBackground };
            var lbl = new Label { Name = "PageHeaderTitle", Text = title, Font = titleFont, ForeColor = palette.Foreground, BackColor = palette.WindowBackground, AutoSize = true, Location = new Point(0, S(2)) };
            head.Controls.Add(lbl);
            Label sub = null;
            if (!String.IsNullOrEmpty(subtitle)) {
                sub = new Label { Name = "PageHeaderSubtitle", Text = subtitle, Font = subFont, ForeColor = secondary, BackColor = palette.WindowBackground, AutoSize = true, AutoEllipsis = true, Location = new Point(S(1), S(34)) };
                head.Controls.Add(sub);
            }
            if (headerRight != null) {
                headerRight.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                head.Controls.Add(headerRight);
                Action place = delegate {
                    int cw = head.ClientSize.Width;
                    if (cw <= 0) return;
                    int rx = Math.Max(0, cw - headerRight.Width);
                    headerRight.Location = new Point(rx, S(6));
                    if (sub != null) {
                        sub.MaximumSize = new Size(Math.Max(S(140), rx - S(16)), S(22));
                    }
                };
                head.Resize += delegate { place(); };
                place();
            } else if (sub != null) {
                Action clampSub = delegate {
                    if (head.ClientSize.Width > S(80)) sub.MaximumSize = new Size(head.ClientSize.Width - S(4), S(24));
                };
                head.Resize += delegate { clampSub(); };
                clampSub();
            }
            root.Controls.Add(head);
            if (owner.UpdateAvailable && !updateBannerDismissed) {
                var banner = CreateUpdateInlineBanner();
                root.Controls.Add(banner);
                root.Controls.SetChildIndex(banner, 0);
            }
            return root;
        }

        static string FormatOfflineState(string kind, DateTime lastReadingUtc, string fallback) {
            string baseLabel = kind == "headset" ? "耳机已关机" : (kind == "mouse" || kind == "keyboard" || kind == "gamepad") ? "休眠或已关机" : "未连接";
            string ago = BatteryEstimate.FormatTimeAgo(lastReadingUtc, DateTime.UtcNow);
            if (!String.IsNullOrEmpty(ago)) return baseLabel + " · 上次读数 " + ago;
            return !String.IsNullOrEmpty(fallback) ? fallback : baseLabel;
        }

        internal static List<ControlCenterDeviceItem> SortDevicesByUrgency(List<ControlCenterDeviceItem> items) {
            var indexed = new List<KeyValuePair<int, ControlCenterDeviceItem>>(items.Count);
            for (int i = 0; i < items.Count; i++) indexed.Add(new KeyValuePair<int, ControlCenterDeviceItem>(i, items[i]));
            indexed.Sort(delegate(KeyValuePair<int, ControlCenterDeviceItem> a, KeyValuePair<int, ControlCenterDeviceItem> b) {
                int ra = UrgencyRank(a.Value), rb = UrgencyRank(b.Value);
                if (ra != rb) return ra.CompareTo(rb);
                int pa = a.Value.Battery != null && a.Value.Battery.Percent.HasValue ? a.Value.Battery.Percent.Value : 101;
                int pb = b.Value.Battery != null && b.Value.Battery.Percent.HasValue ? b.Value.Battery.Percent.Value : 101;
                if (pa != pb) return pa.CompareTo(pb);
                return a.Key.CompareTo(b.Key);
            });
            var sorted = new List<ControlCenterDeviceItem>(items.Count);
            for (int i = 0; i < indexed.Count; i++) sorted.Add(indexed[i].Value);
            return sorted;
        }

        static int UrgencyRank(ControlCenterDeviceItem item) {
            if (item == null || item.Battery == null || !item.Battery.Fresh || !item.Battery.Percent.HasValue) return 2;
            return item.Battery.Charging ? 1 : 0;
        }

        Panel CreateUpdateInlineBanner() {
            float bannerScale = uiScale;
            var banner = new Panel {
                Name = "UpdateInlineBanner",
                Dock = DockStyle.Top,
                Height = S(56),
                BackColor = palette.WindowBackground,
                Padding = Sp(14, 8, 12, 8),
                Margin = Sp(0, 0, 0, 12)
            };
            banner.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                var st = g.Save();
                g.ScaleTransform(bannerScale, bannerScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float lw = banner.Width / bannerScale, lh = banner.Height / bannerScale;
                    var rect = new RectangleF(1f, 1f, Math.Max(10f, lw - 2f), Math.Max(10f, lh - 10f));
                    Color fill = VisualDesign.HighContrast ? SystemColors.Window : ThemePalette.Blend(palette.Card, palette.Accent, dark ? 34 : 22);
                    Color border = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 115 : 95, palette.Accent);
                    CompactRenderer.Fill(g, rect, fill, 10f);
                    using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 10f))
                    using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
                } finally { g.Restore(st); }
            };
            string ver = String.IsNullOrEmpty(owner.UpdateVersion) ? "新版本" : "v" + owner.UpdateVersion;
            var titleLbl = new Label { Text = "发现新版本 " + ver, Font = boldFont, ForeColor = palette.Foreground, BackColor = Color.Transparent, AutoSize = true, Location = new Point(S(14), S(7)) };
            var hintLbl = new Label { Text = "包含最新设备协议与体验优化，可立即查看并安装", Font = subFont, ForeColor = secondary, BackColor = Color.Transparent, AutoSize = true, AutoEllipsis = true, Location = new Point(S(14), S(26)) };
            var laterBtn = new ControlCenterButton("稍后", palette, dark, subFont, ControlCenterButtonVariant.Quiet, null, uiScale) { Name = "UpdateBannerLaterButton" };
            laterBtn.Click += delegate { updateBannerDismissed = true; RebuildCurrentPage(); };
            var openBtn = new ControlCenterButton("查看更新", palette, dark, subFont, ControlCenterButtonVariant.Primary, null, uiScale) { Name = "UpdateBannerOpenButton" };
            openBtn.Click += delegate { owner.OpenUpdate(); };
            banner.Controls.Add(titleLbl);
            banner.Controls.Add(hintLbl);
            banner.Controls.Add(laterBtn);
            banner.Controls.Add(openBtn);
            Action layout = delegate {
                int cw = banner.ClientSize.Width;
                if (cw <= 0) return;
                int cy = (S(46) - openBtn.Height) / 2;
                openBtn.Location = new Point(Math.Max(S(180), cw - openBtn.Width - S(12)), cy);
                laterBtn.Location = new Point(Math.Max(S(110), openBtn.Left - laterBtn.Width - S(6)), cy);
                int maxW = Math.Max(S(100), laterBtn.Left - S(24));
                titleLbl.MaximumSize = new Size(maxW, S(20));
                hintLbl.MaximumSize = new Size(maxW, S(18));
            };
            banner.Resize += delegate { layout(); };
            layout();
            return banner;
        }

        Label CreateSectionHeading(string text, int topSpace = 14) {
            return new Label {
                Text = text,
                Font = subBoldFont,
                ForeColor = secondary,
                BackColor = palette.WindowBackground,
                AutoSize = true,
                Dock = DockStyle.Top,
                Padding = Sp(4, topSpace, 0, 8)
            };
        }

        ControlCenterCard CreateCard(Padding pad) {
            return new ControlCenterCard(palette, dark, Sp(pad.Left, pad.Top, pad.Right, pad.Bottom), uiScale);
        }

        Panel CreateSettingRow(string title, string subtitle, Control rightControl, bool topBorder, bool preferStacked = false, int minTextWidth = 185) {
            bool hoveredRow = false;
            int singleRowH = S(String.IsNullOrEmpty(subtitle) ? 54 : 64);
            var row = new Panel { Dock = DockStyle.Top, Height = singleRowH, BackColor = palette.Card, Padding = Sp(0, 6, 0, 6) };
            float rowScale = uiScale;
            row.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.Card);
                var st = g.Save();
                g.ScaleTransform(rowScale, rowScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float lw = row.Width / rowScale, lh = row.Height / rowScale;
                    if (hoveredRow && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, new RectangleF(4, 2, Math.Max(10, lw - 8), Math.Max(10, lh - 4)), Color.FromArgb(dark ? 10 : 8, palette.Foreground), 6f);
                    }
                    if (topBorder) {
                        // Hairline, inset 10px on both sides: visible enough to group rows, quiet enough not to box them.
                        using (var pen = new Pen(VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 62 : 78, palette.Border), 1)) {
                            g.DrawLine(pen, 10, 0, Math.Max(10, lw - 10), 0);
                        }
                    }
                } finally { g.Restore(st); }
            };
            row.MouseEnter += delegate { hoveredRow = true; row.Invalidate(); };
            row.MouseLeave += delegate { hoveredRow = false; row.Invalidate(); };

            var titleLbl = new Label { Text = title, Font = bodyFont, ForeColor = palette.Foreground, BackColor = Color.Transparent, AutoSize = true, Location = new Point(S(10), S(String.IsNullOrEmpty(subtitle) ? 17 : 11)) };
            row.Controls.Add(titleLbl);
            Label subLbl = null;
            if (!String.IsNullOrEmpty(subtitle)) {
                subLbl = new Label { Text = subtitle, Font = subFont, ForeColor = secondary, BackColor = Color.Transparent, AutoSize = true, AutoEllipsis = true, Location = new Point(S(10), S(34)) };
                row.Controls.Add(subLbl);
            }
            if (rightControl != null) {
                row.Controls.Add(rightControl);
                var segs = rightControl as ControlCenterSegments;
                bool isAutoFlow = rightControl is FlowLayoutPanel && rightControl.AutoSize;
                if (isAutoFlow) rightControl.PerformLayout();
                Size initialPref = isAutoFlow ? rightControl.GetPreferredSize(Size.Empty) : rightControl.Size;
                int initialRightW = initialPref.Width > 0 ? initialPref.Width : rightControl.Width;
                if (isAutoFlow && initialPref.Width > 0 && initialPref.Height > 0) rightControl.Size = initialPref;
                int minTextPx = S(minTextWidth);
                bool inPosition = false;
                Action position = delegate {
                    if (inPosition) return;
                    int cw = row.ClientSize.Width;
                    if (cw <= 0) return;
                    inPosition = true;
                    try {
                        if (isAutoFlow) rightControl.PerformLayout();
                        Size curPref = isAutoFlow ? rightControl.GetPreferredSize(Size.Empty) : rightControl.Size;
                        int autoW = curPref.Width > 0 ? curPref.Width : initialRightW;
                        int autoH = curPref.Height > 0 ? curPref.Height : rightControl.Height;
                        int naturalW = segs != null ? segs.NaturalWidth : (isAutoFlow ? autoW : initialRightW);
                        bool shouldStack = preferStacked || (cw - naturalW - S(28) < minTextPx && naturalW > S(130));
                        if (shouldStack) {
                            int maxW = Math.Max(S(120), cw - S(20));
                            if (segs != null) segs.FitMaxWidth(maxW);
                            else if (isAutoFlow) rightControl.Size = new Size(Math.Min(autoW, maxW), autoH);
                            else rightControl.Width = Math.Min(initialRightW, maxW);
                            int ctrlTop = S(String.IsNullOrEmpty(subtitle) ? 40 : 58);
                            int desiredH = ctrlTop + rightControl.Height + S(12);
                            if (row.Height != desiredH) row.Height = desiredH;
                            titleLbl.Location = new Point(S(10), S(10));
                            titleLbl.MaximumSize = new Size(maxW, S(24));
                            if (subLbl != null) {
                                subLbl.Location = new Point(S(10), S(32));
                                subLbl.MaximumSize = new Size(maxW, S(20));
                            }
                            rightControl.Location = new Point(S(10), ctrlTop);
                        } else {
                            if (segs != null) segs.FitMaxWidth(naturalW);
                            else if (isAutoFlow) { if (rightControl.Width != autoW || rightControl.Height != autoH) rightControl.Size = new Size(autoW, autoH); }
                            else if (rightControl.Width != initialRightW) rightControl.Width = initialRightW;
                            int targetRowH = Math.Max(singleRowH, rightControl.Height + S(12));
                            if (row.Height != targetRowH) row.Height = targetRowH;
                            titleLbl.Location = new Point(S(10), S(String.IsNullOrEmpty(subtitle) ? 17 : 11));
                            int minRx = Math.Min(S(160), minTextPx + S(18));
                            int rx = Math.Max(minRx, cw - rightControl.Width - S(10));
                            if (segs != null && rx + rightControl.Width > cw - S(10)) {
                                segs.FitMaxWidth(Math.Max(S(100), cw - rx - S(10)));
                                rx = Math.Max(minRx, cw - rightControl.Width - S(10));
                            }
                            int ry = Math.Max(S(4), (row.Height - rightControl.Height) / 2);
                            rightControl.Location = new Point(rx, ry);
                            int maxTextW = Math.Max(S(92), rx - S(18));
                            titleLbl.MaximumSize = new Size(maxTextW, S(24));
                            if (subLbl != null) {
                                subLbl.Location = new Point(S(10), S(34));
                                subLbl.MaximumSize = new Size(maxTextW, S(20));
                            }
                        }
                    } finally {
                        inPosition = false;
                    }
                };
                row.Resize += delegate { position(); };
                rightControl.SizeChanged += delegate { position(); };
                position();
            }
            return row;
        }

        Control CreateSegmentedChoices(string[] labels, int selectedIndex, Action<int> onSelect) {
            return new ControlCenterSegments(labels, selectedIndex, onSelect, palette, subFont, subBoldFont, uiScale);
        }

        ControlCenterButton CreateActionButton(string text, EventHandler onClick, bool danger = false, bool primary = false, string symbolName = null) {
            var variant = danger ? ControlCenterButtonVariant.Danger : primary ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary;
            var btn = new ControlCenterButton(text, palette, dark, subFont, variant, symbolName, uiScale);
            btn.Click += onClick;
            return btn;
        }

        static void EnsureSettingsSubObjects(AudioBindings pref) {
            if (pref == null) return;
            if (pref.DesktopWidget == null) pref.DesktopWidget = new DesktopWidgetSettings();
            if (pref.TaskbarOverlay == null) pref.TaskbarOverlay = new TaskbarOverlaySettings();
            if (pref.LowBatterySoundAlert == null) pref.LowBatterySoundAlert = new LowBatterySoundAlertSettings();
            if (pref.GamepadVibrationAlert == null) pref.GamepadVibrationAlert = new GamepadVibrationAlertSettings();
        }

        bool UpdatePreference(Action<AudioBindings> mutate, bool refreshAudio = false, bool refreshTheme = false) {
            var pref = DeviceSettings.Current;
            EnsureSettingsSubObjects(pref);
            mutate(pref);
            try {
                owner.SavePreferences(pref);
                owner.ConfigurationChanged(refreshAudio);
                if (refreshTheme) RefreshTheme();
                else RebuildCurrentPage();
                return true;
            } catch (Exception ex) {
                ShowNotice("设置未保存：" + ex.Message);
                return false;
            }
        }

        // Flicker-free in-place update for controls that do not add/remove page rows.
        void UpdatePreferenceInPlace(Action<AudioBindings> mutate, Action afterSave = null) {
            var pref = DeviceSettings.Current;
            EnsureSettingsSubObjects(pref);
            mutate(pref);
            try {
                bool prevRebuilding = rebuilding;
                rebuilding = true;
                try {
                    owner.SavePreferences(pref);
                    owner.ConfigurationChanged(false);
                } finally {
                    rebuilding = prevRebuilding;
                }
                lastDataSignature = ComputeDataSignature();
                if (afterSave != null) afterSave();
            } catch (Exception ex) {
                ShowNotice("设置未保存：" + ex.Message);
                RebuildCurrentPage();
            }
        }

        // ==================== PAGE 1: DEVICES ====================
        Control BuildDevicesPage() {
            var pref = DeviceSettings.Current;
            bool urgentSort = pref.DeviceSortMode == "urgent";
            bool overviewMode = !String.Equals(pref.DevicesOverviewLayout, "list", StringComparison.OrdinalIgnoreCase);
            var refreshBtn = CreateActionButton(Localization.T("devices.refresh_btn", "刷新电量"), delegate {
                owner.RefreshBattery(true);
                ShowNotice(Localization.T("devices.refresh_notice", "正在刷新全部设备电量…"));
            }, false, false, "refresh");

            var root = CreatePageRoot(
                Localization.T("devices.title", "设备"),
                Localization.T("devices.subtitle", "查看外设电量、续航趋势与快捷设置"),
                refreshBtn);

            if (!pref.OnboardingDismissed) {
                var onboardingCard = BuildOnboardingBanner();
                root.Controls.Add(onboardingCard);
                root.Controls.SetChildIndex(onboardingCard, 0);
                var obSpacer = CreateSpacer(12);
                root.Controls.Add(obSpacer);
                root.Controls.SetChildIndex(obSpacer, 0);
            }

            var activeStepAside = VendorStepAsideHelper.Collect(owner.GenericHealth);
            if (activeStepAside.Count > 0) {
                var stepCard = CreateCard(new Padding(14, 12, 14, 12));
                stepCard.Name = "VendorStepAsideBanner";
                stepCard.Dock = DockStyle.Top;
                string apps = VendorStepAsideHelper.JoinAppNames(activeStepAside);
                var stepTitle = new Label {
                    Name = "VendorStepAsideTitle",
                    Text = "已自动避让正在运行的官方驱动（" + apps + "）",
                    Font = boldFont,
                    ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : ThemePalette.LevelColor(35, dark),
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    AutoSize = true
                };
                var stepSub = new Label {
                    Name = "VendorStepAsideDesc",
                    Text = "为避免与官方驱动同时读写 USB 接口引发冲突，相关设备暂不读取电量；完全退出官方驱动（含系统托盘）后点「刷新电量」即可自动恢复。",
                    Font = subFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    Padding = Sp(0, 4, 0, 0)
                };
                stepCard.Controls.Add(stepSub);
                stepCard.Controls.Add(stepTitle);
                root.Controls.Add(stepCard);
                root.Controls.SetChildIndex(stepCard, 0);
                var saSpacer = CreateSpacer(12);
                root.Controls.Add(saSpacer);
                root.Controls.SetChildIndex(saSpacer, 0);
            }

            var items = BuildDeviceItems();
            if (items.Count == 0) {
                var emptyCard = CreateCard(new Padding(24));
                emptyCard.Dock = DockStyle.Top;
                emptyCard.Controls.Add(new Label {
                    Text = "当前尚未检测到外设。连接无线接收器、蓝牙或有线设备后，点右上角“刷新电量”即可显示。",
                    Font = bodyFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    AutoSize = true
                });
                root.Controls.Add(emptyCard);
                root.Controls.SetChildIndex(emptyCard, 0);
                return root;
            }

            var liveLayoutForMerge = WirelessLayout.Build(owner, 0, 100000, false);
            var dupSuggestion = DeviceMergeHelper.FindDuplicateOnlinePair(liveLayoutForMerge.All, pref);
            if (dupSuggestion != null) {
                var mergeBanner = CreateCard(new Padding(14, 10, 14, 10));
                mergeBanner.Name = "DuplicateMergeHintBanner";
                mergeBanner.Dock = DockStyle.Top;
                var mbTitle = new Label {
                    Text = "检测到两个同名在线连接（" + dupSuggestion.PrimaryName + " / " + dupSuggestion.SecondaryName + "）",
                    Font = boldFont,
                    ForeColor = palette.Foreground,
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    AutoSize = true
                };
                var mbSub = new Label {
                    Text = "如果它们是同一台外设的 2.4G 与蓝牙双连接，可合并为一张卡片共用提醒与电量历史（随时可右键解除）。",
                    Font = subFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    Padding = Sp(0, 3, 0, 6)
                };
                var mbActions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, BackColor = palette.Card, Margin = Padding.Empty };
                var doMergeBtn = CreateActionButton("合并为同一设备", delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        DeviceMergeHelper.MergeDevices(p, dupSuggestion.PrimaryId, dupSuggestion.SecondaryId, dupSuggestion.PrimaryName, dupSuggestion.SecondaryName);
                    });
                    ShowNotice("已合并双连接为同一设备卡片");
                }, true);
                doMergeBtn.Name = "AcceptDuplicateMergeButton";
                var skipMergeBtn = CreateActionButton("暂不合并", delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        DeviceMergeHelper.DismissPrompt(p, dupSuggestion.PromptKey);
                    });
                });
                var muteMergeBtn = CreateActionButton("不再提示", delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        p.SuggestDuplicateMerge = false;
                    });
                    ShowNotice("已关闭同名双连接合并提示");
                });
                mbActions.Controls.Add(doMergeBtn);
                mbActions.Controls.Add(skipMergeBtn);
                mbActions.Controls.Add(muteMergeBtn);
                mergeBanner.Controls.Add(mbActions);
                mergeBanner.Controls.Add(mbSub);
                mergeBanner.Controls.Add(mbTitle);
                root.Controls.Add(mergeBanner);
                root.Controls.SetChildIndex(mergeBanner, 0);
                var mbSpacer = CreateSpacer(10);
                root.Controls.Add(mbSpacer);
                root.Controls.SetChildIndex(mbSpacer, 0);
            }

            var supported = items.FindAll(delegate(ControlCenterDeviceItem it) { return it.Capability == DeviceBatteryCapability.Supported; });
            if (urgentSort && supported.Count > 1) supported = SortDevicesByUrgency(supported);
            var audioCards = items.FindAll(delegate(ControlCenterDeviceItem it) { return it.IsAudioOnly; });
            var noBat = items.FindAll(delegate(ControlCenterDeviceItem it) { return it.Capability == DeviceBatteryCapability.NoBatteryPlaceholder && !it.IsAudioOnly; });
            var visibleNoBat = noBat.FindAll(delegate(ControlCenterDeviceItem it) { return !it.HiddenFromNoBatteryList; });
            var hiddenNoBat = noBat.FindAll(delegate(ControlCenterDeviceItem it) { return it.HiddenFromNoBatteryList; });
            var displayNoBat = showHiddenNoBatteryDevices ? noBat : visibleNoBat;

            var visibleItems = new List<ControlCenterDeviceItem>(supported.Count + audioCards.Count + displayNoBat.Count);
            visibleItems.AddRange(supported);
            visibleItems.AddRange(audioCards);
            visibleItems.AddRange(displayNoBat);

            if (String.IsNullOrEmpty(selectedDeviceKey) || !visibleItems.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == selectedDeviceKey; })) {
                selectedDeviceKey = visibleItems.Count > 0 ? visibleItems[0].Key : items[0].Key;
            }
            var selected = items.Find(delegate(ControlCenterDeviceItem it) { return it.Key == selectedDeviceKey; });

            // Dedicated toolbar row cleanly separated from the page header (zero overlap at any width or DPI)
            int chargingCount = 0, lowCount = 0, onlineCount = 0;
            foreach (var it in supported) {
                if (it.Battery != null && it.Battery.Fresh) {
                    onlineCount++;
                    if (it.Battery.Charging) chargingCount++;
                    else if (ThemePalette.IsLow(it.Battery, pref.EffectiveWarningThreshold(it.Key))) lowCount++;
                }
            }
            var summaryParts = new List<string> { supported.Count + " 台设备" };
            if (chargingCount > 0) summaryParts.Add(chargingCount + " 台充电中");
            if (lowCount > 0) summaryParts.Add(lowCount + " 台低电量");
            else if (onlineCount > 0 && onlineCount < supported.Count) summaryParts.Add(onlineCount + " 台在线");

            var toolbar = new Panel {
                Name = "DevicesToolbar",
                Dock = DockStyle.Top,
                Height = S(42),
                BackColor = palette.WindowBackground,
                Padding = Sp(0, 0, 0, 10)
            };
            var viewSeg = CreateSegmentedChoices(new[] { "总览卡片", "分栏详情" }, overviewMode ? 0 : 1, delegate(int idx) {
                UpdatePreference(delegate(AudioBindings p) { p.DevicesOverviewLayout = idx == 0 ? "grid" : "list"; });
            });
            viewSeg.Name = "DeviceViewModeSegments";
            viewSeg.Location = new Point(0, S(1));

            var sortSeg = CreateSegmentedChoices(new[] { "手动顺序", "最紧急优先" }, urgentSort ? 1 : 0, delegate(int idx) {
                UpdatePreference(delegate(AudioBindings p) { p.DeviceSortMode = idx == 1 ? "urgent" : "manual"; });
            });
            sortSeg.Name = "DeviceSortModeSegments";
            sortSeg.Location = new Point(viewSeg.Right + S(10), S(1));

            var summaryLbl = new Label {
                Name = "DevicesSummaryLabel",
                Text = String.Join(" · ", summaryParts.ToArray()),
                Font = subFont,
                ForeColor = lowCount > 0 ? ThemePalette.LevelColor(10, dark) : secondary,
                BackColor = palette.WindowBackground,
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleRight
            };
            toolbar.Controls.Add(viewSeg);
            toolbar.Controls.Add(sortSeg);
            toolbar.Controls.Add(summaryLbl);
            Action layoutToolbar = delegate {
                int cw = toolbar.ClientSize.Width;
                if (cw <= 0) return;
                sortSeg.Location = new Point(viewSeg.Right + S(10), S(1));
                int leftEnd = sortSeg.Right + S(14);
                bool fitsRight = cw - leftEnd >= summaryLbl.Width;
                summaryLbl.Visible = fitsRight;
                if (fitsRight) summaryLbl.Location = new Point(cw - summaryLbl.Width, S(7));
            };
            toolbar.Resize += delegate { layoutToolbar(); };
            root.Controls.Add(toolbar);
            root.Controls.SetChildIndex(toolbar, 0);
            layoutToolbar();

            if (overviewMode) {
                var overviewWrap = new FlowLayoutPanel {
                    Name = "DevicesOverviewGrid",
                    Dock = DockStyle.Top,
                    AutoSize = false,
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    BackColor = palette.WindowBackground,
                    Padding = Sp(0, 2, 0, 8),
                    Margin = Padding.Empty
                };
                var cards = new List<ControlCenterOverviewCard>();
                DateTime nowUtc = owner.ClockNow;
                foreach (var it in supported) {
                    var spark = owner.GetDeviceHistory(it.Key, 24);
                    string eta = owner.EstimatedRemainingText(it.Key, it.Battery, false);
                    string muteLbl = owner.DeviceMuteLabel(it.Key);
                    int devThresh = pref.EffectiveWarningThreshold(it.Key);
                    var cardCtrl = new ControlCenterOverviewCard(it, palette, dark, uiScale, devThresh, eta, muteLbl, spark, nowUtc,
                        delegate(ControlCenterDeviceItem clicked) {
                            selectedDeviceKey = clicked.Key;
                            RebuildCurrentPage();
                        },
                        ShowDeviceContextMenu,
                        it.Key == selected.Key);
                    cards.Add(cardCtrl);
                    overviewWrap.Controls.Add(cardCtrl);
                }
                bool inOverviewLayout = false;
                Action layoutOverview = delegate {
                    if (inOverviewLayout || overviewWrap.IsDisposed || root.IsDisposed) return;
                    inOverviewLayout = true;
                    try {
                        int availW = overviewWrap.ClientSize.Width > 0
                            ? overviewWrap.ClientSize.Width
                            : Math.Max(S(240), root.ClientSize.Width - root.Padding.Horizontal);
                        int innerW = Math.Max(S(210), availW - overviewWrap.Padding.Horizontal);
                        int gap = S(12);
                        int minCardW = S(210);
                        int cols = Math.Max(1, Math.Min(4, (innerW + gap) / Math.Max(1, minCardW + gap)));
                        int cardW = Math.Max(minCardW, (innerW - (cols - 1) * gap) / cols);
                        int cardH = S(222);
                        overviewWrap.SuspendLayout();
                        try {
                            for (int i = 0; i < cards.Count; i++) {
                                bool lastInRow = (i % cols) == (cols - 1);
                                var desiredSize = new Size(cardW, cardH);
                                if (cards[i].Size != desiredSize) cards[i].Size = desiredSize;
                                var desiredMargin = new Padding(0, 0, lastInRow ? 0 : gap, gap);
                                if (cards[i].Margin != desiredMargin) cards[i].Margin = desiredMargin;
                            }
                        } finally {
                            overviewWrap.ResumeLayout(true);
                        }
                        int rowsCount = Math.Max(1, (cards.Count + cols - 1) / cols);
                        int desiredH = overviewWrap.Padding.Vertical + rowsCount * (cardH + gap) + S(2);
                        if (overviewWrap.Height != desiredH) overviewWrap.Height = desiredH;
                    } finally {
                        inOverviewLayout = false;
                    }
                };
                overviewWrap.SizeChanged += delegate { layoutOverview(); };
                root.Resize += delegate { layoutOverview(); };
                root.Controls.Add(overviewWrap);
                root.Controls.SetChildIndex(overviewWrap, 0);
                layoutOverview();

                var detailBelow = BuildDeviceDetailCard(selected);
                detailBelow.Dock = DockStyle.Top;
                root.Controls.Add(detailBelow);
                root.Controls.SetChildIndex(detailBelow, 0);

                if (audioCards.Count > 0 || noBat.Count > 0) {
                    var extraSpacer = CreateSpacer(12);
                    var extraCard = CreateCard(new Padding(14, 12, 14, 12));
                    extraCard.Name = "DevicesExtraCard";
                    extraCard.Dock = DockStyle.Top;
                    var extraItems = new List<ControlCenterDeviceItem>();
                    extraItems.AddRange(audioCards);
                    extraItems.AddRange(displayNoBat);

                    string hiddenSuffix = hiddenNoBat.Count > 0 && !showHiddenNoBatteryDevices ? (" · 已隐藏 " + hiddenNoBat.Count + " 台") : "";
                    string extraTitle = audioCards.Count > 0 && noBat.Count > 0
                        ? ("有线 / 音频与未读到电量的设备 (" + extraItems.Count + ")" + hiddenSuffix)
                        : (audioCards.Count > 0
                            ? "有线 / 音频卡片 (" + audioCards.Count + ")"
                            : (visibleNoBat.Count == 0 && !showHiddenNoBatteryDevices
                                ? "其他未读到电量的设备（已隐藏 " + hiddenNoBat.Count + " 台）"
                                : "其他未读到电量的设备 (" + displayNoBat.Count + ")" + hiddenSuffix));
                    var extraHeader = new Panel {
                        Name = "DevicesExtraHeader",
                        Dock = DockStyle.Top,
                        Height = S(26),
                        BackColor = palette.Card,
                        Margin = Padding.Empty,
                        Padding = Padding.Empty
                    };
                    var extraTitleLbl = new Label {
                        Text = extraTitle,
                        Font = subBoldFont,
                        ForeColor = secondary,
                        BackColor = palette.Card,
                        AutoSize = true,
                        AutoEllipsis = true,
                        Location = new Point(S(2), S(2))
                    };
                    var extraHintLbl = new Label {
                        Text = "点击查看详情",
                        Font = subFont,
                        ForeColor = Color.FromArgb(dark ? 145 : 165, secondary),
                        BackColor = palette.Card,
                        AutoSize = true
                    };
                    extraHeader.Controls.Add(extraTitleLbl);
                    extraHeader.Controls.Add(extraHintLbl);
                    Label toggleHiddenLbl = null;
                    Label restoreAllLbl = null;
                    if (hiddenNoBat.Count > 0) {
                        extraHintLbl.Visible = false;
                        toggleHiddenLbl = CreateHiddenNoBatteryActionLink(
                            "ToggleHiddenNoBatteryButton",
                            showHiddenNoBatteryDevices ? "收起已隐藏" : ("显示已隐藏 (" + hiddenNoBat.Count + ")"),
                            palette.Card,
                            delegate {
                                showHiddenNoBatteryDevices = !showHiddenNoBatteryDevices;
                                if (showHiddenNoBatteryDevices) showNoBatteryDevices = true;
                                RebuildCurrentPage();
                            });
                        restoreAllLbl = CreateHiddenNoBatteryActionLink(
                            "RestoreAllHiddenNoBatteryButton",
                            "全部恢复",
                            palette.Card,
                            delegate {
                                showHiddenNoBatteryDevices = false;
                                showNoBatteryDevices = true;
                                UpdatePreference(delegate(AudioBindings p) { DeviceSettings.ClearHiddenNoBatteryDevices(p); });
                                ShowNotice("已恢复全部隐藏的未读电量设备");
                            },
                            true);
                        extraHeader.Controls.Add(toggleHiddenLbl);
                        extraHeader.Controls.Add(restoreAllLbl);
                    }
                    Action layoutExtraHeader = delegate {
                        int cw = extraHeader.ClientSize.Width;
                        if (cw <= 0) return;
                        if (restoreAllLbl != null && toggleHiddenLbl != null) {
                            int rightEdge = cw - S(2);
                            int restoreW = Math.Max(restoreAllLbl.Width, restoreAllLbl.GetPreferredSize(Size.Empty).Width);
                            int toggleW = Math.Max(toggleHiddenLbl.Width, toggleHiddenLbl.GetPreferredSize(Size.Empty).Width);
                            restoreAllLbl.Location = new Point(Math.Max(S(140), rightEdge - restoreW), S(2));
                            toggleHiddenLbl.Location = new Point(Math.Max(S(80), restoreAllLbl.Left - S(12) - toggleW), S(2));
                            extraTitleLbl.MaximumSize = new Size(Math.Max(S(60), toggleHiddenLbl.Left - S(10)), S(22));
                        } else {
                            bool fits = cw - extraTitleLbl.Right >= extraHintLbl.Width + S(12);
                            extraHintLbl.Visible = fits;
                            if (fits) extraHintLbl.Location = new Point(cw - extraHintLbl.Width - S(2), S(2));
                        }
                    };
                    extraHeader.Resize += delegate { layoutExtraHeader(); };

                    var extraFlow = new FlowLayoutPanel {
                        Name = "DevicesExtraFlow",
                        Dock = DockStyle.Top,
                        AutoSize = false,
                        FlowDirection = FlowDirection.LeftToRight,
                        WrapContents = true,
                        BackColor = palette.Card,
                        Padding = Sp(0, 4, 0, 2),
                        Margin = Padding.Empty
                    };
                    var extraCtrls = new List<Control>();
                    Label allHiddenHint = null;
                    if (extraItems.Count > 0) {
                        foreach (var it in extraItems) {
                            var chip = CreateCompactNoBatteryItem(it, selected != null && it.Key == selected.Key, true);
                            extraCtrls.Add(chip);
                            extraFlow.Controls.Add(chip);
                        }
                    } else if (hiddenNoBat.Count > 0) {
                        allHiddenHint = new Label {
                            Name = "AllNoBatteryHiddenHint",
                            Text = "已隐藏全部 " + hiddenNoBat.Count + " 台未读到电量的设备，点击右上角「显示已隐藏」或「全部恢复」可随时找回（不影响诊断资料导出）。",
                            Font = subFont,
                            ForeColor = secondary,
                            BackColor = palette.Card,
                            AutoSize = true,
                            Margin = Sp(2, 4, 2, 4)
                        };
                        extraFlow.Controls.Add(allHiddenHint);
                    }
                    bool inExtraLayout = false;
                    Action layoutExtra = delegate {
                        if (inExtraLayout || extraFlow.IsDisposed || extraCard.IsDisposed || root.IsDisposed) return;
                        inExtraLayout = true;
                        try {
                            int availW = extraFlow.ClientSize.Width > 0
                                ? extraFlow.ClientSize.Width
                                : Math.Max(S(200), root.ClientSize.Width - root.Padding.Horizontal - extraCard.Padding.Horizontal);
                            int innerW = Math.Max(1, availW - extraFlow.Padding.Horizontal);
                            if (extraCtrls.Count == 0 && allHiddenHint != null) {
                                int maxHintW = Math.Max(S(160), innerW - S(4));
                                allHiddenHint.MaximumSize = new Size(maxHintW, S(80));
                                var prefSz = allHiddenHint.GetPreferredSize(new Size(maxHintW, 0));
                                int desiredHintH = extraFlow.Padding.Vertical + Math.Max(S(22), prefSz.Height) + allHiddenHint.Margin.Vertical + S(4);
                                if (extraFlow.Height != desiredHintH) {
                                    extraFlow.Height = desiredHintH;
                                    extraCard.PerformLayout();
                                }
                                layoutExtraHeader();
                                return;
                            }
                            int gapX = S(10);
                            int gapY = S(8);
                            int minItemW = S(240);
                            int itemH = S(38);
                            int cols = Math.Max(1, Math.Min(3, (innerW + gapX) / Math.Max(1, minItemW + gapX)));
                            int itemW = cols == 1 ? innerW : Math.Max(1, (innerW - (cols - 1) * gapX) / cols);
                            int rowsCount = Math.Max(1, (extraCtrls.Count + cols - 1) / cols);
                            extraFlow.SuspendLayout();
                            try {
                                for (int i = 0; i < extraCtrls.Count; i++) {
                                    bool lastInRow = (i % cols) == (cols - 1);
                                    bool lastRow = (i / cols) == (rowsCount - 1);
                                    var desiredSize = new Size(itemW, itemH);
                                    if (extraCtrls[i].Size != desiredSize) extraCtrls[i].Size = desiredSize;
                                    var desiredMargin = new Padding(0, 0, lastInRow ? 0 : gapX, lastRow ? 0 : gapY);
                                    if (extraCtrls[i].Margin != desiredMargin) extraCtrls[i].Margin = desiredMargin;
                                }
                            } finally {
                                extraFlow.ResumeLayout(true);
                            }
                            int desiredH = extraFlow.Padding.Vertical + rowsCount * itemH + Math.Max(0, rowsCount - 1) * gapY + S(2);
                            if (extraFlow.Height != desiredH) {
                                extraFlow.Height = desiredH;
                                extraCard.PerformLayout();
                            }
                            layoutExtraHeader();
                        } finally {
                            inExtraLayout = false;
                        }
                    };
                    extraFlow.SizeChanged += delegate { layoutExtra(); };
                    extraCard.SizeChanged += delegate { layoutExtra(); };
                    root.Resize += delegate { layoutExtra(); };

                    extraCard.Controls.Add(extraFlow);
                    extraCard.Controls.Add(extraHeader);
                    root.Controls.Add(extraSpacer);
                    root.Controls.SetChildIndex(extraSpacer, 0);
                    root.Controls.Add(extraCard);
                    root.Controls.SetChildIndex(extraCard, 0);
                    layoutExtra();
                }
                return root;
            }

            var split = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1, AutoSize = true, BackColor = palette.WindowBackground, Margin = Padding.Empty };
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(300)));
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            split.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var left = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = palette.WindowBackground, Padding = Sp(0, 0, 12, 0) };

            if (supported.Count > 0) {
                string groupTitle = (urgentSort ? "按紧急度排序" : "在线 / 已识别设备") + " (" + supported.Count + ")";
                left.Controls.Add(CreateGroupHeading(groupTitle));
                foreach (var it in supported) left.Controls.Add(CreateDeviceListButton(it, it.Key == selected.Key));
            }
            if (audioCards.Count > 0) {
                left.Controls.Add(CreateGroupHeading("有线 / 音频卡片 (" + audioCards.Count + ")"));
                foreach (var it in audioCards) left.Controls.Add(CreateCompactNoBatteryItem(it, it.Key == selected.Key));
            }
            if (noBat.Count > 0) {
                if (selected.Capability == DeviceBatteryCapability.NoBatteryPlaceholder && !selected.IsAudioOnly) showNoBatteryDevices = true;
                left.Controls.Add(CreateNoBatteryExpander(displayNoBat.Count, hiddenNoBat.Count, showNoBatteryDevices));
                if (showNoBatteryDevices) {
                    foreach (var it in displayNoBat) left.Controls.Add(CreateCompactNoBatteryItem(it, it.Key == selected.Key));
                }
                if (hiddenNoBat.Count > 0 && (showNoBatteryDevices || displayNoBat.Count == 0)) {
                    var splitHiddenBar = new Panel {
                        Name = "SplitHiddenNoBatteryBar",
                        Width = S(278),
                        Height = S(24),
                        BackColor = palette.WindowBackground,
                        Margin = Sp(8, 2, 0, 2)
                    };
                    var toggleHiddenBtn = CreateHiddenNoBatteryActionLink(
                        "ToggleHiddenNoBatteryButton",
                        showHiddenNoBatteryDevices ? "收起已隐藏" : ("显示已隐藏 (" + hiddenNoBat.Count + ")"),
                        palette.WindowBackground,
                        delegate {
                            showHiddenNoBatteryDevices = !showHiddenNoBatteryDevices;
                            if (showHiddenNoBatteryDevices) showNoBatteryDevices = true;
                            RebuildCurrentPage();
                        });
                    toggleHiddenBtn.Location = new Point(0, S(2));
                    var restoreAllBtn = CreateHiddenNoBatteryActionLink(
                        "RestoreAllHiddenNoBatteryButton",
                        "全部恢复",
                        palette.WindowBackground,
                        delegate {
                            showHiddenNoBatteryDevices = false;
                            showNoBatteryDevices = true;
                            UpdatePreference(delegate(AudioBindings p) { DeviceSettings.ClearHiddenNoBatteryDevices(p); });
                            ShowNotice("已恢复全部隐藏的未读电量设备");
                        },
                        true);
                    splitHiddenBar.Controls.Add(toggleHiddenBtn);
                    splitHiddenBar.Controls.Add(restoreAllBtn);
                    int splitToggleW = Math.Max(toggleHiddenBtn.Width, toggleHiddenBtn.GetPreferredSize(Size.Empty).Width);
                    restoreAllBtn.Location = new Point(splitToggleW + S(14), S(2));
                    left.Controls.Add(splitHiddenBar);
                }
            }
            left.Controls.Add(new Label {
                Text = "右键设备行可快捷静音、固定托盘或复制摘要",
                Font = subFont,
                ForeColor = Color.FromArgb(dark ? 145 : 165, secondary),
                BackColor = palette.WindowBackground,
                AutoSize = true,
                MaximumSize = new Size(S(284), S(40)),
                Margin = Sp(6, 10, 0, 4)
            });

            var right = BuildDeviceDetailCard(selected);
            right.Dock = DockStyle.Top;

            split.Controls.Add(left, 0, 0);
            split.Controls.Add(right, 1, 0);
            root.Controls.Add(split);
            root.Controls.SetChildIndex(split, 0);
            return root;
        }

        Control BuildOnboardingBanner() {
            var card = CreateCard(new Padding(16, 14, 16, 14));
            card.Name = "OnboardingBannerCard";
            card.Dock = DockStyle.Top;

            var header = new Panel { Dock = DockStyle.Top, Height = S(32), BackColor = palette.Card, Margin = Padding.Empty };
            var title = new Label {
                Text = "欢迎使用 MyFinder 电量管家 · 3 步快速上手",
                Font = boldFont,
                ForeColor = palette.Foreground,
                BackColor = palette.Card,
                AutoSize = true,
                Location = new Point(0, S(4))
            };
            var dismissBtn = CreateActionButton("知道了", delegate {
                UpdatePreference(delegate(AudioBindings p) { p.OnboardingDismissed = true; });
                ShowNotice("已收起新手引导，可随时在左侧各标签页调整体验");
            });
            dismissBtn.Name = "DismissOnboardingButton";
            header.Controls.Add(title);
            header.Controls.Add(dismissBtn);
            Action layoutHdr = delegate {
                int cw = header.ClientSize.Width;
                if (cw <= 0) return;
                dismissBtn.Location = new Point(Math.Max(S(160), cw - dismissBtn.Width), Math.Max(0, (header.Height - dismissBtn.Height) / 2));
                title.MaximumSize = new Size(Math.Max(S(120), dismissBtn.Left - S(12)), S(24));
            };
            header.Resize += delegate { layoutHdr(); };
            layoutHdr();

            var stepsFlow = new FlowLayoutPanel {
                Name = "OnboardingStepsFlow",
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                BackColor = palette.Card,
                Padding = Sp(0, 8, 0, 2),
                Margin = Padding.Empty
            };
            var step1 = new Label {
                Text = "① 连接接收器/蓝牙即可自动查看实时电量与休眠状态",
                Font = subFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoSize = true,
                Margin = Sp(0, 4, 16, 4)
            };
            var step2Btn = CreateActionButton("② 开启任务栏/桌面常驻", delegate { SelectPage(ControlCenterPage.Placement); });
            step2Btn.Name = "OnboardingPlacementButton";
            step2Btn.Margin = Sp(0, 0, 8, 4);
            var step3Btn = CreateActionButton("③ 自定义低电/充满提醒", delegate { SelectPage(ControlCenterPage.Reminders); });
            step3Btn.Name = "OnboardingNotificationsButton";
            step3Btn.Margin = Sp(0, 0, 0, 4);
            stepsFlow.Controls.Add(step1);
            stepsFlow.Controls.Add(step2Btn);
            stepsFlow.Controls.Add(step3Btn);

            card.Controls.Add(stepsFlow);
            card.Controls.Add(header);
            return card;
        }

        Label CreateHiddenNoBatteryActionLink(string name, string text, Color hostBg, EventHandler onClick, bool mutedTone = false) {
            Color baseCol = VisualDesign.HighContrast
                ? SystemColors.HotTrack
                : (mutedTone ? secondary : palette.Accent);
            Color hoverCol = VisualDesign.HighContrast ? SystemColors.HotTrack : palette.Foreground;
            var lbl = new Label {
                Name = name,
                Text = text,
                Font = subFont,
                ForeColor = baseCol,
                BackColor = hostBg,
                AutoSize = true,
                Cursor = NativeCursors.Hand
            };
            lbl.MouseEnter += delegate { lbl.ForeColor = hoverCol; };
            lbl.MouseLeave += delegate { lbl.ForeColor = baseCol; };
            lbl.Click += onClick;
            return lbl;
        }

        Control CreateNoBatteryExpander(int visibleCount, int hiddenCount, bool expanded) {
            bool hoveredExp = false;
            float rowScale = uiScale;
            var hdr = new Panel {
                Width = S(286),
                Height = S(32),
                BackColor = palette.WindowBackground,
                Margin = Sp(0, 10, 0, 2),
                Cursor = NativeCursors.Hand
            };
            hdr.MouseEnter += delegate { hoveredExp = true; hdr.Invalidate(); };
            hdr.MouseLeave += delegate { hoveredExp = false; hdr.Invalidate(); };
            hdr.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                var st = g.Save();
                g.ScaleTransform(rowScale, rowScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = hdr.Width / rowScale, lh = hdr.Height / rowScale;
                    if (hoveredExp && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, new RectangleF(1f, 2f, lw - 2f, lh - 4f), Color.FromArgb(dark ? 12 : 10, palette.Foreground), 6f);
                    }
                    string arrow = expanded ? "▾" : "▸";
                    string hiddenPart = hiddenCount > 0 && !showHiddenNoBatteryDevices ? (" · 已隐藏 " + hiddenCount) : "";
                    CompactRenderer.DrawLabel(g, arrow + "  其他未读到电量的设备 (" + visibleCount + ")" + hiddenPart, new RectangleF(8, 0, lw - 16, lh), 12f, false, hoveredExp ? palette.Foreground : secondary, StringAlignment.Near);
                } finally { g.Restore(st); }
            };
            hdr.Click += delegate {
                showNoBatteryDevices = !showNoBatteryDevices;
                RebuildCurrentPage();
            };
            return hdr;
        }

        Control CreateCompactNoBatteryItem(ControlCenterDeviceItem item, bool isSelected, bool insideCard = false) {
            bool hoveredRow = false;
            float rowScale = uiScale;
            Color hostBg = insideCard ? palette.Card : palette.WindowBackground;
            var row = new Panel {
                Name = "CompactNoBatteryItem-" + item.Key,
                Width = S(278),
                Height = S(insideCard ? 38 : 34),
                BackColor = hostBg,
                Margin = Sp(0, 0, 0, 2),
                Cursor = NativeCursors.Hand
            };
            row.MouseEnter += delegate { hoveredRow = true; row.Invalidate(); };
            row.MouseLeave += delegate { hoveredRow = false; row.Invalidate(); };
            row.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(hostBg);
                var st = g.Save();
                g.ScaleTransform(rowScale, rowScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = row.Width / rowScale, lh = row.Height / rowScale;
                    float radius = insideCard ? 8f : 6f;
                    var rect = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    if (insideCard) {
                        if (isSelected) {
                            Color selFill = VisualDesign.HighContrast
                                ? SystemColors.Highlight
                                : ThemePalette.Blend(palette.Card, palette.Accent, dark ? 26 : 16);
                            Color selBorder = VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Accent;
                            CompactRenderer.Fill(g, rect, selFill, radius);
                            using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                            using (var pen = new Pen(selBorder, 1f)) g.DrawPath(pen, path);
                            if (!VisualDesign.HighContrast) {
                                CompactRenderer.Fill(g, new RectangleF(rect.X, rect.Y + 8f, 3f, Math.Max(8f, rect.Height - 16f)), palette.Accent, 1.5f);
                            }
                        } else {
                            Color chipFill = VisualDesign.HighContrast
                                ? SystemColors.Window
                                : (hoveredRow
                                    ? ThemePalette.Blend(palette.Card, palette.Foreground, dark ? 16 : 10)
                                    : palette.RaisedSurface);
                            Color chipBorder = VisualDesign.HighContrast
                                ? palette.Foreground
                                : Color.FromArgb(hoveredRow ? (dark ? 78 : 62) : (dark ? 52 : 38), palette.Border);
                            CompactRenderer.Fill(g, rect, chipFill, radius);
                            using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                            using (var pen = new Pen(chipBorder, 1f)) g.DrawPath(pen, path);
                        }
                    } else if (isSelected) {
                        CompactRenderer.Fill(g, rect, palette.Card, radius);
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var pen = new Pen(palette.Border, 1f)) g.DrawPath(pen, path);
                    } else if (hoveredRow && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, rect, Color.FromArgb(dark ? 12 : 10, palette.Foreground), radius);
                    }
                    bool hcSel = insideCard && isSelected && VisualDesign.HighContrast;
                    Color mutedCol = item.HiddenFromNoBatteryList && !VisualDesign.HighContrast ? Color.FromArgb(dark ? 150 : 165, secondary) : secondary;
                    Color iconCol = hcSel ? SystemColors.HighlightText : (isSelected ? palette.Accent : mutedCol);
                    Color nameCol = hcSel ? SystemColors.HighlightText : (isSelected ? palette.Foreground : mutedCol);
                    Color reasonCol = hcSel ? SystemColors.HighlightText : secondary;
                    float reasonW = Math.Min(76f, Math.Max(0f, lw - 48f));
                    float reasonX = lw - reasonW - 10f;
                    float nameW = Math.Max(0f, reasonX - 32f - 6f);
                    CompactRenderer.DrawDeviceIcon(g, item.Key, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF(12f, (lh - 14f) / 2f, 14f, 14f), iconCol, false);
                    if (nameW > 4f) CompactRenderer.DrawLabel(g, item.Name, new RectangleF(32f, 0f, nameW, lh), 12f, isSelected, nameCol, StringAlignment.Near);
                    if (reasonW > 4f) CompactRenderer.DrawLabel(g, item.NoBatteryReason ?? "无电量", new RectangleF(reasonX, 0f, reasonW, lh), 12f, false, reasonCol, StringAlignment.Far);
                } finally { g.Restore(st); }
            };
            row.Click += delegate {
                if (selectedDeviceKey != item.Key) {
                    selectedDeviceKey = item.Key;
                    RebuildCurrentPage();
                }
            };
            row.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Right) ShowDeviceContextMenu(item, row, e.Location);
            };
            return row;
        }

        Label CreateGroupHeading(string text) {
            return new Label {
                Text = text,
                Font = subBoldFont,
                ForeColor = secondary,
                BackColor = palette.WindowBackground,
                AutoSize = true,
                Margin = Sp(6, 6, 0, 6)
            };
        }

        Control CreateDeviceListButton(ControlCenterDeviceItem item, bool isSelected) {
            bool hoveredRow = false;
            float rowScale = uiScale;
            bool isFresh = item.Battery != null && item.Battery.Fresh;
            bool isCharging = isFresh && item.Battery.Charging;
            bool isOffline = item.Battery != null && !isFresh && item.Battery.Percent.HasValue;
            Color chargeCol = ThemePalette.LevelColor(100, dark);
            var row = new Panel {
                Width = S(286),
                Height = S(64),
                BackColor = palette.WindowBackground,
                Margin = Sp(0, 0, 0, 5),
                Cursor = NativeCursors.Hand
            };
            row.MouseEnter += delegate { hoveredRow = true; row.Invalidate(); };
            row.MouseLeave += delegate { hoveredRow = false; row.Invalidate(); };
            row.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                var st = g.Save();
                g.ScaleTransform(rowScale, rowScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = row.Width / rowScale, lh = row.Height / rowScale;
                    var rect = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                    if (isSelected) {
                        Color cardFill = isCharging && !VisualDesign.HighContrast
                            ? ThemePalette.Blend(palette.Card, chargeCol, dark ? 18 : 12)
                            : palette.Card;
                        CompactRenderer.Fill(g, rect, cardFill, 9f);
                        Color bCol = isCharging && !VisualDesign.HighContrast ? Color.FromArgb(dark ? 155 : 165, chargeCol) : palette.Border;
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 9f))
                        using (var pen = new Pen(bCol, 1f)) g.DrawPath(pen, path);
                        CompactRenderer.Fill(g, new RectangleF(1f, rect.Y + 14f, 3f, rect.Height - 28f), isCharging ? chargeCol : palette.Accent, 1.5f);
                    } else if (isCharging && !VisualDesign.HighContrast) {
                        Color chFill = hoveredRow ? ThemePalette.Blend(palette.Card, chargeCol, dark ? 24 : 18) : ThemePalette.Blend(palette.WindowBackground, chargeCol, dark ? 16 : 10);
                        CompactRenderer.Fill(g, rect, chFill, 9f);
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 9f))
                        using (var pen = new Pen(Color.FromArgb(dark ? 110 : 125, chargeCol), 1f)) g.DrawPath(pen, path);
                    } else if (hoveredRow && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, rect, Color.FromArgb(dark ? 14 : 12, palette.Foreground), 9f);
                    }

                    var tile = new RectangleF(12, 14, 36, 36);
                    bool showTileBox = dark || isSelected || hoveredRow || isCharging || VisualDesign.HighContrast;
                    if (showTileBox) {
                        Color tileFill = isCharging && !VisualDesign.HighContrast
                            ? ThemePalette.Blend(palette.RaisedSurface, chargeCol, dark ? 28 : 20)
                            : palette.RaisedSurface;
                        CompactRenderer.Fill(g, tile, tileFill, 8f);
                        if (!VisualDesign.HighContrast) {
                            Color tileBorder = isCharging ? Color.FromArgb(dark ? 95 : 110, chargeCol) : Color.FromArgb(dark ? 45 : 35, palette.Border);
                            using (var tp = VisualDesign.RoundRect(tile.X, tile.Y, tile.Width, tile.Height, 8f))
                            using (var tpen = new Pen(tileBorder, 1f)) g.DrawPath(tpen, tp);
                        }
                    }
                    Color symColor = isCharging
                        ? chargeCol
                        : (isFresh && ThemePalette.IsLow(item.Battery, DeviceSettings.Current.EffectiveWarningThreshold(item.Key))
                            ? ThemePalette.LevelColor(10, dark)
                            : (isOffline ? Color.FromArgb(165, secondary) : (isSelected ? palette.Foreground : ThemePalette.Blend(secondary, palette.Foreground, 110))));
                    CompactRenderer.DrawDeviceIcon(g, item.Key, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF(tile.X + 9, tile.Y + 9, 18, 18), symColor, isOffline);

                    Color nameCol = isOffline && !isSelected ? ThemePalette.Blend(palette.Foreground, secondary, 130) : palette.Foreground;
                    CompactRenderer.DrawLabel(g, item.Name, new RectangleF(58, 12, 148, 20), 13.5f, true, nameCol, StringAlignment.Near);
                    string muteLbl = owner.DeviceMuteLabel(item.Key);
                    string subText;
                    Color subCol = secondary;
                    if (!String.IsNullOrEmpty(muteLbl)) {
                        subText = "已静音 · " + item.Transport;
                    } else if (item.Hidden) {
                        subText = "已隐藏 · " + item.Transport;
                    } else if (isCharging) {
                        subText = item.Battery.ChargingLabel + " · " + item.Transport;
                        subCol = chargeCol;
                    } else if (isOffline) {
                        string ago = BatteryEstimate.FormatTimeAgo(item.LastReadingUtc, DateTime.UtcNow);
                        string offBase = item.Kind == "headset" ? "已关机" : "休眠/关机";
                        subText = !String.IsNullOrEmpty(ago) ? offBase + " · " + ago : offBase;
                    } else {
                        subText = item.Transport;
                    }
                    CompactRenderer.DrawLabel(g, subText, new RectangleF(58, 34, 148, 18), 11.5f, isCharging, subCol, StringAlignment.Near);

                    if (item.Capability == DeviceBatteryCapability.NoBatteryPlaceholder) {
                        CompactRenderer.DrawLabel(g, item.NoBatteryReason ?? "无电量", new RectangleF(206, 21, 68, 20), 12f, false, secondary, StringAlignment.Far);
                    } else if (item.Battery != null && item.Battery.Percent.HasValue) {
                        Color level = isCharging ? chargeCol : (isFresh ? ThemePalette.LevelColor(item.Battery.Percent, dark) : secondary);
                        string pctStr = item.Battery.Percent.Value + "%";
                        if (isCharging) {
                            float pctW = pctStr.Length >= 4 ? 42f : (pctStr.Length == 3 ? 34f : 26f);
                            CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(274f - pctW - 11f, 16f, 10f, 11f), chargeCol);
                        }
                        CompactRenderer.DrawLabel(g, pctStr, new RectangleF(214, 11, 60, 22), 16f, true, level, StringAlignment.Far);
                        var bar = new RectangleF(214, 40, 60, 3.5f);
                        CompactRenderer.Fill(g, bar, palette.Track, 1.75f);
                        float fw = bar.Width * Math.Max(0, Math.Min(100, item.Battery.Percent.Value)) / 100f;
                        if (fw > 0) CompactRenderer.Fill(g, new RectangleF(bar.X, bar.Y, fw, bar.Height), level, 1.75f);
                    } else {
                        CompactRenderer.DrawLabel(g, "—", new RectangleF(206, 19, 68, 22), 16f, false, secondary, StringAlignment.Far);
                    }
                } finally { g.Restore(st); }
            };
            row.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Right) {
                    ShowDeviceContextMenu(item, row, e.Location);
                } else if (e.Button == MouseButtons.Left && selectedDeviceKey != item.Key) {
                    selectedDeviceKey = item.Key;
                    RebuildCurrentPage();
                }
            };
            return row;
        }

        void ShowDeviceContextMenu(ControlCenterDeviceItem item, Control anchor, Point location) {
            if (item == null || anchor == null || anchor.IsDisposed) return;
            var oldItems = new ToolStripItem[pickerMenu.Items.Count];
            pickerMenu.Items.CopyTo(oldItems, 0);
            pickerMenu.Items.Clear();
            foreach (var old in oldItems) old.Dispose();

            var copyItem = new ToolStripMenuItem("复制设备信息");
            copyItem.Click += delegate {
                string pctStr = item.Battery != null && item.Battery.Percent.HasValue ? item.Battery.Percent.Value + "%" : "无读数";
                string etaStr = owner.EstimatedRemainingText(item.Key, item.Battery, false);
                string summary = item.Name + " | " + item.Transport + " | " + pctStr + " | " + (item.StateText ?? "") + (String.IsNullOrEmpty(etaStr) ? "" : " | " + etaStr);
                if (copyText != null) copyText(summary);
                ShowNotice("已复制设备信息");
            };
            pickerMenu.Items.Add(copyItem);

            if (item.Capability == DeviceBatteryCapability.Supported) {
                pickerMenu.Items.Add(new ToolStripSeparator());
                string muteLbl = owner.DeviceMuteLabel(item.Key);
                if (!String.IsNullOrEmpty(muteLbl)) {
                    var unmuteItem = new ToolStripMenuItem("取消静音提醒（" + muteLbl + "）");
                    unmuteItem.Click += delegate {
                        owner.UnmuteDeviceNotifications(item.Key);
                        if (DeviceSettings.Current.IsDeviceNotificationMuted(item.Key)) {
                            UpdatePreference(delegate(AudioBindings p) { p.SetDeviceNotificationMuted(item.Key, false); });
                        } else {
                            RebuildCurrentPage();
                        }
                        ShowNotice("已恢复「" + item.Name + "」的电量提醒");
                    };
                    pickerMenu.Items.Add(unmuteItem);
                } else {
                    var mute1h = new ToolStripMenuItem("静音提醒 1 小时");
                    mute1h.Click += delegate {
                        owner.MuteDeviceNotifications(item.Key, TimeSpan.FromHours(1));
                        ShowNotice("已静音「" + item.Name + "」提醒 1 小时");
                        RebuildCurrentPage();
                    };
                    var muteSess = new ToolStripMenuItem("本次会话静音提醒");
                    muteSess.Click += delegate {
                        owner.MuteDeviceNotifications(item.Key, null);
                        ShowNotice("本次运行期间不再提醒「" + item.Name + "」");
                        RebuildCurrentPage();
                    };
                    var mutePerm = new ToolStripMenuItem("永久静音此设备提醒");
                    mutePerm.Click += delegate {
                        UpdatePreference(delegate(AudioBindings p) { p.SetDeviceNotificationMuted(item.Key, true); });
                        ShowNotice("已永久静音「" + item.Name + "」的电量提醒");
                    };
                    pickerMenu.Items.Add(mute1h);
                    pickerMenu.Items.Add(muteSess);
                    pickerMenu.Items.Add(mutePerm);
                }
            }

            if (item.Capability == DeviceBatteryCapability.Supported) {
                pickerMenu.Items.Add(new ToolStripSeparator());
                var prefNow = DeviceSettings.Current;
                bool isMergedPrimary;
                var existingPair = DeviceMergeHelper.FindPairFor(prefNow, item.Key, out isMergedPrimary);
                if (existingPair != null) {
                    string partnerLabel = isMergedPrimary
                        ? (String.IsNullOrWhiteSpace(existingPair.SecondaryName) ? existingPair.SecondaryId : existingPair.SecondaryName)
                        : (String.IsNullOrWhiteSpace(existingPair.PrimaryName) ? existingPair.PrimaryId : existingPair.PrimaryName);
                    var unmergeItem = new ToolStripMenuItem("解除双连接合并（" + partnerLabel + "）");
                    unmergeItem.Click += delegate {
                        UpdatePreference(delegate(AudioBindings p) { DeviceMergeHelper.UnmergeDevice(p, item.Key); });
                        ShowNotice("已解除「" + item.Name + "」的双连接合并，历史曲线与卡片已分别恢复");
                    };
                    pickerMenu.Items.Add(unmergeItem);
                } else {
                    var mergeMenu = new ToolStripMenuItem("与另一连接合并");
                    var cands = owner.KnownMergeCandidates(item.Key);
                    if (cands.Count == 0) {
                        var noneItem = new ToolStripMenuItem("暂无可合并的其他连接") { Enabled = false };
                        mergeMenu.DropDownItems.Add(noneItem);
                    } else {
                        for (int ci = 0; ci < cands.Count; ci++) {
                            var cand = cands[ci];
                            string candLabel = cand.Name + "（" + cand.Transport + (cand.Online ? "" : " · 当前离线") + "）";
                            var mi = new ToolStripMenuItem(candLabel);
                            mi.Click += delegate {
                                UpdatePreference(delegate(AudioBindings p) {
                                    DeviceMergeHelper.MergeDevices(p, item.Key, cand.DeviceId, item.Name, cand.Name);
                                });
                                ShowNotice("已将「" + item.Name + "」与「" + cand.Name + "」合并为同一设备");
                            };
                            mergeMenu.DropDownItems.Add(mi);
                        }
                    }
                    pickerMenu.Items.Add(mergeMenu);
                }
            }

            pickerMenu.Items.Add(new ToolStripSeparator());
            string existingCustomIcon = DeviceSettings.Current.CustomIconForDevice(item.Key);
            var pickIconItem = new ToolStripMenuItem(Localization.T("menu.custom_icon.pick", "自定义图标 (.ico / .png)…"));
            pickIconItem.Click += delegate {
                using (var dlg = new OpenFileDialog()) {
                    dlg.Title = Localization.T("icon.dialog.title", "选择设备自定义图标（.ico 或 .png）");
                    dlg.Filter = Localization.T("icon.dialog.filter", "图标与图片 (*.ico;*.png)|*.ico;*.png");
                    dlg.CheckFileExists = true;
                    dlg.Multiselect = false;
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    string managedPath, iconErr;
                    if (!CustomDeviceIconStore.ImportIconForDevice(item.Key, dlg.FileName, out managedPath, out iconErr)) {
                        ShowNotice(iconErr ?? Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效"));
                        return;
                    }
                    string prevIcon = DeviceSettings.Current.CustomIconForDevice(item.Key);
                    if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceCustomIcon(item.Key, managedPath); })) {
                        if (!String.IsNullOrEmpty(prevIcon) && !String.Equals(prevIcon, managedPath, StringComparison.OrdinalIgnoreCase)) {
                            CustomDeviceIconStore.DeleteManagedIconIfUnreferenced(prevIcon, DeviceSettings.Current);
                        }
                        ShowNotice(Localization.Format("menu.custom_icon.applied", "已为「{0}」设置自定义图标", item.Name));
                    } else {
                        CustomDeviceIconStore.DeleteManagedIconIfUnreferenced(managedPath, DeviceSettings.Current);
                    }
                }
            };
            pickerMenu.Items.Add(pickIconItem);
            if (!String.IsNullOrEmpty(existingCustomIcon)) {
                var resetIconItem = new ToolStripMenuItem(Localization.T("menu.custom_icon.reset", "恢复默认图标"));
                resetIconItem.Click += delegate {
                    CustomDeviceIconStore.InvalidatePath(existingCustomIcon);
                    if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceCustomIcon(item.Key, null); })) {
                        CustomDeviceIconStore.DeleteManagedIconIfUnreferenced(existingCustomIcon, DeviceSettings.Current);
                        ShowNotice(Localization.Format("menu.custom_icon.reset_done", "已恢复「{0}」的默认图标", item.Name));
                    }
                };
                pickerMenu.Items.Add(resetIconItem);
            }

            bool hasNoBatHide = item.Unadapted != null && !String.IsNullOrEmpty(item.NoBatteryHideKey);
            if (item.CanPinTray || item.CanHide || hasNoBatHide) pickerMenu.Items.Add(new ToolStripSeparator());
            if (item.CanPinTray) {
                var pinItem = new ToolStripMenuItem(item.PinnedTray ? "取消固定为托盘图标" : "设为托盘主图标");
                pinItem.Click += delegate {
                    UpdatePreference(delegate(AudioBindings p) { p.TrayDeviceId = item.PinnedTray ? null : item.Key; });
                    ShowNotice(item.PinnedTray ? "已恢复自动选择托盘图标" : "已将「" + item.Name + "」设为托盘主图标");
                };
                pickerMenu.Items.Add(pinItem);
            }
            if (item.CanHide) {
                var hideItem = new ToolStripMenuItem(item.Hidden ? "恢复在主面板显示" : "在主面板隐藏");
                hideItem.Click += delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        if (item.Hidden) p.HiddenDeviceIds.Remove(item.Key);
                        else if (!p.HiddenDeviceIds.Contains(item.Key)) p.HiddenDeviceIds.Add(item.Key);
                    });
                    ShowNotice(item.Hidden ? "已恢复显示「" + item.Name + "」" : "已在主面板隐藏「" + item.Name + "」");
                };
                pickerMenu.Items.Add(hideItem);
            }
            if (hasNoBatHide) {
                var hideNoBatItem = new ToolStripMenuItem(item.HiddenFromNoBatteryList ? "恢复在未读电量列表显示" : "在未读电量列表中隐藏") {
                    Name = "ContextHideNoBatteryItem"
                };
                hideNoBatItem.Click += delegate {
                    bool nextHidden = !item.HiddenFromNoBatteryList;
                    if (nextHidden && selectedDeviceKey == item.Key && !showHiddenNoBatteryDevices) selectedDeviceKey = null;
                    UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetNoBatteryDeviceHidden(p, item.NoBatteryHideKey, nextHidden); });
                    ShowNotice(nextHidden ? ("已隐藏「" + item.Name + "」，可随时点击「显示已隐藏」恢复") : ("已恢复显示「" + item.Name + "」"));
                };
                pickerMenu.Items.Add(hideNoBatItem);
            }

            ThemedContextMenu.Apply(pickerMenu);
            pickerMenu.Show(anchor, location);
        }

        Control BuildDeviceDetailCard(ControlCenterDeviceItem item) {
            var card = CreateCard(new Padding(16, 16, 16, 14));
            var pref = DeviceSettings.Current;
            int effectiveThresh = pref.EffectiveWarningThreshold(item.Key);
            bool isFresh = item.Battery != null && item.Battery.Fresh;
            bool isCharging = isFresh && item.Battery.Charging;
            bool isLow = isFresh && !isCharging && ThemePalette.IsLow(item.Battery, effectiveThresh);
            if (isCharging) card.AccentBorderColor = ThemePalette.LevelColor(100, dark);

            var allHistory = owner.GetDeviceHistory(item.Key, 168);
            var estimate = BatteryEstimate.Summarize(allHistory, item.Battery != null ? item.Battery.Percent : (int?)null, isCharging, pref.BatteryEstimateMode);
            string remText = estimate.EstimatedHoursLeft.HasValue ? BatteryEstimate.FormatSummaryRemaining(estimate) : null;

            var hero = new Panel { Dock = DockStyle.Top, Height = S(116), BackColor = palette.Card, Padding = Sp(8, 4, 8, 8) };
            var ring = new ControlCenterHeroRing(palette, dark, uiScale) { Location = new Point(S(8), S(6)) };
            ring.UpdateValue(palette, dark, item.Battery != null ? item.Battery.Percent : (int?)null, isFresh, isCharging, effectiveThresh);
            hero.Controls.Add(ring);

            var hName = new Label { Text = item.Name, Font = headingFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = true, Location = new Point(S(118), S(10)) };
            string kindCn = item.Kind == "mouse" ? "鼠标" : item.Kind == "headset" ? "耳机" : item.Kind == "speaker" ? "扬声器" : item.Kind == "keyboard" ? "键盘" : item.Kind == "gamepad" ? "手柄" : "外设";
            var hMeta = new Label { Text = kindCn + " · " + item.Transport, Font = subFont, ForeColor = secondary, BackColor = palette.Card, AutoSize = true, Location = new Point(S(118), S(38)) };

            var badgeRow = new FlowLayoutPanel {
                Location = new Point(S(118), S(64)),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            if (isCharging) {
                var chargeBadge = new ControlCenterBadge("⚡ " + item.Battery.ChargingLabel, palette, dark, subFont, ControlCenterBadgeTone.Positive, false, false, uiScale) {
                    Name = "DeviceChargingBadge",
                    Margin = Sp(0, 0, 6, 0),
                    SurfaceColor = palette.Card
                };
                badgeRow.Controls.Add(chargeBadge);
            }
            string stateLabel = item.StateText ?? "";
            if (isCharging && stateLabel.StartsWith("充电中 · ")) {
                stateLabel = "更新于 " + stateLabel.Substring("充电中 · ".Length);
            } else if (isCharging && stateLabel.StartsWith("已插线充电 · ")) {
                stateLabel = "更新于 " + stateLabel.Substring("已插线充电 · ".Length);
            }
            var badgeTone = isCharging ? ControlCenterBadgeTone.Muted : (isLow ? ControlCenterBadgeTone.Accent : isFresh ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted);
            if (!isCharging || (!String.IsNullOrEmpty(stateLabel) && stateLabel != "充电中" && stateLabel != "已插线充电")) {
                var stateBadge = new ControlCenterBadge(stateLabel, palette, dark, subFont, badgeTone, false, true, uiScale) {
                    Margin = Sp(0, 0, 6, 0),
                    SurfaceColor = palette.Card
                };
                badgeRow.Controls.Add(stateBadge);
            }
            if (!isCharging && isFresh && !String.IsNullOrEmpty(remText)) {
                var remBadge = new ControlCenterBadge(remText, palette, dark, subFont, ControlCenterBadgeTone.Muted, false, true, uiScale) {
                    Name = "DeviceRemainingBadge",
                    Margin = Padding.Empty,
                    SurfaceColor = palette.Card
                };
                badgeRow.Controls.Add(remBadge);
            }

            var heroMoreBtn = CreateActionButton("", delegate {
                ShowDeviceContextMenu(item, hero, new Point(Math.Max(0, hero.ClientSize.Width - S(160)), S(42)));
            }, false, false, "more");
            heroMoreBtn.Name = "DeviceHeroActionsButton";
            heroMoreBtn.Size = ControlCenterTokens.Sz(32, 28, uiScale);
            heroMoreBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            hero.Controls.Add(hName);
            hero.Controls.Add(hMeta);
            hero.Controls.Add(badgeRow);
            hero.Controls.Add(heroMoreBtn);
            Action layoutHero = delegate {
                int cw = hero.ClientSize.Width;
                if (cw <= 0) return;
                int bx = Math.Max(S(160), cw - heroMoreBtn.Width - S(4));
                heroMoreBtn.Location = new Point(bx, S(10));
                int maxHeaderW = Math.Max(S(110), bx - S(124));
                hName.MaximumSize = new Size(maxHeaderW, S(28));
                hMeta.MaximumSize = new Size(maxHeaderW, S(20));
                badgeRow.MaximumSize = new Size(Math.Max(S(140), cw - S(124)), S(48));
            };
            hero.Resize += delegate { layoutHero(); };
            layoutHero();

            var rows = new List<Control>();
            if (item.Buds != null && item.Buds.HasAnyReading) {
                rows.Add(CreateTwsBudsSection(item.Buds));
            }
            if (item.Capability == DeviceBatteryCapability.Supported) {
                rows.Add(CreateBatteryHistorySection(item, estimate, effectiveThresh));
            }
            if (item.CanRename) {
                var input = new ControlCenterTextBox(item.Name, palette, dark, subFont, 224, uiScale);
                input.Committed += delegate {
                    if (rebuilding || closing || IsDisposed) return;
                    string trimmed = (input.ValueText ?? "").Trim();
                    if (trimmed == item.Name) {
                        if (deferredDataRefresh) RefreshData();
                        return;
                    }
                    UpdatePreference(delegate(AudioBindings p) {
                        if (item.IsNativeMouse) p.MouseAlias = trimmed;
                        else if (item.IsNativeHeadset) p.HeadsetAlias = trimmed;
                        else if (String.IsNullOrEmpty(trimmed)) p.DeviceAliases.Remove(item.Key);
                        else p.DeviceAliases[item.Key] = trimmed;
                    });
                    ShowNotice("显示名称已保存");
                };
                rows.Add(CreateSettingRow("显示名称", "留空恢复默认名", input, true, false, 110));
            }

            if (item.DpiStages != null && item.DpiStages.Length > 0) {
                string[] labels = new string[item.DpiStages.Length];
                for (int i = 0; i < item.DpiStages.Length; i++) labels[i] = item.DpiStages[i].ToString();
                ControlCenterSegments dpiCtrl = null;
                dpiCtrl = (ControlCenterSegments)CreateSegmentedChoices(labels, item.ActiveDpiIndex, delegate(int idx) {
                    if (!item.HasWritableDpi) {
                        if (dpiCtrl != null) dpiCtrl.SetSelectedIndex(item.ActiveDpiIndex);
                        ShowNotice("此设备当前为只读 DPI 或状态待确认");
                        return;
                    }
                    if (item.IsNativeMouse) owner.SelectDpiStage(idx, item.DpiTargetToken);
                    else owner.SelectWirelessDpi(item.Key, item.DpiTargetToken, item.DpiStages[idx]);
                    ShowNotice("已请求切换 DPI 至 " + item.DpiStages[idx]);
                });
                Control dpiRightCtrl = dpiCtrl;
                string livePrefix = item.CurrentDpi.HasValue ? ("当前 " + item.CurrentDpi.Value + " DPI · ") : "";
                string customSuffix = item.HasCustomDpiStages ? ("（已自定义 " + item.DpiStages.Length + " 档）") : "";
                string dpiHint = livePrefix + (item.CanEditDpiValue
                    ? "点击切档，支持自定义 1–6 个快捷档位或「改值」(" + item.DpiMin + "–" + item.DpiMax + ")" + customSuffix
                    : (item.HasWritableDpi ? "点击切换档位；可自定义展示档位数量" + customSuffix : "当前仅支持读取 DPI" + customSuffix));
                if (!item.IsNativeMouse) {
                    var wrap = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty };
                    wrap.Controls.Add(dpiCtrl);
                    var customBtn = CreateActionButton("自定义档位", delegate {
                        using (var dlg = new CustomDpiStagesDialog(item.Name, item.DpiStages, item.HardwareDpiStages ?? item.DpiStages, item.CanEditDpiValue, item.DpiMin, item.DpiMax, item.DpiStep)) {
                            if (dlg.ShowDialog(this) != DialogResult.OK) return;
                            int[] nextStages = dlg.ResetRequested ? null : dlg.ResultStages;
                            if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceCustomDpiStages(item.Key, nextStages); })) {
                                ShowNotice(nextStages == null ? "已恢复设备默认 DPI 档位" : ("已保存 " + nextStages.Length + " 个自定义 DPI 档位"));
                            }
                        }
                    });
                    customBtn.Name = "CustomizeDpiStagesButton";
                    customBtn.Margin = Sp(6, 0, 0, 0);
                    wrap.Controls.Add(customBtn);
                    if (item.CanEditDpiValue) {
                        var editBtn = CreateActionButton("改值", delegate {
                            CloseInlineDpiPopup();
                            var anchor = dpiCtrl.RectangleToScreen(dpiCtrl.ClientRectangle);
                            int curVal = item.CurrentDpi
                                ?? ((item.DpiStages != null && item.DpiStages.Length > 0)
                                    ? item.DpiStages[Math.Max(0, Math.Min(item.DpiStages.Length - 1, item.ActiveDpiIndex))]
                                    : item.DpiMin);
                            int hwIdx = item.HardwareDpiStages != null ? Array.IndexOf(item.HardwareDpiStages, curVal) : -1;
                            int? stageIdx = hwIdx >= 0 ? (int?)hwIdx : null;
                            var pop = new InlineDpiEditPopup(anchor, curVal, item.DpiMin, item.DpiMax, item.DpiStep, dark, uiScale, delegate(int val, bool snapped) {
                                owner.EditWirelessDpiValue(item.Key, item.DpiTargetToken, val, stageIdx);
                                ShowNotice(snapped ? ("已对齐并请求设置 DPI 至 " + val) : ("已请求设置 DPI 至 " + val));
                            }, null);
                            activeInlineDpiPopup = pop;
                            pop.FormClosed += delegate { if (ReferenceEquals(activeInlineDpiPopup, pop)) activeInlineDpiPopup = null; };
                            pop.Show(this);
                        });
                        editBtn.Name = "EditCustomDpiButton";
                        editBtn.Margin = Sp(6, 0, 0, 0);
                        wrap.Controls.Add(editBtn);
                    }
                    var syncDpiBtn = CreateActionButton("同步", delegate {
                        owner.RefreshWireless(item.Key);
                        ShowNotice("正在同步当前鼠标 DPI…");
                    });
                    syncDpiBtn.Name = "SyncMouseDpiButton";
                    syncDpiBtn.Margin = Sp(6, 0, 0, 0);
                    wrap.Controls.Add(syncDpiBtn);
                    dpiRightCtrl = wrap;
                }
                rows.Add(CreateSettingRow("DPI 档位", dpiHint, dpiRightCtrl, true, false, 96));
            }

            if (item.CanHide) {
                var showToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = !item.Hidden };
                showToggle.Toggled += delegate {
                    UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetDeviceHidden(p, item.Key, !showToggle.Checked); });
                };
                string hideDesc = item.IsAudioOnly
                    ? "关闭后不在托盘弹出面板显示此有线/音源卡片，仍可在音源设置中控制"
                    : "关闭后不在托盘弹出面板展示，后台仍继续读取电量";
                rows.Add(CreateSettingRow("在主面板显示", hideDesc, showToggle, true));
            }
            if (item.Unadapted != null && !String.IsNullOrEmpty(item.NoBatteryHideKey)) {
                var noBatShowToggle = new ControlCenterToggle(palette, dark, uiScale) {
                    Name = "NoBatteryVisibilityToggle",
                    Checked = !item.HiddenFromNoBatteryList
                };
                noBatShowToggle.Toggled += delegate {
                    bool nextHidden = !noBatShowToggle.Checked;
                    if (nextHidden && selectedDeviceKey == item.Key && !showHiddenNoBatteryDevices) selectedDeviceKey = null;
                    UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetNoBatteryDeviceHidden(p, item.NoBatteryHideKey, nextHidden); });
                    ShowNotice(nextHidden ? ("已隐藏「" + item.Name + "」，可随时在未读电量设备区恢复") : ("已恢复显示「" + item.Name + "」"));
                };
                rows.Add(CreateSettingRow("在未读电量列表中显示", "关闭后不在控制中心列表展示此设备（如音响、拓展坞），不影响诊断导出", noBatShowToggle, true));
            }

            if (item.Unadapted == null) {
                var layoutCards = WirelessLayout.Build(owner, 0, 100000, true).All;
                var currentOrder = new List<string>();
                foreach (var c in layoutCards) {
                    if (c != null && c.Id != "empty") currentOrder.Add(c.Id);
                }
                int orderIdx = currentOrder.IndexOf(item.Key);
                if (orderIdx >= 0 && currentOrder.Count > 1) {
                    var orderBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                    var topBtn = CreateActionButton("置顶", delegate {
                        UpdatePreference(delegate(AudioBindings p) { DeviceSettings.MoveDevice(p, item.Key, 0, currentOrder); });
                        ShowNotice("已将「" + item.Name + "」置顶");
                    });
                    topBtn.Name = "DeviceMoveTopButton";
                    topBtn.Enabled = orderIdx > 0;
                    topBtn.Margin = Sp(0, 0, 6, 0);

                    var upBtn = CreateActionButton("上移", delegate {
                        UpdatePreference(delegate(AudioBindings p) { DeviceSettings.MoveDevice(p, item.Key, orderIdx - 1, currentOrder); });
                        ShowNotice("已将「" + item.Name + "」上移一位");
                    });
                    upBtn.Name = "DeviceMoveUpButton";
                    upBtn.Enabled = orderIdx > 0;
                    upBtn.Margin = Sp(0, 0, 6, 0);

                    var downBtn = CreateActionButton("下移", delegate {
                        UpdatePreference(delegate(AudioBindings p) { DeviceSettings.MoveDevice(p, item.Key, orderIdx + 1, currentOrder); });
                        ShowNotice("已将「" + item.Name + "」下移一位");
                    });
                    downBtn.Name = "DeviceMoveDownButton";
                    downBtn.Enabled = orderIdx < currentOrder.Count - 1;
                    downBtn.Margin = Padding.Empty;

                    orderBtns.Controls.Add(topBtn);
                    orderBtns.Controls.Add(upBtn);
                    orderBtns.Controls.Add(downBtn);
                    orderBtns.PerformLayout();
                    var ordPrefSize = orderBtns.GetPreferredSize(Size.Empty);
                    orderBtns.Size = new Size(Math.Max(S(140), ordPrefSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), ordPrefSize.Height));
                    var orderRow = CreateSettingRow("主面板排序", "当前第 " + (orderIdx + 1) + " / " + currentOrder.Count + " 位，决定托盘弹出面板中的显示顺序", orderBtns, true);
                    orderRow.Name = "DeviceOrderRow";
                    rows.Add(orderRow);
                }
            }

            if (item.CanPinTray) {
                var pinToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = item.PinnedTray };
                pinToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TrayDeviceId = pinToggle.Checked ? item.Key : null; });
                };
                rows.Add(CreateSettingRow("固定为托盘图标", "主托盘图标始终显示这台设备的电量", pinToggle, true));
            }

            if (item.Capability == DeviceBatteryCapability.Supported) {
                int overrideVal = 0;
                string normKey = AudioBindings.NormalizeDevicePreferenceKey(item.Key);
                bool hasOverride = normKey != null && pref.DeviceThresholds != null && pref.DeviceThresholds.TryGetValue(normKey, out overrideVal);
                int thSel = !hasOverride ? 0 : (overrideVal == 10 ? 1 : overrideVal == 15 ? 2 : overrideVal == 20 ? 3 : overrideVal == 30 ? 4 : 5);
                var devThSeg = CreateSegmentedChoices(new[] { "跟随全局", "10%", "15%", "20%", "30%", "40%" }, thSel, delegate(int idx) {
                    UpdatePreference(delegate(AudioBindings p) {
                        p.SetDeviceWarningThreshold(item.Key, idx == 0 ? (int?)null : (idx == 1 ? 10 : idx == 2 ? 15 : idx == 3 ? 20 : idx == 4 ? 30 : 40));
                    });
                });
                devThSeg.Name = "DeviceThresholdSegments";
                string threshDesc = hasOverride ? "已单独覆盖阈值" : "跟随全局（" + pref.WarningThreshold + "%）";
                if (item.Battery != null && item.Battery.SystemProvided) {
                    threshDesc += " · Windows 系统缓存电量暂不触发低电弹窗以防误报";
                }
                rows.Add(CreateSettingRow("低电量提醒阈值", threshDesc, devThSeg, true, false, 110));

                string muteLbl = owner.DeviceMuteLabel(item.Key);
                Control muteCtrl;
                if (!String.IsNullOrEmpty(muteLbl)) {
                    var unmuteBtn = CreateActionButton("取消静音", delegate {
                        owner.UnmuteDeviceNotifications(item.Key);
                        if (DeviceSettings.Current.IsDeviceNotificationMuted(item.Key)) {
                            UpdatePreference(delegate(AudioBindings p) { p.SetDeviceNotificationMuted(item.Key, false); });
                        } else {
                            RebuildCurrentPage();
                        }
                        ShowNotice("已恢复「" + item.Name + "」的电量提醒");
                    });
                    unmuteBtn.Name = "DeviceMuteButton";
                    muteCtrl = unmuteBtn;
                } else {
                    var muteBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                    var mute1hBtn = CreateActionButton("静音 1 小时", delegate {
                        owner.MuteDeviceNotifications(item.Key, TimeSpan.FromHours(1));
                        ShowNotice("已静音「" + item.Name + "」提醒 1 小时");
                        RebuildCurrentPage();
                    });
                    mute1hBtn.Name = "DeviceMuteButton";
                    mute1hBtn.Margin = Sp(0, 0, 6, 0);
                    var mutePermBtn = CreateActionButton("永久静音", delegate {
                        UpdatePreference(delegate(AudioBindings p) { p.SetDeviceNotificationMuted(item.Key, true); });
                        ShowNotice("已永久静音「" + item.Name + "」的电量提醒");
                    });
                    mutePermBtn.Name = "DevicePermanentMuteButton";
                    mutePermBtn.Margin = Padding.Empty;
                    muteBtns.Controls.Add(mute1hBtn);
                    muteBtns.Controls.Add(mutePermBtn);
                    muteCtrl = muteBtns;
                }
                rows.Add(CreateSettingRow("单设备静音提醒", !String.IsNullOrEmpty(muteLbl) ? muteLbl : "可临时静音 1 小时或永久屏蔽该设备的电量通知", muteCtrl, true));
            }

            var verBadge = new ControlCenterBadge(item.VerificationText, palette, dark, subFont, item.VerificationText.Contains("A 级") ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted, false, true, uiScale);
            rows.Add(CreateSettingRow("适配验证", "设备电量协议的实机校验等级", verBadge, true));

            if (item.Capability == DeviceBatteryCapability.Supported && item.Card != null && item.Card.Device != null && item.VerificationText != null && item.VerificationText.Contains("C 级")) {
                var fbBtn = CreateActionButton("一键带资料反馈", delegate {
                    owner.OpenFeedbackFromHost(this, true, copyText, openLink);
                });
                fbBtn.Name = "CGradePositiveFeedbackButton";
                rows.Add(CreateSettingRow("实机校验反馈", "实机电量准不准、充电亮不亮？一键附带脱敏适配资料反馈，助力完善适配", fbBtn, true));
            }

            if (item.CanStopFamily) {
                var stopBtn = CreateActionButton("停止读取…", delegate {
                    var confirm = MessageBox.Show(this, "停止读取后将不再向「" + item.Name + "」发送查询。\n之后可随时在「设置 → 已停止读取的设备」中恢复。", "停止读取此设备", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                    if (confirm != DialogResult.OK) return;
                    owner.StopFamilyDevice(item.Key, item.Name, delegate(bool ok, string msg) {
                        if (!IsDisposed) { ShowNotice(msg); RebuildCurrentPage(); }
                    });
                }, true);
                rows.Add(CreateSettingRow("停止读取此设备", "不再向它发送查询，可在「设置」里随时恢复", stopBtn, true));
            }

            for (int i = rows.Count - 1; i >= 0; i--) card.Controls.Add(rows[i]);
            card.Controls.Add(hero);
            return card;
        }

        Control CreateTwsBudsSection(WirelessBudsInfo buds) {
            var panel = new TableLayoutPanel {
                Name = "TwsBudsTriplePanel",
                Dock = DockStyle.Top,
                ColumnCount = 3,
                RowCount = 1,
                Height = S(78),
                BackColor = palette.Card,
                Padding = Sp(0, 8, 0, 8),
                Margin = Padding.Empty
            };
            for (int c = 0; c < 3; c++) panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            Func<string, int?, bool, bool, Control> makeTile = delegate(string label, int? pct, bool chg, bool inCase) {
                var tile = new Panel { Dock = DockStyle.Fill, BackColor = palette.RaisedSurface, Margin = Sp(4, 0, 4, 0) };
                tile.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(palette.Card);
                    float sc = uiScale;
                    var st = g.Save();
                    g.ScaleTransform(sc, sc);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        float lw = tile.Width / sc, lh = tile.Height / sc;
                        var rect = new RectangleF(0.5f, 0.5f, Math.Max(10f, lw - 1f), Math.Max(10f, lh - 1f));
                        CompactRenderer.Fill(g, rect, palette.RaisedSurface, 8f);
                        bool dimmed = !pct.HasValue || inCase;
                        Color fgCol = dimmed ? secondary : palette.Foreground;
                        Color accentCol = !pct.HasValue ? palette.Muted : (chg ? ThemePalette.LevelColor(100, dark) : (inCase ? secondary : ThemePalette.LevelColor(pct, dark)));
                        string stateTag = chg ? " ⚡充电" : (inCase ? " · 入盒" : (!pct.HasValue ? " · 离线" : ""));
                        CompactRenderer.DrawLabel(g, label + stateTag, new RectangleF(8f, 6f, lw - 16f, 16f), 11f, false, dimmed ? secondary : palette.Muted, StringAlignment.Near);
                        CompactRenderer.DrawLabel(g, pct.HasValue ? (pct.Value + "%") : "--", new RectangleF(8f, 22f, lw - 16f, 24f), 17f, true, fgCol, StringAlignment.Near);
                        var bar = new RectangleF(8f, lh - 10f, Math.Max(12f, lw - 16f), 3.5f);
                        CompactRenderer.Fill(g, bar, palette.Track, 1.75f);
                        if (pct.HasValue && pct.Value > 0) {
                            float fw = bar.Width * Math.Max(0, Math.Min(100, pct.Value)) / 100f;
                            if (fw > 1f) CompactRenderer.Fill(g, new RectangleF(bar.X, bar.Y, fw, bar.Height), accentCol, 1.75f);
                        }
                    } finally { g.Restore(st); }
                };
                return tile;
            };
            panel.Controls.Add(makeTile("左耳 L", buds.Left, buds.LeftCharging, buds.LeftInCase), 0, 0);
            panel.Controls.Add(makeTile("右耳 R", buds.Right, buds.RightCharging, buds.RightInCase), 1, 0);
            panel.Controls.Add(makeTile("充电盒", buds.Case, buds.CaseCharging, false), 2, 0);
            return panel;
        }

        Control CreateBatteryHistorySection(ControlCenterDeviceItem item, BatteryRuntimeSummary estimate, int warningThreshold) {
            float secScale = uiScale;
            var section = new Panel {
                Name = "DeviceBatteryHistorySection",
                Dock = DockStyle.Top,
                Height = S(200),
                BackColor = palette.Card,
                Padding = Sp(10, 12, 10, 8)
            };
            section.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.Card);
                var st = g.Save();
                g.ScaleTransform(secScale, secScale);
                try {
                    float lw = section.Width / secScale;
                    using (var pen = new Pen(VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 62 : 78, palette.Border), 1)) {
                        g.DrawLine(pen, 10, 0, Math.Max(10, lw - 10), 0);
                    }
                } finally { g.Restore(st); }
            };

            DateTime nowUtc = owner.ClockNow;
            int windowHours = historyShowWeek ? 168 : 24;
            long windowMs = (long)windowHours * 3600L * 1000L;
            var pts = owner.GetDeviceHistory(item.Key, windowHours);
            bool isCharging = item.Battery != null && item.Battery.Fresh && item.Battery.Charging;
            int? curPct = item.Battery != null && item.Battery.Fresh ? item.Battery.Percent : (int?)null;
            Color lineCol = isCharging
                ? ThemePalette.LevelColor(100, dark)
                : (curPct.HasValue ? ThemePalette.LevelColor(curPct, dark) : palette.Accent);
            var chart = new ControlCenterHistoryChart(palette, dark, uiScale, pts, windowMs, nowUtc, lineCol, warningThreshold) { Dock = DockStyle.Top };

            var head = new Panel { Dock = DockStyle.Top, Height = S(32), BackColor = palette.Card };
            var titleLbl = new Label { Text = "电量趋势与续航", Font = boldFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = true, Location = new Point(0, S(5)) };
            var rangeSeg = CreateSegmentedChoices(new[] { "24 小时", "7 天" }, historyShowWeek ? 1 : 0, delegate(int idx) {
                historyShowWeek = idx == 1;
                int nextHours = historyShowWeek ? 168 : 24;
                DateTime refreshNow = owner.ClockNow;
                var nextPts = owner.GetDeviceHistory(item.Key, nextHours);
                chart.SetData(nextPts, nextHours, refreshNow, curPct, isCharging, warningThreshold);
            });
            rangeSeg.Name = "HistoryRangeSegments";
            rangeSeg.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            head.Controls.Add(titleLbl);
            head.Controls.Add(rangeSeg);
            Action placeHead = delegate {
                if (head.ClientSize.Width > 0) rangeSeg.Location = new Point(Math.Max(S(120), head.ClientSize.Width - rangeSeg.Width), S(1));
            };
            head.Resize += delegate { placeHead(); };
            placeHead();

            bool dailyEffective = estimate.EffectiveMode == BatteryEstimate.ModeDaily;
            string remPrefix = dailyEffective ? "日常续航：" : "连续续航：";
            string ratePrefix = dailyEffective ? "日均耗电：" : "耗电：";
            string remVal = isCharging ? "充电中" : BatteryEstimate.FormatSummaryRemaining(estimate);
            string rateVal = BatteryEstimate.FormatSummaryDrainRate(estimate);
            string chgVal = estimate.LastChargedUtc.HasValue ? BatteryEstimate.FormatTimeAgo(estimate.LastChargedUtc.Value, nowUtc) : "暂无";
            var statsLbl = new Label {
                Name = "DeviceBatteryHistoryStats",
                Dock = DockStyle.Top,
                Height = S(22),
                Text = remPrefix + remVal + "  ·  " + ratePrefix + rateVal + "  ·  上次充电：" + chgVal,
                Font = subFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };

            section.Controls.Add(statsLbl);
            section.Controls.Add(chart);
            section.Controls.Add(head);
            return section;
        }

        // ==================== PAGE 2: APPEARANCE ====================
        Control BuildAppearancePage() {
            var root = CreatePageRoot(
                Localization.T("appearance.title", "外观"),
                Localization.T("appearance.subtitle", "自定义配色主题、深浅模式、面板布局与字体大小，右侧实时预览"));
            var pref = DeviceSettings.Current;
            string currentStyle = ThemePalette.Normalize(pref.ThemeStyle);

            var grid = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1, AutoSize = true, BackColor = palette.WindowBackground };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(294)));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var leftCard = CreateCard(new Padding(14, 14, 14, 10));
            leftCard.Dock = DockStyle.Top;
            leftCard.Margin = Sp(0, 0, 14, 0);

            var swatchSection = new Panel { Dock = DockStyle.Top, Height = S(112), BackColor = palette.Card, Padding = Sp(10, 4, 10, 6) };
            var swatchTitle = new Label { Text = Localization.T("appearance.palette", "主题配色"), Font = bodyFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = true, Dock = DockStyle.Top, Padding = Sp(0, 0, 0, 8) };
            var swatchGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, BackColor = palette.Card, Margin = Padding.Empty };
            for (int c = 0; c < 5; c++) swatchGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20f));
            swatchGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            string[] displayOrder = { "graphite", "ocean", "native", "amber", "mist" };
            for (int i = 0; i < displayOrder.Length; i++) {
                string k = displayOrder[i];
                var card = new ControlCenterSwatchCard(k, ThemePalette.Name(k), k == "graphite", palette, dark, uiScale);
                card.Dock = DockStyle.Fill;
                card.UpdateState(palette, dark, currentStyle == k);
                card.Margin = Sp(0, 0, i < 4 ? 6 : 0, 0);
                card.Chosen += delegate {
                    UpdatePreference(delegate(AudioBindings p) { p.ThemeStyle = k; }, false, true);
                };
                swatchGrid.Controls.Add(card, i, 0);
            }
            swatchSection.Controls.Add(swatchGrid);
            swatchSection.Controls.Add(swatchTitle);

            int themeIdx = pref.Theme == "light" ? 1 : pref.Theme == "dark" ? 2 : 0;
            var themeRow = CreateSettingRow(
                Localization.T("appearance.theme.title", "明暗模式"),
                Localization.T("appearance.theme.desc", "跟随系统深浅色或手动锁定"),
                CreateSegmentedChoices(new[] {
                    Localization.T("appearance.theme.auto", "跟随系统"),
                    Localization.T("appearance.theme.light", "浅色"),
                    Localization.T("appearance.theme.dark", "深色")
                }, themeIdx, delegate(int idx) {
                    UpdatePreference(delegate(AudioBindings p) { p.Theme = idx == 1 ? "light" : idx == 2 ? "dark" : "auto"; }, false, true);
                }), true);

            var preview = new ControlCenterLivePreview(owner, palette, dark, uiScale) { Dock = DockStyle.Top, Height = S(360) };

            int layoutIdx = Array.IndexOf(PanelLayouts.Keys, PanelLayouts.Normalize(pref.PanelLayout));
            if (layoutIdx < 0) layoutIdx = 0;
            var layoutRow = CreateSettingRow(
                Localization.T("appearance.layout.title", "主面板布局"),
                Localization.T("appearance.layout.desc", "环形、电量条或网格三种样式"),
                CreateSegmentedChoices(PanelLayouts.Names, layoutIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.PanelLayout = PanelLayouts.Keys[idx]; }, delegate { preview.Invalidate(); });
                }), true);

            int fontIdx = pref.FontSize == "large" ? 1 : 0;
            var fontRow = CreateSettingRow(
                Localization.T("appearance.font.title", "字体大小"),
                Localization.T("appearance.font.desc", "同步缩放托盘弹出面板与控制中心文字"),
                CreateSegmentedChoices(new[] {
                    Localization.T("appearance.font.normal", "标准"),
                    Localization.T("appearance.font.large", "偏大")
                }, fontIdx, delegate(int idx) {
                    UpdatePreference(delegate(AudioBindings p) { p.FontSize = idx == 1 ? "large" : "normal"; }, false, true);
                }), true);

            var motionToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.ReducedMotion };
            motionToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.ReducedMotion = motionToggle.Checked; });
            };
            var motionRow = CreateSettingRow(
                Localization.T("appearance.reduced_motion.title", "减弱动画效果"),
                Localization.T("appearance.reduced_motion.desc", "减少面板展开、切换与进度条过渡动画"),
                motionToggle, true);

            leftCard.Controls.Add(motionRow);
            leftCard.Controls.Add(fontRow);
            leftCard.Controls.Add(layoutRow);
            leftCard.Controls.Add(themeRow);
            leftCard.Controls.Add(swatchSection);

            var rightWrap = new Panel { Dock = DockStyle.Top, AutoSize = true, BackColor = palette.WindowBackground };
            var previewLbl = new Label { Text = Localization.T("appearance.preview", "实时预览（当前主面板）"), Font = subFont, ForeColor = secondary, BackColor = palette.WindowBackground, AutoSize = true, Dock = DockStyle.Top, Padding = Sp(4, 0, 0, 8) };
            rightWrap.Controls.Add(preview);
            rightWrap.Controls.Add(previewLbl);

            grid.Controls.Add(leftCard, 0, 0);
            grid.Controls.Add(rightWrap, 1, 0);
            root.Controls.Add(grid);
            root.Controls.SetChildIndex(grid, 0);
            return root;
        }

        // ==================== PAGE 3: PLACEMENT ====================
        Control BuildPlacementPage() {
            var pluginsJumpBtn = CreateActionButton(Localization.T("placement.plugins_btn", "常驻桌面插件"), delegate {
                SelectPage(ControlCenterPage.DesktopPlugins);
            });
            pluginsJumpBtn.Name = "PlacementOpenDesktopPluginsButton";
            var root = CreatePageRoot(
                Localization.T("placement.title", "显示位置"),
                Localization.T("placement.subtitle", "选择在系统托盘、桌面悬浮胶囊或任务栏旁查看外设电量"),
                pluginsJumpBtn);
            var pref = DeviceSettings.Current;

            var cardsGrid = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, RowCount = 1, Height = S(128), BackColor = palette.WindowBackground, Margin = Sp(0, 0, 0, 14) };
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));

            bool trayHidden = pref.HideTrayIcon;
            bool trayFallbackVisible = trayHidden && TrayVisibilityPolicy.ShouldShowTrayIcon(pref, owner.TaskbarOverlayStatusCode);
            string trayTag = !trayHidden ? Localization.T("placement.tag.enabled", "已启用") : (trayFallbackVisible ? Localization.T("placement.tag.temp_restored", "临时恢复") : Localization.T("placement.tag.hidden", "已隐藏"));
            var trayTone = !trayHidden ? ControlCenterBadgeTone.Positive : (trayFallbackVisible ? ControlCenterBadgeTone.Accent : ControlCenterBadgeTone.Muted);
            cardsGrid.Controls.Add(CreatePlacementOptionCard(0, Localization.T("placement.card.tray.title", "托盘图标"), Localization.T("placement.card.tray.desc", "通知区显示电量，点击打开主面板"), trayTag, trayTone), 0, 0);
            bool dwOn = pref.DesktopWidget != null && pref.DesktopWidget.Enabled;
            cardsGrid.Controls.Add(CreatePlacementOptionCard(1, Localization.T("placement.card.widget.title", "桌面小组件"), Localization.T("placement.card.widget.desc", "悬浮电量胶囊，支持贴边与防打扰"), dwOn ? Localization.T("placement.tag.enabled", "已启用") : Localization.T("placement.tag.disabled", "未启用"), dwOn ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted), 1, 0);
            bool tbOn = pref.TaskbarOverlay != null && pref.TaskbarOverlay.Enabled;
            cardsGrid.Controls.Add(CreatePlacementOptionCard(2, Localization.T("placement.card.taskbar.title", "任务栏电量"), Localization.T("placement.card.taskbar.desc", "任务栏旁直接显示（顶/底/侧边）"), tbOn ? Localization.T("placement.tag.exp_enabled", "已启用 · 实验") : Localization.T("placement.tag.exp_disabled", "未启用 · 实验"), tbOn ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Accent), 2, 0);

            var detailCard = CreateCard(new Padding(16, 14, 16, 16));
            detailCard.Dock = DockStyle.Top;

            if (selectedPlacementPreset < 0) selectedPlacementPreset = dark ? 0 : 1;

            var preview = new ControlCenterPlacementPreview(palette, dark, uiScale) { Name = "PlacementLivePreview", Dock = DockStyle.Top, Height = S(152), Margin = Sp(8, 2, 8, 6) };
            preview.SetBackdropPreset(selectedPlacementPreset);
            preview.UpdateLiveState(palette, dark, selectedPlacementCard, pref);

            Action refreshPreview = delegate {
                if (!preview.IsDisposed) preview.UpdateLiveState(palette, dark, selectedPlacementCard, DeviceSettings.Current);
            };

            var previewBar = new Panel { Name = "PlacementPreviewToolbar", Dock = DockStyle.Top, Height = S(36), BackColor = palette.Card, Padding = Sp(2, 4, 2, 4) };
            var bgSeg = CreateSegmentedChoices(ControlCenterPlacementPreview.BackdropPresetLabels, selectedPlacementPreset, delegate(int idx) {
                selectedPlacementPreset = idx;
                preview.SetBackdropPreset(idx);
            });
            bgSeg.Name = "PlacementPreviewBackdropSegments";
            bgSeg.Location = new Point(S(2), S(3));
            previewBar.Controls.Add(bgSeg);

            Control playAnimBtn = null;
            if (selectedPlacementCard == 1 || selectedPlacementCard == 2) {
                var btn = CreateActionButton(Localization.T("placement.preview_anim_btn", "▶ 试看动效"), delegate {
                    string cap = preview.TriggerNextPreviewAnimation();
                    if (!String.IsNullOrEmpty(cap)) ShowNotice(cap);
                });
                btn.Name = "PlacementPreviewPlayAnimButton";
                btn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                previewBar.Controls.Add(btn);
                playAnimBtn = btn;
            }
            Action layoutPreviewBar = delegate {
                int cw = previewBar.ClientSize.Width;
                if (cw <= 0) return;
                bgSeg.Location = new Point(S(2), Math.Max(0, (previewBar.Height - bgSeg.Height) / 2));
                if (playAnimBtn != null) {
                    int rx = Math.Max(bgSeg.Right + S(8), cw - playAnimBtn.Width - S(2));
                    playAnimBtn.Location = new Point(rx, Math.Max(0, (previewBar.Height - playAnimBtn.Height) / 2));
                }
            };
            previewBar.Resize += delegate { layoutPreviewBar(); };
            layoutPreviewBar();

            string[] surfaceKeys = { "auto_blend", "transparent", "card" };
            string[] surfaceLabels = {
                Localization.T("placement.surface.auto_blend", "自动融合"),
                Localization.T("placement.surface.transparent", "全透明"),
                Localization.T("placement.surface.card", "纯平卡片")
            };
            string[] semanticKeys = { "neutral", "tricolor", "mono" };
            string[] semanticLabels = {
                Localization.T("placement.semantic.neutral", "中性静谧"),
                Localization.T("placement.semantic.tricolor", "经典三色"),
                Localization.T("placement.semantic.mono", "极简单色")
            };
            string[] tbStyleKeys = { "native", "matrix", "ring" };
            string[] tbStyleLabels = {
                Localization.T("placement.tb_style.native", "极简细条"),
                Localization.T("placement.tb_style.matrix", "精密刻度"),
                Localization.T("placement.tb_style.ring", "极简微环")
            };

            var rows = new List<Control>();
            if (selectedPlacementCard == 0) {
                var showTrayToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = !pref.HideTrayIcon };
                showTrayToggle.Toggled += delegate {
                    if (!showTrayToggle.Checked && !TrayVisibilityPolicy.HasAlternativeSurface(DeviceSettings.Current)) {
                        showTrayToggle.Checked = true;
                        showTrayToggle.Invalidate();
                        ShowNotice("请先开启「任务栏电量」或「桌面小组件」，再隐藏托盘图标");
                        return;
                    }
                    UpdatePreference(delegate(AudioBindings p) { p.HideTrayIcon = !showTrayToggle.Checked; });
                };
                string trayToggleDesc = trayFallbackVisible
                    ? "任务栏电量当前处于降级隐藏状态，已临时恢复托盘图标以确保可随时打开控制中心"
                    : "开启任务栏电量或桌面小组件后可独立关闭，避免与任务栏电量重复显示";
                rows.Add(CreateSettingRow(Localization.T("placement.tray.show.title", "显示托盘图标"), trayToggleDesc, showTrayToggle, true));

                int iconStyleIdx = Math.Max(0, Array.IndexOf(TrayConfiguration.TrayIconStyleKeys, TrayConfiguration.NormalizeTrayIconStyle(pref.TrayIconStyle)));
                rows.Add(CreateSettingRow(Localization.T("placement.tray.style.title", "托盘图标样式"), "选择圆形数字、圆角白字、纯数字、设备+数字或设备图标（系统托盘固定为 16px，如需更大号显示可改用「任务栏电量」）", CreateSegmentedChoices(TrayConfiguration.TrayIconStyleNames, iconStyleIdx, delegate(int idx) {
                    string nextStyle = TrayConfiguration.TrayIconStyleKeys[idx];
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TrayIconStyle = nextStyle; }, delegate {
                        preview.UpdateLiveState(palette, dark, selectedPlacementCard, DeviceSettings.Current, nextStyle);
                    });
                }), true));
                string[] ruleKeys = { "active", "lowest", "auto", "mouse", "headset", "keyboard" };
                string[] ruleLabels = { "当前使用", "最低电量", "自动", "鼠标优先", "耳机优先", "键盘优先" };
                int ruleIdx = Array.IndexOf(ruleKeys, pref.TraySource);
                rows.Add(CreateSettingRow(Localization.T("placement.tray.rule.title", "主托盘显示规则"), String.IsNullOrEmpty(pref.TrayDeviceId) ? "当未固定单台设备时生效" : "当前已固定单台设备，点击任意规则可解除固定", CreateSegmentedChoices(ruleLabels, String.IsNullOrEmpty(pref.TrayDeviceId) ? ruleIdx : -1, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TraySource = ruleKeys[idx]; p.TrayDeviceId = null; }, refreshPreview);
                }), true));
                if (pref.TrayGroups != null && pref.TrayGroups.Count > 0) {
                    foreach (var grp in pref.TrayGroups) {
                        string groupId = grp.Id;
                        string normalizedGroupStyle = TrayConfiguration.NormalizeGroupTrayIconStyle(grp.IconStyle);
                        int grpStyleIdx = Math.Max(0, Array.IndexOf(TrayConfiguration.GroupTrayIconStyleKeys, normalizedGroupStyle ?? ""));
                        string grpSub = "此托盘分组的独立图标样式，设为「跟随全局」则与上方默认样式保持一致";
                        rows.Add(CreateSettingRow("分组样式 · " + grp.Name, grpSub, CreateSegmentedChoices(TrayConfiguration.GroupTrayIconStyleNames, grpStyleIdx, delegate(int idx) {
                            string nextGroupKey = TrayConfiguration.GroupTrayIconStyleKeys[idx];
                            UpdatePreferenceInPlace(delegate(AudioBindings p) {
                                var target = TrayConfiguration.Find(p, groupId);
                                if (target != null) target.IconStyle = TrayConfiguration.NormalizeGroupTrayIconStyle(nextGroupKey);
                            }, delegate {
                                string previewStyle = String.IsNullOrEmpty(nextGroupKey) ? DeviceSettings.Current.TrayIconStyle : nextGroupKey;
                                preview.UpdateLiveState(palette, dark, selectedPlacementCard, DeviceSettings.Current, previewStyle);
                            });
                        }), true));
                    }
                }
            } else if (selectedPlacementCard == 1) {
                var w = pref.DesktopWidget ?? new DesktopWidgetSettings();
                var enableToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = w.Enabled };
                enableToggle.Toggled += delegate {
                    bool wasHidden = DeviceSettings.Current.HideTrayIcon;
                    UpdatePreference(delegate(AudioBindings p) { p.DesktopWidget.Enabled = enableToggle.Checked; });
                    if (wasHidden && !DeviceSettings.Current.HideTrayIcon) ShowNotice("已自动恢复托盘图标，确保可随时打开控制中心");
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.enable.title", "启用桌面小组件"), "在桌面显示独立悬浮电量胶囊，左键按住可自由拖动，单击展开、右键可调样式与重置位置", enableToggle, true));

                int styleIdx = Array.IndexOf(DesktopWidgetGeometry.StyleKeys, DesktopWidgetGeometry.NormalizeStyle(w.Style));
                rows.Add(CreateSettingRow(Localization.T("placement.widget.style.title", "收起形态"), "平时停靠在桌面上的紧凑外观，上方实时预览", CreateSegmentedChoices(DesktopWidgetGeometry.StyleNames, styleIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.Style = DesktopWidgetGeometry.StyleKeys[idx]; }, refreshPreview);
                }), true));

                string dwSurface = BackdropColorSampler.NormalizeSurfaceMode(w.SurfaceMode);
                int dwSurfaceIdx = Math.Max(0, Array.IndexOf(surfaceKeys, dwSurface));
                var dwSurfaceSeg = CreateSegmentedChoices(surfaceLabels, dwSurfaceIdx, delegate(int idx) {
                    string nextSurface = surfaceKeys[idx];
                    UpdatePreference(delegate(AudioBindings p) {
                        p.DesktopWidget.SurfaceMode = nextSurface;
                        if (nextSurface != "transparent" && p.DesktopWidget.BackgroundOpacityPercent <= 0) {
                            p.DesktopWidget.BackgroundOpacityPercent = 100;
                        }
                    });
                });
                dwSurfaceSeg.Name = "WidgetSurfaceModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.surface.title", "外观融合模式"), "自动融合根据背后壁纸明暗自适应文字与轻柔底板，花纹壁纸下自动加保护幕", dwSurfaceSeg, true));

                if (dwSurface != "transparent") {
                    int bgOpIdx = DesktopWidgetGeometry.NearestBackgroundOpacityIndex(w.BackgroundOpacityPercent);
                    var bgOpRow = CreateSettingRow(Localization.T("placement.widget.opacity.title", "背景不透明度"), "调节底板透明度；全透明时隐藏卡片并自动加文字反差描边", CreateSegmentedChoices(DesktopWidgetGeometry.BackgroundOpacityNames, bgOpIdx, delegate(int idx) {
                        int nextPct = DesktopWidgetGeometry.BackgroundOpacitySteps[idx];
                        UpdatePreference(delegate(AudioBindings p) {
                            p.DesktopWidget.BackgroundOpacityPercent = nextPct;
                            if (nextPct <= 0) {
                                p.DesktopWidget.SurfaceMode = "transparent";
                            } else if (BackdropColorSampler.NormalizeSurfaceMode(p.DesktopWidget.SurfaceMode) == "transparent") {
                                p.DesktopWidget.SurfaceMode = "card";
                            }
                        });
                    }), true);
                    bgOpRow.Name = "WidgetBackgroundOpacityRow";
                    rows.Add(bgOpRow);
                }

                if (dwSurface == "transparent" || w.BackgroundOpacityPercent <= 50) {
                    int toneIdx = Math.Max(0, Array.IndexOf(DesktopWidgetGeometry.TextToneKeys, DesktopWidgetGeometry.NormalizeTextTone(w.TransparentTextTone)));
                    var toneRow = CreateSettingRow(Localization.T("placement.widget.text_tone.title", "透明文字反差"), "低底板透明度下默认自动探测壁纸明暗，也可手动指定浅色或深色文字", CreateSegmentedChoices(DesktopWidgetGeometry.TextToneNames, toneIdx, delegate(int idx) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.TransparentTextTone = DesktopWidgetGeometry.TextToneKeys[idx]; }, refreshPreview);
                    }), true);
                    toneRow.Name = "WidgetTextToneRow";
                    rows.Add(toneRow);
                }

                var dwColorCtrl = CreateCustomColorControl(
                    w.CustomBackgroundColor,
                    w.CustomTextColor,
                    dark ? Color.FromArgb(27, 29, 34) : Color.FromArgb(255, 255, 255),
                    dark ? Color.FromArgb(248, 250, 252) : Color.FromArgb(20, 24, 32),
                    delegate(string hex) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) {
                            p.DesktopWidget.CustomBackgroundColor = hex;
                            if (!String.IsNullOrEmpty(hex) && p.DesktopWidget.BackgroundOpacityPercent <= 0) {
                                p.DesktopWidget.BackgroundOpacityPercent = 100;
                            }
                        }, refreshPreview);
                    },
                    delegate(string hex) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.CustomTextColor = hex; }, refreshPreview);
                    },
                    delegate {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) {
                            p.DesktopWidget.CustomBackgroundColor = null;
                            p.DesktopWidget.CustomTextColor = null;
                        }, refreshPreview);
                    },
                    "WidgetCustom",
                    dwSurface == "transparent");
                var dwColorRow = CreateSettingRow(Localization.T("placement.widget.colors.title", "自定义配色（背景 / 文字）"), "可选自定义底板与文字颜色（#RRGGBB）；全透明模式下仅文字色生效，系统高对比度下自动遵循系统配色", dwColorCtrl, true);
                dwColorRow.Name = "WidgetCustomColorsRow";
                rows.Add(dwColorRow);

                int dwSemIdx = Math.Max(0, Array.IndexOf(semanticKeys, MicroAnimationEngine.NormalizeSemanticMode(pref.BatterySemanticColorMode)));
                var dwSemSeg = CreateSegmentedChoices(semanticLabels, dwSemIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.BatterySemanticColorMode = semanticKeys[idx]; }, refreshPreview);
                });
                dwSemSeg.Name = "WidgetSemanticColorSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.semantic.title", "电量语义色"), "中性静谧仅在充电与低电时着色；经典三色按绿/黄/红区分；极简单色全黑白灰", dwSemSeg, true));

                var dwMicroToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "WidgetMicroAnimToggle", Checked = pref.EnableMicroAnimations };
                dwMicroToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.EnableMicroAnimations = dwMicroToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.micro_anim.title", "趣味状态微动画"), "插入充电、外设连断与新设备首次适配时展示克制的纯平微动效（静置 0% CPU）", dwMicroToggle, true));

                var clickThroughToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = w.ClickThrough };
                clickThroughToggle.Toggled += delegate {
                    bool wasHidden = DeviceSettings.Current.HideTrayIcon;
                    UpdatePreference(delegate(AudioBindings p) { p.DesktopWidget.ClickThrough = clickThroughToggle.Checked; });
                    if (clickThroughToggle.Checked && wasHidden && !DeviceSettings.Current.HideTrayIcon) {
                        ShowNotice("已开启鼠标穿透并自动恢复托盘图标，确保可随时解锁");
                    } else if (clickThroughToggle.Checked) {
                        ShowNotice("已开启鼠标穿透 · 按住 Ctrl+Alt 悬停小组件可临时拖动或右键解锁");
                    }
                };
                var ctRow = CreateSettingRow(Localization.T("placement.widget.click_through.title", "锁定位置（鼠标穿透）"), "点击直接穿透不挡桌面操作；按住 Ctrl+Alt 悬停可临时拖动，或在托盘右键/此处关闭", clickThroughToggle, true);
                ctRow.Name = "WidgetClickThroughRow";
                rows.Add(ctRow);

                int edgeIdx = Array.IndexOf(DesktopWidgetGeometry.EdgeKeys, DesktopWidgetGeometry.NormalizeEdge(w.DockEdge));
                rows.Add(CreateSettingRow(Localization.T("placement.widget.dock_edge.title", "贴边停靠"), "拖近或推到屏幕四边会自动吸附并记住所在显示器", CreateSegmentedChoices(DesktopWidgetGeometry.EdgeNames, edgeIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.DockEdge = DesktopWidgetGeometry.EdgeKeys[idx]; }, refreshPreview);
                }), true));

                var autoHideToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = w.AutoHideOnEdge };
                autoHideToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.AutoHideOnEdge = autoHideToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.auto_hide.title", "贴边自动隐藏"), "缩为全壁纸高反差边缘样式，鼠标移近弹性滑出", autoHideToggle, true));

                int hiddenStyleIdx = Array.IndexOf(DesktopWidgetGeometry.HiddenStyleKeys, DesktopWidgetGeometry.NormalizeHiddenStyle(w.HiddenStyle));
                rows.Add(CreateSettingRow(Localization.T("placement.widget.hidden_style.title", "贴边隐藏样式"), "贴边缩起后的现代琉璃外观：琉璃丝带、凹角灵动耳翼或微光露珠", CreateSegmentedChoices(DesktopWidgetGeometry.HiddenStyleNames, hiddenStyleIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.HiddenStyle = DesktopWidgetGeometry.HiddenStyleKeys[idx]; }, refreshPreview);
                }), true));

                var topToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = w.TopMost };
                topToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.TopMost = topToggle.Checked; });
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.topmost.title", "总在最前"), "关闭后小组件像普通窗口一样可被其他应用遮挡", topToggle, true));

                string[] fsKeys = { "hide", "edge", "ignore" };
                string[] fsLabels = { "全屏隐藏", "缩为指示条", "不处理" };
                int fsIdx = Array.IndexOf(fsKeys, DesktopDisplayWatch.NormalizePolicy(w.FullscreenPolicy));
                rows.Add(CreateSettingRow(Localization.T("placement.widget.fullscreen.title", "全屏游戏 / 视频防打扰"), "不确定全屏信号时不会永久消失，仅缩为指示条", CreateSegmentedChoices(fsLabels, fsIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.FullscreenPolicy = fsKeys[idx]; });
                }), true));

                var maxToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = w.CompactOnMaximized };
                maxToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.CompactOnMaximized = maxToggle.Checked; });
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.maximized.title", "窗口最大化时缩为指示条"), "当前屏幕有窗口最大化时自动收窄，减少遮挡", maxToggle, true));

                int[] maxOpts = { 1, 2, 3, 4, 5, 6 };
                int maxIdx = Array.IndexOf(maxOpts, w.MaxDevices);
                if (maxIdx < 0) maxIdx = 2;
                var dwMaxSeg = CreateSegmentedChoices(new[] { "1", "2", "3", "4", "5", "6" }, maxIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.DesktopWidget.MaxDevices = maxOpts[idx]; }, refreshPreview);
                });
                dwMaxSeg.Name = "DesktopWidgetMaxDevicesSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.max_devices.title", "收起时最多显示设备数"), "默认 3 台，可按外设数量调整至 1–6 台", dwMaxSeg, true));
            } else {
                var tb = pref.TaskbarOverlay ?? new TaskbarOverlaySettings();
                var tbEnable = new ControlCenterToggle(palette, dark, uiScale) { Checked = tb.Enabled };
                tbEnable.Toggled += delegate {
                    bool wasHidden = DeviceSettings.Current.HideTrayIcon;
                    UpdatePreference(delegate(AudioBindings p) { p.TaskbarOverlay.Enabled = tbEnable.Checked; });
                    if (wasHidden && !DeviceSettings.Current.HideTrayIcon) ShowNotice("已自动恢复托盘图标，确保可随时打开控制中心");
                };
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.enable.title", "启用任务栏电量（实验）"), "采用独立无焦点贴合层，绝不注入 Explorer；不支持环境自动降级隐藏", tbEnable, true));

                string tbSurface = BackdropColorSampler.NormalizeSurfaceMode(tb.SurfaceMode);
                int tbSurfaceIdx = Math.Max(0, Array.IndexOf(surfaceKeys, tbSurface));
                var tbSurfaceSeg = CreateSegmentedChoices(surfaceLabels, tbSurfaceIdx, delegate(int idx) {
                    string nextSurface = surfaceKeys[idx];
                    UpdatePreference(delegate(AudioBindings p) {
                        p.TaskbarOverlay.SurfaceMode = nextSurface;
                        if (nextSurface != "transparent" && p.TaskbarOverlay.OpacityPercent <= 0) {
                            p.TaskbarOverlay.OpacityPercent = 100;
                        }
                    });
                });
                tbSurfaceSeg.Name = "TaskbarSurfaceModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.surface.title", "外观融合模式"), "自动融合实时贴合任务栏主题色与明暗，全透明隐藏底板，纯平卡片可自定义不透明度", tbSurfaceSeg, true));

                if (tbSurface == "card") {
                    int tbOpIdx = DesktopWidgetGeometry.NearestBackgroundOpacityIndex(tb.OpacityPercent);
                    var tbOpSeg = CreateSegmentedChoices(DesktopWidgetGeometry.BackgroundOpacityNames, tbOpIdx, delegate(int idx) {
                        int nextPct = DesktopWidgetGeometry.BackgroundOpacitySteps[idx];
                        if (nextPct <= 0) {
                            UpdatePreference(delegate(AudioBindings p) {
                                p.TaskbarOverlay.OpacityPercent = 0;
                                p.TaskbarOverlay.SurfaceMode = "transparent";
                            });
                        } else {
                            UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.OpacityPercent = nextPct; }, refreshPreview);
                        }
                    });
                    tbOpSeg.Name = "TaskbarOpacitySegments";
                    rows.Add(CreateSettingRow(Localization.T("placement.taskbar.card_opacity.title", "卡片不透明度"), "调节纯平卡片底板的不透明度，上方实时预览", tbOpSeg, true));
                }

                var tbColorCtrl = CreateCustomColorControl(
                    tb.CustomBackgroundColor,
                    tb.CustomTextColor,
                    dark ? Color.FromArgb(35, 37, 43) : Color.FromArgb(255, 255, 255),
                    dark ? Color.FromArgb(243, 244, 246) : Color.FromArgb(20, 23, 31),
                    delegate(string hex) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) {
                            p.TaskbarOverlay.CustomBackgroundColor = hex;
                            if (!String.IsNullOrEmpty(hex) && p.TaskbarOverlay.OpacityPercent <= 0) {
                                p.TaskbarOverlay.OpacityPercent = 100;
                            }
                        }, refreshPreview);
                    },
                    delegate(string hex) {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.CustomTextColor = hex; }, refreshPreview);
                    },
                    delegate {
                        UpdatePreferenceInPlace(delegate(AudioBindings p) {
                            p.TaskbarOverlay.CustomBackgroundColor = null;
                            p.TaskbarOverlay.CustomTextColor = null;
                        }, refreshPreview);
                    },
                    "TaskbarCustom",
                    tbSurface == "transparent");
                var tbColorRow = CreateSettingRow(Localization.T("placement.widget.colors.title", "自定义配色（背景 / 文字）"), "可选自定义底板与文字颜色（#RRGGBB）；全透明模式下仅文字色生效，系统高对比度下自动遵循系统配色", tbColorCtrl, true);
                tbColorRow.Name = "TaskbarCustomColorsRow";
                rows.Add(tbColorRow);

                int tbStyleIdx = Math.Max(0, Array.IndexOf(tbStyleKeys, MicroAnimationEngine.NormalizeStyle(pref.TaskbarOverlayStyle)));
                var tbStyleSeg = CreateSegmentedChoices(tbStyleLabels, tbStyleIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlayStyle = tbStyleKeys[idx]; }, refreshPreview);
                });
                tbStyleSeg.Name = "TaskbarStyleSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.geo_style.title", "几何风格"), "纯平无阴影高精度绘制：极简细条、精密刻度与极简微环", tbStyleSeg, true));

                int tbSemIdx = Math.Max(0, Array.IndexOf(semanticKeys, MicroAnimationEngine.NormalizeSemanticMode(pref.BatterySemanticColorMode)));
                var tbSemSeg = CreateSegmentedChoices(semanticLabels, tbSemIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.BatterySemanticColorMode = semanticKeys[idx]; }, refreshPreview);
                });
                tbSemSeg.Name = "TaskbarSemanticColorSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.widget.semantic.title", "电量语义色"), "中性静谧仅在充电与低电时着色；经典三色按绿/黄/红区分；极简单色全黑白灰", tbSemSeg, true));

                var tbMicroToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarMicroAnimToggle", Checked = pref.EnableMicroAnimations };
                tbMicroToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.EnableMicroAnimations = tbMicroToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.widget.micro_anim.title", "趣味状态微动画"), "插入充电、外设连断、首次适配与充满时呈现克制的临界阻尼微动效（静置 0% CPU）", tbMicroToggle, true));

                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.display_style.title", "显示样式"), "水平任务栏横向排布，左/右侧边任务栏自动切换纵向紧凑排布", CreateSegmentedChoices(new[] { "图标 + 数字", "仅数字" }, tb.ShowIcons ? 0 : 1, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.ShowIcons = idx == 0; }, refreshPreview);
                }), true));

                string[] tbLayoutKeys = { "standard", "stacked" };
                int tbLayoutIdx = String.Equals(TaskbarOverlaySettings.NormalizeLayoutMode(tb.LayoutMode), "stacked", StringComparison.Ordinal) ? 1 : 0;
                var tbLayoutSeg = CreateSegmentedChoices(new[] { "标准横排", "上下窄版（省宽）" }, tbLayoutIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.LayoutMode = tbLayoutKeys[idx]; }, refreshPreview);
                });
                tbLayoutSeg.Name = "TaskbarLayoutModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.layout_density.title", "排版密度"), "上下窄版将图标置于百分比上方，横向宽度约减半，适合应用图标较多的任务栏", tbLayoutSeg, true));

                var tbCrowdToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarCrowdFallbackToggle", Checked = tb.AutoCrowdFallback };
                tbCrowdToggle.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.AutoCrowdFallback = tbCrowdToggle.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.crowd_fallback.title", "拥挤自动分级退避"), "任务栏空间紧张时自动从常规 → 上下窄版 → 极简微环 → 隐藏并回落托盘图标，空出后自动恢复", tbCrowdToggle, true));

                string[] tbBudKeys = { "inline", "stacked", "lowest" };
                string curBudMode = TaskbarOverlaySettings.NormalizeEarbudsDisplayMode(tb.EarbudsDisplayMode);
                int tbBudIdx = Math.Max(0, Array.IndexOf(tbBudKeys, curBudMode));
                var tbBudSeg = CreateSegmentedChoices(new[] { "单行 L/R", "上下两行", "仅显较低值" }, tbBudIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.EarbudsDisplayMode = tbBudKeys[idx]; }, refreshPreview);
                });
                tbBudSeg.Name = "TaskbarEarbudsModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.earbuds_mode.title", "真无线双耳排版"), "AirPods / TWS 双耳在任务栏的显示方式；入盒或离线单耳自动置灰", tbBudSeg, true));

                string[] tbScaleKeys = { "standard", "large" };
                int tbScaleIdx = String.Equals(TaskbarOverlaySettings.NormalizeScaleMode(tb.ScaleMode), "large", StringComparison.Ordinal) ? 1 : 0;
                var tbScaleSeg = CreateSegmentedChoices(new[] { "标准", "大号" }, tbScaleIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.ScaleMode = tbScaleKeys[idx]; }, refreshPreview);
                });
                tbScaleSeg.Name = "TaskbarScaleModeSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.scale.title", "显示大小"), "选择标准尺寸或更大号的字体与图标（自动适配任务栏高度不裁切）", tbScaleSeg, true));

                int[] tbMaxOpts = { 1, 2, 3, 4, 5, 6 };
                int tbMaxIdx = Array.IndexOf(tbMaxOpts, tb.MaxDevices);
                if (tbMaxIdx < 0) tbMaxIdx = 2;
                var tbMaxSeg = CreateSegmentedChoices(new[] { "1", "2", "3", "4", "5", "6" }, tbMaxIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.MaxDevices = tbMaxOpts[idx]; }, refreshPreview);
                });
                tbMaxSeg.Name = "TaskbarOverlayMaxDevicesSegments";
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.max_devices.title", "最多显示设备数"), "默认 3 台，可按外设数量调整至 1–6 台；空间不足时自动缩减显示", tbMaxSeg, true));

                var tbHideOffline = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarOverlayHideOfflineToggle", Checked = tb.HideOfflineDevices };
                tbHideOffline.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.HideOfflineDevices = tbHideOffline.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.hide_offline.title", "设备休眠 / 离线时隐藏"), "开启后外设休眠或断开即自动隐藏；关闭后在任务栏常驻显示并标注「休眠」", tbHideOffline, true));

                var tbLowest = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarOverlayPrioritizeLowestToggle", Checked = tb.PrioritizeLowestBattery };
                tbLowest.Toggled += delegate {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.PrioritizeLowestBattery = tbLowest.Checked; }, refreshPreview);
                };
                rows.Add(CreateSettingRow("优先显示最低电量设备", "按电量从低到高排序，仅显示 1 个图标时自动盯紧最低电量设备", tbLowest, true));

                {
                    Screen[] screens = Screen.AllScreens ?? new Screen[0];
                    var monLabels = new List<string> { "主屏任务栏" };
                    var monValues = new List<string> { null };
                    int secNum = 1;
                    for (int si = 0; si < screens.Length && monLabels.Count < 4; si++) {
                        if (screens[si] == null || screens[si].Primary) continue;
                        monLabels.Add("副屏 " + secNum);
                        monValues.Add(screens[si].DeviceName);
                        secNum++;
                    }
                    int monSelected = 0;
                    if (!String.IsNullOrWhiteSpace(tb.MonitorDeviceName)) {
                        for (int mi = 1; mi < monValues.Count; mi++) {
                            if (String.Equals(monValues[mi], tb.MonitorDeviceName, StringComparison.OrdinalIgnoreCase)) {
                                monSelected = mi;
                                break;
                            }
                        }
                    }
                    string monDesc = monLabels.Count > 1
                        ? "支持固定显示在副屏任务栏，主屏全屏游戏时副屏电量仍保持可见（需系统开启多屏任务栏）"
                        : "当前为单屏环境；连接副屏后可选择固定显示在副屏任务栏";
                    var tbMonSeg = CreateSegmentedChoices(monLabels.ToArray(), monSelected, delegate(int idx) {
                        string chosen = idx >= 0 && idx < monValues.Count ? monValues[idx] : null;
                        UpdatePreference(delegate(AudioBindings p) {
                            p.TaskbarOverlay.MonitorDeviceName = chosen;
                            p.TaskbarOverlay.OffsetX = 0;
                        });
                    });
                    tbMonSeg.Name = "TaskbarOverlayMonitorSegments";
                    rows.Add(CreateSettingRow(Localization.T("placement.taskbar.monitor.title", "显示屏幕"), monDesc, tbMonSeg, true));

                    var tbMirrorToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "TaskbarMirrorMonitorsToggle", Checked = tb.MirrorOtherMonitors };
                    tbMirrorToggle.Toggled += delegate {
                        UpdatePreference(delegate(AudioBindings p) { p.TaskbarOverlay.MirrorOtherMonitors = tbMirrorToggle.Checked; });
                    };
                    rows.Add(CreateSettingRow(Localization.T("placement.taskbar.mirror.title", "镜像其他屏幕"), "关闭后可在多块屏幕任务栏独立配置位置偏移、排版模式与风格", tbMirrorToggle, true));

                    if (!tb.MirrorOtherMonitors && screens.Length > 0) {
                        for (int mi = 0; mi < screens.Length && mi < 4; mi++) {
                            var sc = screens[mi];
                            if (sc == null) continue;
                            string devName = sc.DeviceName;
                            string scrLabel = sc.Primary ? "主屏独立排版" : ("副屏 " + mi + " 独立排版");
                            string curLm = tb.EffectiveLayoutMode(devName);
                            int lmIdx = curLm == "stacked" ? 1 : 0;
                            var monLmSeg = CreateSegmentedChoices(new[] { "标准", "上下窄版" }, lmIdx, delegate(int idx) {
                                UpdatePreference(delegate(AudioBindings p) {
                                    var ov = p.TaskbarOverlay.GetOrCreateMonitorOverride(devName);
                                    if (ov != null) ov.LayoutMode = idx == 1 ? "stacked" : "standard";
                                });
                            });
                            rows.Add(CreateSettingRow(scrLabel, devName + " · 拖动该屏浮层可独立保存偏移量", monLmSeg, true));
                        }
                    }
                }

                string[] tbDockSideKeys = { "right", "left" };
                string curDockSide = TaskbarOverlaySettings.NormalizeDockSide(tb.DockSide);
                int tbDockIdx = curDockSide == "left" ? 1 : 0;
                var tbDockSideSeg = CreateSegmentedChoices(new[] {
                    Localization.T("placement.taskbar.dock_side.right", "通知区左侧（默认）"),
                    Localization.T("placement.taskbar.dock_side.left", "任务栏左侧（居中适用）")
                }, tbDockIdx, delegate(int idx) {
                    string nextSide = idx >= 0 && idx < tbDockSideKeys.Length ? tbDockSideKeys[idx] : "right";
                    UpdatePreference(delegate(AudioBindings p) {
                        p.TaskbarOverlay.DockSide = nextSide;
                        p.TaskbarOverlay.OffsetX = 0;
                    });
                });
                tbDockSideSeg.Name = "TaskbarDockSideSegments";
                rows.Add(CreateSettingRow(
                    Localization.T("placement.taskbar.dock_side.title", "水平停靠位置"),
                    Localization.T("placement.taskbar.dock_side.desc", "默认紧贴通知区左侧；Windows 11 任务栏居中对齐时可切至任务栏左侧，避免右侧插件拥挤与图标重叠"),
                    tbDockSideSeg, true));

                string offsetDesc = curDockSide == "left"
                    ? Localization.T("placement.taskbar.offset.desc_left", "默认紧贴任务栏左边缘（向右微调以避开小组件按钮），也可直接沿任务栏拖动微调")
                    : Localization.T("placement.taskbar.offset.desc_right", "默认紧贴通知区边缘（水平向左 / 侧边向上），也可直接沿任务栏拖动微调");
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.offset.title", "位置偏移微调"), offsetDesc, CreateTaskbarOffsetStepper(tb.OffsetX, curDockSide), true, false, 300));

                bool tbReady = owner.TaskbarOverlayStatusCode == "ready" || owner.TaskbarOverlayStatusCode == "ready_avoided";
                var statusTone = tbReady ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted;
                var diagBadge = new ControlCenterBadge(tbReady ? "环境就绪" : (tb.Enabled ? owner.TaskbarOverlayShortStatus : "未开启"), palette, dark, subFont, statusTone, false, true, uiScale);
                rows.Add(CreateSettingRow(Localization.T("placement.taskbar.env_status.title", "当前环境状态"), owner.TaskbarOverlayStatusMessage, diagBadge, true));
            }

            // WinForms DockStyle.Top docks controls in reverse child order (last added = top-most).
            // Place live preview + toolbar at the top of detailCard so every change is immediately visible.
            for (int i = rows.Count - 1; i >= 0; i--) {
                rows[i].Dock = DockStyle.Top;
                detailCard.Controls.Add(rows[i]);
            }
            detailCard.Controls.Add(CreateSpacer(8, palette.Card));
            detailCard.Controls.Add(previewBar);
            detailCard.Controls.Add(preview);

            Control trayGroupsHeading = null;
            Control trayGroupsCard = null;
            if (selectedPlacementCard == 0) {
                trayGroupsHeading = CreateSectionHeading(Localization.T("placement.tray.groups_heading", "多托盘图标分组"), 16);
                trayGroupsCard = BuildTrayGroupsCard(pref);
            }

            var gap = CreateSpacer(16);
            int childIdx = 0;
            if (trayGroupsCard != null) {
                root.Controls.Add(trayGroupsCard);
                root.Controls.Add(trayGroupsHeading);
                root.Controls.SetChildIndex(trayGroupsCard, childIdx++);
                root.Controls.SetChildIndex(trayGroupsHeading, childIdx++);
            }
            root.Controls.Add(detailCard);
            root.Controls.Add(gap);
            root.Controls.Add(cardsGrid);
            root.Controls.SetChildIndex(detailCard, childIdx++);
            root.Controls.SetChildIndex(gap, childIdx++);
            root.Controls.SetChildIndex(cardsGrid, childIdx++);
            return root;
        }

        // ==================== PAGE 4: DESKTOP PLUGINS ====================
        void LaunchOrSwitchSkinFromControlCenter(string skinExe, string skinFileName, string displayName) {
            if (skinExe == null) {
                ShowNotice("请先运行 plugins\\transparent-skin-widget\\build.ps1 构建插件");
                return;
            }
            bool autoEnabledApi = false;
            var curPref = DeviceSettings.Current;
            if (curPref.LocalApi == null || !curPref.LocalApi.Enabled) {
                UpdatePreference(delegate(AudioBindings p) {
                    if (p.LocalApi == null) p.LocalApi = new LocalApiSettings();
                    p.LocalApi.Enabled = true;
                });
                autoEnabledApi = true;
                if (!owner.LocalApiRunning) {
                    ShowNotice("无法启动本机只读开放接口：" + (owner.LocalApiError ?? "请检查端口占用后重试"));
                    return;
                }
            }
            string launchErr;
            if (SkinPluginLauncher.LaunchOrSwitchSkin(skinExe, skinFileName, out launchErr)) {
                string label = String.IsNullOrWhiteSpace(displayName) ? (skinFileName ?? "默认皮肤") : displayName;
                ShowNotice(autoEnabledApi
                    ? "已自动开启本机只读开放接口并启用皮肤：" + label
                    : (SkinPluginLauncher.IsRunning() ? "已切换桌面插件皮肤：" + label : "已启动桌面插件：" + label));
                RebuildCurrentPage();
                skinStateTimer.Stop();
                skinStateTimer.Start();
            } else {
                ShowNotice(launchErr ?? "启动或切换桌面插件失败");
            }
        }

        bool UpdateSkinPluginOption(Action<SkinPluginOptions> mutate, string successNotice) {
            string err;
            if (!SkinPluginLauncher.UpdateOptions(mutate, out err)) {
                ShowNotice(err ?? "保存桌面插件设置失败");
                return false;
            }
            if (SkinPluginLauncher.IsRunning()) {
                SkinPluginLauncher.SendReload();
            }
            lastDataSignature = ComputeDataSignature();
            if (!String.IsNullOrEmpty(successNotice)) ShowNotice(successNotice);
            return true;
        }

        Control CreateSkinGalleryGrid(string name, List<SkinPluginEntry> entries, string selectedSkin, bool skinRunning, string skinExe) {
            int rows = (entries.Count + 1) / 2;
            int rowH = S(116);
            var grid = new TableLayoutPanel {
                Name = name,
                Dock = DockStyle.Top,
                ColumnCount = 2,
                RowCount = Math.Max(1, rows),
                Height = Math.Max(1, rows) * rowH,
                BackColor = palette.WindowBackground,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            for (int r = 0; r < rows; r++) {
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, rowH));
            }
            for (int i = 0; i < entries.Count; i++) {
                var item = entries[i];
                bool isSel = String.Equals(item.FileName, selectedSkin, StringComparison.OrdinalIgnoreCase);
                var card = new ControlCenterSkinGalleryCard(item, palette, dark, isSel, skinRunning, uiScale);
                int col = i % 2;
                int row = i / 2;
                card.Margin = Sp(col == 0 ? 0 : 6, 0, col == 0 ? 6 : 0, 10);
                card.Chosen += delegate {
                    LaunchOrSwitchSkinFromControlCenter(skinExe, item.FileName, item.DisplayName);
                };
                grid.Controls.Add(card, col, row);
            }
            return grid;
        }

        Control BuildDesktopPluginsPage() {
            var widgetJumpBtn = CreateActionButton(Localization.T("plugins.widget_btn", "内置悬浮小组件"), delegate {
                selectedPlacementCard = 1;
                SelectPage(ControlCenterPage.Placement);
            });
            widgetJumpBtn.Name = "DesktopPluginsOpenWidgetButton";
            var root = CreatePageRoot(
                Localization.T("plugins.title", "桌面插件"),
                Localization.T("plugins.subtitle", "常驻桌面的独立声明式 JSON 透明卡片插件，与内置悬浮小组件互不干扰，支持一键切换与热重载"),
                widgetJumpBtn);
            var pref = DeviceSettings.Current;
            string skinExe = SkinPluginLauncher.FindExecutable();
            bool skinRunning = SkinPluginLauncher.IsRunning();
            var pluginOpts = SkinPluginLauncher.ReadOptions();
            string selectedSkin = pluginOpts.SkinName ?? SkinPluginLauncher.DefaultSkinFileName;
            var discoveredSkins = SkinPluginLauncher.DiscoverSkins(skinExe);
            bool supporterUnlocked = SupporterBadgeVerifier.ResolveActive(pref) != null;

            var cardSkins = new List<SkinPluginEntry>();
            var compactSkins = new List<SkinPluginEntry>();
            var customSkins = new List<SkinPluginEntry>();
            string activeDisplayName = Path.GetFileNameWithoutExtension(selectedSkin);
            for (int i = 0; i < discoveredSkins.Count; i++) {
                var item = discoveredSkins[i];
                if (!item.IsUserCustom && !supporterUnlocked && SkinPluginLauncher.IsSupporterCollectorSkin(item.FileName)) {
                    continue;
                }
                if (String.Equals(item.FileName, selectedSkin, StringComparison.OrdinalIgnoreCase) && !String.IsNullOrWhiteSpace(item.DisplayName)) {
                    activeDisplayName = item.DisplayName;
                }
                if (item.IsUserCustom) customSkins.Add(item);
                else if (String.Equals(item.Category, "card", StringComparison.OrdinalIgnoreCase)) cardSkins.Add(item);
                else compactSkins.Add(item);
            }

            // 1. Status & Auto-start card
            var statusCard = CreateCard(new Padding(16, 8, 16, 8));
            statusCard.Dock = DockStyle.Top;
            statusCard.Name = "SkinPluginCard";
            var statusRows = new List<Control>();

            var statusBtns = new FlowLayoutPanel {
                AutoSize = false,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            var statusBadge = new ControlCenterBadge(
                skinRunning ? Localization.T("plugins.badge.running", "运行中") : (skinExe != null ? Localization.T("plugins.badge.stopped", "未运行") : Localization.T("plugins.badge.unbuilt", "未构建")),
                palette,
                dark,
                subFont,
                skinRunning ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted,
                skinRunning,
                true,
                uiScale);
            statusBadge.Margin = Sp(0, 4, 10, 0);
            statusBtns.Controls.Add(statusBadge);

            if (skinRunning) {
                var rescueBtn = CreateActionButton(Localization.T("plugins.btn.rescue", "归位解锁"), delegate {
                    SkinPluginLauncher.SendRescue();
                    ShowNotice("已向桌面插件发送归位与解除穿透指令");
                });
                rescueBtn.Name = "SkinPluginRescueButton";
                rescueBtn.Margin = Sp(0, 0, 8, 0);
                statusBtns.Controls.Add(rescueBtn);

                var stopBtn = CreateActionButton(Localization.T("plugins.btn.stop", "停止插件"), delegate {
                    SkinPluginLauncher.SendExit();
                    ShowNotice("已发送停止信号，桌面插件即将优雅退出");
                    RebuildCurrentPage();
                    skinStateTimer.Stop();
                    skinStateTimer.Start();
                });
                stopBtn.Name = "SkinPluginStopButton";
                stopBtn.Margin = Padding.Empty;
                statusBtns.Controls.Add(stopBtn);
            } else {
                var launchBtn = CreateActionButton(skinExe != null ? Localization.T("plugins.btn.launch", "一键启动") : Localization.T("plugins.badge.unbuilt", "未构建"), delegate {
                    LaunchOrSwitchSkinFromControlCenter(skinExe, selectedSkin, activeDisplayName);
                }, false, skinExe != null);
                launchBtn.Name = "SkinPluginLaunchButton";
                launchBtn.Enabled = skinExe != null;
                launchBtn.Margin = Padding.Empty;
                statusBtns.Controls.Add(launchBtn);
            }
            if(skinExe!=null) {
                var recoverBtn=CreateActionButton("恢复并重启",delegate {
                    if(SkinPluginLauncher.IsRunning()) {
                        SkinPluginLauncher.SendRescue();
                        SkinPluginLauncher.Watchdog.ManualReset();
                        ShowNotice("已复位看门狗并恢复桌面插件");
                    } else {
                        SkinPluginLauncher.Watchdog.ManualReset();
                        LaunchOrSwitchSkinFromControlCenter(skinExe,selectedSkin,activeDisplayName);
                    }
                    RebuildCurrentPage();
                });
                recoverBtn.Name="SkinPluginRecoverButton";statusBtns.Controls.Add(recoverBtn);
            }
            statusBtns.PerformLayout();
            var skinBtnPref = statusBtns.GetPreferredSize(Size.Empty);
            statusBtns.Size = new Size(Math.Max(S(148), skinBtnPref.Width + S(6)), Math.Max(S(30), skinBtnPref.Height));

            string skinStatusSub = skinRunning
                ? "运行中 · 当前皮肤：" + activeDisplayName + "（按住 Ctrl+左Alt 可临时解锁拖动）"
                : skinExe != null
                    ? "未运行 · 点击右侧「一键启动」或下方任意卡片即可拉起（自动开启本机只读接口）"
                    : "未找到 MyFinderSkinWidget.exe（运行 plugins\\transparent-skin-widget\\build.ps1 生成）";
            if(!String.IsNullOrEmpty(owner.SkinWatchdogStatus))skinStatusSub+=" · "+owner.SkinWatchdogStatus;
            var skinStatusRow = CreateSettingRow(Localization.T("plugins.process.title", "透明桌面插件进程"), skinStatusSub, statusBtns, false);
            skinStatusRow.Name = "SkinPluginStatusRow";
            statusRows.Add(skinStatusRow);

            var skinAutoToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.SkinPluginAutoStart, Enabled = skinExe != null || pref.SkinPluginAutoStart };
            skinAutoToggle.Name = "SkinPluginAutoStartToggle";
            skinAutoToggle.Toggled += delegate {
                if (skinAutoToggle.Checked) {
                    if (SkinPluginLauncher.FindExecutable() == null) {
                        skinAutoToggle.Checked = false;
                        ShowNotice("未找到桌面插件程序，无法开启随主程序自动启动");
                        return;
                    }
                    UpdatePreference(delegate(AudioBindings p) {
                        p.SkinPluginAutoStart = true;
                        if (p.LocalApi == null) p.LocalApi = new LocalApiSettings();
                        p.LocalApi.Enabled = true;
                    });
                    ShowNotice(owner.LocalApiRunning
                        ? "已开启桌面插件随主程序自动启动（已同步启用本机只读接口）"
                        : "已开启随主程序自启，但本机只读接口未就绪：" + (owner.LocalApiError ?? "请检查端口占用"));
                } else {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.SkinPluginAutoStart = false; });
                    ShowNotice("已关闭桌面插件随主程序自动启动（本机只读接口保持现状）");
                }
            };
            var skinAutoRow = CreateSettingRow(Localization.T("plugins.autostart.title", "随主程序自动启动"), Localization.T("plugins.autostart.desc", "主程序启动且本机只读接口就绪时，自动拉起上次选定的桌面插件皮肤"), skinAutoToggle, true);
            skinAutoRow.Name = "SkinPluginAutoStartRow";
            statusRows.Add(skinAutoRow);

            for (int i = statusRows.Count - 1; i >= 0; i--) statusCard.Controls.Add(statusRows[i]);

            // 2. Bidirectional plugin window options & custom folder card
            var behaviorCard = CreateCard(new Padding(16, 8, 16, 8));
            behaviorCard.Dock = DockStyle.Top;
            behaviorCard.Name = "SkinPluginBehaviorCard";
            var behaviorRows = new List<Control>();

            var clickThroughToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pluginOpts.ClickThrough };
            clickThroughToggle.Name = "SkinPluginClickThroughToggle";
            clickThroughToggle.Toggled += delegate {
                bool next = clickThroughToggle.Checked;
                if (!UpdateSkinPluginOption(delegate(SkinPluginOptions o) { o.ClickThrough = next; },
                    next ? "已开启桌面插件鼠标穿透（按住 Ctrl+左Alt 可临时解锁拖动）" : "已关闭桌面插件鼠标穿透，可直接拖动卡片")) {
                    clickThroughToggle.Checked = !next;
                }
            };
            var clickThroughRow = CreateSettingRow(Localization.T("plugins.click_through.title", "锁定位置（鼠标穿透）"), Localization.T("plugins.click_through.desc", "开启后点击直接穿透到底层窗口；按住 Ctrl+左Alt 可临时恢复拖动"), clickThroughToggle, false);
            clickThroughRow.Name = "SkinPluginClickThroughRow";
            behaviorRows.Add(clickThroughRow);

            var topMostToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pluginOpts.TopMost };
            topMostToggle.Name = "SkinPluginTopMostToggle";
            topMostToggle.Toggled += delegate {
                bool next = topMostToggle.Checked;
                if (!UpdateSkinPluginOption(delegate(SkinPluginOptions o) { o.TopMost = next; },
                    next ? "已开启桌面插件窗口置顶（总在最前）" : "已取消桌面插件置顶，适合常驻桌面壁纸")) {
                    topMostToggle.Checked = !next;
                }
            };
            var topMostRow = CreateSettingRow(Localization.T("plugins.topmost.title", "总在最前（窗口置顶）"), Localization.T("plugins.topmost.desc", "开启后悬浮于普通窗口之上；关闭时更适合作为常驻桌面壁纸卡片"), topMostToggle, true);
            topMostRow.Name = "SkinPluginTopMostRow";
            behaviorRows.Add(topMostRow);

            int[] opacityValues = { 60, 75, 90, 100 };
            string[] opacityLabels = { "60%", "75%", "90%", "100%" };
            int opacityIdx = 3;
            int minOpacityDiff = int.MaxValue;
            for (int i = 0; i < opacityValues.Length; i++) {
                int diff = Math.Abs(pluginOpts.OpacityPercent - opacityValues[i]);
                if (diff < minOpacityDiff) { minOpacityDiff = diff; opacityIdx = i; }
            }
            var opacitySeg = CreateSegmentedChoices(opacityLabels, opacityIdx, delegate(int idx) {
                int targetOpacity = opacityValues[idx];
                UpdateSkinPluginOption(delegate(SkinPluginOptions o) { o.OpacityPercent = targetOpacity; },
                    "桌面插件整体不透明度已调整为 " + targetOpacity + "%");
            });
            opacitySeg.Name = "SkinPluginOpacitySegments";
            var opacityRow = CreateSettingRow(Localization.T("plugins.opacity.title", "整体不透明度"), Localization.T("plugins.opacity.desc", "实时调节桌面插件的整体显示强度，支持 60%–100% 快捷档位"), opacitySeg, true);
            opacityRow.Name = "SkinPluginOpacityRow";
            behaviorRows.Add(opacityRow);

            var openSkinDirBtn = CreateActionButton(Localization.T("plugins.folder.open_btn", "打开目录"), delegate {
                string dir = SkinPluginLauncher.OpenUserSkinsFolder(skinExe);
                ShowNotice("已打开自定义皮肤目录（升级主程序不覆盖）：" + dir);
            });
            openSkinDirBtn.Name = "SkinPluginOpenFolderButton";
            var skinFolderRow = CreateSettingRow(Localization.T("plugins.folder.title", "自定义皮肤目录"), Localization.T("plugins.folder.desc", "将 .json 皮肤放入该目录即可实时热重载，主程序升级不会覆盖"), openSkinDirBtn, true);
            skinFolderRow.Name = "SkinPluginFolderRow";
            behaviorRows.Add(skinFolderRow);

            for (int i = behaviorRows.Count - 1; i >= 0; i--) behaviorCard.Controls.Add(behaviorRows[i]);

            // Assemble sections top-to-bottom
            var sections = new List<Control>();
            sections.Add(CreateSectionHeading(Localization.T("plugins.section.status", "运行状态与启动"), 2));
            sections.Add(statusCard);

            if (cardSkins.Count > 0) {
                sections.Add(CreateSectionHeading(Localization.Format("plugins.section.card_skins", "常驻桌面卡片（{0} 套）", cardSkins.Count), 16));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCardGrid", cardSkins, selectedSkin, skinRunning, skinExe));
            }
            if (compactSkins.Count > 0) {
                sections.Add(CreateSectionHeading(Localization.Format("plugins.section.compact_skins", "经典紧凑皮肤（{0} 套）", compactSkins.Count), 12));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCompactGrid", compactSkins, selectedSkin, skinRunning, skinExe));
            }
            if (customSkins.Count > 0) {
                sections.Add(CreateSectionHeading(Localization.Format("plugins.section.custom_skins", "我的自定义皮肤（{0} 套）", customSkins.Count), 12));
                sections.Add(CreateSkinGalleryGrid("SkinGalleryCustomGrid", customSkins, selectedSkin, skinRunning, skinExe));
            }
            if (cardSkins.Count == 0 && compactSkins.Count == 0 && customSkins.Count == 0) {
                sections.Add(CreateSectionHeading(Localization.T("plugins.section.gallery", "皮肤画廊"), 16));
                var emptySkinsCard = CreateCard(new Padding(16));
                emptySkinsCard.Dock = DockStyle.Top;
                emptySkinsCard.Controls.Add(new Label {
                    Text = Localization.T("plugins.gallery.empty", "未发现可用皮肤文件。请先构建桌面插件或在下方自定义目录中放入 .json 皮肤。"),
                    Font = subFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    AutoSize = true
                });
                sections.Add(emptySkinsCard);
            }

            sections.Add(CreateSectionHeading(Localization.T("plugins.section.behavior", "窗口行为与自定义目录"), 12));
            sections.Add(behaviorCard);
            sections.Add(CreateSpacer(18));

            // DockStyle.Top stacks bottom-to-top in child index order; assign TabIndex top-to-bottom so initial focus stays at top
            int z = 0;
            for (int i = sections.Count - 1; i >= 0; i--) {
                sections[i].TabIndex = i;
                root.Controls.Add(sections[i]);
                root.Controls.SetChildIndex(sections[i], z++);
            }
            return root;
        }

        void ClearPickerMenu() {
            if (pickerMenu.Visible) pickerMenu.Close();
            while (pickerMenu.Items.Count > 0) {
                var item = pickerMenu.Items[0];
                pickerMenu.Items.RemoveAt(0);
                item.Dispose();
            }
        }

        List<WirelessCard> CollectTrayMemberCandidates(AudioBindings pref) {
            var cards = WirelessLayout.Build(owner, 0, 100000, true).All.FindAll(delegate(WirelessCard card) {
                return card != null && card.Id != "empty" && !card.AudioOnly && card.Id != "native:audio";
            });
            if (pref != null && pref.TrayGroups != null) {
                foreach (var group in pref.TrayGroups) {
                    if (group == null || group.Members == null) continue;
                    foreach (string id in group.Members) {
                        if (!cards.Exists(delegate(WirelessCard c) { return c.Id == id; })) {
                            string alias;
                            string name = id == "native:mouse" ? pref.MouseAlias :
                                id == "native:headset" ? pref.HeadsetAlias :
                                pref.DeviceAliases.TryGetValue(id, out alias) ? alias : "已断开的设备";
                            cards.Add(new WirelessCard { Id = id, Name = name, Kind = "device" });
                        }
                    }
                }
            }
            return cards;
        }

        Control BuildTrayGroupsCard(AudioBindings pref) {
            var card = CreateCard(new Padding(16, 8, 16, 8));
            card.Dock = DockStyle.Top;
            card.Name = "TrayGroupsCard";
            var groupRows = new List<Control>();
            var groups = pref.TrayGroups ?? new List<TrayGroup>();

            var addBtn = CreateActionButton("添加托盘图标", delegate {
                UpdatePreference(delegate(AudioBindings p) {
                    TrayConfiguration.Add(p);
                    p.TrayGroupHintShown = true;
                });
                ShowNotice("已添加附加托盘图标（若被收纳，请在任务栏设置中展开）");
            }, false, false);
            addBtn.Name = "AddTrayGroupButton";
            addBtn.Enabled = groups.Count < 3;
            string primaryName = TrayConfiguration.PrimaryName(pref);
            var hdrRow = CreateSettingRow(
                "附加托盘图标（" + (groups.Count + 1) + " / 4）",
                "主托盘「" + primaryName + "」自动包含未分组设备；" + TrayConfiguration.HiddenIconHint,
                addBtn,
                false);
            hdrRow.Name = "TrayGroupsHeaderRow";
            groupRows.Add(hdrRow);

            var primaryNameInput = new ControlCenterTextBox(primaryName, palette, dark, subFont, 150, uiScale);
            primaryNameInput.Name = "TrayGroupNameInput_" + TrayConfiguration.FirstId;
            primaryNameInput.Committed += delegate {
                if (rebuilding || closing || IsDisposed) return;
                string nextPrimary = TrayConfiguration.CleanName(primaryNameInput.ValueText, primaryName);
                if (nextPrimary == primaryName) {
                    if (deferredDataRefresh) RefreshData();
                    return;
                }
                UpdatePreference(delegate(AudioBindings p) {
                    TrayConfiguration.Rename(p, TrayConfiguration.FirstId, nextPrimary);
                });
                ShowNotice("主托盘分组名称已保存");
            };
            var primaryNameRow = CreateSettingRow("分组名称 · " + primaryName, "最多 12 个字符，回车或失焦保存；主托盘不可删除，自动包含未分组设备", primaryNameInput, true);
            primaryNameRow.Name = "TrayGroupRow_" + TrayConfiguration.FirstId;
            groupRows.Add(primaryNameRow);

            var candidates = CollectTrayMemberCandidates(pref);
            for (int gIdx = 0; gIdx < groups.Count; gIdx++) {
                var grp = groups[gIdx];
                if (grp == null) continue;
                string gid = grp.Id;
                string gName = grp.Name;

                var nameAndDel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                var nameInput = new ControlCenterTextBox(gName, palette, dark, subFont, 150, uiScale);
                nameInput.Name = "TrayGroupNameInput_" + gid;
                nameInput.Margin = Sp(0, 0, 8, 0);
                nameInput.Committed += delegate {
                    if (rebuilding || closing || IsDisposed) return;
                    string nextName = TrayConfiguration.CleanName(nameInput.ValueText, gName);
                    if (nextName == gName) {
                        if (deferredDataRefresh) RefreshData();
                        return;
                    }
                    UpdatePreference(delegate(AudioBindings p) {
                        if (TrayConfiguration.Find(p, gid) != null) TrayConfiguration.Rename(p, gid, nextName);
                    });
                    ShowNotice("分组名称已保存");
                };
                var delBtn = CreateActionButton("删除", delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        if (TrayConfiguration.Find(p, gid) != null) TrayConfiguration.Remove(p, gid);
                    });
                    ShowNotice("已删除「" + gName + "」，成员已回到主托盘图标");
                }, true);
                delBtn.Name = "DeleteTrayGroupButton_" + gid;
                delBtn.Margin = Padding.Empty;
                nameAndDel.Controls.Add(nameInput);
                nameAndDel.Controls.Add(delBtn);
                nameAndDel.PerformLayout();
                var ndSize = nameAndDel.GetPreferredSize(Size.Empty);
                nameAndDel.Size = new Size(Math.Max(S(180), ndSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), ndSize.Height));
                var nameRow = CreateSettingRow("分组名称 · " + gName, "最多 12 个字符，回车或失焦保存；删除后设备自动回归主托盘", nameAndDel, true);
                nameRow.Name = "TrayGroupRow_" + gid;
                groupRows.Add(nameRow);

                var ruleAndPin = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                int grpRuleIdx = !String.IsNullOrEmpty(grp.DeviceId) ? -1 : (grp.Source == "active" ? 1 : 0);
                var ruleSeg = CreateSegmentedChoices(new[] { "最低电量", "当前使用" }, grpRuleIdx, delegate(int idx) {
                    UpdatePreference(delegate(AudioBindings p) {
                        var target = TrayConfiguration.Find(p, gid);
                        if (target != null) {
                            target.Source = idx == 1 ? "active" : "lowest";
                            target.DeviceId = null;
                        }
                    });
                });
                ruleSeg.Margin = Sp(0, 0, 8, 0);
                ruleAndPin.Controls.Add(ruleSeg);

                string pinnedLabel = "固定设备";
                if (!String.IsNullOrEmpty(grp.DeviceId)) {
                    var pinnedCard = candidates.Find(delegate(WirelessCard c) { return c.Id == grp.DeviceId; });
                    pinnedLabel = "固定：" + (pinnedCard != null ? pinnedCard.Name : "已断开设备");
                }
                ControlCenterButton pinBtn = null;
                pinBtn = CreateActionButton(pinnedLabel, delegate {
                    ClearPickerMenu();
                    var latestPref = DeviceSettings.Current;
                    var latestGroup = TrayConfiguration.Find(latestPref, gid);
                    if (latestGroup == null) return;
                    var autoItem = new ToolStripMenuItem("按规则自动（不固定）") { Checked = String.IsNullOrEmpty(latestGroup.DeviceId) };
                    autoItem.Click += delegate {
                        UpdatePreference(delegate(AudioBindings p) {
                            var target = TrayConfiguration.Find(p, gid);
                            if (target != null) target.DeviceId = null;
                        });
                    };
                    pickerMenu.Items.Add(autoItem);
                    if (latestGroup.Members != null && latestGroup.Members.Count > 0) {
                        pickerMenu.Items.Add(new ToolStripSeparator());
                        var latestCandidates = CollectTrayMemberCandidates(latestPref);
                        foreach (string memberId in latestGroup.Members) {
                            string mid = memberId;
                            var cardInfo = latestCandidates.Find(delegate(WirelessCard c) { return c.Id == mid; });
                            string mName = cardInfo != null ? cardInfo.Name : "已断开设备";
                            var mItem = new ToolStripMenuItem(mName.Replace("&", "&&")) { Checked = latestGroup.DeviceId == mid };
                            mItem.Click += delegate {
                                UpdatePreference(delegate(AudioBindings p) {
                                    var target = TrayConfiguration.Find(p, gid);
                                    if (target != null && target.Members.Contains(mid)) target.DeviceId = mid;
                                });
                            };
                            pickerMenu.Items.Add(mItem);
                        }
                    } else {
                        pickerMenu.Items.Add(new ToolStripSeparator());
                        pickerMenu.Items.Add(new ToolStripMenuItem("请先在下方为分组添加成员设备") { Enabled = false });
                    }
                    ThemedContextMenu.Apply(pickerMenu);
                    pickerMenu.Show(pinBtn, new Point(0, pinBtn.Height + 2));
                });
                pinBtn.Name = "PinTrayGroupDeviceButton_" + gid;
                pinBtn.Margin = Padding.Empty;
                ruleAndPin.Controls.Add(pinBtn);
                ruleAndPin.PerformLayout();
                var rpSize = ruleAndPin.GetPreferredSize(Size.Empty);
                ruleAndPin.Size = new Size(Math.Max(S(200), rpSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), rpSize.Height));
                groupRows.Add(CreateSettingRow("显示规则 · " + gName, "选择此托盘图标的展示策略，或固定为组内某台设备", ruleAndPin, true, false, 220));

                var memberNames = new List<string>();
                if (grp.Members != null) {
                    foreach (string mid in grp.Members) {
                        var cardInfo = candidates.Find(delegate(WirelessCard c) { return c.Id == mid; });
                        memberNames.Add(cardInfo != null ? cardInfo.Name : "已断开设备");
                    }
                }
                string memberDesc = memberNames.Count > 0
                    ? "已包含：" + String.Join("、", memberNames.ToArray())
                    : "尚未分配设备，点击右侧选择归入此托盘图标的设备";
                ControlCenterButton membersBtn = null;
                membersBtn = CreateActionButton("选择设备 (" + memberNames.Count + " 台)", delegate {
                    ClearPickerMenu();
                    var latestPref = DeviceSettings.Current;
                    var latestGroup = TrayConfiguration.Find(latestPref, gid);
                    if (latestGroup == null) return;
                    var latestCandidates = CollectTrayMemberCandidates(latestPref);
                    if (latestCandidates.Count == 0) {
                        pickerMenu.Items.Add(new ToolStripMenuItem("当前暂无可分配设备") { Enabled = false });
                    } else {
                        foreach (var c in latestCandidates) {
                            string cid = c.Id;
                            bool inThis = latestGroup.Members.Contains(cid);
                            string ownerGroupId = TrayConfiguration.Owner(latestPref, cid);
                            string suffix = (!inThis && ownerGroupId != TrayConfiguration.FirstId)
                                ? "（当前在 " + TrayConfiguration.Name(latestPref, ownerGroupId) + "）"
                                : "";
                            var item = new ToolStripMenuItem((c.Name + suffix).Replace("&", "&&")) { Checked = inThis };
                            item.Click += delegate {
                                UpdatePreference(delegate(AudioBindings p) {
                                    var target = TrayConfiguration.Find(p, gid);
                                    if (target != null) {
                                        TrayConfiguration.Move(p, cid, target.Members.Contains(cid) ? TrayConfiguration.FirstId : gid);
                                    }
                                });
                            };
                            pickerMenu.Items.Add(item);
                        }
                    }
                    ThemedContextMenu.Apply(pickerMenu);
                    pickerMenu.Show(membersBtn, new Point(0, membersBtn.Height + 2));
                });
                membersBtn.Name = "PickTrayGroupMembersButton_" + gid;
                groupRows.Add(CreateSettingRow("包含设备 · " + gName, memberDesc, membersBtn, true));
            }

            for (int i = groupRows.Count - 1; i >= 0; i--) card.Controls.Add(groupRows[i]);
            return card;
        }

        Control CreateTaskbarOffsetStepper(int initialOffset, string dockSide = "right") {
            bool dockLeft = String.Equals(TaskbarOverlaySettings.NormalizeDockSide(dockSide), "left", StringComparison.Ordinal);
            int minBound = dockLeft ? 0 : -1200;
            int maxBound = dockLeft ? 1200 : 0;
            int current = Math.Max(minBound, Math.Min(maxBound, initialOffset));
            int btnH = S(ControlCenterTokens.ButtonHeight);
            // One connected control: shared rounded frame with inner dividers (each segment paints its own slice of the frame).
            var frame = new Panel { Height = btnH, BackColor = palette.Card };
            var panel = new Panel { Height = btnH, BackColor = palette.Card };
            ControlCenterButton leftBtn = null, rightBtn = null, valBtn = null, resetBtn = null;

            Action syncUi = delegate {
                if (valBtn != null) {
                    valBtn.Text = current == 0
                        ? Localization.T("placement.taskbar.offset.default", "0 px (默认)")
                        : (dockLeft
                            ? Localization.Format("placement.taskbar.offset.right_shift", "右移 {0} px", Math.Abs(current))
                            : Localization.Format("placement.taskbar.offset.left_shift", "左移 {0} px", Math.Abs(current)));
                    valBtn.AccessibleName = valBtn.Text;
                    valBtn.Invalidate();
                }
                if (leftBtn != null) { leftBtn.Enabled = current > minBound; leftBtn.Invalidate(); }
                if (rightBtn != null) { rightBtn.Enabled = current < maxBound; rightBtn.Invalidate(); }
                if (resetBtn != null) { resetBtn.Enabled = current != 0; resetBtn.Invalidate(); }
            };
            Action<int> applyOffset = delegate(int next) {
                int clamped = Math.Max(minBound, Math.Min(maxBound, next));
                if (clamped == current) return;
                current = clamped;
                syncUi();
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TaskbarOverlay.OffsetX = current; });
            };

            leftBtn = new ControlCenterButton("← 20px", palette, dark, subFont, ControlCenterButtonVariant.Segment, null, uiScale);
            valBtn = new ControlCenterButton(Localization.T("placement.taskbar.offset.default", "0 px (默认)"), palette, dark, subFont, ControlCenterButtonVariant.Segment, null, uiScale);
            rightBtn = new ControlCenterButton("20px →", palette, dark, subFont, ControlCenterButtonVariant.Segment, null, uiScale);
            resetBtn = new ControlCenterButton(Localization.T("placement.taskbar.offset.reset", "重置"), palette, dark, subFont, ControlCenterButtonVariant.Quiet, null, uiScale);
            leftBtn.Click += delegate { applyOffset(current - 20); };
            rightBtn.Click += delegate { applyOffset(current + 20); };
            resetBtn.Click += delegate { applyOffset(0); };
            valBtn.MakeStatic();
            leftBtn.Width = S(74); valBtn.Width = S(108); rightBtn.Width = S(74); resetBtn.Width = S(52);
            foreach (var seg in new[] { leftBtn, valBtn, rightBtn }) { seg.Height = btnH; seg.FrameOwner = frame; }
            rightBtn.SegmentLast = true;
            leftBtn.Location = new Point(0, 0);
            valBtn.Location = new Point(leftBtn.Right, 0);
            rightBtn.Location = new Point(valBtn.Right, 0);
            frame.Width = rightBtn.Right;
            frame.Controls.Add(leftBtn);
            frame.Controls.Add(valBtn);
            frame.Controls.Add(rightBtn);
            frame.Location = new Point(0, 0);
            resetBtn.Location = new Point(frame.Right + S(6), 0);
            panel.Width = resetBtn.Right;
            panel.Controls.Add(frame);
            panel.Controls.Add(resetBtn);
            syncUi();
            return panel;
        }

        string PickHexColorDialog(string currentHex, Color fallbackColor) {
            Color initial = fallbackColor;
            Color parsed;
            if (BackdropColorSampler.TryParseHexColor(currentHex, out parsed)) initial = parsed;
            using (var dlg = new ColorDialog { FullOpen = true, AnyColor = true, Color = initial }) {
                if (dlg.ShowDialog(this) != DialogResult.OK) return null;
                return String.Format("#{0:X2}{1:X2}{2:X2}", dlg.Color.R, dlg.Color.G, dlg.Color.B);
            }
        }

        Control CreateCustomColorControl(string initialBg, string initialText, Color fallbackBg, Color fallbackText, Action<string> onBg, Action<string> onText, Action onReset, string namePrefix, bool bgDisabledForTransparent = false) {
            string curBg = BackdropColorSampler.NormalizeHexColor(initialBg);
            string curText = BackdropColorSampler.NormalizeHexColor(initialText);
            int btnH = S(ControlCenterTokens.ButtonHeight);
            var panel = new Panel { Height = btnH, BackColor = palette.Card };
            var bgBtn = new ControlCenterButton("", palette, dark, subFont, ControlCenterButtonVariant.Secondary, null, uiScale) { Name = namePrefix + "BgColorButton", Height = btnH, Width = S(104) };
            var textBtn = new ControlCenterButton("", palette, dark, subFont, ControlCenterButtonVariant.Secondary, null, uiScale) { Name = namePrefix + "TextColorButton", Height = btnH, Width = S(104) };
            var resetBtn = new ControlCenterButton("恢复自动", palette, dark, subFont, ControlCenterButtonVariant.Quiet, null, uiScale) { Name = namePrefix + "ResetColorButton", Height = btnH, Width = S(68) };

            Action syncUi = delegate {
                bgBtn.Enabled = !bgDisabledForTransparent;
                bgBtn.Text = bgDisabledForTransparent ? "背景 · 全透明" : (curBg != null ? ("背景 " + curBg) : "背景 · 自动");
                bgBtn.AccessibleName = bgBtn.Text;
                bgBtn.Invalidate();
                textBtn.Text = curText != null ? ("文字 " + curText) : "文字 · 自动";
                textBtn.AccessibleName = textBtn.Text;
                textBtn.Invalidate();
                resetBtn.Enabled = curBg != null || curText != null;
                resetBtn.Invalidate();
            };

            bgBtn.Click += delegate {
                string picked = PickHexColorDialog(curBg, fallbackBg);
                if (picked == null) return;
                curBg = picked;
                syncUi();
                if (onBg != null) onBg(picked);
            };
            textBtn.Click += delegate {
                string picked = PickHexColorDialog(curText, fallbackText);
                if (picked == null) return;
                curText = picked;
                syncUi();
                if (onText != null) onText(picked);
            };
            resetBtn.Click += delegate {
                if (curBg == null && curText == null) return;
                curBg = null;
                curText = null;
                syncUi();
                if (onReset != null) onReset();
            };

            bgBtn.Location = new Point(0, 0);
            textBtn.Location = new Point(bgBtn.Right + S(6), 0);
            resetBtn.Location = new Point(textBtn.Right + S(6), 0);
            panel.Width = resetBtn.Right;
            panel.Controls.Add(bgBtn);
            panel.Controls.Add(textBtn);
            panel.Controls.Add(resetBtn);
            syncUi();
            return panel;
        }

        sealed class PlacementOptionCard : Control {
            readonly ThemePalette palette;
            readonly bool dark;
            readonly bool active;
            readonly string title;
            readonly string desc;
            readonly string tag;
            readonly ControlCenterBadgeTone tone;
            readonly Font titleFont;
            readonly Font descFont;
            readonly Font tagBoldFont;
            readonly Color secondaryColor;
            readonly float cardScale;
            bool hovered;

            internal PlacementOptionCard(
                int mode,
                string cardTitle,
                string cardDesc,
                string cardTag,
                ControlCenterBadgeTone badgeTone,
                bool isActive,
                ThemePalette pal,
                bool isDark,
                Font boldF,
                Font subF,
                Font subBoldF,
                Color secColor,
                float scale) {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.Selectable, true);
                Name = "PlacementOptionCard-" + mode;
                Dock = DockStyle.Fill;
                BackColor = pal.WindowBackground;
                Cursor = NativeCursors.Hand;
                TabStop = true;
                AccessibleRole = AccessibleRole.RadioButton;
                AccessibleName = cardTitle + "（" + cardTag + "）";
                AccessibleDescription = cardDesc;
                palette = pal;
                dark = isDark;
                active = isActive;
                title = cardTitle ?? "";
                desc = cardDesc ?? "";
                tag = cardTag ?? "";
                tone = badgeTone;
                titleFont = boldF;
                descFont = subF;
                tagBoldFont = subBoldF;
                secondaryColor = secColor;
                cardScale = scale > 0.1f ? scale : 1f;
            }

            protected override void OnMouseEnter(EventArgs e) {
                base.OnMouseEnter(e);
                hovered = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e) {
                base.OnMouseLeave(e);
                hovered = false;
                Invalidate();
            }

            protected override void OnKeyDown(KeyEventArgs e) {
                base.OnKeyDown(e);
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) {
                    e.Handled = true;
                    OnClick(EventArgs.Empty);
                }
            }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                float scale = ControlCenterTokens.ScaleFor(this, cardScale);
                Color cardFill = hovered && !active && !VisualDesign.HighContrast ? palette.RaisedSurface : palette.Card;

                var st = g.Save();
                g.ScaleTransform(scale, scale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float lw = Math.Max(20f, Width / scale);
                    float lh = Math.Max(20f, Height / scale);
                    var r = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                    CompactRenderer.Fill(g, r, cardFill, ControlCenterTokens.RadiusCard);
                    if (!VisualDesign.HighContrast && dark && active) {
                        using (var rim = new Pen(Color.FromArgb(24, 255, 255, 255), 1f)) g.DrawLine(rim, r.Left + 10, r.Top + 1, r.Right - 10, r.Top + 1);
                    }
                    using (var p = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, ControlCenterTokens.RadiusCard))
                    using (var pen = new Pen(active ? palette.Foreground : palette.Border, active ? 1.5f : 1f)) g.DrawPath(pen, p);
                } finally {
                    g.Restore(st);
                }

                int cw = ClientSize.Width;
                int ch = ClientSize.Height;
                int padX = Math.Max(8, (int)Math.Round(10f * scale));
                int innerW = Math.Max(48, cw - padX * 2);

                const TextFormatFlags titleFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                const TextFormatFlags descFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                const TextFormatFlags pillTextFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

                Size titleSz = TextRenderer.MeasureText(g, title, titleFont, new Size(innerW, (int)Math.Round(28f * scale)), titleFlags);
                Size descSz = TextRenderer.MeasureText(g, desc, descFont, new Size(innerW, (int)Math.Round(44f * scale)), descFlags);

                Color pillFill, pillFg, dotColor;
                if (VisualDesign.HighContrast) {
                    pillFill = SystemColors.Window;
                    pillFg = SystemColors.WindowText;
                    dotColor = SystemColors.Highlight;
                } else if (tone == ControlCenterBadgeTone.Positive) {
                    dotColor = ThemePalette.LevelColor(90, dark);
                    pillFill = Color.FromArgb(dark ? 38 : 26, dotColor);
                    pillFg = dark ? Color.FromArgb(148, 232, 184) : Color.FromArgb(20, 118, 68);
                } else if (tone == ControlCenterBadgeTone.Accent) {
                    dotColor = ThemePalette.LevelColor(40, dark);
                    pillFill = Color.FromArgb(dark ? 34 : 24, dotColor);
                    pillFg = dark ? Color.FromArgb(245, 206, 128) : Color.FromArgb(148, 92, 12);
                } else {
                    dotColor = palette.Muted;
                    pillFill = hovered && !active ? palette.Card : palette.RaisedSurface;
                    pillFg = secondaryColor;
                }

                Font pillFont = tone != ControlCenterBadgeTone.Muted ? tagBoldFont : descFont;
                Size tagSz = TextRenderer.MeasureText(g, tag, pillFont, new Size(innerW, (int)Math.Round(24f * scale)), pillTextFlags);
                bool showDot = !VisualDesign.HighContrast && tone != ControlCenterBadgeTone.Muted;
                int dotPx = Math.Max(4, (int)Math.Round(6f * scale));
                int dotGap = Math.Max(3, (int)Math.Round(4f * scale));
                int pillPadX = Math.Max(8, (int)Math.Round(10f * scale));
                int pillH = Math.Max(tagSz.Height + (int)Math.Round(4f * scale), (int)Math.Round(22f * scale));
                int pillContentW = (showDot ? dotPx + dotGap : 0) + tagSz.Width;
                int pillW = Math.Min(innerW, pillContentW + pillPadX * 2);

                int gap1 = Math.Max(3, (int)Math.Round(6f * scale));
                int gap2 = Math.Max(6, (int)Math.Round(10f * scale));
                int totalH = titleSz.Height + gap1 + descSz.Height + gap2 + pillH;
                int topY = Math.Max((int)Math.Round(8f * scale), (ch - totalH) / 2);

                Color titleColor = VisualDesign.HighContrast ? SystemColors.WindowText : palette.Foreground;
                Color descColor = VisualDesign.HighContrast ? SystemColors.WindowText : secondaryColor;

                TextRenderer.DrawText(g, title, titleFont, new Rectangle(padX, topY, innerW, titleSz.Height + 2), titleColor, titleFlags);
                int descY = topY + titleSz.Height + gap1;
                TextRenderer.DrawText(g, desc, descFont, new Rectangle(padX, descY, innerW, descSz.Height + 2), descColor, descFlags);

                int pillX = (cw - pillW) / 2;
                int pillY = descY + descSz.Height + gap2;
                var prevSmooth = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                try {
                    var pillRect = new RectangleF(pillX, pillY, pillW, pillH);
                    CompactRenderer.Fill(g, pillRect, pillFill, pillH / 2f);
                    if (VisualDesign.HighContrast) {
                        using (var hp = VisualDesign.RoundRect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height, pillH / 2f))
                        using (var hpen = new Pen(SystemColors.WindowText, 1f)) g.DrawPath(hpen, hp);
                    }
                    int contentStartX = pillX + Math.Max(4, (pillW - pillContentW) / 2);
                    if (showDot) {
                        using (var db = new SolidBrush(dotColor)) {
                            g.FillEllipse(db, contentStartX, pillY + (pillH - dotPx) / 2f, dotPx, dotPx);
                        }
                        contentStartX += dotPx + dotGap;
                    }
                    TextRenderer.DrawText(g, tag, pillFont, new Rectangle(contentStartX - 1, pillY, tagSz.Width + 4, pillH), pillFg, pillTextFlags);
                } finally {
                    g.SmoothingMode = prevSmooth;
                }
            }
        }

        Control CreatePlacementOptionCard(int mode, string title, string desc, string tag, ControlCenterBadgeTone tone) {
            bool active = selectedPlacementCard == mode;
            var card = new PlacementOptionCard(mode, title, desc, tag, tone, active, palette, dark, boldFont, subFont, subBoldFont, secondary, uiScale) {
                Margin = Sp(mode == 0 ? 0 : 6, 0, mode == 2 ? 0 : 6, 0)
            };
            card.Click += delegate {
                if (selectedPlacementCard != mode) { selectedPlacementCard = mode; RebuildCurrentPage(); }
            };
            return card;
        }

        public void SelectPlacementCard(int mode) {
            int clamped = mode < 0 ? 0 : (mode > 2 ? 2 : mode);
            if (currentPage != ControlCenterPage.Placement) {
                selectedPlacementCard = clamped;
                SelectPage(ControlCenterPage.Placement);
                return;
            }
            if (selectedPlacementCard != clamped) {
                selectedPlacementCard = clamped;
                RebuildCurrentPage(true);
            }
        }

        // ==================== PAGE 4: REMINDERS ====================
        Control BuildRemindersPage() {
            var root = CreatePageRoot(
                Localization.T("alerts.title", "提醒"),
                Localization.T("alerts.subtitle", "配置低电量、严重低电量、开始充电与充满电系统通知，以及全局默认阈值（单设备可在设备页单独覆盖或静音）"));
            var pref = DeviceSettings.Current;
            var card = CreateCard(new Padding(16, 8, 16, 8));
            card.Dock = DockStyle.Top;

            int threshIdx = pref.WarningThreshold == 10 ? 0 : pref.WarningThreshold == 15 ? 1 : pref.WarningThreshold == 30 ? 3 : pref.WarningThreshold == 40 ? 4 : 2;
            var threshSeg = CreateSegmentedChoices(new[] { "10%", "15%", "20%", "30%", "40%" }, threshIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.WarningThreshold = idx == 0 ? 10 : idx == 1 ? 15 : idx == 3 ? 30 : idx == 4 ? 40 : 20; });
            });
            threshSeg.Name = "WarningThresholdSegments";
            var row2 = CreateSettingRow(
                Localization.T("alerts.low_threshold.title", "低电量阈值"),
                Localization.T("alerts.low_threshold.desc", "所有无线外设共用此低电量提醒与警示色门槛"),
                threshSeg, true);

            int critIdx = pref.CriticalThreshold == 5 ? 0 : pref.CriticalThreshold == 15 ? 2 : 1;
            var critThreshSeg = CreateSegmentedChoices(new[] { "5%", "10%", "15%" }, critIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.CriticalThreshold = idx == 0 ? 5 : idx == 1 ? 10 : 15; });
            });
            critThreshSeg.Name = "CriticalThresholdSegments";
            var rowCritThresh = CreateSettingRow(
                Localization.T("alerts.critical_threshold.title", "严重低电量阈值"),
                Localization.T("alerts.critical_threshold.desc", "低于常规低电量阈值，用于触发二次高优先级红色告警"),
                critThreshSeg, true);

            var critToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "CriticalBatteryNotifyToggle", Checked = pref.CriticalBatteryNotifications };
            var rowCritToggle = CreateSettingRow(
                Localization.T("alerts.critical.title", "严重低电量告警"),
                Localization.T("alerts.critical.desc", "电量跌至严重阈值时额外弹出红色紧急通知"),
                critToggle, true);

            Action<Control, bool> setRowDim = delegate(Control row, bool enabled) {
                Color dimCol = enabled ? palette.Foreground : ThemePalette.Blend(palette.Card, secondary, dark ? 140 : 125);
                Color dimSub = enabled ? secondary : ThemePalette.Blend(palette.Card, secondary, dark ? 105 : 95);
                int idxLbl = 0;
                foreach (Control child in row.Controls) {
                    var l = child as Label;
                    if (l != null) { l.ForeColor = idxLbl == 0 ? dimCol : dimSub; idxLbl++; }
                }
            };
            Action<bool, bool> applyThresholdDependency = delegate(bool lowEnabled, bool critEnabled) {
                threshSeg.Enabled = lowEnabled;
                setRowDim(row2, lowEnabled);
                critToggle.Enabled = lowEnabled;
                setRowDim(rowCritToggle, lowEnabled);
                bool critActive = lowEnabled && critEnabled;
                critThreshSeg.Enabled = critActive;
                setRowDim(rowCritThresh, critActive);
            };

            critToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.CriticalBatteryNotifications = critToggle.Checked; }, delegate {
                    applyThresholdDependency(DeviceSettings.Current.LowBatteryNotifications, critToggle.Checked);
                });
            };

            var lowToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "LowBatteryNotifyToggle", Checked = pref.LowBatteryNotifications };
            lowToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.LowBatteryNotifications = lowToggle.Checked; }, delegate {
                    applyThresholdDependency(lowToggle.Checked, critToggle.Checked);
                });
            };
            var row1 = CreateSettingRow(
                Localization.T("alerts.low.title", "低电量提醒"),
                Localization.T("alerts.low.desc", "任意外设电量低于阈值时弹出一次系统通知"),
                lowToggle, false);
            applyThresholdDependency(pref.LowBatteryNotifications, pref.CriticalBatteryNotifications);

            var fullToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "FullChargeNotifyToggle", Checked = pref.FullChargeNotifications };
            fullToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.FullChargeNotifications = fullToggle.Checked; });
            };
            var row3 = CreateSettingRow(
                Localization.T("alerts.full.title", "充满电提醒"),
                Localization.T("alerts.full.desc", "外设充电达到 100% 时弹出一次系统通知，方便及时拔线"),
                fullToggle, true);

            var chargeToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "ChargingNotifyToggle", Checked = pref.ChargingNotifications };
            chargeToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.ChargingNotifications = chargeToggle.Checked; });
            };
            var row4 = CreateSettingRow(
                Localization.T("alerts.charging.title", "开始充电提醒"),
                Localization.T("alerts.charging.desc", "外设接入充电时弹出一次轻提示通知"),
                chargeToggle, true);

            card.Controls.Add(row4);
            card.Controls.Add(row3);
            card.Controls.Add(rowCritThresh);
            card.Controls.Add(rowCritToggle);
            card.Controls.Add(row2);
            card.Controls.Add(row1);

            // Low-battery sound alert card (Wave A3)
            var soundCfg = pref.LowBatterySoundAlert ?? new LowBatterySoundAlertSettings();
            var soundCard = CreateCard(new Padding(16, 8, 16, 8));
            soundCard.Name = "LowBatterySoundCard";
            soundCard.Dock = DockStyle.Top;
            var soundToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "LowBatterySoundToggle", Checked = soundCfg.Enabled };
            soundToggle.Toggled += delegate {
                UpdatePreference(delegate(AudioBindings p) { p.LowBatterySoundAlert.Enabled = soundToggle.Checked; });
            };
            var sRow1 = CreateSettingRow(
                Localization.T("alerts.sound.title", "低电量提示音"),
                Localization.T("alerts.sound.desc", "电量低于 20% / 10% 阈值时播放提示音（+5% 回差防刷屏，充电中不触发）"),
                soundToggle, false);
            int sModeIdx = LowBatterySoundAlertSettings.NormalizeMode(soundCfg.Mode) == "custom_wav" ? 1 : 0;
            var sModeSeg = CreateSegmentedChoices(new[] { "系统默认音", "自选 .wav" }, sModeIdx, delegate(int idx) {
                UpdatePreference(delegate(AudioBindings p) { p.LowBatterySoundAlert.Mode = idx == 1 ? "custom_wav" : "system"; });
            });
            sModeSeg.Name = "LowBatterySoundModeSegments";
            var sRow2 = CreateSettingRow("提示音来源", "使用 Windows 默认提示音或选择自定义 .wav 音频文件", sModeSeg, true);

            var wavWrap = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty };
            var pickWavBtn = CreateActionButton("选择 .wav", delegate {
                using (var dlg = new OpenFileDialog { Title = "选择低电量提示音 (.wav)", Filter = "WAV 音频 (*.wav)|*.wav", CheckFileExists = true, Multiselect = false }) {
                    if (dlg.ShowDialog(this) == DialogResult.OK) {
                        if (!LowBatterySoundEngine.IsValidWavFile(dlg.FileName)) {
                            ShowNotice("所选文件不是有效的 WAV 音频（需标准 RIFF/WAVE 且不超过 4 MB）");
                            return;
                        }
                        UpdatePreference(delegate(AudioBindings p) {
                            p.LowBatterySoundAlert.Mode = "custom_wav";
                            p.LowBatterySoundAlert.CustomWavPath = dlg.FileName;
                        });
                        ShowNotice("已选择自定义低电提示音：" + Path.GetFileName(dlg.FileName));
                    }
                }
            });
            var testSoundBtn = CreateActionButton("试听", delegate {
                if (owner.TestLowBatterySound(DeviceSettings.Current.LowBatterySoundAlert)) ShowNotice("已试听低电量提示音");
                else ShowNotice("播放提示音失败，请检查音频文件或系统音量");
            });
            testSoundBtn.Name = "TestLowBatterySoundButton";
            wavWrap.Controls.Add(pickWavBtn);
            wavWrap.Controls.Add(testSoundBtn);
            string wavDesc = !String.IsNullOrEmpty(soundCfg.CustomWavPath) ? ("当前文件：" + Path.GetFileName(soundCfg.CustomWavPath)) : "未选择自定义文件（自动使用系统默认提示音）";
            var sRow3 = CreateSettingRow("音频文件与试听", wavDesc, wavWrap, true);

            int trigIdx = soundCfg.TriggerAtWarning && soundCfg.TriggerAtCritical ? 0 : (soundCfg.TriggerAtCritical ? 1 : 2);
            var sTrigSeg = CreateSegmentedChoices(new[] { "20% 与 10%", "仅 10% 严重", "仅 20% 常规" }, trigIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) {
                    p.LowBatterySoundAlert.TriggerAtWarning = idx == 0 || idx == 2;
                    p.LowBatterySoundAlert.TriggerAtCritical = idx == 0 || idx == 1;
                });
            });
            var sRow4 = CreateSettingRow("触发级别", "选择在常规低电量或严重低电量告警时发声", sTrigSeg, true);
            soundCard.Controls.Add(sRow4);
            soundCard.Controls.Add(sRow3);
            soundCard.Controls.Add(sRow2);
            soundCard.Controls.Add(sRow1);

            // XInput gamepad low-battery vibration card (Wave A3)
            var vibeCfg = pref.GamepadVibrationAlert ?? new GamepadVibrationAlertSettings();
            var vibeCard = CreateCard(new Padding(16, 8, 16, 8));
            vibeCard.Name = "GamepadVibrationCard";
            vibeCard.Dock = DockStyle.Top;
            var vibeToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "GamepadVibrateToggle", Checked = vibeCfg.Enabled };
            vibeToggle.Toggled += delegate {
                UpdatePreference(delegate(AudioBindings p) { p.GamepadVibrationAlert.Enabled = vibeToggle.Checked; });
            };
            var vRow1 = CreateSettingRow("手柄低电量震动提醒（XInput）", "默认关闭；手柄触发低电告警时通过 XInputSetState 脉冲震动提示（充电中不触发）", vibeToggle, false);

            int[] pulseOpts = { 1, 2, 3, 4, 5 };
            int pulseIdx = Math.Max(0, Array.IndexOf(pulseOpts, vibeCfg.PulseCount));
            var vPulseSeg = CreateSegmentedChoices(new[] { "1 次", "2 次", "3 次", "4 次", "5 次" }, pulseIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.GamepadVibrationAlert.PulseCount = pulseOpts[idx]; });
            });
            var vRow2 = CreateSettingRow("震动次数", "单次低电提醒连续脉冲震动的次数", vPulseSeg, true);

            int[] intOpts = { 30, 60, 85, 100 };
            int intIdx = 1;
            int bestIntDiff = 999;
            for (int ii = 0; ii < intOpts.Length; ii++) {
                int d = Math.Abs(intOpts[ii] - vibeCfg.IntensityPercent);
                if (d < bestIntDiff) { bestIntDiff = d; intIdx = ii; }
            }
            var vIntSeg = CreateSegmentedChoices(new[] { "30%", "60%", "85%", "100%" }, intIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.GamepadVibrationAlert.IntensityPercent = intOpts[idx]; });
            });
            var vRow3 = CreateSettingRow("震动强度", "马达输出百分比（10%–100%）", vIntSeg, true);

            int[] durOpts = { 150, 250, 400, 600 };
            int durIdx = 1;
            int bestDurDiff = 999;
            for (int di = 0; di < durOpts.Length; di++) {
                int d = Math.Abs(durOpts[di] - vibeCfg.DurationMs);
                if (d < bestDurDiff) { bestDurDiff = d; durIdx = di; }
            }
            var vDurSeg = CreateSegmentedChoices(new[] { "150ms", "250ms", "400ms", "600ms" }, durIdx, delegate(int idx) {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.GamepadVibrationAlert.DurationMs = durOpts[idx]; });
            });
            var vRow4 = CreateSettingRow("单次脉冲时长", "每次震动持续毫秒数", vDurSeg, true);

            var testVibeBtn = CreateActionButton("测试震动", delegate {
                owner.TestGamepadVibration(DeviceSettings.Current.GamepadVibrationAlert);
                ShowNotice("已向已连接的 XInput 手柄发送测试震动");
            });
            testVibeBtn.Name = "TestGamepadVibrateButton";
            var vRow5 = CreateSettingRow("实机测试", "立即按当前次数、强度与时长脉冲震动已连接手柄", testVibeBtn, true);

            vibeCard.Controls.Add(vRow5);
            vibeCard.Controls.Add(vRow4);
            vibeCard.Controls.Add(vRow3);
            vibeCard.Controls.Add(vRow2);
            vibeCard.Controls.Add(vRow1);

            root.Controls.Add(vibeCard);
            root.Controls.SetChildIndex(vibeCard, 0);
            var spVibe = CreateSpacer(12);
            root.Controls.Add(spVibe);
            root.Controls.SetChildIndex(spVibe, 0);
            root.Controls.Add(soundCard);
            root.Controls.SetChildIndex(soundCard, 0);
            var spSound = CreateSpacer(12);
            root.Controls.Add(spSound);
            root.Controls.SetChildIndex(spSound, 0);
            root.Controls.Add(card);
            root.Controls.SetChildIndex(card, 0);
            return root;
        }

        // ==================== PAGE 5: DIAGNOSTICS & FEEDBACK ====================
        Control BuildDiagnosticsPage() {
            var root = CreatePageRoot(
                Localization.T("diagnostics.title", "诊断与反馈"),
                Localization.T("diagnostics.subtitle", "查看读取组件运行健康度、提交设备适配请求或追踪回复"));
            var card = CreateCard(new Padding(16, 8, 16, 8));
            card.Dock = DockStyle.Top;

            string healthText = !String.IsNullOrEmpty(owner.GenericError) ? owner.GenericError :
                !String.IsNullOrEmpty(owner.GenericHealthSummary) ? owner.GenericHealthSummary :
                owner.GenericReady ? "读取组件运行正常" : "读取组件初始化中";

            var r1 = CreateSettingRow(
                Localization.T("diagnostics.engine.title", "读取组件状态"),
                healthText + " · 型号数据包：" + owner.DevicePackDiagnostic,
                CreateActionButton(Localization.T("diagnostics.engine.refresh_btn", "重新刷新"), delegate {
                    owner.RefreshBattery(true);
                    ShowNotice("已触发设备与组件刷新");
                }, false, false, "refresh"), false);

            var pref = DeviceSettings.Current;
            Control rTaskbar = null;
            if (pref.TaskbarOverlay != null && pref.TaskbarOverlay.Enabled) {
                rTaskbar = CreateSettingRow("任务栏浮层状态", owner.TaskbarOverlayShortStatus + " · " + owner.TaskbarOverlayStatusMessage, CreateActionButton("重建浮层", delegate {
                    if (owner.RecreateTaskbarOverlay("manual")) {
                        ShowNotice("已重建任务栏电量浮层");
                        RebuildCurrentPage();
                    } else {
                        ShowNotice("任务栏电量浮层未启用");
                    }
                }, false, false, "refresh"), true);
            }

            var r2 = CreateSettingRow(
                Localization.T("diagnostics.feedback.title", "反馈问题"),
                Localization.T("diagnostics.feedback.desc", "在程序内提交新设备请求或异常，不需要 GitHub 账号"),
                CreateActionButton(Localization.T("diagnostics.feedback.btn", "写反馈"), delegate {
                    owner.OpenFeedbackFromHost(this, false, copyText, openLink);
                }, false, true), true);

            var r3 = CreateSettingRow(
                Localization.T("diagnostics.my_feedback.title", "我的反馈"),
                owner.FeedbackReplies.Store.MenuText,
                CreateActionButton(Localization.T("diagnostics.my_feedback.btn", "查看"), delegate {
                    owner.OpenMyFeedback();
                }), true);

            var r4 = CreateSettingRow(
                Localization.T("diagnostics.copy_summary.title", "复制诊断摘要"),
                Localization.T("diagnostics.copy_summary.desc", "已自动脱敏，不含设备序列号与本机路径"),
                CreateActionButton(Localization.T("diagnostics.copy_summary.btn", "复制"), delegate {
                    copyText(owner.DiagnosticSummary());
                    ShowNotice("已复制诊断摘要（不含序列号和路径）");
                }), true);

            var exportBtn = CreateActionButton(
                owner.IsAdaptationExportBusy
                    ? Localization.T("diagnostics.export_evidence.busy", "导出中…")
                    : Localization.T("diagnostics.export_evidence.btn", "导出资料"),
                delegate {
                    owner.ExportAdaptationEvidenceFromHost(this, delegate(string msg) {
                        if (!IsDisposed) ShowNotice(msg);
                    }, ChooseAdaptationExportPath, AdaptationExportRunner);
                });
            exportBtn.Name = "ExportAdaptationEvidenceButton";
            exportBtn.Enabled = !owner.IsAdaptationExportBusy;
            var rExport = CreateSettingRow(
                Localization.T("diagnostics.export_evidence.title", "导出适配资料"),
                Localization.T("diagnostics.export_evidence.desc", "采集外设 HID 接口元数据（脱敏），用于提交未适配设备排障分析"),
                exportBtn, true);
            rExport.Name = "ExportAdaptationEvidenceRow";

            var r5 = CreateSettingRow(
                Localization.T("diagnostics.compat.title", "查看兼容设备清单"),
                Localization.T("diagnostics.compat.desc", "在浏览器打开项目支持的全部设备与验证等级说明"),
                CreateActionButton(Localization.T("diagnostics.compat.btn", "打开清单"), delegate {
                    openLink("https://github.com/wushuai0802/myfinder-device-battery/blob/main/docs/compatibility.md");
                }), true);

            card.Controls.Add(r5);
            card.Controls.Add(rExport);
            card.Controls.Add(r4);
            card.Controls.Add(r3);
            card.Controls.Add(r2);
            if (rTaskbar != null) card.Controls.Add(rTaskbar);
            card.Controls.Add(r1);

            var envHeading = CreateSectionHeading(Localization.T("diagnostics.env.heading", "运行环境与开源许可"), 16);
            var envCard = CreateCard(new Padding(16, 8, 16, 8));
            envCard.Dock = DockStyle.Top;
            string envSub = "版本 " + AppRuntime.Version +
                " · 开机启动：" + PopupPages.StartupState() +
                " · 配置：" + (DeviceSettings.UsingDefaults ? "读取失败（使用默认）" : "正常") +
                " · 诊断写入：" + owner.StorageHealthText;
            var verBadge = new ControlCenterBadge(AppRuntime.Version, palette, dark, subFont, ControlCenterBadgeTone.Muted, false, true, uiScale);
            var e1 = CreateSettingRow(Localization.T("diagnostics.env.title", "运行环境"), envSub, verBadge, false);
            e1.Name = "DiagnosticsEnvRow";

            var sourceBtn = CreateActionButton(Localization.T("diagnostics.license.btn", "查看源码"), delegate {
                openLink("https://github.com/wushuai0802/myfinder-device-battery");
            });
            sourceBtn.Name = "DiagnosticsSourceButton";
            var e2 = CreateSettingRow(Localization.T("diagnostics.license.title", "开源许可与源码"), "AGPL-3.0-only · 按现状提供（无担保）· github.com/wushuai0802/myfinder-device-battery", sourceBtn, true);
            e2.Name = "DiagnosticsLicenseRow";

            envCard.Controls.Add(e2);
            envCard.Controls.Add(e1);

            var supportHeading = CreateSectionHeading(Localization.T("diagnostics.support.heading", "支持项目"), 16);
            var supportCard = BuildSupportCard();

            root.Controls.Add(supportCard);
            root.Controls.Add(supportHeading);
            root.Controls.Add(envCard);
            root.Controls.Add(envHeading);
            root.Controls.Add(card);
            root.Controls.SetChildIndex(supportCard, 0);
            root.Controls.SetChildIndex(supportHeading, 1);
            root.Controls.SetChildIndex(envCard, 2);
            root.Controls.SetChildIndex(envHeading, 3);
            root.Controls.SetChildIndex(card, 4);
            return root;
        }

        Control BuildSupportCard() {
            if (supportAssets != null) {
                supportAssets.Dispose();
                supportAssets = null;
            }
            supportAssets = SupportAssetsLoaderOverride != null
                ? SupportAssetsLoaderOverride()
                : SupportDonationAssets.LoadEmbedded();
            var cfg = supportAssets != null && supportAssets.Config != null
                ? supportAssets.Config
                : new SupportDonationConfig {
                    Schema = 1,
                    Title = SupportDonationAssets.DefaultTitle,
                    Description = SupportDonationAssets.DefaultDescription,
                    WeChatLabel = SupportDonationAssets.DefaultWeChatLabel,
                    AlipayLabel = SupportDonationAssets.DefaultAlipayLabel
                };

            var supportCard = CreateCard(new Padding(16, 14, 16, 14));
            supportCard.Name = "SupportDonationCard";
            supportCard.Dock = DockStyle.Top;
            supportCard.AutoSize = true;
            supportCard.AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var inner = new TableLayoutPanel {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 0,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var titleLbl = new Label {
                Name = "SupportDonationTitle",
                Text = String.IsNullOrWhiteSpace(cfg.Title) ? SupportDonationAssets.DefaultTitle : cfg.Title,
                Font = boldFont,
                ForeColor = palette.Foreground,
                BackColor = Color.Transparent,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, S(4))
            };
            inner.RowCount++;
            inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inner.Controls.Add(titleLbl, 0, inner.RowCount - 1);

            var pref = DeviceSettings.Current;
            var activeBadge = SupporterBadgeVerifier.ResolveActive(pref);

            var descLbl = new Label {
                Name = "SupportDonationDesc",
                Text = String.IsNullOrWhiteSpace(cfg.Description) ? SupportDonationAssets.DefaultDescription : cfg.Description,
                Font = subFont,
                ForeColor = palette.Muted,
                BackColor = Color.Transparent,
                AutoSize = true,
                MaximumSize = new Size(S(680), 0),
                Margin = new Padding(0, 0, 0, S(10))
            };
            inner.RowCount++;
            inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inner.Controls.Add(descLbl, 0, inner.RowCount - 1);

            if (activeBadge != null) {
                Color badgeAccent = VisualDesign.HighContrast ? palette.Accent : activeBadge.AccentColor(dark);
                Color bannerTone = (!VisualDesign.HighContrast && activeBadge.IsFounder)
                    ? (dark ? Color.FromArgb(245, 196, 81) : Color.FromArgb(196, 132, 18))
                    : badgeAccent;
                Color bannerFill = VisualDesign.HighContrast ? palette.Selected : ThemePalette.Blend(palette.Card, bannerTone, activeBadge.IsFounder ? (dark ? 26 : 18) : (dark ? 22 : 14));
                Color bannerBorder = VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(activeBadge.IsFounder ? (dark ? 155 : 125) : (dark ? 110 : 88), bannerTone);
                float bannerBorderWidth = (!VisualDesign.HighContrast && activeBadge.IsFounder) ? 1.2f : 1f;
                Color bannerCardHost = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
                bool bannerDark = dark;
                var banner = new BufferedPanel {
                    Name = "SupportSupporterBanner",
                    BackColor = bannerFill,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Margin = new Padding(0, 0, 0, S(12)),
                    Padding = Sp(12, 8, 12, 8)
                };
                banner.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(bannerCardHost);
                    float cs = ControlCenterTokens.ScaleFor(banner, uiScale);
                    var st = g.Save();
                    g.ScaleTransform(cs, cs);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, banner.Width / cs - 1f), Math.Max(4f, banner.Height / cs - 1f));
                        CompactRenderer.Fill(g, rect, bannerFill, 8f);
                        using (var p = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 8f))
                        using (var pen = new Pen(bannerBorder, bannerBorderWidth)) {
                            g.DrawPath(pen, p);
                        }
                    } finally {
                        g.Restore(st);
                    }
                };
                var bannerLbl = new Label {
                    Name = "SupportSupporterBannerLabel",
                    Location = new Point(S(12), S(8)),
                    Text = activeBadge.BannerText,
                    Font = subBoldFont,
                    ForeColor = VisualDesign.HighContrast ? palette.SelectedForeground : palette.Foreground,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    MaximumSize = new Size(S(640), 0),
                    Margin = Padding.Empty
                };
                banner.Controls.Add(bannerLbl);
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(banner, 0, inner.RowCount - 1);
            }

            if (supportAssets != null && supportAssets.IsConfigured) {
                var payeeLbl = new Label {
                    Name = "SupportDonationPayeeHint",
                    Text = cfg.PayeeHint,
                    Font = subBoldFont,
                    ForeColor = palette.Foreground,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    MaximumSize = new Size(S(680), 0),
                    Margin = new Padding(0, 0, 0, S(12))
                };
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(payeeLbl, 0, inner.RowCount - 1);

                var qrRow = new FlowLayoutPanel {
                    Name = "SupportQrRow",
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                if (supportAssets.WeChatQr != null) {
                    qrRow.Controls.Add(CreateSupportQrTile(
                        "SupportWeChatQrBox",
                        String.IsNullOrWhiteSpace(cfg.WeChatLabel) ? SupportDonationAssets.DefaultWeChatLabel : cfg.WeChatLabel,
                        "微信扫一扫",
                        Color.FromArgb(7, 193, 96),
                        supportAssets.WeChatQr));
                }
                if (supportAssets.AlipayQr != null) {
                    qrRow.Controls.Add(CreateSupportQrTile(
                        "SupportAlipayQrBox",
                        String.IsNullOrWhiteSpace(cfg.AlipayLabel) ? SupportDonationAssets.DefaultAlipayLabel : cfg.AlipayLabel,
                        "支付宝扫一扫",
                        Color.FromArgb(22, 119, 255),
                        supportAssets.AlipayQr));
                }
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(qrRow, 0, inner.RowCount - 1);
            } else {
                var pendingLbl = new Label {
                    Name = "SupportDonationPending",
                    Text = "赞赏二维码暂未配置（维护者放入收款码并重新构建后将在此显示）",
                    Font = subFont,
                    ForeColor = palette.Muted,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    MaximumSize = new Size(S(680), 0),
                    Margin = Padding.Empty
                };
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(pendingLbl, 0, inner.RowCount - 1);
            }

            if (activeBadge != null) {
                var badgePanel = new TableLayoutPanel {
                    Name = "SupportSupporterControls",
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    ColumnCount = 1,
                    RowCount = 2,
                    BackColor = Color.Transparent,
                    Margin = Sp(0, 12, 0, 0),
                    Padding = Padding.Empty
                };
                badgePanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                badgePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                badgePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

                var styleRow = new FlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                var styleLabel = new Label {
                    Text = "勋章样式：",
                    Font = subFont,
                    ForeColor = palette.Muted,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    Margin = Sp(0, 6, 6, 4)
                };
                styleRow.Controls.Add(styleLabel);
                for (int i = 0; i < SupporterBadgeVerifier.AllStyles.Length; i++) {
                    string styleId = SupporterBadgeVerifier.AllStyles[i];
                    styleRow.Controls.Add(CreateSupporterStyleButton(styleId, String.Equals(activeBadge.BadgeStyle, styleId, StringComparison.Ordinal)));
                }
                badgePanel.Controls.Add(styleRow, 0, 0);

                var actionRow = new FlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Sp(0, 8, 0, 0),
                    Padding = Padding.Empty
                };
                var showRailToggle = new ControlCenterToggle(palette, dark, uiScale) {
                    Name = "ShowSupporterBadgeToggle",
                    Checked = pref == null || !pref.HideSupporterBadge,
                    Margin = Sp(0, 3, 6, 0)
                };
                showRailToggle.Toggled += delegate {
                    UpdatePreference(delegate(AudioBindings p) { p.HideSupporterBadge = !showRailToggle.Checked; });
                };
                var showRailLbl = new Label {
                    Text = "侧栏显示勋章",
                    Font = subFont,
                    ForeColor = palette.Foreground,
                    BackColor = Color.Transparent,
                    AutoSize = true,
                    Margin = Sp(0, 6, 16, 0)
                };
                var changeTokenBtn = CreateActionButton("更换感谢码", delegate { OpenSupporterTokenDialog(); });
                changeTokenBtn.Name = "ActivateSupporterTokenButton";
                changeTokenBtn.Margin = Sp(0, 0, 8, 0);
                var clearTokenBtn = CreateActionButton("清除勋章", delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        p.SupporterToken = null;
                        p.SupporterBadgeStyle = null;
                        p.HideSupporterBadge = false;
                    });
                    SyncSupporterRail();
                    ShowNotice("已清除支持者感谢码");
                });
                clearTokenBtn.Name = "ClearSupporterTokenButton";
                clearTokenBtn.Margin = Padding.Empty;
                actionRow.Controls.AddRange(new Control[] { showRailToggle, showRailLbl, changeTokenBtn, clearTokenBtn });
                badgePanel.Controls.Add(actionRow, 0, 1);

                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(badgePanel, 0, inner.RowCount - 1);
            } else {
                var activateRow = new FlowLayoutPanel {
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    BackColor = Color.Transparent,
                    Margin = Sp(0, 12, 0, 0),
                    Padding = Padding.Empty
                };
                var activateBtn = CreateActionButton("已有感谢码？点此激活支持者勋章", delegate { OpenSupporterTokenDialog(); });
                activateBtn.Name = "ActivateSupporterTokenButton";
                activateBtn.Margin = Padding.Empty;
                activateRow.Controls.Add(activateBtn);
                inner.RowCount++;
                inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                inner.Controls.Add(activateRow, 0, inner.RowCount - 1);
            }

            supportCard.Controls.Add(inner);
            return supportCard;
        }

        Control CreateSupporterStyleButton(string styleId, bool selected) {
            var btn = CreateActionButton(SupporterBadgeVerifier.LabelForStyle(styleId), delegate {
                UpdatePreference(delegate(AudioBindings p) { p.SupporterBadgeStyle = styleId; });
                ShowNotice("已切换支持者勋章样式：" + SupporterBadgeVerifier.LabelForStyle(styleId));
            }, false, selected);
            btn.Name = "SupporterStyle_" + styleId;
            btn.Margin = Sp(0, 0, 6, 4);
            return btn;
        }

        Control CreateSupportQrTile(string boxName, string labelText, string scanHintText, Color brandAccent, Image qrImage) {
            Color surfaceColor = VisualDesign.HighContrast ? SystemColors.Window : palette.RaisedSurface;
            Color cardHostColor = VisualDesign.HighContrast ? SystemColors.Window : palette.Card;
            float scale = uiScale;
            bool isDark = dark;
            ThemePalette pal = palette;

            int padX = S(14), padTop = S(14), padBot = S(12);
            var tileCard = new BufferedPanel {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = surfaceColor,
                Padding = new Padding(padX, padTop, padX, padBot),
                Margin = Sp(0, 0, 14, 6)
            };
            tileCard.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(cardHostColor);
                float cs = ControlCenterTokens.ScaleFor(tileCard, scale);
                var st = g.Save();
                g.ScaleTransform(cs, cs);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float lw = tileCard.Width / cs, lh = tileCard.Height / cs;
                    var rect = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    float radius = 12f;
                    CompactRenderer.Fill(g, rect, surfaceColor, radius);

                    if (!VisualDesign.HighContrast) {
                        using (var accentRim = new Pen(Color.FromArgb(isDark ? 68 : 48, brandAccent), 1f)) {
                            g.DrawLine(accentRim, rect.Left + radius, rect.Top + 1f, rect.Right - radius, rect.Top + 1f);
                        }
                    }

                    using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius)) {
                        if (VisualDesign.HighContrast || rect.Height < 8f) {
                            using (var pen = new Pen(pal.Foreground, 1f)) g.DrawPath(pen, path);
                        } else {
                            Color topBorder = ThemePalette.Blend(pal.Border, brandAccent, isDark ? 28 : 32);
                            if (isDark) topBorder = ThemePalette.Blend(topBorder, Color.White, 16);
                            Color botBorder = Color.FromArgb(isDark ? 155 : 120, pal.Border);
                            using (var grad = new LinearGradientBrush(rect, topBorder, botBorder, LinearGradientMode.Vertical))
                            using (var pen = new Pen(grad, 1f)) {
                                g.DrawPath(pen, path);
                            }
                        }
                    }
                } finally {
                    g.Restore(st);
                }
            };

            var tile = new TableLayoutPanel {
                Location = new Point(padX, padTop),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            tile.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tile.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            int plateSize = S(164);
            int boxSize = S(148);
            int innerPad = Math.Max(2, (plateSize - boxSize) / 2);
            var whiteWrap = new BufferedPanel {
                BackColor = Color.White,
                Size = new Size(plateSize, plateSize),
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            whiteWrap.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(surfaceColor);
                float cs = ControlCenterTokens.ScaleFor(whiteWrap, scale);
                var st = g.Save();
                g.ScaleTransform(cs, cs);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float lw = whiteWrap.Width / cs, lh = whiteWrap.Height / cs;
                    var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, lw - 1f), Math.Max(4f, lh - 1f));
                    float plateRadius = 10f;
                    CompactRenderer.Fill(g, rect, Color.White, plateRadius);
                    Color outline = VisualDesign.HighContrast
                        ? pal.Foreground
                        : Color.FromArgb(isDark ? 45 : 28, 0, 0, 0);
                    using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, plateRadius))
                    using (var pen = new Pen(outline, 1f)) {
                        g.DrawPath(pen, path);
                    }
                } finally {
                    g.Restore(st);
                }
            };
            var box = new PictureBox {
                Name = boxName,
                Image = qrImage,
                Location = new Point(innerPad, innerPad),
                Size = new Size(boxSize, boxSize),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White,
                Margin = Padding.Empty
            };
            whiteWrap.Controls.Add(box);

            var brandRow = new FlowLayoutPanel {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Anchor = AnchorStyles.None,
                Margin = Sp(0, 8, 0, 0),
                Padding = Padding.Empty
            };
            var brandDot = new BufferedPanel {
                Size = new Size(S(10), S(14)),
                BackColor = surfaceColor,
                Margin = Sp(0, 1, 5, 0)
            };
            brandDot.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(surfaceColor);
                float cs = ControlCenterTokens.ScaleFor(brandDot, scale);
                var st = g.Save();
                g.ScaleTransform(cs, cs);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var brush = new SolidBrush(VisualDesign.HighContrast ? pal.Accent : brandAccent)) {
                        g.FillEllipse(brush, 1f, 3f, 8f, 8f);
                    }
                } finally {
                    g.Restore(st);
                }
            };
            var caption = new Label {
                Text = labelText,
                Font = subBoldFont,
                ForeColor = pal.Foreground,
                BackColor = Color.Transparent,
                AutoSize = true,
                Margin = Padding.Empty
            };
            brandRow.Controls.Add(brandDot);
            brandRow.Controls.Add(caption);

            var scanHint = new Label {
                Text = scanHintText,
                Font = subFont,
                ForeColor = ControlCenterTokens.SecondaryText(pal, isDark),
                BackColor = Color.Transparent,
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Margin = Sp(0, 2, 0, 0)
            };

            tile.Controls.Add(whiteWrap, 0, 0);
            tile.Controls.Add(brandRow, 0, 1);
            tile.Controls.Add(scanHint, 0, 2);
            tileCard.Controls.Add(tile);
            return tileCard;
        }

        // ==================== PAGE 6: SETTINGS ====================
        Control BuildSettingsPage() {
            var headerCheckUpdateBtn = CreateActionButton(
                owner.UpdateAvailable
                    ? Localization.T("settings.update.view_new_btn", "查看新版本")
                    : Localization.T("settings.update.check_btn", "检查更新"),
                delegate {
                    if (owner.UpdateAvailable) {
                        owner.OpenUpdate();
                    } else {
                        owner.CheckUpdates();
                        ShowNotice(Localization.T("settings.update.checking_notice", "正在检查软件更新…"));
                    }
                }, false, owner.UpdateAvailable);
            headerCheckUpdateBtn.Name = "SettingsHeaderCheckUpdateButton";
            var root = CreatePageRoot(
                Localization.T("settings.title", "设置"),
                Localization.T("settings.subtitle", "管理后台同步节奏、自动识别与更新策略，以及本机只读开放接口"),
                headerCheckUpdateBtn);
            var pref = DeviceSettings.Current;

            // Group 1: General & Devices
            var generalCard = CreateCard(new Padding(16, 8, 16, 8));
            generalCard.Dock = DockStyle.Top;
            var genRows = new List<Control>();

            string startupState = StartupDiagnostics.Describe();
            string startupWarn = StartupDiagnostics.DescribeWarning();
            bool startupEnabled = startupState == "已启用";
            string startupSub = startupState == "已启用"
                ? (!String.IsNullOrEmpty(startupWarn) ? startupWarn : "当前：已启用 · 开机后自动在托盘静默运行")
                : startupState == "Windows 已禁用"
                    ? "当前：Windows 已禁用 · 请在任务管理器「启动应用」中重新启用"
                    : startupState == "目标失效"
                        ? "当前：目标失效（路径已变更）· 重新开启可自动修复指向当前程序"
                        : startupState == "未设置"
                            ? "当前：未设置 · 开启后将在 Windows 启动目录创建快捷方式"
                            : "当前：无法确认 · 点击切换可尝试重新写入启动快捷方式";
            var autoStartToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = startupEnabled };
            autoStartToggle.Name = "AutoStartToggle";
            autoStartToggle.Toggled += delegate {
                string nextState, msg;
                StartupDiagnostics.TrySetEnabled(autoStartToggle.Checked, out nextState, out msg);
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AutoStartInitialized = true; });
                ShowNotice(msg);
                RebuildCurrentPage();
            };
            var autoStartRow = CreateSettingRow(Localization.T("settings.autostart.title", "开机自启"), startupSub, autoStartToggle, false);
            autoStartRow.Name = "AutoStartSettingRow";
            genRows.Add(autoStartRow);

            var probeToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.AutoDetectMoreDevices, Enabled = !owner.IsProbeToggleBusy };
            probeToggle.Toggled += delegate {
                if (owner.IsProbeToggleBusy) return;
                bool next = probeToggle.Checked;
                var p = DeviceSettings.Current;
                p.AutoDetectMoreDevices = next;
                try { owner.SavePreferences(p); }
                catch (Exception) { probeToggle.Checked = !next; ShowNotice("设置未保存"); return; }
                owner.ConfigurationChanged(false);
                ShowNotice("正在重启读取组件…");
                owner.RestartGenericForProbeFamilies(next, delegate(bool ok, string notice) {
                    if (IsDisposed) return;
                    ShowNotice(ok ? (next ? "已开启，正在重新识别设备" : "已关闭，正在重新识别设备") : (notice ?? "已保存，读取组件暂未就绪"));
                    RebuildCurrentPage();
                });
            };
            genRows.Add(CreateSettingRow(
                Localization.T("settings.probe.title", "自动识别更多设备"),
                Localization.T("settings.probe.desc", "实验功能 · 只发送读取电量的查询；更改后将重启读取组件"),
                probeToggle, true));

            var dpiControlToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.DpiControlEnabled };
            dpiControlToggle.Name = "DpiControlToggle";
            dpiControlToggle.Toggled += delegate {
                bool next = dpiControlToggle.Checked;
                UpdatePreference(delegate(AudioBindings p) { p.DpiControlEnabled = next; });
                ShowNotice(next ? "已开启鼠标 DPI 切换" : "已关闭鼠标 DPI 切换，不再发送 DPI 修改指令");
            };
            var dpiControlRow = CreateSettingRow(
                Localization.T("settings.dpi.title", "悬浮卡显示并允许调节鼠标 DPI"),
                Localization.T("settings.dpi.desc", "关闭后隐藏悬浮卡、控制中心与桌面小组件中的 DPI 档位条，且不再向鼠标查询或发送 DPI 修改指令"),
                dpiControlToggle, true);
            dpiControlRow.Name = "DpiControlSettingRow";
            genRows.Add(dpiControlRow);

            var pinCardToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.PinHoverCardOnClick };
            pinCardToggle.Name = "PinHoverCardOnClickToggle";
            pinCardToggle.Toggled += delegate {
                bool next = pinCardToggle.Checked;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.PinHoverCardOnClick = next; });
                ShowNotice(next
                    ? Localization.T("settings.pin_card.notice_on", "已开启「点击固定悬浮卡」，点击托盘或任务栏打开后将固定显示")
                    : Localization.T("settings.pin_card.notice_off", "已关闭「点击固定悬浮卡」，恢复点击外部自动收起"));
            };
            var pinCardRow = CreateSettingRow(
                Localization.T("settings.pin_card.title", "点击固定悬浮卡 (Card on click)"),
                Localization.T("settings.pin_card.desc", "开启后，左键点击托盘或任务栏电量打开悬浮卡时将保持固定，不受鼠标移出或点击窗口外影响；再次点击或按 Esc 收起"),
                pinCardToggle, true);
            pinCardRow.Name = "PinHoverCardOnClickRow";
            genRows.Add(pinCardRow);

            var discoveredLangs = Localization.DiscoverLanguages();
            string activeLang = Localization.NormalizeLanguageCode(pref.Language);
            if (!discoveredLangs.Exists(delegate(string c) { return String.Equals(c, activeLang, StringComparison.OrdinalIgnoreCase); })) {
                discoveredLangs.Add(activeLang);
            }
            // Cap visible segmented pills to 4 (keeping zh-CN, en-US, active language, and first extra pack) so Settings row never overflows.
            var shownLangs = new List<string>();
            for (int li = 0; li < discoveredLangs.Count && shownLangs.Count < 4; li++) {
                shownLangs.Add(discoveredLangs[li]);
            }
            if (!shownLangs.Exists(delegate(string c) { return String.Equals(c, activeLang, StringComparison.OrdinalIgnoreCase); })) {
                if (shownLangs.Count >= 4) shownLangs[3] = activeLang;
                else shownLangs.Add(activeLang);
            }
            string[] langCodes = shownLangs.ToArray();
            string[] langLabels = new string[langCodes.Length];
            int langIdx = 0;
            for (int li = 0; li < langCodes.Length; li++) {
                langLabels[li] = Localization.DisplayNameForLanguage(langCodes[li]);
                if (String.Equals(langCodes[li], activeLang, StringComparison.OrdinalIgnoreCase)) langIdx = li;
            }
            var langSeg = CreateSegmentedChoices(langLabels, langIdx, delegate(int idx) {
                string chosen = langCodes[idx];
                Localization.SetLanguage(chosen);
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.Language = chosen; });
                Text = Localization.T("app.title", "MyFinder 控制中心");
                if (rail != null && !rail.IsDisposed) rail.RefreshLocalizedLabels();
                ShowNotice(Localization.Format("settings.language.switched", "界面语言已切换为：{0}", Localization.DisplayNameForLanguage(chosen)));
                RebuildCurrentPage();
            });
            langSeg.Name = "LanguageSelectorSegments";
            var langRow = CreateSettingRow(
                Localization.T("settings.language.title", "界面语言（外部语言包）"),
                Localization.T("settings.language.desc", "支持内置简体中文 / English，也可在用户数据目录 lang\\ 下放入自定义 .lang 文件即时生效"),
                langSeg, true);
            langRow.Name = "LanguageSettingRow";
            genRows.Add(langRow);

            var exportLangBtn = CreateActionButton(Localization.T("settings.language.export_btn", "生成自定义语言模板"), delegate {
                try {
                    string outPath = Localization.ExportCustomTemplate();
                    ShowNotice(Localization.Format("settings.language.exported", "已导出语言模板：{0}", outPath));
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("localization", "export_ui_err:" + ex.GetType().Name);
                    ShowNotice("导出失败：" + ex.Message);
                }
            });
            exportLangBtn.Name = "ExportLanguageTemplateButton";
            var exportLangRow = CreateSettingRow(
                Localization.T("settings.language.export_btn", "生成自定义语言模板"),
                Localization.T("settings.language.export_desc", "在用户配置目录导出 key = value 模板文件（custom-template.lang），修改并重命名即可扩展新语言"),
                exportLangBtn, true);
            exportLangRow.Name = "ExportLanguageTemplateRow";
            genRows.Add(exportLangRow);

            var stopped = owner.StoppedFamilyDevices;
            if (stopped.Count > 0) {
                foreach (var item in stopped) {
                    var target = item;
                    bool busy = owner.IsEnablingFamilyKey(target.MemoryKey);
                    var btn = CreateActionButton(busy ? "恢复中…" : "恢复读取", delegate {
                        owner.EnableFamilyDevice(target.MemoryKey, delegate(bool ok, string msg, bool empty) {
                            if (!IsDisposed) { ShowNotice(msg); RebuildCurrentPage(); }
                        });
                    });
                    btn.Enabled = !owner.IsFamilyOpBusy;
                    genRows.Add(CreateSettingRow("已停止读取：" + target.DisplayName, "点击右侧按钮恢复对此设备的电量查询", btn, true));
                }
            }

            var pauseFullscreenToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.PausePollingInFullscreen };
            pauseFullscreenToggle.Name = "PauseFullscreenPollingToggle";
            pauseFullscreenToggle.Toggled += delegate {
                bool next = pauseFullscreenToggle.Checked;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.PausePollingInFullscreen = next; });
                ShowNotice(next ? "已开启全屏游戏暂停主动轮询（退回桌面自动刷新）" : "已关闭全屏暂停轮询");
            };
            var pauseFullscreenRow = CreateSettingRow(
                Localization.T("settings.fullscreen_pause.title", "全屏游戏时暂停主动轮询"),
                Localization.T("settings.fullscreen_pause.desc", "全屏独占或无边框游戏期间暂停主动 HID 发包查询，避免高回报率鼠标微顿卡，退回桌面自动刷新"),
                pauseFullscreenToggle, true);
            pauseFullscreenRow.Name = "PauseFullscreenPollingRow";
            genRows.Add(pauseFullscreenRow);

            int bgIdx = pref.BackgroundSeconds == 60 ? 0 : pref.BackgroundSeconds == 120 ? 1 : 2;
            genRows.Add(CreateSettingRow(
                Localization.T("settings.bg_interval.title", "后台同步间隔"),
                Localization.T("settings.bg_interval.desc", "托盘面板收起时的后台轮询频率"),
                CreateSegmentedChoices(new[] {
                    Localization.T("settings.bg_interval.1m", "1 分钟"),
                    Localization.T("settings.bg_interval.2m", "2 分钟"),
                    Localization.T("settings.bg_interval.5m", "5 分钟")
                }, bgIdx, delegate(int idx) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.BackgroundSeconds = idx == 0 ? 60 : idx == 1 ? 120 : 300; });
                }), true));

            int estModeIdx = String.Equals(AudioBindings.NormalizeBatteryEstimateMode(pref.BatteryEstimateMode), BatteryEstimate.ModeActive, StringComparison.Ordinal) ? 1 : 0;
            var estModeSeg = CreateSegmentedChoices(new[] {
                Localization.T("settings.estimate.daily", "按日均习惯"),
                Localization.T("settings.estimate.active", "按连续使用")
            }, estModeIdx, delegate(int idx) {
                string nextMode = idx == 1 ? BatteryEstimate.ModeActive : BatteryEstimate.ModeDaily;
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.BatteryEstimateMode = nextMode; });
                ShowNotice(nextMode == BatteryEstimate.ModeDaily
                    ? "已切换为按日均耗电与使用习惯预估续航（样本不足 1 天时自动按连续使用估算）"
                    : "已切换为按活跃耗电速率预估连续使用时长");
            });
            estModeSeg.Name = "BatteryEstimateModeSegments";
            var estModeRow = CreateSettingRow(
                Localization.T("settings.estimate.title", "续航预估方式"),
                Localization.T("settings.estimate.desc", "按近 7 天日均耗电与使用时长估算还能用几天，或切换为按连续使用时长估算"),
                estModeSeg, true);
            estModeRow.Name = "BatteryEstimateModeRow";
            genRows.Add(estModeRow);

            var rememberToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.RememberReadings };
            rememberToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.RememberReadings = rememberToggle.Checked; });
            };
            genRows.Add(CreateSettingRow(
                Localization.T("settings.remember.title", "跨重启保留读数"),
                Localization.T("settings.remember.desc", "关闭保留不删除已有历史，需通过下方按钮单独清除"),
                rememberToggle, true));

            genRows.Add(CreateSettingRow(
                Localization.T("settings.clear_history.title", "清除历史读数"),
                Localization.T("settings.clear_history.desc", "清空本地缓存的上次电量记录"),
                CreateActionButton(Localization.T("settings.clear_history.btn", "清除"), delegate {
                    owner.ClearReadingHistory();
                    ShowNotice("正在清除历史读数…");
                }), true));
            for (int i = genRows.Count - 1; i >= 0; i--) generalCard.Controls.Add(genRows[i]);

            // Group 2: Audio & Volume Mixer
            var audioCard = CreateCard(new Padding(16, 8, 16, 8));
            audioCard.Dock = DockStyle.Top;
            audioCard.Name = "AudioBindingsCard";
            var audioRows = new List<Control>();
            var openMixerBtn = CreateActionButton(Localization.T("settings.audio.mixer_btn", "打开混音器"), delegate {
                owner.ShowVolumeMixerFromWidget();
            });
            openMixerBtn.Name = "AudioOpenVolumeMixerButton";
            var openMixerRow = CreateSettingRow(
                Localization.T("settings.audio.mixer_title", "应用音量混音器"),
                Localization.T("settings.audio.mixer_desc", "单独调节或静音当前输出设备上正在发声的应用"),
                openMixerBtn, false);
            openMixerRow.Name = "AudioVolumeMixerRow";
            audioRows.Add(openMixerRow);

            var captureDevs = AudioControl.ActiveCaptureDevices(owner.Audio);
            string curInputName = AudioControl.CurrentInputName(owner.Audio);
            string curInputId = AudioControl.CurrentInputId(owner.Audio);
            string inputBtnText = curInputName.Length > 18 ? curInputName.Substring(0, 17) + "…" : curInputName;
            Control inputPickBtn = null;
            inputPickBtn = CreateActionButton((captureDevs.Length > 0 ? inputBtnText : "未检测到") + " ▾", delegate {
                var freshCaps = AudioControl.ActiveCaptureDevices(owner.Audio);
                if (freshCaps.Length == 0) {
                    ShowNotice("未检测到可用的音频输入（麦克风）设备");
                    return;
                }
                string activeIn = AudioControl.CurrentInputId(owner.Audio);
                var menu = new ContextMenuStrip();
                for (int cIdx = 0; cIdx < freshCaps.Length; cIdx++) {
                    var cap = freshCaps[cIdx];
                    string capId = cap.Id;
                    string capName = String.IsNullOrWhiteSpace(cap.Name) ? "麦克风" : cap.Name;
                    var mi = new ToolStripMenuItem(capName) { Checked = AudioControl.SameId(activeIn, capId) };
                    mi.Click += delegate {
                        owner.SelectAudioInput(capId);
                        if (inputPickBtn != null && !inputPickBtn.IsDisposed) {
                            inputPickBtn.Text = (capName.Length > 18 ? capName.Substring(0, 17) + "…" : capName) + " ▾";
                        }
                        ShowNotice("已请求切换默认麦克风至「" + capName + "」");
                    };
                    menu.Items.Add(mi);
                }
                ThemedContextMenu.Apply(menu);
                menu.Closed += delegate {
                    if (!IsDisposed && IsHandleCreated) {
                        try { BeginInvoke((MethodInvoker)delegate { menu.Dispose(); }); return; }
                        catch (Exception ex) { SafeDiagnostic.Transition("cc_input_menu", "close_invoke:" + ex.GetType().Name); }
                    }
                    try { menu.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("cc_input_menu", "dispose:" + ex.GetType().Name); }
                };
                if (inputPickBtn != null && !inputPickBtn.IsDisposed) {
                    try { menu.Show(inputPickBtn, new Point(0, inputPickBtn.Height + 2)); }
                    catch (Exception ex) {
                        SafeDiagnostic.Transition("cc_input_menu", "show:" + ex.GetType().Name);
                        try { menu.Dispose(); } catch (Exception dEx) { SafeDiagnostic.Transition("cc_input_menu", "show_dispose:" + dEx.GetType().Name); }
                    }
                } else {
                    menu.Dispose();
                }
            });
            inputPickBtn.Name = "AudioDefaultInputButton";
            var defaultInputRow = CreateSettingRow(
                "默认音频输入（麦克风）",
                "一键切换 Windows 系统与通讯默认麦克风（如在耳机麦与桌面/有线麦之间切换）；托盘「音源与麦克风」页亦支持直切",
                inputPickBtn,
                true);
            defaultInputRow.Name = "AudioDefaultInputRow";
            audioRows.Add(defaultInputRow);

            string[] autoSwKeys = { "off", "connect", "connect_and_restore" };
            string[] autoSwLabels = { "关闭", "连入切耳机", "连入切换 · 断开切回" };
            var inlineMixerToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "AudioInlineMixerToggle", Checked = pref.InlineAppVolume };
            inlineMixerToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.InlineAppVolume = inlineMixerToggle.Checked; });
                if (inlineMixerToggle.Checked) owner.RefreshAudioSessions();
            };
            var inlineMixerRow = CreateSettingRow("在主面板常驻应用音量", "默认关闭；开启后在环形主面板底部直接显示最活跃的 2 个发声应用滑块，更多应用仍可进入完整混音器", inlineMixerToggle, true);
            inlineMixerRow.Name = "AudioInlineMixerRow";
            audioRows.Add(inlineMixerRow);

            var alwaysAudioToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "AlwaysShowAudioSwitchCardToggle", Checked = pref.AlwaysShowAudioSwitchCard };
            alwaysAudioToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AlwaysShowAudioSwitchCard = alwaysAudioToggle.Checked; });
            };
            var alwaysAudioRow = CreateSettingRow("主面板常驻扬声器/耳机切换", "开启后即使无线耳机离线或休眠，托盘主面板仍保留一键输出切换按钮", alwaysAudioToggle, true);
            alwaysAudioRow.Name = "AlwaysShowAudioSwitchCardRow";
            audioRows.Add(alwaysAudioRow);

            var hideVolumeToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "HideMainPanelVolumeToggle", Checked = pref.HideMainPanelVolume };
            hideVolumeToggle.Toggled += delegate {
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.HideMainPanelVolume = hideVolumeToggle.Checked; });
            };
            var hideVolumeRow = CreateSettingRow("主面板仅显示电量（隐藏音量模块）", "默认关闭；开启后托盘主面板仅显示外设电量，隐藏底部系统音量条与应用音量滑块，控制中心音频页与全局快捷键不受影响", hideVolumeToggle, true);
            hideVolumeRow.Name = "HideMainPanelVolumeRow";
            audioRows.Add(hideVolumeRow);

            int autoSwIdx = Math.Max(0, Array.IndexOf(autoSwKeys, AudioBindings.NormalizeAutoSwitchHeadsetAudio(pref.AutoSwitchHeadsetAudio)));
            var autoSwSeg = CreateSegmentedChoices(autoSwLabels, autoSwIdx, delegate(int idx) {
                string nextMode = autoSwKeys[idx];
                UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AutoSwitchHeadsetAudio = nextMode; });
                owner.ResetHeadsetAutoSwitchBaseline();
            });
            autoSwSeg.Name = "AudioAutoSwitchHeadsetSegments";
            var autoSwRow = CreateSettingRow("连接耳机自动切换音源", "默认关闭；开启后检测到无线/蓝牙耳机上线时自动切换默认输出，也可在断开后自动切回扬声器", autoSwSeg, true);
            autoSwRow.Name = "AudioAutoSwitchHeadsetRow";
            audioRows.Add(autoSwRow);

            var routeHeaderBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            var refreshAppsBtn = CreateActionButton("刷新发声应用", delegate {
                owner.RefreshAudioSessions();
                ShowNotice("正在扫描当前发声的应用…");
            }, false, false, "refresh");
            refreshAppsBtn.Name = "AudioAppRoutesRefreshButton";
            routeHeaderBtns.Controls.Add(refreshAppsBtn);
            if (pref.AppAudioRoutes != null && pref.AppAudioRoutes.Count > 0) {
                var clearRoutesBtn = CreateActionButton("清除已保存规则", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) { p.ClearAppAudioRoutes(); })) {
                        ShowNotice("已清空程序内保存的应用路由记录（正在运行的应用请在混音器切回默认）");
                    }
                });
                clearRoutesBtn.Name = "AudioAppRoutesClearButton";
                clearRoutesBtn.Margin = Sp(8, 0, 0, 0);
                routeHeaderBtns.Controls.Add(clearRoutesBtn);
            }
            var routeHeaderRow = CreateSettingRow(
                "应用独立输出路由",
                "可为游戏、音乐等程序分别指定耳机或扬声器输出（无需区分设备类型，任意声卡均可选）；托盘混音器亦支持一键切换",
                routeHeaderBtns,
                true);
            routeHeaderRow.Name = "AudioAppRoutesRow";
            audioRows.Add(routeHeaderRow);

            var activeRenderDevs = AppAudioPolicy.ActiveRenderDevices(owner.Audio);
            var activeSessionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (owner.Audio != null && owner.Audio.AppSessions != null && owner.Audio.AppSessions.Length > 0) {
                int shown = Math.Min(owner.Audio.AppSessions.Length, 12);
                for (int sIdx = 0; sIdx < shown; sIdx++) {
                    var sess = owner.Audio.AppSessions[sIdx];
                    if (sess == null || String.IsNullOrEmpty(sess.Key)) continue;
                    activeSessionKeys.Add(sess.Key);
                    string routedId = String.IsNullOrWhiteSpace(sess.RoutedEndpointId) ? null : sess.RoutedEndpointId.Trim();
                    string currentLabel = routedId == null
                        ? "跟随系统默认"
                        : AppAudioPolicy.ShortEndpointLabel(sess.EndpointName, routedId, owner.Audio);
                    string subText = routedId == null
                        ? ("当前播放：" + (String.IsNullOrWhiteSpace(sess.EndpointName) ? "系统默认输出" : sess.EndpointName))
                        : ("已独立指定输出：" + (String.IsNullOrWhiteSpace(sess.EndpointName) ? currentLabel : sess.EndpointName));
                    string capturedSrc = sess.EndpointId;
                    string capturedKey = sess.Key;
                    string capturedName = String.IsNullOrWhiteSpace(sess.DisplayName) ? "未知应用" : sess.DisplayName;
                    string capturedRouted = routedId;
                    Control pickBtn = null;
                    pickBtn = CreateActionButton(currentLabel + " ▾", delegate {
                        if (activeRenderDevs.Length == 0) {
                            ShowNotice("未检测到可用的音频输出设备");
                            return;
                        }
                        var menu = new ContextMenuStrip();
                        var defMi = new ToolStripMenuItem("跟随系统默认") { Checked = capturedRouted == null };
                        defMi.Click += delegate {
                            owner.SelectAppSessionOutput(capturedSrc, capturedKey, null);
                            ShowNotice("已请求恢复「" + capturedName + "」跟随系统默认输出");
                        };
                        menu.Items.Add(defMi);
                        menu.Items.Add(new ToolStripSeparator());
                        for (int dIdx = 0; dIdx < activeRenderDevs.Length; dIdx++) {
                            var rd = activeRenderDevs[dIdx];
                            string rdId = rd.Id;
                            string rdLabel = String.IsNullOrWhiteSpace(rd.Name) ? rdId : rd.Name;
                            if (owner.Audio != null && !String.IsNullOrEmpty(owner.Audio.HeadsetId) && AudioControl.SameId(owner.Audio.HeadsetId, rdId)) rdLabel += "（耳机）";
                            else if (owner.Audio != null && !String.IsNullOrEmpty(owner.Audio.SpeakerId) && AudioControl.SameId(owner.Audio.SpeakerId, rdId)) rdLabel += "（扬声器）";
                            bool sel = capturedRouted != null && AudioControl.SameId(capturedRouted, rdId);
                            var mi = new ToolStripMenuItem(rdLabel) { Checked = sel };
                            mi.Click += delegate {
                                owner.SelectAppSessionOutput(capturedSrc, capturedKey, rdId);
                                ShowNotice("已请求将「" + capturedName + "」输出切换至 " + rdLabel);
                            };
                            menu.Items.Add(mi);
                        }
                        ThemedContextMenu.Apply(menu);
                        menu.Closed += delegate {
                            if (!IsDisposed && IsHandleCreated) {
                                try { BeginInvoke((MethodInvoker)delegate { menu.Dispose(); }); return; }
                                catch (Exception ex) { SafeDiagnostic.Transition("cc_route_menu", "close_invoke:" + ex.GetType().Name); }
                            }
                            try { menu.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("cc_route_menu", "dispose:" + ex.GetType().Name); }
                        };
                        if (pickBtn != null && !pickBtn.IsDisposed) {
                            try { menu.Show(pickBtn, new Point(0, pickBtn.Height + 2)); }
                            catch (Exception ex) {
                                SafeDiagnostic.Transition("cc_route_menu", "show:" + ex.GetType().Name);
                                try { menu.Dispose(); } catch (Exception dex) { SafeDiagnostic.Transition("cc_route_menu", "dispose_err:" + dex.GetType().Name); }
                            }
                        } else {
                            menu.Dispose();
                        }
                    });
                    pickBtn.Name = "AudioAppRoutePickButton_" + sIdx;
                    var appRouteRow = CreateSettingRow("  " + capturedName, subText, pickBtn, true);
                    appRouteRow.Name = "AudioAppRouteItemRow_" + sIdx;
                    audioRows.Add(appRouteRow);
                }
            }
            if (pref.AppAudioRoutes != null && pref.AppAudioRoutes.Count > 0) {
                int savedShown = 0;
                foreach (var kv in pref.AppAudioRoutes) {
                    if (savedShown >= 8) break;
                    if (String.IsNullOrWhiteSpace(kv.Key) || activeSessionKeys.Contains(kv.Key)) continue;
                    string savedKey = kv.Key;
                    string epLabel = AppAudioPolicy.ShortEndpointLabel(null, kv.Value, owner.Audio);
                    string friendlyApp = savedKey;
                    if (friendlyApp.StartsWith("exe:", StringComparison.OrdinalIgnoreCase)) {
                        try { friendlyApp = Path.GetFileName(friendlyApp.Substring(4)); }
                        catch (ArgumentException ex) { SafeDiagnostic.Transition("app_audio_route", "fmt_exe:" + ex.GetType().Name); }
                    }
                    var rmBtn = CreateActionButton("移除记录", delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { p.SetAppAudioRoute(savedKey, null); })) {
                            ShowNotice("已移除「" + friendlyApp + "」的路由记录");
                        }
                    });
                    rmBtn.Name = "AudioAppRouteRemoveButton_" + savedShown;
                    var savedRow = CreateSettingRow("  " + friendlyApp, "当前未发声 · 上次指定：" + epLabel, rmBtn, true);
                    savedRow.Name = "AudioAppRouteSavedRow_" + savedShown;
                    audioRows.Add(savedRow);
                    savedShown++;
                }
            }

            var scopeKeys = new List<string> { null };
            var scopeLabels = new List<string> { "全局默认" };
            if (owner.WirelessDevices != null) {
                for (int i = 0; i < owner.WirelessDevices.Length; i++) {
                    var wd = owner.WirelessDevices[i];
                    if (wd != null && wd.Kind == "headset" && !String.IsNullOrEmpty(wd.Id) && !scopeKeys.Contains(wd.Id)) {
                        scopeKeys.Add(wd.Id);
                        string alias;
                        string dn = pref.DeviceAliases != null && pref.DeviceAliases.TryGetValue(wd.Id, out alias) && !String.IsNullOrWhiteSpace(alias) ? alias : wd.Name;
                        scopeLabels.Add(String.IsNullOrWhiteSpace(dn) ? wd.Id : dn);
                    }
                }
            }
            if (pref.AudioDeviceBindings != null) {
                foreach (var kv in pref.AudioDeviceBindings) {
                    if (!String.IsNullOrEmpty(kv.Key) && !scopeKeys.Contains(kv.Key)) {
                        scopeKeys.Add(kv.Key);
                        string alias;
                        string dn = pref.DeviceAliases != null && pref.DeviceAliases.TryGetValue(kv.Key, out alias) && !String.IsNullOrWhiteSpace(alias) ? alias : kv.Key;
                        scopeLabels.Add(dn);
                    }
                }
            }
            int activeScopeIdx = scopeKeys.IndexOf(audioBindingScopeKey);
            if (activeScopeIdx < 0) { audioBindingScopeKey = null; activeScopeIdx = 0; }
            if (scopeKeys.Count > 1) {
                var scopeSeg = CreateSegmentedChoices(scopeLabels.ToArray(), activeScopeIdx, delegate(int idx) {
                    audioBindingScopeKey = idx >= 0 && idx < scopeKeys.Count ? scopeKeys[idx] : null;
                    RebuildCurrentPage(true);
                });
                var scopeRow = CreateSettingRow("端点绑定作用域", "可为特定无线耳机配置独立的扬声器 / 耳机 / 麦克风按钮绑定", scopeSeg, true);
                scopeRow.Name = "AudioBindScopeRow";
                audioRows.Add(scopeRow);
            }
            var scopedAudioPref = audioBindingScopeKey == null ? pref : DeviceSettings.ForAudioDevice(audioBindingScopeKey);
            audioRows.Add(CreateAudioBindingRow("扬声器按钮", "speaker", scopedAudioPref.SpeakerEndpointId, "AudioBindSpeakerRow", "AudioBindSpeakerButton", true, audioBindingScopeKey));
            audioRows.Add(CreateAudioBindingRow("耳机按钮", "headset", scopedAudioPref.HeadsetEndpointId, "AudioBindHeadsetRow", "AudioBindHeadsetButton", true, audioBindingScopeKey));
            audioRows.Add(CreateAudioBindingRow("麦克风按钮", "microphone", scopedAudioPref.MicrophoneEndpointId, "AudioBindMicrophoneRow", "AudioBindMicrophoneButton", true, audioBindingScopeKey));
            var hotkeys = pref.AudioHotkeys ?? new AudioHotkeySettings();
            audioRows.Add(CreateAudioHotkeyRow("切换扬声器 / 耳机快捷键", "在扬声器与耳机之间来回切换默认音频输出", "toggle", hotkeys.ToggleOutput, "AudioHotkeyToggleRow", "AudioHotkeyToggleButton", true));
            audioRows.Add(CreateAudioHotkeyRow("切换至扬声器快捷键", "单独一键将默认音频输出切换至扬声器", "speaker", hotkeys.SwitchSpeaker, "AudioHotkeySpeakerRow", "AudioHotkeySpeakerButton", true));
            audioRows.Add(CreateAudioHotkeyRow("切换至耳机快捷键", "单独一键将默认音频输出切换至耳机", "headset", hotkeys.SwitchHeadset, "AudioHotkeyHeadsetRow", "AudioHotkeyHeadsetButton", true));

            var audioActBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            var refreshAudioBtn = CreateActionButton("刷新列表", delegate {
                owner.RefreshAudioDevices();
                ShowNotice("正在刷新系统音频设备列表…");
            }, false, false, "refresh");
            refreshAudioBtn.Name = "AudioRefreshButton";
            refreshAudioBtn.Margin = Sp(0, 0, 8, 0);
            var resetAudioBtn = CreateActionButton(audioBindingScopeKey == null ? "恢复自动识别" : "清除此耳机绑定", delegate {
                string scope = audioBindingScopeKey;
                UpdatePreference(delegate(AudioBindings p) {
                    if (String.IsNullOrEmpty(scope)) {
                        p.SpeakerEndpointId = null;
                        p.HeadsetEndpointId = null;
                        p.MicrophoneEndpointId = null;
                    } else if (p.AudioDeviceBindings != null) {
                        p.AudioDeviceBindings.Remove(scope);
                    }
                }, true);
                ShowNotice(String.IsNullOrEmpty(scope) ? "已恢复默认音源自动识别" : "已清除该耳机的独立端点绑定");
            });
            resetAudioBtn.Name = "AudioResetBindingsButton";
            resetAudioBtn.Margin = Padding.Empty;
            audioActBtns.Controls.Add(refreshAudioBtn);
            audioActBtns.Controls.Add(resetAudioBtn);
            audioActBtns.PerformLayout();
            var abSize = audioActBtns.GetPreferredSize(Size.Empty);
            audioActBtns.Size = new Size(Math.Max(S(160), abSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), abSize.Height));
            var audioActRow = CreateSettingRow("音频设备列表与默认绑定", "插拔声卡或耳机后可刷新列表，或一键清除手动绑定", audioActBtns, true);
            audioActRow.Name = "AudioBindActionsRow";
            audioRows.Add(audioActRow);
            for (int i = audioRows.Count - 1; i >= 0; i--) audioCard.Controls.Add(audioRows[i]);

            // Group 3: Updates & Local API
            var extCard = CreateCard(new Padding(16, 8, 16, 8));
            extCard.Dock = DockStyle.Top;
            var extRows = new List<Control>();

            bool offerCloudMirrors = owner.ShouldOfferUpdateCloudMirrors;
            string updateSub = "当前版本 " + AppRuntime.Version + " · " + owner.UpdateStatus +
                (!String.IsNullOrEmpty(owner.UpdateFailure) ? "（上次失败：" + owner.UpdateFailure + "）" : "") +
                (offerCloudMirrors ? " · 可直接点击「网盘下载」获取" : "");
            var checkUpdateBtn = CreateActionButton(
                owner.UpdateAvailable
                    ? Localization.T("settings.update.view_new_btn", "查看新版本")
                    : Localization.T("settings.update.check_btn", "检查更新"),
                delegate {
                    if (owner.UpdateAvailable) {
                        owner.OpenUpdate();
                    } else {
                        owner.CheckUpdates();
                        ShowNotice(Localization.T("settings.update.checking_notice", "正在检查软件更新…"));
                    }
                }, false, owner.UpdateAvailable);
            checkUpdateBtn.Name = "CheckUpdatesButton";
            Control updateRightCtrl = checkUpdateBtn;
            if (offerCloudMirrors) {
                var updateActions = new FlowLayoutPanel {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    WrapContents = false,
                    FlowDirection = FlowDirection.LeftToRight,
                    BackColor = Color.Transparent,
                    Margin = Padding.Empty,
                    Padding = Padding.Empty
                };
                Control cloudMirrorBtn = null;
                cloudMirrorBtn = CreateActionButton("网盘下载", delegate {
                    UpdateCloudMirrorMenu.Show(cloudMirrorBtn, delegate(string url) {
                        try {
                            if (openLink != null) openLink(url);
                            else ControlCenterTokens.SafeOpenWebUrl(url);
                        } catch (Exception ex) {
                            SafeDiagnostic.Transition("updates", "cc_cloud_mirror_open_failed:" + ex.GetType().Name);
                            ShowNotice("无法打开网盘链接，请稍后再试。");
                        }
                    }, owner.UpdateCloudMirrorsList, delegate(string code) {
                        UpdateCloudMirrorMenu.CopyExtractCodeSafely(code);
                        ShowNotice("已复制百度网盘提取码（" + code + "），正在打开网盘…");
                    });
                }, false, false);
                cloudMirrorBtn.Name = "CloudMirrorDownloadButton";
                cloudMirrorBtn.Margin = new Padding(0, 0, S(8), 0);
                checkUpdateBtn.Margin = Padding.Empty;
                updateActions.Controls.Add(cloudMirrorBtn);
                updateActions.Controls.Add(checkUpdateBtn);
                updateRightCtrl = updateActions;
            }
            var updateStatusRow = CreateSettingRow(Localization.T("settings.update.status_title", "软件版本与更新"), updateSub, updateRightCtrl, false);
            updateStatusRow.Name = "SoftwareUpdateStatusRow";
            extRows.Add(updateStatusRow);

            var autoUpdate = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.AutoCheckUpdates };
            autoUpdate.Toggled += delegate { UpdatePreferenceInPlace(delegate(AudioBindings p) { p.AutoCheckUpdates = autoUpdate.Checked; }); };
            extRows.Add(CreateSettingRow(
                Localization.T("settings.update.auto_title", "自动检查更新"),
                Localization.T("settings.update.auto_desc", "定期检查签名版本清单（通过夸克 / 百度 / UC 网盘直连下载）"),
                autoUpdate, true));

            var badgeToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.ShowUpdateBadge };
            badgeToggle.Toggled += delegate { UpdatePreferenceInPlace(delegate(AudioBindings p) { p.ShowUpdateBadge = badgeToggle.Checked; }); };
            extRows.Add(CreateSettingRow(Localization.T("settings.update.badge_title", "托盘图标显示更新角标"), null, badgeToggle, true));

            var betaToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.IncludeBetaUpdates };
            betaToggle.Name = "IncludeBetaUpdatesToggle";
            betaToggle.Toggled += delegate { UpdatePreferenceInPlace(delegate(AudioBindings p) { p.IncludeBetaUpdates = betaToggle.Checked; }); };
            var betaRow = CreateSettingRow(
                Localization.T("settings.update.beta_title", "包含测试版更新"),
                Localization.T("settings.update.beta_desc", "开启后「检查更新」会包含 1.4 测试版（Beta）新设备与功能更新"),
                betaToggle, true);
            betaRow.Name = "IncludeBetaUpdatesRow";
            extRows.Add(betaRow);

            string currentInstallDir = owner.CurrentInstallDirectory ?? "";
            bool stableInstall = owner.IsStableInstalled;
            string pendingInstallDir = pref.UpdateInstallDirectory;
            bool hasPendingMigration = stableInstall && !String.IsNullOrWhiteSpace(pendingInstallDir) && !UpdateInstallPaths.IsSameDirectory(pendingInstallDir, currentInstallDir);
            string installSubtitle = hasPendingMigration
                ? ((owner.UseCloudMirrorUpdates ? "下次运行「一键安装自启.bat」将迁移至：" : "下次自动更新迁移至：") + pendingInstallDir + "（当前：" + currentInstallDir + "）")
                : stableInstall
                    ? (owner.UseCloudMirrorUpdates
                        ? "当前：" + currentInstallDir + "（更新请下载网盘完整文件夹并运行「一键安装自启.bat」覆盖）"
                        : "当前：" + currentInstallDir + "（自动更新默认沿用此目录）")
                    : (owner.UseCloudMirrorUpdates
                        ? "当前：" + currentInstallDir + "（绿色模式 · 更新请从网盘下载新版文件夹使用或安装）"
                        : "当前：" + currentInstallDir + "（绿色模式 · 自动更新将打开发布页）");
            var installBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            var openDirBtn = CreateActionButton(Localization.T("settings.install.open_btn", "打开目录"), delegate {
                try {
                    if (!String.IsNullOrWhiteSpace(currentInstallDir) && Directory.Exists(currentInstallDir)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(currentInstallDir) { UseShellExecute = true });
                    } else {
                        ShowNotice("当前安装目录不存在");
                    }
                } catch (Exception) {
                    ShowNotice("无法打开安装目录");
                }
            });
            openDirBtn.Name = "OpenInstallDirectoryButton";
            openDirBtn.Margin = Sp(0, 0, 8, 0);
            installBtns.Controls.Add(openDirBtn);
            if (stableInstall) {
                var changeDirBtn = CreateActionButton(Localization.T("settings.install.change_btn", "更改目录"), delegate {
                    string initial = hasPendingMigration ? pendingInstallDir : currentInstallDir;
                    string chosen = null;
                    if (BrowseInstallDirectory != null) {
                        chosen = BrowseInstallDirectory(initial);
                    } else {
                        using (var browser = new FolderBrowserDialog { Description = "选择下次自动更新的安装目录（请选择空目录或新建独立文件夹）", ShowNewFolderButton = true }) {
                            if (!String.IsNullOrWhiteSpace(initial) && Directory.Exists(initial)) browser.SelectedPath = initial;
                            else if (!String.IsNullOrWhiteSpace(currentInstallDir) && Directory.Exists(currentInstallDir)) browser.SelectedPath = currentInstallDir;
                            if (browser.ShowDialog(this) == DialogResult.OK) chosen = browser.SelectedPath;
                        }
                    }
                    if (String.IsNullOrWhiteSpace(chosen)) return;
                    string normalized, err;
                    if (!owner.TryValidateInstallDirectory(chosen, out normalized, out err)) {
                        ShowNotice(err);
                        return;
                    }
                    bool sameAsCurrent = UpdateInstallPaths.IsSameDirectory(normalized, currentInstallDir);
                    UpdatePreference(delegate(AudioBindings p) { p.UpdateInstallDirectory = sameAsCurrent ? null : normalized; });
                    ShowNotice(sameAsCurrent
                        ? "已恢复沿用当前安装目录"
                        : ((owner.UseCloudMirrorUpdates ? "已保存，下次运行「一键安装自启.bat」将迁移至：" : "已保存，下次自动更新将迁移至：") + normalized));
                });
                changeDirBtn.Name = "ChangeInstallDirectoryButton";
                changeDirBtn.Margin = Sp(0, 0, hasPendingMigration ? 8 : 0, 0);
                installBtns.Controls.Add(changeDirBtn);
                if (hasPendingMigration) {
                    var resetDirBtn = CreateActionButton(Localization.T("settings.install.reset_btn", "恢复当前"), delegate {
                        UpdatePreference(delegate(AudioBindings p) { p.UpdateInstallDirectory = null; });
                        ShowNotice("已取消迁移，将继续沿用当前安装目录");
                    });
                    resetDirBtn.Name = "ResetInstallDirectoryButton";
                    resetDirBtn.Margin = Padding.Empty;
                    installBtns.Controls.Add(resetDirBtn);
                }
            }
            installBtns.PerformLayout();
            var prefSize = installBtns.GetPreferredSize(Size.Empty);
            installBtns.Size = new Size(Math.Max(S(100), prefSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), prefSize.Height));
            var installRow = CreateSettingRow(Localization.T("settings.install.title", "安装位置"), installSubtitle, installBtns, true, true);
            installRow.Name = "InstallLocationSettingRow";
            string tipText = hasPendingMigration
                ? "当前安装目录：" + currentInstallDir + "\r\n下次自动更新迁移目标：" + pendingInstallDir
                : "当前安装目录：" + currentInstallDir;
            installTip.SetToolTip(installRow, tipText);
            foreach (Control child in installRow.Controls) {
                if (child is Label) installTip.SetToolTip(child, tipText);
            }
            extRows.Add(installRow);

            var replyToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.CheckFeedbackReplies };
            replyToggle.Toggled += delegate { UpdatePreferenceInPlace(delegate(AudioBindings p) { p.CheckFeedbackReplies = replyToggle.Checked; }); };
            extRows.Add(CreateSettingRow(Localization.T("settings.feedback_replies.title", "自动检查反馈回复"), null, replyToggle, true));

            var apiToggle = new ControlCenterToggle(palette, dark, uiScale) { Checked = pref.LocalApi != null && pref.LocalApi.Enabled };
            apiToggle.Toggled += delegate { UpdatePreference(delegate(AudioBindings p) { p.LocalApi.Enabled = apiToggle.Checked; }); };
            string apiSub = owner.LocalApiRunning
                ? "已监听 127.0.0.1:" + owner.LocalApiPort + "（仅本机只读 JSON-RPC 2.0 / SSE，凭据仅当前用户可读）"
                : !String.IsNullOrEmpty(owner.LocalApiError) ? "启动失败：" + owner.LocalApiError : Localization.T("settings.local_api.desc_off", "默认关闭 · 开启后供 MyDockFinder / Rainmeter / OBS 等读取电量");
            extRows.Add(CreateSettingRow(Localization.T("settings.local_api.title", "本机只读开放接口（JSON-RPC 2.0）"), apiSub, apiToggle, true));

            if (owner.LocalApiRunning) {
                extRows.Add(CreateSettingRow(
                    Localization.T("settings.local_api.info_title", "接口连接信息"),
                    Localization.T("settings.local_api.info_desc", "凭据文件仅当前 Windows 用户可读，不含写入权限"),
                    CreateActionButton(Localization.T("settings.local_api.copy_path_btn", "复制文件路径"), delegate {
                        copyText(owner.LocalApiSessionPath);
                        ShowNotice("已复制 api-session.json 路径（令牌请从受保护文件读取）");
                    }), true));
            }

            bool skinRunningLink = SkinPluginLauncher.IsRunning();
            var openPluginsBtn = CreateActionButton(Localization.T("settings.plugins_link.open_btn", "前往管理"), delegate {
                SelectPage(ControlCenterPage.DesktopPlugins);
            });
            openPluginsBtn.Name = "SettingsOpenDesktopPluginsButton";
            string pluginsLinkSub = skinRunningLink
                ? "运行中 · 前往左侧「桌面插件」专页切换 10 套皮肤或调节穿透与透明度"
                : "已独立为左侧「桌面插件」专页，支持 6 套桌面卡片与 4 套经典紧凑皮肤";
            var pluginsLinkRow = CreateSettingRow(Localization.T("settings.plugins_link.title", "常驻桌面插件（透明 JSON 皮肤）"), pluginsLinkSub, openPluginsBtn, true);
            pluginsLinkRow.Name = "SettingsDesktopPluginsLinkRow";
            extRows.Add(pluginsLinkRow);

            for (int i = extRows.Count - 1; i >= 0; i--) extCard.Controls.Add(extRows[i]);

            var h1 = CreateSectionHeading(Localization.T("settings.section.general", "设备与后台同步"), 2);
            var hAudio = CreateSectionHeading(Localization.T("settings.section.audio", "音源与麦克风绑定"), 16);
            var h2 = CreateSectionHeading(Localization.T("settings.section.updates_api", "更新与开放接口"), 16);

            // DockStyle.Top stacks bottom-to-top in child order
            root.Controls.Add(extCard);
            root.Controls.Add(h2);
            root.Controls.Add(audioCard);
            root.Controls.Add(hAudio);
            root.Controls.Add(generalCard);
            root.Controls.Add(h1);
            root.Controls.SetChildIndex(extCard, 0);
            root.Controls.SetChildIndex(h2, 1);
            root.Controls.SetChildIndex(audioCard, 2);
            root.Controls.SetChildIndex(hAudio, 3);
            root.Controls.SetChildIndex(generalCard, 4);
            root.Controls.SetChildIndex(h1, 5);
            return root;
        }

        Control CreateAudioBindingRow(string title, string role, string selectedId, string rowName, string btnName, bool topBorder, string scopeDeviceKey = null) {
            string defaultLabel = String.IsNullOrEmpty(scopeDeviceKey) ? "自动识别（默认）" : "未绑定";
            string currentText = String.IsNullOrEmpty(selectedId)
                ? "当前：" + defaultLabel
                : "当前绑定：" + UiState.EndpointName(owner.Audio, selectedId);
            ControlCenterButton pickBtn = null;
            pickBtn = CreateActionButton("选择设备", delegate {
                ClearPickerMenu();
                var latestPref = String.IsNullOrEmpty(scopeDeviceKey) ? DeviceSettings.Current : DeviceSettings.ForAudioDevice(scopeDeviceKey);
                string latestSelected = latestPref.EndpointFor(role);
                var autoItem = new ToolStripMenuItem(defaultLabel) { Checked = String.IsNullOrEmpty(latestSelected) };
                autoItem.Click += delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        if (String.IsNullOrEmpty(scopeDeviceKey)) p.SetEndpoint(role, null);
                        else p.SetAudioDeviceEndpoint(scopeDeviceKey, role, null);
                    }, true);
                    ShowNotice("已将" + title + (String.IsNullOrEmpty(scopeDeviceKey) ? "恢复为自动识别" : "清除独立绑定"));
                };
                pickerMenu.Items.Add(autoItem);
                pickerMenu.Items.Add(new ToolStripSeparator());
                int flow = role == "microphone" ? 1 : 0;
                int count = 0;
                bool selectedFound = false;
                if (owner.Audio != null && owner.Audio.Devices != null) {
                    foreach (var dev in owner.Audio.Devices) {
                        if (dev == null || dev.Flow != flow) continue;
                        string devId = dev.Id;
                        string label = String.IsNullOrWhiteSpace(dev.Name) ? "未命名设备" : dev.Name;
                        bool isSel = AudioControl.SameId(devId, latestSelected);
                        var item = new ToolStripMenuItem(label.Replace("&", "&&")) { Checked = isSel };
                        item.Click += delegate {
                            UpdatePreference(delegate(AudioBindings p) {
                                if (String.IsNullOrEmpty(scopeDeviceKey)) p.SetEndpoint(role, devId);
                                else p.SetAudioDeviceEndpoint(scopeDeviceKey, role, devId);
                            }, true);
                            ShowNotice(title + "已绑定至「" + label + "」");
                        };
                        pickerMenu.Items.Add(item);
                        count++;
                        selectedFound |= isSel;
                    }
                }
                if (count == 0) {
                    pickerMenu.Items.Add(new ToolStripMenuItem("未发现设备，请先点击刷新列表") { Enabled = false });
                }
                if (!String.IsNullOrEmpty(latestSelected) && !selectedFound) {
                    pickerMenu.Items.Add(new ToolStripMenuItem("当前绑定设备未连接") { Enabled = false, Checked = true });
                }
                ThemedContextMenu.Apply(pickerMenu);
                pickerMenu.Show(pickBtn, new Point(0, pickBtn.Height + 2));
            });
            pickBtn.Name = btnName;
            var row = CreateSettingRow(title, currentText, pickBtn, topBorder);
            row.Name = rowName;
            return row;
        }

        void BeginHotkeyCapture(string slot, ControlCenterButton btn) {
            if (capturingHotkeySlot == slot) {
                StopHotkeyCapture(true);
                return;
            }
            StopHotkeyCapture(false);
            capturingHotkeySlot = slot;
            capturingHotkeyButton = btn;
            owner.SetAudioHotkeysSuspended(true);
            if (btn != null && !btn.IsDisposed) {
                btn.Text = "按下快捷键…";
                btn.AccessibleName = "按下快捷键，按 Esc 取消";
                btn.Focus();
                btn.Invalidate();
            }
            ShowNotice("请按下全局快捷键组合（如 Ctrl+Alt+S 或 F9；Esc 取消，Backspace 清除）");
        }

        void StopHotkeyCapture(bool restoreUi) {
            string prevSlot = capturingHotkeySlot;
            var prevBtn = capturingHotkeyButton;
            capturingHotkeySlot = null;
            capturingHotkeyButton = null;
            if (prevSlot != null) {
                owner.SetAudioHotkeysSuspended(false);
                if (restoreUi && prevBtn != null && !prevBtn.IsDisposed) {
                    var hk = DeviceSettings.Current.AudioHotkeys ?? new AudioHotkeySettings();
                    string current = hk.ForSlot(prevSlot);
                    prevBtn.Text = String.IsNullOrEmpty(current) ? "未设置" : current;
                    prevBtn.AccessibleName = prevBtn.Text;
                    prevBtn.Invalidate();
                }
                if (deferredDataRefresh && !closing && !IsDisposed) RefreshData();
            }
        }

        internal bool HandleHotkeyCaptureKey(Keys keyData, bool winDown) {
            string slot = capturingHotkeySlot;
            if (slot == null) return false;
            Keys keyCode = keyData & Keys.KeyCode;
            if (keyCode == Keys.Escape) {
                StopHotkeyCapture(true);
                ShowNotice("已取消快捷键录制");
                return true;
            }
            bool noMods = (keyData & (Keys.Control | Keys.Alt | Keys.Shift)) == Keys.None && !winDown;
            if (noMods && (keyCode == Keys.Back || keyCode == Keys.Delete)) {
                StopHotkeyCapture(false);
                SaveAudioHotkey(slot, null);
                return true;
            }
            if (GlobalHotkeySpec.IsModifierOnly(keyCode)) {
                return true;
            }
            ParsedHotkey parsed;
            string err;
            if (!GlobalHotkeySpec.TryFromKeyEvent(keyData, winDown, out parsed, out err)) {
                ShowNotice(err);
                return true;
            }
            var cur = DeviceSettings.Current.AudioHotkeys ?? new AudioHotkeySettings();
            foreach (string other in new[] { "toggle", "speaker", "headset" }) {
                if (other == slot) continue;
                string existing = cur.ForSlot(other);
                if (!String.IsNullOrEmpty(existing) && String.Equals(existing, parsed.Canonical, StringComparison.OrdinalIgnoreCase)) {
                    ShowNotice("快捷键 " + parsed.Canonical + " 已用于另一项音源切换，请更换组合");
                    return true;
                }
            }
            StopHotkeyCapture(false);
            SaveAudioHotkey(slot, parsed.Canonical);
            return true;
        }

        void SaveAudioHotkey(string slot, string canonical) {
            UpdatePreference(delegate(AudioBindings p) {
                if (p.AudioHotkeys == null) p.AudioHotkeys = new AudioHotkeySettings();
                p.AudioHotkeys.SetSlot(slot, canonical);
            });
            if (String.IsNullOrEmpty(canonical)) {
                ShowNotice("已清除该项音源切换快捷键");
            } else {
                string regErr = owner.AudioHotkeyError(slot);
                string bindWarn = String.IsNullOrEmpty(regErr) ? owner.AudioHotkeyReadinessWarning(slot) : null;
                ShowNotice(!String.IsNullOrEmpty(regErr)
                    ? "已保存 " + canonical + "，但" + regErr
                    : !String.IsNullOrEmpty(bindWarn)
                        ? "已设置全局快捷键：" + canonical + "（" + bindWarn + "）"
                        : "已设置全局快捷键：" + canonical);
            }
        }

        Control CreateAudioHotkeyRow(string title, string defaultDesc, string slot, string currentKey, string rowName, string btnName, bool topBorder) {
            string regErr = owner.AudioHotkeyError(slot);
            string bindWarn = !String.IsNullOrEmpty(currentKey) && String.IsNullOrEmpty(regErr) ? owner.AudioHotkeyReadinessWarning(slot) : null;
            string subtitle = !String.IsNullOrEmpty(regErr)
                ? "注册失败：" + regErr + " · 点击右侧重新录入"
                : !String.IsNullOrEmpty(bindWarn)
                    ? "当前：" + currentKey + " · 注意：" + bindWarn
                    : !String.IsNullOrEmpty(currentKey)
                        ? defaultDesc + "（当前：" + currentKey + "）"
                        : defaultDesc + " · 点击右侧录入";

            var box = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            ControlCenterButton captureBtn = null;
            string btnLabel = String.IsNullOrEmpty(currentKey) ? "未设置" : currentKey;
            captureBtn = new ControlCenterButton(btnLabel, palette, dark, subFont, String.IsNullOrEmpty(currentKey) ? ControlCenterButtonVariant.Secondary : ControlCenterButtonVariant.Primary, null, uiScale);
            captureBtn.Name = btnName;
            captureBtn.Width = Math.Max(S(118), captureBtn.Width);
            captureBtn.Margin = new Padding(0, 0, String.IsNullOrEmpty(currentKey) ? 0 : S(6), 0);
            captureBtn.Click += delegate { BeginHotkeyCapture(slot, captureBtn); };
            captureBtn.LostFocus += delegate {
                if (capturingHotkeySlot == slot) StopHotkeyCapture(true);
            };
            box.Controls.Add(captureBtn);

            if (!String.IsNullOrEmpty(currentKey)) {
                var clearBtn = CreateActionButton("清除", delegate {
                    StopHotkeyCapture(false);
                    SaveAudioHotkey(slot, null);
                });
                clearBtn.Name = btnName + "Clear";
                clearBtn.Margin = Padding.Empty;
                box.Controls.Add(clearBtn);
            }
            box.PerformLayout();
            var sz = box.GetPreferredSize(Size.Empty);
            box.Size = new Size(Math.Max(S(120), sz.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), sz.Height));

            var row = CreateSettingRow(title, subtitle, box, topBorder);
            row.Name = rowName;
            return row;
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                CloseInlineDpiPopup();
                EnsureSearchOutsideFilter(false);
                if (searchMotionHandle != null) { SharedMotionDriver.Unsubscribe(searchMotionHandle); searchMotionHandle = null; }
                StopHotkeyCapture(false);
                noticeTimer.Stop();
                noticeTimer.Dispose();
                ClearPickerMenu();
                pickerMenu.Dispose();
                skinStateTimer.Stop();
                skinStateTimer.Dispose();
                deferredRefreshTimer.Stop();
                deferredRefreshTimer.Dispose();
                installTip.Dispose();
                if (supportAssets != null) { supportAssets.Dispose(); supportAssets = null; }
                if (titleFont != null) titleFont.Dispose();
                if (headingFont != null) headingFont.Dispose();
                if (bodyFont != null) bodyFont.Dispose();
                if (subFont != null) subFont.Dispose();
                if (boldFont != null) boldFont.Dispose();
                if (subBoldFont != null) subBoldFont.Dispose();
                if (ownsWindowIcon && windowIcon != null) windowIcon.Dispose();
            }
            base.Dispose(disposing);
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
