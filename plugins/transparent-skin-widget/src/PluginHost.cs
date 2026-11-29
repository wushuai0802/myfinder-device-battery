using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MyFinderSkinWidget {
    [DataContract]
    internal sealed class PluginSettings {
        [DataMember(Order = 1)] public int Schema = 1;
        [DataMember(Order = 2)] public string SkinName = "glass-minimal.json";
        [DataMember(Order = 3)] public double AnchorXRatio = 0.92;
        [DataMember(Order = 4)] public double AnchorYRatio = 0.08;
        [DataMember(Order = 5)] public string MonitorDeviceName = "";
        [DataMember(Order = 6)] public bool ClickThrough;
        [DataMember(Order = 7)] public bool TopMost;
        [DataMember(Order = 8)] public int OpacityPercent = 100;

        [OnDeserializing]
        void OnDeserializing(StreamingContext context) {
            Schema = 1;
            SkinName = "glass-minimal.json";
            AnchorXRatio = 0.92;
            AnchorYRatio = 0.08;
            MonitorDeviceName = "";
            OpacityPercent = 100;
        }

        internal void Normalize() {
            Schema = 1;
            if (!SkinSecurity.IsSafeRelativeAssetPath(SkinName) || !SkinName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) {
                SkinName = "glass-minimal.json";
            }
            if (Double.IsNaN(AnchorXRatio) || Double.IsInfinity(AnchorXRatio)) AnchorXRatio = 0.92;
            if (Double.IsNaN(AnchorYRatio) || Double.IsInfinity(AnchorYRatio)) AnchorYRatio = 0.08;
            AnchorXRatio = Math.Max(0.0, Math.Min(1.0, AnchorXRatio));
            AnchorYRatio = Math.Max(0.0, Math.Min(1.0, AnchorYRatio));
            MonitorDeviceName = SkinSecurity.SanitizeUntrustedText(MonitorDeviceName ?? "", 64);
            OpacityPercent = Math.Max(25, Math.Min(100, OpacityPercent));
        }

        internal static string DefaultPath {
            get {
                return Path.Combine(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyFinderSkinWidget"),
                    "settings.json");
            }
        }

        internal static PluginSettings Load(string path) {
            if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return new PluginSettings();
            try {
                byte[] raw = File.ReadAllBytes(path);
                if (raw.Length == 0 || raw.Length > 32768) return new PluginSettings();
                int start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                var ser = new DataContractJsonSerializer(typeof(PluginSettings));
                using (var ms = new MemoryStream(raw, start, raw.Length - start, false)) {
                    var parsed = ser.ReadObject(ms) as PluginSettings;
                    if (parsed == null) return new PluginSettings();
                    parsed.Normalize();
                    return parsed;
                }
            } catch (Exception ex) {
                Debug.WriteLine("PluginSettings.Load: " + ex.Message);
                return new PluginSettings();
            }
        }

        internal static void SaveAtomic(string path, PluginSettings settings) {
            if (String.IsNullOrWhiteSpace(path) || settings == null) return;
            settings.Normalize();
            string dir = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp." + Process.GetCurrentProcess().Id;
            var ser = new DataContractJsonSerializer(typeof(PluginSettings));
            try {
                using (var ms = new MemoryStream()) {
                    ser.WriteObject(ms, settings);
                    File.WriteAllBytes(tmp, ms.ToArray());
                }
                if (File.Exists(path)) {
                    try {
                        File.Replace(tmp, path, null, true);
                        return;
                    } catch (IOException) {
                        File.Copy(tmp, path, true);
                        File.Delete(tmp);
                        return;
                    }
                }
                File.Move(tmp, path);
            } finally {
                if (File.Exists(tmp)) {
                    try { File.Delete(tmp); } catch (IOException) { /* best-effort cleanup */ }
                }
            }
        }
    }

    internal sealed class SkinPluginContext : ApplicationContext {
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);

        readonly string skinsDir;
        readonly string settingsPath;
        readonly PluginSettings settings;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly LayeredSkinWindow window;
        readonly LocalApiClient apiClient;
        readonly System.Windows.Forms.Timer reloadDebounceTimer = new System.Windows.Forms.Timer { Interval = 220 };
        FileSystemWatcher skinWatcher;
        NotifyIcon trayIcon;
        Icon ownedTrayIcon;
        IntPtr ownedIconHandle = IntPtr.Zero;

        LoadedSkin activeSkin;
        ApiSnapshot latestSnapshot;
        ApiConnectionState connectionState = ApiConnectionState.WaitingForApi;
        string statusHint = "正在检测 MyFinder 本机接口…";
        string reloadError = "";
        bool disposed;

        internal SkinPluginContext(string skinsDirectory, string settingsFilePath, string sessionFilePath, string overrideSkinName, bool resetOnStart) {
            skinsDir = Path.GetFullPath(skinsDirectory);
            settingsPath = settingsFilePath;
            settings = PluginSettings.Load(settingsPath);
            if (!String.IsNullOrWhiteSpace(overrideSkinName) && SkinSecurity.IsSafeRelativeAssetPath(overrideSkinName)) {
                settings.SkinName = overrideSkinName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? overrideSkinName : overrideSkinName + ".json";
            }
            if (resetOnStart) {
                settings.ClickThrough = false;
                settings.AnchorXRatio = 0.5;
                settings.AnchorYRatio = 0.2;
                settings.MonitorDeviceName = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.DeviceName : "";
                PluginSettings.SaveAtomic(settingsPath, settings);
            }

            BuildContextMenu();
            window = new LayeredSkinWindow(menu, settings.ClickThrough, settings.TopMost, settings.AnchorXRatio, settings.AnchorYRatio, settings.MonitorDeviceName, settings.OpacityPercent);
            window.PositionCommitted += OnPositionCommitted;
            window.RescueRequested += OnRescueRequested;
            window.TaskbarRecreated += RecreateTrayIcon;
            window.SessionUnlocked += delegate { if (apiClient != null) apiClient.TriggerReconnect(); };

            reloadDebounceTimer.Tick += delegate {
                reloadDebounceTimer.Stop();
                ReloadActiveSkin();
            };

            LoadInitialSkin();
            StartSkinWatcher();
            RecreateTrayIcon();

            window.Show();
            PushViewState();

            apiClient = new LocalApiClient(sessionFilePath);
            apiClient.SnapshotReceived += OnSnapshotReceived;
            apiClient.StateChanged += OnConnectionStateChanged;
            apiClient.Start();
        }

        void LoadInitialSkin() {
            string target = ResolveSkinPath(settings.SkinName);
            if (!File.Exists(target)) {
                string[] available = DiscoverSkins();
                if (available.Length > 0) {
                    settings.SkinName = available[0];
                    target = ResolveSkinPath(settings.SkinName);
                }
            }
            ReloadActiveSkin();
        }

        string ResolveSkinPath(string skinFileName) {
            return Path.Combine(skinsDir, skinFileName ?? "glass-minimal.json");
        }

        string[] DiscoverSkins() {
            var names = new List<string>();
            if (!Directory.Exists(skinsDir)) return names.ToArray();
            string[] files = Directory.GetFiles(skinsDir, "*.json", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++) {
                string name = Path.GetFileName(files[i]);
                if (String.Equals(name, "skin.schema.json", StringComparison.OrdinalIgnoreCase)) continue;
                names.Add(name);
            }
            return names.ToArray();
        }

        void ReloadActiveSkin() {
            string path = ResolveSkinPath(settings.SkinName);
            LoadedSkin next;
            string err;
            if (SkinLoader.TryLoadFromFile(path, out next, out err)) {
                var prev = activeSkin;
                activeSkin = next;
                reloadError = "";
                if (prev != null) prev.Dispose();
            } else {
                reloadError = err ?? "皮肤加载失败";
            }
            UpdateTrayTooltip();
            PushViewState();
        }

        void StartSkinWatcher() {
            try {
                if (!Directory.Exists(skinsDir)) return;
                var fsw = new FileSystemWatcher(skinsDir) {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size
                };
                fsw.Changed += OnSkinDirChanged;
                fsw.Created += OnSkinDirChanged;
                fsw.Renamed += OnSkinDirRenamed;
                fsw.Error += delegate { ScheduleReloadOnUiThread(); };
                fsw.EnableRaisingEvents = true;
                skinWatcher = fsw;
            } catch (Exception ex) {
                Debug.WriteLine("StartSkinWatcher: " + ex.Message);
            }
        }

        void OnSkinDirChanged(object sender, FileSystemEventArgs e) { ScheduleReloadOnUiThread(); }
        void OnSkinDirRenamed(object sender, RenamedEventArgs e) { ScheduleReloadOnUiThread(); }

        void ScheduleReloadOnUiThread() {
            if (disposed || window == null || window.IsDisposed || !window.IsHandleCreated) return;
            try {
                window.BeginInvoke((MethodInvoker)delegate {
                    if (disposed) return;
                    reloadDebounceTimer.Stop();
                    reloadDebounceTimer.Start();
                });
            } catch (InvalidOperationException) {
                // Window closing during hot-reload notification
            }
        }

        void OnSnapshotReceived(ApiSnapshot snap) {
            if (disposed || window == null || window.IsDisposed || !window.IsHandleCreated) return;
            try {
                window.BeginInvoke((MethodInvoker)delegate {
                    if (disposed) return;
                    latestSnapshot = snap;
                    connectionState = ApiConnectionState.Connected;
                    statusHint = "已连接";
                    UpdateTrayTooltip();
                    PushViewState();
                });
            } catch (InvalidOperationException) {
                // Window already closing
            }
        }

        void OnConnectionStateChanged(ApiConnectionState state, string hint) {
            if (disposed || window == null || window.IsDisposed || !window.IsHandleCreated) return;
            try {
                window.BeginInvoke((MethodInvoker)delegate {
                    if (disposed) return;
                    connectionState = state;
                    statusHint = hint ?? "";
                    UpdateTrayTooltip();
                    PushViewState();
                });
            } catch (InvalidOperationException) {
                // Window already closing
            }
        }

        void OnPositionCommitted(double rx, double ry, string mon) {
            settings.AnchorXRatio = rx;
            settings.AnchorYRatio = ry;
            settings.MonitorDeviceName = mon ?? "";
            SaveSettingsSafe();
        }

        void OnRescueRequested() {
            settings.ClickThrough = false;
            settings.AnchorXRatio = 0.5;
            settings.AnchorYRatio = 0.2;
            settings.MonitorDeviceName = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.DeviceName : "";
            SaveSettingsSafe();
            window.ResetPositionAndUnlock();
            UpdateTrayTooltip();
        }

        void PushViewState() {
            if (window != null && !window.IsDisposed) {
                window.ApplyViewState(activeSkin, latestSnapshot, connectionState, statusHint, reloadError);
            }
        }

        void SaveSettingsSafe() {
            try {
                PluginSettings.SaveAtomic(settingsPath, settings);
            } catch (Exception ex) {
                Debug.WriteLine("SaveSettingsSafe: " + ex.Message);
            }
        }

        void BuildContextMenu() {
            menu.Opening += delegate {
                menu.Items.Clear();

                var skinsSub = new ToolStripMenuItem("切换透明皮肤");
                string[] allSkins = DiscoverSkins();
                for (int i = 0; i < allSkins.Length; i++) {
                    string file = allSkins[i];
                    var item = new ToolStripMenuItem(Path.GetFileNameWithoutExtension(file)) {
                        Checked = String.Equals(file, settings.SkinName, StringComparison.OrdinalIgnoreCase)
                    };
                    item.Click += delegate {
                        settings.SkinName = file;
                        SaveSettingsSafe();
                        ReloadActiveSkin();
                    };
                    skinsSub.DropDownItems.Add(item);
                }
                if (allSkins.Length == 0) {
                    skinsSub.DropDownItems.Add(new ToolStripMenuItem("（skins 目录暂无皮肤）") { Enabled = false });
                }
                menu.Items.Add(skinsSub);

                var reloadItem = new ToolStripMenuItem("重新加载皮肤");
                reloadItem.Click += delegate { ReloadActiveSkin(); };
                menu.Items.Add(reloadItem);

                var openDirItem = new ToolStripMenuItem("打开皮肤目录");
                openDirItem.Click += delegate {
                    try {
                        Directory.CreateDirectory(skinsDir);
                        Process.Start("explorer.exe", skinsDir);
                    } catch (Exception ex) {
                        Debug.WriteLine("Open skins dir: " + ex.Message);
                    }
                };
                menu.Items.Add(openDirItem);

                menu.Items.Add(new ToolStripSeparator());

                var ctItem = new ToolStripMenuItem("锁定位置（鼠标穿透）") { Checked = settings.ClickThrough };
                ctItem.Click += delegate {
                    settings.ClickThrough = !settings.ClickThrough;
                    SaveSettingsSafe();
                    window.ApplyWindowOptions(settings.ClickThrough, settings.TopMost, settings.OpacityPercent);
                    UpdateTrayTooltip();
                };
                menu.Items.Add(ctItem);

                var topItem = new ToolStripMenuItem("总在最前") { Checked = settings.TopMost };
                topItem.Click += delegate {
                    settings.TopMost = !settings.TopMost;
                    SaveSettingsSafe();
                    window.ApplyWindowOptions(settings.ClickThrough, settings.TopMost, settings.OpacityPercent);
                };
                menu.Items.Add(topItem);

                var resetItem = new ToolStripMenuItem("归位并解锁");
                resetItem.Click += delegate { OnRescueRequested(); };
                menu.Items.Add(resetItem);

                menu.Items.Add(new ToolStripSeparator());

                var reconnectItem = new ToolStripMenuItem("重连 MyFinder 本机接口");
                reconnectItem.Click += delegate { if (apiClient != null) apiClient.TriggerReconnect(); };
                menu.Items.Add(reconnectItem);

                var helpItem = new ToolStripMenuItem("如何开启本机只读开放接口…");
                helpItem.Click += delegate {
                    MessageBox.Show(
                        "本插件通过 MyFinder 主程序的本机只读开放接口（127.0.0.1 SSE）获取实时电量，不触碰外设驱动。\n\n"
                        + "开启步骤：\n"
                        + "1. 打开 MyFinder Device Battery「控制中心 → 设置」\n"
                        + "2. 开启「本机只读开放接口（JSON-RPC 2.0）」\n"
                        + "3. 本插件会在 1–3 秒内自动连接并刷新皮肤。\n\n"
                        + "鼠标穿透时，按住 Ctrl + 左 Alt 悬停在皮肤上可临时拖动，或右键本托盘图标解锁。",
                        "MyFinder 透明皮肤插件", MessageBoxButtons.OK, MessageBoxIcon.Information);
                };
                menu.Items.Add(helpItem);

                menu.Items.Add(new ToolStripSeparator());
                var exitItem = new ToolStripMenuItem("退出透明皮肤插件");
                exitItem.Click += delegate { ExitThread(); };
                menu.Items.Add(exitItem);
            };
        }

        void RecreateTrayIcon() {
            if (disposed) return;
            DisposeTrayIcon();
            ownedTrayIcon = CreatePluginTrayIcon(out ownedIconHandle);
            trayIcon = new NotifyIcon {
                Icon = ownedTrayIcon,
                ContextMenuStrip = menu,
                Visible = true
            };
            trayIcon.DoubleClick += delegate { OnRescueRequested(); };
            UpdateTrayTooltip();
        }

        void UpdateTrayTooltip() {
            if (trayIcon == null) return;
            string skinLabel = activeSkin != null && activeSkin.Document != null ? activeSkin.Document.Name : settings.SkinName;
            string stateLabel = connectionState == ApiConnectionState.Connected ? "已连接"
                : connectionState == ApiConnectionState.WaitingForApi ? "等待本机接口"
                : connectionState == ApiConnectionState.Unauthorized ? "令牌失效"
                : "离线重连中";
            string text = "MyFinder 皮肤 · " + skinLabel + " (" + stateLabel + ")";
            if (!String.IsNullOrEmpty(reloadError)) text = "MyFinder 皮肤错误 · " + skinLabel;
            if (text.Length > 63) text = text.Substring(0, 62) + "…";
            trayIcon.Text = text;
        }

        static Icon CreatePluginTrayIcon(out IntPtr handle) {
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.FromArgb(235, 16, 24, 38))) g.FillEllipse(bg, 2, 2, 28, 28);
                using (var ring = new Pen(Color.FromArgb(255, 56, 189, 248), 3f)) g.DrawArc(ring, 5, 5, 22, 22, -90, 270);
                using (var dot = new SolidBrush(Color.FromArgb(255, 34, 197, 94))) g.FillEllipse(dot, 12, 12, 8, 8);
                handle = bmp.GetHicon();
                return Icon.FromHandle(handle);
            }
        }

        void DisposeTrayIcon() {
            if (trayIcon != null) {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }
            if (ownedTrayIcon != null) {
                ownedTrayIcon.Dispose();
                ownedTrayIcon = null;
            }
            if (ownedIconHandle != IntPtr.Zero) {
                DestroyIcon(ownedIconHandle);
                ownedIconHandle = IntPtr.Zero;
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposed) return;
            disposed = true;
            if (disposing) {
                reloadDebounceTimer.Stop();
                reloadDebounceTimer.Dispose();
                if (skinWatcher != null) {
                    skinWatcher.EnableRaisingEvents = false;
                    skinWatcher.Dispose();
                    skinWatcher = null;
                }
                if (apiClient != null) apiClient.Dispose();
                DisposeTrayIcon();
                if (window != null && !window.IsDisposed) {
                    window.Close();
                    window.Dispose();
                }
                if (activeSkin != null) {
                    activeSkin.Dispose();
                    activeSkin = null;
                }
                menu.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal static class Program {
        const int HWND_BROADCAST = 0xFFFF;

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [STAThread]
        static int Main(string[] args) {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string skinsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "skins");
            string skinName = null;
            string sessionPath = null;
            string previewDir = null;
            bool resetOnStart = false;

            for (int i = 0; i < args.Length; i++) {
                string a = args[i];
                if (a == "--reset") resetOnStart = true;
                else if (a == "--skins-dir" && i + 1 < args.Length) skinsDir = args[++i];
                else if (a == "--skin" && i + 1 < args.Length) skinName = args[++i];
                else if (a == "--session" && i + 1 < args.Length) sessionPath = args[++i];
                else if (a == "--preview" && i + 1 < args.Length) previewDir = args[++i];
            }

            if (!String.IsNullOrEmpty(previewDir)) {
                return RenderPreviewSheet(skinsDir, previewDir);
            }

            bool createdNew;
            using (var mutex = new Mutex(true, @"Local\MyFinderSkinWidget_SingleInstance", out createdNew)) {
                if (!createdNew) {
                    // Second launch rescues an existing click-through or off-screen instance!
                    if (LayeredSkinWindow.RescueMessageId != 0) {
                        PostMessage(new IntPtr(HWND_BROADCAST), LayeredSkinWindow.RescueMessageId, IntPtr.Zero, IntPtr.Zero);
                    }
                    return 0;
                }
                using (var ctx = new SkinPluginContext(skinsDir, PluginSettings.DefaultPath, sessionPath, skinName, resetOnStart)) {
                    Application.Run(ctx);
                }
            }
            return 0;
        }

        internal static int RenderPreviewSheet(string skinsDir, string outDir) {
            Directory.CreateDirectory(outDir);
            var sampleSnap = new ApiSnapshot {
                Schema = 1,
                AppVersion = "1.4.1-beta.8",
                DeviceCount = 4,
                Devices = new List<ApiDeviceSnapshot> {
                    new ApiDeviceSnapshot { Id = "m1", Name = "ATK A9 Air+", Kind = "mouse", Transport = "2.4 GHz", Capability = "battery", Percent = 94, Fresh = true, Online = true },
                    new ApiDeviceSnapshot { Id = "h1", Name = "ROG Delta II", Kind = "headset", Transport = "2.4 GHz", Capability = "battery", Percent = 58, Fresh = true, Charging = true, Online = true },
                    new ApiDeviceSnapshot { Id = "k1", Name = "VGN Neon75 Air", Kind = "keyboard", Transport = "2.4 GHz", Capability = "battery", Percent = 14, Fresh = true, Low = true, Online = true },
                    new ApiDeviceSnapshot { Id = "g1", Name = "Xbox Controller", Kind = "gamepad", Transport = "Bluetooth", Capability = "battery", Percent = 76, Fresh = true, Online = true }
                }
            };

            string[] files = Directory.Exists(skinsDir) ? Directory.GetFiles(skinsDir, "*.json", SearchOption.TopDirectoryOnly) : new string[0];
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            var loadedSkins = new List<LoadedSkin>();
            for (int i = 0; i < files.Length; i++) {
                if (String.Equals(Path.GetFileName(files[i]), "skin.schema.json", StringComparison.OrdinalIgnoreCase)) continue;
                LoadedSkin sk;
                string err;
                if (SkinLoader.TryLoadFromFile(files[i], out sk, out err)) loadedSkins.Add(sk);
                else Console.Error.WriteLine("PREVIEW LOAD FAIL " + files[i] + ": " + err);
            }
            if (loadedSkins.Count == 0) return 1;

            try {
                using (var sheet = new Bitmap(1260, 740, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(sheet)) {
                    g.Clear(Color.FromArgb(16, 20, 26));
                    int[] bandX = { 16, 428, 840 };
                    string[] bandNames = { "Light Daylight Wallpaper", "Dark Midnight Wallpaper", "Vivid Gradient Wallpaper" };
                    using (var hdrFont = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var subFont = new Font("Segoe UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel))
                    for (int col = 0; col < 3; col++) {
                        var rect = new Rectangle(bandX[col], 18, 400, 704);
                        if (col == 0) {
                            using (var br = new LinearGradientBrush(rect, Color.FromArgb(242, 247, 255), Color.FromArgb(212, 226, 246), 90f)) g.FillRectangle(br, rect);
                        } else if (col == 1) {
                            using (var br = new LinearGradientBrush(rect, Color.FromArgb(14, 18, 28), Color.FromArgb(28, 38, 56), 90f)) g.FillRectangle(br, rect);
                        } else {
                            using (var br = new LinearGradientBrush(rect, Color.FromArgb(46, 112, 220), Color.FromArgb(224, 88, 132), 45f)) g.FillRectangle(br, rect);
                        }
                        Color titleCol = col == 0 ? Color.FromArgb(24, 30, 42) : Color.White;
                        using (var tb = new SolidBrush(titleCol)) g.DrawString(bandNames[col], hdrFont, tb, rect.X + 12, rect.Y + 10);

                        int y = rect.Y + 40;
                        for (int s = 0; s < loadedSkins.Count; s++) {
                            var sk = loadedSkins[s];
                            using (var lb = new SolidBrush(titleCol)) g.DrawString(sk.Document.Name + " (" + Path.GetFileName(sk.SourcePath) + ")", subFont, lb, rect.X + 12, y);
                            Size lsz = SkinRenderer.ComputeLogicalSize(sk.Document, sampleSnap, ApiConnectionState.Connected);
                            float scale = Math.Min(1.0f, (rect.Width - 24f) / Math.Max(1f, lsz.Width));
                            using (var bmp = DibLayeredSurface.RenderToBitmap(lsz, scale, delegate(Graphics sg, SizeF sz) {
                                SkinRenderer.Paint(sg, sz, sk, sampleSnap, ApiConnectionState.Connected, "", true, s == 0 && col == 2, "");
                            })) {
                                g.DrawImageUnscaled(bmp, rect.X + 12, y + 18);
                                y += bmp.Height + 34;
                            }
                        }
                    }
                    string outFile = Path.Combine(outDir, "phase2-skins-wallpapers-showcase.png");
                    sheet.Save(outFile, ImageFormat.Png);
                }
                return 0;
            } finally {
                for (int i = 0; i < loadedSkins.Count; i++) loadedSkins[i].Dispose();
            }
        }
    }
}
