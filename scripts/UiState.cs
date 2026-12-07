using System;
using System.Collections.Generic;
using System.Drawing;
using AtkBattery;

namespace AtkBatteryTray {
    public sealed class BatteryView {
        public string Name;
        public int? Percent;
        public bool Fresh, Charging, WiredCharging;
        public bool Approximate;
        public bool Unconfirmed;
        public bool ExternalChargeSpike;
        public bool SystemProvided;
        public DateTime ConfirmedAt,QueriedAt;
        public static string FormatTime(DateTime value){var local=value.ToLocalTime();return value==DateTime.MinValue?"":local.ToString(local.Date==DateTime.Now.Date?"HH:mm":"M/d HH:mm");}
        public string TimeText {get {return FormatTime(ConfirmedAt);}}
        public string QueryText {get{return FormatTime(QueriedAt);}}
        public string ChargingLabel {get {return ExternalChargeSpike?"外接充电（电压虚高）":!Charging?"":(WiredCharging?"已插线充电":"充电中");}}
        public string Key {get {return Name+"|"+Percent+"|"+Fresh+"|"+Charging+"|"+WiredCharging+"|"+Approximate+"|"+Unconfirmed+"|"+ExternalChargeSpike+"|"+SystemProvided+"|"+(!Fresh?TimeText:"")+"|"+(SystemProvided?QueryText:"");}}
        public string Tooltip {get {return TooltipFor(Name);}}
        public string TooltipFor(string displayName) {return displayName+" "+(Percent.HasValue?(Approximate?"约":"")+Percent+"%"+(Unconfirmed?"（待确认）":""):"--")+
            (ExternalChargeSpike&&Fresh?" · 外接充电中（电压虚高，拔线后更新真实电量）":
            Percent.HasValue&&SystemProvided?"（系统提供"+(String.IsNullOrEmpty(QueryText)?"":"，最近查询 "+QueryText)+"）":
            Percent.HasValue&&!Fresh?String.IsNullOrEmpty(TimeText)?"（历史读数，时间未知）":"（上次 "+TimeText+"）":Charging?" · "+ChargingLabel:"");}
    }
    public sealed class TrayView {
        public BatteryView Battery;
        public string Tooltip;
        public string DeviceKind;
        public bool UpdateBadge;
        public Color UpdateColor;
    }
    internal sealed class AudioCardView {
        internal string Title,Kind,Subtitle,EndpointId,HeadsetSubtitle;
        internal bool HasTarget {get{return !String.IsNullOrEmpty(EndpointId);}}
    }
    public sealed class PanelFeedback {
        public int PendingStage=-1;
        public string PendingOutput, DpiFailure, AudioFailure, SessionNotice;
        public string UpdatedNotice;
        public bool MicrophonePending, ManualRefreshing,AudioBlocked;
        public bool ShowPendingHints;
        public int HoverAction=-1,PressedAction=-1;
        public int KeyboardFocus=-1;
        public int VolumePreview=-1;
        public string SessionVolumePreviewKey;
        public int SessionVolumePreviewValue=-1;
        public string Key {get {return PendingStage+"|"+PendingOutput+"|"+MicrophonePending+"|"+ManualRefreshing+"|"+AudioBlocked+"|"+DpiFailure+"|"+AudioFailure+"|"+SessionNotice+"|"+KeyboardFocus+"|"+ShowPendingHints+"|"+HoverAction+"|"+PressedAction+"|"+VolumePreview+"|"+SessionVolumePreviewKey+"|"+SessionVolumePreviewValue+"|"+UpdatedNotice;}}
    }
    public static class UiState {
        // Receiver audio endpoints can remain active after the wireless headset disconnects.
        // Use existing readings only, and restrict this exclusion to card visibility.
        internal static bool IsDisconnectedWirelessHeadset(AudioDeviceChoice endpoint,HeadsetReading headset,IEnumerable<WirelessDevice> wirelessDevices) {
            if(endpoint==null||endpoint.Flow!=0)return false;
            if(headset!=null&&headset.ReceiverPresent&&!VisualDesign.ShouldShowHeadset(headset)&&AudioControl.IsHyperXEndpoint(endpoint.InterfaceName,endpoint.Name,0))return true;
            if(wirelessDevices!=null&&!String.IsNullOrWhiteSpace(endpoint.InterfaceName))foreach(var device in wirelessDevices)
                if(device!=null&&device.Kind=="headset"&&(!device.Online||device.ConnectionState=="disconnected"||device.ConnectionState=="unconfirmed")&&
                    String.Equals(endpoint.InterfaceName.Trim(),(device.Name??"").Trim(),StringComparison.OrdinalIgnoreCase))return true;
            return false;
        }
        static AudioDeviceChoice FindRenderEndpoint(AudioReading audio,string id) {
            if(audio==null||audio.Devices==null||String.IsNullOrEmpty(id))return null;
            foreach(var endpoint in audio.Devices)if(endpoint!=null&&endpoint.Flow==0&&AudioControl.SameId(endpoint.Id,id))return endpoint;
            return null;
        }
        static AudioCardView BuildAudioCard(AudioReading audio,string headsetId,string headsetSubtitle) {
            string title="耳机",kind="headset",subtitle=headsetSubtitle;
            if(audio!=null) {
                if(audio.ActiveOutput=="speaker") {
                    var speaker=FindRenderEndpoint(audio,audio.SpeakerId)??FindRenderEndpoint(audio,audio.ConsoleOutputId);
                    title="扬声器";kind="speaker";
                    subtitle=speaker!=null&&!String.IsNullOrWhiteSpace(speaker.Name)?speaker.Name:
                        !String.IsNullOrWhiteSpace(audio.SpeakerName)?audio.SpeakerName:"扬声器端点";
                }else if(audio.ActiveOutput!="headset"&&!String.IsNullOrEmpty(headsetId)) {
                    var active=FindRenderEndpoint(audio,audio.ConsoleOutputId);
                    bool knownNonHeadphone=active!=null&&active.FormFactor.HasValue&&active.FormFactor.Value>=0&&active.FormFactor.Value<10&&!AudioControl.IsHeadphone(active.FormFactor);
                    if(knownNonHeadphone&&!AudioControl.SameId(active.Id,headsetId)) {
                        title=String.IsNullOrEmpty(audio.SpeakerId)||AudioControl.SameId(audio.SpeakerId,active.Id)?"扬声器":"当前音源";
                        kind="speaker";
                        subtitle=!String.IsNullOrWhiteSpace(active.Name)?active.Name:"扬声器端点";
                    }
                }
            }
            return new AudioCardView {Title=title,Kind=kind,Subtitle=subtitle,EndpointId=headsetId,HeadsetSubtitle=headsetSubtitle};
        }
        static bool IsEndpointActiveOutput(AudioReading audio,AudioDeviceChoice endpoint) {
            if(audio==null||endpoint==null||String.IsNullOrEmpty(endpoint.Id))return false;
            if(!String.IsNullOrEmpty(audio.ConsoleOutputId)&&AudioControl.SameId(audio.ConsoleOutputId,endpoint.Id))return true;
            if(!String.IsNullOrEmpty(audio.MultimediaOutputId)&&AudioControl.SameId(audio.MultimediaOutputId,endpoint.Id))return true;
            if(audio.ActiveOutput=="headset"&&!String.IsNullOrEmpty(audio.HeadsetId)&&AudioControl.SameId(audio.HeadsetId,endpoint.Id))return true;
            return false;
        }
        internal static AudioCardView AudioCard(AudioReading audio,AudioBindings preferences,HeadsetReading headset=null,IEnumerable<WirelessDevice> wirelessDevices=null) {
            if(audio==null||audio.Devices==null)return null;
            string bound=preferences.HeadsetEndpointId;
            if(!String.IsNullOrEmpty(bound))foreach(var endpoint in audio.Devices)
                if(endpoint!=null&&endpoint.Flow==0&&AudioControl.SameId(endpoint.Id,bound)) {
                    if(IsDisconnectedWirelessHeadset(endpoint,headset,wirelessDevices)) {
                        // Keep switcher card available when Windows audio is still routed to the disconnected headset dongle (#1816).
                        if(IsEndpointActiveOutput(audio,endpoint))return BuildAudioCard(audio,endpoint.Id,(endpoint.Name??"耳机端点")+"（已断开，可切回扬声器）");
                        return null;
                    }
                    return BuildAudioCard(audio,endpoint.Id,endpoint.Name??"耳机端点");
                }
            AudioDeviceChoice single=null;AudioDeviceChoice activeDisconnected=null;int count=0;
            foreach(var endpoint in audio.Devices)if(endpoint!=null&&endpoint.Flow==0&&AudioControl.IsHeadphone(endpoint.FormFactor)) {
                if(IsDisconnectedWirelessHeadset(endpoint,headset,wirelessDevices)) {
                    if(activeDisconnected==null&&IsEndpointActiveOutput(audio,endpoint))activeDisconnected=endpoint;
                    continue;
                }
                single=endpoint;count++;
            }
            if(count==0) {
                if(activeDisconnected!=null)return BuildAudioCard(audio,activeDisconnected.Id,(activeDisconnected.Name??"耳机端点")+"（已断开，可切回扬声器）");
                return null;
            }
            if(count>1)return BuildAudioCard(audio,null,"多个耳机端点，请在音频设置中绑定");
            return BuildAudioCard(audio,String.IsNullOrEmpty(bound)?single.Id:null,String.IsNullOrEmpty(bound)?single.Name??"耳机端点":"已绑定耳机未连接，请在音频设置中绑定");
        }
        public const double ActiveInputHoldCapSeconds = 14400.0;
        public static double FreshWindowSeconds() {
            int bg = 60;
            try { bg = DeviceSettings.Current.BackgroundSeconds; } catch (Exception) { bg = 60; }
            return Math.Max(150.0, bg * 2.25);
        }
        public static double ActivityRenewalSeconds() {
            double window = FreshWindowSeconds();
            return Math.Max(45.0, window - 40.0);
        }
        public static bool Recent(DateTime timestamp,DateTime now,double seconds) {
            return timestamp!=DateTime.MinValue&&timestamp<=now.AddSeconds(5)&&(now-timestamp).TotalSeconds<=seconds;
        }
        public static BatteryView Mouse(BatteryReading current,BatteryReading last,DateTime now) {
            return Mouse(current,last,now,DateTime.MinValue);
        }
        public static BatteryView Mouse(BatteryReading current,BatteryReading last,DateTime now,DateTime lastActiveInputUtc) {
            var value=current??last;
            double window=FreshWindowSeconds();
            bool recentRead=current!=null&&Recent(current.TimestampUtc,now,window);
            bool activeHold=current!=null&&current.Percent>=0&&current.Percent<=100&&Recent(current.TimestampUtc,now,ActiveInputHoldCapSeconds)&&Recent(lastActiveInputUtc,now,window);
            bool fresh=recentRead||activeHold;
            bool externalSpike=fresh&&current!=null&&current.ExternalChargeSpike;
            return new BatteryView {Name="鼠标",Percent=value==null?(int?)null:value.Percent,
                Fresh=fresh,
                Charging=current!=null&&current.Charging&&recentRead,
                Approximate=externalSpike,
                ExternalChargeSpike=externalSpike,
                ConfirmedAt=value==null?DateTime.MinValue:value.TimestampUtc};
        }
        public static BatteryView Headset(HeadsetReading value,DateTime now) {
            bool connected=value!=null&&value.Connected;
            bool radio=connected&&value.ConnectionVerified;
            double window=FreshWindowSeconds();
            return new BatteryView {Name="耳机",Percent=connected&&value.Percent.HasValue&&value.Percent>=0&&value.Percent<=100?value.Percent:null,
                Fresh=radio&&value.Percent.HasValue&&Recent(value.BatteryTimestampUtc,now,window),
                Charging=radio&&value.Charging==true&&Recent(value.ChargingTimestampUtc,now,window),
                ConfirmedAt=connected?value.BatteryTimestampUtc:DateTime.MinValue};
        }
        public static TrayView Tray(string source,BatteryView mouse,BatteryView headset) {
            BatteryView chosen=mouse;
            if(source=="headset")chosen=headset;
            else if(source=="lowest") {
                if(headset.Percent.HasValue&&(!mouse.Percent.HasValue||
                    (headset.Fresh==mouse.Fresh?headset.Percent<mouse.Percent:headset.Fresh)))chosen=headset;
            }
            string tooltip=(source=="lowest"?"最低电量 · ":"")+chosen.Name+"\n"+mouse.Tooltip+" | "+headset.Tooltip;
            if(tooltip.Length>63)tooltip=tooltip.Substring(0,62)+"…";
            return new TrayView {Battery=chosen,Tooltip=tooltip,DeviceKind=chosen==headset?"headset":"mouse"};
        }
        public static bool SkipConfirmedStage(DpiConfig dpi,string error,int requested,bool switching,DateTime now) {
            return !switching&&dpi!=null&&dpi.ActiveStage==requested&&String.IsNullOrEmpty(error)&&Recent(dpi.TimestampUtc,now,5);
        }
        public static string SyncText(BatteryView reading,DateTime now) {
            if(reading==null||!reading.Percent.HasValue)return "等待设备回读";
            if(!reading.Fresh||!Recent(reading.ConfirmedAt,now,ActiveInputHoldCapSeconds))return "上次确认 "+reading.TimeText;
            int seconds=(int)Math.Max(0,(now-reading.ConfirmedAt).TotalSeconds);
            return seconds<5?"刚刚确认":seconds<60?(seconds/5*5)+"秒前确认":(seconds/60)+"分钟前确认";
        }
        public static Size ScaleSize(Size logical,float scale) {
            return new Size((int)Math.Round(logical.Width*scale),(int)Math.Round(logical.Height*scale));
        }
        public static PointF LogicalPoint(Point physical,float scale) {return new PointF(physical.X/scale,physical.Y/scale);}
        public static string EndpointName(AudioReading audio,string id) {
            if(audio!=null&&audio.Devices!=null)foreach(var device in audio.Devices)
                if(String.Equals(id,device.Id,StringComparison.OrdinalIgnoreCase))return device.Name;
            return String.IsNullOrEmpty(id)?"未检测到":"设备未连接";
        }
        public static string CurrentOutputName(AudioReading audio) {
            if(audio==null)return "系统输出未确认";
            string id=audio.ConsoleOutputId;
            if(String.IsNullOrEmpty(id))return "未检测到系统输出";
            if(audio.Devices!=null)foreach(var device in audio.Devices)
                if(device!=null&&AudioControl.SameId(id,device.Id)&&!String.IsNullOrWhiteSpace(device.Name))return device.Name;
            if(AudioControl.SameId(id,audio.SpeakerId)&&!String.IsNullOrWhiteSpace(audio.SpeakerName))return audio.SpeakerName;
            if(AudioControl.SameId(id,audio.HeadsetId)&&!String.IsNullOrWhiteSpace(audio.HeadsetName))return audio.HeadsetName;
            return "当前系统输出（名称未确认）";
        }
    }
    public sealed class LowBatteryPolicy {
        public const int RecoveryHysteresis = 5;
        readonly Dictionary<string,bool> notified=new Dictionary<string,bool>();
        public bool IsLatched(string device) {bool value;return notified.TryGetValue(device,out value)&&value;}
        public void Restore(string device,bool value) {notified[device]=value;}
        public bool Observe(string device,BatteryView battery,bool mayNotify,int threshold=20) {
            if(battery.Unconfirmed||battery.SystemProvided||!battery.Fresh||!battery.Percent.HasValue)return false;
            int resetAt=Math.Min(100,threshold+RecoveryHysteresis);
            if(battery.Charging||battery.Percent>=resetAt){notified[device]=false;return false;}
            if(battery.Percent>threshold||IsLatched(device)||!mayNotify)return false;
            notified[device]=true;return true;
        }
    }
    public sealed class FullChargePolicy {
        public const int ResetPercent = 95;
        public const double QuietPeriodMinutes = 5.0;
        sealed class Entry {
            public bool Initialized;
            public bool SeenBelowFull;
            public bool WasCharging;
            public bool NotifiedFull;
            public DateTime? LastNotifiedUtc;
        }
        readonly Dictionary<string,Entry> entries=new Dictionary<string,Entry>(StringComparer.Ordinal);
        public bool Observe(string device,BatteryView battery,bool mayNotify,DateTime utcNow) {
            if(String.IsNullOrEmpty(device)||battery==null||battery.Unconfirmed||battery.ExternalChargeSpike||battery.SystemProvided||!battery.Fresh||!battery.Percent.HasValue)return false;
            Entry state;
            if(!entries.TryGetValue(device,out state)) {
                state=new Entry();
                entries[device]=state;
            }
            int pct=battery.Percent.Value;
            bool chg=battery.Charging;
            if(!state.Initialized) {
                state.Initialized=true;
                state.WasCharging=chg;
                if(pct>=100) {
                    state.NotifiedFull=true;
                    state.SeenBelowFull=false;
                } else {
                    state.NotifiedFull=false;
                    state.SeenBelowFull=true;
                }
                return false;
            }
            if(pct<=ResetPercent) {
                state.NotifiedFull=false;
                state.SeenBelowFull=true;
            } else if(pct<100) {
                state.SeenBelowFull=true;
            }
            bool trigger=false;
            bool deferredByQuietUi=false;
            if(pct>=100&&(chg||state.WasCharging)&&state.SeenBelowFull&&!state.NotifiedFull) {
                bool quiet=state.LastNotifiedUtc.HasValue&&(utcNow-state.LastNotifiedUtc.Value).TotalMinutes<QuietPeriodMinutes;
                if(!quiet) {
                    if(mayNotify) {
                        state.NotifiedFull=true;
                        state.SeenBelowFull=false;
                        state.LastNotifiedUtc=utcNow;
                        trigger=true;
                    } else {
                        deferredByQuietUi=true;
                    }
                }
            }
            if(!deferredByQuietUi)state.WasCharging=chg;
            return trigger;
        }
        public void Clear() { entries.Clear(); }
    }
    public sealed class ExternalChargeSpikeGuard {
        public const int MaxBaselinePercent = 85;
        public const int MinJumpPercent = 15;
        public const int TargetMinPercent = 99;
        public const double MaxImpossibleWindowSeconds = 600.0;
        public const double SecondsPerPercent = 20.0;
        public const double MinSoakSeconds = 900.0;
        public const double SoakSecondsPerPercent = 45.0;
        bool hasBaseline, online, spikeActive;
        int baselinePercent, spikeBaseline;
        DateTime baselineUtc, spikeStartedUtc;
        double requiredSoakSeconds;
        public bool IsSpikeActive { get { return spikeActive; } }
        public int? HeldPercent { get { return spikeActive ? (int?)spikeBaseline : null; } }
        public void MarkOffline() {
            online = false;
            spikeActive = false;
        }
        public void Reset() {
            hasBaseline = false;
            online = false;
            spikeActive = false;
        }
        public int Observe(int percent, DateTime nowUtc, out bool spiked) {
            return Observe(percent, false, nowUtc, out spiked);
        }
        public int Observe(int percent, bool charging, DateTime nowUtc, out bool spiked) {
            spiked = false;
            if (percent < 0 || percent > 100) return percent;
            if (spikeActive) {
                if (percent < TargetMinPercent) {
                    spikeActive = false;
                    hasBaseline = true;
                    online = true;
                    baselinePercent = percent;
                    baselineUtc = nowUtc;
                    return percent;
                }
                double soak = (nowUtc - spikeStartedUtc).TotalSeconds;
                if (!charging && soak >= requiredSoakSeconds) {
                    spikeActive = false;
                    hasBaseline = true;
                    online = true;
                    baselinePercent = percent;
                    baselineUtc = nowUtc;
                    return percent;
                }
                spiked = true;
                return spikeBaseline;
            }
            if (hasBaseline && online && baselinePercent <= MaxBaselinePercent && percent >= TargetMinPercent) {
                int delta = percent - baselinePercent;
                if (delta >= MinJumpPercent) {
                    double elapsed = (nowUtc - baselineUtc).TotalSeconds;
                    double impossibleWindow = Math.Min(MaxImpossibleWindowSeconds, delta * SecondsPerPercent);
                    if (elapsed >= 0.0 && elapsed < impossibleWindow) {
                        spikeActive = true;
                        spikeBaseline = baselinePercent;
                        spikeStartedUtc = nowUtc;
                        requiredSoakSeconds = Math.Max(MinSoakSeconds, (100 - baselinePercent) * SoakSecondsPerPercent);
                        spiked = true;
                        return spikeBaseline;
                    }
                }
            }
            if (!(charging && percent >= TargetMinPercent)) {
                hasBaseline = true;
                online = true;
                baselinePercent = percent;
                baselineUtc = nowUtc;
            }
            return percent;
        }
    }
}
