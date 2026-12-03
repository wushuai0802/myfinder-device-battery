using System;
using System.Collections.Generic;
using System.Drawing;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class WirelessCard {
        internal string Id,Name,Kind,Subtitle;
        internal BatteryView Battery;
        internal WirelessDevice Device;
        internal bool NativeMouse,NativeHeadset,AudioOnly,Hidden;
        internal int Height {get{return VisualDesign.GridLayout?GridLayout.TileHeight:NativeMouse?VisualDesign.MouseCardHeight(Dpi):NativeHeadset||AudioOnly?VisualDesign.HeadsetCardHeight:WirelessLayout.DpiStageCount(Device)>0?WirelessLayout.DpiStageCount(Device)>4?VisualDesign.CardHeightExpanded:VisualDesign.CardHeightNormal:VisualDesign.GenericCardHeight;}}
        internal DpiConfig Dpi;
        internal float Top;
        internal RectangleF Tile;
        internal RectangleF DpiTrack;
    }
    internal sealed class WirelessLayout {
        // One physical mouse seen twice: the native receiver path and the same model on its
        // own cable (charging). Native receiver -> exact wired VID/PID of that model (#T61:
        // ATK A9 Air+ receiver 373B:1278, cable 373B:1293). Only these pairs merge.
        internal static readonly int[][] NativeWiredTwins={new[]{0x373B,0x1293}};
        // The unique wired twin of the native mouse, or null (none, or more than one: a
        // second mouse of the same model must never be folded into the native card).
        internal static WirelessDevice WiredTwin(IEnumerable<WirelessDevice> devices) {
            WirelessDevice found=null;
            if(devices==null)return null;
            foreach(var device in devices) {
                if(device==null||device.Kind!="mouse"||!device.VendorId.HasValue||!device.ProductId.HasValue)continue;
                foreach(var twin in NativeWiredTwins)if(device.VendorId.Value==twin[0]&&device.ProductId.Value==twin[1]){if(found!=null)return null;found=device;}
            }
            return found;
        }
        // Merge only when it is the cable of the same mouse: the receiver reading is stale
        // (the mouse talks over the cable now) or the cable reports charging. A fresh
        // receiver reading next to a fresh, not charging wired one is two mice: keep both.
        // The merged card keeps the native name, position and DPI; the battery and charging
        // state come from whichever reading is current, preferring the cable's.
        internal static bool FoldTwin(BatteryView native,BatteryView wired,out BatteryView merged) {
            merged=native;
            if(native==null||wired==null)return false;
            if(native.Fresh&&wired.Fresh&&!wired.Charging)return false;
            if(wired.Fresh)merged=new BatteryView {Name=native.Name,Percent=wired.Percent,Fresh=true,Charging=wired.Charging,WiredCharging=wired.Fresh&&!wired.SystemProvided&&wired.Charging&&wired.Percent.HasValue,ConfirmedAt=wired.ConfirmedAt,Approximate=wired.Approximate,Unconfirmed=wired.Unconfirmed,SystemProvided=wired.SystemProvided,QueriedAt=wired.QueriedAt};
            return true;
        }
        internal readonly List<WirelessCard> Cards=new List<WirelessCard>();
        internal readonly List<WirelessCard> All=new List<WirelessCard>();
        internal int Start,End;
        internal float Footer;
        internal bool ReaderNotice;
        internal const int ReaderNoticeHeight=24;
        internal bool HasVolume=true;
        internal bool VolumeCollapsed;
        internal bool AllHidden;
        internal GridLayout Grid;
        internal float VolumeTop;
        internal RectangleF VolumeRect {get{return new RectangleF(0,VolumeTop,VisualDesign.PanelWidth,VisualDesign.SystemVolumeHeightFor(VolumeCollapsed));}}
        internal bool Paged {get{return Start>0||End<All.Count;}}
        internal Size Size {get{return new Size(VisualDesign.PanelWidth,(int)Footer+VisualDesign.FooterHeight+(ReaderNotice?ReaderNoticeHeight:0));}}
        internal static WirelessLayout Build(TrayContext owner,int offset,int maximumHeight,bool includeHidden=false,int controlOffset=0) {
            var layout=new WirelessLayout();var pref=DeviceSettings.Current;var now=owner.ClockNow;
            layout.VolumeCollapsed=pref.VolumeCollapsed;string folded=null;
            layout.ReaderNotice=owner.ReaderFailureVisible;
            if(layout.ReaderNotice)maximumHeight-=ReaderNoticeHeight;
            if(owner.NativeMousePresent){
                var mouse=UiState.Mouse(owner.Current,owner.LastGood,now,owner.NativeMouseLastInputUtc);
                var twin=WiredTwin(owner.WirelessDevices);BatteryView merged;
                if(twin!=null&&FoldTwin(mouse,owner.ViewWirelessDevice(twin,now),out merged))folded=twin.Id;else merged=mouse;
                layout.All.Add(new WirelessCard {Id="native:mouse",Name=pref.MouseAlias,Kind="mouse",Battery=merged,NativeMouse=true,Dpi=owner.Dpi});
            }
            foreach(var device in owner.WirelessDevices) {
                if(folded!=null&&device!=null&&device.Id==folded)continue;
                string alias;string name=pref.DeviceAliases!=null&&pref.DeviceAliases.TryGetValue(device.Id,out alias)?alias:device.Name;
                var view=owner.ViewWirelessDevice(device,now);
                string eta=owner.EstimatedRemainingText(device.Id,view,true);
                string sub=!String.IsNullOrEmpty(eta)?Subtitle(device,view)+" · "+eta:null;
                layout.All.Add(new WirelessCard {Id=device.Id,Name=name,Kind=device.Kind,Device=device,Battery=view,Subtitle=sub});
            }
            if(VisualDesign.ShouldShowHeadset(owner.Headset))layout.All.Add(new WirelessCard {Id="native:headset",Name=pref.HeadsetAlias,Kind="headset",Battery=UiState.Headset(owner.Headset,now),NativeHeadset=true});
            else {
                var audio=UiState.AudioCard(owner.Audio,pref,owner.Headset,owner.WirelessDevices);
                if(audio!=null)layout.All.Add(new WirelessCard {Id="native:audio",Name=audio.Title??"耳机",Kind=audio.Kind??"headset",Subtitle=audio.Subtitle,AudioOnly=true});
            }
            var hidden=new HashSet<string>(pref.HiddenDeviceIds,StringComparer.Ordinal);
            if(includeHidden)foreach(string id in pref.HiddenDeviceIds)if(!layout.All.Exists(delegate(WirelessCard card){return card.Id==id;})) {
                bool isAudio=id=="native:audio";
                string alias;string name=id=="native:mouse"?pref.MouseAlias:id=="native:headset"?pref.HeadsetAlias:isAudio?"耳机":pref.DeviceAliases.TryGetValue(id,out alias)?alias:"已隐藏设备";
                layout.All.Add(new WirelessCard {Id=id,Name=name,Kind=isAudio?"headset":"device",AudioOnly=isAudio,Battery=isAudio?null:new BatteryView {Name=name},Subtitle=isAudio?"音频设备未连接":"设备未连接"});
            }
            var discovered=new List<WirelessCard>(layout.All);layout.All.Clear();var added=new HashSet<string>(StringComparer.Ordinal);
            Action<WirelessCard> add=delegate(WirelessCard card){if(card==null||!added.Add(card.Id))return;card.Hidden=hidden.Contains(card.Id);if(includeHidden||!card.Hidden)layout.All.Add(card);};
            foreach(string id in pref.DeviceOrder)add(discovered.Find(delegate(WirelessCard card){return card.Id==id;}));
            foreach(var card in discovered)add(card);
            layout.AllHidden=layout.All.Count==0&&discovered.Count>0;
            if(layout.All.Count==0)layout.All.Add(new WirelessCard {Id="empty",Name="无线设备",Kind="device",Battery=new BatteryView {Name="无线设备"},Subtitle=owner.GenericScanning?"正在识别设备…":layout.AllHidden?EmptyReason(owner,true):"点这里查看原因"});
            if(VisualDesign.GridLayout){GridLayout.Arrange(layout,offset,maximumHeight,controlOffset);return layout;}
            layout.Start=Math.Max(0,Math.Min(offset,layout.All.Count-1));
            float y=0;int end=layout.Start;
            foreach(var card in layout.All.GetRange(layout.Start,layout.All.Count-layout.Start)) {
                if(layout.Cards.Count>0&&y+card.Height+VisualDesign.DeviceGap+layout.VolumeRect.Height+VisualDesign.MainFooterGap+VisualDesign.FooterHeight>maximumHeight)break;
                card.Top=y;layout.Cards.Add(card);y+=card.Height+VisualDesign.DeviceGap;end++;
            }
            layout.End=end;layout.VolumeTop=Math.Max(0,y);layout.Footer=layout.VolumeRect.Bottom+VisualDesign.MainFooterGap;return layout;
        }
        internal static string EmptyReason(TrayContext owner,bool allHidden) {
            return allHidden?"设备已隐藏，可在设备管理中恢复":owner.GenericScanning?"正在识别设备…":!String.IsNullOrEmpty(owner.GenericError)?"设备读取组件暂不可用":owner.GenericFailureCount>0||!String.IsNullOrEmpty(owner.GenericHealthSummary)?"部分读取器暂不可用":!String.IsNullOrEmpty(owner.GenericIdleSummary)?"设备暂未取得读数":!owner.GenericReady?"设备读取组件尚未就绪":"尚未连接兼容设备";
        }
        internal static BatteryView View(WirelessDevice device) {
            return View(device,DateTime.UtcNow,false,DateTime.MinValue);
        }
        internal static BatteryView View(WirelessDevice device,DateTime now,bool sessionConfirmed,DateTime lastActiveInputUtc) {
            double window=UiState.FreshWindowSeconds();
            bool system=device.SourceQuality=="system_property";
            bool directFresh=device.Fresh&&device.Online&&device.ConnectionState!="unconfirmed"&&device.ConnectionState!="disconnected"&&!system&&device.MeasurementState!="cached"&&UiState.Recent(device.ConfirmedTime,now,window);
            bool connectedSystemFresh=system&&device.Percent.HasValue&&device.Online&&device.ConnectionState!="disconnected"&&device.ConnectionState!="unconfirmed"&&device.MeasurementState!="cached"&&(device.QueryTime==DateTime.MinValue||UiState.Recent(device.QueryTime,now,window));
            bool passiveWindowFresh=!system&&sessionConfirmed&&device.Percent.HasValue&&device.ConnectionState!="disconnected"&&UiState.Recent(device.ConfirmedTime,now,window);
            bool activeInputFresh=!system&&sessionConfirmed&&device.Percent.HasValue&&device.ConnectionState!="disconnected"&&(device.Kind=="mouse"||device.Kind=="keyboard")&&UiState.Recent(device.ConfirmedTime,now,UiState.ActiveInputHoldCapSeconds)&&UiState.Recent(lastActiveInputUtc,now,window);
            bool fresh=directFresh||connectedSystemFresh||passiveWindowFresh||activeInputFresh;
            DateTime chargeTime;bool chargeKnown=DateTime.TryParse(device.ChargingCheckedAtUtc,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind,out chargeTime);
            bool charging=fresh&&!system&&device.Charging==true&&chargeKnown&&UiState.Recent(chargeTime.ToUniversalTime(),now,window);
            bool wiredCharging=charging&&(!String.IsNullOrEmpty(device.ChargingTwinId)||device.ChargingSource=="wired_twin"||device.ChargingSource=="wired");
            bool externalSpike=fresh&&!wiredCharging&&device.ExternalChargeSpike;
            return new BatteryView {Name=device.Name,Percent=device.Percent,Fresh=fresh,Charging=charging,WiredCharging=wiredCharging,ConfirmedAt=device.ConfirmedTime,Approximate=device.Approximate||externalSpike,Unconfirmed=device.Unconfirmed,ExternalChargeSpike=externalSpike,SystemProvided=system,QueriedAt=device.QueryTime};
        }
        internal static string Subtitle(WirelessDevice device,BatteryView value) {
            if(!value.Fresh&&device.ConnectionState=="unconfirmed")return "连接待确认";
            if(device.ConnectionState=="disconnected")return value.Percent.HasValue&&!String.IsNullOrEmpty(value.TimeText)?"已断开 · 上次 "+value.TimeText:"设备已断开";
            if(value.ExternalChargeSpike&&value.Fresh)return "外接充电中 · 电压虚高（拔线后更新真实电量）";
            if(value.SystemProvided&&value.Percent.HasValue)return "系统提供"+(String.IsNullOrEmpty(value.QueryText)?"":" · 最近查询 "+value.QueryText);
            if(value.Percent.HasValue&&!value.Fresh)return String.IsNullOrEmpty(value.TimeText)?"历史读数 · 时间未知":"上次确认 "+value.TimeText;
            return value.Fresh?device.Transport+" · 已连接":device.Online?"电量暂不可读":"连接待确认";
        }
        internal static string RefreshText(WirelessDevice device){return device!=null&&device.RefreshScope=="provider"?"同步同组设备":"同步此设备";}
        internal static int DpiStageCount(WirelessDevice device){return DeviceSettings.Current.DpiControlEnabled&&device!=null&&device.Kind=="mouse"&&device.Dpi!=null&&device.Dpi.Supported&&device.Dpi.Stages!=null?Math.Min(8,device.Dpi.Stages.Length):0;}
        internal static string DpiLabel(WirelessDevice device){return device!=null&&device.Dpi!=null&&device.Dpi.StageSource=="quick"?"快捷DPI":"DPI";}
        internal static bool DpiFresh(WirelessDevice device) {
            return device!=null&&device.Dpi!=null&&device.Dpi.Supported&&device.Dpi.Current.HasValue&&WirelessDpi.ValidValue(device.Dpi.Current.Value)&&String.IsNullOrEmpty(device.Dpi.Error)&&(!device.Dpi.CanSet||WirelessDpi.ValidToken(device.Dpi.TargetToken))&&device.Online&&device.ConnectionState=="connected"&&UiState.Recent(device.Dpi.CheckedTime,DateTime.UtcNow,90);
        }
        internal static string DpiSubtitle(WirelessDevice device,int? pending,string failure) {
            string label=DpiLabel(device);if(pending.HasValue)return label+" · 等待 "+pending.Value;
            if(!String.IsNullOrEmpty(failure))return label+" · 状态待确认";
            if(device.Dpi.Current.HasValue)return label+" · "+(DpiFresh(device)?"":"上次 ")+device.Dpi.Current.Value;
            return label+" · 未读取";
        }
        internal static RectangleF DpiRect(WirelessCard card,int stage) {if(VisualDesign.GridLayout&&!card.DpiTrack.IsEmpty)return VisualDesign.SelectionSegmentRect(card.DpiTrack,stage,GridLayout.DpiCount(card));var rect=VisualDesign.StageRect(stage,DpiStageCount(card.Device));rect.Y+=card.Top;return rect;}
        internal static int DpiActionId(int cardIndex,int stage){return 3000+cardIndex*8+stage;}
    }
}
