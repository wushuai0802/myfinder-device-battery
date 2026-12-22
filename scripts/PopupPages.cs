using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using AtkBattery;

namespace AtkBatteryTray {
    // Pure quick-action tray popup (<= 6 pages): battery overview, DPI switching, audio/volume mixer, and Control Center entry.
    // All settings, multi-tray groups, device management, bindings and diagnostics are unified in ControlCenterForm.
    internal enum PopupPage { Main, More, Audio, VolumeMixer }

    internal sealed class PopupControl {
        public int Id;
        public int DpiValue;
        public int StageIndex=-1;
        public int PageOffset=-1;
        public RectangleF Rect;
        public RectangleF? Viewport;
        public RectangleF VisibleRect {get{if(!Viewport.HasValue)return Rect;var visible=RectangleF.Intersect(Rect,Viewport.Value);return visible.Width>0&&visible.Height>0?visible:RectangleF.Empty;}}
        public string Text,Value,Detail,Icon,EndpointId,DeviceKey,ActionKey,TargetToken,PaletteKey,LayoutKey,AccessibleName;
        public string GroupKey,SessionKey,SessionExePath,SessionRoutedEndpointId,SessionRouteLabel;
        public bool Enabled=true,Selected,Toggle,Checked,Information,Slider,Busy,WrapText,Section,SessionMuted;
        public int SessionVolumePercent=-1,SessionCount=1;
        public string StableKey {get {
            string action=ActionKey;
            if(DpiValue>0)action="wireless-dpi:"+DpiValue+":"+(TargetToken??"");
            if(String.IsNullOrEmpty(action))action=Id>=2000&&Id<3000?"refresh":Id>=1000&&Id<2000?"details":"action:"+Id;
            return (GroupKey==null?"":GroupKey+"|")+(DeviceKey??"global")+"|"+action;
        }}
    }

    internal sealed class PopupNavigation {
        internal PopupPage Page=PopupPage.Main;
        internal string Notice="";
        internal int Offset,VolumePreview=-1,VisibleChoices=7;
        internal string SessionVolumePreviewKey;
        internal int SessionVolumePreviewValue=-1;
        internal int MaximumHeight;
        internal int DeviceScroll;
        internal string ReturnedFocusKey;
        internal string AudioDeviceKey,AudioDeviceName;
        readonly Stack<ReturnPoint> history=new Stack<ReturnPoint>();
        sealed class ReturnPoint {internal PopupPage Page;internal int Focus,Offset;internal string FocusKey,AudioDeviceKey,AudioDeviceName;}
        internal void Reset(){history.Clear();Page=PopupPage.Main;Offset=0;VolumePreview=-1;SessionVolumePreviewKey=null;SessionVolumePreviewValue=-1;Notice="";DeviceScroll=0;ReturnedFocusKey=null;AudioDeviceKey=null;AudioDeviceName=null;}
        internal void Go(PopupPage page,int focus,string stableFocus=null) {
            if(page==Page)return;
            history.Push(new ReturnPoint {Page=Page,Focus=focus,Offset=Offset,FocusKey=stableFocus,AudioDeviceKey=AudioDeviceKey,AudioDeviceName=AudioDeviceName});
            Page=page;Offset=0;SessionVolumePreviewKey=null;SessionVolumePreviewValue=-1;Notice="";
        }
        internal int Back() {
            Notice="";VolumePreview=-1;SessionVolumePreviewKey=null;SessionVolumePreviewValue=-1;
            if(history.Count==0){Page=PopupPage.Main;ReturnedFocusKey=null;return 1;}
            var value=history.Pop();Page=value.Page;Offset=value.Offset;ReturnedFocusKey=value.FocusKey;AudioDeviceKey=value.AudioDeviceKey;AudioDeviceName=value.AudioDeviceName;return value.Focus;
        }
    }

    internal static class PopupPages {
        internal const int VolumeMixerEntryId=242,VolumeMixerRefreshId=243,SessionSliderIdBase=400,SessionMuteIdBase=500,SessionRouteIdBase=600,InputDeviceIdBase=700;
        internal const int ShowcaseOutputIdBase=800,ShowcaseMicMuteIdBase=840,ShowcaseInputDefaultIdBase=880,ShowcaseActionIdBase=920;
        internal const int ControlCenterEntryId=208,DesktopPlacementEntryId=209;
        internal const int DismissReaderNotice=263,SupporterBannerActionId=264;
        internal static Color Foreground(bool dark){return ThemePalette.Current(dark).Foreground;}
        internal static Color Muted(bool dark){return ThemePalette.Current(dark).Muted;}
        internal static Color Track(bool dark){return ThemePalette.Current(dark).Track;}
        internal static Color Blue(bool dark){return ThemePalette.Current(dark).Accent;}
        internal static Color SelectedForeground(bool dark){return ThemePalette.Current(dark).SelectedForeground;}
        internal static bool? ReducedOverride;
        internal static bool Reduced {get{if(ReducedOverride.HasValue)return ReducedOverride.Value;var s=DeviceSettings.Current;return (s!=null&&s.ReducedMotion)||!System.Windows.Forms.SystemInformation.IsMenuAnimationEnabled;}}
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
            if(active>=2)return taskbar?Localization.T("popup.placement.desktop_and_taskbar","桌面与任务栏"):Localization.T("popup.placement.multi","多处常驻");
            if(widget)return Localization.T("popup.placement.widget","桌面小组件");
            if(taskbar)return Localization.T("popup.placement.taskbar","任务栏电量");
            if(plugin)return Localization.T("popup.placement.plugin","桌面插件");
            return shortPrompt?Localization.T("popup.placement.devices_settings","设备与设置"):Localization.T("popup.placement.off","未开启");
        }

