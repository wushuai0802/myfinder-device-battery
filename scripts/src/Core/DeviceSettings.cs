using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Collections.Generic;
using System.Xml;

namespace AtkBattery {
    [DataContract]
    public sealed class TrayIconPosition {
        [DataMember(Order=0)] public int X;
        [DataMember(Order=1)] public int Y;
        [DataMember(Order=2)] public int ScreenX;
        [DataMember(Order=3)] public int ScreenY;
        [DataMember(Order=4)] public int ScreenWidth;
        [DataMember(Order=5)] public int ScreenHeight;
        public TrayIconPosition Clone(){return (TrayIconPosition)MemberwiseClone();}
        internal System.Drawing.Point Point {get{return new System.Drawing.Point(X,Y);}}
        internal System.Drawing.Rectangle Bounds {get{return new System.Drawing.Rectangle(ScreenX,ScreenY,ScreenWidth,ScreenHeight);}}
        internal static TrayIconPosition Capture(System.Drawing.Point point,System.Drawing.Rectangle bounds){
            return new TrayIconPosition {X=point.X,Y=point.Y,ScreenX=bounds.X,ScreenY=bounds.Y,ScreenWidth=bounds.Width,ScreenHeight=bounds.Height};
        }
    }
    [DataContract]
    public sealed class WindowBoundsState {
        [DataMember(Order=0)] public int X;
        [DataMember(Order=1)] public int Y;
        [DataMember(Order=2)] public int Width;
        [DataMember(Order=3)] public int Height;
        [DataMember(Order=4, EmitDefaultValue=false)] public bool HasPosition;
        public WindowBoundsState Clone(){return (WindowBoundsState)MemberwiseClone();}
    }
    [DataContract]
    public sealed class DesktopWidgetSettings {
        [DataMember(Order=0, EmitDefaultValue=false)] public bool Enabled;
        [DataMember(Order=1)] public string Style = "capsule";
        [DataMember(Order=2)] public string DockEdge = "none";
        [DataMember(Order=3)] public bool AutoHideOnEdge = true;
        [DataMember(Order=4)] public bool TopMost = true;
        [DataMember(Order=5)] public string FullscreenPolicy = "hide";
        [DataMember(Order=6)] public bool CompactOnMaximized = true;
        [DataMember(Order=7)] public int OpacityPercent = 96;
        internal const int MaxAllowedDevices = 6;
        [DataMember(Order=8)] public int MaxDevices = 3;
        [DataMember(Order=9)] public double AnchorXRatio = 0.96;
        [DataMember(Order=10)] public double AnchorYRatio = 0.08;
        [DataMember(Order=11, EmitDefaultValue=false)] public string MonitorDeviceName;
        [DataMember(Order=12)] public string HiddenStyle = "handle";
        [DataMember(Order=13)] public int BackgroundOpacityPercent = 100;
        [DataMember(Order=14, EmitDefaultValue=false)] public bool ClickThrough;
        [DataMember(Order=15, EmitDefaultValue=false)] public string TransparentTextTone = "auto";
        [DataMember(Order=16)] public string SurfaceMode = "auto_blend";
        [DataMember(Order=17, EmitDefaultValue=false)] public string CustomBackgroundColor;
        [DataMember(Order=18, EmitDefaultValue=false)] public string CustomTextColor;
        [DataMember(Order=19, EmitDefaultValue=false)] public bool DisableStudioShell;
        [IgnoreDataMember] internal bool UseStudioShell { get { return !DisableStudioShell; } set { DisableStudioShell = !value; } }
        [OnDeserializing] void Defaults(StreamingContext context) {
            Style="capsule";DockEdge="none";AutoHideOnEdge=true;TopMost=true;FullscreenPolicy="hide";CompactOnMaximized=true;OpacityPercent=96;MaxDevices=3;AnchorXRatio=0.96;AnchorYRatio=0.08;HiddenStyle="handle";BackgroundOpacityPercent=100;TransparentTextTone="auto";SurfaceMode="auto_blend";DisableStudioShell=false;
        }
        public DesktopWidgetSettings Clone(){return (DesktopWidgetSettings)MemberwiseClone();}
        internal void Normalize() {
            Style=AtkBatteryTray.DesktopWidgetGeometry.NormalizeStyle(Style);
            DockEdge=AtkBatteryTray.DesktopWidgetGeometry.NormalizeEdge(DockEdge);
            HiddenStyle=AtkBatteryTray.DesktopWidgetGeometry.NormalizeHiddenStyle(HiddenStyle);
            FullscreenPolicy=AtkBatteryTray.DesktopDisplayWatch.NormalizePolicy(FullscreenPolicy);
            OpacityPercent=Math.Max(70,Math.Min(100,OpacityPercent==0?96:OpacityPercent));
            BackgroundOpacityPercent=Math.Max(0,Math.Min(100,BackgroundOpacityPercent));
            TransparentTextTone=AtkBatteryTray.DesktopWidgetGeometry.NormalizeTextTone(TransparentTextTone);
            SurfaceMode=AtkBatteryTray.BackdropColorSampler.NormalizeSurfaceMode(SurfaceMode);
            CustomBackgroundColor=AtkBatteryTray.BackdropColorSampler.NormalizeHexColor(CustomBackgroundColor);
            CustomTextColor=AtkBatteryTray.BackdropColorSampler.NormalizeHexColor(CustomTextColor);
            MaxDevices=Math.Max(1,Math.Min(MaxAllowedDevices,MaxDevices==0?3:MaxDevices));
            if(Double.IsNaN(AnchorXRatio)||Double.IsInfinity(AnchorXRatio))AnchorXRatio=0.96;
            if(Double.IsNaN(AnchorYRatio)||Double.IsInfinity(AnchorYRatio))AnchorYRatio=0.08;
            AnchorXRatio=Math.Max(0.0,Math.Min(1.0,AnchorXRatio));
            AnchorYRatio=Math.Max(0.0,Math.Min(1.0,AnchorYRatio));
            MonitorDeviceName=DeviceSettings.CleanBoundedText(MonitorDeviceName,128);
        }
    }
    [DataContract]
    public sealed class LocalApiSettings {
        [DataMember(Order=0, EmitDefaultValue=false)] public bool Enabled;
        [DataMember(Order=1, EmitDefaultValue=false)] public int Port;
        public LocalApiSettings Clone(){return (LocalApiSettings)MemberwiseClone();}
        internal void Normalize() {
            if(Port!=0&&(Port<1024||Port>65535))Port=0;
        }
    }
    [DataContract]
    public sealed class DeviceMergePair {
        [DataMember(Order=0)] public string PrimaryId;
        [DataMember(Order=1)] public string SecondaryId;
        [DataMember(Order=2, EmitDefaultValue=false)] public string PrimaryName;
        [DataMember(Order=3, EmitDefaultValue=false)] public string SecondaryName;
        public DeviceMergePair Clone() {
            return new DeviceMergePair {
                PrimaryId = PrimaryId,
                SecondaryId = SecondaryId,
                PrimaryName = PrimaryName,
                SecondaryName = SecondaryName
            };
        }
    }
    [DataContract]
    public sealed class TaskbarMonitorOverride {
        [DataMember(Order=0)] public string MonitorDeviceName;
        [DataMember(Order=1, EmitDefaultValue=false)] public int OffsetX;
        [DataMember(Order=2, EmitDefaultValue=false)] public string LayoutMode;
        [DataMember(Order=3, EmitDefaultValue=false)] public string OverlayStyle;
        [DataMember(Order=4, EmitDefaultValue=false)] public List<string> DeviceOrder = new List<string>();
        [DataMember(Order=5)] public bool Enabled = true;
        [DataMember(Order=6, EmitDefaultValue=false)] public string DockSide;
        [OnDeserializing] void Defaults(StreamingContext context) {
            Enabled = true;
            DeviceOrder = new List<string>();
        }
        public TaskbarMonitorOverride Clone() {
            return new TaskbarMonitorOverride {
                MonitorDeviceName = MonitorDeviceName,
                OffsetX = OffsetX,
                LayoutMode = LayoutMode,
                OverlayStyle = OverlayStyle,
                DeviceOrder = DeviceOrder == null ? new List<string>() : new List<string>(DeviceOrder),
                Enabled = Enabled,
                DockSide = DockSide
            };
        }
        internal void Normalize(string fallbackDockSide = null) {
            MonitorDeviceName = DeviceSettings.CleanBoundedText(MonitorDeviceName, 128);
            DockSide = String.IsNullOrWhiteSpace(DockSide) ? null : TaskbarOverlaySettings.NormalizeDockSide(DockSide);
            string effectiveSide = DockSide ?? TaskbarOverlaySettings.NormalizeDockSide(fallbackDockSide);
            OffsetX = effectiveSide == "left"
                ? Math.Max(0, Math.Min(1200, OffsetX))
                : Math.Max(-1200, Math.Min(0, OffsetX));
            LayoutMode = String.IsNullOrWhiteSpace(LayoutMode) ? null : TaskbarOverlaySettings.NormalizeLayoutMode(LayoutMode);
            OverlayStyle = String.IsNullOrWhiteSpace(OverlayStyle) ? null : AtkBatteryTray.MicroAnimationEngine.NormalizeStyle(OverlayStyle);
            if (DeviceOrder == null) DeviceOrder = new List<string>();
            var clean = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < DeviceOrder.Count && clean.Count < 128; i++) {
                string id = AudioBindings.NormalizeDevicePreferenceKey(DeviceOrder[i]);
                if (id != null && id.Length <= 64 && seen.Add(id)) clean.Add(id);
            }
            DeviceOrder = clean;
        }
    }
    [DataContract]
    public sealed class WebhookAlertSettings {
        internal static readonly string[] AllTemplates = new[] {
            "bark", "serverchan", "pushplus", "feishu", "dingtalk", "wecom", "telegram", "custom"
        };
        [DataMember(Order=0, EmitDefaultValue=false)] public bool Enabled;
        [DataMember(Order=1)] public string Template = "bark";
        [DataMember(Order=2, EmitDefaultValue=false)] public string Url;
        [DataMember(Order=3)] public bool NotifyLow = true;
        [DataMember(Order=4)] public bool NotifyCritical = true;
        [DataMember(Order=5)] public bool NotifyFullCharge = true;
        [DataMember(Order=6, EmitDefaultValue=false)] public bool NotifyCharging;
        [OnDeserializing] void Defaults(StreamingContext context) {
            Template = "bark";
            NotifyLow = true;
            NotifyCritical = true;
            NotifyFullCharge = true;
            NotifyCharging = false;
        }
        public WebhookAlertSettings Clone() { return (WebhookAlertSettings)MemberwiseClone(); }
        internal static string NormalizeTemplate(string template) {
            if (String.IsNullOrWhiteSpace(template)) return "bark";
            string t = template.Trim().ToLowerInvariant();
            for (int i = 0; i < AllTemplates.Length; i++) {
                if (String.Equals(AllTemplates[i], t, StringComparison.Ordinal)) return AllTemplates[i];
            }
            return "custom";
        }
        internal static string LabelForTemplate(string template) {
            switch (NormalizeTemplate(template)) {
                case "bark": return "Bark (iOS)";
                case "serverchan": return "Server酱";
                case "pushplus": return "PushPlus";
                case "feishu": return "飞书机器人";
                case "dingtalk": return "钉钉机器人";
                case "wecom": return "企业微信";
                case "telegram": return "Telegram";
                default: return "自定义 JSON";
            }
        }
        internal void Normalize() {
            Template = NormalizeTemplate(Template);
            Url = String.IsNullOrWhiteSpace(Url) ? null : Url.Trim();
            if (Url != null) {
                if (Url.Length > 512) Url = null;
                else {
                    for (int i = 0; i < Url.Length; i++) {
                        if (Char.IsControl(Url[i]) || DeviceSettings.IsBidiChar(Url[i])) { Url = null; break; }
                    }
                }
            }
        }
    }

    [DataContract]
    public sealed class ScenePresetRule {
        [DataMember(Order=0)] public string Id;
        [DataMember(Order=1)] public string Name;
        [DataMember(Order=2, EmitDefaultValue=false)] public bool Enabled;
        [DataMember(Order=3, EmitDefaultValue=false)] public bool AutoTrigger;
        [DataMember(Order=4, EmitDefaultValue=false)] public bool TriggerOnFullscreen;
        [DataMember(Order=5, EmitDefaultValue=false)] public string ProcessNames;
        [DataMember(Order=6, EmitDefaultValue=false)] public string TargetAudioOutput;
        [DataMember(Order=7, EmitDefaultValue=false)] public int? TargetDpi;
        [DataMember(Order=8, EmitDefaultValue=false)] public bool MuteBatteryPopups;
        [DataMember(Order=9)] public bool RestoreOnExit = true;
        [DataMember(Order=10, EmitDefaultValue=false)] public bool HideDesktopOverlays;
        [OnDeserializing] void Defaults(StreamingContext context) {
            RestoreOnExit = true;
        }
        public ScenePresetRule Clone() { return (ScenePresetRule)MemberwiseClone(); }
        internal void Normalize() {
            Id = DeviceSettings.CleanBoundedText(Id, 32) ?? ("scene-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Name = DeviceSettings.CleanBoundedText(Name, 32) ?? "自定义场景";
            ProcessNames = DeviceSettings.CleanBoundedText(ProcessNames, 240);
            if (!String.IsNullOrWhiteSpace(TargetAudioOutput)) {
                string ao = TargetAudioOutput.Trim().ToLowerInvariant();
                TargetAudioOutput = (ao == "headset" || ao == "speaker") ? ao : null;
            } else {
                TargetAudioOutput = null;
            }
            if (TargetDpi.HasValue && (TargetDpi.Value < 100 || TargetDpi.Value > 65535)) {
                TargetDpi = null;
            }
        }
    }

    [DataContract]
    public sealed class SceneAutomationSettings {
        internal const int MaxPresets = 8;
        [DataMember(Order=0, EmitDefaultValue=false)] public bool Enabled;
        [DataMember(Order=1, EmitDefaultValue=false)] public string ActiveManualSceneId;
        [DataMember(Order=2, EmitDefaultValue=false)] public List<ScenePresetRule> Presets = new List<ScenePresetRule>();
        [OnDeserializing] void Defaults(StreamingContext context) {
            Presets = new List<ScenePresetRule>();
        }
        internal static List<ScenePresetRule> CreateDefaultPresets() {
            return new List<ScenePresetRule> {
                new ScenePresetRule {
                    Id = "gaming",
                    Name = "游戏模式",
                    Enabled = true,
                    AutoTrigger = true,
                    TriggerOnFullscreen = true,
                    ProcessNames = "cs2.exe,valorant.exe,leagueclient.exe",
                    TargetAudioOutput = "headset",
                    TargetDpi = null,
                    MuteBatteryPopups = true,
                    RestoreOnExit = true,
                    HideDesktopOverlays = true
                },
                new ScenePresetRule {
                    Id = "meeting",
                    Name = "会议专注",
                    Enabled = true,
                    AutoTrigger = false,
                    TriggerOnFullscreen = false,
                    ProcessNames = "teams.exe,zoom.exe,feishu.exe,wemeetapp.exe",
                    TargetAudioOutput = "headset",
                    TargetDpi = null,
                    MuteBatteryPopups = true,
                    RestoreOnExit = true
                },
                new ScenePresetRule {
                    Id = "daily",
                    Name = "日常影音",
                    Enabled = true,
                    AutoTrigger = false,
                    TriggerOnFullscreen = false,
                    ProcessNames = null,
                    TargetAudioOutput = "speaker",
                    TargetDpi = null,
                    MuteBatteryPopups = false,
                    RestoreOnExit = true
                }
            };
        }
        public SceneAutomationSettings Clone() {
            var copy = new SceneAutomationSettings {
                Enabled = Enabled,
                ActiveManualSceneId = ActiveManualSceneId,
                Presets = new List<ScenePresetRule>()
            };
            if (Presets != null) {
                for (int i = 0; i < Presets.Count; i++) {
                    if (Presets[i] != null) copy.Presets.Add(Presets[i].Clone());
                }
            }
            return copy;
        }
        internal void EnsurePresets() {
            if (Presets == null || Presets.Count == 0) Presets = CreateDefaultPresets();
        }
        internal void Normalize() {
            ActiveManualSceneId = DeviceSettings.CleanBoundedText(ActiveManualSceneId, 32);
            if (Presets == null) Presets = new List<ScenePresetRule>();
            var clean = new List<ScenePresetRule>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Presets.Count && clean.Count < MaxPresets; i++) {
                var r = Presets[i];
                if (r == null) continue;
                var nr = r.Clone();
                nr.Normalize();
                if (seen.Add(nr.Id)) clean.Add(nr);
            }
            Presets = clean;
            if (ActiveManualSceneId != null && !seen.Contains(ActiveManualSceneId)) {
                ActiveManualSceneId = null;
            }
        }
    }

    [DataContract]
    public sealed class GamepadVibrationAlertSettings {
        [DataMember(Order=0, EmitDefaultValue=false)] public bool Enabled;
        [DataMember(Order=1)] public int PulseCount = 2;
        [DataMember(Order=2)] public int IntensityPercent = 60;
        [DataMember(Order=3)] public int DurationMs = 250;
        [OnDeserializing] void Defaults(StreamingContext context) {
            Enabled = false;
            PulseCount = 2;
            IntensityPercent = 60;
            DurationMs = 250;
        }
        public GamepadVibrationAlertSettings Clone() { return (GamepadVibrationAlertSettings)MemberwiseClone(); }
        internal void Normalize() {
            PulseCount = Math.Max(1, Math.Min(5, PulseCount <= 0 ? 2 : PulseCount));
            IntensityPercent = Math.Max(10, Math.Min(100, IntensityPercent <= 0 ? 60 : IntensityPercent));
            DurationMs = Math.Max(100, Math.Min(1000, DurationMs <= 0 ? 250 : DurationMs));
        }
    }
    [DataContract]
    public sealed class LowBatterySoundAlertSettings {
        [DataMember(Order=0, EmitDefaultValue=false)] public bool Enabled;
        [DataMember(Order=1)] public string Mode = "system";
        [DataMember(Order=2, EmitDefaultValue=false)] public string CustomWavPath;
        [DataMember(Order=3)] public bool TriggerAtWarning = true;
        [DataMember(Order=4)] public bool TriggerAtCritical = true;
        [OnDeserializing] void Defaults(StreamingContext context) {
            Enabled = false;
            Mode = "system";
            TriggerAtWarning = true;
            TriggerAtCritical = true;
        }
        public LowBatterySoundAlertSettings Clone() { return (LowBatterySoundAlertSettings)MemberwiseClone(); }
        internal static string NormalizeMode(string mode) {
            return String.Equals(mode, "custom_wav", StringComparison.OrdinalIgnoreCase) ? "custom_wav" : "system";
        }
        internal void Normalize() {
            Mode = NormalizeMode(Mode);
            CustomWavPath = String.IsNullOrWhiteSpace(CustomWavPath) ? null : CustomWavPath.Trim();
            if (CustomWavPath != null) {
                if (CustomWavPath.Length > 260 || CustomWavPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0) CustomWavPath = null;
                else {
                    foreach (char c in CustomWavPath) {
                        if (Char.IsControl(c) || DeviceSettings.IsBidiChar(c)) { CustomWavPath = null; break; }
                    }
                    if (CustomWavPath != null && !CustomWavPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) {
                        CustomWavPath = null;
                    }
                }
            }
            if (!TriggerAtWarning && !TriggerAtCritical) TriggerAtCritical = true;
        }
    }
    // Low-battery eco: a saved value exists only while the device runs on the reduced setting.
    [DataContract]
    public sealed class LowBatteryEcoSettings {
        internal const int EcoPollingHz = 1000, MaxSavedDevices = 64;
        [DataMember(Order=0)] public bool Enabled;
        [DataMember(Order=1)] public bool DropHighPollingTo1000Hz = true;
        [DataMember(Order=2)] public bool TurnOffKeyboardBacklight = true;
        [DataMember(Order=3)] public bool AutoRestoreOnCharge = true;
        [DataMember(Order=4)] public int RestoreThresholdPercent = 50;
        [DataMember(Order=5, EmitDefaultValue=false)] public Dictionary<string,int> SavedPollingHz = new Dictionary<string,int>();
        [DataMember(Order=6, EmitDefaultValue=false)] public Dictionary<string,int> SavedBacklightLevel = new Dictionary<string,int>();
        [DataMember(Order=7, EmitDefaultValue=false)] public List<string> PendingRestoreIds = new List<string>();
        [OnDeserializing] void Defaults(StreamingContext context) {
            Enabled = false;
            DropHighPollingTo1000Hz = true;
            TurnOffKeyboardBacklight = true;
            AutoRestoreOnCharge = true;
            RestoreThresholdPercent = 50;
            SavedPollingHz = new Dictionary<string,int>();
            SavedBacklightLevel = new Dictionary<string,int>();
            PendingRestoreIds = new List<string>();
        }
        public LowBatteryEcoSettings Clone() {
            var copy = (LowBatteryEcoSettings)MemberwiseClone();
            copy.SavedPollingHz = SavedPollingHz == null ? new Dictionary<string,int>() : new Dictionary<string,int>(SavedPollingHz);
            copy.SavedBacklightLevel = SavedBacklightLevel == null ? new Dictionary<string,int>() : new Dictionary<string,int>(SavedBacklightLevel);
            copy.PendingRestoreIds = PendingRestoreIds == null ? new List<string>() : new List<string>(PendingRestoreIds);
            return copy;
        }
        internal bool HasSaved(string deviceId) {
            return deviceId != null && (SavedPollingHz != null && SavedPollingHz.ContainsKey(deviceId) || SavedBacklightLevel != null && SavedBacklightLevel.ContainsKey(deviceId));
        }
        internal bool IsRestoreRequested(string deviceId) {
            return !String.IsNullOrEmpty(deviceId) && PendingRestoreIds != null && PendingRestoreIds.Contains(deviceId);
        }
        internal bool SetRestoreRequested(string deviceId, bool wanted) {
            if (PendingRestoreIds == null) PendingRestoreIds = new List<string>();
            if (wanted) {
                if (String.IsNullOrEmpty(deviceId) || !HasSaved(deviceId) || PendingRestoreIds.Contains(deviceId)) return false;
                if (PendingRestoreIds.Count >= MaxSavedDevices) return false;
                PendingRestoreIds.Add(deviceId);
                return true;
            }
            return PendingRestoreIds.Remove(deviceId);
        }
        internal List<string> SavedDeviceIds() {
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            if (SavedPollingHz != null) foreach (string id in SavedPollingHz.Keys) ids.Add(id);
            if (SavedBacklightLevel != null) foreach (string id in SavedBacklightLevel.Keys) ids.Add(id);
            return new List<string>(ids);
        }
        internal void Normalize() {
            RestoreThresholdPercent = RestoreThresholdPercent <= 0 ? 50 : Math.Max(20, Math.Min(100, RestoreThresholdPercent));
            SavedPollingHz = CleanSaved(SavedPollingHz, EcoPollingHz + 1, 8000);
            SavedBacklightLevel = CleanSaved(SavedBacklightLevel, 1, 255);
            var cleanPending = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (PendingRestoreIds != null) foreach (string id in PendingRestoreIds) {
                if (cleanPending.Count >= MaxSavedDevices) break;
                if (GenericBatteryWorker.IsValidDeviceId(id) && HasSaved(id) && seen.Add(id)) cleanPending.Add(id);
            }
            PendingRestoreIds = cleanPending;
        }
        static Dictionary<string,int> CleanSaved(Dictionary<string,int> source, int low, int high) {
            var clean = new Dictionary<string,int>();
            if (source != null) foreach (var pair in source) {
                if (clean.Count >= MaxSavedDevices) break;
                if (GenericBatteryWorker.IsValidDeviceId(pair.Key) && pair.Value >= low && pair.Value <= high) clean[pair.Key] = pair.Value;
            }
            return clean;
        }
        // Drop only the malformed parts, so one bad value cannot discard every other setting in the file.
        internal static void RepairXml(XmlElement root) {
            RemoveInvalid(root, "LowBatteryEco", delegate(XmlElement e) { return e.GetAttribute("type") == "object"; });
            var eco = root["LowBatteryEco"];
            if (eco == null) return;
            foreach (string name in new[] { "Enabled", "DropHighPollingTo1000Hz", "TurnOffKeyboardBacklight", "AutoRestoreOnCharge" })
                RemoveInvalid(eco, name, delegate(XmlElement e) { return e.GetAttribute("type") == "boolean"; });
            RemoveInvalid(eco, "RestoreThresholdPercent", IsInteger);
            foreach (string name in new[] { "SavedPollingHz", "SavedBacklightLevel" }) {
                RemoveInvalid(eco, name, delegate(XmlElement e) { return e.GetAttribute("type") == "array"; });
                if (eco[name] == null) continue;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (XmlNode node in new List<XmlNode>(ChildNodes(eco[name]))) {
                    var item = node as XmlElement;
                    bool valid = item != null && item.GetAttribute("type") == "object" && item.ChildNodes.Count == 2 && item["Key"] != null && item["Key"].GetAttribute("type") == "string"
                        && IsInteger(item["Value"]) && seen.Add(item["Key"].InnerText);
                    if (!valid) eco[name].RemoveChild(node);
                }
            }
        }
        static IEnumerable<XmlNode> ChildNodes(XmlElement parent) { foreach (XmlNode node in parent.ChildNodes) yield return node; }
        static bool IsInteger(XmlElement e) {
            int ignored;
            return e != null && e.GetAttribute("type") == "number" && Int32.TryParse(e.InnerText, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out ignored);
        }
        static void RemoveInvalid(XmlElement parent, string name, Predicate<XmlElement> valid) {
            while (parent[name] != null && !valid(parent[name])) parent.RemoveChild(parent[name]);
        }
    }
    [DataContract]
    public sealed class TaskbarOverlaySettings {
        [DataMember(Order=0, EmitDefaultValue=false)] public bool Enabled;
        [DataMember(Order=1)] public bool ShowIcons = true;
        internal const int MaxAllowedDevices = 6;
        [DataMember(Order=2)] public int MaxDevices = 3;
        [DataMember(Order=3, EmitDefaultValue=false)] public int OffsetX;
        [DataMember(Order=4)] public bool HideOfflineDevices = true;
        [DataMember(Order=5)] public string SurfaceMode = "auto_blend";
        [DataMember(Order=6)] public int OpacityPercent = 100;
        [DataMember(Order=7, EmitDefaultValue=false)] public string MonitorDeviceName;
        [DataMember(Order=8)] public string ScaleMode = "standard";
        [DataMember(Order=9, EmitDefaultValue=false)] public string CustomBackgroundColor;
        [DataMember(Order=10, EmitDefaultValue=false)] public string CustomTextColor;
        [DataMember(Order=11)] public string LayoutMode = "standard";
        [DataMember(Order=12)] public bool AutoCrowdFallback = true;
        [DataMember(Order=13)] public bool MirrorOtherMonitors = true;
        [DataMember(Order=14, EmitDefaultValue=false)] public List<TaskbarMonitorOverride> MonitorOverrides = new List<TaskbarMonitorOverride>();
        [DataMember(Order=15)] public string EarbudsDisplayMode = "inline";
        [DataMember(Order=16)] public string DockSide = "right";
        [DataMember(Order=17, EmitDefaultValue=false)] public bool PrioritizeLowestBattery;
        [DataMember(Order=18)] public string OfflineDisplayMode = "sleep_label";
        [DataMember(Order=19, EmitDefaultValue=false)] public bool ShowNetworkSpeed;
        [DataMember(Order=20, EmitDefaultValue=false)] public bool ShowDiskRead;
        [DataMember(Order=21, EmitDefaultValue=false)] public bool? PreferDevicePhoto;
        [DataMember(Order=22, EmitDefaultValue=false)] public bool DisableStudioShell;
        [IgnoreDataMember] internal bool UseStudioShell { get { return !DisableStudioShell; } set { DisableStudioShell = !value; } }
        [OnDeserializing] void Defaults(StreamingContext context) {
            ShowIcons=true;MaxDevices=3;HideOfflineDevices=true;SurfaceMode="auto_blend";OpacityPercent=100;ScaleMode="standard";
            LayoutMode="standard";AutoCrowdFallback=true;MirrorOtherMonitors=true;MonitorOverrides=new List<TaskbarMonitorOverride>();EarbudsDisplayMode="inline";
            DockSide="right";PrioritizeLowestBattery=false;OfflineDisplayMode="sleep_label";
            ShowNetworkSpeed=false;ShowDiskRead=false;PreferDevicePhoto=null;DisableStudioShell=false;
        }
        public TaskbarOverlaySettings Clone(){
            var copy=(TaskbarOverlaySettings)MemberwiseClone();
            copy.MonitorOverrides=new List<TaskbarMonitorOverride>();
            if(MonitorOverrides!=null)foreach(var o in MonitorOverrides)if(o!=null)copy.MonitorOverrides.Add(o.Clone());
            return copy;
        }
        internal static string NormalizeScaleMode(string mode) {
            return String.Equals(mode, "large", StringComparison.OrdinalIgnoreCase) ? "large" : "standard";
        }
        internal static string NormalizeLayoutMode(string mode) {
            return String.Equals(mode, "stacked", StringComparison.OrdinalIgnoreCase) ? "stacked" : "standard";
        }
        internal static string NormalizeEarbudsDisplayMode(string mode) {
            if (String.Equals(mode, "stacked", StringComparison.OrdinalIgnoreCase)) return "stacked";
            if (String.Equals(mode, "lowest", StringComparison.OrdinalIgnoreCase)) return "lowest";
            return "inline";
        }
        internal static string NormalizeDockSide(string side) {
            return String.Equals(side, "left", StringComparison.OrdinalIgnoreCase) ? "left" : "right";
        }
        internal static string NormalizeOfflineDisplayMode(string mode) {
            return String.Equals(mode, "dimmed_percent", StringComparison.OrdinalIgnoreCase) ? "dimmed_percent" : "sleep_label";
        }
        internal TaskbarMonitorOverride FindMonitorOverride(string monitorDeviceName) {
            if(String.IsNullOrWhiteSpace(monitorDeviceName)||MonitorOverrides==null)return null;
            string norm=monitorDeviceName.Trim();
            for(int i=0;i<MonitorOverrides.Count;i++) {
                var o=MonitorOverrides[i];
                if(o!=null&&String.Equals(o.MonitorDeviceName,norm,StringComparison.OrdinalIgnoreCase))return o;
            }
            return null;
        }
        internal TaskbarMonitorOverride GetOrCreateMonitorOverride(string monitorDeviceName) {
            if(String.IsNullOrWhiteSpace(monitorDeviceName))return null;
            string norm=monitorDeviceName.Trim();
            var existing=FindMonitorOverride(norm);
            if(existing!=null)return existing;
            if(MonitorOverrides==null)MonitorOverrides=new List<TaskbarMonitorOverride>();
            var created=new TaskbarMonitorOverride { MonitorDeviceName=norm, OffsetX=OffsetX, Enabled=true };
            MonitorOverrides.Add(created);
            return created;
        }
        internal int EffectiveOffsetX(string monitorDeviceName) {
            if(MirrorOtherMonitors)return OffsetX;
            var o=FindMonitorOverride(monitorDeviceName);
            return o!=null?o.OffsetX:OffsetX;
        }
        internal string EffectiveDockSide(string monitorDeviceName) {
            if(MirrorOtherMonitors)return NormalizeDockSide(DockSide);
            var o=FindMonitorOverride(monitorDeviceName);
            return o!=null&&!String.IsNullOrWhiteSpace(o.DockSide)?NormalizeDockSide(o.DockSide):NormalizeDockSide(DockSide);
        }
        internal string EffectiveLayoutMode(string monitorDeviceName) {
            if(MirrorOtherMonitors)return NormalizeLayoutMode(LayoutMode);
            var o=FindMonitorOverride(monitorDeviceName);
            return o!=null&&!String.IsNullOrWhiteSpace(o.LayoutMode)?NormalizeLayoutMode(o.LayoutMode):NormalizeLayoutMode(LayoutMode);
        }
        internal string EffectiveOverlayStyle(string monitorDeviceName,string globalStyle) {
            if(MirrorOtherMonitors)return AtkBatteryTray.MicroAnimationEngine.NormalizeStyle(globalStyle);
            var o=FindMonitorOverride(monitorDeviceName);
            return o!=null&&!String.IsNullOrWhiteSpace(o.OverlayStyle)?AtkBatteryTray.MicroAnimationEngine.NormalizeStyle(o.OverlayStyle):AtkBatteryTray.MicroAnimationEngine.NormalizeStyle(globalStyle);
        }
        internal IList<string> EffectiveDeviceOrder(string monitorDeviceName) {
            if(MirrorOtherMonitors)return null;
            var o=FindMonitorOverride(monitorDeviceName);
            return o!=null&&o.DeviceOrder!=null&&o.DeviceOrder.Count>0?o.DeviceOrder:null;
        }
        internal bool EffectiveMonitorEnabled(string monitorDeviceName) {
            if(MirrorOtherMonitors)return true;
            var o=FindMonitorOverride(monitorDeviceName);
            return o==null||o.Enabled;
        }
        internal void Normalize() {
            MaxDevices=Math.Max(1,Math.Min(MaxAllowedDevices,MaxDevices));
            DockSide=NormalizeDockSide(DockSide);
            OffsetX=DockSide=="left" ? Math.Max(0,Math.Min(1200,OffsetX)) : Math.Max(-1200,Math.Min(0,OffsetX));
            SurfaceMode=AtkBatteryTray.BackdropColorSampler.NormalizeSurfaceMode(SurfaceMode);
            OpacityPercent=Math.Max(0,Math.Min(100,OpacityPercent));
            ScaleMode=NormalizeScaleMode(ScaleMode);
            LayoutMode=NormalizeLayoutMode(LayoutMode);
            EarbudsDisplayMode=NormalizeEarbudsDisplayMode(EarbudsDisplayMode);
            OfflineDisplayMode=NormalizeOfflineDisplayMode(OfflineDisplayMode);
            CustomBackgroundColor=AtkBatteryTray.BackdropColorSampler.NormalizeHexColor(CustomBackgroundColor);
            CustomTextColor=AtkBatteryTray.BackdropColorSampler.NormalizeHexColor(CustomTextColor);
            MonitorDeviceName=DeviceSettings.CleanBoundedText(MonitorDeviceName,128);
            if(MonitorOverrides==null)MonitorOverrides=new List<TaskbarMonitorOverride>();
            var cleanOverrides=new List<TaskbarMonitorOverride>();
            var seenMons=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(int i=0;i<MonitorOverrides.Count&&cleanOverrides.Count<16;i++) {
                var ov=MonitorOverrides[i];
                if(ov==null)continue;
                ov.Normalize(DockSide);
                if(String.IsNullOrEmpty(ov.MonitorDeviceName))continue;
                if(seenMons.Add(ov.MonitorDeviceName))cleanOverrides.Add(ov);
            }
            MonitorOverrides=cleanOverrides;
        }
    }
    [DataContract]
    public sealed class AudioEndpointBindings {
        [DataMember(Order=0, EmitDefaultValue=false)] public string SpeakerEndpointId;
        [DataMember(Order=1, EmitDefaultValue=false)] public string HeadsetEndpointId;
        [DataMember(Order=2, EmitDefaultValue=false)] public string MicrophoneEndpointId;
        public AudioEndpointBindings Clone(){return new AudioEndpointBindings {SpeakerEndpointId=SpeakerEndpointId,HeadsetEndpointId=HeadsetEndpointId,MicrophoneEndpointId=MicrophoneEndpointId};}
        public string EndpointFor(string role) {
            if(role=="speaker")return SpeakerEndpointId;if(role=="headset")return HeadsetEndpointId;if(role=="microphone")return MicrophoneEndpointId;
            throw new ArgumentException("Unknown audio role","role");
        }
        public void SetEndpoint(string role,string id) {
            id=String.IsNullOrWhiteSpace(id)?null:id;
            if(id!=null&&id.Length>4096)throw new ArgumentException("Audio endpoint ID is too long","id");
            if(role=="speaker")SpeakerEndpointId=id;else if(role=="headset")HeadsetEndpointId=id;else if(role=="microphone")MicrophoneEndpointId=id;
            else throw new ArgumentException("Unknown audio role","role");
        }
    }
    [DataContract]
    public sealed class AudioHotkeySettings {
        [DataMember(Order=0, EmitDefaultValue=false)] public string ToggleOutput;
        [DataMember(Order=1, EmitDefaultValue=false)] public string SwitchSpeaker;
        [DataMember(Order=2, EmitDefaultValue=false)] public string SwitchHeadset;
        [DataMember(Order=3, EmitDefaultValue=false)] public string ToggleMicMute;
        public AudioHotkeySettings Clone() {
            return new AudioHotkeySettings {
                ToggleOutput = ToggleOutput,
                SwitchSpeaker = SwitchSpeaker,
                SwitchHeadset = SwitchHeadset,
                ToggleMicMute = ToggleMicMute
            };
        }
        public string ForSlot(string slot) {
            if(slot=="toggle")return ToggleOutput;
            if(slot=="speaker")return SwitchSpeaker;
            if(slot=="headset")return SwitchHeadset;
            if(slot=="mic_mute")return ToggleMicMute;
            throw new ArgumentException("Unknown audio hotkey slot", "slot");
        }
        public void SetSlot(string slot, string value) {
            string normalized = String.IsNullOrWhiteSpace(value) ? null : AtkBatteryTray.GlobalHotkeySpec.Normalize(value);
            if(slot=="toggle")ToggleOutput=normalized;
            else if(slot=="speaker")SwitchSpeaker=normalized;
            else if(slot=="headset")SwitchHeadset=normalized;
            else if(slot=="mic_mute")ToggleMicMute=normalized;
            else throw new ArgumentException("Unknown audio hotkey slot", "slot");
        }
        public void Normalize() {
            ToggleOutput = AtkBatteryTray.GlobalHotkeySpec.Normalize(ToggleOutput);
            SwitchSpeaker = AtkBatteryTray.GlobalHotkeySpec.Normalize(SwitchSpeaker);
            SwitchHeadset = AtkBatteryTray.GlobalHotkeySpec.Normalize(SwitchHeadset);
            ToggleMicMute = AtkBatteryTray.GlobalHotkeySpec.Normalize(ToggleMicMute);
            if(SwitchSpeaker!=null&&String.Equals(SwitchSpeaker,ToggleOutput,StringComparison.OrdinalIgnoreCase))SwitchSpeaker=null;
            if(SwitchHeadset!=null&&(String.Equals(SwitchHeadset,ToggleOutput,StringComparison.OrdinalIgnoreCase)||String.Equals(SwitchHeadset,SwitchSpeaker,StringComparison.OrdinalIgnoreCase)))SwitchHeadset=null;
            if(ToggleMicMute!=null&&(String.Equals(ToggleMicMute,ToggleOutput,StringComparison.OrdinalIgnoreCase)||String.Equals(ToggleMicMute,SwitchSpeaker,StringComparison.OrdinalIgnoreCase)||String.Equals(ToggleMicMute,SwitchHeadset,StringComparison.OrdinalIgnoreCase)))ToggleMicMute=null;
        }
    }

    // 展示墙统一品类目录（保留既有 8 类代码，扩建 9 类桌面与核心硬件品类；旧配置 100% 向后兼容）。
    internal static class ShowcaseKindCatalog {
        internal static readonly string[] AllCodes = new[] {
            "keyboard", "mouse", "monitor", "gpu", "cpu", "pc_case",
            "headset", "earbuds", "mic", "speaker", "audio_interface",
            "gamepad", "mousepad", "lightbar", "dock", "chair", "other"
        };

        internal static readonly string[] AllLabels = new[] {
            "键盘", "鼠标", "显示器", "显卡", "处理器", "主机 / 机箱",
            "头戴耳机", "真无线耳机", "独立麦克风", "音箱 / 扬声器", "声卡 / 解码耳放",
            "手柄", "鼠标垫", "屏幕挂灯 / 氛围灯", "拓展坞 / 分线器", "人体工学椅", "其他桌搭"
        };

        internal static string Normalize(string kind) {
            if (String.IsNullOrWhiteSpace(kind)) return "other";
            string k = kind.Trim().ToLowerInvariant();
            for (int i = 0; i < AllCodes.Length; i++) {
                if (String.Equals(AllCodes[i], k, StringComparison.Ordinal)) return AllCodes[i];
            }
            return "other";
        }

        internal static string LabelFor(string kind) {
            string k = Normalize(kind);
            for (int i = 0; i < AllCodes.Length; i++) {
                if (String.Equals(AllCodes[i], k, StringComparison.Ordinal)) return AllLabels[i];
            }
            return "其他桌搭";
        }

        internal static string BadgeCodeFor(string kind) {
            switch (Normalize(kind)) {
                case "keyboard": return "KEYBD";
                case "mouse": return "MOUSE";
                case "monitor": return "MONITOR";
                case "gpu": return "GPU";
                case "cpu": return "CPU";
                case "pc_case": return "PC CASE";
                case "headset": return "HEADSET";
                case "earbuds": return "EARBUDS";
                case "mic": return "MIC";
                case "speaker": return "SPEAKER";
                case "audio_interface": return "DAC / AMP";
                case "gamepad": return "GAMEPAD";
                case "mousepad": return "MOUSEPAD";
                case "lightbar": return "LIGHTBAR";
                case "dock": return "DOCK";
                case "chair": return "CHAIR";
                default: return "GEAR";
            }
        }

        internal static string SectionFor(string kind) {
            switch (Normalize(kind)) {
                case "monitor":
                case "gpu":
                case "cpu":
                case "pc_case":
                    return "core";
                case "keyboard":
                case "mouse":
                case "gamepad":
                case "mousepad":
                    return "control";
                default:
                    return "ambient";
            }
        }

        internal static string SectionLabelFor(string section) {
            if (String.Equals(section, "core", StringComparison.Ordinal)) return "CORE · 核心硬件";
            if (String.Equals(section, "control", StringComparison.Ordinal)) return "CONTROL · 操控外设";
            return "AMBIENT · 影音桌搭";
        }

        internal static int SectionOrder(string kind) {
            string sec = SectionFor(kind);
            if (sec == "core") return 0;
            if (sec == "control") return 1;
            return 2;
        }

        internal static int HeroWeightFor(string kind) {
            switch (Normalize(kind)) {
                case "monitor": return 100;
                case "gpu": return 96;
                case "pc_case": return 92;
                case "cpu": return 86;
                case "keyboard": return 80;
                case "mouse": return 78;
                case "headset": return 72;
                case "speaker": return 70;
                case "mic": return 68;
                case "audio_interface": return 66;
                case "gamepad": return 65;
                case "earbuds": return 64;
                case "chair": return 60;
                case "lightbar": return 58;
                case "mousepad": return 54;
                case "dock": return 52;
                default: return 40;
            }
        }

        internal static bool IsKnownIconKind(string kind) {
            if (String.IsNullOrWhiteSpace(kind)) return false;
            string k = kind.Trim().ToLowerInvariant();
            if (k == "phone") return true;
            return k != "other" && Normalize(k) == k;
        }
    }

    [DataContract]
    public sealed class ShowcaseDeviceEntry {
        [DataMember(Order=0)] public string Id;
        [DataMember(Order=1)] public string Name;
        [DataMember(Order=2, EmitDefaultValue=false)] public string Kind = "other";
        [DataMember(Order=3, EmitDefaultValue=false)] public string Subtitle;
        [DataMember(Order=4, EmitDefaultValue=false)] public string TransportLabel;
        [DataMember(Order=5, EmitDefaultValue=false)] public int? VendorId;
        [DataMember(Order=6, EmitDefaultValue=false)] public int? ProductId;
        [DataMember(Order=7, EmitDefaultValue=false)] public string AudioRole = "none";
        [DataMember(Order=8, EmitDefaultValue=false)] public string OutputEndpointId;
        [DataMember(Order=9, EmitDefaultValue=false)] public string InputEndpointId;
        [DataMember(Order=10, EmitDefaultValue=false)] public bool ShowInTrayPanel;
        [DataMember(Order=11, EmitDefaultValue=false)] public bool Hidden;
        [DataMember(Order=12, EmitDefaultValue=false)] public string ActionType = "none"; // "none" | "url" | "scene" | "photo"
        [DataMember(Order=13, EmitDefaultValue=false)] public string ActionTarget;
        [DataMember(Order=14, EmitDefaultValue=false)] public string BadgeTag;
        [DataMember(Order=15, EmitDefaultValue=false)] public string SpecsText;
        [DataMember(Order=16, EmitDefaultValue=false)] public string AcquiredDate;
        [DataMember(Order=17, EmitDefaultValue=false)] public string CreatedUtc;
        [DataMember(Order=18, EmitDefaultValue=false)] public string AmbientStyle = "none"; // "none" | "subtle" | "gold" | "aurora" | "obsidian" | "sakura" | "cyber"

        internal bool HasAudioCapability {
            get {
                string role = NormalizeAudioRole(AudioRole);
                if (role == "output") return !String.IsNullOrWhiteSpace(OutputEndpointId);
                if (role == "input") return !String.IsNullOrWhiteSpace(InputEndpointId);
                if (role == "combo") return !String.IsNullOrWhiteSpace(OutputEndpointId) || !String.IsNullOrWhiteSpace(InputEndpointId);
                return false;
            }
        }

        internal static string NormalizeKind(string kind) {
            return ShowcaseKindCatalog.Normalize(kind);
        }

        internal static string NormalizeAudioRole(string role) {
            if (String.IsNullOrWhiteSpace(role)) return "none";
            string r = role.Trim().ToLowerInvariant();
            if (r == "output" || r == "input" || r == "combo") return r;
            return "none";
        }

        internal static string NormalizeActionType(string type) {
            if (String.IsNullOrWhiteSpace(type)) return "none";
            string t = type.Trim().ToLowerInvariant();
            if (t == "url" || t == "scene" || t == "photo") return t;
            return "none";
        }

        internal static string NormalizeAmbientStyle(string style) {
            if (String.IsNullOrWhiteSpace(style)) return "none";
            string s = style.Trim().ToLowerInvariant();
            if (s == "subtle" || s == "gold" || s == "aurora" || s == "obsidian" || s == "sakura" || s == "cyber") return s;
            return "none";
        }

        internal static bool IsSupporterOnlyAmbientStyle(string style) {
            string s = NormalizeAmbientStyle(style);
            return s == "gold" || s == "aurora" || s == "obsidian" || s == "sakura" || s == "cyber";
        }

        internal string EffectiveAmbientStyle(SupporterBadgeInfo badge) {
            string s = NormalizeAmbientStyle(AmbientStyle);
            if (IsSupporterOnlyAmbientStyle(s) && badge == null) return "subtle";
            return s;
        }

        internal static bool IsSafeActionUrl(string url) {
            if (String.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 256) return false;
            for (int i = 0; i < trimmed.Length; i++) {
                char c = trimmed[i];
                if (Char.IsControl(c) || Char.IsWhiteSpace(c) || c == '\\') return false;
            }
            Uri parsed;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out parsed)) return false;
            if (!String.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) return false;
            return !String.IsNullOrEmpty(parsed.Host) && parsed.UserInfo.Length == 0;
        }

        internal static string CleanIsoDate(string raw) {
            if (String.IsNullOrWhiteSpace(raw)) return null;
            DateTime dt;
            if (!DateTime.TryParseExact(raw.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out dt)) return null;
            if (dt.Year < 2000 || dt.Year > 2100) return null;
            return dt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }

        internal int CompanionDays(DateTime todayLocal) {
            string anchor = CleanIsoDate(AcquiredDate) ?? CleanIsoDate(CreatedUtc);
            if (String.IsNullOrEmpty(anchor)) return 0;
            DateTime start;
            if (!DateTime.TryParseExact(anchor, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out start)) return 0;
            int days = (todayLocal.Date - start.Date).Days + 1;
            return days < 1 ? 1 : (days > 99999 ? 99999 : days);
        }

        internal string FormatCompanionDays(DateTime todayLocal) {
            int days = CompanionDays(todayLocal);
            return days > 0 ? ("相伴 " + days.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 天") : "";
        }

        internal string FormatCardSubtitle(DateTime todayLocal, bool compact = false) {
            string tag = DeviceSettings.CleanBoundedText(BadgeTag, 16);
            string daysText = FormatCompanionDays(todayLocal);
            if (!String.IsNullOrEmpty(tag) && !String.IsNullOrEmpty(daysText)) return tag + " · " + daysText;
            if (!String.IsNullOrEmpty(tag)) return tag;
            if (!compact && !String.IsNullOrEmpty(SpecsText) && !String.IsNullOrEmpty(daysText)) return DeviceSettings.CleanBoundedText(SpecsText, 32) + " · " + daysText;
            if (!String.IsNullOrEmpty(daysText)) return String.IsNullOrWhiteSpace(Subtitle) ? daysText : (Subtitle.Trim() + " · " + daysText);
            return String.IsNullOrWhiteSpace(Subtitle) ? "桌面展示" : Subtitle.Trim();
        }

        internal string FormatInspectorTooltip(DateTime todayLocal) {
            var parts = new List<string>();
            if (!String.IsNullOrWhiteSpace(Name)) parts.Add(Name.Trim());
            if (!String.IsNullOrWhiteSpace(BadgeTag)) parts.Add("[" + BadgeTag.Trim() + "]");
            string head = String.Join(" ", parts.ToArray());
            var lines = new List<string>();
            if (!String.IsNullOrEmpty(head)) lines.Add(head);
            if (!String.IsNullOrWhiteSpace(SpecsText)) lines.Add(SpecsText.Trim());
            string daysText = FormatCompanionDays(todayLocal);
            if (!String.IsNullOrEmpty(daysText)) {
                string acq = CleanIsoDate(AcquiredDate);
                lines.Add(daysText + (acq != null ? "（入手 " + acq + "）" : ""));
            }
            string act = NormalizeActionType(ActionType);
            if (act == "url" && IsSafeActionUrl(ActionTarget)) lines.Add("点击打开网页/驱动链接");
            else if (act == "scene" && !String.IsNullOrWhiteSpace(ActionTarget)) lines.Add("点击切换场景联动");
            else if (act == "photo") lines.Add("点击查看高清铭牌大图");
            return String.Join("\n", lines.ToArray());
        }

        public ShowcaseDeviceEntry Clone() {
            return new ShowcaseDeviceEntry {
                Id = Id,
                Name = Name,
                Kind = Kind,
                Subtitle = Subtitle,
                TransportLabel = TransportLabel,
                VendorId = VendorId,
                ProductId = ProductId,
                AudioRole = AudioRole,
                OutputEndpointId = OutputEndpointId,
                InputEndpointId = InputEndpointId,
                ShowInTrayPanel = ShowInTrayPanel,
                Hidden = Hidden,
                ActionType = ActionType,
                ActionTarget = ActionTarget,
                BadgeTag = BadgeTag,
                SpecsText = SpecsText,
                AcquiredDate = AcquiredDate,
                CreatedUtc = CreatedUtc,
                AmbientStyle = AmbientStyle
            };
        }
    }

    [DataContract]
    public sealed class AudioBindings {
        [DataMember(Order=0)] public int SchemaVersion = 1;
        [DataMember(Order=1, EmitDefaultValue=false)] public string SpeakerEndpointId;
        [DataMember(Order=2, EmitDefaultValue=false)] public string HeadsetEndpointId;
        [DataMember(Order=3, EmitDefaultValue=false)] public string MicrophoneEndpointId;
        [DataMember(Order=4, EmitDefaultValue=false)] public string TraySource = "active";
        [DataMember(Order=5)] public bool LowBatteryNotifications = true;
        [DataMember(Order=6)] public string Theme = "auto";
        [DataMember(Order=7)] public bool ReducedMotion;
        [DataMember(Order=8)] public bool RememberReadings = true;
        [DataMember(Order=9)] public int WarningThreshold = 20;
        [DataMember(Order=10)] public string MouseAlias = "ATK A9 Air+";
        [DataMember(Order=11)] public string HeadsetAlias = "HyperX Cloud Alpha";
        [DataMember(Order=12)] public int BackgroundSeconds = 60;
        [DataMember(Order=13)] public Dictionary<string,string> DeviceAliases = new Dictionary<string,string>();
        [DataMember(Order=14, EmitDefaultValue=false)] public string TrayDeviceId;
        [DataMember(Order=15, EmitDefaultValue=false)] public List<string> HiddenDeviceIds = new List<string>();
        [DataMember(Order=16, EmitDefaultValue=false)] public List<string> DeviceOrder = new List<string>();
        [DataMember(Order=17, EmitDefaultValue=false)] public Dictionary<string,AudioEndpointBindings> AudioDeviceBindings = new Dictionary<string,AudioEndpointBindings>();
        [DataMember(Order=18, EmitDefaultValue=false)] public bool ExplicitAudioBindingsOnly;
        [DataMember(Order=19)] public bool VolumeCollapsed = true;
        [DataMember(Order=20)] public bool AutoCheckUpdates = true;
        [DataMember(Order=21)] public string ThemeStyle = "ocean";
        [DataMember(Order=22, EmitDefaultValue=false)] public List<TrayGroup> TrayGroups = new List<TrayGroup>();
        [DataMember(Order=23)] public string TrayIconStyle = "number";
        [DataMember(Order=24, EmitDefaultValue=false)] public bool TrayGroupHintShown;
        [DataMember(Order=25, EmitDefaultValue=false)] public TrayIconPosition LastTrayIconPosition;
        [DataMember(Order=26)] public bool ShowUpdateBadge = true;
        [DataMember(Order=27)] public bool CheckFeedbackReplies = true;
        [DataMember(Order=28)] public bool IncludeBetaUpdates = true;
        [DataMember(Order=29)] public string FontSize = "normal";
        [DataMember(Order=30)] public string PanelLayout = "ring";
        [DataMember(Order=31)] public bool AutoDetectMoreDevices = true;
        [DataMember(Order=32, EmitDefaultValue=false)] public WindowBoundsState ControlCenterBounds;
        [DataMember(Order=33, EmitDefaultValue=false)] public DesktopWidgetSettings DesktopWidget = new DesktopWidgetSettings();
        [DataMember(Order=34, EmitDefaultValue=false)] public LocalApiSettings LocalApi = new LocalApiSettings();
        [DataMember(Order=35, EmitDefaultValue=false)] public TaskbarOverlaySettings TaskbarOverlay = new TaskbarOverlaySettings();
        [DataMember(Order=36, EmitDefaultValue=false)] public bool HideTrayIcon;
        [DataMember(Order=37, EmitDefaultValue=false)] public string UpdateInstallDirectory;
        [DataMember(Order=38, EmitDefaultValue=false)] public bool SkinPluginAutoStart;
        [DataMember(Order=39)] public bool DpiControlEnabled = true;
        [DataMember(Order=40, EmitDefaultValue=false)] public AudioHotkeySettings AudioHotkeys = new AudioHotkeySettings();
        [DataMember(Order=41)] public int CriticalThreshold = 10;
        [DataMember(Order=42)] public bool CriticalBatteryNotifications = true;
        [DataMember(Order=43)] public string DevicesOverviewLayout = "grid";
        [DataMember(Order=44, EmitDefaultValue=false)] public List<string> MutedNotificationDeviceIds = new List<string>();
        [DataMember(Order=45, EmitDefaultValue=false)] public Dictionary<string,int> DeviceThresholds = new Dictionary<string,int>();
        [DataMember(Order=46, EmitDefaultValue=false)] public bool FullChargeNotifications;
        [DataMember(Order=47)] public string DeviceSortMode = "manual";
        [DataMember(Order=48, EmitDefaultValue=false)] public bool ChargingNotifications;
        [DataMember(Order=49)] public string TaskbarOverlayStyle = "native";
        [DataMember(Order=50)] public string BatterySemanticColorMode = "neutral";
        [DataMember(Order=51)] public bool EnableMicroAnimations = true;
        [DataMember(Order=52, EmitDefaultValue=false)] public List<string> KnownAdaptedDeviceIds = new List<string>();
        [DataMember(Order=53)] public bool PausePollingInFullscreen = true;
        [DataMember(Order=54, EmitDefaultValue=false)] public bool OnboardingDismissed;
        [DataMember(Order=55, EmitDefaultValue=false)] public bool AutoStartInitialized;
        [DataMember(Order=56, EmitDefaultValue=false)] public string PrimaryTrayGroupName;
        [DataMember(Order=57)] public string AutoSwitchHeadsetAudio = "off";
        [DataMember(Order=58, EmitDefaultValue=false)] public List<DeviceMergePair> ManualMergedPairs = new List<DeviceMergePair>();
        [DataMember(Order=59)] public bool SuggestDuplicateMerge = true;
        [DataMember(Order=60, EmitDefaultValue=false)] public List<string> DismissedMergePromptKeys = new List<string>();
        [DataMember(Order=61, EmitDefaultValue=false)] public GamepadVibrationAlertSettings GamepadVibrationAlert = new GamepadVibrationAlertSettings();
        [DataMember(Order=62, EmitDefaultValue=false)] public LowBatterySoundAlertSettings LowBatterySoundAlert = new LowBatterySoundAlertSettings();
        [DataMember(Order=63, EmitDefaultValue=false)] public Dictionary<string,string> DeviceCustomIcons = new Dictionary<string,string>();
        [DataMember(Order=64, EmitDefaultValue=false)] public bool PinHoverCardOnClick;
        [DataMember(Order=65)] public string Language = "zh-CN";
        [DataMember(Order=66, EmitDefaultValue=false)] public Dictionary<string,int[]> DeviceCustomDpiStages = new Dictionary<string,int[]>();
        [DataMember(Order=67, EmitDefaultValue=false)] public Dictionary<string,string> AppAudioRoutes = new Dictionary<string,string>();
        [DataMember(Order=68)] public string BatteryEstimateMode = "daily";
        [DataMember(Order=69, EmitDefaultValue=false)] public bool InlineAppVolume;
        [DataMember(Order=70, EmitDefaultValue=false)] public string SupporterToken;
        [DataMember(Order=71, EmitDefaultValue=false)] public string SupporterBadgeStyle;
        [DataMember(Order=72, EmitDefaultValue=false)] public bool HideSupporterBadge;
        [DataMember(Order=73, EmitDefaultValue=false)] public List<string> HiddenNoBatteryDeviceIds = new List<string>();
        [DataMember(Order=74, EmitDefaultValue=false)] public bool AlwaysShowAudioSwitchCard;
        [DataMember(Order=75, EmitDefaultValue=false)] public bool HideMainPanelVolume;
        [DataMember(Order=76, EmitDefaultValue=false)] public Dictionary<string,string> DeviceCustomCardImages = new Dictionary<string,string>();
        [DataMember(Order=77, EmitDefaultValue=false)] public Dictionary<string,string> DeviceCustomCardImageFits = new Dictionary<string,string>();
        [DataMember(Order=78, EmitDefaultValue=false)] public List<ShowcaseDeviceEntry> ShowcaseDevices = new List<ShowcaseDeviceEntry>();
        [DataMember(Order=79, EmitDefaultValue=false)] public string SupporterBadgeTheme;
        [DataMember(Order=80, EmitDefaultValue=false)] public WebhookAlertSettings WebhookAlert = new WebhookAlertSettings();
        [DataMember(Order=81, EmitDefaultValue=false)] public SceneAutomationSettings SceneAutomation = new SceneAutomationSettings();
        [DataMember(Order=82, EmitDefaultValue=false)] public string PopupDeviceVisualMode = "photo";
        [DataMember(Order=83, EmitDefaultValue=false)] public int ChargeGuardTargetPercent;
        [DataMember(Order=86, EmitDefaultValue=false)] public bool SkinPluginShowDevicePhotos;
        [DataMember(Order=87, EmitDefaultValue=false)] public bool KeepOfflineDevicesVisible;
        [DataMember(Order=88, EmitDefaultValue=false)] public string PopupSupporterMode = "card";
        [DataMember(Order=89, EmitDefaultValue=false)] public string SupporterActivationLease;
        [DataMember(Order=90, EmitDefaultValue=false)] public string SupporterLastQqNumber;
        [DataMember(Order=91, EmitDefaultValue=false)] public string SupporterOffline2faTag;
        [DataMember(Order=92, EmitDefaultValue=false)] public string SupporterOffline2faSecret;
        [DataMember(Order=93, EmitDefaultValue=false)] public string SupporterVipGroupId;
        [DataMember(Order=94, EmitDefaultValue=false)] public string SupporterVipGroupName;
        [DataMember(Order=95)] public string VisualTactileMode = "standard";
        [DataMember(Order=96, EmitDefaultValue=false)] public bool EnableMicroSounds;
        [DataMember(Order=97, EmitDefaultValue=false)] public bool AllowCompanionAudioControl;
        [DataMember(Order=98, EmitDefaultValue=false)] public LowBatteryEcoSettings LowBatteryEco = new LowBatteryEcoSettings();
        [DataMember(Order=99, EmitDefaultValue=false)] public Dictionary<string,string> DeviceKindOverrides = new Dictionary<string,string>();
        internal static string NormalizeVisualTactileMode(string mode) {
            if (String.Equals(mode, "minimal", StringComparison.OrdinalIgnoreCase)) return "minimal";
            if (String.Equals(mode, "vivid", StringComparison.OrdinalIgnoreCase)) return "vivid";
            return "standard";
        }
        internal static string NormalizePopupSupporterMode(string mode) {
            if (String.Equals(mode, "compact", StringComparison.OrdinalIgnoreCase)) return "compact";
            if (String.Equals(mode, "off", StringComparison.OrdinalIgnoreCase)) return "off";
            return "card";
        }
        internal static int NormalizeChargeGuardTargetPercent(int raw) {
            if (raw == 80 || raw == 85 || raw == 90) return raw;
            return 0;
        }
        internal static string NormalizePopupDeviceVisualMode(string mode) {
            if (String.Equals(mode, "icon", StringComparison.OrdinalIgnoreCase)) return "icon";
            if (String.Equals(mode, "photo_everywhere", StringComparison.OrdinalIgnoreCase)) return "photo_everywhere";
            return "photo";
        }
        internal static bool IsShowcaseDeviceKey(string deviceId) {
            return !String.IsNullOrWhiteSpace(deviceId) && deviceId.Trim().StartsWith("showcase:", StringComparison.OrdinalIgnoreCase);
        }
        internal bool IsNoBatteryDeviceHidden(string hideKey) {
            return !String.IsNullOrEmpty(hideKey) && HiddenNoBatteryDeviceIds != null && HiddenNoBatteryDeviceIds.Contains(hideKey);
        }
        internal static string NormalizeBatteryEstimateMode(string mode) {
            if(mode!=null&&String.Equals(mode.Trim(),"active",StringComparison.OrdinalIgnoreCase))return "active";
            return "daily";
        }
        internal static string NormalizeAutoSwitchHeadsetAudio(string mode) {
            if(String.Equals(mode,"connect",StringComparison.OrdinalIgnoreCase))return "connect";
            if(String.Equals(mode,"connect_and_restore",StringComparison.OrdinalIgnoreCase))return "connect_and_restore";
            return "off";
        }
        // Legacy omitted-field migration contract: old JSON files written before TraySource="active",
        // VolumeCollapsed=true, and LowBatteryNotifications=true existed preserve their prior defaults.
        [OnDeserializing] void Defaults(StreamingContext context) {
            Theme="auto";ThemeStyle="ocean";FontSize="normal";PanelLayout="ring";TraySource="mouse";LowBatteryNotifications=false;VolumeCollapsed=false;RememberReadings=true;WarningThreshold=20;AutoCheckUpdates=true;ShowUpdateBadge=true;CheckFeedbackReplies=true;IncludeBetaUpdates=true;AutoDetectMoreDevices=true;DpiControlEnabled=true;
            CriticalThreshold=10;CriticalBatteryNotifications=true;DevicesOverviewLayout="grid";DeviceSortMode="manual";
            TaskbarOverlayStyle="native";BatterySemanticColorMode="neutral";EnableMicroAnimations=true;
            VisualTactileMode="standard";EnableMicroSounds=false;AllowCompanionAudioControl=false;
            PausePollingInFullscreen=true;OnboardingDismissed=false;AutoStartInitialized=false;AutoSwitchHeadsetAudio="off";
            SuggestDuplicateMerge=true;ManualMergedPairs=new List<DeviceMergePair>();DismissedMergePromptKeys=new List<string>();
            GamepadVibrationAlert=new GamepadVibrationAlertSettings();LowBatterySoundAlert=new LowBatterySoundAlertSettings();LowBatteryEco=new LowBatteryEcoSettings();
            WebhookAlert=new WebhookAlertSettings();SceneAutomation=new SceneAutomationSettings();PopupDeviceVisualMode="photo";
            ChargeGuardTargetPercent=0;SkinPluginShowDevicePhotos=false;KeepOfflineDevicesVisible=false;PopupSupporterMode="card";
            DeviceCustomIcons=new Dictionary<string,string>();DeviceCustomCardImages=new Dictionary<string,string>();DeviceCustomCardImageFits=new Dictionary<string,string>();DeviceKindOverrides=new Dictionary<string,string>();PinHoverCardOnClick=false;Language="zh-CN";
            DeviceCustomDpiStages=new Dictionary<string,int[]>();AppAudioRoutes=new Dictionary<string,string>();
            BatteryEstimateMode="daily";InlineAppVolume=false;AlwaysShowAudioSwitchCard=false;HideMainPanelVolume=false;
            MouseAlias="ATK A9 Air+";HeadsetAlias="HyperX Cloud Alpha";BackgroundSeconds=60;
            DeviceAliases=new Dictionary<string,string>();
            HiddenDeviceIds=new List<string>();HiddenNoBatteryDeviceIds=new List<string>();DeviceOrder=new List<string>();AudioDeviceBindings=new Dictionary<string,AudioEndpointBindings>();
            ShowcaseDevices=new List<ShowcaseDeviceEntry>();
            MutedNotificationDeviceIds=new List<string>();DeviceThresholds=new Dictionary<string,int>();
            KnownAdaptedDeviceIds=new List<string>();
            TrayGroups=new List<TrayGroup>();TrayIconStyle="number";
            DesktopWidget=new DesktopWidgetSettings();
            LocalApi=new LocalApiSettings();
            TaskbarOverlay=new TaskbarOverlaySettings();
            AudioHotkeys=new AudioHotkeySettings();
        }

        public AudioBindings Clone() {
            var copy=new AudioBindings { SchemaVersion=SchemaVersion,
                SpeakerEndpointId=SpeakerEndpointId, HeadsetEndpointId=HeadsetEndpointId,
                MicrophoneEndpointId=MicrophoneEndpointId, TraySource=TraySource,TrayDeviceId=TrayDeviceId,
                LowBatteryNotifications=LowBatteryNotifications,Theme=Theme,ThemeStyle=ThemeStyle,FontSize=FontSize,PanelLayout=PanelLayout,ReducedMotion=ReducedMotion,VolumeCollapsed=VolumeCollapsed,AutoCheckUpdates=AutoCheckUpdates,ShowUpdateBadge=ShowUpdateBadge,CheckFeedbackReplies=CheckFeedbackReplies,IncludeBetaUpdates=IncludeBetaUpdates,AutoDetectMoreDevices=AutoDetectMoreDevices,
                RememberReadings=RememberReadings,WarningThreshold=WarningThreshold,MouseAlias=MouseAlias,
                HeadsetAlias=HeadsetAlias,BackgroundSeconds=BackgroundSeconds,DeviceAliases=DeviceAliases==null?new Dictionary<string,string>():new Dictionary<string,string>(DeviceAliases),
                HiddenDeviceIds=HiddenDeviceIds==null?new List<string>():new List<string>(HiddenDeviceIds),HiddenNoBatteryDeviceIds=HiddenNoBatteryDeviceIds==null?new List<string>():new List<string>(HiddenNoBatteryDeviceIds),DeviceOrder=DeviceOrder==null?new List<string>():new List<string>(DeviceOrder),ExplicitAudioBindingsOnly=ExplicitAudioBindingsOnly };
            if(AudioDeviceBindings!=null)foreach(var pair in AudioDeviceBindings)copy.AudioDeviceBindings[pair.Key]=pair.Value==null?null:pair.Value.Clone();
            copy.TrayIconStyle=TrayIconStyle;copy.TrayGroupHintShown=TrayGroupHintShown;
            copy.LastTrayIconPosition=LastTrayIconPosition==null?null:LastTrayIconPosition.Clone();
            copy.ControlCenterBounds=ControlCenterBounds==null?null:ControlCenterBounds.Clone();
            copy.DesktopWidget=DesktopWidget==null?new DesktopWidgetSettings():DesktopWidget.Clone();
            copy.LocalApi=LocalApi==null?new LocalApiSettings():LocalApi.Clone();
            copy.TaskbarOverlay=TaskbarOverlay==null?new TaskbarOverlaySettings():TaskbarOverlay.Clone();
            copy.HideTrayIcon=HideTrayIcon;
            copy.UpdateInstallDirectory=UpdateInstallDirectory;
            copy.SkinPluginAutoStart=SkinPluginAutoStart;
            copy.DpiControlEnabled=DpiControlEnabled;
            copy.AudioHotkeys=AudioHotkeys==null?new AudioHotkeySettings():AudioHotkeys.Clone();
            copy.CriticalThreshold=CriticalThreshold;
            copy.CriticalBatteryNotifications=CriticalBatteryNotifications;
            copy.DevicesOverviewLayout=DevicesOverviewLayout;
            copy.MutedNotificationDeviceIds=MutedNotificationDeviceIds==null?new List<string>():new List<string>(MutedNotificationDeviceIds);
            copy.DeviceThresholds=DeviceThresholds==null?new Dictionary<string,int>():new Dictionary<string,int>(DeviceThresholds);
            copy.FullChargeNotifications=FullChargeNotifications;
            copy.DeviceSortMode=DeviceSortMode;
            copy.ChargingNotifications=ChargingNotifications;
            copy.TaskbarOverlayStyle=TaskbarOverlayStyle;
            copy.BatterySemanticColorMode=BatterySemanticColorMode;
            copy.EnableMicroAnimations=EnableMicroAnimations;
            copy.VisualTactileMode=VisualTactileMode;
            copy.EnableMicroSounds=EnableMicroSounds;
            copy.AllowCompanionAudioControl=AllowCompanionAudioControl;
            copy.KnownAdaptedDeviceIds=KnownAdaptedDeviceIds==null?new List<string>():new List<string>(KnownAdaptedDeviceIds);
            copy.PausePollingInFullscreen=PausePollingInFullscreen;
            copy.OnboardingDismissed=OnboardingDismissed;
            copy.AutoStartInitialized=AutoStartInitialized;
            copy.PrimaryTrayGroupName=PrimaryTrayGroupName;
            copy.AutoSwitchHeadsetAudio=AutoSwitchHeadsetAudio;
            copy.SuggestDuplicateMerge=SuggestDuplicateMerge;
            copy.ManualMergedPairs=new List<DeviceMergePair>();
            if(ManualMergedPairs!=null)foreach(var mp in ManualMergedPairs)if(mp!=null)copy.ManualMergedPairs.Add(mp.Clone());
            copy.DismissedMergePromptKeys=DismissedMergePromptKeys==null?new List<string>():new List<string>(DismissedMergePromptKeys);
            copy.GamepadVibrationAlert=GamepadVibrationAlert==null?new GamepadVibrationAlertSettings():GamepadVibrationAlert.Clone();
            copy.LowBatterySoundAlert=LowBatterySoundAlert==null?new LowBatterySoundAlertSettings():LowBatterySoundAlert.Clone();
            copy.LowBatteryEco=LowBatteryEco==null?new LowBatteryEcoSettings():LowBatteryEco.Clone();
            copy.WebhookAlert=WebhookAlert==null?new WebhookAlertSettings():WebhookAlert.Clone();
            copy.SceneAutomation=SceneAutomation==null?new SceneAutomationSettings():SceneAutomation.Clone();
            copy.PopupDeviceVisualMode=PopupDeviceVisualMode;
            copy.ChargeGuardTargetPercent=ChargeGuardTargetPercent;
            copy.SkinPluginShowDevicePhotos=SkinPluginShowDevicePhotos;
            copy.KeepOfflineDevicesVisible=KeepOfflineDevicesVisible;
            copy.PopupSupporterMode=PopupSupporterMode;
            copy.DeviceCustomIcons=DeviceCustomIcons==null?new Dictionary<string,string>():new Dictionary<string,string>(DeviceCustomIcons);
            copy.DeviceCustomCardImages=DeviceCustomCardImages==null?new Dictionary<string,string>():new Dictionary<string,string>(DeviceCustomCardImages);
            copy.DeviceCustomCardImageFits=DeviceCustomCardImageFits==null?new Dictionary<string,string>():new Dictionary<string,string>(DeviceCustomCardImageFits);
            copy.DeviceKindOverrides=DeviceKindOverrides==null?new Dictionary<string,string>():new Dictionary<string,string>(DeviceKindOverrides);
            copy.PinHoverCardOnClick=PinHoverCardOnClick;
            copy.Language=Language;
            copy.DeviceCustomDpiStages=new Dictionary<string,int[]>();
            if(DeviceCustomDpiStages!=null)foreach(var kv in DeviceCustomDpiStages)if(!String.IsNullOrEmpty(kv.Key)&&kv.Value!=null)copy.DeviceCustomDpiStages[kv.Key]=(int[])kv.Value.Clone();
            copy.AppAudioRoutes=AppAudioRoutes==null?new Dictionary<string,string>():new Dictionary<string,string>(AppAudioRoutes);
            copy.BatteryEstimateMode=BatteryEstimateMode;
            copy.InlineAppVolume=InlineAppVolume;
            copy.SupporterToken=SupporterToken;
            copy.SupporterActivationLease=SupporterActivationLease;
            copy.SupporterLastQqNumber=SupporterLastQqNumber;
            copy.SupporterOffline2faTag=SupporterOffline2faTag;
            copy.SupporterOffline2faSecret=SupporterOffline2faSecret;
            copy.SupporterVipGroupId=SupporterVipGroupId;
            copy.SupporterVipGroupName=SupporterVipGroupName;
            copy.SupporterBadgeStyle=SupporterBadgeStyle;
            copy.SupporterBadgeTheme=SupporterBadgeTheme;
            copy.HideSupporterBadge=HideSupporterBadge;
            copy.AlwaysShowAudioSwitchCard=AlwaysShowAudioSwitchCard;
            copy.HideMainPanelVolume=HideMainPanelVolume;
            copy.ShowcaseDevices=new List<ShowcaseDeviceEntry>();
            if(ShowcaseDevices!=null)foreach(var sd in ShowcaseDevices)if(sd!=null)copy.ShowcaseDevices.Add(sd.Clone());
            if(TrayGroups!=null)foreach(var group in TrayGroups)copy.TrayGroups.Add(group==null?null:group.Clone());
            return copy;
        }
        public void SetAudioDeviceEndpoint(string deviceId,string role,string id) {
            if(String.IsNullOrWhiteSpace(deviceId))throw new ArgumentException("Invalid device identifier","deviceId");
            if(AudioDeviceBindings==null)AudioDeviceBindings=new Dictionary<string,AudioEndpointBindings>();
            AudioEndpointBindings entry;
            if(!AudioDeviceBindings.TryGetValue(deviceId,out entry)||entry==null){
                entry=new AudioEndpointBindings();
                AudioDeviceBindings[deviceId]=entry;
            }
            entry.SetEndpoint(role,id);
            if(String.IsNullOrEmpty(entry.SpeakerEndpointId)&&String.IsNullOrEmpty(entry.HeadsetEndpointId)&&String.IsNullOrEmpty(entry.MicrophoneEndpointId)){
                AudioDeviceBindings.Remove(deviceId);
            }
        }
        public static string NormalizeDevicePreferenceKey(string deviceKey) {
            if(String.IsNullOrWhiteSpace(deviceKey))return null;
            string trimmed=deviceKey.Trim();
            if(trimmed=="mouse")return "native:mouse";
            if(trimmed=="headset")return "native:headset";
            return trimmed;
        }
        public static bool IsValidCustomWarningThreshold(int value) {
            return value==10||value==15||value==20||value==30||value==40;
        }
        public static bool IsValidCriticalThreshold(int value) {
            return value==5||value==10||value==15;
        }
        public int? CustomWarningThreshold(string deviceKey) {
            if(DeviceThresholds==null||DeviceThresholds.Count==0)return null;
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            int value;
            if(normalized!=null&&DeviceThresholds.TryGetValue(normalized,out value)&&IsValidCustomWarningThreshold(value))return value;
            if(!String.IsNullOrWhiteSpace(deviceKey)&&DeviceThresholds.TryGetValue(deviceKey.Trim(),out value)&&IsValidCustomWarningThreshold(value))return value;
            return null;
        }
        public int EffectiveWarningThreshold(string deviceKey) {
            int? custom=CustomWarningThreshold(deviceKey);
            return custom.HasValue?custom.Value:WarningThreshold;
        }
        public int EffectiveCriticalThreshold(string deviceKey) {
            int warn=EffectiveWarningThreshold(deviceKey);
            int crit=IsValidCriticalThreshold(CriticalThreshold)?CriticalThreshold:10;
            return Math.Min(crit,Math.Max(5,warn-5));
        }
        public void SetDeviceWarningThreshold(string deviceKey,int? threshold) {
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            if(normalized==null)return;
            if(DeviceThresholds==null)DeviceThresholds=new Dictionary<string,int>();
            if(!threshold.HasValue||threshold.Value<=0) {
                DeviceThresholds.Remove(normalized);
                if(deviceKey!=null)DeviceThresholds.Remove(deviceKey.Trim());
                return;
            }
            if(!IsValidCustomWarningThreshold(threshold.Value))throw new InvalidDataException("Invalid device warning threshold");
            DeviceThresholds[normalized]=threshold.Value;
        }
        public bool IsDeviceNotificationMuted(string deviceKey) {
            if(MutedNotificationDeviceIds==null||MutedNotificationDeviceIds.Count==0)return false;
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            if(normalized!=null&&MutedNotificationDeviceIds.Contains(normalized))return true;
            return !String.IsNullOrWhiteSpace(deviceKey)&&MutedNotificationDeviceIds.Contains(deviceKey.Trim());
        }
        public void SetDeviceNotificationMuted(string deviceKey,bool muted) {
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            if(normalized==null)return;
            if(MutedNotificationDeviceIds==null)MutedNotificationDeviceIds=new List<string>();
            MutedNotificationDeviceIds.Remove(normalized);
            if(!String.IsNullOrWhiteSpace(deviceKey))MutedNotificationDeviceIds.Remove(deviceKey.Trim());
            if(muted)MutedNotificationDeviceIds.Add(normalized);
        }
        public string CustomIconForDevice(string deviceKey) {
            if(DeviceCustomIcons==null||DeviceCustomIcons.Count==0)return null;
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            string value;
            if(normalized!=null&&DeviceCustomIcons.TryGetValue(normalized,out value)&&!String.IsNullOrWhiteSpace(value))return value;
            if(!String.IsNullOrWhiteSpace(deviceKey)&&DeviceCustomIcons.TryGetValue(deviceKey.Trim(),out value)&&!String.IsNullOrWhiteSpace(value))return value;
            return null;
        }
        public void SetDeviceCustomIcon(string deviceKey,string iconPath) {
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            if(normalized==null)return;
            if(DeviceCustomIcons==null)DeviceCustomIcons=new Dictionary<string,string>();
            if(String.IsNullOrWhiteSpace(iconPath)) {
                DeviceCustomIcons.Remove(normalized);
                if(!String.IsNullOrWhiteSpace(deviceKey))DeviceCustomIcons.Remove(deviceKey.Trim());
                return;
            }
            string clean=AtkBatteryTray.CustomDeviceIconStore.NormalizeIconPath(iconPath);
            if(clean==null)throw new InvalidDataException("Invalid custom icon path");
            DeviceCustomIcons[normalized]=clean;
        }
        public static string NormalizeDeviceKindOverride(string kind) {
            if(String.IsNullOrWhiteSpace(kind))return null;
            string low=kind.Trim().ToLowerInvariant();
            if(low=="mouse"||low=="keyboard"||low=="headset"||low=="earbuds"||low=="speaker"||low=="gamepad")return low;
            return null;
        }
        public string KindOverrideForDevice(string deviceKey) {
            if(DeviceKindOverrides==null||DeviceKindOverrides.Count==0)return null;
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            string value;
            if(normalized!=null&&DeviceKindOverrides.TryGetValue(normalized,out value)){
                string clean=NormalizeDeviceKindOverride(value);
                if(clean!=null)return clean;
            }
            if(!String.IsNullOrWhiteSpace(deviceKey)&&DeviceKindOverrides.TryGetValue(deviceKey.Trim(),out value)){
                string clean=NormalizeDeviceKindOverride(value);
                if(clean!=null)return clean;
            }
            return null;
        }
        public void SetDeviceKindOverride(string deviceKey,string kind) {
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            if(normalized==null)return;
            if(DeviceKindOverrides==null)DeviceKindOverrides=new Dictionary<string,string>();
            string clean=NormalizeDeviceKindOverride(kind);
            if(clean==null){
                DeviceKindOverrides.Remove(normalized);
                if(!String.IsNullOrWhiteSpace(deviceKey))DeviceKindOverrides.Remove(deviceKey.Trim());
                return;
            }
            DeviceKindOverrides[normalized]=clean;
        }
        public string ResolveDisplayKind(string deviceKey,string rawKind) {
            string direct=KindOverrideForDevice(deviceKey);
            if(direct!=null)return direct;
            if(!String.IsNullOrWhiteSpace(deviceKey)){
                string partner=AtkBatteryTray.DeviceMergeHelper.PartnerId(this,deviceKey);
                if(!String.IsNullOrEmpty(partner)){
                    string partnerOverride=KindOverrideForDevice(partner);
                    if(partnerOverride!=null)return partnerOverride;
                }
            }
            return rawKind;
        }
        public static string NormalizeCardImageFit(string fit) {
            if(String.IsNullOrWhiteSpace(fit))return null;
            string trimmed=fit.Trim().ToLowerInvariant();
            if(trimmed=="contain"||trimmed=="cover")return trimmed;
            return null;
        }
        public string CustomCardImageForDevice(string deviceKey) {
            if(DeviceCustomCardImages==null||DeviceCustomCardImages.Count==0)return null;
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            string value;
            if(normalized!=null&&DeviceCustomCardImages.TryGetValue(normalized,out value)&&!String.IsNullOrWhiteSpace(value))return value;
            if(!String.IsNullOrWhiteSpace(deviceKey)&&DeviceCustomCardImages.TryGetValue(deviceKey.Trim(),out value)&&!String.IsNullOrWhiteSpace(value))return value;
            return null;
        }
        public void SetDeviceCustomCardImage(string deviceKey,string imagePath) {
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            if(normalized==null)return;
            if(DeviceCustomCardImages==null)DeviceCustomCardImages=new Dictionary<string,string>();
            if(String.IsNullOrWhiteSpace(imagePath)) {
                DeviceCustomCardImages.Remove(normalized);
                if(!String.IsNullOrWhiteSpace(deviceKey))DeviceCustomCardImages.Remove(deviceKey.Trim());
                if(DeviceCustomCardImageFits!=null) {
                    DeviceCustomCardImageFits.Remove(normalized);
                    if(!String.IsNullOrWhiteSpace(deviceKey))DeviceCustomCardImageFits.Remove(deviceKey.Trim());
                }
                return;
            }
            string clean=AtkBatteryTray.CustomDeviceCardImageStore.NormalizeCardImagePath(imagePath);
            if(clean==null)throw new InvalidDataException("Invalid custom card image path");
            DeviceCustomCardImages[normalized]=clean;
        }
        public string CustomCardImageFitForDevice(string deviceKey) {
            if(DeviceCustomCardImageFits==null||DeviceCustomCardImageFits.Count==0)return null;
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            string value;
            if(normalized!=null&&DeviceCustomCardImageFits.TryGetValue(normalized,out value)) {
                string clean=NormalizeCardImageFit(value);
                if(clean!=null)return clean;
            }
            if(!String.IsNullOrWhiteSpace(deviceKey)&&DeviceCustomCardImageFits.TryGetValue(deviceKey.Trim(),out value)) {
                string clean=NormalizeCardImageFit(value);
                if(clean!=null)return clean;
            }
            return null;
        }
        public void SetDeviceCustomCardImageFit(string deviceKey,string fit) {
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            if(normalized==null)return;
            if(DeviceCustomCardImageFits==null)DeviceCustomCardImageFits=new Dictionary<string,string>();
            if(String.IsNullOrWhiteSpace(fit)) {
                DeviceCustomCardImageFits.Remove(normalized);
                if(!String.IsNullOrWhiteSpace(deviceKey))DeviceCustomCardImageFits.Remove(deviceKey.Trim());
                return;
            }
            string clean=NormalizeCardImageFit(fit);
            if(clean==null)throw new InvalidDataException("Invalid custom card image fit");
            DeviceCustomCardImageFits[normalized]=clean;
        }
        public static int[] NormalizeCustomDpiStages(int[] raw) {
            if(raw==null||raw.Length==0)return null;
            var list=new List<int>();
            var seen=new HashSet<int>();
            for(int i=0;i<raw.Length&&list.Count<6;i++) {
                int v=raw[i];
                if(v>=50&&v<=65535&&seen.Add(v))list.Add(v);
            }
            return list.Count>0?list.ToArray():null;
        }
        public int[] CustomDpiStagesForDevice(string deviceKey) {
            if(DeviceCustomDpiStages==null||DeviceCustomDpiStages.Count==0)return null;
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            int[] value;
            if(normalized!=null&&DeviceCustomDpiStages.TryGetValue(normalized,out value)) {
                var clean=NormalizeCustomDpiStages(value);
                if(clean!=null)return clean;
            }
            if(!String.IsNullOrWhiteSpace(deviceKey)&&DeviceCustomDpiStages.TryGetValue(deviceKey.Trim(),out value)) {
                var clean=NormalizeCustomDpiStages(value);
                if(clean!=null)return clean;
            }
            return null;
        }
        public void SetDeviceCustomDpiStages(string deviceKey,int[] stages) {
            string normalized=NormalizeDevicePreferenceKey(deviceKey);
            if(normalized==null)return;
            if(DeviceCustomDpiStages==null)DeviceCustomDpiStages=new Dictionary<string,int[]>();
            int[] clean=NormalizeCustomDpiStages(stages);
            if(clean==null) {
                DeviceCustomDpiStages.Remove(normalized);
                if(!String.IsNullOrWhiteSpace(deviceKey))DeviceCustomDpiStages.Remove(deviceKey.Trim());
                return;
            }
            DeviceCustomDpiStages[normalized]=clean;
        }
        public string AppAudioRouteFor(string appKey) {
            if(AppAudioRoutes==null||AppAudioRoutes.Count==0)return null;
            string norm=AppAudioPolicy.NormalizeRouteKey(appKey);
            if(norm==null)return null;
            string ep;
            if(AppAudioRoutes.TryGetValue(norm,out ep)&&AppAudioPolicy.IsValidEndpointId(ep))return ep.Trim();
            return null;
        }
        public void SetAppAudioRoute(string appKey,string endpointId) {
            string norm=AppAudioPolicy.NormalizeRouteKey(appKey);
            if(norm==null)return;
            if(AppAudioRoutes==null)AppAudioRoutes=new Dictionary<string,string>();
            if(String.IsNullOrWhiteSpace(endpointId)) {
                AppAudioRoutes.Remove(norm);
                return;
            }
            if(!AppAudioPolicy.IsValidEndpointId(endpointId))throw new InvalidDataException("Invalid app audio route endpoint");
            if(!AppAudioRoutes.ContainsKey(norm)&&AppAudioRoutes.Count>=64)throw new InvalidDataException("Too many app audio routes");
            AppAudioRoutes[norm]=endpointId.Trim();
        }
        public void ClearAppAudioRoutes() {
            if(AppAudioRoutes!=null)AppAudioRoutes.Clear();
        }
        public string EndpointFor(string role) {
            if(role=="speaker")return SpeakerEndpointId;
            if(role=="headset")return HeadsetEndpointId;
            if(role=="microphone")return MicrophoneEndpointId;
            throw new ArgumentException("Unknown audio role", "role");
        }
        public void SetEndpoint(string role,string id) {
            id=String.IsNullOrWhiteSpace(id)?null:id;
            if(id!=null&&id.Length>4096)throw new ArgumentException("Audio endpoint ID is too long", "id");
            if(role=="speaker")SpeakerEndpointId=id;
            else if(role=="headset")HeadsetEndpointId=id;
            else if(role=="microphone")MicrophoneEndpointId=id;
            else throw new ArgumentException("Unknown audio role", "role");
        }
    }

    public static class DeviceSettings {
        static readonly object Gate=new object();
        static AudioBindings current;
        static bool usingDefaults;
        static bool transientConfiguration;
#if MYFINDER_TESTS
        internal static string DataDirectoryOverride {get;set;}
        static string testFallbackDataDirectory;
#endif
        public static bool UsingDefaults {get{lock(Gate)return usingDefaults;}}
        internal static bool UsingTransientConfiguration {get{lock(Gate)return transientConfiguration;}}
        public static string DataDirectory {
            get {
#if MYFINDER_TESTS
                string custom=DataDirectoryOverride;
                if(String.IsNullOrWhiteSpace(custom))custom=Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
                if(!String.IsNullOrWhiteSpace(custom)) {
                    string trimmed=custom.Trim();
                    if(trimmed.IndexOfAny(Path.GetInvalidPathChars())<0) {
                        try {
                            if(Path.IsPathRooted(trimmed))return Path.GetFullPath(trimmed);
                        } catch(Exception ex) { SafeDiagnostic.Transition("settings","invalid_data_dir:"+ex.GetType().Name); }
                    }
                }
                lock(Gate){
                    if(String.IsNullOrEmpty(testFallbackDataDirectory)){
                        int pid=0;
                        try{using(var proc=System.Diagnostics.Process.GetCurrentProcess())pid=proc.Id;}catch(Exception){pid=AppDomain.CurrentDomain.Id;}
                        testFallbackDataDirectory=Path.Combine(Path.GetTempPath(),"myfinder-test-appdata-"+pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    return testFallbackDataDirectory;
                }
#else
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MyFinderDeviceBattery");
#endif
            }
        }
        public static string SettingsPath {get{return Path.Combine(DataDirectory,"audio-settings.json");}}
        public static AudioBindings Current {
            get {bool ignored;return ReadSnapshot(out ignored);}
        }
        internal struct FastVisualSnapshot {
            internal string Theme;
            internal string ThemeStyle;
            internal string FontSize;
            internal string VisualTactileMode;
            internal bool ReducedMotion;
            internal bool EnableMicroAnimations;
            internal bool EnableMicroSounds;
        }
        internal static FastVisualSnapshot ReadFastVisual() {
            lock(Gate) {
                if(current==null){
                    try{current=LoadBindings(SettingsPath);usingDefaults=false;transientConfiguration=false;}
                    catch(InvalidDataException){UseDefaults();}catch(IOException){UseDefaults();}catch(UnauthorizedAccessException){UseDefaults();}catch(SerializationException){UseDefaults();}catch(ArgumentException){UseDefaults();}
                }
                return new FastVisualSnapshot {
                    Theme=current.Theme,
                    ThemeStyle=current.ThemeStyle,
                    FontSize=current.FontSize,
                    VisualTactileMode=current.VisualTactileMode,
                    ReducedMotion=current.ReducedMotion,
                    EnableMicroAnimations=current.EnableMicroAnimations,
                    EnableMicroSounds=current.EnableMicroSounds
                };
            }
        }
        internal static AudioBindings ReadSnapshot(out bool defaults) {
            lock(Gate){if(current==null){try{current=LoadBindings(SettingsPath);usingDefaults=false;transientConfiguration=false;}
                catch(InvalidDataException){UseDefaults();}catch(IOException){UseDefaults();}catch(UnauthorizedAccessException){UseDefaults();}catch(SerializationException){UseDefaults();}catch(ArgumentException){UseDefaults();}}
                defaults=usingDefaults;return current.Clone();}
        }
        static void UseDefaults(){current=new AudioBindings {VolumeCollapsed=false,LowBatteryNotifications=false};usingDefaults=true;transientConfiguration=false;}
        static void PreserveUnreadSettings(){if(usingDefaults)PreserveUnreadSettingsFile(SettingsPath);}
        internal static void PreserveUnreadSettingsFile(string path){
            if(String.IsNullOrWhiteSpace(path)||!File.Exists(path))return;
            string backup=path+".unread.bak";
            if(File.Exists(backup))return;
            FileAttributes attrs=File.GetAttributes(path);
            if((attrs&FileAttributes.Directory)!=0||((attrs&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(path)))return;
            byte[] raw;
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))using(var buffer=new MemoryStream()){
                byte[] chunk=new byte[8192];int read;
                while((read=file.Read(chunk,0,chunk.Length))>0){
                    if(buffer.Length+read>65536)return;
                    buffer.Write(chunk,0,read);
                }
                raw=buffer.ToArray();
            }
            string directory=Path.GetDirectoryName(Path.GetFullPath(backup));
            Directory.CreateDirectory(directory);
            string temporary=Path.Combine(directory,".audio-unread-"+Guid.NewGuid().ToString("N")+".tmp");
            try{
                File.WriteAllBytes(temporary,raw);
                AtomicText.ReplaceFile(temporary,backup);
            }finally{
                try{if(File.Exists(temporary))File.Delete(temporary);}
                catch(Exception ex){SafeDiagnostic.Transition("settings","cleanup_unread_tmp:"+ex.GetType().Name);}
            }
        }
        public static void SetEndpoint(string role,string id) {
            lock(Gate) {
                var next=Current;next.SetEndpoint(role,id);
                PreserveUnreadSettings();SaveBindings(SettingsPath,next);current=next;usingDefaults=false;transientConfiguration=false;
            }
        }
        public static void ResetAudio() {
            lock(Gate){var next=Current;next.SpeakerEndpointId=null;next.HeadsetEndpointId=null;
                next.MicrophoneEndpointId=null;PreserveUnreadSettings();SaveBindings(SettingsPath,next);current=next;usingDefaults=false;transientConfiguration=false;}
        }
        public static AudioBindings ForAudioDevice(string deviceId) {
            var settings=Current;if(String.IsNullOrEmpty(deviceId))return settings;
            ValidateDeviceId(deviceId);settings.SpeakerEndpointId=null;settings.HeadsetEndpointId=null;settings.MicrophoneEndpointId=null;settings.ExplicitAudioBindingsOnly=true;
            AudioEndpointBindings bindings;
            if(settings.AudioDeviceBindings.TryGetValue(deviceId,out bindings)&&bindings!=null) {
                settings.SpeakerEndpointId=bindings.SpeakerEndpointId;settings.HeadsetEndpointId=bindings.HeadsetEndpointId;settings.MicrophoneEndpointId=bindings.MicrophoneEndpointId;
            }
            return settings;
        }
        public static void SetEndpointForDevice(string deviceId,string role,string id) {
            if(String.IsNullOrEmpty(deviceId)){SetEndpoint(role,id);return;}
            lock(Gate) {
                ValidateDeviceId(deviceId);var next=Current;AudioEndpointBindings bindings;
                if(!next.AudioDeviceBindings.TryGetValue(deviceId,out bindings)||bindings==null)bindings=new AudioEndpointBindings();
                bindings.SetEndpoint(role,id);
                if(bindings.SpeakerEndpointId==null&&bindings.HeadsetEndpointId==null&&bindings.MicrophoneEndpointId==null)next.AudioDeviceBindings.Remove(deviceId);
                else next.AudioDeviceBindings[deviceId]=bindings;
                Validate(next);PreserveUnreadSettings();SaveBindings(SettingsPath,next);current=next;usingDefaults=false;transientConfiguration=false;
            }
        }
        public static void ResetAudioForDevice(string deviceId) {
            if(String.IsNullOrEmpty(deviceId)){ResetAudio();return;}
            lock(Gate){ValidateDeviceId(deviceId);var next=Current;next.AudioDeviceBindings.Remove(deviceId);PreserveUnreadSettings();SaveBindings(SettingsPath,next);current=next;usingDefaults=false;transientConfiguration=false;}
        }
        public static void SaveConfiguration(AudioBindings settings) {
            if(settings==null)throw new ArgumentNullException("settings");
            lock(Gate){var next=settings.Clone();Validate(next);PreserveUnreadSettings();SaveBindings(SettingsPath,next);current=next;usingDefaults=false;transientConfiguration=false;}
        }
        internal static bool SaveConfigurationIfLoaded(AudioBindings settings) {
            if(settings==null)throw new ArgumentNullException("settings");
            lock(Gate){if(current==null||usingDefaults||transientConfiguration)return false;var next=settings.Clone();Validate(next);SaveBindings(SettingsPath,next);current=next;return true;}
        }
        internal static bool FlushLoadedConfiguration() {
            lock(Gate){if(current==null||usingDefaults||transientConfiguration)return false;var next=current.Clone();Validate(next);SaveBindings(SettingsPath,next);return true;}
        }
        internal static void SetDeviceHidden(AudioBindings settings,string deviceId,bool hidden) {
            if(settings==null)throw new ArgumentNullException("settings");
            ValidateDeviceId(deviceId);if(settings.HiddenDeviceIds==null)settings.HiddenDeviceIds=new List<string>();
            if(hidden){if(!settings.HiddenDeviceIds.Contains(deviceId))settings.HiddenDeviceIds.Add(deviceId);}else settings.HiddenDeviceIds.Remove(deviceId);
            ValidateDeviceIds(settings.HiddenDeviceIds);
        }
        internal static void SetNoBatteryDeviceHidden(AudioBindings settings,string deviceId,bool hidden) {
            if(settings==null)throw new ArgumentNullException("settings");
            ValidateDeviceId(deviceId);if(settings.HiddenNoBatteryDeviceIds==null)settings.HiddenNoBatteryDeviceIds=new List<string>();
            if(hidden){if(!settings.HiddenNoBatteryDeviceIds.Contains(deviceId))settings.HiddenNoBatteryDeviceIds.Add(deviceId);}else settings.HiddenNoBatteryDeviceIds.Remove(deviceId);
            ValidateDeviceIds(settings.HiddenNoBatteryDeviceIds);
        }
        internal static void ClearHiddenNoBatteryDevices(AudioBindings settings) {
            if(settings==null)throw new ArgumentNullException("settings");
            if(settings.HiddenNoBatteryDeviceIds==null)settings.HiddenNoBatteryDeviceIds=new List<string>();
            else settings.HiddenNoBatteryDeviceIds.Clear();
        }
        static uint Fnv1aHash(string text) {
            uint hash = 2166136261u;
            if (String.IsNullOrEmpty(text)) return hash;
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(text.ToLowerInvariant());
            for (int i = 0; i < utf8.Length; i++) {
                hash ^= utf8[i];
                hash *= 16777619u;
            }
            return hash;
        }
        internal static string BuildUsbShowcaseKey(int vendorId, int productId, string product) {
            string clean = UnadaptedDevice.CleanProduct(product);
            string baseKey = String.Format("showcase:usb:{0:X4}:{1:X4}", vendorId & 0xFFFF, productId & 0xFFFF);
            uint hash = Fnv1aHash(clean ?? "");
            return baseKey + ":" + hash.ToString("X8");
        }
        internal static string BuildAudioShowcaseKey(string endpointId) {
            uint hash = Fnv1aHash((endpointId ?? "").Trim());
            return "showcase:audio:" + hash.ToString("X8");
        }
        internal static string BuildCustomShowcaseKey() {
            return "showcase:custom:" + Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
        }
        internal static string BuildHardwareShowcaseKey(string kind, string fingerprint) {
            string normKind = ShowcaseKindCatalog.Normalize(kind);
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(normKind + "|" + (fingerprint ?? "").Trim().ToLowerInvariant());
            string shortHex;
            using (var sha = System.Security.Cryptography.SHA256.Create()) {
                byte[] digest = sha.ComputeHash(utf8);
                var sb = new System.Text.StringBuilder(12);
                for (int i = 0; i < 6; i++) sb.Append(digest[i].ToString("X2"));
                shortHex = sb.ToString();
            }
            return "showcase:hw:" + normKind + ":" + shortHex;
        }
        internal static ShowcaseDeviceEntry FindShowcaseDevice(AudioBindings settings, string id) {
            if (settings == null || settings.ShowcaseDevices == null || String.IsNullOrWhiteSpace(id)) return null;
            string trimmed = id.Trim();
            for (int i = 0; i < settings.ShowcaseDevices.Count; i++) {
                var e = settings.ShowcaseDevices[i];
                if (e != null && String.Equals(e.Id, trimmed, StringComparison.OrdinalIgnoreCase)) return e;
            }
            return null;
        }
        internal static ShowcaseDeviceEntry FindShowcaseByVidPid(AudioBindings settings, int vendorId, int productId) {
            if (settings == null || settings.ShowcaseDevices == null) return null;
            for (int i = 0; i < settings.ShowcaseDevices.Count; i++) {
                var e = settings.ShowcaseDevices[i];
                if (e != null && e.VendorId.HasValue && e.ProductId.HasValue &&
                    e.VendorId.Value == vendorId && e.ProductId.Value == productId) return e;
            }
            return null;
        }
        internal static void UpsertShowcaseDevice(AudioBindings settings, ShowcaseDeviceEntry entry, bool appendToOrderIfNew = true) {
            if (settings == null) throw new ArgumentNullException("settings");
            if (entry == null || String.IsNullOrWhiteSpace(entry.Id) || !AudioBindings.IsShowcaseDeviceKey(entry.Id)) return;
            ValidateDeviceId(entry.Id.Trim());
            if (settings.ShowcaseDevices == null) settings.ShowcaseDevices = new List<ShowcaseDeviceEntry>();
            string id = entry.Id.Trim();
            var existing = FindShowcaseDevice(settings, id);
            var clean = entry.Clone();
            clean.Id = id;
            clean.Name = CleanBoundedText(clean.Name, 48) ?? "展示设备";
            clean.Kind = ShowcaseDeviceEntry.NormalizeKind(clean.Kind);
            clean.Subtitle = CleanBoundedText(clean.Subtitle, 64);
            clean.TransportLabel = CleanBoundedText(clean.TransportLabel, 32);
            clean.AudioRole = ShowcaseDeviceEntry.NormalizeAudioRole(clean.AudioRole);
            clean.OutputEndpointId = AppAudioPolicy.IsValidEndpointId(clean.OutputEndpointId) ? clean.OutputEndpointId.Trim() : null;
            clean.InputEndpointId = AppAudioPolicy.IsValidEndpointId(clean.InputEndpointId) ? clean.InputEndpointId.Trim() : null;
            clean.ActionType = ShowcaseDeviceEntry.NormalizeActionType(clean.ActionType);
            string rawTarget = CleanBoundedText(clean.ActionTarget, 256);
            if (clean.ActionType == "url") clean.ActionTarget = ShowcaseDeviceEntry.IsSafeActionUrl(rawTarget) ? rawTarget : null;
            else if (clean.ActionType == "scene") clean.ActionTarget = CleanBoundedText(rawTarget, 48);
            else clean.ActionTarget = null;
            clean.BadgeTag = CleanBoundedText(clean.BadgeTag, 16);
            clean.SpecsText = CleanBoundedText(clean.SpecsText, 64);
            clean.AcquiredDate = ShowcaseDeviceEntry.CleanIsoDate(clean.AcquiredDate);
            clean.CreatedUtc = ShowcaseDeviceEntry.CleanIsoDate(clean.CreatedUtc) ?? (existing != null ? ShowcaseDeviceEntry.CleanIsoDate(existing.CreatedUtc) : null) ?? DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            clean.AmbientStyle = ShowcaseDeviceEntry.NormalizeAmbientStyle(clean.AmbientStyle);
            if (!clean.HasAudioCapability) {
                clean.AudioRole = "none";
            }
            if (existing != null) {
                int idx = settings.ShowcaseDevices.IndexOf(existing);
                if (idx >= 0) settings.ShowcaseDevices[idx] = clean;
            } else {
                if (settings.ShowcaseDevices.Count >= 48) throw new InvalidDataException("展示卡数量已达上限（48 张）");
                settings.ShowcaseDevices.Add(clean);
                if (appendToOrderIfNew) {
                    if (settings.DeviceOrder == null) settings.DeviceOrder = new List<string>();
                    if (!settings.DeviceOrder.Contains(id) && settings.DeviceOrder.Count < 128) settings.DeviceOrder.Add(id);
                }
            }
        }
        internal static bool RemoveShowcaseDevice(AudioBindings settings, string id) {
            if (settings == null || String.IsNullOrWhiteSpace(id)) return false;
            string trimmed = id.Trim();
            bool removed = false;
            if (settings.ShowcaseDevices != null) {
                for (int i = settings.ShowcaseDevices.Count - 1; i >= 0; i--) {
                    var e = settings.ShowcaseDevices[i];
                    if (e != null && String.Equals(e.Id, trimmed, StringComparison.OrdinalIgnoreCase)) {
                        settings.ShowcaseDevices.RemoveAt(i);
                        removed = true;
                    }
                }
            }
            if (settings.DeviceOrder != null) settings.DeviceOrder.RemoveAll(delegate(string k) { return String.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase); });
            if (settings.HiddenDeviceIds != null) settings.HiddenDeviceIds.RemoveAll(delegate(string k) { return String.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase); });
            if (settings.DeviceCustomCardImages != null) settings.DeviceCustomCardImages.Remove(trimmed);
            if (settings.DeviceCustomCardImageFits != null) settings.DeviceCustomCardImageFits.Remove(trimmed);
            if (settings.DeviceCustomIcons != null) settings.DeviceCustomIcons.Remove(trimmed);
            return removed;
        }
        internal static void SetShowcaseDeviceHidden(AudioBindings settings, string id, bool hidden) {
            if (settings == null) throw new ArgumentNullException("settings");
            var existing = FindShowcaseDevice(settings, id);
            if (existing != null) existing.Hidden = hidden;
            if (settings.HiddenDeviceIds != null && !String.IsNullOrWhiteSpace(id)) {
                string trimmed = id.Trim();
                settings.HiddenDeviceIds.RemoveAll(delegate(string k) { return String.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase); });
            }
        }
        internal static void MoveDevice(AudioBindings settings,string deviceId,int newIndex,IEnumerable<string> currentOrder) {
            if(settings==null)throw new ArgumentNullException("settings");
            ValidateDeviceId(deviceId);var order=new List<string>();var seen=new HashSet<string>(StringComparer.Ordinal);
            if(currentOrder!=null)foreach(string id in currentOrder){ValidateDeviceId(id);if(seen.Add(id))order.Add(id);}
            if(settings.DeviceOrder!=null)foreach(string id in settings.DeviceOrder)if(seen.Add(id))order.Add(id);
            int oldIndex=order.IndexOf(deviceId);if(oldIndex<0)return;
            order.RemoveAt(oldIndex);order.Insert(Math.Max(0,Math.Min(newIndex,order.Count)),deviceId);ValidateDeviceIds(order);settings.DeviceOrder=order;
        }
        internal static void UseTransientConfiguration(AudioBindings settings) {
            if(settings==null)throw new ArgumentNullException("settings");
            lock(Gate){var next=settings.Clone();Validate(next);current=next;usingDefaults=false;transientConfiguration=true;}
        }
        static void Validate(AudioBindings settings) {
            if(settings==null||settings.SchemaVersion!=1)throw new InvalidDataException("Unsupported audio settings format");
            foreach(string role in new[]{"speaker","headset","microphone"})settings.SetEndpoint(role,settings.EndpointFor(role));
            if(String.IsNullOrEmpty(settings.TraySource))settings.TraySource="mouse";
            if(settings.TraySource!="active"&&settings.TraySource!="auto"&&settings.TraySource!="mouse"&&settings.TraySource!="headset"&&settings.TraySource!="keyboard"&&settings.TraySource!="lowest")
                throw new InvalidDataException("Unknown tray battery source");
            settings.TrayDeviceId=String.IsNullOrWhiteSpace(settings.TrayDeviceId)?null:settings.TrayDeviceId.Trim();
            if(settings.TrayDeviceId!=null) {
                if(settings.TrayDeviceId.Length>64)throw new InvalidDataException("Invalid tray device identifier");
                foreach(char c in settings.TrayDeviceId)if(Char.IsControl(c))throw new InvalidDataException("Invalid tray device identifier");
            }
            if(settings.Theme!="auto"&&settings.Theme!="light"&&settings.Theme!="dark")throw new InvalidDataException("Unknown theme");
            settings.ThemeStyle=AtkBatteryTray.ThemePalette.Normalize(settings.ThemeStyle);
            settings.PanelLayout=AtkBatteryTray.PanelLayouts.Normalize(settings.PanelLayout);
            settings.FontSize=settings.FontSize=="large"?"large":"normal";
            TrayConfiguration.Normalize(settings);
            if(settings.DesktopWidget==null)settings.DesktopWidget=new DesktopWidgetSettings();
            settings.DesktopWidget.Normalize();
            if(settings.LocalApi==null)settings.LocalApi=new LocalApiSettings();
            settings.LocalApi.Normalize();
            if(!AudioBindings.IsValidCustomWarningThreshold(settings.WarningThreshold))throw new InvalidDataException("Invalid notification threshold");
            if(settings.BackgroundSeconds!=60&&settings.BackgroundSeconds!=120&&settings.BackgroundSeconds!=300)throw new InvalidDataException("Invalid background interval");
            settings.MouseAlias=CleanAlias(settings.MouseAlias,"ATK A9 Air+");
            settings.HeadsetAlias=CleanAlias(settings.HeadsetAlias,"HyperX Cloud Alpha");
            if(settings.DeviceAliases==null)settings.DeviceAliases=new Dictionary<string,string>();
            if(settings.DeviceAliases.Count>128)throw new InvalidDataException("Too many device aliases");
            foreach(var id in new List<string>(settings.DeviceAliases.Keys)){ValidateDeviceId(id);settings.DeviceAliases[id]=CleanAlias(settings.DeviceAliases[id],"无线设备");}
            if(settings.HiddenDeviceIds==null)settings.HiddenDeviceIds=new List<string>();
            if(settings.HiddenNoBatteryDeviceIds==null)settings.HiddenNoBatteryDeviceIds=new List<string>();
            if(settings.DeviceOrder==null)settings.DeviceOrder=new List<string>();
            ValidateDeviceIds(settings.HiddenDeviceIds);ValidateDeviceIds(settings.HiddenNoBatteryDeviceIds);ValidateDeviceIds(settings.DeviceOrder);
            if(settings.AudioDeviceBindings==null)settings.AudioDeviceBindings=new Dictionary<string,AudioEndpointBindings>();
            if(settings.AudioDeviceBindings.Count>128)throw new InvalidDataException("Too many device audio bindings");
            foreach(var pair in settings.AudioDeviceBindings){ValidateDeviceId(pair.Key);if(pair.Value==null)throw new InvalidDataException("Invalid device audio bindings");foreach(string role in new[]{"speaker","headset","microphone"})pair.Value.SetEndpoint(role,pair.Value.EndpointFor(role));}
            if(settings.TaskbarOverlay==null)settings.TaskbarOverlay=new TaskbarOverlaySettings();
            settings.TaskbarOverlay.Normalize();
            if(settings.AudioHotkeys==null)settings.AudioHotkeys=new AudioHotkeySettings();
            settings.AudioHotkeys.Normalize();
            if(!AudioBindings.IsValidCriticalThreshold(settings.CriticalThreshold))settings.CriticalThreshold=10;
            settings.DevicesOverviewLayout=String.Equals(settings.DevicesOverviewLayout,"list",StringComparison.OrdinalIgnoreCase)?"list":"grid";
            settings.DeviceSortMode=String.Equals(settings.DeviceSortMode,"urgent",StringComparison.OrdinalIgnoreCase)?"urgent":"manual";
            settings.TaskbarOverlayStyle=AtkBatteryTray.MicroAnimationEngine.NormalizeStyle(settings.TaskbarOverlayStyle);
            settings.BatterySemanticColorMode=AtkBatteryTray.MicroAnimationEngine.NormalizeSemanticMode(settings.BatterySemanticColorMode);
            settings.VisualTactileMode=AudioBindings.NormalizeVisualTactileMode(settings.VisualTactileMode);
            settings.AutoSwitchHeadsetAudio=AudioBindings.NormalizeAutoSwitchHeadsetAudio(settings.AutoSwitchHeadsetAudio);
            settings.BatteryEstimateMode=AudioBindings.NormalizeBatteryEstimateMode(settings.BatteryEstimateMode);
            if(settings.ManualMergedPairs==null)settings.ManualMergedPairs=new List<DeviceMergePair>();
            var cleanMerges=new List<DeviceMergePair>();
            var mergedIds=new HashSet<string>(StringComparer.Ordinal);
            for(int i=0;i<settings.ManualMergedPairs.Count&&cleanMerges.Count<64;i++) {
                var mp=settings.ManualMergedPairs[i];
                if(mp==null)continue;
                string pid=AudioBindings.NormalizeDevicePreferenceKey(mp.PrimaryId);
                string sid=AudioBindings.NormalizeDevicePreferenceKey(mp.SecondaryId);
                if(pid==null||sid==null||pid==sid||pid.Length>64||sid.Length>64)continue;
                if(mergedIds.Contains(pid)||mergedIds.Contains(sid))continue;
                bool valid=true;
                foreach(char c in pid)if(Char.IsControl(c)){valid=false;break;}
                foreach(char c in sid)if(Char.IsControl(c)){valid=false;break;}
                if(!valid)continue;
                mergedIds.Add(pid);mergedIds.Add(sid);
                string pName=CleanBoundedText(mp.PrimaryName,48);
                string sName=CleanBoundedText(mp.SecondaryName,48);
                cleanMerges.Add(new DeviceMergePair { PrimaryId=pid, SecondaryId=sid, PrimaryName=pName, SecondaryName=sName });
            }
            settings.ManualMergedPairs=cleanMerges;
            if(settings.DismissedMergePromptKeys==null)settings.DismissedMergePromptKeys=new List<string>();
            var cleanDismissed=new List<string>();
            var seenDismissed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(int i=0;i<settings.DismissedMergePromptKeys.Count&&cleanDismissed.Count<64;i++) {
                string dk=CleanBoundedText(settings.DismissedMergePromptKeys[i],96);
                if(dk!=null&&seenDismissed.Add(dk))cleanDismissed.Add(dk);
            }
            settings.DismissedMergePromptKeys=cleanDismissed;
            if(settings.GamepadVibrationAlert==null)settings.GamepadVibrationAlert=new GamepadVibrationAlertSettings();
            settings.GamepadVibrationAlert.Normalize();
            if(settings.LowBatterySoundAlert==null)settings.LowBatterySoundAlert=new LowBatterySoundAlertSettings();
            settings.LowBatterySoundAlert.Normalize();
            settings.Language=AtkBatteryTray.Localization.NormalizeLanguageCode(settings.Language);
            if(settings.DeviceCustomIcons==null)settings.DeviceCustomIcons=new Dictionary<string,string>();
            var cleanIcons=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var kv in settings.DeviceCustomIcons) {
                if(cleanIcons.Count>=64)break;
                string normKey=AudioBindings.NormalizeDevicePreferenceKey(kv.Key);
                if(normKey==null||normKey.Length>64)continue;
                bool keyOk=true;
                foreach(char c in normKey)if(Char.IsControl(c)){keyOk=false;break;}
                if(!keyOk)continue;
                string normPath=AtkBatteryTray.CustomDeviceIconStore.NormalizeIconPath(kv.Value);
                if(normPath!=null)cleanIcons[normKey]=normPath;
            }
            settings.DeviceCustomIcons=cleanIcons;
            if(settings.DeviceCustomCardImages==null)settings.DeviceCustomCardImages=new Dictionary<string,string>();
            var cleanCardImages=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var kv in settings.DeviceCustomCardImages) {
                if(cleanCardImages.Count>=64)break;
                string normKey=AudioBindings.NormalizeDevicePreferenceKey(kv.Key);
                if(normKey==null||normKey.Length>64)continue;
                bool keyOk=true;
                foreach(char c in normKey)if(Char.IsControl(c)){keyOk=false;break;}
                if(!keyOk)continue;
                string normPath=AtkBatteryTray.CustomDeviceCardImageStore.NormalizeCardImagePath(kv.Value);
                if(normPath!=null)cleanCardImages[normKey]=normPath;
            }
            settings.DeviceCustomCardImages=cleanCardImages;
            if(settings.DeviceCustomCardImageFits==null)settings.DeviceCustomCardImageFits=new Dictionary<string,string>();
            var cleanCardFits=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var kv in settings.DeviceCustomCardImageFits) {
                if(cleanCardFits.Count>=64)break;
                string normKey=AudioBindings.NormalizeDevicePreferenceKey(kv.Key);
                if(normKey==null||normKey.Length>64)continue;
                bool keyOk=true;
                foreach(char c in normKey)if(Char.IsControl(c)){keyOk=false;break;}
                if(!keyOk)continue;
                string normFit=AudioBindings.NormalizeCardImageFit(kv.Value);
                if(normFit!=null)cleanCardFits[normKey]=normFit;
            }
            settings.DeviceCustomCardImageFits=cleanCardFits;
            if(settings.DeviceKindOverrides==null)settings.DeviceKindOverrides=new Dictionary<string,string>();
            var cleanKindOverrides=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var kv in settings.DeviceKindOverrides) {
                if(cleanKindOverrides.Count>=64)break;
                string normKey=AudioBindings.NormalizeDevicePreferenceKey(kv.Key);
                if(normKey==null||normKey.Length>64)continue;
                bool keyOk=true;
                foreach(char c in normKey)if(Char.IsControl(c)){keyOk=false;break;}
                if(!keyOk)continue;
                string normKind=AudioBindings.NormalizeDeviceKindOverride(kv.Value);
                if(normKind!=null)cleanKindOverrides[normKey]=normKind;
            }
            settings.DeviceKindOverrides=cleanKindOverrides;
            if(settings.DeviceCustomDpiStages==null)settings.DeviceCustomDpiStages=new Dictionary<string,int[]>();
            var cleanDpiStages=new Dictionary<string,int[]>(StringComparer.Ordinal);
            foreach(var kv in settings.DeviceCustomDpiStages) {
                if(cleanDpiStages.Count>=64)break;
                string normKey=AudioBindings.NormalizeDevicePreferenceKey(kv.Key);
                if(normKey==null||normKey.Length>64)continue;
                bool keyOk=true;
                foreach(char c in normKey)if(Char.IsControl(c)){keyOk=false;break;}
                if(!keyOk)continue;
                int[] normStages=AudioBindings.NormalizeCustomDpiStages(kv.Value);
                if(normStages!=null)cleanDpiStages[normKey]=normStages;
            }
            settings.DeviceCustomDpiStages=cleanDpiStages;
            if(settings.AppAudioRoutes==null)settings.AppAudioRoutes=new Dictionary<string,string>();
            var cleanAppRoutes=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var kv in settings.AppAudioRoutes) {
                if(cleanAppRoutes.Count>=64)break;
                string normKey=AppAudioPolicy.NormalizeRouteKey(kv.Key);
                if(normKey==null)continue;
                if(AppAudioPolicy.IsValidEndpointId(kv.Value))cleanAppRoutes[normKey]=kv.Value.Trim();
            }
            settings.AppAudioRoutes=cleanAppRoutes;
            if(settings.KnownAdaptedDeviceIds==null)settings.KnownAdaptedDeviceIds=new List<string>();
            var cleanKnown=new List<string>();
            var seenKnown=new HashSet<string>(StringComparer.Ordinal);
            foreach(string rawKnown in settings.KnownAdaptedDeviceIds) {
                string norm=AudioBindings.NormalizeDevicePreferenceKey(rawKnown);
                if(norm!=null&&seenKnown.Add(norm)&&cleanKnown.Count<128)cleanKnown.Add(norm);
            }
            settings.KnownAdaptedDeviceIds=cleanKnown;
            if(settings.MutedNotificationDeviceIds==null)settings.MutedNotificationDeviceIds=new List<string>();
            var cleanMuted=new List<string>();
            var seenMuted=new HashSet<string>(StringComparer.Ordinal);
            foreach(string rawId in settings.MutedNotificationDeviceIds) {
                string norm=AudioBindings.NormalizeDevicePreferenceKey(rawId);
                if(norm==null)continue;
                ValidateDeviceId(norm);
                if(seenMuted.Add(norm))cleanMuted.Add(norm);
            }
            if(cleanMuted.Count>128)throw new InvalidDataException("Too many muted notification devices");
            settings.MutedNotificationDeviceIds=cleanMuted;
            if(settings.DeviceThresholds==null)settings.DeviceThresholds=new Dictionary<string,int>();
            if(settings.DeviceThresholds.Count>128)throw new InvalidDataException("Too many device warning thresholds");
            var cleanThresholds=new Dictionary<string,int>(StringComparer.Ordinal);
            foreach(var pair in settings.DeviceThresholds) {
                ValidateDeviceId(pair.Key);
                if(!AudioBindings.IsValidCustomWarningThreshold(pair.Value))throw new InvalidDataException("Invalid device warning threshold");
                string norm=AudioBindings.NormalizeDevicePreferenceKey(pair.Key);
                if(norm!=null)cleanThresholds[norm]=pair.Value;
            }
            settings.DeviceThresholds=cleanThresholds;
            if(settings.HideTrayIcon&&!AtkBatteryTray.TrayVisibilityPolicy.HasAlternativeSurface(settings))settings.HideTrayIcon=false;
            settings.UpdateInstallDirectory=String.IsNullOrWhiteSpace(settings.UpdateInstallDirectory)?null:settings.UpdateInstallDirectory.Trim();
            if(settings.UpdateInstallDirectory!=null) {
                if(settings.UpdateInstallDirectory.Length>240)throw new InvalidDataException("Invalid update install directory");
                foreach(char c in settings.UpdateInstallDirectory)if(Char.IsControl(c))throw new InvalidDataException("Invalid update install directory");
            }
            if(String.IsNullOrWhiteSpace(settings.SupporterToken)) {
                settings.SupporterToken=null;
            } else {
                var sb=new System.Text.StringBuilder();
                foreach(char c in settings.SupporterToken) {
                    if(Char.IsControl(c)&&c!='\r'&&c!='\n'&&c!='\t')throw new InvalidDataException("Invalid supporter token");
                    if(Char.IsWhiteSpace(c))continue;
                    sb.Append(c);
                    if(sb.Length>SupporterBadgeVerifier.MaxTokenLength)throw new InvalidDataException("Invalid supporter token");
                }
                settings.SupporterToken=sb.Length==0?null:sb.ToString();
            }
            if(String.IsNullOrWhiteSpace(settings.SupporterActivationLease)) {
                settings.SupporterActivationLease=null;
            } else {
                var sbLease=new System.Text.StringBuilder();
                foreach(char c in settings.SupporterActivationLease) {
                    if(Char.IsControl(c)&&c!='\r'&&c!='\n'&&c!='\t')throw new InvalidDataException("Invalid supporter activation lease");
                    if(Char.IsWhiteSpace(c))continue;
                    sbLease.Append(c);
                    if(sbLease.Length>SupporterActivationLeaseVerifier.MaxLeaseLength)throw new InvalidDataException("Invalid supporter activation lease");
                }
                settings.SupporterActivationLease=sbLease.Length==0?null:sbLease.ToString();
            }
            string cleanQq=settings.SupporterLastQqNumber==null?"":settings.SupporterLastQqNumber.Trim();
            settings.SupporterLastQqNumber=SupporterQqJoinClient.IsValidQqNumber(cleanQq)?cleanQq:null;
            string clean2faTag=settings.SupporterOffline2faTag==null?"":settings.SupporterOffline2faTag.Trim().ToUpperInvariant();
            string clean2faSec=settings.SupporterOffline2faSecret==null?"":settings.SupporterOffline2faSecret.Trim().ToUpperInvariant();
            if(SupporterOffline2fa.IsValidCredential(clean2faTag,clean2faSec)) {
                settings.SupporterOffline2faTag=clean2faTag;
                settings.SupporterOffline2faSecret=clean2faSec;
            } else {
                settings.SupporterOffline2faTag=null;
                settings.SupporterOffline2faSecret=null;
            }
            string cleanVipGid=settings.SupporterVipGroupId==null?"":settings.SupporterVipGroupId.Trim();
            settings.SupporterVipGroupId=System.Text.RegularExpressions.Regex.IsMatch(cleanVipGid,@"\A[1-9][0-9]{4,14}\z")?cleanVipGid:null;
            if(String.IsNullOrWhiteSpace(settings.SupporterVipGroupName)) {
                settings.SupporterVipGroupName=null;
            } else {
                var sbGn=new System.Text.StringBuilder();
                foreach(char c in settings.SupporterVipGroupName.Trim()) {
                    if(!Char.IsControl(c))sbGn.Append(c);
                    if(sbGn.Length>=48)break;
                }
                settings.SupporterVipGroupName=sbGn.Length==0?null:sbGn.ToString();
            }
            string cleanStyle=SupporterBadgeVerifier.NormalizeBadgeStyle(settings.SupporterBadgeStyle);
            settings.SupporterBadgeStyle=String.IsNullOrEmpty(cleanStyle)?null:cleanStyle;
            string cleanTheme=SupporterBadgeVerifier.NormalizeCardTheme(settings.SupporterBadgeTheme);
            settings.SupporterBadgeTheme=String.IsNullOrEmpty(cleanTheme)?null:cleanTheme;
            if(settings.ShowcaseDevices==null)settings.ShowcaseDevices=new List<ShowcaseDeviceEntry>();
            var cleanShowcase=new List<ShowcaseDeviceEntry>();
            var seenShowcase=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(int i=0;i<settings.ShowcaseDevices.Count&&cleanShowcase.Count<48;i++) {
                var sd=settings.ShowcaseDevices[i];
                if(sd==null||String.IsNullOrWhiteSpace(sd.Id))continue;
                string sid=sd.Id.Trim();
                if(!AudioBindings.IsShowcaseDeviceKey(sid)||sid.Length>64)continue;
                bool badId=false;
                foreach(char c in sid)if(Char.IsControl(c)){badId=true;break;}
                if(badId||!seenShowcase.Add(sid))continue;
                string sName=CleanBoundedText(sd.Name,48);
                if(sName==null)sName="展示设备";
                string sRole=ShowcaseDeviceEntry.NormalizeAudioRole(sd.AudioRole);
                string sOut=AppAudioPolicy.IsValidEndpointId(sd.OutputEndpointId)?sd.OutputEndpointId.Trim():null;
                string sIn=AppAudioPolicy.IsValidEndpointId(sd.InputEndpointId)?sd.InputEndpointId.Trim():null;
                int? sVid=sd.VendorId.HasValue&&sd.VendorId.Value>=0&&sd.VendorId.Value<=0xFFFF?sd.VendorId:null;
                int? sPid=sd.ProductId.HasValue&&sd.ProductId.Value>=0&&sd.ProductId.Value<=0xFFFF?sd.ProductId:null;
                string sActType = ShowcaseDeviceEntry.NormalizeActionType(sd.ActionType);
                string sRawTarget = CleanBoundedText(sd.ActionTarget, 256);
                string sActTarget = sActType == "url"
                    ? (ShowcaseDeviceEntry.IsSafeActionUrl(sRawTarget) ? sRawTarget : null)
                    : (sActType == "scene" ? CleanBoundedText(sRawTarget, 48) : null);
                var normEntry=new ShowcaseDeviceEntry {
                    Id=sid,
                    Name=sName,
                    Kind=ShowcaseDeviceEntry.NormalizeKind(sd.Kind),
                    Subtitle=CleanBoundedText(sd.Subtitle,64),
                    TransportLabel=CleanBoundedText(sd.TransportLabel,32),
                    VendorId=sVid,
                    ProductId=sPid,
                    AudioRole=sRole,
                    OutputEndpointId=sOut,
                    InputEndpointId=sIn,
                    ShowInTrayPanel=sd.ShowInTrayPanel,
                    Hidden=sd.Hidden,
                    ActionType=sActType,
                    ActionTarget=sActTarget,
                    BadgeTag=CleanBoundedText(sd.BadgeTag,16),
                    SpecsText=CleanBoundedText(sd.SpecsText,64),
                    AcquiredDate=ShowcaseDeviceEntry.CleanIsoDate(sd.AcquiredDate),
                    CreatedUtc=ShowcaseDeviceEntry.CleanIsoDate(sd.CreatedUtc),
                    AmbientStyle=ShowcaseDeviceEntry.NormalizeAmbientStyle(sd.AmbientStyle)
                };
                if(!normEntry.HasAudioCapability) {
                    normEntry.AudioRole="none";
                }
                cleanShowcase.Add(normEntry);
            }
            settings.ShowcaseDevices=cleanShowcase;
            if(settings.HiddenDeviceIds!=null) {
                settings.HiddenDeviceIds.RemoveAll(delegate(string hid){return AudioBindings.IsShowcaseDeviceKey(hid);});
            }
            if(settings.WebhookAlert==null)settings.WebhookAlert=new WebhookAlertSettings();
            settings.WebhookAlert.Normalize();
            if(settings.SceneAutomation==null)settings.SceneAutomation=new SceneAutomationSettings();
            settings.SceneAutomation.Normalize();
            if(settings.LowBatteryEco==null)settings.LowBatteryEco=new LowBatteryEcoSettings();
            settings.LowBatteryEco.Normalize();
            settings.PopupDeviceVisualMode=AudioBindings.NormalizePopupDeviceVisualMode(settings.PopupDeviceVisualMode);
            settings.PopupSupporterMode=AudioBindings.NormalizePopupSupporterMode(settings.PopupSupporterMode);
        }
        static void ValidateDeviceIds(List<string> ids) {
            if(ids.Count>128)throw new InvalidDataException("Too many device identifiers");
            var seen=new HashSet<string>(StringComparer.Ordinal);foreach(string id in ids){ValidateDeviceId(id);if(!seen.Add(id))throw new InvalidDataException("Duplicate device identifier");}
        }
        static void ValidateDeviceId(string id) {
            if(String.IsNullOrWhiteSpace(id)||id.Length>64||id!=id.Trim())throw new InvalidDataException("Invalid device identifier");
            foreach(char character in id)if(Char.IsControl(character))throw new InvalidDataException("Invalid device identifier");
        }
        internal static bool IsBidiChar(char c) {
            return (c>='\u202a'&&c<='\u202e')||(c>='\u2066'&&c<='\u2069')||c=='\u200e'||c=='\u200f'||c=='\u061c';
        }
        internal static string CleanBoundedText(string value,int maxLength) {
            if(String.IsNullOrWhiteSpace(value)||maxLength<=0)return null;
            var sb=new System.Text.StringBuilder(Math.Min(value.Length,maxLength));
            for(int i=0;i<value.Length&&sb.Length<maxLength;i++){
                char c=value[i];
                if(Char.IsControl(c)||IsBidiChar(c))continue;
                if(Char.IsHighSurrogate(c)){
                    if(i+1<value.Length&&Char.IsLowSurrogate(value[i+1])){
                        if(sb.Length+2>maxLength)break;
                        sb.Append(c);sb.Append(value[++i]);
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                sb.Append(c);
            }
            string clean=sb.ToString().Trim();
            return clean.Length==0?null:clean;
        }
        static string CleanAlias(string value,string fallback) {
            value=(value??"").Trim();if(value.Length==0)return fallback;
            if(value.Length>32)throw new InvalidDataException("Device name exceeds 32 characters");
            foreach(char c in value)if(Char.IsControl(c)||IsBidiChar(c))throw new InvalidDataException("Device name contains control characters");
            return value;
        }
        internal static AudioBindings LoadBindings(string path) {
            if(String.IsNullOrWhiteSpace(path))throw new ArgumentException("Invalid settings path.");
            if(!File.Exists(path))return new AudioBindings();
            FileAttributes attrs=File.GetAttributes(path);
            if((attrs&FileAttributes.Directory)!=0)throw new InvalidDataException("Audio settings path cannot be a directory");
            if((attrs&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(path))throw new InvalidDataException("Audio settings file cannot be a reparse point");
            byte[] raw;
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))using(var buffer=new MemoryStream()) {
                if(file.Length>65536)throw new InvalidDataException("Audio settings file is too large");
                byte[] chunk=new byte[8192];int read;
                while((read=file.Read(chunk,0,chunk.Length))>0) {
                    if(buffer.Length+read>65536)throw new InvalidDataException("Audio settings file is too large");
                    buffer.Write(chunk,0,read);
                }
                raw=buffer.ToArray();
            }
            int start=raw.Length>=3&&raw[0]==0xEF&&raw[1]==0xBB&&raw[2]==0xBF?3:0;
            using(var input=new MemoryStream(raw,start,raw.Length-start,false)) {
                var serializer=new DataContractJsonSerializer(typeof(AudioBindings));
                var document=new XmlDocument {XmlResolver=null};
                try{using(var reader=JsonReaderWriterFactory.CreateJsonReader(input,XmlDictionaryReaderQuotas.Max))document.Load(reader);}
                catch(XmlException error){throw new SerializationException("Invalid audio settings JSON",error);}
                // A malformed layout value must not discard the other settings.
                while(document.DocumentElement["PanelLayout"]!=null&&document.DocumentElement["PanelLayout"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["PanelLayout"]);
                while(document.DocumentElement["LowBatteryNotifications"]!=null&&document.DocumentElement["LowBatteryNotifications"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["LowBatteryNotifications"]);
                while(document.DocumentElement["AutoDetectMoreDevices"]!=null&&document.DocumentElement["AutoDetectMoreDevices"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["AutoDetectMoreDevices"]);
                while(document.DocumentElement["HideTrayIcon"]!=null&&document.DocumentElement["HideTrayIcon"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["HideTrayIcon"]);
                while(document.DocumentElement["UpdateInstallDirectory"]!=null&&document.DocumentElement["UpdateInstallDirectory"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["UpdateInstallDirectory"]);
                while(document.DocumentElement["AudioHotkeys"]!=null&&document.DocumentElement["AudioHotkeys"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["AudioHotkeys"]);
                while(document.DocumentElement["CriticalThreshold"]!=null&&document.DocumentElement["CriticalThreshold"].GetAttribute("type")!="number")document.DocumentElement.RemoveChild(document.DocumentElement["CriticalThreshold"]);
                while(document.DocumentElement["CriticalBatteryNotifications"]!=null&&document.DocumentElement["CriticalBatteryNotifications"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["CriticalBatteryNotifications"]);
                while(document.DocumentElement["DevicesOverviewLayout"]!=null&&document.DocumentElement["DevicesOverviewLayout"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["DevicesOverviewLayout"]);
                while(document.DocumentElement["MutedNotificationDeviceIds"]!=null&&document.DocumentElement["MutedNotificationDeviceIds"].GetAttribute("type")!="array")document.DocumentElement.RemoveChild(document.DocumentElement["MutedNotificationDeviceIds"]);
                while(document.DocumentElement["DeviceThresholds"]!=null&&document.DocumentElement["DeviceThresholds"].GetAttribute("type")!="array"&&document.DocumentElement["DeviceThresholds"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["DeviceThresholds"]);
                while(document.DocumentElement["FullChargeNotifications"]!=null&&document.DocumentElement["FullChargeNotifications"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["FullChargeNotifications"]);
                while(document.DocumentElement["DeviceSortMode"]!=null&&document.DocumentElement["DeviceSortMode"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["DeviceSortMode"]);
                while(document.DocumentElement["ChargingNotifications"]!=null&&document.DocumentElement["ChargingNotifications"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["ChargingNotifications"]);
                while(document.DocumentElement["DesktopWidget"]!=null&&document.DocumentElement["DesktopWidget"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["DesktopWidget"]);
                while(document.DocumentElement["TaskbarOverlay"]!=null&&document.DocumentElement["TaskbarOverlay"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["TaskbarOverlay"]);
                while(document.DocumentElement["LocalApi"]!=null&&document.DocumentElement["LocalApi"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["LocalApi"]);
                while(document.DocumentElement["ControlCenterBounds"]!=null&&document.DocumentElement["ControlCenterBounds"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["ControlCenterBounds"]);
                while(document.DocumentElement["LastTrayIconPosition"]!=null&&document.DocumentElement["LastTrayIconPosition"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["LastTrayIconPosition"]);
                while(document.DocumentElement["SkinPluginAutoStart"]!=null&&document.DocumentElement["SkinPluginAutoStart"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["SkinPluginAutoStart"]);
                while(document.DocumentElement["AutoStartInitialized"]!=null&&document.DocumentElement["AutoStartInitialized"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["AutoStartInitialized"]);
                while(document.DocumentElement["DpiControlEnabled"]!=null&&document.DocumentElement["DpiControlEnabled"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["DpiControlEnabled"]);
                while(document.DocumentElement["AutoSwitchHeadsetAudio"]!=null&&document.DocumentElement["AutoSwitchHeadsetAudio"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["AutoSwitchHeadsetAudio"]);
                while(document.DocumentElement["ManualMergedPairs"]!=null&&document.DocumentElement["ManualMergedPairs"].GetAttribute("type")!="array")document.DocumentElement.RemoveChild(document.DocumentElement["ManualMergedPairs"]);
                while(document.DocumentElement["DismissedMergePromptKeys"]!=null&&document.DocumentElement["DismissedMergePromptKeys"].GetAttribute("type")!="array")document.DocumentElement.RemoveChild(document.DocumentElement["DismissedMergePromptKeys"]);
                while(document.DocumentElement["GamepadVibrationAlert"]!=null&&document.DocumentElement["GamepadVibrationAlert"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["GamepadVibrationAlert"]);
                while(document.DocumentElement["LowBatterySoundAlert"]!=null&&document.DocumentElement["LowBatterySoundAlert"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["LowBatterySoundAlert"]);
                while(document.DocumentElement["DeviceCustomIcons"]!=null&&document.DocumentElement["DeviceCustomIcons"].GetAttribute("type")!="array"&&document.DocumentElement["DeviceCustomIcons"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["DeviceCustomIcons"]);
                while(document.DocumentElement["DeviceCustomCardImages"]!=null&&document.DocumentElement["DeviceCustomCardImages"].GetAttribute("type")!="array"&&document.DocumentElement["DeviceCustomCardImages"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["DeviceCustomCardImages"]);
                while(document.DocumentElement["DeviceCustomCardImageFits"]!=null&&document.DocumentElement["DeviceCustomCardImageFits"].GetAttribute("type")!="array"&&document.DocumentElement["DeviceCustomCardImageFits"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["DeviceCustomCardImageFits"]);
                while(document.DocumentElement["DeviceKindOverrides"]!=null&&document.DocumentElement["DeviceKindOverrides"].GetAttribute("type")!="array"&&document.DocumentElement["DeviceKindOverrides"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["DeviceKindOverrides"]);
                while(document.DocumentElement["PinHoverCardOnClick"]!=null&&document.DocumentElement["PinHoverCardOnClick"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["PinHoverCardOnClick"]);
                while(document.DocumentElement["Language"]!=null&&document.DocumentElement["Language"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["Language"]);
                while(document.DocumentElement["DeviceCustomDpiStages"]!=null&&document.DocumentElement["DeviceCustomDpiStages"].GetAttribute("type")!="array"&&document.DocumentElement["DeviceCustomDpiStages"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["DeviceCustomDpiStages"]);
                while(document.DocumentElement["AppAudioRoutes"]!=null&&document.DocumentElement["AppAudioRoutes"].GetAttribute("type")!="array"&&document.DocumentElement["AppAudioRoutes"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["AppAudioRoutes"]);
                while(document.DocumentElement["SupporterToken"]!=null&&document.DocumentElement["SupporterToken"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterToken"]);
                while(document.DocumentElement["SupporterActivationLease"]!=null&&document.DocumentElement["SupporterActivationLease"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterActivationLease"]);
                while(document.DocumentElement["SupporterLastQqNumber"]!=null&&document.DocumentElement["SupporterLastQqNumber"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterLastQqNumber"]);
                while(document.DocumentElement["SupporterOffline2faTag"]!=null&&document.DocumentElement["SupporterOffline2faTag"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterOffline2faTag"]);
                while(document.DocumentElement["SupporterOffline2faSecret"]!=null&&document.DocumentElement["SupporterOffline2faSecret"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterOffline2faSecret"]);
                while(document.DocumentElement["SupporterVipGroupId"]!=null&&document.DocumentElement["SupporterVipGroupId"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterVipGroupId"]);
                while(document.DocumentElement["SupporterVipGroupName"]!=null&&document.DocumentElement["SupporterVipGroupName"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterVipGroupName"]);
                while(document.DocumentElement["SupporterBadgeStyle"]!=null&&document.DocumentElement["SupporterBadgeStyle"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterBadgeStyle"]);
                while(document.DocumentElement["SupporterBadgeTheme"]!=null&&document.DocumentElement["SupporterBadgeTheme"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["SupporterBadgeTheme"]);
                while(document.DocumentElement["HideSupporterBadge"]!=null&&document.DocumentElement["HideSupporterBadge"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["HideSupporterBadge"]);
                while(document.DocumentElement["HiddenNoBatteryDeviceIds"]!=null&&document.DocumentElement["HiddenNoBatteryDeviceIds"].GetAttribute("type")!="array")document.DocumentElement.RemoveChild(document.DocumentElement["HiddenNoBatteryDeviceIds"]);
                while(document.DocumentElement["AlwaysShowAudioSwitchCard"]!=null&&document.DocumentElement["AlwaysShowAudioSwitchCard"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["AlwaysShowAudioSwitchCard"]);
                while(document.DocumentElement["HideMainPanelVolume"]!=null&&document.DocumentElement["HideMainPanelVolume"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["HideMainPanelVolume"]);
                while(document.DocumentElement["ShowcaseDevices"]!=null&&document.DocumentElement["ShowcaseDevices"].GetAttribute("type")!="array")document.DocumentElement.RemoveChild(document.DocumentElement["ShowcaseDevices"]);
                while(document.DocumentElement["WebhookAlert"]!=null&&document.DocumentElement["WebhookAlert"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["WebhookAlert"]);
                while(document.DocumentElement["SceneAutomation"]!=null&&document.DocumentElement["SceneAutomation"].GetAttribute("type")!="object")document.DocumentElement.RemoveChild(document.DocumentElement["SceneAutomation"]);
                while(document.DocumentElement["PopupDeviceVisualMode"]!=null&&document.DocumentElement["PopupDeviceVisualMode"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["PopupDeviceVisualMode"]);
                while(document.DocumentElement["PopupSupporterMode"]!=null&&document.DocumentElement["PopupSupporterMode"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["PopupSupporterMode"]);
                while(document.DocumentElement["VisualTactileMode"]!=null&&document.DocumentElement["VisualTactileMode"].GetAttribute("type")!="string")document.DocumentElement.RemoveChild(document.DocumentElement["VisualTactileMode"]);
                while(document.DocumentElement["EnableMicroSounds"]!=null&&document.DocumentElement["EnableMicroSounds"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["EnableMicroSounds"]);
                while(document.DocumentElement["AllowCompanionAudioControl"]!=null&&document.DocumentElement["AllowCompanionAudioControl"].GetAttribute("type")!="boolean")document.DocumentElement.RemoveChild(document.DocumentElement["AllowCompanionAudioControl"]);
                LowBatteryEcoSettings.RepairXml(document.DocumentElement);
                var fields=new AudioBindings();TrayConfiguration.ReadFields(document.DocumentElement,fields);
                AudioBindings settings;
                using(var reader=new XmlNodeReader(document))settings=serializer.ReadObject(reader) as AudioBindings;
                if(settings==null)throw new InvalidDataException("Invalid audio settings");
                settings.TrayGroups=fields.TrayGroups;settings.TrayIconStyle=fields.TrayIconStyle;settings.TrayGroupHintShown=fields.TrayGroupHintShown;settings.PrimaryTrayGroupName=fields.PrimaryTrayGroupName;
                settings.HiddenDeviceIds=SanitizeLoadedDeviceIds(settings.HiddenDeviceIds);
                settings.HiddenNoBatteryDeviceIds=SanitizeLoadedDeviceIds(settings.HiddenNoBatteryDeviceIds);
                settings.DeviceOrder=SanitizeLoadedDeviceIds(settings.DeviceOrder);
                settings.SupporterToken=UnprotectSupporterSecret(settings.SupporterToken);
                settings.SupporterActivationLease=UnprotectSupporterSecret(settings.SupporterActivationLease);
                settings.SupporterOffline2faSecret=UnprotectSupporterSecret(settings.SupporterOffline2faSecret);
                Validate(settings);
                return settings;
            }
        }
        const string SupporterDpapiPrefix="dpapi:v1:";
        static readonly byte[] SupporterDpapiEntropy=System.Text.Encoding.UTF8.GetBytes("MyFinderDeviceBattery.SupporterSecret.v1");
        internal static Func<byte[],byte[]> DpapiProtectOverride;
        internal static string LastSecretProtectionError;
        internal static string ProtectSupporterSecret(string plain) {
            if(String.IsNullOrEmpty(plain))return null;
            if(plain.StartsWith(SupporterDpapiPrefix,StringComparison.Ordinal))return plain;
            try {
                byte[] raw=System.Text.Encoding.UTF8.GetBytes(plain);
                byte[] enc=DpapiProtectOverride!=null
                    ?DpapiProtectOverride(raw)
                    :System.Security.Cryptography.ProtectedData.Protect(raw,SupporterDpapiEntropy,System.Security.Cryptography.DataProtectionScope.CurrentUser);
                return SupporterDpapiPrefix+Convert.ToBase64String(enc);
            }catch(Exception ex) {
                SafeDiagnostic.Transition("settings","dpapi_protect_err:"+ex.GetType().Name);
                throw new System.Security.Cryptography.CryptographicException("Windows DPAPI 凭据加密失败，已中止写入以防明文泄露。",ex);
            }
        }
        static void TryReadExistingRawSupporterFields(string path,out string rawToken,out string rawLease,out string rawOfflineSecret) {
            rawToken=null;rawLease=null;rawOfflineSecret=null;
            if(String.IsNullOrEmpty(path)||!File.Exists(path))return;
            try {
                byte[] rawBytes=File.ReadAllBytes(path);
                if(rawBytes.Length==0||rawBytes.Length>65536)return;
                using(var reader=System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(rawBytes,new System.Xml.XmlDictionaryReaderQuotas {MaxStringContentLength=65536})) {
                    var doc=new System.Xml.XmlDocument();
                    doc.Load(reader);
                    if(doc.DocumentElement==null)return;
                    var tokNode=doc.DocumentElement["SupporterToken"];
                    if(tokNode!=null&&tokNode.GetAttribute("type")=="string")rawToken=tokNode.InnerText;
                    var leaseNode=doc.DocumentElement["SupporterActivationLease"];
                    if(leaseNode!=null&&leaseNode.GetAttribute("type")=="string")rawLease=leaseNode.InnerText;
                    var secNode=doc.DocumentElement["SupporterOffline2faSecret"];
                    if(secNode!=null&&secNode.GetAttribute("type")=="string")rawOfflineSecret=secNode.InnerText;
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("settings","read_raw_secret_err:"+ex.GetType().Name);
            }
        }
        static string ProtectSupporterSecretOrKeepExisting(string plain,string existingRaw,ref bool keptExisting) {
            if(String.IsNullOrEmpty(plain))return null;
            try {
                return ProtectSupporterSecret(plain);
            }catch(System.Security.Cryptography.CryptographicException) {
                if(!String.IsNullOrEmpty(existingRaw)&&existingRaw.StartsWith(SupporterDpapiPrefix,StringComparison.Ordinal)) {
                    string existingPlain=UnprotectSupporterSecret(existingRaw);
                    if(String.Equals(existingPlain,plain,StringComparison.Ordinal)) {
                        keptExisting=true;
                        return existingRaw;
                    }
                }
                throw;
            }
        }
        internal static string UnprotectSupporterSecret(string stored) {
            if(String.IsNullOrWhiteSpace(stored))return null;
            string trimmed=stored.Trim();
            if(!trimmed.StartsWith(SupporterDpapiPrefix,StringComparison.Ordinal))return trimmed;
            try {
                string b64=trimmed.Substring(SupporterDpapiPrefix.Length);
                byte[] enc=Convert.FromBase64String(b64);
                byte[] raw=System.Security.Cryptography.ProtectedData.Unprotect(enc,SupporterDpapiEntropy,System.Security.Cryptography.DataProtectionScope.CurrentUser);
                return System.Text.Encoding.UTF8.GetString(raw);
            }catch(Exception ex) {
                SafeDiagnostic.Transition("settings","dpapi_unprotect_err:"+ex.GetType().Name);
                return null;
            }
        }
        static List<string> SanitizeLoadedDeviceIds(List<string> raw) {
            var clean=new List<string>();
            if(raw==null)return clean;
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(string id in raw) {
                if(String.IsNullOrWhiteSpace(id))continue;
                string trimmed=id.Trim();
                if(trimmed.Length>64)continue;
                bool bad=false;
                foreach(char c in trimmed)if(Char.IsControl(c)){bad=true;break;}
                if(!bad&&seen.Add(trimmed)&&clean.Count<128)clean.Add(trimmed);
            }
            return clean;
        }
        internal static void SaveBindings(string path,AudioBindings bindings) {
            if(String.IsNullOrWhiteSpace(path))throw new ArgumentException("Invalid settings path.");
            if(bindings==null)throw new InvalidDataException("Invalid audio settings");
            if(File.Exists(path)) {
                FileAttributes attrs=File.GetAttributes(path);
                if((attrs&FileAttributes.Directory)!=0)throw new InvalidDataException("Audio settings path cannot be a directory");
                if((attrs&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(path))throw new InvalidDataException("Audio settings file cannot be a reparse point");
            }
            bindings=bindings.Clone();Validate(bindings);
            var diskBindings=bindings.Clone();
            string existingRawTok,existingRawLease,existingRaw2fa;
            TryReadExistingRawSupporterFields(path,out existingRawTok,out existingRawLease,out existingRaw2fa);
            bool keptExisting=false;
            try {
                diskBindings.SupporterToken=ProtectSupporterSecretOrKeepExisting(diskBindings.SupporterToken,existingRawTok,ref keptExisting);
                diskBindings.SupporterActivationLease=ProtectSupporterSecretOrKeepExisting(diskBindings.SupporterActivationLease,existingRawLease,ref keptExisting);
                diskBindings.SupporterOffline2faSecret=ProtectSupporterSecretOrKeepExisting(diskBindings.SupporterOffline2faSecret,existingRaw2fa,ref keptExisting);
            }catch(System.Security.Cryptography.CryptographicException) {
                LastSecretProtectionError="Windows 凭据加密服务异常，已阻止明文写入，原有配置保持不变。";
                throw;
            }
            LastSecretProtectionError=keptExisting?"Windows 凭据加密服务异常，已保留原有密文未降级明文。":null;
            string directory=Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(directory);
            string temporary=Path.Combine(directory,".audio-"+Guid.NewGuid().ToString("N")+".tmp");
            try {
                using(var output=File.Create(temporary)) {
                    new DataContractJsonSerializer(typeof(AudioBindings)).WriteObject(output,diskBindings);
                    if(output.Length>65536)throw new InvalidDataException("Audio settings file is too large");
                }
                for(int attempt=0;attempt<3;attempt++) {
                    try {
                        AtomicText.ReplaceFile(temporary,path);
                        break;
                    } catch(IOException) {
                        if(attempt==2)throw;
                        System.Threading.Thread.Sleep(attempt==0?25:60);
                    } catch(UnauthorizedAccessException) {
                        if(attempt==2)throw;
                        System.Threading.Thread.Sleep(attempt==0?25:60);
                    }
                }
            } finally {
                try{if(File.Exists(temporary))File.Delete(temporary);}
                catch(Exception ex){SafeDiagnostic.Transition("settings","cleanup_save_tmp:"+ex.GetType().Name);}
            }
        }
    }
}
