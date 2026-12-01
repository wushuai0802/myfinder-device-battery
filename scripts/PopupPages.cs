using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using AtkBattery;

namespace AtkBatteryTray {
    internal enum PopupPage { Main, More, Audio, VolumeMixer, Preferences, Mouse, Headset, Diagnostics, Bindings, PickBinding, ChoosePreference, Devices, Device, ManageDevice, DeviceMissing, TrayIcons, TrayGroup, TrayGroupStyle, TrayRules, TrayMembers, ConfirmTrayDelete, StoppedDevices, ConfirmStopReading }
    internal sealed class PopupControl {
        public int Id;
        public int DpiValue;
        public int PageOffset=-1;
        public RectangleF Rect;
        public RectangleF? Viewport;
        public RectangleF VisibleRect {get{if(!Viewport.HasValue)return Rect;var visible=RectangleF.Intersect(Rect,Viewport.Value);return visible.Width>0&&visible.Height>0?visible:RectangleF.Empty;}}
        public string Text,Value,Detail,Icon,EndpointId,DeviceKey,ActionKey,TargetToken,PaletteKey,LayoutKey,AccessibleName;
        public string GroupKey,SessionKey,SessionExePath;
        public bool Enabled=true,Selected,Toggle,Checked,Information,Slider,Busy,WrapText,Section,SessionMuted;
        public int SessionVolumePercent=-1,SessionCount=1;
        public string StableKey {get {
            string action=ActionKey;
            if(action=="tray:rule"||action=="tray:group-style"||action=="family:enable")action+=":"+TargetToken;
            if(DpiValue>0)action="wireless-dpi:"+DpiValue+":"+(TargetToken??"");
            if(String.IsNullOrEmpty(action))action=Id>=2000&&Id<3000?"refresh":Id>=1000&&Id<2000?"details":Id>=300&&Id<400?"binding:"+(EndpointId??"auto"):"action:"+Id;
            return (GroupKey==null?"":GroupKey+"|")+(DeviceKey??"global")+"|"+action;
        }}
    }
    internal sealed class PopupNavigation {
        internal PopupPage Page=PopupPage.Main;
        internal string BindingRole="speaker",Notice="";
        internal int Offset,VolumePreview=-1,VisibleChoices=7;
        internal string SessionVolumePreviewKey;
        internal int SessionVolumePreviewValue=-1;
        internal int MaximumHeight;
        internal int PreferenceAction=210;
        internal int DeviceScroll;
        internal string SelectedDeviceKey,SelectedDeviceName,ReturnedFocusKey;
        internal string AudioDeviceKey,AudioDeviceName;
        internal string TrayGroupKey=TrayConfiguration.FirstId;
        internal bool TrayHint;
        readonly Stack<ReturnPoint> history=new Stack<ReturnPoint>();
        sealed class ReturnPoint {internal PopupPage Page;internal int Focus,Offset;internal string FocusKey,AudioDeviceKey,AudioDeviceName;}
        internal void Reset(){history.Clear();Page=PopupPage.Main;Offset=0;VolumePreview=-1;SessionVolumePreviewKey=null;SessionVolumePreviewValue=-1;Notice="";DeviceScroll=0;ReturnedFocusKey=null;AudioDeviceKey=null;AudioDeviceName=null;TrayGroupKey=TrayConfiguration.FirstId;TrayHint=false;}
        internal void Go(PopupPage page,int focus,string stableFocus=null) {
            if(page==Page)return;
            history.Push(new ReturnPoint {Page=Page,Focus=focus,Offset=Offset,FocusKey=stableFocus,AudioDeviceKey=AudioDeviceKey,AudioDeviceName=AudioDeviceName});Page=page;Offset=0;SessionVolumePreviewKey=null;SessionVolumePreviewValue=-1;Notice="";
        }
        internal int Back() {
            Notice="";VolumePreview=-1;SessionVolumePreviewKey=null;SessionVolumePreviewValue=-1;
            if(history.Count==0){Page=PopupPage.Main;ReturnedFocusKey=null;return 1;}
            var value=history.Pop();Page=value.Page;Offset=value.Offset;ReturnedFocusKey=value.FocusKey;AudioDeviceKey=value.AudioDeviceKey;AudioDeviceName=value.AudioDeviceName;return value.Focus;
        }
    }
    internal static class PopupPages {
        internal const int VolumeMixerEntryId=242,VolumeMixerRefreshId=243,SessionSliderIdBase=400,SessionMuteIdBase=500;
        internal const int AutoDetectToggleId=265,StoppedDevicesEntryId=266,StopReadingEntryId=267,ConfirmStopReadingId=268,AutoStartToggleId=269,DpiControlToggleId=270,ControlCenterEntryId=208,DesktopPlacementEntryId=209;
        internal static Color Foreground(bool dark){return ThemePalette.Current(dark).Foreground;}
        internal static Color Muted(bool dark){return ThemePalette.Current(dark).Muted;}
        internal static Color Track(bool dark){return ThemePalette.Current(dark).Track;}
        internal static Color Blue(bool dark){return ThemePalette.Current(dark).Accent;}
        internal static Color SelectedForeground(bool dark){return ThemePalette.Current(dark).SelectedForeground;}
        internal static bool Reduced {get{return DeviceSettings.Current.ReducedMotion||!System.Windows.Forms.SystemInformation.IsMenuAnimationEnabled;}}
        static int PageHeaderHeight {get{return VisualDesign.LargeFont?48:44;}}
        static int PageFooterHeight {get{return VisualDesign.LargeFont?32:28;}}
        static int OrdinaryRowHeight {get{return VisualDesign.LargeFont?38:34;}}
        static PopupControl Row(int id,string text,string value=null,string icon=null){return new PopupControl {Id=id,Text=text,Value=value,Icon=icon};}
        static PopupControl Info(string text,string value){var row=Row(-1,text,value);row.Information=true;row.ActionKey="info:"+text;return row;}
        const int SectionTopGap=6;
        static PopupControl Section(string text){var row=Info(text,null);row.Section=true;return row;}
        static string WrappedText(PopupControl row){return String.IsNullOrEmpty(row.Value)?row.Text:row.Text+"\n"+row.Value;}
        static PopupControl Toggle(int id,string text,bool value){var row=Row(id,text);row.Toggle=true;row.Checked=value;return row;}
        static string OutputName(AudioReading audio){return UiState.CurrentOutputName(audio);}
        static string PlacementSummary(AudioBindings pref,bool shortPrompt) {
            bool widget=pref!=null&&pref.DesktopWidget!=null&&pref.DesktopWidget.Enabled;
            bool taskbar=pref!=null&&pref.TaskbarOverlay!=null&&pref.TaskbarOverlay.Enabled;
            bool plugin=SkinPluginLauncher.IsRunning();
            int active=(widget?1:0)+(taskbar?1:0)+(plugin?1:0);
            if(active>=2)return taskbar?"桌面与任务栏":"多处常驻";
            if(widget)return "桌面小组件";
            if(taskbar)return "任务栏电量";
            if(plugin)return "桌面插件";
            return shortPrompt?"固定到桌面":"未开启";
        }
        static List<WirelessCard> TrayDevices(TrayContext owner){return WirelessLayout.Build(owner,0,100000,true).All.FindAll(delegate(WirelessCard card){return card.Id!="empty"&&!card.AudioOnly&&(card.Device!=null||card.NativeMouse||card.NativeHeadset);});}
        static string FixedTrayName(TrayContext owner,string id){var device=TrayDevices(owner).Find(delegate(WirelessCard card){return card.Id==id;});return "固定："+(device==null?"已断开的设备":device.Name);}
        static string TrayRule(TrayContext owner,string source,string deviceId){return !String.IsNullOrEmpty(deviceId)?FixedTrayName(owner,deviceId):source=="active"?"当前使用的设备":source=="auto"?"自动":source=="mouse"?"鼠标优先":source=="headset"?"耳机优先":source=="keyboard"?"键盘优先":"最低电量";}
        static PopupControl GroupRow(string action,string text,string groupId,string value=null){var row=Row(610+Array.IndexOf(new[]{"add","rename","rules","members","delete","confirm-delete","rule","member","group-pin","group","style","group-style"},action),text,value);row.ActionKey="tray:"+action;row.GroupKey=groupId;return row;}
        static List<WirelessCard> MemberDevices(TrayContext owner,AudioBindings pref){
            var cards=WirelessLayout.Build(owner,0,100000,true).All.FindAll(delegate(WirelessCard card){return card.Id!="empty"&&!card.AudioOnly&&card.Id!="native:audio";});
            foreach(var group in pref.TrayGroups)foreach(string id in group.Members)if(!cards.Exists(delegate(WirelessCard card){return card.Id==id;})){
                string alias;string name=id=="native:mouse"?pref.MouseAlias:id=="native:headset"?pref.HeadsetAlias:pref.DeviceAliases.TryGetValue(id,out alias)?alias:"已断开的设备";
                cards.Add(new WirelessCard {Id=id,Name=name,Kind="device"});
            }
            return cards;
        }
        internal static List<PopupControl> Build(TrayContext owner,PopupNavigation nav,bool headset,WirelessLayout wireless=null) {
            var rows=new List<PopupControl>();int preferenceSplit=0;var pref=DeviceSettings.Current;var audio=nav.AudioDeviceKey!=null&&!owner.AudioControlsAvailable?null:owner.Audio;
            var audioPref=DeviceSettings.ForAudioDevice(nav.AudioDeviceKey);
            if(nav.Page==PopupPage.Main&&(owner.UseWirelessLayout||VisualDesign.GridLayout))return WithIdentity(BuildWireless(owner,wireless??WirelessLayout.Build(owner,nav.DeviceScroll,520),nav),nav,owner);
            if(nav.Page==PopupPage.Main) {
                var audioCard=VisualDesign.AudioCardFor(owner.Headset,audio);bool secondCard=headset||audioCard!=null;
                rows.Add(new PopupControl {Id=2,Rect=VisualDesign.MouseNameRect,Text=pref.MouseAlias});
                if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=4,Rect=VisualDesign.MouseMeterRect,Text=UiState.Mouse(owner.Current,owner.LastGood,DateTime.UtcNow).Tooltip+"，点击刷新"});
                if(pref.DpiControlEnabled&&owner.Dpi!=null&&owner.Dpi.Stages!=null)for(int i=0;i<owner.Dpi.Stages.Count;i++) {
                    var hit=VisualDesign.StageRect(i,owner.Dpi.Stages.Count);
                    rows.Add(new PopupControl {Id=10+i,Rect=hit,Text=owner.Dpi.Stages[i].XDpi+" DPI"});
                }
                if(secondCard) {
                    if(audioCard!=null)rows.Add(new PopupControl {Id=200,Rect=VisualDesign.AudioHeaderHitRect(VisualDesign.MouseCardHeight(owner.Dpi)+VisualDesign.DeviceGap),Text="音源与麦克风",Value=audioCard.Subtitle,DeviceKey="native:audio"});
                    else {
                        rows.Add(new PopupControl {Id=3,Rect=VisualDesign.HeadsetNameRectFor(owner.Dpi),Text=pref.HeadsetAlias});
                        if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=5,Rect=VisualDesign.HeadsetMeterRectFor(owner.Dpi),Text=UiState.Headset(owner.Headset,DateTime.UtcNow).Tooltip+"，点击刷新"});
                    }
                    rows.Add(new PopupControl {Id=100,Rect=VisualDesign.SpeakerOutputRectFor(owner.Dpi),Text="输出到："+(audio==null?"未连接":audio.SpeakerName),Enabled=audio!=null&&audio.SpeakerAvailable});
                    rows.Add(new PopupControl {Id=101,Rect=VisualDesign.HeadsetOutputRectFor(owner.Dpi),Text="输出到："+(audio==null?"未连接":audio.HeadsetName),Enabled=audio!=null&&audio.HeadsetAvailable});
                    rows.Add(new PopupControl {Id=102,Rect=VisualDesign.MicrophoneMuteRectFor(owner.Dpi),Text="Windows麦克风："+(audio==null?"未连接":audio.MicrophoneName),Enabled=audio!=null&&audio.MicrophoneAvailable&&audio.MicrophoneMuted.HasValue});
                    QualifyAudioCard(rows,audioCard);
                }
                // Keep the first keyboard target compatible with the previous release.
                var feedback=owner.GetFeedback();
                rows.Insert(0,new PopupControl {Id=0,Rect=VisualDesign.RefreshRectFor(secondCard,owner.Dpi),Text=feedback.DpiFailure??feedback.AudioFailure??"立即同步全部设备"});
                rows.Insert(1,new PopupControl {Id=1,Rect=VisualDesign.MoreRectFor(secondCard,owner.Dpi),Text="更多选项"});
                AddMainVolume(rows,owner,nav,VisualDesign.SystemVolumeRectFor(secondCard,owner.Dpi),pref.VolumeCollapsed);
                return WithIdentity(rows,nav,owner);
            }
            if(nav.Page==PopupPage.More) {
                if(owner.UpdateAvailable)rows.Add(Row(260,owner.UpdateStatus,null,"update"));
                rows.Add(Row(ControlCenterEntryId,"控制中心",PlacementSummary(pref,true),"window"));
                rows.Add(Row(200,"音源与麦克风",null,"speaker"));rows.Add(Row(201,"显示与提醒",null,"settings"));
                rows.Add(Row(206,"设备管理",null,"keyboard"));rows.Add(Row(207,"设备没显示？",null,"info"));
                rows.Add(Row(202,"状态与诊断",null,"info"));rows.Add(Row(204,"退出",null,"power"));
            }else if(nav.Page==PopupPage.Audio) {
                if(nav.AudioDeviceKey!=null)rows.Add(Info("控制对象",nav.AudioDeviceName??"此耳机"));
                rows.Add(Info("当前系统输出",OutputName(audio)));
                var a=Row(100,"扬声器",null,"speaker");a.Detail=audio==null?"未检测到":audio.SpeakerAvailable?audio.SpeakerName:"请到音频设置中绑定扬声器端点";a.Enabled=audio!=null&&audio.SpeakerAvailable;a.Selected=audio!=null&&audio.ActiveOutput=="speaker";rows.Add(a);
                a=Row(101,"耳机",null,"headset");a.Detail=audio==null?"未检测到":audio.HeadsetName;a.Enabled=audio!=null&&audio.HeadsetAvailable;a.Selected=audio!=null&&audio.ActiveOutput=="headset";rows.Add(a);
                a=Row(240,"系统输出音量");a.Slider=true;a.Enabled=audio!=null&&audio.OutputVolumePercent.HasValue&&!String.IsNullOrEmpty(audio.VolumeEndpointId);a.Value=a.Enabled?(nav.VolumePreview>=0?nav.VolumePreview:owner.DesiredVolume??audio.OutputVolumePercent.Value)+"%":"不可用";rows.Add(a);
                a=Toggle(102,"Windows麦克风静音",audio!=null&&audio.MicrophoneMuted==true);a.Enabled=audio!=null&&audio.MicrophoneAvailable&&audio.MicrophoneMuted.HasValue;rows.Add(a);
                rows.Add(Row(203,"更换按钮绑定",null,"settings"));
                bool audioCardHidden=pref.HiddenDeviceIds.Contains("native:audio");
                if(nav.AudioDeviceKey==null&&(audioCardHidden||(!VisualDesign.ShouldShowHeadset(owner.Headset)&&UiState.AudioCard(owner.Audio,pref,owner.Headset,owner.WirelessDevices)!=null))){
                    var showAudioCard=Toggle(252,"在主界面显示耳机卡片",!audioCardHidden);
                    showAudioCard.DeviceKey="native:audio";
                    rows.Add(showAudioCard);
                }
            }else if(nav.Page==PopupPage.VolumeMixer) {
                var master=Row(240,"系统输出音量");
                master.Slider=true;
                master.Detail=OutputName(audio);
                master.Enabled=owner.AudioControlsAvailable&&audio!=null&&audio.OutputVolumePercent.HasValue&&!String.IsNullOrEmpty(audio.VolumeEndpointId);
                master.Value=master.Enabled?(nav.VolumePreview>=0?nav.VolumePreview:owner.DesiredVolume??audio.OutputVolumePercent.Value)+"%":"不可用";
                rows.Add(master);

                var sessions=audio!=null&&audio.AppSessions!=null?audio.AppSessions:new AudioAppSession[0];
                int activeCount=sessions.Length;
                rows.Add(Section(activeCount>0?"正在发声的应用 ("+activeCount+")":"正在发声的应用"));
                if(audio==null||!audio.AppSessionsLoaded) {
                    rows.Add(Info("正在读取正在发声的应用…",null));
                }else if(activeCount==0) {
                    var emptyInfo=Info("当前暂无正在发声的应用",null);
                    emptyInfo.Detail="播放音频后点右上角刷新即可调节";
                    emptyInfo.ActionKey="mixer:empty";
                    rows.Add(emptyInfo);
                }else {
                    int limit=Math.Min(activeCount,32);
                    for(int i=0;i<limit;i++) {
                        var s=sessions[i];
                        if(s==null||String.IsNullOrEmpty(s.Key))continue;
                        bool hasPreview=nav.SessionVolumePreviewValue>=0&&String.Equals(nav.SessionVolumePreviewKey,s.Key,StringComparison.OrdinalIgnoreCase);
                        int? desiredVol=owner.DesiredSessionVolume(s.Key);
                        int displayVol=hasPreview?nav.SessionVolumePreviewValue:(desiredVol??s.VolumePercent);
                        bool autoUnmuted=(hasPreview&&nav.SessionVolumePreviewValue>0)||(desiredVol.HasValue&&desiredVol.Value>0);
                        bool displayMuted=owner.DesiredSessionMute(s.Key)??(autoUnmuted?false:s.Muted);
                        var appRow=new PopupControl {
                            Id=SessionSliderIdBase+i,
                            Text=String.IsNullOrWhiteSpace(s.DisplayName)?"未知应用":s.DisplayName,
                            Value=displayMuted?"已静音":displayVol+"%",
                            Detail=s.SessionCount>1?"已合并 "+s.SessionCount+" 个音频会话":null,
                            Slider=true,
                            Enabled=owner.AudioControlsAvailable&&!String.IsNullOrEmpty(s.EndpointId),
                            EndpointId=s.EndpointId,
                            SessionKey=s.Key,
                            SessionExePath=s.ExecutablePath,
                            SessionMuted=displayMuted,
                            SessionVolumePercent=displayVol,
                            SessionCount=Math.Max(1,s.SessionCount),
                            ActionKey="session:volume:"+s.Key
                        };
                        rows.Add(appRow);
                    }
                }
            }else if(nav.Page==PopupPage.Preferences) {
                rows.Add(Section("显示"));
                rows.Add(Row(210,"外观",pref.Theme=="auto"?"跟随系统":pref.Theme=="dark"?"深色":"浅色"));
                rows.Add(Row(223,"配色",ThemePalette.Name(pref.ThemeStyle)));
                rows.Add(Row(229,"布局",PanelLayouts.Name(pref.PanelLayout)));
                rows.Add(Row(228,"字号",pref.FontSize=="large"?"较大":"标准"));
                rows.Add(Row(211,"托盘图标",(pref.TrayGroups.Count+1)+" 个"));
                rows.Add(Row(DesktopPlacementEntryId,"桌面常驻显示",PlacementSummary(pref,false)));
                rows.Add(Toggle(215,"减弱动效",pref.ReducedMotion));
                rows.Add(Section("提醒"));rows.Add(Toggle(212,"低电量提醒",pref.LowBatteryNotifications));rows.Add(Row(213,"提醒阈值",pref.WarningThreshold+"%"));
                preferenceSplit=rows.Count;
                rows.Add(Section("启动"));
                string startupState=StartupState();
                var autoStart=Toggle(AutoStartToggleId,"开机自启",startupState=="已启用");
                if(startupState=="Windows 已禁用")autoStart.Detail="Windows 任务管理器已禁用，请到启动应用开启";
                else if(startupState=="目标失效")autoStart.Detail="快捷方式路径已变更，重新开启可修复";
                rows.Add(autoStart);
                rows.Add(Section("数据"));
                rows.Add(Row(216,"后台同步间隔",pref.BackgroundSeconds==60?"1分钟":pref.BackgroundSeconds==120?"2分钟":"5分钟"));
                rows.Add(Toggle(214,"跨重启保留读数",pref.RememberReadings));
                var clear=Row(217,"清除历史读数",null,"refresh");clear.Detail="关闭保留不删除历史，清除需单独操作";rows.Add(clear);
                rows.Add(Section("设备识别"));
                var autoDetect=Toggle(AutoDetectToggleId,"自动识别更多设备",pref.AutoDetectMoreDevices);
                autoDetect.Detail="自动尝试识别同品牌兼容设备。更改后将重启读取组件。";
                autoDetect.Enabled=!owner.IsProbeToggleBusy;
                autoDetect.Busy=owner.IsProbeToggleBusy;
                rows.Add(autoDetect);
                var dpiToggle=Toggle(DpiControlToggleId,"鼠标 DPI 切换",pref.DpiControlEnabled);
                dpiToggle.Detail="关闭后隐藏 DPI 档位条，且不再向鼠标发送任何 DPI 修改指令";
                rows.Add(dpiToggle);
                int stoppedCount=owner.StoppedFamilyDeviceCount;
                if(stoppedCount>0)rows.Add(Row(StoppedDevicesEntryId,"已停止读取的设备",stoppedCount+" 台"));
                rows.Add(Section("更新"));rows.Add(Toggle(219,"自动检查更新",pref.AutoCheckUpdates));
                rows.Add(Toggle(225,"托盘图标显示更新角标",pref.ShowUpdateBadge));
                rows.Add(Toggle(227,"提醒测试版更新",pref.IncludeBetaUpdates));
                rows.Add(Toggle(226,"自动检查反馈回复",pref.CheckFeedbackReplies));
            }else if(nav.Page==PopupPage.TrayIcons){
                var firstGroup=GroupRow("group",TrayConfiguration.FirstName,TrayConfiguration.FirstId,TrayRule(owner,pref.TraySource,pref.TrayDeviceId));firstGroup.Id=600;rows.Add(firstGroup);
                foreach(var group in pref.TrayGroups){var row=GroupRow("group",group.Name,group.Id,TrayRule(owner,group.Source,group.DeviceId));row.Id=600+rows.Count;rows.Add(row);}
                var add=GroupRow("add","添加托盘图标",null);add.Enabled=pref.TrayGroups.Count<3;rows.Add(add);
                rows.Add(Row(224,"图标样式",TrayConfiguration.TrayIconStyleLabel(pref.TrayIconStyle)));
                if(nav.TrayHint){var hint=Info(TrayConfiguration.HiddenIconHint,null);hint.WrapText=true;rows.Add(hint);}
            }else if(nav.Page==PopupPage.TrayGroup){
                var group=TrayConfiguration.Find(pref,nav.TrayGroupKey);
                if(group==null)rows.Add(Info("包含其余所有设备",null));else rows.Add(GroupRow("rename","名称",group.Id,group.Name));
                rows.Add(GroupRow("rules","显示规则",nav.TrayGroupKey,TrayRule(owner,group==null?pref.TraySource:group.Source,group==null?pref.TrayDeviceId:group.DeviceId)));
                if(group==null)rows.Add(Row(224,"图标样式",TrayConfiguration.TrayIconStyleLabel(pref.TrayIconStyle)));
                else {rows.Add(GroupRow("style","图标样式",group.Id,TrayConfiguration.GroupTrayIconStyleLabel(group.IconStyle,pref.TrayIconStyle)));rows.Add(GroupRow("members","包含的设备",group.Id,group.Members.Count+" 台"));rows.Add(GroupRow("delete","删除此图标",group.Id));}
            }else if(nav.Page==PopupPage.TrayGroupStyle){
                var group=TrayConfiguration.Find(pref,nav.TrayGroupKey);
                if(group!=null){
                    string current=TrayConfiguration.NormalizeGroupTrayIconStyle(group.IconStyle);
                    var inherit=GroupRow("group-style","跟随全局（"+TrayConfiguration.TrayIconStyleLabel(pref.TrayIconStyle)+"）",group.Id);inherit.Id=640;inherit.TargetToken="";inherit.Selected=current==null;rows.Add(inherit);
                    for(int i=0;i<TrayConfiguration.TrayIconStyleKeys.Length;i++){
                        string key=TrayConfiguration.TrayIconStyleKeys[i];
                        var option=GroupRow("group-style",TrayConfiguration.TrayIconStyleNames[i],group.Id);option.Id=641+i;option.TargetToken=key;option.Selected=current==key;rows.Add(option);
                    }
                }
            }else if(nav.Page==PopupPage.TrayRules){
                var group=TrayConfiguration.Find(pref,nav.TrayGroupKey);
                if(group!=null){
                    foreach(string source in new[]{"active","lowest"}){var rule=GroupRow("rule",source=="active"?"当前使用的设备":"最低电量",group.Id);rule.Id=620+rows.Count;rule.TargetToken=source;rule.Selected=String.IsNullOrEmpty(group.DeviceId)&&group.Source==source;if(source=="active")rule.Detail="只识别鼠标，其他设备按最低电量";rows.Add(rule);}
                    foreach(var device in MemberDevices(owner,pref))if(group.Members.Contains(device.Id)){var pin=GroupRow("group-pin","固定："+device.Name,group.Id);pin.Id=4000+rows.Count;pin.DeviceKey=device.Id;pin.Selected=group.DeviceId==device.Id;rows.Add(pin);}
                }
            }else if(nav.Page==PopupPage.TrayMembers){
                var group=TrayConfiguration.Find(pref,nav.TrayGroupKey);
                if(group!=null)foreach(var device in MemberDevices(owner,pref)){
                    var member=GroupRow("member",device.Name,group.Id);member.Id=5000+rows.Count;member.DeviceKey=device.Id;member.Selected=group.Members.Contains(device.Id);
                    string current=TrayConfiguration.Owner(pref,device.Id);if(current!=group.Id)member.Detail="当前在："+TrayConfiguration.Name(pref,current);rows.Add(member);
                }
            }else if(nav.Page==PopupPage.ConfirmTrayDelete){
                var note=Info("删除此图标后，包含的设备将回到托盘图标 1",null);note.WrapText=true;rows.Add(note);
                rows.Add(GroupRow("confirm-delete","确认删除",nav.TrayGroupKey));
            }else if(nav.Page==PopupPage.StoppedDevices){
                var stopped=owner.StoppedFamilyDevices;
                if(stopped.Count==0){
                    nav.Offset=0;
                    rows.Add(Info("暂无已停止读取的设备",null));
                }else{
                    int visible=Math.Max(1,nav.VisibleChoices);
                    if(nav.MaximumHeight>0)while(visible>1&&PageHeaderHeight+(Math.Min(visible,stopped.Count)+(stopped.Count>visible?2:0))*(OrdinaryRowHeight+2)-2+PageFooterHeight>nav.MaximumHeight)visible--;
                    nav.Offset=Math.Max(0,Math.Min(nav.Offset,Math.Max(0,stopped.Count-visible)));
                    int count=Math.Min(visible,stopped.Count-nav.Offset);
                    for(int i=0;i<count;i++){
                        var item=stopped[nav.Offset+i];
                        bool busy=owner.IsEnablingFamilyKey(item.MemoryKey);
                        var row=Row(6000+nav.Offset+i,item.DisplayName,busy?"恢复中…":"恢复读取");
                        row.ActionKey="family:enable";
                        row.TargetToken=item.MemoryKey;
                        row.Enabled=!owner.IsFamilyOpBusy;
                        row.Busy=busy;
                        rows.Add(row);
                    }
                    if(nav.Offset>0)rows.Add(PageButton(7,Math.Max(0,nav.Offset-visible)));if(nav.Offset+count<stopped.Count)rows.Add(PageButton(8,nav.Offset+visible));
                }
            }else if(nav.Page==PopupPage.ConfirmStopReading){
                var note=Info("隐藏仅不在主界面显示，后台仍会读取。\n停止读取后将不再查询该设备，可在「显示与提醒 → 设备识别」中恢复。",null);
                note.WrapText=true;rows.Add(note);
                var confirm=Row(ConfirmStopReadingId,owner.IsFamilyOpBusy?"正在停止读取…":"确认停止读取");
                confirm.DeviceKey=nav.SelectedDeviceKey;
                confirm.Enabled=!owner.IsFamilyOpBusy&&!String.IsNullOrEmpty(nav.SelectedDeviceKey);
                confirm.Busy=owner.IsFamilyOpBusy;
                rows.Add(confirm);
            }else if(nav.Page==PopupPage.ChoosePreference) {
                string[] labels;int first,selected;
                if(nav.PreferenceAction==210){labels=new[]{"跟随系统","浅色","深色"};first=400;selected=pref.Theme=="auto"?0:pref.Theme=="light"?1:2;}
                else if(nav.PreferenceAction==223){labels=ThemePalette.Names;first=440;selected=Array.IndexOf(ThemePalette.Keys,ThemePalette.Normalize(pref.ThemeStyle));}
                else if(nav.PreferenceAction==228){labels=new[]{"标准","较大"};first=460;selected=pref.FontSize=="large"?1:0;}
                else if(nav.PreferenceAction==229){labels=PanelLayouts.Names;first=470;selected=Array.IndexOf(PanelLayouts.Keys,PanelLayouts.Normalize(pref.PanelLayout));}
                else if(nav.PreferenceAction==224){string[] styleOrder={"number","device","badge","minimal","device_number"};labels=new[]{"圆形数字","设备图标","圆角白字","纯数字","设备+数字"};first=450;selected=Math.Max(0,Array.IndexOf(styleOrder,TrayConfiguration.NormalizeTrayIconStyle(pref.TrayIconStyle)));}
                else if(nav.PreferenceAction==211){labels=new[]{"当前使用的设备","最低电量","自动选择有数据的设备","鼠标优先","耳机优先","键盘优先"};first=410;selected=pref.TraySource=="active"?0:pref.TraySource=="lowest"?1:pref.TraySource=="auto"?2:pref.TraySource=="mouse"?3:pref.TraySource=="headset"?4:5;}
                else if(nav.PreferenceAction==213){labels=new[]{"10%","15%","20%"};first=420;selected=pref.WarningThreshold==10?0:pref.WarningThreshold==15?1:2;}
                else {labels=new[]{"1分钟","2分钟","5分钟"};first=430;selected=pref.BackgroundSeconds==60?0:pref.BackgroundSeconds==120?1:2;}
                int[] trayRuleIds={415,414,410,411,412,413};
                for(int i=0;i<labels.Length;i++){var choice=Row(nav.PreferenceAction==211?trayRuleIds[i]:first+i,labels[i]);choice.Selected=i==selected&&(nav.PreferenceAction!=211||String.IsNullOrEmpty(pref.TrayDeviceId));if(nav.PreferenceAction==223)choice.PaletteKey=ThemePalette.Keys[i];if(nav.PreferenceAction==229)choice.LayoutKey=PanelLayouts.Keys[i];rows.Add(choice);}
                if(nav.PreferenceAction==211) {
                    rows[0].Detail="仅跟随 USB 鼠标活动";
                    foreach(var device in TrayDevices(owner)) {
                        var choice=Row(500+rows.Count-6,"固定："+device.Name);choice.DeviceKey=device.Id;choice.ActionKey="tray:pin";choice.Selected=pref.TrayDeviceId==device.Id;rows.Add(choice);
                    }
                    if(!String.IsNullOrEmpty(pref.TrayDeviceId)&&!rows.Exists(delegate(PopupControl row){return row.Selected;})) {
                        var missing=Row(500+rows.Count-6,"固定：已断开的设备");missing.DeviceKey=pref.TrayDeviceId;missing.ActionKey="tray:pin";missing.Selected=true;rows.Add(missing);
                    }
                }
            }else if(nav.Page==PopupPage.Mouse) {
                rows.Add(Row(220,"显示名称",pref.MouseAlias));rows.Add(Info("连接方式","2.4 GHz"));rows.Add(Info("适配验证","本项目已实机验证"));
                if(pref.DpiControlEnabled) {
                    string dpi=owner.Dpi==null||owner.Dpi.Stages==null||owner.Dpi.ActiveStage<0||owner.Dpi.ActiveStage>=owner.Dpi.Stages.Count?"未确认":owner.Dpi.Stages[owner.Dpi.ActiveStage].XDpi+" DPI";
                    rows.Add(Info("当前档位",String.IsNullOrEmpty(owner.DpiError)?dpi:"上次 · "+dpi));
                }else {
                    rows.Add(Info("DPI 切换","已关闭（可在设置中开启）"));
                }
                var value=UiState.Mouse(owner.Current,owner.LastGood,DateTime.UtcNow);rows.Add(Info("电量",value.Percent.HasValue?value.Percent+"%":"未读取"));
                rows.Add(Info("最近确认",value.TimeText));rows.Add(Toggle(218,"固定为托盘主设备",pref.TrayDeviceId=="native:mouse"));rows.Add(Row(4,"同步鼠标",null,"refresh"));
                rows.Add(Row(257,"显示与排序",null,"settings"));
            }else if(nav.Page==PopupPage.Headset) {
                var value=UiState.Headset(owner.Headset,DateTime.UtcNow);rows.Add(Row(221,"显示名称",pref.HeadsetAlias));
                rows.Add(Info("适配验证","本项目已实机验证"));
                rows.Add(Info("无线连接",headset?"已连接":"未确认连接"));rows.Add(Info("电量",value.Percent.HasValue?value.Percent+"%":"未读取"));
                rows.Add(Info("最近确认",value.TimeText));rows.Add(Toggle(218,"固定为托盘主设备",pref.TrayDeviceId=="native:headset"));rows.Add(Row(200,"音源与麦克风",null,"speaker"));rows.Add(Row(5,"同步耳机",null,"refresh"));
                rows.Add(Row(257,"显示与排序",null,"settings"));
            }else if(nav.Page==PopupPage.Bindings) {
                if(nav.AudioDeviceKey!=null)rows.Add(Info("控制对象",nav.AudioDeviceName??"此耳机"));
                rows.Add(Row(230,"扬声器按钮",UiState.EndpointName(audio,audioPref.SpeakerEndpointId)));rows.Add(Row(231,"耳机按钮",UiState.EndpointName(audio,audioPref.HeadsetEndpointId)));
                rows.Add(Row(232,"麦克风按钮",UiState.EndpointName(audio,audioPref.MicrophoneEndpointId)));rows.Add(Row(205,"刷新设备列表",null,"refresh"));rows.Add(Row(233,nav.AudioDeviceKey==null?"恢复自动识别":"清除此设备绑定"));
                foreach(var row in rows)if(row.Id>=230&&row.Id<=232&&row.Value=="未检测到")row.Value=nav.AudioDeviceKey==null?"自动识别":"未绑定";
            }else if(nav.Page==PopupPage.PickBinding) {
                string selected=audioPref.EndpointFor(nav.BindingRole);var choices=new List<PopupControl>();
                var first=Row(300,nav.AudioDeviceKey==null?"自动识别":"未绑定");first.Selected=String.IsNullOrEmpty(selected);choices.Add(first);
                if(audio!=null&&audio.Devices!=null)foreach(var device in audio.Devices)if(device.Flow==(nav.BindingRole=="microphone"?1:0)) {
                    var row=Row(300+choices.Count,device.Name);row.EndpointId=device.Id;row.Selected=AudioControl.SameId(device.Id,selected);choices.Add(row);
                }
                if(!String.IsNullOrEmpty(selected)&&!choices.Exists(delegate(PopupControl c){return c.Selected;})) {
                    var missing=Row(300+choices.Count,"已绑定设备未连接");missing.EndpointId=selected;missing.Selected=true;choices.Add(missing);
                }
                int visible=Math.Max(2,nav.VisibleChoices);nav.Offset=Math.Max(0,Math.Min(nav.Offset,Math.Max(0,choices.Count-visible)));
                if(nav.MaximumHeight>0)while(visible>1&&PageHeaderHeight+Math.Min(visible,choices.Count)*(OrdinaryRowHeight+2)+(choices.Count>visible?2*(OrdinaryRowHeight+2):0)-2+PageFooterHeight>nav.MaximumHeight)visible--;
                nav.Offset=Math.Max(0,Math.Min(nav.Offset,Math.Max(0,choices.Count-visible)));
                for(int i=nav.Offset;i<Math.Min(choices.Count,nav.Offset+visible);i++)rows.Add(choices[i]);
                if(nav.Offset>0)rows.Add(Row(7,"上一页"));if(nav.Offset+visible<choices.Count)rows.Add(Row(8,"下一页"));
            }else if(nav.Page==PopupPage.Diagnostics) {
                var wmDiag=!owner.NativeMousePresent&&owner.Current==null&&owner.LastGood==null?owner.PrimaryWirelessMouse():null;
                bool mouseFresh=wmDiag!=null?WirelessLayout.View(wmDiag).Fresh:UiState.Mouse(owner.Current,owner.LastGood,DateTime.UtcNow).Fresh;
                string mouseDiagText=mouseFresh?"已确认":(!owner.NativeMousePresent&&owner.Current==null&&owner.LastGood==null&&wmDiag==null&&owner.GenericReady?"未连接鼠标":"历史 / 未知");
                rows.Add(Info("版本",AppRuntime.Version));rows.Add(Info("鼠标读取",mouseDiagText));
                rows.Insert(1,Info("软件更新",owner.UpdateStatus));
                rows.Insert(2,Row(owner.UpdateAvailable?260:261,owner.UpdateAvailable?owner.UpdateStatus:"检查更新",null,owner.UpdateAvailable?"update":"info"));
                if(!String.IsNullOrEmpty(owner.UpdateFailure))rows.Insert(3,Info("上次更新失败",owner.UpdateFailure));
                var whDiag=!headset?owner.PrimaryWirelessHeadset():null;
                bool anyHeadset=headset||(whDiag!=null&&whDiag.Online&&whDiag.ConnectionState=="connected");
                rows.Add(Info("耳机无线",anyHeadset?"已确认连接":"未确认连接"));rows.Add(Info("后台同步",pref.BackgroundSeconds+"秒"));
                rows.Add(Info("配置状态",DeviceSettings.UsingDefaults?"读取失败，使用默认":"正常"));
                rows.Add(Info("诊断写入",owner.StorageHealthText));
                rows.Add(Info("开机启动",StartupState()));rows.Add(Info("通用设备",owner.GenericReady?owner.WirelessDevices.Length+"个":owner.GenericScanning?"正在识别":"尚未就绪"));
                if(!String.IsNullOrEmpty(owner.GenericHealthSummary))rows.Add(Info("读取器健康",owner.GenericHealthSummary));
                else if(!String.IsNullOrEmpty(owner.GenericError))rows.Add(Info("读取器状态","暂不可用，详情见诊断摘要"));
                else if(!String.IsNullOrEmpty(owner.GenericIdleSummary))rows.Add(Info("读取器健康",owner.GenericIdleSummary));
                if(pref.TaskbarOverlay!=null&&pref.TaskbarOverlay.Enabled){
                    bool tbHealthy=owner.TaskbarOverlayStatusCode=="ready"||owner.TaskbarOverlayStatusCode=="ready_avoided";
                    var tbRow=Info("任务栏浮层",tbHealthy?owner.TaskbarOverlayShortStatus:(owner.TaskbarOverlayShortStatus+" · "+owner.TaskbarOverlayStatusMessage));
                    if(!tbHealthy)tbRow.WrapText=true;
                    rows.Add(tbRow);
                }
                rows.Add(Info("许可证","AGPL-3.0-only"));rows.Add(Info("无担保","按现状提供"));
                var source=Info("源码",null);source.Detail="https://github.com/\nwushuai0802/\nmyfinder-device-battery";rows.Add(source);
                rows.Add(Row(250,"复制诊断摘要",null,"info"));
                var feedbackRow=Row(258,"反馈问题",null,"info");feedbackRow.Detail=String.IsNullOrEmpty(FeedbackRelay.Url)?"提交需要 GitHub 账号":"在程序内提交，不需要 GitHub 账号";rows.Add(feedbackRow);
                rows.Add(Row(262,owner.FeedbackReplies.Store.MenuText,null,"info"));
                rows.Add(Row(AdaptationEvidence.ActionId,"导出适配资料",null,"info"));
                var pack=Info("型号数据包",owner.DevicePackDiagnostic);pack.WrapText=true;rows.Add(pack);
            }else if(nav.Page==PopupPage.DeviceMissing) {
                var layout=WirelessLayout.Build(owner,0,100000);
                if(layout.All[0].Id=="empty"){var status=Info("当前状态",WirelessLayout.EmptyReason(owner,layout.AllHidden));status.WrapText=true;rows.Add(status);}
                var explanation=Info("请确认接收器已插好，设备已开机并唤醒",null);explanation.WrapText=true;rows.Add(explanation);
                rows.Add(Row(0,"重新识别设备",null,"refresh"));rows.Add(Row(259,"查看支持清单",null,"info"));rows.Add(Row(250,"复制诊断摘要",null,"info"));
                var feedbackRow=Row(258,"反馈问题",null,"info");feedbackRow.Detail=String.IsNullOrEmpty(FeedbackRelay.Url)?"提交需要 GitHub 账号":"在程序内提交，不需要 GitHub 账号";rows.Add(feedbackRow);
                rows.Add(Row(262,owner.FeedbackReplies.Store.MenuText,null,"info"));
                rows.Add(Info("反馈不代表一定能适配",null));
            }else if(nav.Page==PopupPage.Devices) {
                var devices=WirelessLayout.Build(owner,0,100000,true).All;
                int visible=Math.Max(1,nav.VisibleChoices);
                if(nav.MaximumHeight>0)while(visible>1&&PageHeaderHeight+(Math.Min(visible,devices.Count)+2+(devices.Count>visible?2:0))*(OrdinaryRowHeight+2)-2+PageFooterHeight>nav.MaximumHeight)visible--;
                nav.Offset=Math.Max(0,Math.Min(nav.Offset,Math.Max(0,devices.Count-visible)));
                int count=Math.Min(visible,devices.Count-nav.Offset);for(int i=0;i<count;i++){var device=devices[nav.Offset+i];var row=Row(1000+nav.Offset+i,device.Name,device.Hidden?"已隐藏":"显示中",device.Kind);row.DeviceKey=device.Id;row.ActionKey="manage";row.Enabled=device.Id!="empty";rows.Add(row);}
                if(nav.Offset>0)rows.Add(Row(7,"上一页"));if(nav.Offset+count<devices.Count)rows.Add(Row(8,"下一页"));
                rows.Add(Row(0,"重新识别设备",null,"refresh"));
                rows.Add(Row(207,"设备没显示？",null,"info"));
            }else if(nav.Page==PopupPage.ManageDevice) {
                var devices=WirelessLayout.Build(owner,0,100000,true).All;var device=devices.Find(delegate(WirelessCard card){return card.Id==nav.SelectedDeviceKey;});
                string name=device==null?nav.SelectedDeviceName:device.Name;bool hidden=pref.HiddenDeviceIds.Contains(nav.SelectedDeviceKey);
                rows.Add(Info("设备",name??"无线设备"));
                var show=Toggle(252,"在主界面显示",!hidden);show.Enabled=!String.IsNullOrEmpty(nav.SelectedDeviceKey);rows.Add(show);
                bool isAudioOnly=nav.SelectedDeviceKey=="native:audio"||(device!=null&&device.AudioOnly);
                rows.Add(Info("显示状态",isAudioOnly?(hidden?"已隐藏，仍可在音源与麦克风中使用":"显示中，隐藏后仍可控制音量"):(hidden?"已隐藏，仍继续读取":"显示中，隐藏不停止读取")));
                int index=devices.FindIndex(delegate(WirelessCard card){return card.Id==nav.SelectedDeviceKey;});
                var top=Row(253,"置顶");top.Enabled=index>0;rows.Add(top);var up=Row(254,"上移一位");up.Enabled=index>0;rows.Add(up);var down=Row(255,"下移一位");down.Enabled=index>=0&&index<devices.Count-1;rows.Add(down);
                var detail=Row(256,"设备详情",null,"info");detail.Enabled=device!=null;rows.Add(detail);
            }else if(nav.Page==PopupPage.Device) {
                var device=Array.Find(owner.WirelessDevices,delegate(WirelessDevice d){return d.Id==nav.SelectedDeviceKey;});
                rows.Add(Row(222,"显示名称",nav.SelectedDeviceName));
                if(device!=null){var reading=owner.ViewWirelessDevice(device);rows.Add(Info("类型",device.Kind=="keyboard"?"键盘":device.Kind=="mouse"?"鼠标":device.Kind=="headset"?"耳机":device.Kind=="gamepad"?"手柄":"无线设备"));rows.Add(Info("连接",device.Transport));rows.Add(Info("适配验证",device.FamilyProbe?"自动试读 · 待实机验证":String.IsNullOrEmpty(device.VerificationLabel)?"待型号实测":device.VerificationLabel));rows.Add(Info("电量",device.Percent.HasValue?(device.Approximate?"约":"")+device.Percent+"%"+(device.Unconfirmed?"（待确认）":""):"暂不可读"));rows.Add(Info("数据",reading.SystemProvided?"系统提供":reading.Fresh?device.Approximate?"估算 / 档位":"设备上报":"历史读数"));rows.Add(Info(reading.SystemProvided?"最近查询":"最近确认",reading.SystemProvided?reading.QueryText:reading.TimeText));
                    if(device.Unconfirmed){var note=Info("这类接收器的电量字段尚未经过实测确认，读数可能不随电量变化。",null);note.WrapText=true;rows.Add(note);}
                }
                else rows.Add(Info("状态","设备已断开"));
                if(device!=null&&device.Kind=="mouse"&&device.Dpi!=null&&device.Dpi.Supported) {
                    if(pref.DpiControlEnabled) {
                        var dpi=device.Dpi;string failure=owner.WirelessDpiFailure(device.Id,dpi.TargetToken)??dpi.Error;bool fresh=WirelessLayout.DpiFresh(device)&&String.IsNullOrEmpty(failure);
                        rows.Insert(3,Info(WirelessLayout.DpiLabel(device),dpi.Current.HasValue?(fresh?"":"上次 ")+dpi.Current.Value:"未读取"));
                        rows.Insert(4,Info("DPI来源",dpi.StageSource=="onboard"?"设备板载档位":dpi.StageSource=="quick"?"快捷值，非板载":"未确认"));
                        rows.Add(Info("DPI最近确认",dpi.CheckedTime==DateTime.MinValue?"时间未知":BatteryView.FormatTime(dpi.CheckedTime)));
                        rows.Add(Info("DPI状态",!String.IsNullOrEmpty(failure)?failure:!fresh?"连接或读数待确认":owner.CanSetWirelessDpi(device.Id,dpi.TargetToken)?"可切换":"只读"));
                    }else {
                        rows.Add(Info("DPI 切换","已关闭（可在设置中开启）"));
                    }
                }
                var pin=Toggle(218,"固定为托盘主设备",!String.IsNullOrEmpty(nav.SelectedDeviceKey)&&pref.TrayDeviceId==nav.SelectedDeviceKey);pin.Enabled=device!=null;rows.Add(pin);
                var sync=Row(251,WirelessLayout.RefreshText(device),null,"refresh");sync.Enabled=device!=null;rows.Add(sync);
                if(device!=null&&device.Kind=="headset")rows.Add(Row(200,"音源与麦克风",null,"speaker"));
                rows.Add(Row(257,"显示与排序",null,"settings"));
                if(device!=null&&device.CanDisable)rows.Add(Row(StopReadingEntryId,"停止读取"));
            }
            if(nav.Page!=PopupPage.Devices&&nav.Page!=PopupPage.PickBinding&&nav.Page!=PopupPage.StoppedDevices) {
                int visible=nav.Page==PopupPage.More?Math.Max(8,nav.VisibleChoices):Math.Max(2,nav.VisibleChoices);
                var preferences=preferenceSplit>0?PreferenceRows(rows,nav,visible,preferenceSplit):null;
                if(preferences!=null)rows=preferences;
                else if(nav.MaximumHeight>0&&(rows.Count>visible||PageHeight(rows,0,rows.Count,0)>nav.MaximumHeight))rows=BoundedRows(rows,nav,visible);
                else if(rows.Count>visible) {
                    int total=rows.Count;nav.Offset=Math.Max(0,Math.Min(nav.Offset,total-visible));
                    rows=rows.GetRange(nav.Offset,Math.Min(visible,total-nav.Offset));
                    if(nav.Offset>0)rows.Add(Row(7,"上一页"));if(nav.Offset+visible<total)rows.Add(Row(8,"下一页"));
                }else nav.Offset=0;
            }
            float y=PageHeaderHeight;int rowWidth=VisualDesign.PanelWidth-20;
            var positioned=new List<PopupControl>();
            foreach(var row in rows){float height=RowHeight(row);
                row.Rect=new RectangleF(10,y,rowWidth,height);y+=height+2;
                if(row.Id>=SessionSliderIdBase&&row.Id<SessionMuteIdBase&&!String.IsNullOrEmpty(row.SessionKey)) {
                    int idx=row.Id-SessionSliderIdBase;
                    positioned.Add(new PopupControl {
                        Id=SessionMuteIdBase+idx,
                        Text=row.Text+(row.SessionMuted?"：取消静音":"：静音"),
                        Rect=AppSessionMuteRect(row.Rect),
                        Enabled=row.Enabled,
                        EndpointId=row.EndpointId,
                        SessionKey=row.SessionKey,
                        SessionExePath=row.SessionExePath,
                        SessionMuted=row.SessionMuted,
                        ActionKey="session:mute:"+row.SessionKey
                    });
                }
                positioned.Add(row);
            }
            rows=positioned;
            rows.Insert(0,new PopupControl {Id=6,Text="返回",Rect=new RectangleF(8,VisualDesign.LargeFont?7:5,34,34)});
            if(nav.Page==PopupPage.VolumeMixer) {
                rows.Insert(1,new PopupControl {Id=VolumeMixerRefreshId,Text="刷新正在发声的应用",Rect=new RectangleF(VisualDesign.PanelWidth-42,VisualDesign.LargeFont?7:5,34,34),ActionKey="mixer:refresh"});
            }else if(nav.Page==PopupPage.Audio&&nav.AudioDeviceKey==null) {
                rows.Insert(1,new PopupControl {Id=VolumeMixerEntryId,Text="应用音量混音器",Rect=new RectangleF(VisualDesign.PanelWidth-42,VisualDesign.LargeFont?7:5,34,34),ActionKey="volume:mixer",Enabled=owner.AudioControlsAvailable});
            }
            return WithIdentity(rows,nav,owner);
        }
        static float RowHeight(PopupControl row) {
            if(row.ActionKey=="mixer:empty")return VisualDesign.LargeFont?88:78;
            int sectionHeight=(VisualDesign.LargeFont?28:24)+SectionTopGap,sliderHeight=VisualDesign.LargeFont?60:54,detailBase=VisualDesign.LargeFont?30:26,detailStep=VisualDesign.LargeFont?20:18;
            float height=row.Section?sectionHeight:row.Slider?sliderHeight:!String.IsNullOrEmpty(row.Detail)&&!row.Toggle?detailBase+detailStep*row.Detail.Split('\n').Length:OrdinaryRowHeight;
            if(row.Toggle&&!String.IsNullOrEmpty(row.Detail)){
                int titleHeight=VisualDesign.LargeFont?24:22;
                float detailWidth=Math.Max(40,VisualDesign.PanelWidth-20-6-43-(String.IsNullOrEmpty(row.Icon)?0:24));
                float detailHeight=0;
                using(var bitmap=new Bitmap(1,1))using(var g=Graphics.FromImage(bitmap))using(var font=new Font("Microsoft YaHei UI",VisualDesign.SubtitleFontSize,FontStyle.Regular,GraphicsUnit.Pixel))detailHeight=(float)Math.Ceiling(g.MeasureString(row.Detail,font,new SizeF(detailWidth,1000)).Height);
                height=Math.Max(OrdinaryRowHeight,4+titleHeight+detailHeight+6);
            }
            if(!String.IsNullOrEmpty(row.LayoutKey))height=Math.Max(height,48);
            if(row.WrapText)using(var bitmap=new Bitmap(1,1))using(var g=Graphics.FromImage(bitmap))using(var font=new Font("Microsoft YaHei UI",VisualDesign.DeviceNameFontSize,FontStyle.Regular,GraphicsUnit.Pixel))height=Math.Max(height,(float)Math.Ceiling(g.MeasureString(WrappedText(row),font,new SizeF(VisualDesign.PanelWidth-49,1000)).Height)+12);
            return height;
        }
        static int PageHeight(List<PopupControl> rows,int start,int count,int buttons) {
            float bottom=PageHeaderHeight;for(int i=start;i<start+count;i++)bottom+=RowHeight(rows[i])+2;
            return (int)bottom+buttons*(OrdinaryRowHeight+2)-2+PageFooterHeight;
        }
        static PopupControl PageButton(int id,int offset){var row=Row(id,id==7?"上一页":"下一页");row.PageOffset=offset;return row;}
        static List<PopupControl> PreferenceRows(List<PopupControl> rows,PopupNavigation nav,int visible,int split) {
            if(rows.Count<=visible)return null;
            int height=Math.Max(PageHeight(rows,0,split,1),PageHeight(rows,split,rows.Count-split,1));
            if(nav.MaximumHeight>0?height<=nav.MaximumHeight:visible>=7) {
                bool first=nav.Offset<=0;nav.Offset=first?0:split;
                var page=rows.GetRange(nav.Offset,first?split:rows.Count-split);page.Add(PageButton(first?8:7,first?split:0));return page;
            }
            if(nav.MaximumHeight<=0)return null;
            return BoundedRows(rows,nav,visible);
        }
        static List<PopupControl> BoundedRows(List<PopupControl> rows,PopupNavigation nav,int visible) {
            // Keep row paging on short work areas, including the taller data note.
            // Explicit offsets let both arrows follow the same measured page boundaries.
            var starts=new List<int>();var counts=new List<int>();
            for(int start=0;start<rows.Count;) {
                int count=Math.Min(visible,rows.Count-start);
                while(count>1&&PageHeight(rows,start,count,(start>0?1:0)+(start+count<rows.Count?1:0))>nav.MaximumHeight)count--;
                starts.Add(start);counts.Add(count);start+=count;
            }
            int index=0;while(index+1<starts.Count&&starts[index+1]<=nav.Offset)index++;
            nav.Offset=starts[index];var result=rows.GetRange(nav.Offset,counts[index]);
            if(index>0)result.Add(PageButton(7,starts[index-1]));if(index+1<starts.Count)result.Add(PageButton(8,starts[index+1]));return result;
        }
        static List<PopupControl> WithIdentity(List<PopupControl> rows,PopupNavigation nav,TrayContext owner) {
            string context=nav.Page==PopupPage.Mouse?"native:mouse":nav.Page==PopupPage.Headset?"native:headset":nav.Page==PopupPage.Device||nav.Page==PopupPage.ManageDevice?nav.SelectedDeviceKey:nav.Page==PopupPage.Audio||nav.Page==PopupPage.Bindings||nav.Page==PopupPage.PickBinding?nav.AudioDeviceKey:null;
            var feedback=owner.GetFeedback();
            foreach(var row in rows) {
                if(nav.Page==PopupPage.Main&&(VisualDesign.RingLayout||VisualDesign.GridLayout)){
                    BatteryView battery=null;string subtitle=null;bool sleeping=false;
                    if(row.Id==2){battery=UiState.Mouse(owner.Current,owner.LastGood,owner.ClockNow,owner.NativeMouseLastInputUtc);subtitle=CompactRenderer.MouseSubtitle(battery,owner.Dpi,owner.DpiError);}
                    else if(row.Id==3){battery=UiState.Headset(owner.Headset,owner.ClockNow);subtitle=CompactRenderer.HeadsetSubtitle(battery);}
                    else if(row.Id>=1000&&row.Id<2000&&row.DeviceKey!="empty"){
                        var device=Array.Find(owner.WirelessDevices,delegate(WirelessDevice item){return item.Id==row.DeviceKey;});
                        if(device!=null){battery=owner.ViewWirelessDevice(device);subtitle=WirelessLayout.Subtitle(device,battery);sleeping=CompactRenderer.RingSleeping(device);}
                    }
                    if(battery!=null)row.AccessibleName=sleeping?row.Text+"，休眠，打开详情":battery.TooltipFor(row.Text)+"，"+CompactRenderer.RingStatus(battery,subtitle)+"，打开详情";
                    else if(row.Id==200)row.AccessibleName=row.Text+"，"+row.Value;
                    if(VisualDesign.GridLayout&&(row.Id==2||row.Id==3||row.Id==200||row.Id>=1000&&row.Id<2000&&row.DeviceKey!="empty")){
                        var device=Array.Find(owner.WirelessDevices,delegate(WirelessDevice item){return item.Id==row.DeviceKey;});string kind=row.Id==2?"mouse":row.Id==3||row.Id==200?"headset":device==null?"device":device.Kind;
                        row.AccessibleName=GridLayout.KindName(kind)+" "+row.Text+"，"+(sleeping?"休眠":battery==null?row.Value??"电量未读取":"电量 "+battery.TooltipFor("").Trim()+"，"+CompactRenderer.RingStatus(battery,subtitle))+"，打开详情";
                    }
                }
                if(String.IsNullOrEmpty(row.DeviceKey)) {
                    if(row.Id==2||row.Id==4||row.Id>=10&&row.Id<18)row.DeviceKey="native:mouse";
                    else if(row.Id==3||row.Id==5||row.Id>=100&&row.Id<=102)row.DeviceKey=nav.AudioDeviceKey??"native:headset";
                    else if(context!=null&&row.Id!=6)row.DeviceKey=context;
                }
                if(row.Id>=10&&row.Id<18){row.TargetToken=owner.NativeDpiToken;row.ActionKey="dpi:"+(row.Id-10)+":"+(row.TargetToken??"unconfirmed");row.Enabled&=owner.CanSetNativeDpi;}
                if(nav.Page==PopupPage.PickBinding&&row.Id>=300&&row.Id<400)row.ActionKey="binding:"+nav.BindingRole+":"+(row.EndpointId??"auto");
                if(row.Id>=10&&row.Id<18){row.Selected=owner.Dpi!=null&&owner.Dpi.ActiveStage==row.Id-10;row.Busy=feedback.PendingStage==row.Id-10;}
                if(row.DpiValue>0) {
                    var device=Array.Find(owner.WirelessDevices,delegate(WirelessDevice item){return item.Id==row.DeviceKey&&item.Dpi!=null&&item.Dpi.TargetToken==row.TargetToken;});
                    row.Enabled&=device!=null&&owner.CanSetWirelessDpi(row.DeviceKey,row.TargetToken);
                    row.Selected=device!=null&&WirelessLayout.DpiFresh(device)&&String.IsNullOrEmpty(owner.WirelessDpiFailure(row.DeviceKey,row.TargetToken))&&device.Dpi.Current==row.DpiValue;row.Busy=owner.DesiredWirelessDpi(row.DeviceKey,row.TargetToken)==row.DpiValue;
                }
                if(row.Id==100||row.Id==101){row.Selected=owner.AudioControlsAvailable&&owner.Audio!=null&&owner.Audio.ActiveOutput==(row.Id==100?"speaker":"headset");row.Busy=feedback.PendingOutput==(row.Id==100?"speaker":"headset");}
                if(row.Id==102){
                    row.Toggle=true;row.Checked=owner.AudioControlsAvailable&&owner.Audio!=null&&owner.Audio.MicrophoneMuted==true;row.Busy=feedback.MicrophonePending;
                    // Main-panel mic is icon-only; its spoken name retains every
                    // state formerly painted on the wider button. Other pages keep their text.
                    if(nav.Page==PopupPage.Main)row.Text+="："+(feedback.AudioBlocked||feedback.MicrophonePending?"待确认":owner.Audio==null||!owner.Audio.MicrophoneAvailable||!owner.Audio.MicrophoneMuted.HasValue?"未知":owner.Audio.MicrophoneMuted.Value?"已静音":"未静音");
                }
                if(row.Id==100||row.Id==101||row.Id==102||row.Id==240)row.Enabled&=owner.AudioControlsAvailable;
                if(row.Id==0)row.Busy=feedback.ManualRefreshing;
                if(row.Id==4)row.Busy=owner.IsRefreshing;
                if(row.Id==5)row.Busy=owner.IsHeadsetRefreshing;
                if(row.Id==251||row.Id>=2000&&row.Id<3000)row.Busy=owner.IsDeviceRefreshing(row.DeviceKey??nav.SelectedDeviceKey);
                if((row.Id==ControlCenterEntryId||row.Id==DesktopPlacementEntryId)&&!String.IsNullOrEmpty(row.Value))row.AccessibleName=row.Text+"，"+row.Value;
            }
            return rows;
        }
        internal static PopupControl FindStable(List<PopupControl> controls,string key) {
            if(String.IsNullOrEmpty(key))return null;
            return controls.Find(delegate(PopupControl c){return c.Enabled&&!c.Information&&c.Id>=0&&c.StableKey==key;});
        }
        internal static PopupControl ReconcileFocus(List<PopupControl> controls,string key,int previousIndex) {
            var same=FindStable(controls,key);if(same!=null)return same;
            for(int i=Math.Max(0,Math.Min(previousIndex,controls.Count-1));i<controls.Count;i++)if(controls[i].Enabled&&!controls[i].Information&&controls[i].Id>=0)return controls[i];
            for(int i=controls.Count-1;i>=0;i--)if(controls[i].Enabled&&!controls[i].Information&&controls[i].Id>=0)return controls[i];return null;
        }
        internal static bool SameAction(PopupControl left,PopupControl right) {return left!=null&&right!=null&&left.Id>=0&&right.Id>=0&&!left.Information&&!right.Information&&left.Enabled&&right.Enabled&&left.StableKey==right.StableKey;}
        static PopupControl MainVolume(TrayContext owner,PopupNavigation nav,RectangleF rectangle) {
            var audio=owner.Audio;bool enabled=owner.AudioScopeDeviceId==null&&owner.AudioControlsAvailable&&audio!=null&&audio.OutputVolumePercent.HasValue&&!String.IsNullOrEmpty(audio.VolumeEndpointId);
            return new PopupControl {Id=240,Text="系统输出音量："+UiState.CurrentOutputName(audio),Slider=true,Rect=rectangle,Enabled=enabled,Value=enabled?(nav.VolumePreview>=0?nav.VolumePreview:owner.DesiredVolume??audio.OutputVolumePercent.Value)+"%":"不可用",Detail=UiState.CurrentOutputName(audio)};
        }
        static void AddMainVolume(List<PopupControl> rows,TrayContext owner,PopupNavigation nav,RectangleF rectangle,bool collapsed) {
            var volume=MainVolume(owner,nav,VisualDesign.VolumeSliderRect(rectangle));
            if(!collapsed)rows.Add(volume);
            rows.Add(new PopupControl {Id=VolumeMixerEntryId,Text="应用音量混音器",Detail="单独调节正在发声的应用音量",Rect=VisualDesign.VolumeMixerRect(rectangle,collapsed),ActionKey="volume:mixer",Enabled=owner.AudioScopeDeviceId==null&&owner.AudioControlsAvailable});
            rows.Add(new PopupControl {Id=241,Text=collapsed?"展开系统音量":"收起系统音量",Value=collapsed?volume.Value:null,Detail=volume.Detail,Rect=VisualDesign.VolumeToggleRect(rectangle,collapsed),ActionKey=collapsed?"volume:expand":"volume:collapse"});
        }
        static void QualifyAudioCard(List<PopupControl> rows,AudioCardView card) {
            if(card==null)return;
            foreach(var row in rows)if(row.Id>=100&&row.Id<=102){row.DeviceKey="native:audio";if(row.Id==101){row.Enabled&=card.HasTarget;row.Detail=card.HasTarget?(card.HeadsetSubtitle??"耳机端点"):"请到音频设置中绑定耳机端点";}}
        }
        static List<PopupControl> BuildWireless(TrayContext owner,WirelessLayout layout,PopupNavigation nav) {
            if(layout.Grid!=null)return BuildGrid(owner,layout,nav);
            var rows=new List<PopupControl>();
            rows.Add(new PopupControl {Id=0,Text="立即同步全部设备",Rect=VisualDesign.FooterRefreshRect(layout.Footer)});
            rows.Add(new PopupControl {Id=1,Text="更多选项",Rect=VisualDesign.FooterMoreRect(layout.Footer)});
            foreach(var card in layout.Cards) {
                if(card.Id=="empty") {
                    rows.Add(new PopupControl {Id=1000,Text=layout.AllHidden?"设备管理":"设备没显示？",Detail=card.Subtitle,Rect=new RectangleF(0,card.Top,VisualDesign.PanelWidth,card.Height),DeviceKey=card.Id,ActionKey=layout.AllHidden?"devices":"device-missing",Enabled=!owner.GenericScanning});
                }else if(card.NativeMouse) {
                    var name=VisualDesign.MouseNameRect;name.Y+=card.Top;var meter=VisualDesign.MouseMeterRect;meter.Y+=card.Top;
                    rows.Add(new PopupControl {Id=2,Text=card.Name,Rect=name,DeviceKey=card.Id});if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=4,Text=card.Battery.Tooltip+"，点击刷新",Rect=meter,DeviceKey=card.Id});
                    if(DeviceSettings.Current.DpiControlEnabled&&owner.Dpi!=null)for(int i=0;i<owner.Dpi.Stages.Count;i++){var hit=VisualDesign.StageRect(i,owner.Dpi.Stages.Count);hit.Y+=card.Top;rows.Add(new PopupControl {Id=10+i,Text=owner.Dpi.Stages[i].XDpi+" DPI",Rect=hit,DeviceKey=card.Id});}
                }else if(card.NativeHeadset||card.AudioOnly) {
                    float delta=card.Top-VisualDesign.MouseCardHeight(owner.Dpi)-VisualDesign.DeviceGap;
                    var name=VisualDesign.HeadsetNameRectFor(owner.Dpi);name.Y+=delta;var meter=VisualDesign.HeadsetMeterRectFor(owner.Dpi);meter.Y+=delta;
                    if(card.AudioOnly)rows.Add(new PopupControl {Id=200,Text="音源与麦克风",Value=card.Subtitle,Rect=VisualDesign.AudioHeaderHitRect(card.Top),DeviceKey=card.Id});
                    else {rows.Add(new PopupControl {Id=3,Text=card.Name,Rect=name,DeviceKey=card.Id});if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=5,Text=card.Battery.Tooltip+"，点击刷新",Rect=meter,DeviceKey=card.Id});}
                    foreach(int id in new[]{100,101,102}) {
                        var hit=id==100?VisualDesign.SpeakerOutputRectFor(owner.Dpi):id==101?VisualDesign.HeadsetOutputRectFor(owner.Dpi):VisualDesign.MicrophoneMuteRectFor(owner.Dpi);hit.Y+=delta;
                        var audio=owner.Audio;bool enabled=audio!=null&&(id==100?audio.SpeakerAvailable:id==101?audio.HeadsetAvailable:audio.MicrophoneAvailable&&audio.MicrophoneMuted.HasValue);
                        rows.Add(new PopupControl {Id=id,Text=id==100?"输出到扬声器":id==101?"输出到耳机":"Windows麦克风静音",Rect=hit,Enabled=enabled,DeviceKey=card.Id});
                    }
                    if(card.AudioOnly)QualifyAudioCard(rows,UiState.AudioCard(owner.Audio,DeviceSettings.Current,owner.Headset,owner.WirelessDevices));
                }else {
                    int index=layout.All.IndexOf(card);
                    rows.Add(new PopupControl {Id=1000+index,Text=card.Name,Rect=VisualDesign.HeaderNameHitRect(card.Top),DeviceKey=card.Id,Enabled=card.Id!="empty"});
                    if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=2000+index,Text=card.Battery.Tooltip+"，"+WirelessLayout.RefreshText(card.Device),Rect=VisualDesign.HeaderMeterHitRect(card.Top),DeviceKey=card.Id,Enabled=card.Id!="empty"});
                    int count=WirelessLayout.DpiStageCount(card.Device);
                    for(int i=0;i<count;i++) {
                        var dpi=card.Device.Dpi;int value=dpi.Stages[i];var rect=WirelessLayout.DpiRect(card,i);
                        rows.Add(new PopupControl {Id=WirelessLayout.DpiActionId(index,i),DpiValue=value,TargetToken=dpi.TargetToken,DeviceKey=card.Id,Rect=rect,Text=card.Name+"，设置"+WirelessLayout.DpiLabel(card.Device)+"为 "+value,Value=value+" DPI",Detail=dpi.StageSource=="quick"?"软件快捷值，不代表设备板载预设":"设备板载DPI档位",Enabled=owner.CanSetWirelessDpi(card.Id,dpi.TargetToken)});
                    }
                }
            }
            AddReaderNotice(rows,owner,layout);
            if(layout.Paged){rows.Add(new PopupControl {Id=902,Text="上一组设备",Rect=VisualDesign.FooterPageRect(layout.Footer,false),Enabled=layout.Start>0});rows.Add(new PopupControl {Id=903,Text="下一组设备",Rect=VisualDesign.FooterPageRect(layout.Footer,true),Enabled=layout.End<layout.All.Count});}
            if(layout.HasVolume)AddMainVolume(rows,owner,nav,layout.VolumeRect,layout.VolumeCollapsed);
            return rows;
        }
        internal const int DismissReaderNotice=263;
        internal static float WirelessFooterWidth(WirelessLayout layout){return VisualDesign.FooterTextRight(layout.Paged);}
        internal static RectangleF ReaderNoticeLink(WirelessLayout layout){return VisualDesign.FooterTextRect(layout.Footer,WirelessFooterWidth(layout));}
        internal static RectangleF ReaderNoticeButton(WirelessLayout layout){return new RectangleF(VisualDesign.PanelWidth-66,layout.Footer+VisualDesign.FooterHeight,58,WirelessLayout.ReaderNoticeHeight);}
        static void AddReaderNotice(List<PopupControl> rows,TrayContext owner,WirelessLayout layout){
            if(!layout.ReaderNotice)return;
            rows.Add(new PopupControl {Id=202,Text=owner.GenericHealthSummary,AccessibleName=owner.GenericHealthSummary+"，查看诊断",Rect=ReaderNoticeLink(layout)});
            rows.Add(new PopupControl {Id=DismissReaderNotice,Text="知道了",Rect=ReaderNoticeButton(layout)});
        }
        static List<PopupControl> BuildGrid(TrayContext owner,WirelessLayout layout,PopupNavigation nav) {
            var rows=new List<PopupControl>();
            foreach(var card in layout.Cards)rows.Add(new PopupControl {Id=GridLayout.DetailAction(layout,card),Text=card.Id=="empty"?layout.AllHidden?"设备管理":"设备没显示？":card.AudioOnly?"音源与麦克风":card.Name,Value=card.AudioOnly?card.Subtitle:null,Detail=card.Subtitle,DeviceKey=card.Id,Rect=card.Tile,ActionKey=card.Id=="empty"?layout.AllHidden?"devices":"device-missing":null,Enabled=card.Id!="empty"||!owner.GenericScanning});
            foreach(var group in layout.Grid.Groups){
                int first=rows.Count;
                var card=group.Card;rows.Add(new PopupControl {Id=-1,Text=group.Audio?"音源":card.Name+" · DPI",Rect=group.Title,Information=true,Section=true,DeviceKey=card.Id,ActionKey=group.Audio?"grid:audio-heading":"grid:dpi-heading"});
                if(group.Audio){
                    foreach(int id in new[]{100,101,102}){var audio=owner.Audio;bool enabled=audio!=null&&(id==100?audio.SpeakerAvailable:id==101?audio.HeadsetAvailable:audio.MicrophoneAvailable&&audio.MicrophoneMuted.HasValue);
                        rows.Add(new PopupControl {Id=id,Text="音源，"+(id==100?"输出到扬声器":id==101?"输出到耳机":"Windows麦克风静音"),Rect=id==102?GridLayout.Microphone(group):GridLayout.Segment(group,id-100),Enabled=enabled,DeviceKey=card.Id});
                    }
                    if(card.AudioOnly)QualifyAudioCard(rows,UiState.AudioCard(owner.Audio,DeviceSettings.Current,owner.Headset,owner.WirelessDevices));
                }else for(int i=0;i<group.Count;i++){
                    var hit=GridLayout.Segment(group,i);
                    if(card.NativeMouse)rows.Add(new PopupControl {Id=10+i,Rect=hit,Text=card.Name+" DPI "+card.Dpi.Stages[i].XDpi+(card.Dpi.Stages[i].XDpi==card.Dpi.Stages[i].YDpi?"":"，Y "+card.Dpi.Stages[i].YDpi),DeviceKey=card.Id});
                    else {var dpi=card.Device.Dpi;int value=dpi.Stages[i];rows.Add(new PopupControl {Id=WirelessLayout.DpiActionId(layout.All.IndexOf(card),i),DpiValue=value,TargetToken=dpi.TargetToken,DeviceKey=card.Id,Rect=WirelessLayout.DpiRect(card,i),Text=card.Name+"，设置"+WirelessLayout.DpiLabel(card.Device)+"为 "+value,Value=value+" DPI",Detail=dpi.StageSource=="quick"?"软件快捷值，不代表设备板载预设":"设备板载DPI档位",Enabled=owner.CanSetWirelessDpi(card.Id,dpi.TargetToken)});}
                }
                for(int i=first;i<rows.Count;i++)rows[i].Viewport=layout.Grid.Viewport;
            }
            AddMainVolume(rows,owner,nav,layout.VolumeRect,layout.VolumeCollapsed);
            rows.Add(new PopupControl {Id=0,Text="立即同步全部设备",Rect=VisualDesign.FooterRefreshRect(layout.Footer)});rows.Add(new PopupControl {Id=1,Text="更多选项",Rect=VisualDesign.FooterMoreRect(layout.Footer)});
            AddReaderNotice(rows,owner,layout);
            if(layout.Paged){rows.Add(new PopupControl {Id=902,Text="上一组设备",Rect=VisualDesign.FooterPageRect(layout.Footer,false),Enabled=layout.Start>0});rows.Add(new PopupControl {Id=903,Text="下一组设备",Rect=VisualDesign.FooterPageRect(layout.Footer,true),Enabled=layout.End<layout.All.Count});}
            return rows;
        }
        internal static Size SizeFor(List<PopupControl> controls){float bottom=PageHeaderHeight;foreach(var c in controls)bottom=Math.Max(bottom,c.Rect.Bottom);return new Size(VisualDesign.PanelWidth,(int)bottom+PageFooterHeight);}
        internal static PopupControl Hit(List<PopupControl> controls,PointF point){foreach(var c in controls)if(c.Id>=0&&c.Enabled&&!c.Information&&c.VisibleRect.Contains(point))return c;return null;}
        internal static string StartupState() {
            return StartupDiagnostics.Describe();
        }
        internal static string Title(PopupNavigation nav) {
            if(nav.Page==PopupPage.TrayIcons)return "托盘图标";
            if(nav.Page==PopupPage.TrayGroup)return TrayConfiguration.Name(DeviceSettings.Current,nav.TrayGroupKey);
            if(nav.Page==PopupPage.TrayGroupStyle)return "分组图标样式";
            if(nav.Page==PopupPage.TrayRules)return "显示规则";
            if(nav.Page==PopupPage.TrayMembers)return "包含的设备";
            if(nav.Page==PopupPage.ConfirmTrayDelete)return "删除此图标？";
            if(nav.Page==PopupPage.StoppedDevices)return "已停止读取的设备";
            if(nav.Page==PopupPage.ConfirmStopReading)return "停止读取此设备？";
            if(nav.Page==PopupPage.Devices)return "设备管理";
            if(nav.Page==PopupPage.DeviceMissing)return "设备没显示？";
            if(nav.Page==PopupPage.ManageDevice)return "显示与排序";
            if(nav.Page==PopupPage.Device)return "设备详情";
            if(nav.Page==PopupPage.ChoosePreference)return nav.PreferenceAction==210?"外观":nav.PreferenceAction==223?"配色":nav.PreferenceAction==229?"布局":nav.PreferenceAction==228?"字号":nav.PreferenceAction==224?"图标样式":nav.PreferenceAction==211?"显示规则":nav.PreferenceAction==213?"提醒阈值":"后台同步间隔";
            switch(nav.Page){case PopupPage.More:return "更多选项";case PopupPage.Audio:return "音源与麦克风";case PopupPage.VolumeMixer:return "应用音量";case PopupPage.Preferences:return "显示与提醒";case PopupPage.Mouse:return "鼠标详情";case PopupPage.Headset:return "耳机详情";case PopupPage.Bindings:return "按钮绑定";case PopupPage.PickBinding:return nav.BindingRole=="speaker"?"选择扬声器":nav.BindingRole=="headset"?"选择耳机":"选择麦克风";default:return "状态与诊断";}
        }
        internal static RectangleF AppSessionMuteRect(RectangleF row){return new RectangleF(row.X+5,row.Y+(float)Math.Round((row.Height-28)/2f),28,28);}
        internal static RectangleF AppSessionTrack(RectangleF row){return new RectangleF(row.X+44,row.Y+(VisualDesign.LargeFont?38:34),Math.Max(20f,row.Width-58),VisualDesign.VolumeTrackHeight);}
        internal static bool IsAppSessionSliderHit(RectangleF row,PointF point){var track=AppSessionTrack(row);return point.X>=track.Left-8f&&point.X<=track.Right+8f&&point.Y>=row.Y+(VisualDesign.LargeFont?25f:22f);}
        internal static RectangleF VolumeTrack(RectangleF row){return row.Height<=VisualDesign.SystemVolumeHeight?VisualDesign.MainVolumeTrack(row):new RectangleF(row.X+17,row.Y+(VisualDesign.LargeFont?38:33),row.Width-34,VisualDesign.VolumeTrackHeight);}
        internal static RectangleF VolumeTrackFor(PopupControl row){return row!=null&&!String.IsNullOrEmpty(row.SessionKey)?AppSessionTrack(row.Rect):VolumeTrack(row==null?RectangleF.Empty:row.Rect);}
        internal static int VolumeAt(RectangleF row,float x){var track=VolumeTrack(row);return Math.Max(0,Math.Min(100,(int)Math.Round((x-track.Left)/track.Width*100)));}
        internal static int VolumeAt(PopupControl row,float x){var track=VolumeTrackFor(row);return Math.Max(0,Math.Min(100,(int)Math.Round((x-track.Left)/track.Width*100)));}
        internal static RectangleF ToggleBounds(RectangleF row){return new RectangleF(row.Right-37,row.Y+(float)Math.Round((row.Height-VisualDesign.ToggleHeight)/2),VisualDesign.ToggleWidth,VisualDesign.ToggleHeight);}
        internal static void DrawToggle(Graphics g,RectangleF row,bool isChecked,bool enabled,bool dark,bool warning=false) {
            var palette=ThemePalette.Current(dark);var toggle=ToggleBounds(row);
            if(InteractionLayout.Measuring){InteractionLayout.Include(toggle);return;}
            CompactRenderer.Fill(g,toggle,!enabled?palette.Track:isChecked?warning&&!VisualDesign.HighContrast?ThemePalette.LevelColor(10,dark):palette.Selected:palette.Track,VisualDesign.ToggleHeight/2);
            var knob=new RectangleF(toggle.X+(isChecked?VisualDesign.ToggleWidth-VisualDesign.ToggleKnobSize-VisualDesign.ToggleInset:VisualDesign.ToggleInset),toggle.Y+VisualDesign.ToggleInset,VisualDesign.ToggleKnobSize,VisualDesign.ToggleKnobSize);
            using(var brush=new SolidBrush(!enabled?palette.Muted:isChecked?palette.SelectedForeground:VisualDesign.HighContrast?palette.Knob:dark?palette.Muted:Color.White))g.FillEllipse(brush,knob);
            if(enabled&&!isChecked&&!dark&&!VisualDesign.HighContrast)using(var pen=new Pen(palette.Muted,1))g.DrawEllipse(pen,knob);
        }
        internal static RectangleF LayoutPreviewRect(RectangleF row){return new RectangleF(row.Right-88,row.Y+(float)Math.Floor((row.Height-36)/2),56,36);}
        static void PaintLayoutPreview(Graphics g,string layout,RectangleF rect,bool dark) {
            var palette=ThemePalette.Current(dark);var body=rect;body.Inflate(-.5f,-.5f);
            InteractionLayout.Include(rect);
            CompactRenderer.Fill(g,body,palette.Card,4);
            using(var shape=VisualDesign.RoundRect(body.X,body.Y,body.Width,body.Height,4))using(var pen=new Pen(VisualDesign.HighContrast?palette.Foreground:palette.Border,1))g.DrawPath(pen,shape);
            if(layout=="grid"){
                for(int i=0;i<4;i++){
                    var tile=new RectangleF(rect.X+4+(i%2)*25,rect.Y+4+(i/2)*15,23,13);
                    using(var shape=VisualDesign.RoundRect(tile.X,tile.Y,tile.Width,tile.Height,2))using(var pen=new Pen(palette.Muted,1))g.DrawPath(pen,shape);
                    CompactRenderer.Fill(g,new RectangleF(tile.X+3,tile.Y+3,8,3),palette.Foreground,1);
                    CompactRenderer.Fill(g,new RectangleF(tile.X+3,tile.Y+9,17,2),palette.Track,1);
                    CompactRenderer.Fill(g,new RectangleF(tile.X+3,tile.Y+9,i==0?13:9,2),palette.Accent,1);
                }
            }else for(int i=0;i<2;i++){
                float y=rect.Y+5+i*15;
                if(layout=="ring"){
                    var ring=new RectangleF(rect.X+5,y,11,11);
                    using(var pen=new Pen(palette.Track,2))g.DrawEllipse(pen,ring);
                    using(var pen=new Pen(palette.Accent,2) {StartCap=LineCap.Round,EndCap=LineCap.Round})g.DrawArc(pen,ring,-90,i==0?270:180);
                    CompactRenderer.Fill(g,new RectangleF(rect.X+22,y+2,27,2),palette.Foreground,1);
                    CompactRenderer.Fill(g,new RectangleF(rect.X+22,y+7,19,2),palette.Muted,1);
                }else{
                    CompactRenderer.Fill(g,new RectangleF(rect.X+5,y,6,6),palette.Muted,2);
                    CompactRenderer.Fill(g,new RectangleF(rect.X+15,y+1,21,2),palette.Foreground,1);
                    CompactRenderer.Fill(g,new RectangleF(rect.X+42,y+1,8,2),palette.Muted,1);
                    CompactRenderer.Fill(g,new RectangleF(rect.X+5,y+9,46,3),palette.Track,1);
                    CompactRenderer.Fill(g,new RectangleF(rect.X+5,y+9,i==0?34:23,3),palette.Accent,1);
                }
            }
        }
        internal static void Paint(Graphics g,TrayContext owner,PopupNavigation nav,List<PopupControl> controls,bool dark,int hover,int pressed,int focus) {
            Size size=SizeFor(controls);var palette=ThemePalette.Current(dark);var fg=palette.Foreground;var muted=palette.Muted;var blue=palette.Accent;var track=palette.Track;
            g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            VisualDesign.DrawSurface(g,new RectangleF(.5f,.5f,size.Width-1,size.Height-1),dark);
            var card=new RectangleF(.5f,.5f,size.Width-1,size.Height-1);
            var feedbackState=new PanelFeedback {HoverAction=hover,PressedAction=pressed,KeyboardFocus=focus};
            bool backActive=hover==6||pressed==6||focus==6;
            int backTop=VisualDesign.LargeFont?7:5;
            InteractionLayout.Paint(g,card,new RectangleF(8,backTop,34,34),6,feedbackState,dark,false,delegate{VisualDesign.DrawSymbol(g,"back",new RectangleF(17,backTop+9,16,16),VisualDesign.HighContrast&&backActive?palette.SelectedForeground:muted);});
            bool hasHeaderAction=nav.Page==PopupPage.VolumeMixer||(nav.Page==PopupPage.Audio&&nav.AudioDeviceKey==null);
            if(hasHeaderAction) {
                int hdrId=nav.Page==PopupPage.VolumeMixer?VolumeMixerRefreshId:VolumeMixerEntryId;
                string hdrIcon=nav.Page==PopupPage.VolumeMixer?"refresh":"mixer";
                var hdrRect=new RectangleF(size.Width-42,backTop,34,34);
                bool hdrActive=hover==hdrId||pressed==hdrId||focus==hdrId;
                InteractionLayout.Paint(g,card,hdrRect,hdrId,feedbackState,dark,false,delegate{VisualDesign.DrawSymbol(g,hdrIcon,new RectangleF(hdrRect.X+9,hdrRect.Y+9,16,16),VisualDesign.HighContrast&&hdrActive?palette.SelectedForeground:muted);});
            }
            VisualDesign.DrawLabel(g,Title(nav),new RectangleF(45,VisualDesign.LargeFont?10:9,size.Width-(hasHeaderAction?96:60),VisualDesign.LargeFont?28:26),VisualDesign.HeadingFontSize,true,fg,StringAlignment.Near);
            foreach(var row in controls) {
                if(row.Id==6||row.Id==VolumeMixerRefreshId||(nav.Page==PopupPage.Audio&&row.Id==VolumeMixerEntryId)||(row.Id>=SessionMuteIdBase&&row.Id<SessionMuteIdBase+64))continue;
                if(row.Section){VisualDesign.DrawLabel(g,row.Text,new RectangleF(row.Rect.X+6,row.Rect.Y+SectionTopGap,row.Rect.Width-12,row.Rect.Height-SectionTopGap),VisualDesign.SubtitleFontSize,false,muted,StringAlignment.Near);continue;}
                var rect=row.Rect;bool highlighted=row.Id>=0&&(row.Id==hover||row.Id==focus||row.Id==pressed),themeChoice=!String.IsNullOrEmpty(row.PaletteKey);
                if(!themeChoice&&row.Selected)CompactRenderer.Fill(g,rect,palette.Selected,VisualDesign.SelectionRadius);
                InteractionLayout.Paint(g,card,rect,row.Id,row.Enabled&&!row.Information&&row.Id>=0?feedbackState:null,dark,row.Selected,delegate{
                Color color=row.Enabled?fg:muted;float x=rect.X+6;
                Color detailColor=muted;
                if(row.Enabled&&themeChoice&&row.Selected)color=blue;
                else if(row.Enabled&&(row.Selected||VisualDesign.HighContrast&&highlighted)&&!themeChoice){color=palette.SelectedForeground;detailColor=color;}
                if(!String.IsNullOrEmpty(row.Icon)){
                    bool titleAligned=!String.IsNullOrEmpty(row.Detail)&&!row.Slider&&!row.Toggle&&!row.WrapText&&!themeChoice;
                    float iconY=titleAligned?rect.Y+(VisualDesign.LargeFont?5:4):rect.Y+(float)Math.Floor((rect.Height-16)/2);
                    if(row.Icon=="update"){using(var brush=new SolidBrush(owner.UpdateDotColor))g.FillEllipse(brush,x+4,iconY+4,8,8);}
                    else VisualDesign.DrawSymbol(g,row.Icon,new RectangleF(x,iconY,16,16),detailColor);x+=24;
                }
                if(themeChoice) {
                    if(!VisualDesign.HighContrast) {
                        var swatch=ThemePalette.For(row.PaletteKey,dark);float y=rect.Y+(float)Math.Floor((rect.Height-18)/2);
                        using(var shape=VisualDesign.RoundRect(x,y,30,18,6)) {
                            using(var brush=new SolidBrush(swatch.Card))g.FillPath(brush,shape);
                            using(var pen=new Pen(swatch.Border,1))g.DrawPath(pen,shape);
                        }
                        using(var brush=new SolidBrush(swatch.Accent))g.FillEllipse(brush,x+18,y+5,8,8);
                        InteractionLayout.Include(new RectangleF(x-.5f,y-.5f,31,19));
                    }
                    x+=38;
                }
                if(row.Slider&&!String.IsNullOrEmpty(row.SessionKey)) {
                    int idx=row.Id-SessionSliderIdBase;
                    int muteId=SessionMuteIdBase+idx;
                    bool mutedState=row.SessionMuted;
                    Color lowRed=ThemePalette.LevelColor(10,dark);
                    var muteRect=AppSessionMuteRect(rect);
                    bool muteHot=hover==muteId||pressed==muteId||focus==muteId;
                    InteractionLayout.Include(muteRect);
                    if(!InteractionLayout.Measuring) {
                        bool mutePressed=pressed==muteId;
                        Color tileBg=mutedState
                            ?(VisualDesign.HighContrast?palette.Selected:Color.FromArgb(dark?(mutePressed?84:muteHot?66:48):(mutePressed?58:muteHot?44:30),lowRed))
                            :(muteHot&&!VisualDesign.HighContrast?palette.Interaction(mutePressed):Color.FromArgb(dark?24:16,palette.Foreground));
                        CompactRenderer.Fill(g,muteRect,tileBg,7f);
                        if(focus==muteId)CompactRenderer.FocusRing(g,muteRect,blue,7f,1.5f);
                        else if(muteHot)CompactRenderer.Outline(g,muteRect,VisualDesign.HighContrast?blue:Color.FromArgb(dark?110:85,mutedState?lowRed:blue),1f);
                        var appIcon=AppSessionIconCache.Get16(row.SessionExePath);
                        var iconRect=VisualDesign.CenteredRect(muteRect,16,16);
                        if(appIcon!=null&&!mutedState) {
                            g.DrawImage(appIcon,iconRect);
                        }else if(appIcon!=null&&mutedState) {
                            g.DrawImage(appIcon,iconRect);
                            using(var wash=new SolidBrush(Color.FromArgb(145,palette.Card)))g.FillRectangle(wash,iconRect);
                            using(var slashPen=new Pen(lowRed,1.8f) {StartCap=LineCap.Round,EndCap=LineCap.Round})g.DrawLine(slashPen,iconRect.Left+1,iconRect.Top+1,iconRect.Right-1,iconRect.Bottom-1);
                        }else {
                            VisualDesign.DrawSymbol(g,mutedState?"speaker-off":"speaker",iconRect,mutedState?lowRed:(row.Enabled?fg:muted));
                        }
                    }
                    int val=Math.Max(0,Math.Min(100,row.SessionVolumePercent>=0?row.SessionVolumePercent:0));
                    int valueWidth=VisualDesign.LargeFont?52:44,sliderLabelHeight=VisualDesign.LargeFont?24:22;
                    float titleLeft=rect.X+42;
                    float availTitle=Math.Max(40,rect.Right-titleLeft-valueWidth-10);
                    string countBadge=row.SessionCount>1?"×"+row.SessionCount:null;
                    float badgeW=countBadge==null?0:(countBadge.Length<=2?(VisualDesign.LargeFont?24f:21f):(VisualDesign.LargeFont?32f:27f));
                    float badgeGap=5f;
                    float titleMaxW=countBadge==null?availTitle:Math.Max(32,availTitle-badgeW-badgeGap-2f);
                    var titleRect=new RectangleF(titleLeft,rect.Y+4,titleMaxW,sliderLabelHeight);
                    VisualDesign.DrawLabel(g,row.Text,titleRect,VisualDesign.DeviceNameFontSize,false,mutedState?muted:color,StringAlignment.Near);
                    if(countBadge!=null) {
                        float measuredTextW=CompactRenderer.MeasureSingleLineWidth(g,row.Text,VisualDesign.DeviceNameFontSize,false);
                        float effectiveTextW=Math.Min(titleMaxW,measuredTextW);
                        float badgeH=VisualDesign.LargeFont?16f:15f;
                        float badgeX=(float)Math.Ceiling(titleLeft+effectiveTextW+badgeGap);
                        var badgeRect=new RectangleF(badgeX,rect.Y+4+(float)Math.Round((sliderLabelHeight-badgeH)/2f),badgeW,badgeH);
                        InteractionLayout.Include(badgeRect);
                        if(!InteractionLayout.Measuring) {
                            Color badgeBg=VisualDesign.HighContrast?palette.Card:Color.FromArgb(dark?30:20,palette.Foreground);
                            CompactRenderer.Fill(g,badgeRect,badgeBg,4f);
                            if(VisualDesign.HighContrast)CompactRenderer.Outline(g,badgeRect,palette.Border,1f);
                            VisualDesign.DrawLabel(g,countBadge,badgeRect,VisualDesign.LargeFont?11f:10f,false,mutedState?muted:detailColor,StringAlignment.Center);
                        }
                    }
                    VisualDesign.DrawLabel(g,mutedState?"已静音":val+"%",new RectangleF(rect.Right-(valueWidth+8),rect.Y+4,valueWidth,sliderLabelHeight),VisualDesign.SubtitleFontSize,mutedState,mutedState?lowRed:detailColor,StringAlignment.Far);
                    var meter=AppSessionTrack(rect);
                    Color fillCol=!row.Enabled||mutedState?muted:blue;
                    CompactRenderer.DrawVolumeTrack(g,meter,dark,mutedState?0f:(val/100f),0,fillCol);
                    float fill=meter.Width*val/100f;
                    float diameter=row.Id==hover||row.Id==pressed?14:12;
                    var knob=new RectangleF(meter.X+fill-diameter/2,meter.Y+meter.Height/2-diameter/2,diameter,diameter);
                    var ink=knob;ink.Inflate(.5f,.5f);InteractionLayout.Include(ink);
                    using(var brush=new SolidBrush(mutedState?palette.Card:palette.Knob))g.FillEllipse(brush,knob);
                    using(var pen=new Pen(fillCol,1.1f))g.DrawEllipse(pen,knob);
                }else if(row.ActionKey=="mixer:empty") {
                    if(!InteractionLayout.Measuring) {
                        var iconRect=new RectangleF(rect.X+(float)Math.Round((rect.Width-20)/2f),rect.Y+10,20,20);
                        VisualDesign.DrawSymbol(g,"mixer",iconRect,VisualDesign.HighContrast?muted:palette.Tertiary);
                        float line1Y=rect.Y+(VisualDesign.LargeFont?36:34);
                        float line2Y=rect.Y+(VisualDesign.LargeFont?60:54);
                        VisualDesign.DrawLabel(g,row.Text,new RectangleF(rect.X+8,line1Y,rect.Width-16,VisualDesign.LargeFont?22:19),VisualDesign.DeviceNameFontSize,false,muted,StringAlignment.Center);
                        if(!String.IsNullOrEmpty(row.Detail))VisualDesign.DrawLabel(g,row.Detail,new RectangleF(rect.X+4,line2Y,rect.Width-8,VisualDesign.LargeFont?20:18),VisualDesign.SubtitleFontSize,false,VisualDesign.HighContrast?muted:palette.Tertiary,StringAlignment.Center);
                    }
                }else if(row.Slider) {
                    int? actual=owner.Audio==null?null:owner.Audio.OutputVolumePercent;
                    int? value=nav.VolumePreview>=0?(int?)nav.VolumePreview:owner.DesiredVolume??actual;
                    int valueWidth=VisualDesign.LargeFont?48:40,sliderLabelHeight=VisualDesign.LargeFont?26:23;
                    string masterTitle=nav.VolumePreview>=0||owner.DesiredVolume.HasValue?"系统音量 · 待应用":(nav.Page==PopupPage.VolumeMixer&&!String.IsNullOrEmpty(row.Detail)&&row.Detail!="未检测到系统输出"?"系统音量 · "+row.Detail:"系统输出音量");
                    VisualDesign.DrawLabel(g,masterTitle,new RectangleF(x,rect.Y+1,rect.Width-valueWidth-16,sliderLabelHeight),VisualDesign.DeviceNameFontSize,false,color,StringAlignment.Near);
                    VisualDesign.DrawLabel(g,value.HasValue?value+"%":"--",new RectangleF(rect.Right-(valueWidth+8),rect.Y+1,valueWidth,sliderLabelHeight),VisualDesign.SubtitleFontSize,false,detailColor,StringAlignment.Far);
                    var meter=VolumeTrack(rect);CompactRenderer.DrawVolumeTrack(g,meter,dark,value.GetValueOrDefault()/100f,0,row.Enabled?blue:muted);
                    float fill=value.HasValue?meter.Width*value.Value/100f:0;
                    if(value.HasValue) {
                        float diameter=row.Id==hover||row.Id==pressed?14:12;
                        var knob=new RectangleF(meter.X+fill-diameter/2,meter.Y+meter.Height/2-diameter/2,diameter,diameter);
                        var ink=knob;ink.Inflate(.5f,.5f);InteractionLayout.Include(ink);
                        using(var brush=new SolidBrush(palette.Knob))g.FillEllipse(brush,knob);
                        using(var pen=new Pen(blue,1))g.DrawEllipse(pen,knob);
                    }
                }else if(row.Toggle) {
                    if(!String.IsNullOrEmpty(row.Detail)){
                        int titleHeight=VisualDesign.LargeFont?24:22;
                        float textWidth=Math.Max(40,rect.Right-43-x);
                        VisualDesign.DrawLabel(g,row.Text,new RectangleF(x,rect.Y+4,textWidth,titleHeight),VisualDesign.DeviceNameFontSize,false,color,StringAlignment.Near);
                        CompactRenderer.DrawWrappedLabel(g,row.Detail,new RectangleF(x,rect.Y+4+titleHeight,textWidth,Math.Max(14,rect.Bottom-4-(rect.Y+4+titleHeight))),VisualDesign.SubtitleFontSize,detailColor);
                    }else VisualDesign.DrawLabel(g,row.Text,new RectangleF(x,rect.Y,rect.Width-51,rect.Height),VisualDesign.DeviceNameFontSize,false,color,StringAlignment.Near);
                    DrawToggle(g,rect,row.Checked,row.Enabled,dark,row.Id==102);
                }else if(row.WrapText) {
                    CompactRenderer.DrawWrappedLabel(g,WrappedText(row),new RectangleF(x,rect.Y+6,rect.Right-x-23,rect.Height-12),VisualDesign.DeviceNameFontSize,color);
                }else {
                    int titleHeight=VisualDesign.LargeFont?24:22,detailStep=VisualDesign.LargeFont?20:18;
                    float maxTitleWidth=VisualDesign.LargeFont?128:105,valueReserve=VisualDesign.LargeFont?102:90;
                    float textWidth=String.IsNullOrEmpty(row.Value)?rect.Right-x-23:row.ActionKey=="family:enable"?Math.Max(maxTitleWidth,rect.Right-x-(VisualDesign.LargeFont?92:80)):row.Information&&row.Text=="适配验证"?(VisualDesign.LargeFont?70f:60f):Math.Min(maxTitleWidth,rect.Right-x-valueReserve);
                    if(!String.IsNullOrEmpty(row.LayoutKey))textWidth=LayoutPreviewRect(rect).Left-x-10;
                    VisualDesign.DrawLabel(g,row.Text,new RectangleF(x,rect.Y+(String.IsNullOrEmpty(row.Detail)?0:1),textWidth,String.IsNullOrEmpty(row.Detail)?rect.Height:titleHeight),VisualDesign.DeviceNameFontSize,row.Id==ConfirmStopReadingId&&row.Enabled,(row.Id==204||row.Id==ConfirmStopReadingId&&row.Enabled)&&!(VisualDesign.HighContrast&&highlighted)?ThemePalette.LevelColor(10,dark):color,StringAlignment.Near);
                    if(!String.IsNullOrEmpty(row.Detail)){var lines=row.Detail.Split('\n');for(int i=0;i<lines.Length;i++)VisualDesign.DrawLabel(g,lines[i],new RectangleF(x,rect.Y+titleHeight+detailStep*i,rect.Right-x-(row.Id==217?12:24),detailStep),VisualDesign.SubtitleFontSize,false,detailColor,StringAlignment.Near);}
                    if(!String.IsNullOrEmpty(row.Value))VisualDesign.DrawLabel(g,row.Value,new RectangleF(x+textWidth,rect.Y,rect.Right-x-textWidth-(row.Information&&row.Text=="适配验证"?10:19),rect.Height),VisualDesign.SubtitleFontSize,false,detailColor,StringAlignment.Far);
                    if(!String.IsNullOrEmpty(row.LayoutKey))PaintLayoutPreview(g,row.LayoutKey,LayoutPreviewRect(rect),dark);
                    if(row.Selected)VisualDesign.DrawSymbol(g,"check",new RectangleF(rect.Right-22,rect.Y+(float)Math.Floor((rect.Height-14)/2),14,14),themeChoice?blue:palette.SelectedForeground);
                    else if(row.Id==2||row.Id==3||row.Id>=200&&row.Id<=203||row.Id==206||row.Id==207||row.Id==VolumeMixerEntryId||row.Id==ControlCenterEntryId||row.Id==DesktopPlacementEntryId||row.Id==210||row.Id==211||row.Id==213||row.Id==216||row.Id>=220&&row.Id<=224||row.Id==228||row.Id==229||row.Id>=230&&row.Id<=232||row.Id==StoppedDevicesEntryId||row.Id==StopReadingEntryId||row.Id==7||row.Id==8||row.Id>=1000&&row.ActionKey!="tray:member"&&row.ActionKey!="tray:group-pin"&&row.ActionKey!="family:enable"||row.ActionKey=="tray:group"||row.ActionKey=="tray:rename"||row.ActionKey=="tray:rules"||row.ActionKey=="tray:style"||row.ActionKey=="tray:members")VisualDesign.DrawSymbol(g,row.Id==7?"back":"chevron",new RectangleF(rect.Right-18,rect.Y+(float)Math.Floor((rect.Height-12)/2),12,12),detailColor);
                }
                });
            }
            string notice=nav.Notice;
            var feedback=owner.GetFeedback();bool failure=false;
            if(String.IsNullOrEmpty(notice)&&(nav.Page==PopupPage.Audio||nav.Page==PopupPage.VolumeMixer)&&!String.IsNullOrEmpty(feedback.AudioFailure)){notice=feedback.AudioFailure;failure=true;}
            if(String.IsNullOrEmpty(notice)&&nav.Page==PopupPage.VolumeMixer&&!String.IsNullOrEmpty(feedback.SessionNotice))notice=feedback.SessionNotice;
            if(String.IsNullOrEmpty(notice)&&nav.Page==PopupPage.Audio&&feedback.ShowPendingHints&&(!String.IsNullOrEmpty(feedback.PendingOutput)||feedback.MicrophonePending))notice="等待Windows确认…";
            bool hasMixerSessions=nav.Page==PopupPage.VolumeMixer&&controls.Exists(delegate(PopupControl c){return c.Slider&&!String.IsNullOrEmpty(c.SessionKey);});
            if(String.IsNullOrEmpty(notice))notice=nav.Page==PopupPage.Bindings||nav.Page==PopupPage.PickBinding?"绑定只改变按钮目标，不切换当前音源":nav.Page==PopupPage.Audio?"静音状态来自Windows麦克风端点":nav.Page==PopupPage.VolumeMixer?(hasMixerSessions?"仅显示发声应用 · 点左侧图标静音":""):"";
            VisualDesign.DrawLabel(g,notice,new RectangleF(13,size.Height-(VisualDesign.LargeFont?28:25),size.Width-26,VisualDesign.LargeFont?22:20),VisualDesign.SubtitleFontSize,false,failure?ThemePalette.LevelColor(10,dark):muted,StringAlignment.Near);
        }
    }
}