        internal static List<PopupControl> Build(TrayContext owner,PopupNavigation nav,bool headset,WirelessLayout wireless=null) {
            var rows=new List<PopupControl>();var pref=DeviceSettings.Current;var audio=nav.AudioDeviceKey!=null&&!owner.AudioControlsAvailable?null:owner.Audio;
            if(nav.Page==PopupPage.Main&&(owner.UseWirelessLayout||VisualDesign.GridLayout))return WithIdentity(BuildWireless(owner,wireless??WirelessLayout.Build(owner,nav.DeviceScroll,520,false,0,true),nav),nav,owner);
            if(nav.Page==PopupPage.Main) {
                var dpi=owner.Dpi;
                var audioCard=VisualDesign.AudioCardFor(owner.Headset,audio);bool secondCard=headset||audioCard!=null;
                string mouseTitle=owner.EffectiveNativeMouseName(pref);
                rows.Add(new PopupControl {Id=2,Rect=VisualDesign.MouseNameRect,Text=mouseTitle});
                if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=4,Rect=VisualDesign.MouseMeterRect,Text=UiState.Mouse(owner.Current,owner.LastGood,owner.ClockNow,owner.NativeMouseLastInputUtc).Tooltip+"，点击刷新"});
                if(pref!=null&&pref.DpiControlEnabled&&dpi!=null&&dpi.Stages!=null) {
                    int stageCount=Math.Min(dpi.Stages.Count,8);
                    for(int i=0;i<stageCount;i++) {
                        var stage=dpi.Stages[i];if(stage==null)continue;
                        var hit=VisualDesign.StageRect(i,stageCount);
                        rows.Add(new PopupControl {Id=10+i,Rect=hit,Text=stage.XDpi+" DPI"});
                    }
                }
                if(secondCard) {
                    if(audioCard!=null)rows.Add(new PopupControl {Id=200,Rect=VisualDesign.AudioHeaderHitRect(VisualDesign.MouseCardHeight(dpi)+VisualDesign.DeviceGap),Text=Localization.T("popup.more.audio","音源与麦克风"),Value=audioCard.Subtitle,DeviceKey="native:audio"});
                    else {
                        rows.Add(new PopupControl {Id=3,Rect=VisualDesign.HeadsetNameRectFor(dpi),Text=pref!=null?pref.HeadsetAlias:null});
                        if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=5,Rect=VisualDesign.HeadsetMeterRectFor(dpi),Text=UiState.Headset(owner.Headset,owner.ClockNow).Tooltip+"，点击刷新"});
                    }
                    rows.Add(new PopupControl {Id=100,Rect=VisualDesign.SpeakerOutputRectFor(dpi),Text="输出到："+(audio==null?"未连接":audio.SpeakerName),Enabled=audio!=null&&audio.SpeakerAvailable});
                    rows.Add(new PopupControl {Id=101,Rect=VisualDesign.HeadsetOutputRectFor(dpi),Text="输出到："+(audio==null?"未连接":audio.HeadsetName),Enabled=audio!=null&&audio.HeadsetAvailable});
                    rows.Add(new PopupControl {Id=102,Rect=VisualDesign.MicrophoneMuteRectFor(dpi),Text="Windows麦克风："+(audio==null?"未连接":audio.MicrophoneName),Enabled=audio!=null&&audio.MicrophoneAvailable&&audio.MicrophoneMuted.HasValue});
                    QualifyAudioCard(rows,audioCard);
                }
                var feedback=owner.GetFeedback();
                rows.Insert(0,new PopupControl {Id=0,Rect=VisualDesign.RefreshRectFor(secondCard,dpi),Text=feedback.DpiFailure??feedback.AudioFailure??Localization.T("popup.refresh_all","立即同步全部设备")});
                rows.Insert(1,new PopupControl {Id=1,Rect=VisualDesign.MoreRectFor(secondCard,dpi),Text=Localization.T("popup.more_options","更多选项")});
                if(pref==null||!pref.HideMainPanelVolume)AddMainVolume(rows,owner,nav,VisualDesign.SystemVolumeRectFor(secondCard,dpi),pref!=null&&pref.VolumeCollapsed);
                return WithIdentity(rows,nav,owner);
            }
            if(nav.Page==PopupPage.More) {
                if(owner.UpdateAvailable)rows.Add(Row(260,owner.UpdateStatus,null,"update"));
                rows.Add(Row(ControlCenterEntryId,Localization.T("popup.more.open_cc","打开控制中心"),PlacementSummary(pref,true),"window"));
                rows.Add(Row(200,Localization.T("popup.more.audio","音源与麦克风"),null,"speaker"));
                var mixer=Row(VolumeMixerEntryId,Localization.T("popup.mixer.entry","应用音量混音器"),null,"mixer");
                mixer.Enabled=owner.AudioScopeDeviceId==null&&owner.AudioControlsAvailable;
                mixer.ActionKey="volume:mixer";
                rows.Add(mixer);
                rows.Add(Row(201,Localization.T("popup.more.appearance_settings","外观与设置"),null,"settings"));
                rows.Add(Row(202,Localization.T("popup.more.diagnostics","诊断与反馈"),null,"info"));
                rows.Add(Row(204,Localization.T("popup.more.exit","退出"),null,"power"));
            }else if(nav.Page==PopupPage.Audio) {
                if(nav.AudioDeviceKey!=null)rows.Add(Info(Localization.T("popup.audio.target","控制对象"),nav.AudioDeviceName??"此耳机"));
                rows.Add(Info(Localization.T("popup.audio.current_output","当前系统输出"),OutputName(audio)));
                var a=Row(100,Localization.T("popup.audio.speaker","扬声器"),null,"speaker");a.Detail=audio==null?Localization.T("popup.audio.not_detected","未检测到"):audio.SpeakerAvailable?audio.SpeakerName:Localization.T("popup.audio.bind_speaker_hint","请到控制中心音频设置绑定扬声器端点");a.Enabled=audio!=null&&audio.SpeakerAvailable;a.Selected=audio!=null&&audio.ActiveOutput=="speaker";rows.Add(a);
                a=Row(101,Localization.T("popup.audio.headset","耳机"),null,"headset");a.Detail=audio==null?Localization.T("popup.audio.not_detected","未检测到"):audio.HeadsetName;a.Enabled=audio!=null&&audio.HeadsetAvailable;a.Selected=audio!=null&&audio.ActiveOutput=="headset";rows.Add(a);
                a=Row(240,Localization.T("popup.volume.master","系统输出音量"));a.Slider=true;a.Enabled=audio!=null&&audio.OutputVolumePercent.HasValue&&!String.IsNullOrEmpty(audio.VolumeEndpointId);a.Value=a.Enabled?(nav.VolumePreview>=0?nav.VolumePreview:owner.DesiredVolume??audio.OutputVolumePercent.Value)+"%":Localization.T("popup.volume.unavailable","不可用");rows.Add(a);
                a=Toggle(102,Localization.T("popup.audio.mic_mute","Windows麦克风静音"),audio!=null&&audio.MicrophoneMuted==true);a.Enabled=audio!=null&&audio.MicrophoneAvailable&&audio.MicrophoneMuted.HasValue;rows.Add(a);
                var captureDevs=AudioControl.ActiveCaptureDevices(audio);
                if(captureDevs!=null&&captureDevs.Length>0) {
                    string currentInputId=AudioControl.CurrentInputId(audio);
                    string pendingInputId=owner.PendingAudioInput;
                    rows.Add(Section(Localization.T("popup.audio.inputs_section","音频输入（麦克风）")));
                    int inputLimit=Math.Min(captureDevs.Length,16);
                    for(int i=0;i<inputLimit;i++) {
                        var cap=captureDevs[i];
                        if(cap==null)continue;
                        bool isCurrent=AudioControl.SameId(currentInputId,cap.Id);
                        bool isPending=!String.IsNullOrEmpty(pendingInputId)&&AudioControl.SameId(pendingInputId,cap.Id);
                        var inp=Row(InputDeviceIdBase+i,String.IsNullOrWhiteSpace(cap.Name)?Localization.T("popup.audio.mic_fallback","麦克风"):cap.Name,isPending?Localization.T("popup.audio.switching","切换中…"):(isCurrent?Localization.T("popup.audio.current_default","当前默认"):Localization.T("popup.audio.switch","切换")),"mic");
                        inp.Selected=isCurrent;
                        inp.Busy=isPending;
                        inp.Enabled=owner.AudioControlsAvailable&&audio!=null;
                        inp.EndpointId=cap.Id;
                        inp.ActionKey="audio:input:"+cap.Id;
                        rows.Add(inp);
                    }
                }
                rows.Add(Row(203,Localization.T("popup.audio.change_bindings","在控制中心更换按钮绑定"),null,"settings"));
                bool audioCardHidden=pref!=null&&pref.HiddenDeviceIds!=null&&pref.HiddenDeviceIds.Contains("native:audio");
                if(nav.AudioDeviceKey==null&&(audioCardHidden||(!VisualDesign.ShouldShowHeadset(owner.Headset)&&UiState.AudioCard(owner.Audio,pref,owner.Headset,owner.WirelessDevices)!=null))){
                    var showAudioCard=Toggle(252,Localization.T("popup.audio.show_card","在主界面显示耳机卡片"),!audioCardHidden);
                    showAudioCard.DeviceKey="native:audio";
                    rows.Add(showAudioCard);
                }
            }else if(nav.Page==PopupPage.VolumeMixer) {
                var master=Row(240,Localization.T("popup.volume.master","系统输出音量"));
                master.Slider=true;
                master.Detail=OutputName(audio);
                master.Enabled=owner.AudioControlsAvailable&&audio!=null&&audio.OutputVolumePercent.HasValue&&!String.IsNullOrEmpty(audio.VolumeEndpointId);
                master.Value=master.Enabled?(nav.VolumePreview>=0?nav.VolumePreview:owner.DesiredVolume??audio.OutputVolumePercent.Value)+"%":Localization.T("popup.volume.unavailable","不可用");
                rows.Add(master);

                var sessions=audio!=null&&audio.AppSessions!=null?audio.AppSessions:new AudioAppSession[0];
                var renderDevices=AppAudioPolicy.ActiveRenderDevices(audio);
                int activeCount=sessions.Length;
                rows.Add(Section(activeCount>0?Localization.Format("popup.mixer.active_section_count","正在发声的应用 ({0})",activeCount):Localization.T("popup.mixer.active_section","正在发声的应用")));
                if(audio==null||!audio.AppSessionsLoaded) {
                    rows.Add(Info(Localization.T("popup.mixer.loading","正在读取正在发声的应用…"),null));
                }else if(activeCount==0) {
                    var emptyInfo=Info(Localization.T("popup.mixer.empty_title","当前暂无正在发声的应用"),null);
                    emptyInfo.Detail=Localization.T("popup.mixer.empty_detail","播放音频后点右上角刷新即可调节");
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
                        bool showRoutePill=(renderDevices!=null&&renderDevices.Length>=2)||!String.IsNullOrEmpty(s.RoutedEndpointId);
                        string routeEpId=String.IsNullOrWhiteSpace(s.RoutedEndpointId)?null:s.RoutedEndpointId.Trim();
                        string routeLabel=showRoutePill?(routeEpId==null?Localization.T("popup.mixer.default_route","默认"):AppAudioPolicy.ShortEndpointLabel(s.EndpointName,routeEpId,audio)):null;
                        string detailText=s.SessionCount>1?Localization.Format("popup.mixer.merged_sessions","已合并 {0} 个音频会话",s.SessionCount):null;
                        if(!String.IsNullOrEmpty(routeEpId)) {
                            string routedTip=Localization.Format("popup.mixer.routed_prefix","独立输出：{0}",String.IsNullOrEmpty(s.EndpointName)?routeLabel:s.EndpointName);
                            detailText=String.IsNullOrEmpty(detailText)?routedTip:(routedTip+"\n"+detailText);
                        }
                        var appRow=new PopupControl {
                            Id=SessionSliderIdBase+i,
                            Text=String.IsNullOrWhiteSpace(s.DisplayName)?Localization.T("popup.mixer.unknown_app","未知应用"):s.DisplayName,
                            Value=displayMuted?Localization.T("popup.mixer.muted","已静音"):displayVol+"%",
                            Detail=detailText,
                            Slider=true,
                            Enabled=owner.AudioControlsAvailable&&!String.IsNullOrEmpty(s.EndpointId),
                            EndpointId=s.EndpointId,
                            SessionKey=s.Key,
                            SessionExePath=s.ExecutablePath,
                            SessionRoutedEndpointId=routeEpId,
                            SessionRouteLabel=routeLabel,
                            SessionMuted=displayMuted,
                            SessionVolumePercent=displayVol,
                            SessionCount=Math.Max(1,s.SessionCount),
                            ActionKey="session:volume:"+s.Key
                        };
                        rows.Add(appRow);
                    }
                }
            }

            int visible=nav.Page==PopupPage.More?Math.Max(8,nav.VisibleChoices):(nav.Page==PopupPage.Audio&&nav.VisibleChoices==7?10:Math.Max(2,nav.VisibleChoices));
            if(nav.MaximumHeight>0&&(rows.Count>visible||PageHeight(rows,0,rows.Count,0)>nav.MaximumHeight))rows=BoundedRows(rows,nav,visible);
            else if(rows.Count>visible) {
                int total=rows.Count;nav.Offset=Math.Max(0,Math.Min(nav.Offset,total-visible));
                rows=rows.GetRange(nav.Offset,Math.Min(visible,total-nav.Offset));
                if(nav.Offset>0)rows.Add(Row(7,Localization.T("popup.prev_page","上一页")));if(nav.Offset+visible<total)rows.Add(Row(8,Localization.T("popup.next_page","下一页")));
            }else nav.Offset=0;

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
                        SessionRoutedEndpointId=row.SessionRoutedEndpointId,
                        SessionRouteLabel=row.SessionRouteLabel,
                        SessionMuted=row.SessionMuted,
                        ActionKey="session:mute:"+row.SessionKey
                    });
                    if(!String.IsNullOrEmpty(row.SessionRouteLabel)) {
                        positioned.Add(new PopupControl {
                            Id=SessionRouteIdBase+idx,
                            Text=row.Text+"：选择输出设备",
                            Value=row.SessionRouteLabel,
                            Detail="点击为该应用单独指定扬声器、耳机或跟随系统默认",
                            Rect=AppSessionRouteRect(row.Rect),
                            Enabled=row.Enabled,
                            EndpointId=row.EndpointId,
                            SessionKey=row.SessionKey,
                            SessionExePath=row.SessionExePath,
                            SessionRoutedEndpointId=row.SessionRoutedEndpointId,
                            SessionRouteLabel=row.SessionRouteLabel,
                            ActionKey="session:route:"+row.SessionKey
                        });
                    }
                }
                positioned.Add(row);
            }
            rows=positioned;
            rows.Insert(0,new PopupControl {Id=6,Text=Localization.T("popup.back","返回"),Rect=new RectangleF(8,VisualDesign.LargeFont?7:5,34,34)});
            if(nav.Page==PopupPage.VolumeMixer) {
                rows.Insert(1,new PopupControl {Id=VolumeMixerRefreshId,Text=Localization.T("popup.mixer.refresh","刷新正在发声的应用"),Rect=new RectangleF(VisualDesign.PanelWidth-42,VisualDesign.LargeFont?7:5,34,34),ActionKey="mixer:refresh"});
            }else if(nav.Page==PopupPage.Audio&&nav.AudioDeviceKey==null) {
                rows.Insert(1,new PopupControl {Id=VolumeMixerEntryId,Text=Localization.T("popup.mixer.entry","应用音量混音器"),Rect=new RectangleF(VisualDesign.PanelWidth-42,VisualDesign.LargeFont?7:5,34,34),ActionKey="volume:mixer",Enabled=owner.AudioControlsAvailable});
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
            if(row.WrapText)using(var bitmap=new Bitmap(1,1))using(var g=Graphics.FromImage(bitmap))using(var font=new Font("Microsoft YaHei UI",VisualDesign.DeviceNameFontSize,FontStyle.Regular,GraphicsUnit.Pixel))height=Math.Max(height,(float)Math.Ceiling(g.MeasureString(WrappedText(row),font,new SizeF(VisualDesign.PanelWidth-49,1000)).Height)+12);
            return height;
        }
        static int PageHeight(List<PopupControl> rows,int start,int count,int buttons) {
            float bottom=PageHeaderHeight;for(int i=start;i<start+count;i++)bottom+=RowHeight(rows[i])+2;
            return (int)bottom+buttons*(OrdinaryRowHeight+2)-2+PageFooterHeight;
        }
        static PopupControl PageButton(int id,int offset){var row=Row(id,id==7?Localization.T("popup.prev_page","上一页"):Localization.T("popup.next_page","下一页"));row.PageOffset=offset;return row;}
        static List<PopupControl> BoundedRows(List<PopupControl> rows,PopupNavigation nav,int visible) {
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
            string context=nav.Page==PopupPage.Audio?nav.AudioDeviceKey:null;
            var feedback=owner.GetFeedback();
            var wirelessDevices=owner.WirelessDevices??new WirelessDevice[0];
            foreach(var row in rows) {
                if(nav.Page==PopupPage.Main&&(VisualDesign.RingLayout||VisualDesign.GridLayout)){
                    BatteryView battery=null;string subtitle=null;bool sleeping=false;
                    if(row.Id==2){battery=UiState.Mouse(owner.Current,owner.LastGood,owner.ClockNow,owner.NativeMouseLastInputUtc);subtitle=CompactRenderer.MouseSubtitle(battery,owner.Dpi,owner.DpiError);}
                    else if(row.Id==3){battery=UiState.Headset(owner.Headset,owner.ClockNow);subtitle=CompactRenderer.HeadsetSubtitle(battery);}
                    else if(row.Id>=1000&&row.Id<2000&&row.DeviceKey!="empty"){
                        var device=Array.Find(wirelessDevices,delegate(WirelessDevice item){return item!=null&&item.Id==row.DeviceKey;});
                        if(device!=null){battery=owner.ViewWirelessDevice(device);subtitle=WirelessLayout.Subtitle(device,battery);sleeping=CompactRenderer.RingSleeping(device);}
                    }
                    if(battery!=null)row.AccessibleName=sleeping?row.Text+"，休眠，在控制中心查看详情":battery.TooltipFor(row.Text)+"，"+CompactRenderer.RingStatus(battery,subtitle)+"，在控制中心查看详情";
                    else if(row.Id==200)row.AccessibleName=row.Text+"，"+row.Value;
                    if(VisualDesign.GridLayout&&(row.Id==2||row.Id==3||row.Id==200||row.Id>=1000&&row.Id<2000&&row.DeviceKey!="empty")){
                        var device=Array.Find(wirelessDevices,delegate(WirelessDevice item){return item!=null&&item.Id==row.DeviceKey;});string kind=row.Id==2?"mouse":row.Id==3||row.Id==200?"headset":device==null?"device":device.Kind;
                        row.AccessibleName=GridLayout.KindName(kind)+" "+row.Text+"，"+(sleeping?"休眠":battery==null?row.Value??"电量未读取":"电量 "+battery.TooltipFor("").Trim()+"，"+CompactRenderer.RingStatus(battery,subtitle))+"，在控制中心查看详情";
                    }
                }
                if(String.IsNullOrEmpty(row.DeviceKey)) {
                    if(row.Id==2||row.Id==4||row.Id>=10&&row.Id<18)row.DeviceKey="native:mouse";
                    else if(row.Id==3||row.Id==5||row.Id>=100&&row.Id<=102)row.DeviceKey=nav.AudioDeviceKey??"native:headset";
                    else if(context!=null&&row.Id!=6)row.DeviceKey=context;
                }
                if(row.Id>=10&&row.Id<18){row.TargetToken=owner.NativeDpiToken;row.ActionKey="dpi:"+(row.Id-10)+":"+(row.TargetToken??"unconfirmed");row.Enabled&=owner.CanSetNativeDpi;}
                if(row.Id>=10&&row.Id<18){row.Selected=owner.Dpi!=null&&owner.Dpi.ActiveStage==row.Id-10;row.Busy=feedback.PendingStage==row.Id-10;}
                if(row.DpiValue>0) {
                    var device=Array.Find(wirelessDevices,delegate(WirelessDevice item){return item!=null&&item.Id==row.DeviceKey&&item.Dpi!=null&&item.Dpi.TargetToken==row.TargetToken;});
                    row.Enabled&=device!=null&&owner.CanSetWirelessDpi(row.DeviceKey,row.TargetToken);
                    row.Selected=device!=null&&WirelessLayout.DpiFresh(device)&&String.IsNullOrEmpty(owner.WirelessDpiFailure(row.DeviceKey,row.TargetToken))&&device.Dpi.Current==row.DpiValue;row.Busy=owner.DesiredWirelessDpi(row.DeviceKey,row.TargetToken)==row.DpiValue;
                }
                if(row.Id==100||row.Id==101){row.Selected=owner.AudioControlsAvailable&&owner.Audio!=null&&owner.Audio.ActiveOutput==(row.Id==100?"speaker":"headset");row.Busy=feedback.PendingOutput==(row.Id==100?"speaker":"headset");}
                if(row.Id==102){
                    row.Toggle=true;row.Checked=owner.AudioControlsAvailable&&owner.Audio!=null&&owner.Audio.MicrophoneMuted==true;row.Busy=feedback.MicrophonePending;
                    if(nav.Page==PopupPage.Main)row.Text+="："+(feedback.AudioBlocked||feedback.MicrophonePending?"待确认":owner.Audio==null||!owner.Audio.MicrophoneAvailable||!owner.Audio.MicrophoneMuted.HasValue?"未知":owner.Audio.MicrophoneMuted.Value?"已静音":"未静音");
                }
                if(row.Id==100||row.Id==101||row.Id==102||row.Id==240)row.Enabled&=owner.AudioControlsAvailable;
                if(row.Id==0)row.Busy=feedback.ManualRefreshing;
                if(row.Id==4)row.Busy=owner.IsRefreshing;
                if(row.Id==5)row.Busy=owner.IsHeadsetRefreshing;
                if(row.Id>=2000&&row.Id<3000)row.Busy=owner.IsDeviceRefreshing(row.DeviceKey);
                if((row.Id==ControlCenterEntryId||row.Id==DesktopPlacementEntryId)&&!String.IsNullOrEmpty(row.Value))row.AccessibleName=row.Text+"，"+row.Value;
            }
            return rows;
        }

        internal static PopupControl FindStable(List<PopupControl> controls,string key) {
            if(controls==null||String.IsNullOrEmpty(key))return null;
            return controls.Find(delegate(PopupControl c){return c!=null&&c.Enabled&&!c.Information&&c.Id>=0&&c.StableKey==key;});
        }
        internal static PopupControl ReconcileFocus(List<PopupControl> controls,string key,int previousIndex) {
            if(controls==null||controls.Count==0)return null;
            var same=FindStable(controls,key);if(same!=null)return same;
            for(int i=Math.Max(0,Math.Min(previousIndex,controls.Count-1));i<controls.Count;i++)if(controls[i]!=null&&controls[i].Enabled&&!controls[i].Information&&controls[i].Id>=0)return controls[i];
            for(int i=controls.Count-1;i>=0;i--)if(controls[i]!=null&&controls[i].Enabled&&!controls[i].Information&&controls[i].Id>=0)return controls[i];return null;
        }
        internal static bool SameAction(PopupControl left,PopupControl right) {return left!=null&&right!=null&&left.Id>=0&&right.Id>=0&&!left.Information&&!right.Information&&left.Enabled&&right.Enabled&&left.StableKey==right.StableKey;}
        static PopupControl MainVolume(TrayContext owner,PopupNavigation nav,RectangleF rectangle) {
            var audio=owner.Audio;bool enabled=owner.AudioScopeDeviceId==null&&owner.AudioControlsAvailable&&audio!=null&&audio.OutputVolumePercent.HasValue&&!String.IsNullOrEmpty(audio.VolumeEndpointId);
            return new PopupControl {Id=240,Text=Localization.Format("popup.volume.master_prefix","系统输出音量：{0}",UiState.CurrentOutputName(audio)),Slider=true,Rect=rectangle,Enabled=enabled,Value=enabled?(nav.VolumePreview>=0?nav.VolumePreview:owner.DesiredVolume??audio.OutputVolumePercent.Value)+"%":Localization.T("popup.volume.unavailable","不可用"),Detail=UiState.CurrentOutputName(audio)};
        }
        static void AddMainVolume(List<PopupControl> rows,TrayContext owner,PopupNavigation nav,RectangleF rectangle,bool collapsed) {
            var volume=MainVolume(owner,nav,VisualDesign.VolumeSliderRect(rectangle));
            if(!collapsed)rows.Add(volume);
            rows.Add(new PopupControl {Id=VolumeMixerEntryId,Text=Localization.T("popup.mixer.entry","应用音量混音器"),Detail=Localization.T("popup.mixer.entry_detail","单独调节正在发声的应用音量"),Rect=VisualDesign.VolumeMixerRect(rectangle,collapsed),ActionKey="volume:mixer",Enabled=owner.AudioScopeDeviceId==null&&owner.AudioControlsAvailable});
            rows.Add(new PopupControl {Id=241,Text=collapsed?Localization.T("popup.volume.expand","展开系统音量"):Localization.T("popup.volume.collapse","收起系统音量"),Value=collapsed?volume.Value:null,Detail=volume.Detail,Rect=VisualDesign.VolumeToggleRect(rectangle,collapsed),ActionKey=collapsed?"volume:expand":"volume:collapse"});
        }
        static void QualifyAudioCard(List<PopupControl> rows,AudioCardView card) {
            if(card==null)return;
            foreach(var row in rows)if(row.Id>=100&&row.Id<=102){row.DeviceKey="native:audio";if(row.Id==101){row.Enabled&=card.HasTarget;row.Detail=card.HasTarget?(card.HeadsetSubtitle??"耳机端点"):Localization.T("popup.audio.bind_headset_hint","请到控制中心音频设置绑定耳机端点");}}
        }
        static List<PopupControl> BuildWireless(TrayContext owner,WirelessLayout layout,PopupNavigation nav) {
            if(layout.Grid!=null)return BuildGrid(owner,layout,nav);
            var rows=new List<PopupControl>();
            rows.Add(new PopupControl {Id=0,Text=Localization.T("popup.refresh_all","立即同步全部设备"),Rect=VisualDesign.FooterRefreshRect(layout.Footer)});
            rows.Add(new PopupControl {Id=1,Text=Localization.T("popup.more_options","更多选项"),Rect=VisualDesign.FooterMoreRect(layout.Footer)});
            foreach(var card in layout.Cards) {
                if(card.Id=="empty") {
                    rows.Add(new PopupControl {Id=1000,Text=layout.AllHidden?Localization.T("popup.empty.restore","打开控制中心恢复设备"):Localization.T("popup.empty.compat","在控制中心查看兼容表"),Detail=card.Subtitle,Rect=new RectangleF(0,card.Top,VisualDesign.PanelWidth,card.Height),DeviceKey=card.Id,ActionKey=layout.AllHidden?"devices":"device-missing",Enabled=!owner.GenericScanning});
                }else if(card.NativeMouse) {
                    var name=VisualDesign.MouseNameRect;name.Y+=card.Top;var meter=VisualDesign.MouseMeterRect;meter.Y+=card.Top;
                    var prefCur=DeviceSettings.Current;
                    var dpi=owner.Dpi;
                    rows.Add(new PopupControl {Id=2,Text=card.Name,Rect=name,DeviceKey=card.Id});if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=4,Text=(card.Battery!=null?card.Battery.Tooltip:"未知")+"，点击刷新",Rect=meter,DeviceKey=card.Id});
                    if(prefCur!=null&&prefCur.DpiControlEnabled&&dpi!=null&&dpi.Stages!=null) {
                        int stageCount=Math.Min(dpi.Stages.Count,8);
                        for(int i=0;i<stageCount;i++){var stage=dpi.Stages[i];if(stage==null)continue;var hit=VisualDesign.StageRect(i,stageCount);hit.Y+=card.Top;rows.Add(new PopupControl {Id=10+i,Text=stage.XDpi+" DPI",Rect=hit,DeviceKey=card.Id});}
                    }
                }else if(card.NativeHeadset||card.AudioOnly) {
                    var dpi=owner.Dpi;
                    float delta=card.Top-VisualDesign.MouseCardHeight(dpi)-VisualDesign.DeviceGap;
                    var name=VisualDesign.HeadsetNameRectFor(dpi);name.Y+=delta;var meter=VisualDesign.HeadsetMeterRectFor(dpi);meter.Y+=delta;
                    if(card.AudioOnly)rows.Add(new PopupControl {Id=200,Text=Localization.T("popup.more.audio","音源与麦克风"),Value=card.Subtitle,Rect=VisualDesign.AudioHeaderHitRect(card.Top),DeviceKey=card.Id});
                    else {rows.Add(new PopupControl {Id=3,Text=card.Name,Rect=name,DeviceKey=card.Id});if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=5,Text=(card.Battery!=null?card.Battery.Tooltip:"未知")+"，点击刷新",Rect=meter,DeviceKey=card.Id});}
                    foreach(int id in new[]{100,101,102}) {
                        var hit=id==100?VisualDesign.SpeakerOutputRectFor(dpi):id==101?VisualDesign.HeadsetOutputRectFor(dpi):VisualDesign.MicrophoneMuteRectFor(dpi);hit.Y+=delta;
                        var audio=owner.Audio;bool enabled=audio!=null&&(id==100?audio.SpeakerAvailable:id==101?audio.HeadsetAvailable:audio.MicrophoneAvailable&&audio.MicrophoneMuted.HasValue);
                        rows.Add(new PopupControl {Id=id,Text=id==100?"输出到扬声器":id==101?"输出到耳机":"Windows麦克风静音",Rect=hit,Enabled=enabled,DeviceKey=card.Id});
                    }
                    if(card.AudioOnly)QualifyAudioCard(rows,UiState.AudioCard(owner.Audio,DeviceSettings.Current,owner.Headset,owner.WirelessDevices));
                }else if(card.ShowcaseAudio&&card.Showcase!=null) {
                    int index=layout.All.IndexOf(card);
                    int sIdx=ShowcaseActionIndex(layout,card);
                    string tip=card.Showcase.FormatInspectorTooltip(DateTime.Now);
                    rows.Add(new PopupControl {Id=1000+index,Text=card.Name,Value=card.Subtitle,Detail=tip,Rect=VisualDesign.HeaderNameHitRect(card.Top),DeviceKey=card.Id,AccessibleName=card.Name+"，"+card.Subtitle});
                    AddShowcaseAudioButtons(rows,owner,card,sIdx,null,null);
                }else if(card.ShowcaseDisplay&&card.Showcase!=null) {
                    int dIdx=ShowcaseDisplayIndex(layout,card);
                    string tip=card.Showcase.FormatInspectorTooltip(DateTime.Now);
                    rows.Add(new PopupControl {
                        Id=ShowcaseActionIdBase+dIdx,
                        Text=card.Name,
                        Value=card.Subtitle,
                        Detail=tip,
                        Rect=new RectangleF(0,card.Top,VisualDesign.PanelWidth,card.Height),
                        DeviceKey=card.Id,
                        ActionKey="showcase:display:"+card.Id,
                        AccessibleName=card.Name+"，"+card.Subtitle
                    });
                }else {
                    int index=layout.All.IndexOf(card);
                    rows.Add(new PopupControl {Id=1000+index,Text=card.Name,Rect=VisualDesign.HeaderNameHitRect(card.Top),DeviceKey=card.Id,Enabled=card.Id!="empty"});
                    if(!VisualDesign.RingLayout)rows.Add(new PopupControl {Id=2000+index,Text=(card.Battery!=null?card.Battery.Tooltip:"未知")+"，"+WirelessLayout.RefreshText(card.Device),Rect=VisualDesign.HeaderMeterHitRect(card.Top),DeviceKey=card.Id,Enabled=card.Id!="empty"});
                    if(card.Device!=null&&card.Device.Dpi!=null) {
                        var dpi=card.Device.Dpi;
                        int[] effectiveStages=WirelessLayout.EffectiveDpiStages(card.Device);
                        int count=effectiveStages!=null?effectiveStages.Length:0;
                        for(int i=0;i<count;i++) {
                            int value=effectiveStages[i];var rect=WirelessLayout.DpiRect(card,i);
                            int hwIdx=WirelessLayout.HardwareStageIndex(card.Device,i,value);
                            bool canEdit=dpi.CanEditCustomValue(card.Device,dpi.TargetToken);
                            string dpiDetail=canEdit?"左键切档 · 右键或双击就地修改数值":(WirelessLayout.HasCustomDpiStages(card.Device)?"自定义快捷 DPI 档位":(dpi.StageSource=="quick"?"软件快捷值，不代表设备板载预设":"设备板载DPI档位"));
                            rows.Add(new PopupControl {Id=WirelessLayout.DpiActionId(index,i),DpiValue=value,StageIndex=hwIdx,TargetToken=dpi.TargetToken,DeviceKey=card.Id,Rect=rect,Text=card.Name+"，设置"+WirelessLayout.DpiLabel(card.Device)+"为 "+value,Value=value+" DPI",Detail=dpiDetail,Enabled=owner.CanSetWirelessDpi(card.Id,dpi.TargetToken)});
                        }
                    }
                }
            }
            AddReaderNotice(rows,owner,layout);
            if(layout.Paged){rows.Add(new PopupControl {Id=902,Text=Localization.T("popup.prev_devices","上一组设备"),Rect=VisualDesign.FooterPageRect(layout.Footer,false),Enabled=layout.Start>0});rows.Add(new PopupControl {Id=903,Text=Localization.T("popup.next_devices","下一组设备"),Rect=VisualDesign.FooterPageRect(layout.Footer,true),Enabled=layout.End<layout.All.Count});}
            if(layout.HasVolume)AddMainVolume(rows,owner,nav,layout.VolumeRect,layout.VolumeCollapsed);
            AddInlineAppRows(rows,owner,nav,layout);
            AddSupporterStripControl(rows,layout);
            return rows;
        }
        static int ShowcaseDisplayIndex(WirelessLayout layout,WirelessCard card){
            if(layout==null||card==null)return 0;
            int idx=0;
            for(int i=0;i<layout.All.Count;i++){
                var c=layout.All[i];
                if(c!=null&&c.ShowcaseDisplay){
                    if(c==card)return idx;
                    idx++;
                }
            }
            return idx;
        }
        static void AddSupporterStripControl(List<PopupControl> rows,WirelessLayout layout){
            if(layout==null)return;
            if(layout.HasSupporterStrip&&layout.SupporterStripRect.Height>0f){
                var badge=SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);
                int rem=badge==null?SupporterTrialManager.RemainingSeconds:0;
                rows.Add(new PopupControl {
                    Id=SupporterBannerActionId,
                    Text=badge!=null?(badge.Nickname+" · "+badge.TierLabel):(rem>0?("典藏质感体验中 · 剩余 "+rem+" 秒"):"支持者典藏权益"),
                    Detail=badge!=null?"左键打开荣誉卡片 · 右键快切质感或隐藏":"左键了解赞赏权益 · 右键退出今日体验",
                    Rect=layout.SupporterStripRect,
                    ActionKey="supporter:strip"
                });
            }else if(layout.HasCompactSupporterBadge&&layout.CompactSupporterRect.Width>0f){
                var badge=SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);
                if(badge!=null){
                    rows.Add(new PopupControl {
                        Id=SupporterBannerActionId,
                        Text=badge.Nickname+" · "+badge.TierLabel,
                        Detail="左键打开荣誉卡片 · 右键快切质感或隐藏",
                        Rect=layout.CompactSupporterRect,
                        ActionKey="supporter:compact"
                    });
                }
            }
        }
        static int ShowcaseActionIndex(WirelessLayout layout,WirelessCard card){
            if(layout==null||card==null)return 0;
            int idx=0;
            for(int i=0;i<layout.All.Count;i++){
                var c=layout.All[i];
                if(c!=null&&c.ShowcaseAudio){
                    if(c==card)return idx;
                    idx++;
                }
            }
            return idx;
        }
        internal static RectangleF ShowcasePrimaryRect(WirelessCard card,GridControlGroup group){
            if(card==null||card.Showcase==null)return RectangleF.Empty;
            string role=ShowcaseDeviceEntry.NormalizeAudioRole(card.Showcase.AudioRole);
            bool hasMic=role=="input"||(role=="combo"&&!String.IsNullOrWhiteSpace(card.Showcase.InputEndpointId));
            if(group!=null)return GridLayout.Segment(group,0);
            float y=card.Top+VisualDesign.HeadsetCardHeight-VisualDesign.SelectionHeight-10f;
            float w=hasMic?(VisualDesign.PanelWidth-VisualDesign.MicrophoneWidth-26f):(VisualDesign.PanelWidth-20f);
            return new RectangleF(10f,y,w,VisualDesign.SelectionHeight);
        }
        internal static RectangleF ShowcaseMicRect(WirelessCard card,GridControlGroup group){
            if(group!=null)return GridLayout.Microphone(group);
            float y=card.Top+VisualDesign.HeadsetCardHeight-VisualDesign.SelectionHeight-10f;
            return new RectangleF(VisualDesign.PanelWidth-VisualDesign.MicrophoneWidth-10f,y,VisualDesign.MicrophoneWidth,VisualDesign.SelectionHeight);
        }
        static void AddShowcaseAudioButtons(List<PopupControl> rows,TrayContext owner,WirelessCard card,int sIdx,GridControlGroup group,RectangleF? viewport){
            if(sIdx<0||sIdx>=20||card==null||card.Showcase==null)return;
            var sd=card.Showcase;var audio=owner.Audio;bool blocked=!owner.AudioControlsAvailable;
            string role=ShowcaseDeviceEntry.NormalizeAudioRole(sd.AudioRole);
            var primaryRect=ShowcasePrimaryRect(card,group);
            if(role=="output"||role=="combo"){
                var outDev=WirelessLayout.FindAudioEndpoint(audio,sd.OutputEndpointId,0);
                bool outAvail=!blocked&&outDev!=null;
                bool isDefOut=outAvail&&audio!=null&&AudioControl.SameId(audio.ConsoleOutputId,sd.OutputEndpointId);
                rows.Add(new PopupControl {
                    Id=ShowcaseOutputIdBase+sIdx,
                    Text=isDefOut?"当前默认输出":"设为默认输出",
                    Rect=primaryRect,
                    Viewport=viewport,
                    Enabled=outAvail,
                    Selected=isDefOut,
                    EndpointId=sd.OutputEndpointId,
                    DeviceKey=card.Id,
                    ActionKey="showcase:output:"+card.Id
                });
            } else if(role=="input"){
                var inDev=WirelessLayout.FindAudioEndpoint(audio,sd.InputEndpointId,1);
                bool inAvail=!blocked&&inDev!=null;
                bool isDefIn=inAvail&&audio!=null&&AudioControl.SameId(audio.ConsoleInputId,sd.InputEndpointId);
                rows.Add(new PopupControl {
                    Id=ShowcaseInputDefaultIdBase+sIdx,
                    Text=isDefIn?"当前默认麦克风":"设为默认麦克风",
                    Rect=primaryRect,
                    Viewport=viewport,
                    Enabled=inAvail,
                    Selected=isDefIn,
                    EndpointId=sd.InputEndpointId,
                    DeviceKey=card.Id,
                    ActionKey="showcase:input:"+card.Id
                });
            }
            if(role=="input"||(role=="combo"&&!String.IsNullOrWhiteSpace(sd.InputEndpointId))){
                var inDev=WirelessLayout.FindAudioEndpoint(audio,sd.InputEndpointId,1);
                bool micAvail=!blocked&&inDev!=null&&inDev.Muted.HasValue;
                bool muted=inDev!=null&&inDev.Muted==true;
                rows.Add(new PopupControl {
                    Id=ShowcaseMicMuteIdBase+sIdx,
                    Text=muted?"取消麦克风静音":"麦克风静音",
                    Rect=ShowcaseMicRect(card,group),
                    Viewport=viewport,
                    Enabled=micAvail,
                    Toggle=true,
                    Checked=muted,
                    EndpointId=sd.InputEndpointId,
                    DeviceKey=card.Id,
                    ActionKey="showcase:mic:"+card.Id
                });
            }
        }
        static void AddInlineAppRows(List<PopupControl> rows,TrayContext owner,PopupNavigation nav,WirelessLayout layout) {
            if(layout==null||!layout.InlineApps)return;
            rows.Add(new PopupControl {Id=-1,Text=Localization.T("popup.title.mixer","应用音量"),Rect=layout.InlineHeaderRect,Information=true,ActionKey="inline:app-heading"});
            rows.Add(new PopupControl {Id=VolumeMixerRefreshId,Text=Localization.T("popup.mixer.refresh","刷新正在发声的应用"),Rect=layout.InlineRefreshRect});
            if(layout.InlineRows!=null)for(int i=0;i<layout.InlineRows.Count;i++) {
                var item=layout.InlineRows[i];
                if(item==null)continue;
                var s=item.Session;
                if(s==null||String.IsNullOrEmpty(s.Key))continue;
                int displayVol=item.Volume;
                bool displayMuted=item.Muted;
                if(nav!=null&&nav.SessionVolumePreviewValue>=0&&String.Equals(nav.SessionVolumePreviewKey,s.Key,StringComparison.OrdinalIgnoreCase)) {
                    displayVol=nav.SessionVolumePreviewValue;
                    displayMuted=displayVol>0?false:displayMuted;
                }
                rows.Add(new PopupControl {
                    Id=SessionMuteIdBase+i,
                    Text=(String.IsNullOrWhiteSpace(s.DisplayName)?"未知应用":s.DisplayName)+"，"+(displayMuted?"取消静音":"静音"),
                    Rect=AppSessionMuteRect(item.Rect),
                    Enabled=owner.AudioControlsAvailable&&!String.IsNullOrEmpty(s.EndpointId),
                    EndpointId=s.EndpointId,
                    SessionKey=s.Key,
                    SessionExePath=s.ExecutablePath,
                    SessionMuted=displayMuted,
                    SessionVolumePercent=displayVol,
                    SessionCount=Math.Max(1,s.SessionCount),
                    ActionKey="session:mute:"+s.Key
                });
                rows.Add(new PopupControl {
                    Id=SessionSliderIdBase+i,
                    Text=String.IsNullOrWhiteSpace(s.DisplayName)?Localization.T("popup.mixer.unknown_app","未知应用"):s.DisplayName,
                    Value=displayMuted?Localization.T("popup.mixer.muted","已静音"):displayVol+"%",
                    Detail=s.SessionCount>1?Localization.Format("popup.mixer.merged_sessions","已合并 {0} 个音频会话",s.SessionCount):null,
                    Slider=true,
                    Rect=item.Rect,
                    Enabled=owner.AudioControlsAvailable&&!String.IsNullOrEmpty(s.EndpointId),
                    EndpointId=s.EndpointId,
                    SessionKey=s.Key,
                    SessionExePath=s.ExecutablePath,
                    SessionMuted=displayMuted,
                    SessionVolumePercent=displayVol,
                    SessionCount=Math.Max(1,s.SessionCount),
                    ActionKey="session:volume:"+s.Key
                });
            }
            if(layout.InlineMoreRect.Height>0) {
                rows.Add(new PopupControl {Id=VolumeMixerEntryId,Text=Localization.T("popup.mixer.more_apps","更多应用"),Rect=layout.InlineMoreRect,ActionKey="volume:mixer",Enabled=owner.AudioScopeDeviceId==null&&owner.AudioControlsAvailable});
            }
        }
        internal static float WirelessFooterWidth(WirelessLayout layout){
            float baseRight=VisualDesign.FooterTextRight(layout!=null&&layout.Paged);
            if(layout!=null&&layout.HasCompactSupporterBadge&&layout.CompactSupporterRect.Width>0f){
                return Math.Max(48f,layout.CompactSupporterRect.Left-5f);
            }
            return baseRight;
        }
        internal static RectangleF ReaderNoticeLink(WirelessLayout layout){return VisualDesign.FooterTextRect(layout.Footer,WirelessFooterWidth(layout));}
        internal static RectangleF ReaderNoticeButton(WirelessLayout layout){return new RectangleF(VisualDesign.PanelWidth-66,layout.Footer+VisualDesign.FooterHeight,58,WirelessLayout.ReaderNoticeHeight);}
        static void AddReaderNotice(List<PopupControl> rows,TrayContext owner,WirelessLayout layout){
            if(!layout.ReaderNotice)return;
            rows.Add(new PopupControl {Id=202,Text=owner.GenericHealthSummary,AccessibleName=owner.GenericHealthSummary+"，在控制中心查看诊断",Rect=ReaderNoticeLink(layout)});
            rows.Add(new PopupControl {Id=DismissReaderNotice,Text=Localization.T("popup.got_it","知道了"),Rect=ReaderNoticeButton(layout)});
        }
        static List<PopupControl> BuildGrid(TrayContext owner,WirelessLayout layout,PopupNavigation nav) {
            var rows=new List<PopupControl>();
            DateTime todayLocal=DateTime.Now;
            foreach(var card in layout.Cards)rows.Add(new PopupControl {Id=GridLayout.DetailAction(layout,card),Text=card.Id=="empty"?layout.AllHidden?Localization.T("popup.empty.restore","打开控制中心恢复设备"):Localization.T("popup.empty.compat","在控制中心查看兼容表"):card.AudioOnly?Localization.T("popup.more.audio","音源与麦克风"):card.Name,Value=card.AudioOnly?card.Subtitle:null,Detail=(card.IsShowcase&&card.Showcase!=null)?card.Showcase.FormatInspectorTooltip(todayLocal):card.Subtitle,DeviceKey=card.Id,Rect=card.Tile,ActionKey=card.Id=="empty"?layout.AllHidden?"devices":"device-missing":(card.ShowcaseDisplay?"showcase:display:"+card.Id:null),Enabled=card.Id!="empty"||!owner.GenericScanning});
            if(layout.Grid.Groups!=null)foreach(var group in layout.Grid.Groups){
                if(group==null||group.Card==null)continue;
                int first=rows.Count;
                var card=group.Card;rows.Add(new PopupControl {Id=-1,Text=group.Audio?"音源":group.ShowcaseAudio?card.Name:card.Name+" · DPI",Rect=group.Title,Information=true,Section=true,DeviceKey=card.Id,ActionKey=group.Audio?"grid:audio-heading":group.ShowcaseAudio?"grid:showcase-audio-heading":"grid:dpi-heading"});
                if(group.Audio){
                    foreach(int id in new[]{100,101,102}){var audio=owner.Audio;bool enabled=audio!=null&&(id==100?audio.SpeakerAvailable:id==101?audio.HeadsetAvailable:audio.MicrophoneAvailable&&audio.MicrophoneMuted.HasValue);
                        rows.Add(new PopupControl {Id=id,Text="音源，"+(id==100?"输出到扬声器":id==101?"输出到耳机":"Windows麦克风静音"),Rect=id==102?GridLayout.Microphone(group):GridLayout.Segment(group,id-100),Enabled=enabled,DeviceKey=card.Id});
                    }
                    if(card.AudioOnly)QualifyAudioCard(rows,UiState.AudioCard(owner.Audio,DeviceSettings.Current,owner.Headset,owner.WirelessDevices));
                }else if(group.ShowcaseAudio&&card.Showcase!=null){
                    int sIdx=ShowcaseActionIndex(layout,card);
                    AddShowcaseAudioButtons(rows,owner,card,sIdx,group,layout.Grid.Viewport);
                }else for(int i=0;i<group.Count;i++){
                    var hit=GridLayout.Segment(group,i);
                    if(card.NativeMouse){
                        if(card.Dpi==null||card.Dpi.Stages==null||i>=card.Dpi.Stages.Count||card.Dpi.Stages[i]==null)continue;
                        var stage=card.Dpi.Stages[i];
                        rows.Add(new PopupControl {Id=10+i,Rect=hit,Text=card.Name+" DPI "+stage.XDpi+(stage.XDpi==stage.YDpi?"":"，Y "+stage.YDpi),DeviceKey=card.Id});
                    }
                    else {if(card.Device==null||card.Device.Dpi==null)continue;var dpi=card.Device.Dpi;int[] effStages=WirelessLayout.EffectiveDpiStages(card.Device);if(effStages==null||i>=effStages.Length)continue;int value=effStages[i];int hwIdx=WirelessLayout.HardwareStageIndex(card.Device,i,value);bool canEdit=dpi.CanEditCustomValue(card.Device,dpi.TargetToken);string dpiDetail=canEdit?"左键切档 · 右键或双击就地修改数值":(WirelessLayout.HasCustomDpiStages(card.Device)?"自定义快捷 DPI 档位":(dpi.StageSource=="quick"?"软件快捷值，不代表设备板载预设":"设备板载DPI档位"));rows.Add(new PopupControl {Id=WirelessLayout.DpiActionId(layout.All.IndexOf(card),i),DpiValue=value,StageIndex=hwIdx,TargetToken=dpi.TargetToken,DeviceKey=card.Id,Rect=hit,Text=card.Name+"，设置"+WirelessLayout.DpiLabel(card.Device)+"为 "+value,Value=value+" DPI",Detail=dpiDetail,Enabled=owner.CanSetWirelessDpi(card.Id,dpi.TargetToken)});}
                }
                for(int i=first;i<rows.Count;i++)rows[i].Viewport=layout.Grid.Viewport;
            }
            if(layout.HasVolume)AddMainVolume(rows,owner,nav,layout.VolumeRect,layout.VolumeCollapsed);
            AddSupporterStripControl(rows,layout);
            rows.Add(new PopupControl {Id=0,Text=Localization.T("popup.refresh_all","立即同步全部设备"),Rect=VisualDesign.FooterRefreshRect(layout.Footer)});rows.Add(new PopupControl {Id=1,Text=Localization.T("popup.more_options","更多选项"),Rect=VisualDesign.FooterMoreRect(layout.Footer)});
            AddReaderNotice(rows,owner,layout);
            if(layout.Paged){rows.Add(new PopupControl {Id=902,Text=Localization.T("popup.prev_devices","上一组设备"),Rect=VisualDesign.FooterPageRect(layout.Footer,false),Enabled=layout.Start>0});rows.Add(new PopupControl {Id=903,Text=Localization.T("popup.next_devices","下一组设备"),Rect=VisualDesign.FooterPageRect(layout.Footer,true),Enabled=layout.End<layout.All.Count});}
            return rows;
        }
        internal static Size SizeFor(List<PopupControl> controls){float bottom=PageHeaderHeight;if(controls!=null)foreach(var c in controls)if(c!=null)bottom=Math.Max(bottom,c.Rect.Bottom);return new Size(VisualDesign.PanelWidth,(int)bottom+PageFooterHeight);}
        internal static PopupControl Hit(List<PopupControl> controls,PointF point){if(controls==null)return null;foreach(var c in controls)if(c!=null&&c.Id>=0&&c.Enabled&&!c.Information&&c.VisibleRect.Contains(point))return c;return null;}
        internal static string StartupState() { return StartupDiagnostics.Describe(); }
        internal static string Title(PopupNavigation nav) {
            if(nav==null)return Localization.T("popup.title.main","设备电量");
            switch(nav.Page){
                case PopupPage.More: return Localization.T("popup.title.more","更多选项");
                case PopupPage.Audio: return Localization.T("popup.title.audio","音源与麦克风");
                case PopupPage.VolumeMixer: return Localization.T("popup.title.mixer","应用音量");
                default: return Localization.T("popup.title.main","设备电量");
            }
        }
        internal static RectangleF AppSessionMuteRect(RectangleF row){return new RectangleF(row.X+5,row.Y+(float)Math.Round((row.Height-28)/2f),28,28);}
        internal static RectangleF AppSessionRouteRect(RectangleF row){
            int valueWidth=VisualDesign.LargeFont?52:44;
            int sliderLabelHeight=VisualDesign.LargeFont?24:22;
            float pillW=VisualDesign.LargeFont?62f:54f;
            float pillH=VisualDesign.LargeFont?19f:17f;
            return new RectangleF(row.Right-valueWidth-10-pillW,row.Y+4+(float)Math.Round((sliderLabelHeight-pillH)/2f),pillW,pillH);
        }
        internal static RectangleF AppSessionTrack(RectangleF row){return new RectangleF(row.X+44,row.Y+(VisualDesign.LargeFont?38:34),Math.Max(20f,row.Width-58),VisualDesign.VolumeTrackHeight);}
        internal static bool IsAppSessionSliderHit(RectangleF row,PointF point){var track=AppSessionTrack(row);return point.X>=track.Left-8f&&point.X<=track.Right+8f&&point.Y>=row.Y+(VisualDesign.LargeFont?25f:22f);}
        internal static RectangleF VolumeTrack(RectangleF row){return row.Height<=VisualDesign.SystemVolumeHeight?VisualDesign.MainVolumeTrack(row):new RectangleF(row.X+17,row.Y+(VisualDesign.LargeFont?38:33),Math.Max(0f,row.Width-34),VisualDesign.VolumeTrackHeight);}
        internal static RectangleF VolumeTrackFor(PopupControl row){return row!=null&&!String.IsNullOrEmpty(row.SessionKey)?AppSessionTrack(row.Rect):VolumeTrack(row==null?RectangleF.Empty:row.Rect);}
        static int VolumeFromTrack(RectangleF track,float x){
            if(Single.IsNaN(x)||Single.IsInfinity(x)||Single.IsNaN(track.Left)||Single.IsInfinity(track.Left)||Single.IsNaN(track.Width)||Single.IsInfinity(track.Width)||track.Width<=0f)return 0;
            double ratio=((double)x-track.Left)/track.Width*100.0;
            if(Double.IsNaN(ratio))return 0;
            if(Double.IsPositiveInfinity(ratio))return 100;
            if(Double.IsNegativeInfinity(ratio))return 0;
            return (int)Math.Round(Math.Max(0.0,Math.Min(100.0,ratio)));
        }
        internal static int VolumeAt(RectangleF row,float x){return VolumeFromTrack(VolumeTrack(row),x);}
        internal static int VolumeAt(PopupControl row,float x){return VolumeFromTrack(VolumeTrackFor(row),x);}
        internal static RectangleF ToggleBounds(RectangleF row){return new RectangleF(row.Right-37,row.Y+(float)Math.Round((row.Height-VisualDesign.ToggleHeight)/2),VisualDesign.ToggleWidth,VisualDesign.ToggleHeight);}
        internal static void DrawToggle(Graphics g,RectangleF row,bool isChecked,bool enabled,bool dark,bool warning=false) {
            var palette=ThemePalette.Current(dark);var toggle=ToggleBounds(row);
            if(InteractionLayout.Measuring){InteractionLayout.Include(toggle);return;}
            CompactRenderer.Fill(g,toggle,!enabled?palette.Track:isChecked?warning&&!VisualDesign.HighContrast?ThemePalette.LevelColor(10,dark):palette.Selected:palette.Track,VisualDesign.ToggleHeight/2);
            var knob=new RectangleF(toggle.X+(isChecked?VisualDesign.ToggleWidth-VisualDesign.ToggleKnobSize-VisualDesign.ToggleInset:VisualDesign.ToggleInset),toggle.Y+VisualDesign.ToggleInset,VisualDesign.ToggleKnobSize,VisualDesign.ToggleKnobSize);
            using(var brush=new SolidBrush(!enabled?palette.Muted:isChecked?palette.SelectedForeground:VisualDesign.HighContrast?palette.Knob:dark?palette.Muted:Color.White))g.FillEllipse(brush,knob);
            if(enabled&&!isChecked&&!dark&&!VisualDesign.HighContrast)using(var pen=new Pen(palette.Muted,1))g.DrawEllipse(pen,knob);
        }

        internal static void Paint(Graphics g,TrayContext owner,PopupNavigation nav,List<PopupControl> controls,bool dark,int hover,int pressed,int focus) {
            if(g==null||owner==null||nav==null||controls==null)return;
            Size size=SizeFor(controls);var palette=ThemePalette.Current(dark);var fg=palette.Foreground;var muted=palette.Muted;var blue=palette.Accent;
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
                if(row==null)continue;
                if(row.Id==6||row.Id==VolumeMixerRefreshId||(nav.Page==PopupPage.Audio&&row.Id==VolumeMixerEntryId)||(row.Id>=SessionMuteIdBase&&row.Id<SessionMuteIdBase+64)||(row.Id>=SessionRouteIdBase&&row.Id<SessionRouteIdBase+64))continue;
                if(row.Section){VisualDesign.DrawLabel(g,row.Text,new RectangleF(row.Rect.X+6,row.Rect.Y+SectionTopGap,row.Rect.Width-12,row.Rect.Height-SectionTopGap),VisualDesign.SubtitleFontSize,false,muted,StringAlignment.Near);continue;}
                var rect=row.Rect;bool highlighted=row.Id>=0&&(row.Id==hover||row.Id==focus||row.Id==pressed);
                if(row.Selected)CompactRenderer.Fill(g,rect,palette.Selected,VisualDesign.SelectionRadius);
                InteractionLayout.Paint(g,card,rect,row.Id,row.Enabled&&!row.Information&&row.Id>=0?feedbackState:null,dark,row.Selected,delegate{
                Color color=row.Enabled?fg:muted;float x=rect.X+6;
                Color detailColor=muted;
                if(row.Enabled&&(row.Selected||VisualDesign.HighContrast&&highlighted)){color=palette.SelectedForeground;detailColor=color;}
                if(!String.IsNullOrEmpty(row.Icon)){
                    bool titleAligned=!String.IsNullOrEmpty(row.Detail)&&!row.Slider&&!row.Toggle&&!row.WrapText;
                    float iconY=titleAligned?rect.Y+(VisualDesign.LargeFont?5:4):rect.Y+(float)Math.Floor((rect.Height-16)/2);
                    if(row.Icon=="update"){using(var brush=new SolidBrush(owner.UpdateDotColor))g.FillEllipse(brush,x+4,iconY+4,8,8);}
                    else VisualDesign.DrawSymbol(g,row.Icon,new RectangleF(x,iconY,16,16),detailColor);x+=24;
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
                    bool hasRoutePill=!String.IsNullOrEmpty(row.SessionRouteLabel);
                    var routeRect=hasRoutePill?AppSessionRouteRect(rect):RectangleF.Empty;
                    float titleLeft=rect.X+42;
                    float rightBound=hasRoutePill?(routeRect.Left-5f):(rect.Right-valueWidth-10);
                    float availTitle=Math.Max(32,rightBound-titleLeft);
                    string countBadge=row.SessionCount>1?"×"+row.SessionCount:null;
                    float badgeW=countBadge==null?0:(countBadge.Length<=2?(VisualDesign.LargeFont?24f:21f):(VisualDesign.LargeFont?32f:27f));
                    float badgeGap=5f;
                    float titleMaxW=countBadge==null?availTitle:Math.Max(28,availTitle-badgeW-badgeGap-2f);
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
                    if(hasRoutePill) {
                        int routeId=SessionRouteIdBase+idx;
                        bool routeHot=hover==routeId||pressed==routeId||focus==routeId;
                        bool routePressed=pressed==routeId;
                        bool isCustomRoute=!String.IsNullOrEmpty(row.SessionRoutedEndpointId);
                        InteractionLayout.Include(routeRect);
                        if(!InteractionLayout.Measuring) {
                            Color pillBg=VisualDesign.HighContrast
                                ?(routeHot||isCustomRoute?palette.Selected:palette.Card)
                                :(isCustomRoute
                                    ?Color.FromArgb(dark?(routePressed?92:routeHot?76:54):(routePressed?64:routeHot?48:34),blue)
                                    :(routeHot?palette.Interaction(routePressed):Color.FromArgb(dark?24:15,palette.Foreground)));
                            Color pillFg=VisualDesign.HighContrast
                                ?(routeHot||isCustomRoute?palette.SelectedForeground:palette.Foreground)
                                :(isCustomRoute?blue:detailColor);
                            CompactRenderer.Fill(g,routeRect,pillBg,5f);
                            if(focus==routeId)CompactRenderer.FocusRing(g,routeRect,blue,5f,1.5f);
                            else if(routeHot||isCustomRoute)CompactRenderer.Outline(g,routeRect,VisualDesign.HighContrast?blue:Color.FromArgb(dark?110:85,isCustomRoute?blue:palette.Foreground),1f);
                            VisualDesign.DrawLabel(g,row.SessionRouteLabel,new RectangleF(routeRect.X+2f,routeRect.Y,Math.Max(10f,routeRect.Width-4f),routeRect.Height),VisualDesign.LargeFont?10.5f:9.5f,isCustomRoute,pillFg,StringAlignment.Center);
                        }
                    }
                    VisualDesign.DrawLabel(g,mutedState?Localization.T("popup.mixer.muted","已静音"):val+"%",new RectangleF(rect.Right-(valueWidth+8),rect.Y+4,valueWidth,sliderLabelHeight),VisualDesign.SubtitleFontSize,mutedState,mutedState?lowRed:detailColor,StringAlignment.Far);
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
                    var paintAudio=nav.AudioDeviceKey!=null&&!owner.AudioControlsAvailable?null:owner.Audio;
                    int? actual=paintAudio==null?null:paintAudio.OutputVolumePercent;
                    int? value=paintAudio==null?null:(nav.VolumePreview>=0?(int?)nav.VolumePreview:owner.DesiredVolume??actual);
                    int? clampedValue=value.HasValue?(int?)Math.Max(0,Math.Min(100,value.Value)):null;
                    int valueWidth=VisualDesign.LargeFont?48:40,sliderLabelHeight=VisualDesign.LargeFont?26:23;
                    string masterTitle=nav.VolumePreview>=0||owner.DesiredVolume.HasValue?Localization.T("popup.volume.pending","系统音量 · 待应用"):(nav.Page==PopupPage.VolumeMixer&&!String.IsNullOrEmpty(row.Detail)&&row.Detail!="未检测到系统输出"?Localization.Format("popup.volume.named","系统音量 · {0}",row.Detail):Localization.T("popup.volume.master","系统输出音量"));
                    VisualDesign.DrawLabel(g,masterTitle,new RectangleF(x,rect.Y+1,rect.Width-valueWidth-16,sliderLabelHeight),VisualDesign.DeviceNameFontSize,false,color,StringAlignment.Near);
                    VisualDesign.DrawLabel(g,clampedValue.HasValue?clampedValue+"%":"--",new RectangleF(rect.Right-(valueWidth+8),rect.Y+1,valueWidth,sliderLabelHeight),VisualDesign.SubtitleFontSize,false,detailColor,StringAlignment.Far);
                    var meter=VolumeTrack(rect);CompactRenderer.DrawVolumeTrack(g,meter,dark,clampedValue.GetValueOrDefault()/100f,0,row.Enabled?blue:muted);
                    float fill=clampedValue.HasValue?meter.Width*clampedValue.Value/100f:0;
                    if(clampedValue.HasValue) {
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
                    float maxTitleWidth=VisualDesign.LargeFont?142:118,valueReserve=VisualDesign.LargeFont?96:84;
                    float textWidth=String.IsNullOrEmpty(row.Value)?rect.Right-x-23:Math.Min(maxTitleWidth,rect.Right-x-valueReserve);
                    VisualDesign.DrawLabel(g,row.Text,new RectangleF(x,rect.Y+(String.IsNullOrEmpty(row.Detail)?0:1),textWidth,String.IsNullOrEmpty(row.Detail)?rect.Height:titleHeight),VisualDesign.DeviceNameFontSize,false,row.Id==204&&!(VisualDesign.HighContrast&&highlighted)?ThemePalette.LevelColor(10,dark):color,StringAlignment.Near);
                    if(!String.IsNullOrEmpty(row.Detail)){var lines=row.Detail.Split('\n');for(int i=0;i<lines.Length;i++)VisualDesign.DrawLabel(g,lines[i],new RectangleF(x,rect.Y+titleHeight+detailStep*i,rect.Right-x-24,detailStep),VisualDesign.SubtitleFontSize,false,detailColor,StringAlignment.Near);}
                    if(!String.IsNullOrEmpty(row.Value))VisualDesign.DrawLabel(g,row.Value,new RectangleF(x+textWidth,rect.Y,rect.Right-x-textWidth-19,rect.Height),VisualDesign.SubtitleFontSize,false,detailColor,StringAlignment.Far);
                    if(row.Selected)VisualDesign.DrawSymbol(g,"check",new RectangleF(rect.Right-22,rect.Y+(float)Math.Floor((rect.Height-14)/2),14,14),palette.SelectedForeground);
                    else if(row.Id==200||row.Id==201||row.Id==202||row.Id==203||row.Id==VolumeMixerEntryId||row.Id==ControlCenterEntryId||row.Id==DesktopPlacementEntryId||row.Id==7||row.Id==8)VisualDesign.DrawSymbol(g,row.Id==7?"back":"chevron",new RectangleF(rect.Right-18,rect.Y+(float)Math.Floor((rect.Height-12)/2),12,12),detailColor);
                }
                });
            }
            string notice=nav.Notice;
            var feedback=owner.GetFeedback();bool failure=false;
            if(String.IsNullOrEmpty(notice)&&(nav.Page==PopupPage.Audio||nav.Page==PopupPage.VolumeMixer)&&!String.IsNullOrEmpty(feedback.AudioFailure)){notice=feedback.AudioFailure;failure=true;}
            if(String.IsNullOrEmpty(notice)&&nav.Page==PopupPage.VolumeMixer&&!String.IsNullOrEmpty(feedback.SessionNotice))notice=feedback.SessionNotice;
            if(String.IsNullOrEmpty(notice)&&nav.Page==PopupPage.Audio&&feedback.ShowPendingHints&&(!String.IsNullOrEmpty(feedback.PendingOutput)||feedback.MicrophonePending))notice=Localization.T("popup.audio.pending_notice","等待Windows确认…");
            bool hasMixerSessions=nav.Page==PopupPage.VolumeMixer&&controls.Exists(delegate(PopupControl c){return c!=null&&c.Slider&&!String.IsNullOrEmpty(c.SessionKey);});
            bool hasMixerRoutePills=hasMixerSessions&&controls.Exists(delegate(PopupControl c){return c!=null&&c.Id>=SessionRouteIdBase&&c.Id<SessionRouteIdBase+64;});
            if(String.IsNullOrEmpty(notice))notice=nav.Page==PopupPage.Audio?Localization.T("popup.audio.mic_footer","静音状态来自Windows麦克风端点"):nav.Page==PopupPage.VolumeMixer?(hasMixerSessions?(hasMixerRoutePills?Localization.T("popup.mixer.footer_routes","点图标静音 · 点右侧设备标签独立指定输出"):Localization.T("popup.mixer.footer_mute","仅显示发声应用 · 点左侧图标静音")):""):"";
            VisualDesign.DrawLabel(g,notice,new RectangleF(13,size.Height-(VisualDesign.LargeFont?28:25),size.Width-26,VisualDesign.LargeFont?22:20),VisualDesign.SubtitleFontSize,false,failure?ThemePalette.LevelColor(10,dark):muted,StringAlignment.Near);
        }
    }
}
