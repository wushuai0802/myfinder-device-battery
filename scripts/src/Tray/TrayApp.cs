using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Collections.Generic;
using System.Windows.Forms;
using Microsoft.Win32;
using AtkBattery;

namespace AtkBatteryTray {
    public static class Style {
        static bool? systemDark;
        public static void InvalidateTheme(){systemDark=null;}
        public static bool TaskbarDark {get{
            if(!systemDark.HasValue)using(var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))systemDark=key!=null&&Convert.ToInt32(key.GetValue("SystemUsesLightTheme",1))==0;
            return systemDark.Value;
        }}
        public static bool Dark {
            get {
                var appearance=DeviceSettings.Current.Theme;
                if(appearance=="dark")return true;if(appearance=="light")return false;
                return TaskbarDark;
            }
        }
        public static GraphicsPath Round(RectangleF rect,float radius) {
            var p=new GraphicsPath();
            if(Single.IsNaN(rect.X)||Single.IsInfinity(rect.X)||Single.IsNaN(rect.Y)||Single.IsInfinity(rect.Y)||
               Single.IsNaN(rect.Width)||Single.IsInfinity(rect.Width)||Single.IsNaN(rect.Height)||Single.IsInfinity(rect.Height)||
               rect.Width<=0f||rect.Height<=0f)return p;
            if(Single.IsNaN(radius)||Single.IsInfinity(radius)||radius<=0f){p.AddRectangle(rect);return p;}
            float d=Math.Min(radius*2f,Math.Min(rect.Width,rect.Height));
            if(d<=0f){p.AddRectangle(rect);return p;}
            p.AddArc(rect.Left,rect.Top,d,d,180,90);p.AddArc(rect.Right-d,rect.Top,d,d,270,90);
            p.AddArc(rect.Right-d,rect.Bottom-d,d,d,0,90);p.AddArc(rect.Left,rect.Bottom-d,d,d,90,90);p.CloseFigure();return p;
        }
        public static void Text(Graphics g,string s,float size,FontStyle fontStyle,Color color,RectangleF rect,StringAlignment align) {
            using(var f=new Font("Segoe UI",size,fontStyle,GraphicsUnit.Pixel))
            using(var b=new SolidBrush(color))
            using(var sf=new StringFormat {Alignment=align,LineAlignment=StringAlignment.Center,Trimming=StringTrimming.EllipsisCharacter})
                g.DrawString(s,f,b,rect,sf);
        }
        public static void Pill(Graphics g,RectangleF rect,string label,bool selected,bool enabled,Color fg,Color muted,Color card) {
            Color fill=selected?Color.FromArgb(32,fg):card;
            Color text=enabled?fg:muted;
            using(var path=Round(rect,9))
            using(var b=new SolidBrush(fill))g.FillPath(b,path);
            using(var p=new Pen(Color.FromArgb(selected?90:35,text),1))
            using(var path=Round(new RectangleF(rect.X+.5f,rect.Y+.5f,rect.Width-1,rect.Height-1),9))g.DrawPath(p,path);
            Text(g,label,10,selected?FontStyle.Bold:FontStyle.Regular,text,rect,StringAlignment.Center);
        }
        public static void Ring(Graphics g,RectangleF rect,int? percent,bool charge,Color color) {
            using(var track=new Pen(Color.FromArgb(70,color),3.0f))
            using(var value=new Pen(color,3.0f)) {
                track.StartCap=LineCap.Round;track.EndCap=LineCap.Round;
                value.StartCap=LineCap.Round;value.EndCap=LineCap.Round;
                g.DrawArc(track,rect,-90,360);
                if(percent.HasValue && percent.Value>0)g.DrawArc(value,rect,-90,Math.Max(4,percent.Value*3.6f));
            }
            Text(g,percent.HasValue?percent.Value.ToString():"--",rect.Height*.27f,FontStyle.Bold,color,rect,StringAlignment.Center);
            if(charge) {
                using(var p=new Pen(color,1.1f))
                    g.DrawLines(p,new PointF[]{new PointF(rect.X+rect.Width*.58f,rect.Y+rect.Height*.16f),new PointF(rect.X+rect.Width*.42f,rect.Y+rect.Height*.53f),new PointF(rect.X+rect.Width*.61f,rect.Y+rect.Height*.53f),new PointF(rect.X+rect.Width*.45f,rect.Y+rect.Height*.88f)});
            }
        }
        public static Bitmap Tray(int? percent,bool charge,bool dark,bool stale,bool approximate=false) {
            return TrayGlyph.Render(percent,charge,dark,stale,SystemInformation.SmallIconSize.Width,approximate);
        }
    }
    public sealed class Details:Form {
        readonly TrayContext owner;
        readonly System.Windows.Forms.Timer animation=new System.Windows.Forms.Timer();
        object popupMotionHandle;
        Size targetSize=VisualDesign.PanelSize;
        readonly System.Windows.Forms.Timer layoutAnimation=new System.Windows.Forms.Timer();
        object layoutMotionHandle;
        readonly Stopwatch layoutClock=new Stopwatch();
        float headsetProgress,layoutStart,layoutTarget;
        HeadsetReading displayHeadset;
        AudioReading displayAudio;
        Point anchor;
        TrayPanelAnchor? updatedAnchor;
        string updatedNotice;
        readonly System.Windows.Forms.Timer updatedNoticeTimer=new System.Windows.Forms.Timer {Interval=6000};
        float animationProgress;
        float batteryProgress=1f;
        bool batteryOpening;
        readonly Stopwatch motionClock=new Stopwatch();
        float motionStart,motionTarget,motionDurationMs;
        bool closing;
        bool disposingPopup;
        int presentationEpoch;
        int presentationDepth;
        bool ignoreDeactivate;
        bool pinnedOpen;
        bool feedbackModal;
        FeedbackForm feedbackDialog;
        InlineDpiEditPopup inlineDpiPopup;
        ContextMenuStrip activeRouteMenu;
        readonly System.Windows.Forms.Timer deactivateRelease=new System.Windows.Forms.Timer();
        bool deferredDeactivation;
        int deactivationEpoch;
        long trayOpenGuardUntilMs;
        bool showcaseCountdown;
        IntPtr lastNativeDeactivatePeer;
        long lastNativeDeactivateMs=-10000;
        long trayOpenedAtMs;
        int openRefocusRetries;
        static readonly IntPtr HWND_TOPMOST=new IntPtr(-1);
        const uint SWP_NOMOVE=0x0002,SWP_NOSIZE=0x0001,SWP_SHOWWINDOW=0x0040;
        [DllImport("user32.dll",SetLastError=true)] static extern bool SetWindowPos(IntPtr hWnd,IntPtr hWndInsertAfter,int x,int y,int cx,int cy,uint flags);
        int hoverStage=-1;
        bool hoverRefresh;
        bool hoverSettings;
        float dpiScale=1f;
        int keyboardFocus=-1;
        bool keyboardFocusVisible;
        string keyboardFocusKey;
        int keyboardFocusIndex;
        int hoverAudio=-1;
        readonly PopupNavigation navigation=new PopupNavigation();
        int hoverAction=-1,pressedAction=-1;
        PopupControl pressedControl;
        PopupPage pressedPage;
        bool draggingVolume;
        bool draggingSessionVolume;
        bool volumeCollapsed;
        bool hideMainPanelVolume;
        string panelLayout;
        int gridControlScroll;
        string gridControlKey;
        bool gridFocusNeedsReveal;
        string volumeEndpoint;
        string draggingSessionKey,draggingSessionEndpoint;
        readonly Stopwatch sessionDragClock=new Stopwatch();
        string lastHoverTip;
        readonly System.Windows.Forms.Timer feedbackTimer=new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer pageAnimation=new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer showcaseAnimTimer=new System.Windows.Forms.Timer {Interval=100};
        readonly Dictionary<string,float> showcasePeaks=new Dictionary<string,float>(StringComparer.OrdinalIgnoreCase);
        float showcaseAmbientPhase;
        int showcasePeakBusy;
        readonly List<string> showcaseEndpoints = new List<string>();
        object showcaseMotionHandle;
        float showcaseFrameAccum;
        object pageMotionHandle;
        readonly Stopwatch pageClock=new Stopwatch();
        float pageProgress=1f;
        int pageStartHeight;
        readonly ToolTip controlTip=new ToolTip {InitialDelay=350,ReshowDelay=100,AutoPopDelay=2000,ShowAlways=true};
        byte frameAlpha=255;
        bool layeredRendering=true;
        bool renderPreviewSaved;
        string lastPresentedKey;
        [StructLayout(LayoutKind.Sequential)] struct NativePoint {public int X,Y;public NativePoint(int x,int y){X=x;Y=y;}}
        [StructLayout(LayoutKind.Sequential)] struct NativeSize {public int Width,Height;public NativeSize(int w,int h){Width=w;Height=h;}}
        [StructLayout(LayoutKind.Sequential,Pack=1)] struct NativeBlend {public byte Operation,Flags,Alpha,Format;}
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd,IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll",SetLastError=true)] static extern bool UpdateLayeredWindow(IntPtr hwnd,IntPtr destination,ref NativePoint position,ref NativeSize size,IntPtr source,ref NativePoint origin,int colorKey,ref NativeBlend blend,int flags);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint processId);
        [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd,int index);
        [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd,int index,IntPtr value);
        readonly Action<string> copyText,openLink;
        readonly Font popupFont=new Font("Segoe UI",9);
        public Details(TrayContext context,Action<string> copy=null,Action<string> open=null) {
            copyText=copy??Clipboard.SetText;openLink=open??new Action<string>(TrayContext.OpenExternalUrl);
            owner=context;FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;AutoScaleMode=AutoScaleMode.None;
            dpiScale=NativeDisplay.ScaleAt(Cursor.Position);
            Text=Localization.T("tray.details_title","设备电量与音频控制");AccessibleName=Text;
            displayHeadset=owner.Headset;displayAudio=owner.Audio;
            volumeCollapsed=DeviceSettings.Current.VolumeCollapsed;
            hideMainPanelVolume=DeviceSettings.Current.HideMainPanelVolume;
            panelLayout=DeviceSettings.Current.PanelLayout;
            headsetProgress=VisualDesign.HasAudioCard(displayHeadset,displayAudio)?1f:0f;
            layoutTarget=headsetProgress;
            targetSize=VisualDesign.PanelSizeFor(headsetProgress>0f,owner.Dpi);
            ClientSize=UiState.ScaleSize(targetSize,dpiScale);DoubleBuffered=true;Font=popupFont;
            animation.Interval=50;animation.Tick+=delegate {AdvanceAnimation();};
            layoutAnimation.Interval=50;layoutAnimation.Tick+=delegate {AdvanceLayout();};
            feedbackTimer.Interval=285;feedbackTimer.Tick+=delegate {if(disposingPopup||Disposing||IsDisposed)return;feedbackTimer.Stop();Invalidate();};
            updatedNoticeTimer.Tick+=delegate{if(disposingPopup||Disposing||IsDisposed)return;updatedNoticeTimer.Stop();updatedNotice=null;Invalidate();};
            pageAnimation.Interval=50;pageAnimation.Tick+=delegate {AdvancePage();};
            showcaseAnimTimer.Tick+=delegate {TickShowcaseAnimation();};
            VisibleChanged+=delegate {SyncShowcaseAnimTimer();};
            deactivateRelease.Interval=16;deactivateRelease.Tick+=delegate {CheckDeferredDeactivation();};
            Activated+=delegate {CancelDeferredDeactivation();};
            Deactivate+=delegate {HandleNativeDeactivate();};
            MouseCaptureChanged+=delegate {if(!Capture){CancelPointerInteraction();Invalidate();}};
            MouseDown+=delegate(object sender,MouseEventArgs e) {
                if(e.Button!=MouseButtons.Left||closing)return;
                keyboardFocusVisible=false;HidePointerTip();
                CancelPointerInteraction(false);
                pressedControl=PopupPages.Hit(ControlsForPage(),PanelPoint(e.Location));pressedPage=navigation.Page;
                pressedAction=pressedControl==null?-1:pressedControl.Id;
                if(pressedAction==240&&owner.Audio!=null){draggingVolume=true;volumeEndpoint=owner.Audio.VolumeEndpointId;navigation.VolumePreview=PopupPages.VolumeAt(pressedControl.Rect,PanelPoint(e.Location).X);Capture=true;}
                else if(pressedControl!=null&&pressedControl.Slider&&!String.IsNullOrEmpty(pressedControl.SessionKey)){
                    var pt=PanelPoint(e.Location);
                    if(pressedControl.Enabled&&PopupPages.IsAppSessionSliderHit(pressedControl.Rect,pt)){
                        draggingSessionVolume=true;draggingSessionKey=pressedControl.SessionKey;draggingSessionEndpoint=pressedControl.EndpointId;
                        int nextVal=PopupPages.VolumeAt(pressedControl,pt.X);
                        navigation.SessionVolumePreviewKey=draggingSessionKey;navigation.SessionVolumePreviewValue=nextVal;
                        sessionDragClock.Restart();
                        owner.SelectAppSessionVolume(draggingSessionEndpoint,draggingSessionKey,nextVal);
                        Capture=true;
                    }else{
                        pressedControl=null;pressedAction=-1;
                    }
                }
                Invalidate();
            };
            MouseUp+=delegate(object sender,MouseEventArgs e) {
                if(e.Button==MouseButtons.Right&&!closing){
                    var rightTarget=PopupPages.Hit(ControlsForPage(),PanelPoint(e.Location));
                    if(rightTarget!=null&&rightTarget.Id==PopupPages.SupporterBannerActionId){
                        TryOpenSupporterStripMenu(PointToScreen(e.Location));
                    }else if(rightTarget!=null&&rightTarget.Id>=3000&&rightTarget.DpiValue>0){
                        TryOpenInlineDpiEditor(rightTarget);
                    }else if((navigation.Page==PopupPage.VolumeMixer||IsInlineAppVolumeOpen)&&rightTarget!=null&&!String.IsNullOrEmpty(rightTarget.SessionKey)){
                        TryOpenAppSessionRouteMenu(rightTarget,PointToScreen(e.Location));
                    }
                    return;
                }
                if(e.Button!=MouseButtons.Left||closing)return;
                var target=PopupPages.Hit(ControlsForPage(),PanelPoint(e.Location));
                var pressed=pressedControl;var page=pressedPage;bool wasDragging=draggingVolume;bool wasDraggingSession=draggingSessionVolume;
                int value=navigation.VolumePreview;string endpoint=volumeEndpoint;
                string sessKey=draggingSessionKey,sessEndpoint=draggingSessionEndpoint;int sessVal=navigation.SessionVolumePreviewValue;
                HidePointerTip();
                CancelPointerInteraction();keyboardFocus=-1;keyboardFocusKey=null;
                // Releasing capture cancels the stored interaction synchronously.
                // Commit only the valid drag snapshot taken before that callback.
                if(wasDragging){if(pressed!=null&&pressed.Id==240&&page==navigation.Page&&value>=0&&value<=100&&VolumeTargetAvailable(endpoint))owner.SelectOutputVolume(endpoint,value);}
                else if(wasDraggingSession){if(pressed!=null&&page==navigation.Page&&!String.IsNullOrEmpty(sessKey)&&!String.IsNullOrEmpty(sessEndpoint)&&sessVal>=0&&sessVal<=100&&SessionEndpointAvailable(sessEndpoint))owner.SelectAppSessionVolume(sessEndpoint,sessKey,sessVal);}
                else if(target!=null&&pressed!=null&&PopupPages.SameAction(target,pressed)&&page==navigation.Page&&target.Rect==pressed.Rect&&target.VisibleRect==pressed.VisibleRect)PerformAction(target);
                Invalidate();
            };
            MouseMove+=delegate(object sender,MouseEventArgs e) {
                var point=PanelPoint(e.Location);
                if(draggingVolume&&pressedControl!=null){navigation.VolumePreview=PopupPages.VolumeAt(pressedControl.Rect,point.X);Invalidate();return;}
                if(draggingSessionVolume&&pressedControl!=null&&!String.IsNullOrEmpty(draggingSessionKey)){
                    int nextVal=PopupPages.VolumeAt(pressedControl,point.X);
                    if(nextVal!=navigation.SessionVolumePreviewValue){
                        navigation.SessionVolumePreviewValue=nextVal;
                        if((!sessionDragClock.IsRunning||sessionDragClock.ElapsedMilliseconds>=70)&&SessionEndpointAvailable(draggingSessionEndpoint)){
                            sessionDragClock.Restart();
                            owner.SelectAppSessionVolume(draggingSessionEndpoint,draggingSessionKey,nextVal);
                        }
                        Invalidate();
                    }
                    return;
                }
                var controls=ControlsForPage();var target=PopupPages.Hit(controls,point);int next=target==null?-1:target.Id;
                var tipTarget=target??controls.Find(delegate(PopupControl c){return c.VisibleRect.Contains(point);});
                string tip=tipTarget==null?null:tipTarget.Text+(String.IsNullOrEmpty(tipTarget.Value)?"":"："+tipTarget.Value)+(String.IsNullOrEmpty(tipTarget.Detail)?"":"\n"+tipTarget.Detail);
                if(navigation.Page!=PopupPage.Main&&point.Y>targetSize.Height-28){var feedback=owner.GetFeedback();tip=feedback.AudioFailure??feedback.DpiFailure??navigation.Notice;}
                if(next!=hoverAction||tip!=lastHoverTip){
                    hoverAction=next;hoverStage=next>=10&&next<18?next-10:-1;hoverAudio=next>=100&&next<=102?next-100:-1;hoverRefresh=next==0;hoverSettings=next==1;
                    lastHoverTip=tip;controlTip.SetToolTip(this,tip);Invalidate();
                }
                Cursor=target==null?Cursors.Default:NativeCursors.Hand;
            };
            MouseLeave+=delegate {lastHoverTip=null;hoverAction=-1;hoverStage=-1;hoverRefresh=false;hoverSettings=false;hoverAudio=-1;controlTip.SetToolTip(this,null);Cursor=Cursors.Default;Invalidate();};
            MouseDoubleClick+=delegate(object sender,MouseEventArgs e) {
                if(e.Button!=MouseButtons.Left||closing)return;
                var dblTarget=PopupPages.Hit(ControlsForPage(),PanelPoint(e.Location));
                if(dblTarget!=null&&dblTarget.Id>=3000&&dblTarget.DpiValue>0){
                    TryOpenInlineDpiEditor(dblTarget);
                }
            };
            MouseWheel+=delegate(object sender,MouseEventArgs e) {
                if(navigation.Page==PopupPage.VolumeMixer){
                    var controls=ControlsForPage();var hit=PopupPages.Hit(controls,PanelPoint(e.Location));
                    if(hit!=null&&hit.Id>=PopupPages.SessionMuteIdBase&&hit.Id<PopupPages.SessionMuteIdBase+64){
                        int sliderId=PopupPages.SessionSliderIdBase+(hit.Id-PopupPages.SessionMuteIdBase);
                        hit=controls.Find(delegate(PopupControl c){return c.Id==sliderId;});
                    }else if(hit!=null&&hit.Id>=PopupPages.SessionRouteIdBase&&hit.Id<PopupPages.SessionRouteIdBase+64){
                        int sliderId=PopupPages.SessionSliderIdBase+(hit.Id-PopupPages.SessionRouteIdBase);
                        hit=controls.Find(delegate(PopupControl c){return c.Id==sliderId;});
                    }
                    if(hit!=null&&hit.Enabled&&hit.Slider){
                        if(!String.IsNullOrEmpty(hit.SessionKey)){
                            int cur=hit.SessionVolumePercent>=0?hit.SessionVolumePercent:100;
                            SetSliderValue(hit,cur+(e.Delta>0?5:-5));
                            return;
                        }
                        if(hit.Id==240&&owner.Audio!=null&&owner.Audio.OutputVolumePercent.HasValue){
                            int cur=owner.DesiredVolume??owner.Audio.OutputVolumePercent.Value;
                            SetSliderValue(hit,cur+(e.Delta>0?2:-2));
                            return;
                        }
                    }
                    int pageBtnId=e.Delta<0?8:7;
                    var pageBtn=controls.Find(delegate(PopupControl c){return c.Id==pageBtnId&&c.Enabled;});
                    if(pageBtn!=null){
                        navigation.Offset=pageBtn.PageOffset>=0?pageBtn.PageOffset:Math.Max(0,navigation.Offset+(e.Delta<0?1:-1));
                        UpdateLayoutSize();Invalidate();
                    }
                    return;
                }
                if(IsInlineAppVolumeOpen){
                    var controls=ControlsForPage();var hit=PopupPages.Hit(controls,PanelPoint(e.Location));
                    if(hit!=null&&hit.Id>=PopupPages.SessionMuteIdBase&&hit.Id<PopupPages.SessionMuteIdBase+64){
                        int sliderId=PopupPages.SessionSliderIdBase+(hit.Id-PopupPages.SessionMuteIdBase);
                        hit=controls.Find(delegate(PopupControl c){return c.Id==sliderId;});
                    }
                    if(hit!=null&&hit.Enabled&&hit.Slider&&!String.IsNullOrEmpty(hit.SessionKey)){
                        int cur=hit.SessionVolumePercent>=0?hit.SessionVolumePercent:100;
                        SetSliderValue(hit,cur+(e.Delta>0?5:-5));
                        return;
                    }
                }
                if(navigation.Page!=PopupPage.Main){navigation.Offset=Math.Max(0,navigation.Offset+(e.Delta<0?1:-1));UpdateLayoutSize();Invalidate();}
                else if(MainUsesDeviceLayout){
                    if(VisualDesign.GridLayout){
                        var layout=MainWireless();var point=PanelPoint(e.Location);
                        if(layout.Grid.Viewport.Contains(point)){
                            int next=Math.Max(0,Math.Min(layout.Grid.MaximumScroll,gridControlScroll+(e.Delta<0?1:-1)*(VisualDesign.SelectionHeight+GridLayout.TitleHeight+8)));
                            if(next!=gridControlScroll){ClearGridPointer();gridControlScroll=next;AccessibilityNotifyClients(AccessibleEvents.LocationChange,-1);Invalidate();}return;
                        }
                        if(point.Y>=layout.Grid.Controls.Top)return;
                    }
                    CancelPointerInteraction();navigation.DeviceScroll=Math.Max(0,navigation.DeviceScroll+(e.Delta<0?1:-1)*(VisualDesign.GridLayout?2:1));
                    if(VisualDesign.GridLayout)navigation.DeviceScroll=MainWireless().Start;UpdateLayoutSize();ReconcileKeyboardFocus(ControlsForPage());Invalidate();
                }
            };
        }
        void CancelPointerInteraction(bool releaseCapture=true) {
            draggingVolume=false;draggingSessionVolume=false;navigation.VolumePreview=-1;navigation.SessionVolumePreviewKey=null;navigation.SessionVolumePreviewValue=-1;volumeEndpoint=null;draggingSessionKey=null;draggingSessionEndpoint=null;pressedControl=null;pressedAction=-1;pressedPage=navigation.Page;
            if(releaseCapture&&Capture)Capture=false;
        }
        void HidePointerTip(){
            bool hadTip=!String.IsNullOrEmpty(lastHoverTip);lastHoverTip=null;
            if(disposingPopup||Disposing||IsDisposed)return;
            if(hadTip&&IsHandleCreated)controlTip.Hide(this);
            controlTip.SetToolTip(this,null);
        }
        bool VolumeTargetAvailable(string endpoint){return owner.AudioControlsAvailable&&owner.Audio!=null&&owner.Audio.OutputVolumePercent.HasValue&&!String.IsNullOrEmpty(endpoint)&&AudioControl.SameId(endpoint,owner.Audio.VolumeEndpointId);}
        bool SessionEndpointAvailable(string endpoint){
            if(!owner.AudioControlsAvailable||owner.Audio==null||String.IsNullOrEmpty(endpoint))return false;
            if(AudioControl.SameId(endpoint,owner.Audio.VolumeEndpointId))return true;
            var devs=owner.Audio.Devices;
            if(devs!=null)for(int i=0;i<devs.Length;i++)if(devs[i]!=null&&devs[i].Flow==0&&AudioControl.SameId(devs[i].Id,endpoint))return true;
            return false;
        }
        void SetSliderValue(PopupControl control,int value){
            var audio=owner.Audio;
            if(control==null||!control.Enabled||!control.Slider||audio==null)return;
            int clamped=Math.Max(0,Math.Min(100,value));
            if(!String.IsNullOrEmpty(control.SessionKey)){
                if(SessionEndpointAvailable(control.EndpointId))owner.SelectAppSessionVolume(control.EndpointId,control.SessionKey,clamped);
                return;
            }
            if(VolumeTargetAvailable(audio.VolumeEndpointId))owner.SelectOutputVolume(audio.VolumeEndpointId,clamped);
        }
        void SyncAudioScope() {
            bool audioPage=navigation.Page==PopupPage.Audio;
            if(!audioPage){navigation.AudioDeviceKey=null;navigation.AudioDeviceName=null;}
            owner.SetAudioScope(audioPage?navigation.AudioDeviceKey:null);
        }
        Rectangle PanelWorkArea {get{return updatedAnchor.HasValue?updatedAnchor.Value.WorkArea:TrayPanelPlacement.WorkingArea(Screen.FromPoint(anchor));}}
        void ClearGridPointer(){CancelPointerInteraction();HidePointerTip();hoverAction=-1;hoverStage=-1;hoverAudio=-1;hoverRefresh=false;hoverSettings=false;Cursor=Cursors.Default;}
        string GridControlKey(WirelessLayout layout){
            var key=new StringBuilder();
            foreach(var group in layout.Grid.Groups){
                key.Append('|').Append(group.Card.Id).Append(':').Append(group.Audio).Append(':').Append(group.Count);
                if(group.Card.NativeMouse){key.Append(':').Append(owner.NativeDpiToken);foreach(var stage in group.Card.Dpi.Stages)key.Append(':').Append(stage.XDpi).Append('/').Append(stage.YDpi);}
                else if(!group.Audio){key.Append(':').Append(group.Card.Device.Dpi.TargetToken);foreach(int stage in WirelessLayout.EffectiveDpiStages(group.Card.Device))key.Append(':').Append(stage);}
            }
            return key.ToString();
        }
        WirelessLayout MainWireless(){
            var layout=WirelessLayout.Build(owner,navigation.DeviceScroll,(int)(PanelWorkArea.Height/dpiScale)-24,false,gridControlScroll,true);
            if(layout.Grid!=null){
                string key=GridControlKey(layout);
                if(key!=gridControlKey){if(gridControlKey!=null)ClearGridPointer();gridControlKey=key;layout.Grid.ScrollTo(0);gridFocusNeedsReveal=true;}
                if(gridControlScroll!=layout.Grid.ScrollOffset)gridFocusNeedsReveal=true;
                gridControlScroll=layout.Grid.ScrollOffset;navigation.DeviceScroll=layout.Start;
            }
            return layout;
        }
        PopupControl RevealGridControl(PopupControl control){
            if(control==null||!control.Viewport.HasValue||navigation.Page!=PopupPage.Main||!VisualDesign.GridLayout)return control;
            var layout=MainWireless();var group=layout.Grid.Groups.Find(delegate(GridControlGroup item){return item.Card.Id==control.DeviceKey&&item.Audio==(control.Id>=100&&control.Id<=102);});
            if(group==null)return null;
            var rect=RectangleF.Union(group.Title,group.Track);rect.Inflate(0,3);
            if(rect.Height>layout.Grid.Viewport.Height){rect=control.Rect;rect.Inflate(0,3);}
            int next=layout.Grid.RevealOffset(rect);
            if(next!=gridControlScroll){ClearGridPointer();gridControlScroll=next;AccessibilityNotifyClients(AccessibleEvents.LocationChange,-1);}
            return PopupPages.FindStable(ControlsForPage(),control.StableKey);
        }
        bool MainUsesDeviceLayout {get{return owner.UseWirelessLayout||VisualDesign.GridLayout;}}
        List<PopupControl> ControlsForPage(){
            float workHeight=PanelWorkArea.Height/dpiScale;
            navigation.MaximumHeight=(int)workHeight-24;
            int rowStep=VisualDesign.LargeFont?40:36;
            navigation.VisibleChoices=Math.Max(2,Math.Min(7,(int)((workHeight-88)/rowStep)-2));
            var controls=PopupPages.Build(owner,navigation,headsetProgress>.98f,navigation.Page==PopupPage.Main&&MainUsesDeviceLayout?MainWireless():null);
            if(navigation.Page==PopupPage.Main&&!MainUsesDeviceLayout){
                float top=VisualDesign.MouseCardHeight(owner.Dpi)+VisualDesign.SecondCardStep*headsetProgress+VisualDesign.CardGap;
                bool secondCard=headsetProgress>.98f||VisualDesign.AudioCardFor(owner.Headset,owner.Audio)!=null;
                float delta=top-VisualDesign.SystemVolumeRectFor(secondCard,owner.Dpi).Top;
                foreach(var control in controls)if(control.Id==240||control.Id==241||control.Id==PopupPages.VolumeMixerEntryId||control.Id==0||control.Id==1){var rectangle=control.Rect;rectangle.Offset(0,delta);control.Rect=rectangle;}
            }
            return controls;
        }
        void Go(PopupPage page) {
            pageStartHeight=targetSize.Height;string stable=keyboardFocusKey;int focus=keyboardFocus>=0?keyboardFocus:hoverAction;if(stable==null){var hovered=ControlsForPage().Find(delegate(PopupControl c){return c.Id==focus;});if(hovered!=null)stable=hovered.StableKey;}navigation.Go(page,focus,stable);SyncAudioScope();keyboardFocus=-1;keyboardFocusKey=null;StartPageMotion();
        }
        void OpenControlCenterAndClose(ControlCenterPage page,string deviceKey=null) {
            if(!disposingPopup&&!Disposing&&!IsDisposed&&Visible)CloseAnimated();
            owner.ShowControlCenterForDevice(page,deviceKey);
        }
        public void ShowPreferences(){OpenControlCenterAndClose(ControlCenterPage.Settings);}
        public void ShowVolumeMixer(){Go(PopupPage.VolumeMixer);owner.RefreshAudioSessions();}
        internal bool IsVolumeMixerOpen {get{return !IsDisposed&&navigation.Page==PopupPage.VolumeMixer;}}
        internal bool IsInlineAppVolumeOpen {get{return !IsDisposed&&navigation.Page==PopupPage.Main&&owner.UseWirelessLayout&&WirelessLayout.CanShowInlineAppVolume(owner);}}
        internal bool IsDraggingSessionVolume {get{return !IsDisposed&&draggingSessionVolume;}}
        internal void ClearSessionPreview(){if(draggingSessionVolume)CancelPointerInteraction();else{navigation.SessionVolumePreviewKey=null;navigation.SessionVolumePreviewValue=-1;}}
        internal string CurrentPage {get{return navigation.Page.ToString();}}
        void Back() {pageStartHeight=targetSize.Height;int returnedFocus=navigation.Back();string returnedKey=navigation.ReturnedFocusKey;SyncAudioScope();StartPageMotion();var controls=ControlsForPage();if(keyboardFocusVisible){keyboardFocus=returnedFocus;keyboardFocusKey=returnedKey;ReconcileKeyboardFocus(controls);if(navigation.Page==PopupPage.Main&&VisualDesign.GridLayout&&keyboardFocusKey!=null)FocusControl(PopupPages.FindStable(controls,keyboardFocusKey));}else{keyboardFocus=-1;keyboardFocusKey=null;}}
        void EnsurePopupMotion(){
            if(popupMotionHandle!=null||disposingPopup||Disposing||IsDisposed)return;
            popupMotionHandle=SharedMotionDriver.Subscribe(delegate(float dt){
                if(disposingPopup||Disposing||IsDisposed||!animation.Enabled){popupMotionHandle=null;return false;}
                AdvanceAnimation();
                bool keep=animation.Enabled&&!disposingPopup&&!Disposing&&!IsDisposed;
                if(!keep)popupMotionHandle=null;
                return keep;
            });
        }
        void StopPopupMotion(){
            animation.Stop();
            var h=popupMotionHandle;popupMotionHandle=null;
            if(h!=null)SharedMotionDriver.Unsubscribe(h);
        }
        void EnsureLayoutMotion(){
            if(layoutMotionHandle!=null||disposingPopup||Disposing||IsDisposed)return;
            layoutMotionHandle=SharedMotionDriver.Subscribe(delegate(float dt){
                if(disposingPopup||Disposing||IsDisposed||!layoutAnimation.Enabled){layoutMotionHandle=null;return false;}
                AdvanceLayout();
                bool keep=layoutAnimation.Enabled&&!disposingPopup&&!Disposing&&!IsDisposed;
                if(!keep)layoutMotionHandle=null;
                return keep;
            });
        }
        void StopLayoutMotion(){
            layoutAnimation.Stop();
            var h=layoutMotionHandle;layoutMotionHandle=null;
            if(h!=null)SharedMotionDriver.Unsubscribe(h);
        }
        void EnsurePageMotion(){
            if(pageMotionHandle!=null||disposingPopup||Disposing||IsDisposed)return;
            pageMotionHandle=SharedMotionDriver.Subscribe(delegate(float dt){
                if(disposingPopup||Disposing||IsDisposed||!pageAnimation.Enabled){pageMotionHandle=null;return false;}
                AdvancePage();
                bool keep=pageAnimation.Enabled&&!disposingPopup&&!Disposing&&!IsDisposed;
                if(!keep)pageMotionHandle=null;
                return keep;
            });
        }
        void StopPageMotion(){
            pageAnimation.Stop();
            var h=pageMotionHandle;pageMotionHandle=null;
            if(h!=null)SharedMotionDriver.Unsubscribe(h);
        }
        void AdvancePage(){
            if(disposingPopup||Disposing||IsDisposed||!pageAnimation.Enabled)return;
            float t=Math.Min(1f,(float)pageClock.Elapsed.TotalMilliseconds/160f);pageProgress=1f-(float)Math.Pow(1-t,3);
            if(t>=1f){pageProgress=1;StopPageMotion();}UpdateLayoutSize();Invalidate();
        }
        void StartPageMotion(){CancelPointerInteraction();hoverAction=-1;hoverStage=-1;hoverAudio=-1;hoverRefresh=false;hoverSettings=false;HidePointerTip();pageProgress=PopupPages.Reduced?1:0;pageClock.Restart();if(pageProgress==0){pageAnimation.Start();EnsurePageMotion();}UpdateLayoutSize();Invalidate();}
        void PerformAction(PopupControl control) {
            if(control==null||!control.Enabled||control.Information)return;
            HidePointerTip();
            int id=control.Id;
            if(control.DeviceKey=="empty"){if(!owner.GenericScanning)OpenControlCenterAndClose(ControlCenterPage.Devices);return;}
            if(id==241){CancelPointerInteraction();owner.SetVolumeCollapsed(!DeviceSettings.Current.VolumeCollapsed);return;}
            if(id==PopupPages.VolumeMixerEntryId){Go(PopupPage.VolumeMixer);owner.RefreshAudioSessions();return;}
            if(id==PopupPages.VolumeMixerRefreshId){owner.RefreshAudioSessions();return;}
            if(id>=PopupPages.SessionSliderIdBase&&id<PopupPages.SessionMuteIdBase&&!String.IsNullOrEmpty(control.SessionKey)){
                if(SessionEndpointAvailable(control.EndpointId))owner.ToggleAppSessionMute(control.EndpointId,control.SessionKey,!control.SessionMuted);
                return;
            }
            if(id>=PopupPages.SessionMuteIdBase&&id<PopupPages.SessionMuteIdBase+64&&!String.IsNullOrEmpty(control.SessionKey)){
                if(SessionEndpointAvailable(control.EndpointId))owner.ToggleAppSessionMute(control.EndpointId,control.SessionKey,!control.SessionMuted);
                return;
            }
            if(id>=PopupPages.SessionRouteIdBase&&id<PopupPages.SessionRouteIdBase+64&&!String.IsNullOrEmpty(control.SessionKey)){
                int px=(int)Math.Round(control.VisibleRect.Left*dpiScale);
                int py=(int)Math.Round(control.VisibleRect.Bottom*dpiScale);
                TryOpenAppSessionRouteMenu(control,PointToScreen(new Point(px,py)));
                return;
            }
            if(id==902||id==903){var layout=MainWireless();navigation.DeviceScroll=id==902?Math.Max(0,layout.Start-(layout.Grid==null?layout.Cards.Count:layout.Grid.VisibleRows*2)):layout.End;UpdateLayoutSize();Invalidate();return;}
            if(id>=1000&&id<3000) {
                if(id>=2000){owner.RefreshWireless(control.DeviceKey);return;}
                OpenControlCenterAndClose(ControlCenterPage.Devices,control.DeviceKey);return;
            }
            if(id==0||id==4||id==5){owner.RefreshDevice(id==4?"mouse":id==5?"headset":"all");return;}
            if(id==1){Go(PopupPage.More);return;}if(id==6){Back();return;}
            if(id>=10&&id<18){owner.SelectDpiStage(id-10,control.TargetToken);SchedulePendingHint();return;}
            if(id>=3000&&control.DpiValue>0){owner.SelectWirelessDpi(control.DeviceKey,control.TargetToken,control.DpiValue,control.StageIndex>=0?(int?)control.StageIndex:null);SchedulePendingHint();return;}
            if(id==100||id==101){owner.SelectAudioOutput(id==100?"speaker":"headset");SchedulePendingHint();return;}
            if(id==102){owner.ToggleMicrophoneMute();SchedulePendingHint();return;}
            if(id>=PopupPages.InputDeviceIdBase&&id<PopupPages.InputDeviceIdBase+16&&!String.IsNullOrEmpty(control.EndpointId)){owner.SelectAudioInput(control.EndpointId);SchedulePendingHint();return;}
            if(id>=PopupPages.ShowcaseOutputIdBase&&id<PopupPages.ShowcaseOutputIdBase+20&&!String.IsNullOrEmpty(control.EndpointId)){owner.SelectAudioOutputById(control.EndpointId);SchedulePendingHint();return;}
            if(id>=PopupPages.ShowcaseMicMuteIdBase&&id<PopupPages.ShowcaseMicMuteIdBase+20&&!String.IsNullOrEmpty(control.EndpointId)){owner.ToggleAudioEndpointMute(control.EndpointId,!control.Checked);SchedulePendingHint();return;}
            if(id>=PopupPages.ShowcaseInputDefaultIdBase&&id<PopupPages.ShowcaseInputDefaultIdBase+20&&!String.IsNullOrEmpty(control.EndpointId)){owner.SelectAudioInput(control.EndpointId);SchedulePendingHint();return;}
            if(id==PopupPages.SupporterBannerActionId){owner.OpenSupporterHonorFromPopup();Close();return;}
            if(id>=PopupPages.ShowcaseActionIdBase&&id<PopupPages.ShowcaseActionIdBase+40&&!String.IsNullOrEmpty(control.DeviceKey)){
                var sc=DeviceSettings.FindShowcaseDevice(DeviceSettings.Current,control.DeviceKey);
                if(sc!=null){
                    string act=ShowcaseDeviceEntry.NormalizeActionType(sc.ActionType);
                    if(act=="url"&&ShowcaseDeviceEntry.IsSafeActionUrl(sc.ActionTarget)){
                        try{openLink(sc.ActionTarget.Trim());Close();}catch(Exception ex){SafeDiagnostic.Transition("showcase_action","url_err:"+ex.GetType().Name);Notice("无法打开链接");}
                        return;
                    }
                    if(act=="scene"&&!String.IsNullOrWhiteSpace(sc.ActionTarget)){
                        string msg=owner.ToggleManualScene(sc.ActionTarget.Trim());
                        if(!String.IsNullOrEmpty(msg))Notice(msg);
                        Invalidate();
                        return;
                    }
                    if(act=="photo"){
                        string imgPath=CustomDeviceCardImageStore.ResolveCardImagePath(DeviceSettings.Current,sc.Id);
                        string imgFit=CustomDeviceCardImageStore.ResolveCardImageFit(DeviceSettings.Current,sc.Id);
                        var badge=SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);
                        ignoreDeactivate=true;CancelDeferredDeactivation();
                        try{
                            using(var insp=new ShowcaseInspectorDialog(sc.Clone(),imgPath,imgFit,badge,Style.Dark,delegate{owner.OpenSupporterHonorFromPopup();})){insp.ShowDialog(this);}
                        }finally{ignoreDeactivate=false;}
                        return;
                    }
                }
                OpenControlCenterAndClose(ControlCenterPage.Devices,control.DeviceKey);return;
            }
            if(id==2){OpenControlCenterAndClose(ControlCenterPage.Devices,"native:mouse");return;}
            if(id==3){OpenControlCenterAndClose(ControlCenterPage.Devices,"native:headset");return;}
            if(id==200){navigation.AudioDeviceKey=null;navigation.AudioDeviceName=null;Go(PopupPage.Audio);owner.RefreshAudioDevices();return;}
            if(id==201||id==203){OpenControlCenterAndClose(ControlCenterPage.Settings);return;}
            if(id==PopupPages.DismissReaderNotice){owner.DismissReaderFailure();SyncDevices();return;}
            if(id==202){OpenControlCenterAndClose(ControlCenterPage.Diagnostics);return;}
            if(id==204){owner.ExitThread();return;}
            if(id==260){owner.OpenUpdate();return;}if(id==261){owner.CheckUpdates();return;}
            if(id==206||id==207){OpenControlCenterAndClose(ControlCenterPage.Devices);return;}
            if(id==PopupPages.ControlCenterEntryId||id==PopupPages.DesktopPlacementEntryId){
                var pref=DeviceSettings.Current;
                bool onlySkinPlugin=(pref==null||pref.DesktopWidget==null||!pref.DesktopWidget.Enabled)&&(pref==null||pref.TaskbarOverlay==null||!pref.TaskbarOverlay.Enabled)&&SkinPluginLauncher.IsRunning();
                OpenControlCenterAndClose(id==PopupPages.DesktopPlacementEntryId?(onlySkinPlugin?ControlCenterPage.DesktopPlugins:ControlCenterPage.Placement):ControlCenterPage.Devices);
                return;
            }
            if(id==205){owner.RefreshAudioDevices();return;}
            try {
                var pref=DeviceSettings.Current;
                if(id==252){
                    navigation.DeviceScroll=0;
                    DeviceSettings.SetDeviceHidden(pref,control.DeviceKey,!pref.HiddenDeviceIds.Contains(control.DeviceKey));
                }
                else if(id==7||id==8){navigation.Offset=control.PageOffset>=0?control.PageOffset:Math.Max(0,navigation.Offset+(id==7?-navigation.VisibleChoices:navigation.VisibleChoices));UpdateLayoutSize();Invalidate();return;}
                else if(id==250){copyText(owner.DiagnosticSummary());navigation.Notice="已复制诊断摘要（不含序列号和路径）";Invalidate();return;}
                else if(id==AdaptationEvidence.ActionId){ExportAdaptationEvidence();return;}
                else if(id==258){ShowFeedback();return;}
                else if(id==262){ShowMyFeedback();return;}
                else return;
                owner.SavePreferences(pref);owner.ConfigurationChanged(false);UpdateLayoutSize();Invalidate();
            }catch(Exception error){navigation.Notice="未保存："+error.Message;Invalidate();}
        }
        void TryOpenAppSessionRouteMenu(PopupControl target,Point screenPoint){
            if(target==null||closing||disposingPopup||Disposing||IsDisposed||String.IsNullOrEmpty(target.SessionKey)||owner.Audio==null)return;
            var audio=owner.Audio;
            var renderDevices=AppAudioPolicy.ActiveRenderDevices(audio);
            if(renderDevices.Length==0)return;
            CloseAppSessionRouteMenu();
            var menu=new ContextMenuStrip();
            string curRouted=String.IsNullOrWhiteSpace(target.SessionRoutedEndpointId)?null:target.SessionRoutedEndpointId.Trim();
            string srcEp=target.EndpointId;
            string sessKey=target.SessionKey;
            var defItem=new ToolStripMenuItem("跟随系统默认") {Checked=curRouted==null};
            defItem.Click+=delegate{owner.SelectAppSessionOutput(srcEp,sessKey,null);};
            menu.Items.Add(defItem);
            menu.Items.Add(new ToolStripSeparator());
            for(int i=0;i<renderDevices.Length;i++){
                var dev=renderDevices[i];
                string epId=dev.Id;
                string label=String.IsNullOrWhiteSpace(dev.Name)?epId:dev.Name;
                if(!String.IsNullOrEmpty(audio.HeadsetId)&&AudioControl.SameId(audio.HeadsetId,epId))label+="（耳机）";
                else if(!String.IsNullOrEmpty(audio.SpeakerId)&&AudioControl.SameId(audio.SpeakerId,epId))label+="（扬声器）";
                bool isSel=curRouted!=null&&AudioControl.SameId(curRouted,epId);
                var item=new ToolStripMenuItem(label) {Checked=isSel};
                item.Click+=delegate{owner.SelectAppSessionOutput(srcEp,sessKey,epId);};
                menu.Items.Add(item);
            }
            ThemedContextMenu.Apply(menu);
            activeRouteMenu=menu;
            ignoreDeactivate=true;
            CancelDeferredDeactivation();
            menu.Closed+=delegate{
                if(activeRouteMenu==menu)activeRouteMenu=null;
                if(!disposingPopup&&!Disposing&&!IsDisposed&&IsHandleCreated){
                    try{
                        BeginInvoke((MethodInvoker)delegate{
                            ignoreDeactivate=false;
                            try{if(!menu.IsDisposed)menu.Dispose();}catch(Exception ex){SafeDiagnostic.Transition("app_route_menu","dispose:"+ex.GetType().Name);}
                        });
                        return;
                    }catch(Exception ex){SafeDiagnostic.Transition("app_route_menu","close_invoke:"+ex.GetType().Name);}
                }
                ignoreDeactivate=false;
                try{if(!menu.IsDisposed)menu.Dispose();}catch(Exception ex){SafeDiagnostic.Transition("app_route_menu","dispose_direct:"+ex.GetType().Name);}
            };
            try{
                menu.Show(screenPoint);
            }catch(Exception ex){
                if(activeRouteMenu==menu)activeRouteMenu=null;
                ignoreDeactivate=false;
                SafeDiagnostic.Transition("app_route_menu","show:"+ex.GetType().Name);
                try{if(!menu.IsDisposed)menu.Dispose();}catch(Exception dex){SafeDiagnostic.Transition("app_route_menu","dispose_err:"+dex.GetType().Name);}
            }
        }
        void CloseAppSessionRouteMenu(){
            var menu=activeRouteMenu;
            activeRouteMenu=null;
            if(menu!=null&&!menu.IsDisposed){
                try{menu.Close();}catch(Exception ex){SafeDiagnostic.Transition("app_route_menu","close_active:"+ex.GetType().Name);}
                try{if(!menu.IsDisposed)menu.Dispose();}catch(Exception ex){SafeDiagnostic.Transition("app_route_menu","dispose_active:"+ex.GetType().Name);}
            }
        }
        void TryOpenInlineDpiEditor(PopupControl target){
            if(target==null||closing||IsDisposed||!owner.CanEditWirelessDpiValue(target.DeviceKey,target.TargetToken))return;
            var dev=Array.Find(owner.WirelessDevices,delegate(WirelessDevice d){return d!=null&&d.Id==target.DeviceKey;});
            if(dev==null||dev.Dpi==null)return;
            CloseInlineDpiEditor();
            int px=(int)Math.Round(target.VisibleRect.Left*dpiScale);
            int py=(int)Math.Round(target.VisibleRect.Top*dpiScale);
            int pw=Math.Max(36,(int)Math.Round(target.VisibleRect.Width*dpiScale));
            int ph=Math.Max(20,(int)Math.Round(target.VisibleRect.Height*dpiScale));
            Point screenTopLeft=PointToScreen(new Point(px,py));
            var anchorRect=new Rectangle(screenTopLeft.X,screenTopLeft.Y,pw,ph);
            string devId=target.DeviceKey;
            string token=target.TargetToken;
            int? stageIdx=target.StageIndex>=0?(int?)target.StageIndex:null;
            ignoreDeactivate=true;
            CancelDeferredDeactivation();
            inlineDpiPopup=new InlineDpiEditPopup(
                anchorRect,
                target.DpiValue>0?target.DpiValue:(dev.Dpi.Current??800),
                dev.Dpi.EffectiveMinDpi,
                dev.Dpi.EffectiveMaxDpi,
                dev.Dpi.EffectiveStepDpi,
                Style.Dark,
                dpiScale,
                delegate(int val,bool snapped){
                    ignoreDeactivate=false;
                    inlineDpiPopup=null;
                    owner.EditWirelessDpiValue(devId,token,val,stageIdx);
                    SchedulePendingHint();
                    if(snapped&&!IsDisposed)Notice("已自动对齐至 "+val+" DPI");
                },
                delegate{
                    ignoreDeactivate=false;
                    inlineDpiPopup=null;
                });
            inlineDpiPopup.FormClosed+=delegate{
                ignoreDeactivate=false;
                inlineDpiPopup=null;
            };
            inlineDpiPopup.Show(this);
        }
        void CloseInlineDpiEditor(){
            var pop=inlineDpiPopup;
            inlineDpiPopup=null;
            if(pop!=null&&!pop.IsDisposed){
                try{pop.CancelAndClose();}catch(Exception ex){SafeDiagnostic.Transition("inline_dpi_edit","close_popup:"+ex.GetType().Name);}
            }
        }
        void SchedulePendingHint(){feedbackTimer.Stop();feedbackTimer.Start();}
        internal void Notice(string text){navigation.Notice=text;Invalidate();}
        internal void NoticeUpdated(){if(disposingPopup||Disposing||IsDisposed)return;updatedNotice=Localization.Format("tray.updated_notice","已更新到 {0}",AppRuntime.Version);updatedNoticeTimer.Stop();updatedNoticeTimer.Start();Invalidate();}
        void ShowFeedback(){
            using(var dialog=new FeedbackForm(owner.CreateFeedbackReport(),false,Style.Dark,copyText,openLink,feedbackReplies:owner.FeedbackReplies,openMyFeedback:owner.OpenMyFeedback)){
                feedbackDialog=dialog;feedbackModal=true;ignoreDeactivate=true;CancelDeferredDeactivation();
                try{dialog.ShowDialog(this);}finally{feedbackModal=false;ignoreDeactivate=false;}
                feedbackDialog=null;
                if(!disposingPopup&&!Disposing&&!IsDisposed)dialog.OpenRequestedHistory();
            }
        }
        internal bool ActivateFeedback(){
            if(!feedbackModal||feedbackDialog==null||feedbackDialog.IsDisposed)return false;
            feedbackDialog.Activate();feedbackDialog.BringToFront();return true;
        }
        void ShowMyFeedback(){
            owner.OpenMyFeedback();
        }
        void ExportAdaptationEvidence() {
            if (owner.IsAdaptationExportBusy) return;
            owner.ExportAdaptationEvidenceFromHost(this, delegate(string msg) {
                if (!IsDisposed) Notice(msg);
            }, delegate {
                string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                using (var dialog = new SaveFileDialog {
                    Title = "导出适配资料",
                    Filter = "接口资料 (*.txt)|*.txt",
                    DefaultExt = "txt",
                    FileName = "myfinder-hid-inventory.txt",
                    InitialDirectory = (!String.IsNullOrWhiteSpace(desktopDir) && Directory.Exists(desktopDir)) ? desktopDir : "",
                    RestoreDirectory = true
                }) {
                    ignoreDeactivate = true;
                    CancelDeferredDeactivation();
                    try {
                        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
                    } finally {
                        ignoreDeactivate = false;
                    }
                }
            });
        }
        void EditAlias(bool mouse,string deviceKey=null,string groupKey=null) {
            var pref=DeviceSettings.Current;
            using(var dialog=new ThemedAliasDialog(groupKey!=null?"托盘图标名称":deviceKey!=null?"设备显示名称":mouse?"鼠标显示名称":"耳机显示名称",groupKey!=null?TrayConfiguration.Name(pref,groupKey):deviceKey!=null?(pref.DeviceAliases.ContainsKey(deviceKey)?pref.DeviceAliases[deviceKey]:"无线设备"):mouse?pref.MouseAlias:pref.HeadsetAlias,groupKey!=null?12:32)) {
                var input=dialog.Input;ignoreDeactivate=true;
                try {if(dialog.ShowDialog(this)==DialogResult.OK){pref=DeviceSettings.Current;if(groupKey!=null){TrayConfiguration.Rename(pref,groupKey,input.Text);owner.SavePreferences(pref);}else {if(deviceKey!=null)pref.DeviceAliases[deviceKey]=input.Text;else if(mouse)pref.MouseAlias=input.Text;else pref.HeadsetAlias=input.Text;DeviceSettings.SaveConfiguration(pref);}owner.ConfigurationChanged(false);}}
                finally{ignoreDeactivate=false;}
            }
        }
        PointF PanelPoint(Point point) {return UiState.LogicalPoint(point,dpiScale);}
        protected override bool ProcessCmdKey(ref Message message,Keys keys) {
            if(keys==Keys.Escape||keys==Keys.Tab||keys==(Keys.Tab|Keys.Shift)||keys==Keys.Left||keys==Keys.Right||keys==Keys.Up||keys==Keys.Down||keys==Keys.Enter||keys==Keys.Space){keyboardFocusVisible=true;HidePointerTip();}
            if(keys==Keys.Escape){if(navigation.Page==PopupPage.Main){pinnedOpen=false;CloseAnimated();}else Back();return true;}
            var controls=ControlsForPage();ReconcileKeyboardFocus(controls);var targets=new List<PopupControl>();foreach(var control in controls)if(control.Id>=0&&control.Enabled&&!control.Information)targets.Add(control);
            if(navigation.Page==PopupPage.Main&&VisualDesign.GridLayout){
                var layout=MainWireless();var tiles=targets.FindAll(delegate(PopupControl c){return !c.Viewport.HasValue&&c.Rect.Bottom<=layout.Grid.Controls.Top;});var current=tiles.Find(delegate(PopupControl c){return c.StableKey==keyboardFocusKey;});
                if((current!=null||keyboardFocusKey==null)&&(keys==Keys.Left||keys==Keys.Right||keys==Keys.Up||keys==Keys.Down)){
                    int dy=keys==Keys.Up?-1:keys==Keys.Down?1:0;var next=GridLayout.Spatial(tiles,current,keys==Keys.Left?-1:keys==Keys.Right?1:0,dy);
                    if(next==current&&current!=null&&dy!=0&&(dy<0?layout.Start>0:layout.End<layout.All.Count)){
                        int index=layout.All.FindIndex(delegate(WirelessCard card){return card.Id==current.DeviceKey;});string id=layout.All[Math.Max(0,Math.Min(layout.All.Count-1,index+dy*2))].Id;
                        navigation.DeviceScroll=Math.Max(0,layout.Start+dy*2);CancelPointerInteraction();UpdateLayoutSize();next=ControlsForPage().Find(delegate(PopupControl c){return c.DeviceKey==id&&(c.Id==2||c.Id==3||c.Id==200||c.Id>=1000&&c.Id<2000);});
                    }
                    FocusControl(next);return true;
                }
                if(current!=null&&keys==Keys.Tab){FocusControl(targets.Find(delegate(PopupControl c){return c.Viewport.HasValue||c.Rect.Top>=layout.Grid.Controls.Top;}));return true;}
            }
            if(keyboardFocus==240&&(keys==Keys.Left||keys==Keys.Right)&&owner.Audio!=null&&owner.Audio.OutputVolumePercent.HasValue){var slider=controls.Find(delegate(PopupControl row){return row.Id==240&&row.Enabled&&row.Slider;});if(slider!=null)SetSliderValue(slider,(owner.DesiredVolume??owner.Audio.OutputVolumePercent.Value)+(keys==Keys.Left?-2:2));return true;}
            if(keyboardFocus>=PopupPages.SessionSliderIdBase&&keyboardFocus<PopupPages.SessionMuteIdBase&&(keys==Keys.Left||keys==Keys.Right)){
                var slider=controls.Find(delegate(PopupControl row){return row.Id==keyboardFocus&&row.Enabled&&row.Slider&&!String.IsNullOrEmpty(row.SessionKey);});
                if(slider!=null){SetSliderValue(slider,(slider.SessionVolumePercent>=0?slider.SessionVolumePercent:100)+(keys==Keys.Left?-5:5));return true;}
            }
            if(keys==Keys.Tab||keys==(Keys.Tab|Keys.Shift)||keys==Keys.Right||keys==Keys.Left) {
                if(targets.Count==0)return true;int direction=keys==(Keys.Tab|Keys.Shift)||keys==Keys.Left?-1:1,index=targets.FindIndex(delegate(PopupControl c){return c.StableKey==keyboardFocusKey;});
                FocusControl(targets[(index<0?(direction>0?0:targets.Count-1):(index+direction+targets.Count)%targets.Count)]);return true;
            }
            if(keys==Keys.Enter||keys==Keys.Space) {
                var target=RevealGridControl(PopupPages.FindStable(controls,keyboardFocusKey));if(target!=null&&target.Enabled&&!target.Information)PerformAction(target);
                return true;
            }
            return base.ProcessCmdKey(ref message,keys);
        }
        void FocusControl(PopupControl control){if(navigation.Page==PopupPage.Main&&VisualDesign.GridLayout&&control!=null)control=RevealGridControl(PopupPages.FindStable(ControlsForPage(),control.StableKey));keyboardFocusVisible=true;HidePointerTip();keyboardFocus=control==null?-1:control.Id;keyboardFocusKey=control==null?null:control.StableKey;keyboardFocusIndex=control==null?0:ControlsForPage().FindIndex(delegate(PopupControl c){return c.StableKey==control.StableKey;});AccessibilityNotifyClients(AccessibleEvents.Focus,-1);Invalidate();}
        void ReconcileKeyboardFocus(List<PopupControl> controls){if(keyboardFocus<0&&keyboardFocusKey==null)return;if(keyboardFocusKey==null){var previous=controls.Find(delegate(PopupControl c){return c.Id==keyboardFocus;});if(previous!=null)keyboardFocusKey=previous.StableKey;}
            var next=navigation.Page==PopupPage.Main&&VisualDesign.GridLayout?PopupPages.FindStable(controls,keyboardFocusKey):PopupPages.ReconcileFocus(controls,keyboardFocusKey,keyboardFocusIndex);keyboardFocus=next==null?-1:next.Id;keyboardFocusKey=next==null?null:next.StableKey;}
        protected override AccessibleObject CreateAccessibilityInstance(){return new PopupAccessibility(this,ControlsForPage,delegate{return keyboardFocus;},PerformAction,delegate{return dpiScale;},FocusControl,SetSliderValue);}
        protected override void WndProc(ref Message message) {
            if(message.Msg==0x0006){
                if((message.WParam.ToInt64()&0xFFFF)==0){
                    lastNativeDeactivatePeer=message.LParam;
                    lastNativeDeactivateMs=NowMonotonicMs();
                }else{
                    lastNativeDeactivatePeer=IntPtr.Zero;
                }
            }
            if(message.Msg==0x001F){CancelPointerInteraction();Invalidate();}
            if(message.Msg==0x02E0){dpiScale=Math.Max(1f,(message.WParam.ToInt64()&0xffff)/96f);UpdateLayoutSize();Invalidate();}
            base.WndProc(ref message);
        }
        int AudioAtPoint(PointF point) {
            if(headsetProgress<.98f||displayAudio==null)return -1;
            if(displayAudio.SpeakerAvailable&&VisualDesign.SpeakerOutputRectFor(owner.Dpi).Contains(point))return 0;
            if(displayAudio.HeadsetAvailable&&VisualDesign.HeadsetOutputRectFor(owner.Dpi).Contains(point))return 1;
            if(displayAudio.MicrophoneAvailable&&displayAudio.MicrophoneMuted.HasValue&&VisualDesign.MicrophoneMuteRectFor(owner.Dpi).Contains(point))return 2;
            return -1;
        }
        public void SyncDevices() {
            if(disposingPopup||Disposing||IsDisposed||closing)return;
            bool layoutChanged=panelLayout!=DeviceSettings.Current.PanelLayout;panelLayout=DeviceSettings.Current.PanelLayout;
            if(layoutChanged){CancelPointerInteraction();gridControlScroll=0;gridControlKey=null;gridFocusNeedsReveal=true;}
            bool hideVolChanged=hideMainPanelVolume!=DeviceSettings.Current.HideMainPanelVolume;hideMainPanelVolume=DeviceSettings.Current.HideMainPanelVolume;
            bool volumeChanged=hideVolChanged||volumeCollapsed!=DeviceSettings.Current.VolumeCollapsed;volumeCollapsed=DeviceSettings.Current.VolumeCollapsed;
            if(draggingVolume&&(!VolumeTargetAvailable(volumeEndpoint)||navigation.Page==PopupPage.Main&&(volumeCollapsed||hideMainPanelVolume)))CancelPointerInteraction();
            if(draggingSessionVolume&&(!SessionEndpointAvailable(draggingSessionEndpoint)||(navigation.Page!=PopupPage.VolumeMixer&&!IsInlineAppVolumeOpen)))CancelPointerInteraction();
            if(volumeChanged){StopPageMotion();pageProgress=1;}
            if(!volumeChanged&&(MainUsesDeviceLayout||layoutChanged)&&navigation.Page==PopupPage.Main&&!pageAnimation.Enabled&&!PopupPages.Reduced&&(MainUsesDeviceLayout?MainWireless().Size.Height:VisualDesign.PanelSizeFor(VisualDesign.HasAudioCard(owner.Headset,owner.Audio),owner.Dpi).Height)!=targetSize.Height){pageStartHeight=targetSize.Height;pageProgress=0;pageClock.Restart();pageAnimation.Start();EnsurePageMotion();}
            bool visible=VisualDesign.HasAudioCard(owner.Headset,owner.Audio);
            displayAudio=owner.Audio;if(visible||headsetProgress==0f)displayHeadset=owner.Headset;
            float next=visible?1f:0f;
            if(next!=layoutTarget) {
                layoutStart=headsetProgress;layoutTarget=next;
                if(PopupPages.Reduced){headsetProgress=next;StopLayoutMotion();UpdateLayoutSize();}
                else{layoutClock.Restart();layoutAnimation.Start();EnsureLayoutMotion();}
            } else UpdateLayoutSize();
            var controls=ControlsForPage();ReconcileKeyboardFocus(controls);
            if(gridFocusNeedsReveal){gridFocusNeedsReveal=false;if(keyboardFocusVisible&&keyboardFocusKey!=null)FocusControl(PopupPages.FindStable(controls,keyboardFocusKey));}
            AccessibilityNotifyClients(AccessibleEvents.Reorder,-1);
            if(layoutChanged&&!layeredRendering)UpdateFallbackRegion();
            Invalidate();
        }
        void UpdateLayoutSize() {
            Size mouse=VisualDesign.PanelSizeFor(false,owner.Dpi),both=VisualDesign.PanelSizeFor(true,owner.Dpi);
            targetSize=new Size(mouse.Width,mouse.Height+(int)Math.Round((both.Height-mouse.Height)*headsetProgress));
            var layout = navigation.Page == PopupPage.Main && MainUsesDeviceLayout ? MainWireless() : null;
            if (layout != null) targetSize = layout.Size;
            SyncShowcaseForLayout(layout);
            if(navigation.Page!=PopupPage.Main)targetSize=PopupPages.SizeFor(ControlsForPage());
            if(pageProgress<1f)targetSize.Height=(int)Math.Round(pageStartHeight+(targetSize.Height-pageStartHeight)*pageProgress);
            Size physical=UiState.ScaleSize(targetSize,dpiScale);
            var area=PanelWorkArea;
            int maxW=Math.Max(1,area.Width),maxH=Math.Max(1,area.Height);
            physical=new Size(Math.Max(1,Math.Min(physical.Width,maxW)),Math.Max(1,Math.Min(physical.Height,maxH)));
            if(ClientSize!=physical) {
                ClientSize=physical;
                if(!layeredRendering)UpdateFallbackRegion();
            }
            PositionForSize((int)Math.Round((1-animationProgress)*6));
        }
        void UpdateFallbackRegion() {
            Region mask;
            int panelWidth=VisualDesign.PanelWidth;
            bool hideVol=DeviceSettings.Current!=null&&DeviceSettings.Current.HideMainPanelVolume;
            if(navigation.Page==PopupPage.Main&&VisualDesign.GridLayout){
                mask=new Region();mask.MakeEmpty();var layout=MainWireless();foreach(var card in layout.Cards)using(var shape=Style.Round(card.Tile,VisualDesign.MainCardRadius))mask.Union(shape);
                using(var shape=Style.Round(layout.Grid.Controls,VisualDesign.MainCardRadius))mask.Union(shape);
                using(var shape=Style.Round(new RectangleF(0,VisualDesign.FooterCardTop(layout.Footer),panelWidth,VisualDesign.FooterCardHeight+(layout.ReaderNotice?WirelessLayout.ReaderNoticeHeight:0)),VisualDesign.MainCardRadius))mask.Union(shape);
            }else if(navigation.Page==PopupPage.Main&&VisualDesign.RingLayout) {
                var layout=owner.UseWirelessLayout?MainWireless():null;
                float fallbackBottom=VisualDesign.MouseCardHeight(owner.Dpi)+VisualDesign.SecondCardStep*headsetProgress+(hideVol?0:(VisualDesign.DeviceGap+VisualDesign.CurrentSystemVolumeHeight));
                float bottom=layout!=null?(layout.InlineApps?layout.InlineAppsBottom:layout.VolumeRect.Bottom):fallbackBottom;
                using(var shape=Style.Round(new RectangleF(0,0,panelWidth,bottom),14))mask=new Region(shape);
                bool notice=layout!=null&&layout.ReaderNotice;
                float footerTop=layout!=null?layout.Footer:bottom+VisualDesign.MainFooterGap;
                using(var shape=Style.Round(new RectangleF(0,VisualDesign.FooterCardTop(footerTop),panelWidth,VisualDesign.FooterCardHeight+(notice?WirelessLayout.ReaderNoticeHeight:0)),VisualDesign.MainCardRadius))mask.Union(shape);
            }else if(navigation.Page==PopupPage.Main&&owner.UseWirelessLayout) {
                mask=new Region();mask.MakeEmpty();var layout=MainWireless();foreach(var card in layout.Cards)using(var shape=Style.Round(new RectangleF(0,card.Top,panelWidth,card.Height),VisualDesign.MainCardRadius))mask.Union(shape);
                if(layout.HasVolume)using(var shape=Style.Round(layout.VolumeRect,VisualDesign.MainCardRadius))mask.Union(shape);
                using(var shape=Style.Round(new RectangleF(0,VisualDesign.FooterCardTop(layout.Footer),panelWidth,VisualDesign.FooterCardHeight+(layout.ReaderNotice?WirelessLayout.ReaderNoticeHeight:0)),VisualDesign.MainCardRadius))mask.Union(shape);
            }else{
            int mouse=VisualDesign.MouseCardHeight(owner.Dpi),headsetTop=mouse+8;
            using(var shape=Style.Round(new RectangleF(0,0,targetSize.Width,navigation.Page==PopupPage.Main?mouse:targetSize.Height),navigation.Page==PopupPage.Main?VisualDesign.MainCardRadius:VisualDesign.PanelRadius))mask=new Region(shape);
            if(navigation.Page==PopupPage.Main) {
                float height=Math.Max(1,VisualDesign.HeadsetCardHeight*headsetProgress);
                if(headsetProgress>0f)using(var shape=Style.Round(new RectangleF(0,headsetTop,targetSize.Width,height),Math.Min(VisualDesign.MainCardRadius,height/2)))mask.Union(shape);
                float volumeTop=mouse+VisualDesign.SecondCardStep*headsetProgress+VisualDesign.CardGap;
                float footerBase=hideVol?(mouse+VisualDesign.SecondCardStep*headsetProgress):(volumeTop+VisualDesign.CurrentSystemVolumeHeight);
                if(!hideVol)using(var shape=Style.Round(new RectangleF(0,volumeTop,targetSize.Width,VisualDesign.CurrentSystemVolumeHeight),VisualDesign.MainCardRadius))mask.Union(shape);
                using(var shape=Style.Round(new RectangleF(0,VisualDesign.FooterCardTop(footerBase),targetSize.Width,VisualDesign.FooterCardHeight),VisualDesign.MainCardRadius))mask.Union(shape);
            }
            }
            using(var transform=new Matrix()){transform.Scale(dpiScale,dpiScale);mask.Transform(transform);}
            var previous=Region;Region=mask;if(previous!=null)previous.Dispose();
        }
        void AdvanceLayout() {
            if(disposingPopup||Disposing||IsDisposed)return;
            float elapsed=Math.Min(1f,(float)layoutClock.Elapsed.TotalMilliseconds/160f);
            float eased=1f-(float)Math.Pow(1f-elapsed,3);
            headsetProgress=layoutStart+(layoutTarget-layoutStart)*eased;
            if(elapsed>=1f){headsetProgress=layoutTarget;StopLayoutMotion();layoutClock.Stop();if(headsetProgress==0f){displayHeadset=owner.Headset;displayAudio=owner.Audio;}}
            UpdateLayoutSize();Invalidate();
        }
        protected override bool ShowWithoutActivation {get{return false;}}
        protected override CreateParams CreateParams {
            get {var p=base.CreateParams;p.ExStyle|=0x80|0x80000;return p;}
        }
        void TryOpenSupporterStripMenu(Point screenPoint){
            if(disposingPopup||Disposing||IsDisposed||closing)return;
            CloseAppSessionRouteMenu();
            var pref=DeviceSettings.Current;
            var badge=SupporterBadgeVerifier.ResolveActive(pref);
            var menu=new ContextMenuStrip();
            if(badge!=null){
                var openItem=new ToolStripMenuItem("打开支持者荣誉卡片");
                openItem.Click+=delegate{owner.OpenSupporterHonorFromPopup();Close();};
                menu.Items.Add(openItem);
                menu.Items.Add(new ToolStripSeparator());
                string curTheme=SupporterBadgeVerifier.EffectiveCardTheme(pref!=null?pref.SupporterBadgeTheme:null,badge);
                string[] themeCodes=SupporterBadgeVerifier.AllCardThemes;
                var themeMenu=new ToolStripMenuItem("切换卡片质感");
                for(int i=0;i<themeCodes.Length;i++){
                    string tc=themeCodes[i];
                    var ti=new ToolStripMenuItem(SupporterBadgeVerifier.LabelForCardTheme(tc)){Checked=String.Equals(curTheme,tc,StringComparison.OrdinalIgnoreCase)};
                    ti.Click+=delegate{
                        var next=DeviceSettings.Current;
                        next.SupporterBadgeTheme=tc;
                        owner.SavePreferences(next);
                        owner.ConfigurationChanged(false);
                        Invalidate();
                    };
                    themeMenu.DropDownItems.Add(ti);
                }
                menu.Items.Add(themeMenu);
                string curMode=AudioBindings.NormalizePopupSupporterMode(pref!=null?pref.PopupSupporterMode:null);
                var modeCard=new ToolStripMenuItem("展示形态：迷你典藏卡"){Checked=curMode=="card"};
                modeCard.Click+=delegate{var next=DeviceSettings.Current;next.PopupSupporterMode="card";owner.SavePreferences(next);owner.ConfigurationChanged(false);UpdateLayoutSize();Invalidate();};
                var modeCompact=new ToolStripMenuItem("展示形态：底栏轻徽标"){Checked=curMode=="compact"};
                modeCompact.Click+=delegate{var next=DeviceSettings.Current;next.PopupSupporterMode="compact";owner.SavePreferences(next);owner.ConfigurationChanged(false);UpdateLayoutSize();Invalidate();};
                var modeOff=new ToolStripMenuItem("隐藏托盘荣誉条"){Checked=curMode=="off"};
                modeOff.Click+=delegate{var next=DeviceSettings.Current;next.PopupSupporterMode="off";owner.SavePreferences(next);owner.ConfigurationChanged(false);UpdateLayoutSize();Invalidate();};
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(modeCard);menu.Items.Add(modeCompact);menu.Items.Add(modeOff);
            }else{
                var infoItem=new ToolStripMenuItem("了解支持者典藏权益");
                infoItem.Click+=delegate{owner.OpenSupporterHonorFromPopup();Close();};
                menu.Items.Add(infoItem);
                if(SupporterTrialManager.IsTrialActive){
                    var stopItem=new ToolStripMenuItem("退出今日典藏体验");
                    stopItem.Click+=delegate{SupporterTrialManager.StopTrial();UpdateLayoutSize();Invalidate();};
                    menu.Items.Add(stopItem);
                }
            }
            ThemedContextMenu.Apply(menu);
            activeRouteMenu=menu;
            ignoreDeactivate=true;
            CancelDeferredDeactivation();
            menu.Closed+=delegate{
                if(activeRouteMenu==menu)activeRouteMenu=null;
                if(!disposingPopup&&!Disposing&&!IsDisposed){
                    try{BeginInvoke((MethodInvoker)delegate{if(!feedbackModal)ignoreDeactivate=false;menu.Dispose();});return;}
                    catch(Exception ex){SafeDiagnostic.Transition("supporter_menu","close_invoke:"+ex.GetType().Name);}
                }
                if(!feedbackModal)ignoreDeactivate=false;
                menu.Dispose();
            };
            try{menu.Show(screenPoint);}
            catch(Exception ex){
                SafeDiagnostic.Transition("supporter_menu","show:"+ex.GetType().Name);
                if(activeRouteMenu==menu)activeRouteMenu=null;
                if(!feedbackModal)ignoreDeactivate=false;
                menu.Dispose();
            }
        }
        internal bool LivePopupHandle {get{return !disposingPopup&&!Disposing&&!IsDisposed&&IsHandleCreated&&owner!=null&&owner.OwnsDetails(this);}}
        int BeginPresentation(){presentationEpoch++;ignoreDeactivate=true;CancelDeferredDeactivation();return presentationEpoch;}
        void QueueOpeningGuardRelease(int epoch) {
            if(presentationDepth!=0||!LivePopupHandle||epoch!=presentationEpoch)return;IntPtr handle=Handle;
            BeginInvoke((MethodInvoker)delegate {if(LivePopupHandle&&epoch==presentationEpoch&&Handle==handle&&!feedbackModal)ignoreDeactivate=false;});
        }
        protected override void OnHandleDestroyed(EventArgs e) {
            presentationEpoch++;CancelDeferredDeactivation();base.OnHandleDestroyed(e);
        }
        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);if(ignoreDeactivate)QueueOpeningGuardRelease(presentationEpoch);
        }
        public void OpenAnimated(bool fromLauncher=false) {OpenAnimatedCore(fromLauncher,null);}
        internal void OpenFromTray(Point point){OpenAnimatedCore(false,null,point);}
        internal void OpenAtTrayAnchor(TrayPanelAnchor placement){OpenAnimatedCore(false,placement);}
        internal void OpenUpdated(TrayPanelAnchor placement){OpenAnimatedCore(false,placement);}
        void OpenAnimatedCore(bool fromLauncher,TrayPanelAnchor? placement,Point? click=null) {
            if(disposingPopup||Disposing||IsDisposed)return;
            presentationDepth++;
            try {
                BeginPresentation();trayOpenedAtMs=NowMonotonicMs();trayOpenGuardUntilMs=trayOpenedAtMs+600;openRefocusRetries=0;lastNativeDeactivatePeer=IntPtr.Zero;lastNativeDeactivateMs=-10000;updatedAnchor=placement;anchor=placement.HasValue?placement.Value.Point:click??owner.CursorPosition();
                if(!placement.HasValue&&fromLauncher){var screen=PanelWorkArea;anchor=new Point(screen.Right-24,screen.Top+16);}
                dpiScale=NativeDisplay.ScaleAt(anchor);closing=false;ResetPage();ignoreDeactivate=true;TopMost=true;pinnedOpen=DeviceSettings.Current.PinHoverCardOnClick;animationProgress=0;BeginBatteryOpening();
                frameAlpha=3;PositionForSize(6);Show();Activate();if(IsHandleCreated){SetWindowPos(Handle,HWND_TOPMOST,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_SHOWWINDOW);SetForegroundWindow(Handle);}if(owner.DiagnosticsEnabled)SafeDiagnostic.Transition("tray_popup","open ccOpen="+owner.ControlCenterOpen+" pinned="+pinnedOpen);owner.PanelOpened();AnimateTo(1f,190f);
            } finally {
                // Native Show/Activate can pump HandleCreated callbacks before setup finishes.
                // Keep deactivation guarded until the outermost presentation has returned.
                presentationDepth--;if(presentationDepth==0)QueueOpeningGuardRelease(presentationEpoch);
            }
        }
        void PositionForSize(int slideY) {
            if(updatedAnchor.HasValue){var placement=updatedAnchor.Value;Location=TrayPanelPlacement.Position(anchor,placement.WorkArea,Size,placement.Edge);return;}
            var screen=PanelWorkArea;
            int margin=(int)Math.Round(8*dpiScale);
            int x=Math.Max(screen.Left+margin,Math.Min(anchor.X-Width/2,screen.Right-Width-margin));
            int topFloor=Math.Max(screen.Top+(int)Math.Round(12*dpiScale),anchor.Y+(int)Math.Round(26*dpiScale));
            int y=anchor.Y<screen.Top+100*dpiScale?topFloor:anchor.Y-Height-(int)(14*dpiScale);
            y+=(int)Math.Round(slideY*dpiScale);
            y=Math.Max(screen.Top+margin,Math.Min(y,screen.Bottom-Height-margin));
            // A size-capped panel may have less than a full margin available.
            Location=new Point(Math.Max(screen.Left,Math.Min(x,screen.Right-Width)),Math.Max(screen.Top,Math.Min(y,screen.Bottom-Height)));
        }
        public void Reveal() {
            if(disposingPopup||Disposing||IsDisposed)return;
            presentationDepth++;
            try {
                BeginPresentation();trayOpenedAtMs=NowMonotonicMs();trayOpenGuardUntilMs=trayOpenedAtMs+600;openRefocusRetries=0;lastNativeDeactivatePeer=IntPtr.Zero;lastNativeDeactivateMs=-10000;ResetPage();TopMost=true;
                pinnedOpen=DeviceSettings.Current.PinHoverCardOnClick;
                if(closing){closing=false;SyncShowcaseAnimTimer();BeginBatteryOpening();owner.PanelOpened();AnimateTo(1f,190f);}
                Show();Activate();if(IsHandleCreated){SetWindowPos(Handle,HWND_TOPMOST,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_SHOWWINDOW);SetForegroundWindow(Handle);}if(owner.DiagnosticsEnabled)SafeDiagnostic.Transition("tray_popup","reveal ccOpen="+owner.ControlCenterOpen+" pinned="+pinnedOpen);
            } finally {presentationDepth--;if(presentationDepth==0)QueueOpeningGuardRelease(presentationEpoch);}
        }
        internal bool IsClosing {get{return closing;}}
        internal bool IsPinnedOpen {get{return pinnedOpen;}}
        internal void SetPinnedOpen(bool pinned) {
            pinnedOpen=pinned;
            if(pinned)CancelDeferredDeactivation();
            Invalidate();
        }
        internal void TogglePinnedOpen() {SetPinnedOpen(!pinnedOpen);}
        internal bool DeferredDeactivationPending {get{return deferredDeactivation;}}
        static long NowMonotonicMs(){return Stopwatch.GetTimestamp()*1000L/Math.Max(1L,Stopwatch.Frequency);}
        bool IsOwnProcessOrShellWindow(IntPtr hwnd,out string classTag){
            if(hwnd==IntPtr.Zero){classTag="zero";return true;}
            uint pid=0;
            GetWindowThreadProcessId(hwnd,out pid);
            string cls="";
            try{
                var sb=new StringBuilder(64);
                GetClassName(hwnd,sb,sb.Capacity);
                cls=sb.ToString();
            }catch(Exception ex){SafeDiagnostic.Transition("tray_deactivate","cls_check:"+ex.GetType().Name);}
            try{
                if(pid==(uint)Process.GetCurrentProcess().Id){classTag="own:"+cls;return true;}
                if(cls=="Shell_TrayWnd"||cls=="Shell_SecondaryTrayWnd"||cls=="NotifyIconOverflowWindow"||cls=="TopLevelWindowForOverflowXamlIsland"||cls=="XamlExplorerHostIslandWindow_WASDK"||cls=="Windows.UI.Core.CoreWindow"||cls=="TrayNotifyWnd"||cls=="MyFinderApp"||cls=="MyDockAPP"||cls=="MyDockFinderCaptureHwnd"){
                    classTag="shell:"+cls;
                    return true;
                }
                if(pid!=0){
                    using(var proc=Process.GetProcessById((int)pid)){
                        string pname=proc.ProcessName??"";
                        if(String.Equals(pname,"Dock_64",StringComparison.OrdinalIgnoreCase)||String.Equals(pname,"Mydock",StringComparison.OrdinalIgnoreCase)||String.Equals(pname,"MyFinder",StringComparison.OrdinalIgnoreCase)){
                            classTag="dock:"+cls;
                            return true;
                        }
                    }
                }
            }catch(Exception ex){SafeDiagnostic.Transition("tray_deactivate","fg_check:"+ex.GetType().Name);}
            classTag=String.IsNullOrEmpty(cls)?"other":"other:"+cls;
            return false;
        }
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder className,int maxCount);
        internal void HandleNativeDeactivate(){
            if(pinnedOpen||ignoreDeactivate||closing||!LivePopupHandle)return;
            long nowMs=NowMonotonicMs();
            bool isNativeWmActivate=(nowMs-lastNativeDeactivateMs)<=50;
            string peerTag="na",fgTag="na";
            if(isNativeWmActivate&&nowMs<trayOpenGuardUntilMs){
                IntPtr peer=lastNativeDeactivatePeer;
                IntPtr fg=GetForegroundWindow();
                bool peerAllowed=IsOwnProcessOrShellWindow(peer,out peerTag);
                bool fgAllowed=IsOwnProcessOrShellWindow(fg,out fgTag);
                bool peerOrFgAllowed=peerAllowed||fgAllowed;
                Point cur=owner.CursorPosition();
                bool nearAnchor=Math.Abs(cur.X-anchor.X)<=56&&Math.Abs(cur.Y-anchor.Y)<=56;
                var cc=owner.ActiveControlCenter;
                bool userClickedCc=!nearAnchor&&owner.LeftButtonPressed&&cc!=null&&!cc.IsDisposed&&cc.Visible&&cc.Bounds.Contains(cur);
                if(peerOrFgAllowed&&!userClickedCc){
                    if(owner.DiagnosticsEnabled)SafeDiagnostic.Transition("tray_popup","deact_suppress dt="+(nowMs-trayOpenedAtMs)+" peer="+peerTag+" fg="+fgTag+" retry="+openRefocusRetries);
                    if(openRefocusRetries<3){
                        openRefocusRetries++;
                        IntPtr h=Handle;
                        int epoch=presentationEpoch;
                        try{
                            BeginInvoke((MethodInvoker)delegate{
                                if(LivePopupHandle&&!closing&&Handle==h&&epoch==presentationEpoch&&!feedbackModal){
                                    Activate();
                                    SetWindowPos(h,HWND_TOPMOST,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_SHOWWINDOW);
                                    SetForegroundWindow(h);
                                }
                            });
                        }catch(Exception ex){SafeDiagnostic.Transition("tray_deactivate","refocus:"+ex.GetType().Name);}
                    }
                    return;
                }
            }else if(isNativeWmActivate&&owner.DiagnosticsEnabled){
                IsOwnProcessOrShellWindow(lastNativeDeactivatePeer,out peerTag);
                IsOwnProcessOrShellWindow(GetForegroundWindow(),out fgTag);
            }
            if(owner.DiagnosticsEnabled&&isNativeWmActivate){
                SafeDiagnostic.Transition("tray_popup","deact_pass dt="+(nowMs-trayOpenedAtMs)+" peer="+peerTag+" fg="+fgTag+" left="+owner.LeftButtonPressed);
            }
            HandleDeactivation();
        }
        internal void HandleDeactivation() {
            if(pinnedOpen||ignoreDeactivate||closing||!LivePopupHandle)return;
            CancelPointerInteraction();
            CancelDeferredDeactivation();
            // A tray press can deactivate us before NotifyIcon receives MouseDown.
            // Keep the popup until release so that press can capture a close intent.
            deferredDeactivation=true;
            if(owner.LeftButtonPressed)deactivateRelease.Start();
            else CheckDeferredDeactivation();
        }
        internal void CancelDeferredDeactivation() {
            deferredDeactivation=false;deactivationEpoch++;
            if(!disposingPopup&&!Disposing&&!IsDisposed)deactivateRelease.Stop();
        }
        internal void CheckDeferredDeactivation() {
            if(!LivePopupHandle){CancelDeferredDeactivation();return;}
            if(!deferredDeactivation||owner.LeftButtonPressed)return;
            deactivateRelease.Stop();int epoch=deactivationEpoch,shown=presentationEpoch;IntPtr handle=Handle;
            BeginInvoke((MethodInvoker)delegate {
                if(LivePopupHandle&&Handle==handle&&shown==presentationEpoch&&deferredDeactivation&&epoch==deactivationEpoch){owner.RecordDetailsDeactivateClose();CloseAnimated();}
            });
        }
        public void CloseAnimated() {
            if(disposingPopup||Disposing||IsDisposed)return;
            pinnedOpen=false;CloseAppSessionRouteMenu();CancelPointerInteraction();HidePointerTip();CancelDeferredDeactivation();if(closing)return;closing=true;SyncShowcaseAnimTimer();batteryOpening=false;batteryProgress=1;owner.SetAudioScope(null);owner.PanelClosed();AnimateTo(0f,135f);
        }
        public void ToggleAnimated() {
            if(closing)Reveal();
            else CloseAnimated();
        }
        void ResetPage(){updatedNotice=null;updatedNoticeTimer.Stop();CancelPointerInteraction();gridControlScroll=0;gridControlKey=null;gridFocusNeedsReveal=false;navigation.Reset();SyncAudioScope();keyboardFocus=-1;keyboardFocusKey=null;keyboardFocusVisible=false;hoverAction=-1;hoverStage=-1;hoverAudio=-1;hoverRefresh=false;hoverSettings=false;HidePointerTip();StopPageMotion();pageProgress=1;UpdateLayoutSize();}
        void BeginBatteryOpening(){batteryOpening=!PopupPages.Reduced;batteryProgress=batteryOpening?0:1;}
        void AnimateTo(float target,float durationMs) {
            if(PopupPages.Reduced){animationProgress=target;batteryOpening=false;batteryProgress=1;frameAlpha=target>0? (byte)255:(byte)0;StopPopupMotion();motionClock.Stop();if(target==0&&closing){Hide();Dispose();return;}if(!layeredRendering)Opacity=1;Invalidate();return;}
            motionStart=animationProgress;motionTarget=target;
            motionDurationMs=Math.Max(60f,durationMs*Math.Abs(target-animationProgress));
            motionClock.Restart();animation.Start();EnsurePopupMotion();
        }
        void AdvanceAnimation() {
            AdvanceMotion((float)motionClock.Elapsed.TotalMilliseconds);
        }
        void AdvanceMotion(float elapsedMs) {
            if(disposingPopup||Disposing||IsDisposed||!animation.Enabled)return;
            bool reduced=PopupPages.Reduced;
            float progress=reduced?1:Math.Min(1f,elapsedMs/motionDurationMs);
            float eased;
            if(!reduced&&motionTarget>motionStart&&SharedMotionDriver.MotionEnabled){
                float rawSpring=SpringChannel.EvaluateStepResponse(elapsedMs/1000f,SpringParams.PopupOpen);
                float endSpring=Math.Max(0.85f,SpringChannel.EvaluateStepResponse(motionDurationMs/1000f,SpringParams.PopupOpen));
                eased=progress>=1f?1f:Math.Max(0f,Math.Min(1.03f,rawSpring/endSpring));
            }else{
                eased=1f-(float)Math.Pow(1f-progress,3);
            }
            animationProgress=motionStart+(motionTarget-motionStart)*eased;
            if(batteryOpening){batteryProgress=VisualDesign.BatteryOpeningProgress(elapsedMs,reduced);if(batteryProgress>=1)batteryOpening=false;}
            if(progress>=1f){animationProgress=motionTarget;if(!batteryOpening){StopPopupMotion();motionClock.Stop();}}
            if(animationProgress<=0f&&closing){Hide();Dispose();return;}
            float rawAlpha=Math.Max(0f,Math.Min(1f,animationProgress));
            float alphaT=motionTarget>motionStart?(1f-(1f-rawAlpha)*(1f-rawAlpha)):rawAlpha;
            PositionForSize((int)Math.Round((1-animationProgress)*8));frameAlpha=(byte)Math.Round(3+252*alphaT);
            if(!layeredRendering)Opacity=.01+.99*alphaT;
            Invalidate();
        }
        void StartShowcaseMotion(){
            if(showcaseMotionHandle!=null||disposingPopup||Disposing||IsDisposed)return;
            showcaseFrameAccum=0f;
            showcaseMotionHandle=SharedMotionDriver.Subscribe(delegate(float dt){
                if(disposingPopup||Disposing||IsDisposed||!Visible||closing||navigation.Page!=PopupPage.Main||PopupPages.Reduced||!SharedMotionDriver.MotionEnabled){
                    showcaseMotionHandle=null;
                    showcaseFrameAccum=0f;
                    return false;
                }
                float clamped=Math.Min(0.05f,Math.Max(0.001f,dt));
                showcaseAmbientPhase=(showcaseAmbientPhase+clamped/4.4f)%1f;
                showcaseFrameAccum+=clamped;
                if(showcaseFrameAccum>=0.0155f){
                    showcaseFrameAccum=0f;
                    Invalidate();
                }
                return true;
            });
        }
        void StopShowcaseMotion(){
            showcaseFrameAccum=0f;
            var h=showcaseMotionHandle;showcaseMotionHandle=null;
            if(h!=null)SharedMotionDriver.Unsubscribe(h);
        }
        void SyncShowcaseAnimTimer() {
            SyncShowcaseForLayout(!disposingPopup && !Disposing && !IsDisposed && Visible && !closing &&
                navigation.Page == PopupPage.Main && MainUsesDeviceLayout ? MainWireless() : null);
        }

        void SyncShowcaseForLayout(WirelessLayout layout) {
            showcaseEndpoints.Clear();
            bool glow = false;
            bool countdown = false;
            if (layout != null && Visible && !closing && !disposingPopup && !Disposing && !IsDisposed) {
                var badge = SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);
                countdown = layout.HasSupporterStrip && badge == null && SupporterTrialManager.IsTrialActive;
                bool motion = !PopupPages.Reduced && SharedMotionDriver.MotionEnabled;
                // Cards excludes hidden, merged and off-page entries. Only visible meters need samples.
                foreach (var card in layout.Cards) {
                    var sd = card.Showcase;
                    if (sd == null || card.Hidden) continue;
                    if (motion && SupporterTrialManager.EffectiveAmbientStyleForUser(sd, badge) != "none") glow = true;
                    if (!card.ShowcaseAudio || !sd.HasAudioCapability) continue;
                    string role = ShowcaseDeviceEntry.NormalizeAudioRole(sd.AudioRole);
                    var input = role == "output" ? null : WirelessLayout.FindAudioEndpoint(owner.Audio, sd.InputEndpointId, 1);
                    var output = role == "input" ? null : WirelessLayout.FindAudioEndpoint(owner.Audio, sd.OutputEndpointId, 0);
                    // The renderer shows a static muted glyph even for a combo device.
                    if (input != null && input.Muted == true) continue;
                    if (input != null) AddShowcaseEndpoint(sd.InputEndpointId);
                    if (output != null && output.Muted != true) AddShowcaseEndpoint(sd.OutputEndpointId);
                }
            }
            if (glow) StartShowcaseMotion();
            else StopShowcaseMotion();
            if (showcaseEndpoints.Count == 0) showcasePeaks.Clear();
            showcaseCountdown = countdown;
            // Motion already has a frame driver. A trial with no meters needs only whole seconds.
            if (showcaseEndpoints.Count == 0 && !countdown) {
                showcaseAnimTimer.Stop();
                return;
            }
            showcaseAnimTimer.Interval = showcaseEndpoints.Count > 0 ? 100 : 1000;
            if (!showcaseAnimTimer.Enabled) showcaseAnimTimer.Start();
        }

        void AddShowcaseEndpoint(string id) {
            if (!String.IsNullOrWhiteSpace(id) && !showcaseEndpoints.Contains(id.Trim())) showcaseEndpoints.Add(id.Trim());
        }

        void TickShowcaseAnimation() {
            if (disposingPopup || Disposing || IsDisposed || !Visible || closing ||
                navigation.Page != PopupPage.Main || !MainUsesDeviceLayout) {
                SyncShowcaseForLayout(null);
                return;
            }
            if (showcaseCountdown) {
                if (!SupporterTrialManager.IsTrialActive) UpdateLayoutSize();
                Invalidate();
            }
            if (showcaseEndpoints.Count == 0 || Interlocked.CompareExchange(ref showcasePeakBusy, 1, 0) != 0) return;
            var ids = new List<string>(showcaseEndpoints);
            ThreadPool.QueueUserWorkItem(delegate {
                Dictionary<string, float> raw = null;
                try { raw = AudioControl.TryReadEndpointPeaks(ids); }
                catch (Exception ex) { SafeDiagnostic.Transition("showcase_peak", "read:" + ex.GetType().Name); }
                finally { Interlocked.Exchange(ref showcasePeakBusy, 0); }
                if (raw == null || disposingPopup || Disposing || IsDisposed) return;
                try {
                    BeginInvoke((MethodInvoker)delegate {
                        if (disposingPopup || Disposing || IsDisposed || !Visible || closing || navigation.Page != PopupPage.Main) return;
                        bool changed = false;
                        foreach (var kv in raw) {
                            if (!showcaseEndpoints.Contains(kv.Key)) continue;
                            float prev;
                            showcasePeaks.TryGetValue(kv.Key, out prev);
                            float smoothed = Math.Max(kv.Value, prev * 0.72f);
                            if (smoothed < 0.01f) smoothed = 0f;
                            if (prev != smoothed) {
                                showcasePeaks[kv.Key] = smoothed;
                                changed = true;
                            }
                        }
                        if (changed) Invalidate();
                    });
                } catch (Exception ex) { SafeDiagnostic.Transition("showcase_peak", "invoke:" + ex.GetType().Name); }
            });
        }
        protected override void Dispose(bool disposing) {
            bool ownedCleanup=disposing&&!disposingPopup;
            if(ownedCleanup){disposingPopup=true;StopShowcaseMotion();showcaseAnimTimer.Stop();showcaseAnimTimer.Dispose();CloseAppSessionRouteMenu();CloseInlineDpiEditor();updatedNoticeTimer.Stop();updatedNoticeTimer.Dispose();batteryOpening=false;batteryProgress=1;motionClock.Stop();presentationEpoch++;ignoreDeactivate=true;CancelPointerInteraction();lastHoverTip=null;owner.SetAudioScope(null);CancelDeferredDeactivation();deactivateRelease.Stop();deactivateRelease.Dispose();owner.PanelClosed();StopPopupMotion();animation.Dispose();StopLayoutMotion();layoutAnimation.Dispose();feedbackTimer.Stop();feedbackTimer.Dispose();StopPageMotion();pageAnimation.Dispose();controlTip.Dispose();}
            base.Dispose(disposing);
            if(ownedCleanup)popupFont.Dispose();
        }
        protected override void OnPaintBackground(PaintEventArgs e) {if(!layeredRendering)base.OnPaintBackground(e);}
        public new void Invalidate() {
            // Per-pixel layered windows do not rely on WM_PAINT to publish
            // their initial surface. Present each visual update explicitly.
            if(layeredRendering&&IsHandleCreated&&!disposingPopup&&!Disposing&&!IsDisposed&&Visible) {
                if(RenderLayeredFrame())return;
                layeredRendering=false;
                UpdateFallbackRegion();
                Opacity=Math.Max(.01,frameAlpha/255d);
            }
            base.Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e) {
            base.OnPaint(e);
            if(layeredRendering&&RenderLayeredFrame())return;
            if(layeredRendering) {
                layeredRendering=false;
                UpdateFallbackRegion();
                Opacity=Math.Max(.01,frameAlpha/255d);
            }
            var saved=e.Graphics.Save();e.Graphics.ScaleTransform(dpiScale,dpiScale);
            PaintContent(e.Graphics);
            e.Graphics.Restore(saved);
        }
        void PaintContent(Graphics g) {
            var saved=g.Save();
            if(navigation.Page!=PopupPage.Main){g.TranslateTransform(8*(1-pageProgress),0);PopupPages.Paint(g,owner,navigation,ControlsForPage(),Style.Dark,hoverAction,pressedAction,keyboardFocusVisible?keyboardFocus:-1);}
            else if(MainUsesDeviceLayout)CompactRenderer.PaintWireless(g,owner,MainWireless(),Style.Dark,Feedback(),batteryProgress);
            else VisualDesign.PaintDevicesPanel(g,owner.Current,owner.LastGood,owner.ErrorMessage,owner.IsRefreshing,owner.Dpi,owner.DpiError,owner.IsDpiRefreshing,Style.Dark,displayHeadset,displayAudio,animationProgress,hoverStage,hoverRefresh,headsetProgress,hoverAudio,Feedback(),hoverSettings,batteryProgress);
            g.Restore(saved);
        }
        bool RenderLayeredFrame() {
            var feedback=Feedback();DateTime now=DateTime.UtcNow;
            var shown=owner.Current??owner.LastGood;
            var visible=new StringBuilder();
            visible.Append(ClientSize).Append('|').Append(Left).Append('|').Append(Top).Append('|').Append(frameAlpha).Append('|').Append(dpiScale.ToString("R",System.Globalization.CultureInfo.InvariantCulture)).Append('|').Append(VisualDesign.HighContrast).Append('|').Append(animationProgress.ToString("F4",System.Globalization.CultureInfo.InvariantCulture));
            // Preserve the exact final frame (not a rounded 99.99% arc with end caps).
            visible.Append('|').Append(batteryProgress.ToString("R",System.Globalization.CultureInfo.InvariantCulture));
            visible.Append('|').Append(Style.Dark).Append('|').Append(hoverStage).Append('|').Append(hoverRefresh);
            visible.Append('|').Append(owner.Current!=null).Append('|').Append(shown==null?-1:shown.Percent).Append('|').Append(owner.Current!=null&&owner.Current.Charging);
            if(owner.Current==null&&owner.LastGood!=null)visible.Append('|').Append(owner.LastGood.TimestampUtc.ToLocalTime().ToString("HH:mm"));
            visible.Append('|').Append(owner.IsRefreshing&&owner.Current==null&&owner.LastGood==null).Append('|').Append(owner.IsDpiRefreshing).Append('|').Append(!String.IsNullOrEmpty(owner.DpiError));
            if(owner.Dpi!=null){visible.Append('|').Append(owner.Dpi.ActiveStage);if(owner.Dpi.Stages!=null)foreach(var stage in owner.Dpi.Stages)if(stage!=null)visible.Append('|').Append(stage.XDpi).Append('/').Append(stage.YDpi);}
            visible.Append('|').Append(headsetProgress.ToString("F4",System.Globalization.CultureInfo.InvariantCulture));
            if(displayHeadset!=null)visible.Append('|').Append(displayHeadset.Connected).Append('|').Append(displayHeadset.ConnectionVerified).Append('|').Append(displayHeadset.Percent).Append('|').Append(displayHeadset.Charging);
            if(displayAudio!=null)visible.Append('|').Append(displayAudio.ActiveOutput).Append('|').Append(displayAudio.ConsoleOutputId).Append('|').Append(displayAudio.ConsoleInputId).Append('|').Append(displayAudio.MultimediaInputId).Append('|').Append(displayAudio.CommunicationsInputId).Append('|').Append(owner.PendingAudioInput).Append('|').Append(displayAudio.SpeakerId).Append('|').Append(displayAudio.SpeakerName).Append('|').Append(displayAudio.HeadsetId).Append('|').Append(displayAudio.HeadsetName).Append('|').Append(displayAudio.MicrophoneMuted).Append('|').Append(displayAudio.SpeakerAvailable).Append('|').Append(displayAudio.HeadsetAvailable).Append('|').Append(displayAudio.Error);
            visible.Append('|').Append(hoverAudio);
            visible.Append('|').Append(hoverSettings).Append('|').Append(feedback.Key);
            var preferences=DeviceSettings.Current;
            visible.Append('|').Append(navigation.Page).Append('|').Append(navigation.Offset).Append('|').Append(navigation.Notice).Append('|').Append(navigation.VolumePreview).Append('|').Append(navigation.SessionVolumePreviewKey).Append('|').Append(navigation.SessionVolumePreviewValue).Append('|').Append(pageProgress);
            visible.Append('|').Append(navigation.AudioDeviceKey).Append('|').Append(navigation.AudioDeviceName);
            visible.Append('|').Append(preferences.MouseAlias).Append('|').Append(preferences.HeadsetAlias).Append('|').Append(preferences.Theme).Append('|').Append(preferences.ThemeStyle).Append('|').Append(preferences.FontSize).Append('|').Append(preferences.TraySource).Append('|').Append(preferences.TrayDeviceId).Append('|').Append(preferences.LowBatteryNotifications).Append('|').Append(preferences.WarningThreshold).Append('|').Append(preferences.RememberReadings).Append('|').Append(preferences.ReducedMotion).Append('|').Append(preferences.BackgroundSeconds);
            visible.Append('|').Append(preferences.VolumeCollapsed).Append('|').Append(preferences.InlineAppVolume).Append('|').Append(preferences.HideMainPanelVolume);
            visible.Append('|').Append(preferences.PanelLayout);
            visible.Append('|').Append(gridControlScroll);
            visible.Append('|').Append(preferences.AutoCheckUpdates).Append('|').Append(preferences.ShowUpdateBadge).Append('|').Append(preferences.IncludeBetaUpdates).Append('|').Append(owner.UpdateStatus).Append('|').Append(owner.UpdateDotColor.ToArgb()).Append('|').Append(preferences.CheckFeedbackReplies).Append('|').Append(owner.FeedbackReplies.Store.Unread);
            visible.Append('|').Append(preferences.AutoDetectMoreDevices).Append('|').Append(preferences.DpiControlEnabled).Append('|').Append(owner.IsProbeToggleBusy).Append('|').Append(owner.IsFamilyOpBusy).Append('|').Append(owner.StoppedFamilyDeviceCount).Append('|').Append(owner.EnablingFamilyKey).Append('|').Append(updatedNotice);
            visible.Append('|').Append(preferences.TrayIconStyle);
            foreach(var group in preferences.TrayGroups){visible.Append('|').Append(group.Id).Append('|').Append(group.Name).Append('|').Append(group.Source).Append('|').Append(group.DeviceId).Append('|').Append(group.IconStyle??"");foreach(string id in group.Members)visible.Append('|').Append(id);}
            if(owner.Audio!=null)visible.Append('|').Append(owner.Audio.OutputVolumePercent).Append('|').Append(owner.Audio.VolumeEndpointId);
            if(preferences.DeviceCustomDpiStages!=null&&preferences.DeviceCustomDpiStages.Count>0)foreach(var kv in preferences.DeviceCustomDpiStages)visible.Append('|').Append(kv.Key).Append('=').Append(kv.Value==null?"":String.Join(",",kv.Value));
            if((navigation.Page==PopupPage.VolumeMixer||IsInlineAppVolumeOpen)&&owner.Audio!=null) {
                visible.Append("|sessLoaded:").Append(owner.Audio.AppSessionsLoaded).Append('|').Append(owner.Audio.SessionNotice).Append('|').Append(owner.Audio.Devices==null?0:owner.Audio.Devices.Length);
                if(owner.Audio.AppSessions!=null)foreach(var s in owner.Audio.AppSessions)if(s!=null)visible.Append('|').Append(s.Key).Append(':').Append(s.DisplayName).Append(':').Append(s.ExecutablePath).Append(':').Append(s.EndpointId).Append(':').Append(s.RoutedEndpointId).Append(':').Append(owner.DesiredSessionVolume(s.Key)??s.VolumePercent).Append(':').Append(owner.DesiredSessionMute(s.Key)??s.Muted).Append(':').Append(s.SessionCount);
            }
            if(owner.Audio!=null&&owner.Audio.Devices!=null)foreach(var device in owner.Audio.Devices)if(device!=null)visible.Append('|').Append(device.Id).Append('|').Append(device.Name).Append('|').Append(device.FormFactor).Append('|').Append(device.Muted.HasValue?device.Muted.Value.ToString():"?");
            if(preferences.ShowcaseDevices!=null)foreach(var sd in preferences.ShowcaseDevices)if(sd!=null)visible.Append("|sc:").Append(sd.Id).Append(':').Append(sd.Name).Append(':').Append(sd.Kind).Append(':').Append(sd.AudioRole).Append(':').Append(sd.OutputEndpointId).Append(':').Append(sd.InputEndpointId).Append(':').Append(sd.ShowInTrayPanel).Append(':').Append(sd.Hidden).Append(':').Append(sd.ActionType).Append(':').Append(sd.ActionTarget).Append(':').Append(sd.BadgeTag).Append(':').Append(sd.AmbientStyle).Append(':').Append(sd.AcquiredDate);
            visible.Append("|scph:").Append((int)(showcaseAmbientPhase*360f)).Append("|scpk:");
            foreach(var kv in showcasePeaks)visible.Append(kv.Key.GetHashCode()).Append('=').Append((int)(kv.Value*20f)).Append(',');
            visible.Append("|actsc:").Append(owner.ActiveSceneName??"");
            visible.Append("|sup:").Append(preferences.HideSupporterBadge?"H":"S").Append(':').Append(preferences.SupporterBadgeTheme??"").Append(':').Append(preferences.SupporterBadgeStyle??"").Append(':').Append(preferences.PopupSupporterMode??"card").Append(':').Append(SupporterTrialManager.RemainingSeconds);
            visible.Append('|').Append(owner.DesiredVolume).Append('|').Append(hoverAction).Append('|').Append(pressedAction);
            visible.Append('|').Append(owner.NativeMousePresent).Append('|').Append(owner.GenericReady).Append('|').Append(owner.GenericScanning).Append('|').Append(navigation.DeviceScroll);
            visible.Append('|').Append(owner.WirelessDpiPresentationKey);
            if(owner.WirelessDevices!=null)foreach(var device in owner.WirelessDevices){if(device==null)continue;visible.Append('|').Append(device.Key).Append(':').Append(owner.ViewWirelessDevice(device,now).Key);string alias;if(preferences.DeviceAliases.TryGetValue(device.Id,out alias))visible.Append('|').Append(alias);}
            foreach(string id in preferences.HiddenDeviceIds)visible.Append("|hidden:").Append(id);
            foreach(string id in preferences.DeviceOrder)visible.Append("|order:").Append(id);
            var layeredMouse=UiState.Mouse(owner.Current,owner.LastGood,now,owner.NativeMouseLastInputUtc);
            visible.Append('|').Append(layeredMouse.Key).Append('|').Append(UiState.Headset(displayHeadset,now).Key);
            visible.Append('|').Append(UiState.SyncText(layeredMouse,now)).Append('|').Append(owner.NativeDpiToken);
            if(displayAudio!=null)visible.Append('|').Append(displayAudio.MicrophoneAvailable);
            string key=visible.ToString();
            if(key==lastPresentedKey)return true;
            if(ClientSize.Width<=0||ClientSize.Height<=0)return false;
            using(var bitmap=new Bitmap(ClientSize.Width,ClientSize.Height,PixelFormat.Format32bppPArgb)) {
                using(var g=Graphics.FromImage(bitmap))
                using(frameAlpha==255?CompactRenderer.BeginClearTypeSurface(bitmap,g):null) {
                    g.Clear(Color.Transparent);g.ScaleTransform(dpiScale,dpiScale);
                    PaintContent(g);
                }
                IntPtr screen=GetDC(IntPtr.Zero),memory=IntPtr.Zero,image=IntPtr.Zero,previous=IntPtr.Zero;
                try {
                    memory=CreateCompatibleDC(screen);image=bitmap.GetHbitmap(Color.FromArgb(0));previous=SelectObject(memory,image);
                    var position=new NativePoint(Left,Top);var size=new NativeSize(ClientSize.Width,ClientSize.Height);var origin=new NativePoint(0,0);
                    var blend=new NativeBlend {Operation=0,Flags=0,Alpha=frameAlpha,Format=1};
                    bool presented=UpdateLayeredWindow(Handle,screen,ref position,ref size,memory,ref origin,0,ref blend,2);
                    if(!presented&&Marshal.GetLastWin32Error()==87) {
                        // WinForms can initialize a uniform-alpha layered window.
                        // Reset only this popup's layer before switching to ARGB.
                        long style=GetWindowLongPtr(Handle,-20).ToInt64();
                        SetWindowLongPtr(Handle,-20,new IntPtr(style&~0x80000L));SetWindowLongPtr(Handle,-20,new IntPtr(style|0x80000L));
                        presented=UpdateLayeredWindow(Handle,screen,ref position,ref size,memory,ref origin,0,ref blend,2);
                    }
                    if(presented)lastPresentedKey=key;
                    if(owner.DiagnosticsEnabled&&!renderPreviewSaved&&frameAlpha==255&&!layoutAnimation.Enabled&&owner.Current!=null&&owner.Dpi!=null) {
                        string previewTemp=null;
                        try {
                            string dataDir=DeviceSettings.DataDirectory;
                            string previewPath=Path.Combine(dataDir,"active-ui-render.png");
                            string statusPath=Path.Combine(dataDir,"visual-status.json");
                            if(!ReadingCache.HasReparsePointInPath(dataDir)&&!ReadingCache.HasReparsePointInPath(previewPath)&&!ReadingCache.HasReparsePointInPath(statusPath)) {
                                Directory.CreateDirectory(dataDir);
                                previewTemp=previewPath+"."+Guid.NewGuid().ToString("N")+".tmp";
                                bitmap.Save(previewTemp,ImageFormat.Png);
                                if(!ReadingCache.HasReparsePointInPath(previewPath))AtomicText.ReplaceFile(previewTemp,previewPath);
                                if(!ReadingCache.HasReparsePointInPath(statusPath))AtomicText.Write(statusPath,"{\"layeredCompositor\":"+presented.ToString().ToLower()+",\"kind\":\"program-render\",\"percent\":"+owner.Current.Percent+",\"nativeTraySize\":"+SystemInformation.SmallIconSize.Width+"}");
                                renderPreviewSaved=true;
                            }
                        } catch(ExternalException ex) {SafeDiagnostic.Transition("render_preview","save:"+ex.GetType().Name);}
                        catch(IOException ex) {SafeDiagnostic.Transition("render_preview","save:"+ex.GetType().Name);}
                        catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("render_preview","save:"+ex.GetType().Name);}
                        finally{try{if(previewTemp!=null&&File.Exists(previewTemp))File.Delete(previewTemp);}catch(IOException ex){SafeDiagnostic.Transition("render_preview","cleanup:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("render_preview","cleanup:"+ex.GetType().Name);}}
                    }
                    return presented;
                } finally {
                    if(previous!=IntPtr.Zero)SelectObject(memory,previous);if(image!=IntPtr.Zero)DeleteObject(image);
                    if(memory!=IntPtr.Zero)DeleteDC(memory);if(screen!=IntPtr.Zero)ReleaseDC(IntPtr.Zero,screen);
                }
            }
        }
        PanelFeedback Feedback(){var value=owner.GetFeedback();value.UpdatedNotice=updatedNotice;value.KeyboardFocus=keyboardFocusVisible?keyboardFocus:-1;value.HoverAction=hoverAction;value.PressedAction=pressedAction;value.VolumePreview=navigation.VolumePreview>=0?navigation.VolumePreview:owner.DesiredVolume??-1;value.SessionVolumePreviewKey=navigation.SessionVolumePreviewKey;value.SessionVolumePreviewValue=navigation.SessionVolumePreviewValue;value.AudioEndpointPeaks=showcasePeaks.Count>0?new Dictionary<string,float>(showcasePeaks,StringComparer.OrdinalIgnoreCase):null;value.AmbientPhase=showcaseAmbientPhase;value.ActiveSupporterBadge=SupporterBadgeVerifier.ResolveActive(DeviceSettings.Current);return value;}
        static RectangleF StageRect(int index,int count) {
            return VisualDesign.StageRect(index,count);
        }
        static int StageAtPoint(PointF point,DpiConfig dpi) {
            if(!DeviceSettings.Current.DpiControlEnabled||dpi==null||dpi.Stages==null)return -1;
            for(int i=0;i<dpi.Stages.Count;i++)if(StageRect(i,dpi.Stages.Count).Contains(point))return i;
            return -1;
        }
        public static void PaintPanel(Graphics g,BatteryReading current,BatteryReading lastGood,string error,bool busy,DpiConfig dpi,string dpiError,bool dpiBusy,bool dark,float openProgress=1f) {
            VisualDesign.PaintPanel(g,current,lastGood,error,busy,dpi,dpiError,dpiBusy,dark,openProgress);
        }
    }
    public sealed class TrayContext:ApplicationContext {
        UpdateController updates;
        DevicePackManager devicePacks;
        DevicePackController devicePackChecks;
        internal string DevicePackDiagnostic {get{return devicePacks==null?DevicePackManager.NotUsedDiagnostic:devicePacks.Diagnostic;}}
        readonly TrayBalloonRoute balloonRoute=new TrayBalloonRoute();
        internal FeedbackReplies FeedbackReplies=new FeedbackReplies(new FeedbackStore(null),new FeedbackHttp());
        FeedbackReplyController feedbackChecks;MyFeedbackDialog feedbackDialog;
        readonly ControlCenterController controlCenter;
        readonly DesktopWidgetController desktopWidget;
        readonly LocalApiController localApi;
        readonly TaskbarBatteryOverlayController taskbarOverlay;
        internal UnadaptedDevice[] UnadaptedDevicesSnapshot {get{return unadaptedDevices??new UnadaptedDevice[0];}}
        public void ShowControlCenter(ControlCenterPage page=ControlCenterPage.Devices){if(!disposed&&controlCenter!=null)controlCenter.Show(page);}
        internal string ToggleManualScene(string sceneId){
            if(disposed||String.IsNullOrWhiteSpace(sceneId))return null;
            var p=DeviceSettings.Current;
            if(p.SceneAutomation==null)p.SceneAutomation=new SceneAutomationSettings();
            p.SceneAutomation.EnsurePresets();
            var rule=p.SceneAutomation.Presets.Find(delegate(ScenePresetRule r){return r!=null&&String.Equals(r.Id,sceneId.Trim(),StringComparison.OrdinalIgnoreCase);});
            if(rule==null)return "未找到该场景预设";
            bool activeManual=p.SceneAutomation.Enabled&&String.Equals(p.SceneAutomation.ActiveManualSceneId,rule.Id,StringComparison.OrdinalIgnoreCase);
            if(activeManual){p.SceneAutomation.ActiveManualSceneId=null;}
            else{p.SceneAutomation.Enabled=true;p.SceneAutomation.ActiveManualSceneId=rule.Id;}
            try{saveConfiguration(p);ConfigurationChanged(false);return activeManual?("已退出场景「"+rule.Name+"」"):("已切换至「"+rule.Name+"」");}
            catch(Exception ex){SafeDiagnostic.Transition("scene_popup","save_err:"+ex.GetType().Name);return "场景切换未保存";}
        }
        internal void OpenSupporterHonorFromPopup(){
            if(disposed||controlCenter==null)return;
            controlCenter.Show(ControlCenterPage.Diagnostics);
            if(controlCenter.ActiveForm!=null&&!controlCenter.ActiveForm.IsDisposed){
                controlCenter.ActiveForm.OpenSupporterEntry();
            }
        }
        // Update dialogs link straight to the tier comparison and prices.
        internal void OpenSupportSectionFromUpdate(){
            if(disposed||controlCenter==null)return;
            if(!controlCenter.IsOpen)controlCenter.Show(ControlCenterPage.Diagnostics);
            var form=controlCenter.ActiveForm;
            if(form==null||form.IsDisposed)return;
            form.OpenSupportSection();
            controlCenter.Activate();
        }
        public void ShowControlCenterForDevice(ControlCenterPage page,string deviceKey=null){
            if(disposed||controlCenter==null)return;
            bool alreadyOpen=controlCenter.IsOpen;
            controlCenter.Show(page);
            if(!String.IsNullOrEmpty(deviceKey)&&controlCenter.ActiveForm!=null&&!controlCenter.ActiveForm.IsDisposed){
                controlCenter.ActiveForm.SelectDeviceKey(deviceKey);
                controlCenter.ActiveForm.SelectPage(page);
                if(alreadyOpen)controlCenter.ActiveForm.ShowNotice("已在控制中心定位该设备");
            }
        }
        internal bool ControlCenterOpen {get{return controlCenter!=null&&controlCenter.IsOpen;}}
        internal ControlCenterForm ActiveControlCenter {get{return controlCenter==null?null:controlCenter.ActiveForm;}}
        internal bool DesktopWidgetRunning {get{return desktopWidget!=null&&desktopWidget.IsRunning;}}
        internal DesktopWidgetForm ActiveDesktopWidget {get{return desktopWidget==null?null:desktopWidget.ActiveForm;}}
        internal bool LocalApiRunning {get{return localApi!=null&&localApi.IsRunning;}}
        internal void NotifyLocalApiDataChanged(){if(!disposed&&localApi!=null)localApi.NotifyDataChanged();}
        internal int LocalApiPort {get{return localApi==null?0:localApi.ListeningPort;}}
        internal string LocalApiSessionPath {get{return localApi==null?"":localApi.SessionFilePath;}}
        internal string LocalApiError {get{return localApi==null?null:localApi.LastError;}}
        internal static bool ApplyDefaultAutoStartPolicy(AudioBindings pref, Func<string> describeStartup, Func<bool, bool> setStartupEnabled, Action<AudioBindings> savePref) {
            if (pref == null || pref.AutoStartInitialized || describeStartup == null || setStartupEnabled == null) return false;
            string state = describeStartup();
            bool enabledNow = false;
            if (state == "未设置") {
                enabledNow = setStartupEnabled(true);
                // A failed first write (permissions, temp/preview copy, Windows-disabled entry) is retried on a later
                // launch instead of being recorded as handled.
                if (!enabledNow) return false;
            }
            pref.AutoStartInitialized = true;
            if (savePref != null) savePref(pref);
            return enabledNow;
        }

        void TryInitializeDefaultAutoStart() {
            #if !MYFINDER_TESTS
            if (!DiagnosticsEnabled || DeviceSettings.UsingDefaults) return;
            var pref = DeviceSettings.Current;
            if (pref == null) return;
            // Temp folders and archive previews vanish after the archiver closes: never point login startup at them.
            if (TransientLocation.IsTransient(Application.ExecutablePath)) {
                SafeDiagnostic.Transition("autostart_default", "skipped_transient_location");
                return;
            }
            if (!pref.AutoStartInitialized) {
                try {
                    bool changed = ApplyDefaultAutoStartPolicy(
                        pref,
                        StartupDiagnostics.Describe,
                        delegate(bool enable) {
                            string nextState, msg;
                            return StartupDiagnostics.TrySetEnabled(enable, out nextState, out msg);
                        },
                        delegate(AudioBindings p) { SavePreferencesIfLoaded(p); });
                    SafeDiagnostic.Transition("autostart_default", changed ? "enabled" : (pref.AutoStartInitialized ? "initialized_unchanged" : "deferred_retry"));
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("autostart_default", "init_failed:" + ex.GetType().Name);
                }
            }
            if (StartupDiagnostics.TryRepairStaleShortcut()) {
                SafeDiagnostic.Transition("autostart_repair", "repaired_stale_target");
            }
            #endif
        }

        System.Windows.Forms.Timer skinWatchdogTimer;
        internal string SkinWatchdogStatus {get{return SkinPluginLauncher.Watchdog.Status;}}

        internal bool TryAutoStartSkinPlugin() {
            var pref=DeviceSettings.Current;
            if(pref==null||!pref.SkinPluginAutoStart)return false;
            if(SkinPluginLauncher.IsRunning())return false;
            if(!LocalApiRunning){SafeDiagnostic.Transition("skin_plugin","autostart_skipped_api_off");return false;}
            string exe=SkinPluginLauncher.FindExecutable();
            if(exe==null){SafeDiagnostic.Transition("skin_plugin","autostart_exe_missing");return false;}
            string err;
            bool ok=SkinPluginLauncher.LaunchOrSwitchSkin(exe,SkinPluginLauncher.ReadSelectedSkinName(),out err);
            SafeDiagnostic.Transition("skin_plugin",ok?"autostart_launched":"autostart_failed");
            return ok;
        }
        internal bool TaskbarOverlayRunning {get{return taskbarOverlay!=null&&taskbarOverlay.IsRunning;}}
        internal string TaskbarOverlayStatusCode {get{return taskbarOverlay==null?"disabled":taskbarOverlay.StatusCode;}}
        internal string TaskbarOverlayStatusMessage {get{return taskbarOverlay==null?"默认关闭":taskbarOverlay.StatusMessage;}}
        internal string TaskbarOverlayShortStatus {get{return taskbarOverlay==null?"未开启":taskbarOverlay.ShortStatusLabel;}}
        internal string TaskbarOverlayDiagnostic {get{return taskbarOverlay==null?"未启用":taskbarOverlay.DiagnosticText;}}
        internal bool RecreateTaskbarOverlay(string reason="manual"){return !disposed&&taskbarOverlay!=null&&taskbarOverlay.RecreateOverlay(reason,true);}
        internal TaskbarBatteryOverlayForm ActiveTaskbarOverlay {get{return taskbarOverlay==null?null:taskbarOverlay.ActiveForm;}}
        internal void ShowDetailsFromOverlay(){
            if(disposed)return;
            if(details!=null&&!details.IsDisposed&&!details.IsClosing&&details.Visible){
                details.CloseAnimated();
                return;
            }
            if(NowMonotonicMs()-lastDetailsDeactivateCloseMs<=220)return;
            ShowDetails(false);
        }
        bool adaptationExportBusy;
        internal bool IsAdaptationExportBusy { get { return adaptationExportBusy; } }
        internal void ExportAdaptationEvidenceFromHost(IWin32Window parent, Action<string> notify, Func<string> chooseTargetPath = null, Func<ProcessStartInfo, bool> exportRunner = null) {
            if (disposed || adaptationExportBusy) return;
            adaptationExportBusy = true;
            bool started = false;
            try {
                string target;
                if (chooseTargetPath != null) {
                    target = chooseTargetPath();
                } else {
                    string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    using (var dialog = new SaveFileDialog {
                        Title = "导出适配资料",
                        Filter = "接口资料 (*.txt)|*.txt",
                        DefaultExt = "txt",
                        FileName = "myfinder-hid-inventory.txt",
                        InitialDirectory = (!String.IsNullOrWhiteSpace(desktopDir) && Directory.Exists(desktopDir)) ? desktopDir : "",
                        RestoreDirectory = true
                    }) {
                        target = dialog.ShowDialog(parent) == DialogResult.OK ? dialog.FileName : null;
                    }
                }
                if (disposed || String.IsNullOrWhiteSpace(target)) return;
                string root;
                ProcessStartInfo start;
                try {
                    root = AdaptationEvidence.ResolveInstallRoot(AppDomain.CurrentDomain.BaseDirectory);
                    start = AdaptationEvidence.CreateStartInfo(root, DeviceSettings.DataDirectory, target);
                } catch (FileNotFoundException) {
                    if (notify != null) notify("导出工具不可用，请检查程序文件是否完整。");
                    return;
                } catch (Exception error) {
                    if (!(error is ArgumentException || error is IOException ||
                        error is UnauthorizedAccessException || error is NotSupportedException)) throw;
                    if (notify != null) notify("请选择程序目录和数据目录之外的本地文件。");
                    return;
                }
                if (controlCenter != null) controlCenter.NotifyDataChanged();
                if (notify != null) notify("正在导出接口资料…");
                started = true;
                ThreadPool.QueueUserWorkItem(delegate {
                    string message = "导出失败，请检查保存位置后重试。";
                    try {
                        if (exportRunner != null) {
                            bool ok = exportRunner(start);
                            message = ok ? "已保存接口资料，请手动附到对应反馈。" : "导出失败，请检查保存位置后重试。";
                        } else {
                            var result = AdaptationEvidence.ExportDetailed(start, root, target);
                            message = result != null && !String.IsNullOrWhiteSpace(result.UserMessage)
                                ? result.UserMessage
                                : (result != null && result.Succeeded ? "已保存接口资料，请手动附到对应反馈。" : "导出失败，请检查保存位置后重试。");
                        }
                    } catch (Exception ex) {
                        SafeDiagnostic.Transition("adaptation_export", "runner_exception_" + ex.GetType().Name);
                        message = "导出失败，请检查保存位置后重试。";
                    }
                    if (disposed) return;
                    try {
                        dispatch.BeginInvoke((MethodInvoker)delegate {
                            adaptationExportBusy = false;
                            if (disposed) return;
                            if (controlCenter != null) controlCenter.NotifyDataChanged();
                            if (notify != null) {
                                try {
                                    notify(message);
                                } catch (Exception ex) {
                                    if (!(ex is ObjectDisposedException || ex is InvalidOperationException)) throw;
                                    SafeDiagnostic.Transition("adaptation_export", "host_closed");
                                }
                            }
                        });
                    } catch (Exception ex) {
                        if (!(ex is ObjectDisposedException || ex is InvalidOperationException)) throw;
                        adaptationExportBusy = false;
                        SafeDiagnostic.Transition("adaptation_export", "dispatch_closed");
                    }
                });
            } finally {
                if (!started) {
                    adaptationExportBusy = false;
                    if (!disposed && controlCenter != null) controlCenter.NotifyDataChanged();
                }
            }
        }
        internal void OpenFeedbackFromHost(IWin32Window parent,bool missingDevice,Action<string> copyText,Action<string> openLink,string initialDescription=null){
            if(disposed)return;
            using(var dialog=new FeedbackForm(CreateFeedbackReport(),missingDevice,Style.Dark,copyText,openLink,feedbackReplies:FeedbackReplies,openMyFeedback:OpenMyFeedback,initialDescription:initialDescription)){
                dialog.ShowDialog(parent);
                dialog.OpenRequestedHistory();
            }
        }
        internal void SavePreferencesIfLoaded(AudioBindings preferences){
            try{if(saveConfiguration==(Action<AudioBindings>)DeviceSettings.SaveConfiguration)DeviceSettings.SaveConfigurationIfLoaded(preferences);else saveConfiguration(preferences);}
            catch(Exception){SafeDiagnostic.Transition("control_center_bounds","save_failed");}
        }
        // Direct entries retain restore/activation behavior. Submission forms
        // defer this entry until their modal loop has returned.
        internal void OpenMyFeedback(long number=0){
            if(disposed)return;
            if(feedbackDialog!=null&&!feedbackDialog.IsDisposed){feedbackDialog.Reload(number);DialogVisibility.RestoreAndActivate(feedbackDialog);feedbackDialog.TriggerAutoRefresh();return;}
            feedbackDialog=new MyFeedbackDialog(FeedbackReplies,CreateFeedbackReport(),Style.Dark,selected:number,activateSupporterWithDetails:delegate(string token,string lease,string offTag,string offSec,string offGid,string offGname){
                string norm=SupporterBadgeVerifier.NormalizeTokenInput(token);
                SupporterBadgeInfo info;string err;
                if(!SupporterBadgeVerifier.TryVerify(norm,out info,out err))return;
                var pref=DeviceSettings.Current;
                if(!String.Equals(pref.SupporterToken,norm,StringComparison.Ordinal)){
                    pref.SupporterLastQqNumber=null;
                    ControlCenterForm.ClearOffline2fa(pref);
                }
                pref.SupporterToken=norm;
                pref.SupporterActivationLease=lease;
                ControlCenterForm.ApplyOffline2faIfValid(pref,offTag,offSec,offGid,offGname);
                pref.HideSupporterBadge=false;
                try{
                    saveConfiguration(pref);
                    ConfigurationChanged(false);
                    if(controlCenter!=null)controlCenter.NotifyDataChanged();
                    ShowControlCenter(ControlCenterPage.Diagnostics);
                }catch(Exception ex){
                    SafeDiagnostic.Transition("supporter_activate","save_err:"+ex.GetType().Name);
                }
            },autoRefreshOnOpen:true);
            feedbackDialog.Show();
        }
        internal string UpdateStatus {get{return updates==null?"尚未检查":updates.Status;}}
        internal string UpdateFailure {get{return updates==null?null:updates.LastFailure;}}
        internal bool UpdateAvailable {get{return updates!=null&&updates.Available;}}
        internal string UpdateVersion {get{return updates==null?null:updates.Version;}}
        internal bool ShouldOfferUpdateCloudMirrors {get{return updates!=null&&updates.ShouldOfferCloudMirrors;}}
        internal CloudMirrorLink[] UpdateCloudMirrorsList {get{return updates==null?UpdateCloudMirrors.All:updates.CloudMirrors;}}
        internal bool UseCloudMirrorUpdates {get{return updates!=null&&updates.UseCloudManifest;}}
        internal BatteryHistoryStore BatteryHistory {get{return batteryHistory;}}
        internal int BatteryHistoryVersion {get{return batteryHistory.Version;}}
        internal BatteryDailySummaryStore DailySummary {get{return dailySummary;}}
        internal string ActiveSceneName {get{return sceneEngine.ActiveSceneName;}}
        internal void TestWebhookAlert(WebhookAlertSettings cfg, Action<bool, string> onDone) {
            WebhookNotifier.SendAsync(cfg, "test", "MyFinder 测试推送", "这是一条来自 MyFinder Device Battery 的测试推送消息，表明你的手机 Webhook 通道已配置成功！", "测试设备", 88, false, onDone);
        }
        internal List<BatteryHistoryPoint> GetDeviceHistory(string deviceId,int windowHours){
            AudioBindings pref;try{pref=DeviceSettings.Current;}catch(Exception ex){SafeDiagnostic.Transition("history","pref_err:"+ex.GetType().Name);pref=new AudioBindings();}
            string partner=DeviceMergeHelper.PartnerId(pref,deviceId);
            if(!String.IsNullOrEmpty(partner))return batteryHistory.SnapshotMerged(deviceId,partner,activityClock(),windowHours);
            return batteryHistory.Snapshot(deviceId,activityClock(),windowHours);
        }
        internal string EstimatedRemainingText(string deviceKey,BatteryView view,bool compact){
            if(String.IsNullOrEmpty(deviceKey)||view==null||!view.Fresh||view.Charging||!view.Percent.HasValue)return null;
            var pts=GetDeviceHistory(deviceKey,168);
            string mode=DeviceSettings.Current!=null?DeviceSettings.Current.BatteryEstimateMode:BatteryEstimate.ModeDaily;
            var sum=BatteryEstimate.Summarize(pts,view.Percent,false,mode);
            if(!sum.EstimatedHoursLeft.HasValue)return null;
            return compact?BatteryEstimate.FormatSummaryCompactRemaining(sum):BatteryEstimate.FormatSummaryRemaining(sum);
        }
        internal List<MergeCandidateInfo> KnownMergeCandidates(string excludeDeviceKey){
            var list=new List<MergeCandidateInfo>();
            var seen=new HashSet<string>(StringComparer.Ordinal);
            string excludeNorm=AudioBindings.NormalizeDevicePreferenceKey(excludeDeviceKey);
            if(excludeNorm!=null)seen.Add(excludeNorm);
            AudioBindings pref;try{pref=DeviceSettings.Current;}catch(Exception ex){SafeDiagnostic.Transition("merge_cand","pref_err:"+ex.GetType().Name);pref=new AudioBindings();}
            DateTime now=ClockNow;
            if(NativeMousePresent||Current!=null||LastGood!=null){
                string mid="native:mouse";
                if(seen.Add(mid)){
                    var mv=UiState.Mouse(Current,LastGood,now,nativeMouseInputUtc);
                    list.Add(new MergeCandidateInfo {DeviceId=mid,Name=EffectiveNativeMouseName(pref),Kind="mouse",Transport="2.4 GHz 接收器",Online=mv.Fresh});
                }
            }
            if(Headset!=null&&(Headset.ReceiverPresent||Headset.Percent.HasValue)){
                string hid="native:headset";
                if(seen.Add(hid)){
                    var hv=UiState.Headset(Headset,now);
                    list.Add(new MergeCandidateInfo {DeviceId=hid,Name=pref.HeadsetAlias,Kind="headset",Transport="2.4 GHz 接收器",Online=hv.Fresh});
                }
            }
            foreach(var d in WirelessDevices){
                if(d==null||String.IsNullOrEmpty(d.Id))continue;
                string nid=AudioBindings.NormalizeDevicePreferenceKey(d.Id);
                if(nid==null||!seen.Add(nid))continue;
                string alias;
                string name=pref.DeviceAliases!=null&&pref.DeviceAliases.TryGetValue(d.Id,out alias)&&!String.IsNullOrWhiteSpace(alias)?alias:d.Name;
                var dv=ViewWirelessDevice(d,now);
                list.Add(new MergeCandidateInfo {DeviceId=nid,Name=name??d.Id,Kind=d.Kind??"device",Transport=String.IsNullOrEmpty(d.Transport)?"无线连接":d.Transport,Online=dv.Fresh});
            }
            // Include remembered offline devices from aliases, DeviceOrder, HiddenDeviceIds, and history.
            if(pref.DeviceAliases!=null){
                foreach(var kv in pref.DeviceAliases){
                    string nid=AudioBindings.NormalizeDevicePreferenceKey(kv.Key);
                    if(nid==null||nid=="native:audio"||AudioBindings.IsShowcaseDeviceKey(nid)||!seen.Add(nid))continue;
                    list.Add(new MergeCandidateInfo {DeviceId=nid,Name=String.IsNullOrWhiteSpace(kv.Value)?nid:kv.Value,Kind="device",Transport="已保存连接",Online=false});
                }
            }
            if(pref.DeviceOrder!=null){
                foreach(var raw in pref.DeviceOrder){
                    string nid=AudioBindings.NormalizeDevicePreferenceKey(raw);
                    if(nid==null||nid=="native:audio"||AudioBindings.IsShowcaseDeviceKey(nid)||!seen.Add(nid))continue;
                    list.Add(new MergeCandidateInfo {DeviceId=nid,Name=nid,Kind="device",Transport="已保存连接",Online=false});
                }
            }
            // Exclude devices already in another manual merge pair.
            list.RemoveAll(delegate(MergeCandidateInfo c){
                bool unused;
                return DeviceMergeHelper.FindPairFor(pref,c.DeviceId,out unused)!=null;
            });
            return list;
        }
        internal bool TestGamepadVibration(GamepadVibrationAlertSettings cfg=null){
            if(disposed)return false;
            var effective=cfg??(DeviceSettings.Current.GamepadVibrationAlert??new GamepadVibrationAlertSettings());
            return gamepadVibration.TestVibrate(effective);
        }
        internal bool TestLowBatterySound(LowBatterySoundAlertSettings cfg=null){
            if(disposed)return false;
            var effective=cfg??(DeviceSettings.Current.LowBatterySoundAlert??new LowBatterySoundAlertSettings());
            return lowBatterySound.TestPlay(effective);
        }
        internal void MuteDeviceNotifications(string deviceKey,TimeSpan? duration){
            muteTracker.Mute(deviceKey,duration,activityClock());
            if(controlCenter!=null)controlCenter.NotifyDataChanged();
        }
        internal void UnmuteDeviceNotifications(string deviceKey){
            muteTracker.Unmute(deviceKey);
            if(controlCenter!=null)controlCenter.NotifyDataChanged();
        }
        internal bool IsDeviceMuted(string deviceKey){
            AudioBindings pref;try{pref=DeviceSettings.Current;}catch{pref=new AudioBindings();}
            return notifier.IsMuted(deviceKey,pref,muteTracker,activityClock());
        }
        internal string DeviceMuteLabel(string deviceKey){
            AudioBindings pref;try{pref=DeviceSettings.Current;}catch{pref=new AudioBindings();}
            if(pref.IsDeviceNotificationMuted(deviceKey))return "已永久静音";
            return muteTracker.StatusLabel(deviceKey,activityClock());
        }
        internal string MuteStateSignature(){return muteTracker.Signature(activityClock());}
        internal string CurrentInstallDirectory {
            get {
                if(updates!=null)return updates.CurrentInstallDirectory;
                string exe=Path.GetFullPath(Application.ExecutablePath);
                string parent=Path.GetDirectoryName(exe);
                return String.IsNullOrEmpty(parent)?exe:(Path.GetDirectoryName(parent)??parent);
            }
        }
        internal bool IsStableInstalled {get{return updates!=null&&updates.IsStableInstalledQuick;}}
        internal bool TryValidateInstallDirectory(string candidate,out string normalized,out string error){
            if(updates!=null)return updates.TryValidateInstallDirectory(candidate,out normalized,out error);
            return UpdateInstallPaths.TryValidateTarget(candidate,CurrentInstallDirectory,DeviceSettings.DataDirectory,out normalized,out error,true);
        }
        internal Color UpdateDotColor {get;private set;}
        internal void OpenUpdate(){if(updates!=null)updates.Open();}
        internal void CheckUpdates(){if(devicePackChecks!=null)devicePackChecks.Check(false);if(updates!=null)updates.Check(false);}
        readonly NotifyIcon tray=new NotifyIcon();
        readonly TrayIconSet trayIcons;
        readonly Dictionary<string,string> groupDeviceKeys=new Dictionary<string,string>(StringComparer.Ordinal);
        readonly System.Windows.Forms.Timer refresh=new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer liveSync=new System.Windows.Forms.Timer();
        readonly Control dispatch=new Control();
        UpdatedPanelRequest updatedPanelRequest;
        bool updatedNoticeShown;
        readonly Func<bool,MouseSnapshot> readSnapshot;
        readonly Func<int,DpiConfig> selectStage;
        readonly Func<NativeDpiRequest,DpiConfig> writeNativeDpi;
        readonly Func<HeadsetReading> readHeadset;
        readonly Func<AudioReading> readAudio;
        readonly Func<string,AudioReading> writeOutput;
        readonly Func<bool,AudioReading> writeMute;
        readonly Func<string,int,AudioReading> writeVolume;
        readonly Func<AudioCommand,AudioReading> writeAudioCommand;
        readonly Func<bool> readLeftButton;
        bool trayPressPending,trayPressCloses;
        Details trayPressTarget;
        long lastDetailsDeactivateCloseMs=-10000;
        static long NowMonotonicMs(){return Stopwatch.GetTimestamp()*1000L/Math.Max(1L,Stopwatch.Frequency);}
        internal void RecordDetailsDeactivateClose(){lastDetailsDeactivateCloseMs=NowMonotonicMs();}
        readonly ToolStripMenuItem audioSettingsMenu=new ToolStripMenuItem("音源设置");
        readonly System.Windows.Forms.Timer deviceDebounce=new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer hotplugDebounce=new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer settleRepoll=new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer expiryTimer=new System.Windows.Forms.Timer(),audioDebounce=new System.Windows.Forms.Timer(),operationTimer=new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer eventBusTimer=new System.Windows.Forms.Timer();
        readonly NativeEventCoalescer eventBusCoalescer=new NativeEventCoalescer(NativeEventCoalescer.FastTopologyDebounceMs);
        NativeDeviceEventBus nativeEventBus;
        long pendingEventObservedMs=long.MinValue;
        volatile bool audioNotifyReady;
        readonly SnapshotWriter fileWriter=new SnapshotWriter();
        const double StatusHeartbeatSeconds=60.0,CacheHeartbeatSeconds=300.0;
        string lastStatusSemanticKey,lastWirelessCacheSignature,lastNativeCacheSignature;
        DateTime lastStatusEnqueueUtc=DateTime.MinValue,lastWirelessCacheWriteUtc=DateTime.MinValue,lastNativeCacheWriteUtc=DateTime.MinValue;
        readonly LowBatteryPolicy lowBattery=new LowBatteryPolicy();
        readonly BatteryNotifier notifier;
        readonly BatteryHistoryStore batteryHistory=new BatteryHistoryStore();
        readonly BatteryDailySummaryStore dailySummary=new BatteryDailySummaryStore();
        readonly SceneAutomationEngine sceneEngine=new SceneAutomationEngine();
        System.Windows.Forms.Timer sceneWatchTimer;
        readonly GamepadVibrationEngine gamepadVibration=new GamepadVibrationEngine();
        readonly LowBatterySoundEngine lowBatterySound=new LowBatterySoundEngine();
        readonly ExternalChargeSpikeGuard nativeChargeSpikeGuard=new ExternalChargeSpikeGuard();
        readonly NotificationMuteTracker muteTracker=new NotificationMuteTracker();
        readonly bool persistStatus,persistWirelessCache;
        readonly FamilyMemoryStore familyMemory;
        readonly string wirelessCachePath,batteryHistoryPath,dailySummaryPath;
        GenericBatteryWorker genericWorker;
        int genericBusy,familyEpoch;
        bool probeToggleBusy,familyOpBusy;
        string enablingMemoryKey;
        bool genericQueued,genericQueuedHotplug,genericQueuedBackground,genericQueuedManual;string genericQueuedTarget,genericTarget;
        readonly Queue<WirelessDpiRequest> pendingWirelessDpi=new Queue<WirelessDpiRequest>();
        WirelessDpiRequest wirelessDpiInFlight;
        bool wirelessDpiNeedsReconcile;
        int wirelessDpiGeneration,wirelessDpiEpoch;
        sealed class DpiFailureState {internal string Token,Error;internal DateTime At;}
        readonly Dictionary<string,DpiFailureState> wirelessDpiFailures=new Dictionary<string,DpiFailureState>(StringComparer.Ordinal);
        WirelessDpiResult lastWirelessDpiResult;
        int historyGeneration;bool clearingHistory;
        DateTime genericChecked=DateTime.MinValue,genericFullCompleted=DateTime.MinValue;
        readonly Dictionary<string,WirelessDevice> wirelessCache=new Dictionary<string,WirelessDevice>();
        public WirelessDevice[] WirelessDevices=new WirelessDevice[0];
        UnadaptedDevice[] unadaptedDevices=new UnadaptedDevice[0];
        SuppressedDevice[] suppressedDevices=new SuppressedDevice[0];
        public bool NativeMousePresent=true,GenericReady;
        public string GenericError;
        public string GenericHealthSummary;
        string readerFailureGroup,dismissedReaderFailure;
        internal bool ReaderFailureVisible {get{return GenericFailureCount>0&&String.IsNullOrEmpty(GenericError)&&readerFailureGroup!=dismissedReaderFailure;}}
        internal void DismissReaderFailure(){dismissedReaderFailure=readerFailureGroup;}
        void UpdateReaderFailureGroup(WirelessSnapshot snapshot,bool complete){
            if(!String.IsNullOrEmpty(snapshot.Error)||GenericFailureCount==0){
                if(complete||!String.IsNullOrEmpty(snapshot.Error)){readerFailureGroup=null;dismissedReaderFailure=null;}
                return;
            }
            var group=new SortedSet<string>(StringComparer.Ordinal);
            foreach(var health in GenericHealth){
                if(health.State=="unavailable"&&health.Reason=="no_measurement")continue;
                if(health.State=="error"||health.State=="timeout"||health.State=="unavailable"||health.State=="backoff")
                    group.Add(health.Provider+"|"+health.PhysicalId+"|"+health.ErrorCode+"|"+health.Reason);
            }
            foreach(string error in snapshot.Errors??new string[0])group.Add("error|"+error);
            string next=GenericFailureCount+"\n"+String.Join("\n",group);
            if(next!=readerFailureGroup)dismissedReaderFailure=null;
            readerFailureGroup=next;
        }
        public int GenericFailureCount;
        public string GenericIdleSummary;
        public int GenericIdleCount;
        public ReaderHealth[] GenericHealth=new ReaderHealth[0];
        public bool GenericScanning {get{return genericBusy!=0;}}
        internal bool IsProbeToggleBusy {get{return probeToggleBusy;}}
        internal bool IsFamilyOpBusy {get{return familyOpBusy;}}
        internal string EnablingFamilyKey {get{return enablingMemoryKey;}}
        internal int StoppedFamilyDeviceCount {get{return familyMemory.StoppedCount;}}
        internal List<StoppedFamilyDevice> StoppedFamilyDevices {get{return familyMemory.GetStoppedDevices();}}
        internal bool IsEnablingFamilyKey(string memoryKey){return familyOpBusy&&enablingMemoryKey==memoryKey;}
        public bool UseWirelessLayout {get{var pref=DeviceSettings.Current;return GenericReady||!NativeMousePresent||WirelessDevices.Length>0||pref.HiddenDeviceIds.Count>0||pref.DeviceOrder.Count>0||WirelessLayout.HasTrayShowcaseCards(pref);}}
        DeviceEventsWindow deviceEvents;
        bool? lastAppearanceTaskbarDark,lastAppearanceDark,lastAppearanceHighContrast;
        int lastAppearanceHcWindowArgb,lastAppearanceHcTextArgb;
        void RecordCurrentAppearanceState(){
            lastAppearanceTaskbarDark=Style.TaskbarDark;
            lastAppearanceDark=Style.Dark;
            lastAppearanceHighContrast=VisualDesign.HighContrast;
            lastAppearanceHcWindowArgb=SystemColors.Window.ToArgb();
            lastAppearanceHcTextArgb=SystemColors.WindowText.ToArgb();
        }
        internal void HandleSystemAppearanceChanged(){
            if(disposed)return;
            Style.InvalidateTheme();
            BackdropColorSampler.InvalidateTaskbarCache();
            bool taskbarDark=Style.TaskbarDark,dark=Style.Dark,highContrast=VisualDesign.HighContrast;
            int hcWin=SystemColors.Window.ToArgb(),hcText=SystemColors.WindowText.ToArgb();
            bool unchanged=lastAppearanceTaskbarDark.HasValue
                &&lastAppearanceTaskbarDark.Value==taskbarDark
                &&lastAppearanceDark.Value==dark
                &&lastAppearanceHighContrast.Value==highContrast
                &&(!highContrast||(lastAppearanceHcWindowArgb==hcWin&&lastAppearanceHcTextArgb==hcText));
            lastAppearanceTaskbarDark=taskbarDark;
            lastAppearanceDark=dark;
            lastAppearanceHighContrast=highContrast;
            lastAppearanceHcWindowArgb=hcWin;
            lastAppearanceHcTextArgb=hcText;
            if(unchanged)return;
            UpdateIcon();
            if(controlCenter!=null)controlCenter.NotifyThemeChanged();
            if(desktopWidget!=null)desktopWidget.NotifyThemeChanged();
            if(taskbarOverlay!=null)taskbarOverlay.NotifyThemeChanged();
        }
        readonly GlobalHotkeyManager audioHotkeys=new GlobalHotkeyManager();
        MouseActivityListener mouseActivity;
        readonly ActivityRefreshPolicy activityRefresh=new ActivityRefreshPolicy();
        readonly System.Windows.Forms.Timer activityTimer=new System.Windows.Forms.Timer();
        readonly Func<DateTime> activityClock;
        ActivityRefreshRequest nativeActivityInFlight,genericActivityInFlight;
        string genericPhysicalTarget;
        bool applyingPhysicalSnapshot;
        string activityListenerState="not_started";
        AudioControl.NotificationListener audioEvents;
        Microsoft.Win32.SessionEndingEventHandler sessionEndingHandler;
        Microsoft.Win32.PowerModeChangedEventHandler powerModeHandler;
        readonly System.Windows.Forms.Timer alertResumeTimer=new System.Windows.Forms.Timer();
        bool sessionLocked,displayOff,audioNeedsReconcile,systemShuttingDown;
        string trayDeviceKey;
        string activePhysicalId;
        bool activeNative;
        DateTime activeSwitchedAt=DateTime.MinValue;
        DateTime nativeMouseInputUtc=DateTime.MinValue;
        DateTime lastAnyKeyboardInputUtc=DateTime.MinValue;
        long lastObservedKeyboardPackets;
        readonly Dictionary<string,DateTime> activeInputUtc=new Dictionary<string,DateTime>(StringComparer.Ordinal);
        // Wireless keyboards whose own input source has been seen since the last topology change.
        readonly HashSet<string> observedKeyboardSources=new HashSet<string>(StringComparer.Ordinal);
        // Input that names its keyboard goes through HandleMouseActivity. Only input from a source that could not
        // be identified may stand in for the single wireless keyboard, and only until that keyboard shows its own.
        void SyncKeyboardActivityClock() {
            if(mouseActivity==null)return;
            long count=mouseActivity.UnresolvedKeyboardPackets;
            if(count>lastObservedKeyboardPackets){
                lastObservedKeyboardPackets=count;
                var keyboard=SingleWirelessKeyboard();
                if(keyboard!=null&&!observedKeyboardSources.Contains(keyboard.PhysicalId??""))lastAnyKeyboardInputUtc=activityClock();
            }
        }
        WirelessDevice SingleWirelessKeyboard() {
            WirelessDevice only=null;
            foreach(var device in WirelessDevices)if(device!=null&&device.Kind=="keyboard"&&device.SourceQuality!="system_property"){
                if(only!=null)return null;
                only=device;
            }
            return only;
        }
        // The same keyboard can answer under another physical id (cable, second receiver). Any evidence that the
        // source is a different keyboard rules it out, so a laptop keyboard never keeps a wireless one alive.
        internal bool MayStandInForKeyboard(MouseActivitySource source,WirelessDevice keyboard) {
            if(source==null||keyboard==null||source.Kind!="keyboard")return false;
            if(source.PhysicalId==keyboard.PhysicalId)return true;
            if(observedKeyboardSources.Contains(keyboard.PhysicalId??""))return false;
            if(keyboard.VendorId.HasValue&&keyboard.VendorId.Value!=source.VendorId)return false;
            foreach(var device in WirelessDevices)if(device!=null&&!Object.ReferenceEquals(device,keyboard)&&device.PhysicalId==source.PhysicalId)return false;
            return true;
        }
        // #4244: an idle keyboard is re-read at least every 4 minutes so a charging
        // state change is not hidden behind a 30-minute skip.
        internal const double IdleKeyboardMaxSkipSeconds=240.0;
        internal static string[] CollectIdleKeyboardPhysicalIds(WirelessDevice[] devices,Func<string,DateTime> perDeviceInputUtc,DateTime lastGlobalKeyboardInputUtc,DateTime now,double idleThresholdSeconds=15.0,double maxSkipSeconds=IdleKeyboardMaxSkipSeconds) {
            if(devices==null||devices.Length==0)return null;
            int wirelessKbCount=0;
            HashSet<string> sharedWithNonKeyboard=null;
            for(int i=0;i<devices.Length;i++) {
                var d=devices[i];
                if(d==null||String.IsNullOrEmpty(d.PhysicalId))continue;
                if(d.Kind=="keyboard"){if(d.SourceQuality!="system_property")wirelessKbCount++;}
                else{
                    if(sharedWithNonKeyboard==null)sharedWithNonKeyboard=new HashSet<string>(StringComparer.Ordinal);
                    sharedWithNonKeyboard.Add(d.PhysicalId);
                }
            }
            List<string> skip=null;
            HashSet<string> seen=null;
            for(int i=0;i<devices.Length;i++) {
                var d=devices[i];
                if(d==null||d.Kind!="keyboard"||String.IsNullOrEmpty(d.PhysicalId))continue;
                if(sharedWithNonKeyboard!=null&&sharedWithNonKeyboard.Contains(d.PhysicalId))continue;
                if(d.SourceQuality=="system_property"||d.Charging==true)continue;
                if(!d.Percent.HasValue||d.ConfirmedTime==DateTime.MinValue)continue;
                if(maxSkipSeconds>0&&(now-d.ConfirmedTime).TotalSeconds>=maxSkipSeconds)continue;
                DateTime lastInput=perDeviceInputUtc!=null?perDeviceInputUtc(d.PhysicalId):DateTime.MinValue;
                if(wirelessKbCount==1&&lastGlobalKeyboardInputUtc>lastInput)lastInput=lastGlobalKeyboardInputUtc;
                if(lastInput==DateTime.MinValue)lastInput=d.ConfirmedTime;
                double idleSec=(now-lastInput).TotalSeconds;
                if(idleSec>=idleThresholdSeconds) {
                    if(seen==null){seen=new HashSet<string>(StringComparer.Ordinal);skip=new List<string>();}
                    if(seen.Add(d.PhysicalId))skip.Add(d.PhysicalId);
                }
            }
            return skip==null||skip.Count==0?null:skip.ToArray();
        }
        readonly HashSet<string> sessionConfirmedDevices=new HashSet<string>(StringComparer.Ordinal);
        readonly HashSet<string> idleSkippedKeyboardPhysicalIds=new HashSet<string>(StringComparer.Ordinal);
        DateTime idleSkippedStampUtc=DateTime.MinValue;
        readonly HashSet<string> knownAdaptedRuntime=new HashSet<string>(StringComparer.Ordinal);
        bool knownAdaptedSeeded;
        internal DateTime ClockNow {get{return activityClock();}}
        internal DateTime NativeMouseLastInputUtc {get{return nativeMouseInputUtc;}}
        internal Func<bool> IsFullscreenBusy = NativeDisplay.IsFullscreenAppActive;
        bool wasFullscreenBusy;
        int freezeGeneration;

        // UI thread. Force also means startup, hotplug or activity, so only the originating
        // click can exempt a read. The progress indicator manualRefresh can outlive that click.
        bool FullscreenPaused(){
            bool frozen=!panelOpen&&DeviceSettings.Current.PausePollingInFullscreen&&IsFullscreenBusy!=null&&IsFullscreenBusy();
            if(genericWorker!=null&&genericWorker.FullscreenFrozen!=frozen)
                genericWorker.SetFullscreenFreeze(frozen,++freezeGeneration);
            if(frozen){
                wasFullscreenBusy=true;
                settleRepoll.Stop();
                activityTimer.Stop();
                activityRefresh.MergePendingIntoFullPoll();
            }
            return frozen;
        }
        bool ResumeFullscreenPolling(){
            if(!wasFullscreenBusy)return false;
            wasFullscreenBusy=false;
            RefreshBattery(false);
            return true;
        }
        ThemedToastPopup activeToast;
        internal ThemedToastRequest LastToastRequest {get; private set;}

        static readonly string[] GenericReceiverProductSubstrings = new[] {
            "dongle","receiver","wireless mouse","gaming mouse","usb mouse",
            "hid-compliant","2.4g","adapter","nano","8k dongle","4k dongle"
        };

        internal static string ResolveNativeMouseDisplayName(AudioBindings pref, BatteryReading reading) {
            string configured = pref == null || String.IsNullOrWhiteSpace(pref.MouseAlias) ? "ATK A9 Air+" : pref.MouseAlias;
            if (configured != "ATK A9 Air+") return configured;
            string hw = reading == null || String.IsNullOrWhiteSpace(reading.Product) ? null : reading.Product.Trim();
            if (String.IsNullOrEmpty(hw)) return configured;
            string lower = hw.ToLowerInvariant();
            for (int i = 0; i < GenericReceiverProductSubstrings.Length; i++) {
                if (lower.IndexOf(GenericReceiverProductSubstrings[i], StringComparison.Ordinal) >= 0) return configured;
            }
            if (hw.Length < 2 || hw.Length > 48) return configured;
            return SafeDiagnostic.Clean(hw);
        }

        internal string EffectiveNativeMouseName(AudioBindings pref) {
            return ResolveNativeMouseDisplayName(pref, Current ?? LastGood);
        }
        internal DateTime LastActiveInputUtc(string physicalId,string kind) {
            if(String.IsNullOrEmpty(physicalId)||String.IsNullOrEmpty(kind))return DateTime.MinValue;
            DateTime stamp;return activeInputUtc.TryGetValue(physicalId+":"+kind,out stamp)?stamp:DateTime.MinValue;
        }
        int CountWirelessKeyboards() {
            int count=0;
            for(int i=0;i<WirelessDevices.Length;i++) {
                var d=WirelessDevices[i];
                if(d!=null&&d.Kind=="keyboard"&&d.SourceQuality!="system_property")count++;
            }
            return count;
        }
        DateTime EffectiveActiveInputUtc(WirelessDevice device) {
            if(device==null)return DateTime.MinValue;
            DateTime inputAt=LastActiveInputUtc(device.PhysicalId,device.Kind);
            if(device.Kind=="keyboard"&&device.SourceQuality!="system_property"&&CountWirelessKeyboards()==1&&lastAnyKeyboardInputUtc>inputAt)
                inputAt=lastAnyKeyboardInputUtc;
            return inputAt;
        }
        internal BatteryView ViewWirelessDevice(WirelessDevice device,DateTime? nowOverride=null) {
            if(device==null)return new BatteryView {Name="无线设备"};
            DateTime now=nowOverride??activityClock();
            if(nowOverride==null)SyncKeyboardActivityClock();
            bool confirmed=sessionConfirmedDevices.Contains(device.Id);
            DateTime inputAt=EffectiveActiveInputUtc(device);
            bool skippedIdleKb=device.Kind=="keyboard"&&!String.IsNullOrEmpty(device.PhysicalId)&&idleSkippedKeyboardPhysicalIds.Contains(device.PhysicalId)&&UiState.Recent(idleSkippedStampUtc,now,UiState.FreshWindowSeconds()+30.0);
            return WirelessLayout.View(device,now,confirmed,inputAt,skippedIdleKb);
        }
        readonly Action<AudioBindings> saveConfiguration;
        internal Func<Point> CursorPosition=delegate{return Cursor.Position;};
        readonly Stopwatch audioOperationClock=new Stopwatch();
        bool pendingHeadsetRefresh,pendingHeadsetManual,pendingNativeManual,manualRefresh;
        int stageInFlight=-1;
        string audioTargetInFlight,inputTargetInFlight,dpiActionFailure,audioActionFailure,sessionActionNotice;
        DateTime dpiFailureAt,audioFailureAt,sessionNoticeAt;
        bool pendingAudioRefresh;
        int headsetBusy,audioBusy,headsetFailures;
        DateTime headsetCheckedUtc=DateTime.MinValue,audioCheckedUtc=DateTime.MinValue;
        HeadsetReading lastKnownHeadset;
        string pendingAudioOutput,pendingAudioInput;
        int pendingAudioHotkeyId;
        DateTime pendingAudioHotkeyAtUtc;
        DateTime lastAudioHotkeyNoticeUtc=DateTime.MinValue;
        readonly HeadsetAutoSwitchPolicy headsetAutoSwitch=new HeadsetAutoSwitchPolicy();
        bool initialWirelessSnapshotSeen;
        string pendingAutoAudioTarget;
        DateTime pendingAutoAudioAtUtc;
        bool? pendingMicrophoneMute;
        bool? microphoneTargetInFlight;
        int? pendingVolume,volumeTargetInFlight;
        string pendingVolumeEndpoint;
        sealed class PendingSessionOp {
            internal string SessionKey;
            internal int? Volume;
            internal bool? Mute;
            internal string RouteEndpoint;
            internal bool IsRoute;
            internal AudioCommand Command;
        }
        bool pendingSessionRead;
        string sessionKeyInFlight;
        int? sessionVolumeInFlight;
        bool? sessionMuteInFlight;
        readonly List<PendingSessionOp> pendingSessionOps=new List<PendingSessionOp>();
        AudioCommand pendingOutputCommand,pendingInputCommand,pendingMuteCommand,pendingVolumeCommand;
        int audioGeneration;
        string audioScopeDeviceId;
        DateTime actionRequestedAt;
        Details details;int busy;volatile bool disposed;
        readonly object audioEventsGate=new object();
        bool switching,panelOpen,pendingRead,pendingBattery;
        int pendingStage=-1;
        NativeDpiRequest pendingNativeDpi;
        int nativeEpoch,discardedNativeResults;
        bool nativeNeedsReconcile;
        string nativeDeviceKey;
        readonly string instanceId=Guid.NewGuid().ToString("N");
        readonly int processId=Process.GetCurrentProcess().Id;
        readonly DateTime processStartedAtUtc=Process.GetCurrentProcess().StartTime.ToUniversalTime();
        DateTime lastSyncUtc=DateTime.MinValue,lastAudioEventWirelessKickUtc=DateTime.MinValue,lastAutoAudioRefreshKickUtc=DateTime.MinValue,lastSlowBackgroundTickUtc=DateTime.MinValue;
        string lastAutoSwitchModeKey;
        int completedReads,completedWirelessReads,completedSwitches;
        int iconUpdates;
        public BatteryReading Current,LastGood;
        public DpiConfig Dpi;
        public HeadsetReading Headset;
        public AudioReading Audio;
        public string ErrorMessage="Not yet read";
        public string DpiError="";
        public bool IsRefreshing {get{return busy!=0;}}
        public bool IsDpiRefreshing {get{return switching||pendingStage>=0;}}
        internal int? PendingNativeDpiStage {get{return pendingStage>=0?(int?)pendingStage:(stageInFlight>=0?(int?)stageInFlight:null);}}
        public bool IsAudioBusy {get{return audioBusy!=0;}}
        public bool IsHeadsetRefreshing {get{return headsetBusy!=0;}}
        public bool AudioControlsAvailable {get{return !audioNeedsReconcile;}}
        public string AudioScopeDeviceId {get{return audioScopeDeviceId;}}
        public AudioBindings AudioScopeSettings {get{return DeviceSettings.ForAudioDevice(audioScopeDeviceId);}}
        public int? DesiredVolume {get{return pendingVolume??volumeTargetInFlight;}}
        internal int? DesiredSessionVolume(string sessionKey) {
            if(String.IsNullOrEmpty(sessionKey))return null;
            for(int i=pendingSessionOps.Count-1;i>=0;i--) {
                var op=pendingSessionOps[i];
                if(op.Volume.HasValue&&String.Equals(op.SessionKey,sessionKey,StringComparison.OrdinalIgnoreCase))return op.Volume;
            }
            if(sessionVolumeInFlight.HasValue&&String.Equals(sessionKeyInFlight,sessionKey,StringComparison.OrdinalIgnoreCase))return sessionVolumeInFlight;
            return null;
        }
        internal bool? DesiredSessionMute(string sessionKey) {
            if(String.IsNullOrEmpty(sessionKey))return null;
            for(int i=pendingSessionOps.Count-1;i>=0;i--) {
                var op=pendingSessionOps[i];
                if(!String.Equals(op.SessionKey,sessionKey,StringComparison.OrdinalIgnoreCase))continue;
                if(op.Mute.HasValue)return op.Mute;
                if(op.Volume.HasValue&&op.Volume.Value>0)return false;
            }
            if(String.Equals(sessionKeyInFlight,sessionKey,StringComparison.OrdinalIgnoreCase)) {
                if(sessionMuteInFlight.HasValue)return sessionMuteInFlight;
                if(sessionVolumeInFlight.HasValue&&sessionVolumeInFlight.Value>0)return false;
            }
            return null;
        }
        internal bool DiagnosticsEnabled {get{return persistStatus;}}
        internal bool NativeDpiVerified {get{return !nativeNeedsReconcile&&NativeMousePresent&&Dpi!=null&&Dpi.Stages!=null&&Dpi.Stages.Count>0&&Dpi.Stages.Count<=8&&Dpi.ActiveStage>=0&&Dpi.ActiveStage<Dpi.Stages.Count&&MouseBattery.ValidDeviceKey(Dpi.DeviceKey)&&String.IsNullOrEmpty(DpiError)&&UiState.Recent(Dpi.TimestampUtc,DateTime.UtcNow,90);}}
        internal bool CanSetNativeDpi {get{return DeviceSettings.Current.DpiControlEnabled&&!disposed&&!sessionLocked&&NativeDpiVerified;}}
        internal string NativeDpiToken {get{if(!CanSetNativeDpi)return null;var key=new StringBuilder(Dpi.DeviceKey+"@"+nativeEpoch);foreach(var stage in Dpi.Stages)key.Append('|').Append(stage.XDpi).Append('/').Append(stage.YDpi);return key.ToString();}}
        internal string StorageHealthText {get{return fileWriter.GetHealth(Path.Combine(DeviceSettings.DataDirectory,"status.json")).Describe(DateTime.UtcNow);}}
        static MouseSnapshot ReadWithRetry(bool includeBattery) {
            MouseSnapshot result=null;
            for(int attempt=0;attempt<2;attempt++) {
                try {
                    bool includeDpi=DeviceSettings.Current.DpiControlEnabled;
                    var next=MouseBattery.ReadSnapshot(includeBattery&&(result==null||result.Battery==null),includeDpi);
                    if(result!=null&&result.Battery!=null&&next.Battery==null&&result.DeviceKey==next.DeviceKey){next.Battery=result.Battery;next.BatteryError=null;}
                    result=next;
                    if((result.Dpi!=null||!includeDpi)&&(!includeBattery||result.Battery!=null))break;
                } catch(Exception e) {
                    if(result==null)result=new MouseSnapshot {BatteryError=e.Message,DpiError=e.Message};
                }
                if(attempt<1)Thread.Sleep(150);
            }
            return result;
        }
        internal static string SafeTruncate(string value,int maxLength){
            if(String.IsNullOrEmpty(value)||maxLength<=0)return "";
            if(value.Length<=maxLength)return value;
            int cut=maxLength;
            if(cut>0&&Char.IsHighSurrogate(value[cut-1]))cut--;
            return cut>0?value.Substring(0,cut):"";
        }
        internal static bool WithinCooldown(DateTime nowUtc,DateTime lastUtc,double seconds){
            return lastUtc!=DateTime.MinValue&&nowUtc>=lastUtc&&(nowUtc-lastUtc).TotalSeconds<seconds;
        }
        internal static bool IsSafeExternalUrl(string url,out Uri uri){
            uri=null;
            if(String.IsNullOrWhiteSpace(url))return false;
            if(!Uri.TryCreate(url.Trim(),UriKind.Absolute,out uri))return false;
            return uri.Scheme==Uri.UriSchemeHttp||uri.Scheme==Uri.UriSchemeHttps;
        }
        internal static void OpenExternalUrl(string url){
            Uri uri;
            if(!IsSafeExternalUrl(url,out uri))throw new ArgumentException("Unsupported external URL scheme.","url");
            using(Process.Start(new ProcessStartInfo(uri.AbsoluteUri) {UseShellExecute=true})){}
        }
        const double MaxCacheFutureSkewSeconds=5.0;
        internal static bool IsFreshCachedWirelessAge(DateTime nowUtc,DateTime confirmedUtc){
            if(confirmedUtc==DateTime.MinValue)return false;
            var age=nowUtc-confirmedUtc;
            return age.TotalSeconds>=-MaxCacheFutureSkewSeconds&&age.TotalDays<=7.0;
        }
        internal List<WirelessDevice> SnapshotCachedWirelessDevices(){
            DateTime nowUtc=DateTime.UtcNow;
            var list=new List<WirelessDevice>();
            foreach(var device in wirelessCache.Values){
                if(device==null||String.IsNullOrEmpty(device.Id)||!device.Percent.HasValue)continue;
                if(!IsFreshCachedWirelessAge(nowUtc,device.ConfirmedTime))continue;
                var copy=device.BatteryCacheCopy();
                if(copy!=null)list.Add(copy);
            }
            list.Sort(delegate(WirelessDevice a,WirelessDevice b){return b.ConfirmedTime.CompareTo(a.ConfirmedTime);});
            return list;
        }
        public TrayContext(bool showPanel=false) : this(showPanel,ReadWithRetry,MouseBattery.SetActiveDpiStage,HeadsetBattery.Read,AudioBrokerClient.Read,true,AudioBrokerClient.Switch,AudioBrokerClient.Mute,AudioBrokerClient.Volume,null,AudioBrokerClient.Execute,null,null,MouseBattery.SetActiveDpiStage,null,true) {
            updates=new UpdateController(dispatch,UpdateIcon,delegate(string title,string message,bool update){balloonRoute.Set(update?TrayBalloonKind.Update:TrayBalloonKind.LowBattery);ShowBalloonIfTrayVisible(5000,title,SafeTruncate(message,240),ToolTipIcon.Info);}) {OpenSupportPage=OpenSupportSectionFromUpdate};
            BeginStartupHealthHandshake();
            // Program.Main already holds Local\ATK-A9-Air-Battery-Tray for this lifetime.
            FeedbackReplies=new FeedbackReplies(FeedbackStore.Current,new FeedbackHttp());
            feedbackChecks=new FeedbackReplyController(FeedbackReplies,dispatch,delegate(FeedbackBalloon balloon){balloonRoute.Set(TrayBalloonKind.Feedback,balloon.Number);ShowBalloonIfTrayVisible(5000,balloon.Title,balloon.Text,ToolTipIcon.Info);});
            deviceDebounce.Interval=1200;deviceDebounce.Tick+=delegate {if(disposed)return;deviceDebounce.Stop();if(displayOff)return;RefreshBattery(false);};
            hotplugDebounce.Interval=HotplugDebouncePolicy.DefaultDebounceMs;hotplugDebounce.Tick+=delegate {if(disposed)return;hotplugDebounce.Stop();if(displayOff)return;RefreshHotplug();};
            settleRepoll.Tick+=delegate {if(disposed)return;settleRepoll.Stop();if(displayOff)return;RequestWirelessRead(false,null,null,true);};
            deviceEvents=new DeviceEventsWindow(
                delegate {if(!disposed&&!systemShuttingDown&&!displayOff){ActivityTopologyChanged();deviceDebounce.Stop();deviceDebounce.Start();}},
                HandleSystemAppearanceChanged,
                delegate(bool locked){sessionLocked=locked;refresh.Interval=locked?Math.Max(300000,DeviceSettings.Current.BackgroundSeconds*1000):DesiredRefreshIntervalMs();if(locked){activityTimer.Stop();if(details!=null&&!details.IsDisposed)details.CloseAnimated();}else if(!systemShuttingDown&&!displayOff){deviceDebounce.Stop();deviceDebounce.Start();}},
                delegate{if(!disposed){trayIcons.RecreateAll();if(taskbarOverlay!=null)taskbarOverlay.NotifyTaskbarRecreated();}},
                HandleSessionEnding,HandleEndSession,HandleAudioHotkey,
                delegate {if(!disposed&&!systemShuttingDown&&!displayOff){QueueNativeEvent(NativeDeviceEventKind.HidOrUsbHotplug);}},
                HandleDisplayOffChanged);
            ApplyAudioHotkeys();
            sessionEndingHandler=delegate{SystemShutdown.NotifySessionEnding();if(genericWorker!=null)genericWorker.MarkShuttingDown();};
            Microsoft.Win32.SystemEvents.SessionEnding+=sessionEndingHandler;
            // Wake: readings still render immediately; only Toast/sound/vibration/Webhook wait for a fresh read.
            alertResumeTimer.Tick+=delegate{if(disposed)return;alertResumeTimer.Stop();UpdateIcon();};
            powerModeHandler=delegate(object sender,Microsoft.Win32.PowerModeChangedEventArgs e){
                if(e.Mode!=Microsoft.Win32.PowerModes.Resume||disposed)return;
                try{dispatch.BeginInvoke((MethodInvoker)delegate{if(!disposed)HandlePowerResume();});}
                catch(ObjectDisposedException ex){SafeDiagnostic.Transition("power_resume","dispatch:"+ex.GetType().Name);}
                catch(InvalidOperationException ex){SafeDiagnostic.Transition("power_resume","dispatch:"+ex.GetType().Name);}
            };
            try{Microsoft.Win32.SystemEvents.PowerModeChanged+=powerModeHandler;}catch(Exception ex){powerModeHandler=null;SafeDiagnostic.Transition("power_resume","subscribe:"+ex.GetType().Name);}
            try{mouseActivity=new MouseActivityListener(HandleMouseActivity,delegate(Action action){if(disposed)return;try{dispatch.BeginInvoke((MethodInvoker)delegate{if(!disposed)action();});}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("mouse_activity","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("mouse_activity","dispatch:"+ex.GetType().Name);}});activityListenerState="ready";}catch(Exception){activityListenerState="unavailable";SafeDiagnostic.Transition("mouse_activity","unavailable");}
            eventBusTimer.Interval=40;
            eventBusTimer.Tick+=delegate {
                if(disposed){eventBusTimer.Stop();return;}
                bool trigWireless,trigAudio;long obsMs;
                if(!eventBusCoalescer.TryDispatch(NativeDeviceEventBus.MonotonicMs(),out trigWireless,out trigAudio,out obsMs)){
                    return;
                }
                eventBusTimer.Stop();
                if(trigAudio)RequestAudioRead(true);
                if(trigWireless&&!displayOff&&!sessionLocked){
                    Interlocked.Exchange(ref pendingEventObservedMs,obsMs);
                    HotplugTopologyChanged();
                    RequestHeadsetRead(true);
                    if(DeviceSettings.Current!=null&&AudioBindings.NormalizeAutoSwitchHeadsetAudio(DeviceSettings.Current.AutoSwitchHeadsetAudio)!="off"&&!WithinCooldown(DateTime.UtcNow,lastAudioEventWirelessKickUtc,3.0)){
                        lastAudioEventWirelessKickUtc=DateTime.UtcNow;
                        RequestWirelessRead(true);
                    }else{
                        RequestWirelessHotplugSync();
                    }
                }else if(trigAudio){
                    eventBusCoalescer.RecordUiApplied(obsMs,NativeDeviceEventBus.MonotonicMs());
                }
            };
            try{nativeEventBus=new NativeDeviceEventBus(delegate(NativeDeviceEventKind kind){QueueNativeEvent(kind);});}
            catch(Exception ex){nativeEventBus=null;SafeDiagnostic.Transition("native_event_bus","init:"+ex.GetType().Name);}
            audioDebounce.Interval=200;audioDebounce.Tick+=delegate{if(disposed)return;audioDebounce.Stop();RequestAudioRead(true);if(!displayOff&&!sessionLocked&&DeviceSettings.Current!=null&&AudioBindings.NormalizeAutoSwitchHeadsetAudio(DeviceSettings.Current.AutoSwitchHeadsetAudio)!="off"&&!WithinCooldown(DateTime.UtcNow,lastAudioEventWirelessKickUtc,5.0)){lastAudioEventWirelessKickUtc=DateTime.UtcNow;RequestWirelessRead(true);}};
            ThreadPool.QueueUserWorkItem(delegate{try{var listener=AudioControl.ListenTopology(delegate(bool topologyChanged){if(disposed)return;QueueNativeEvent(topologyChanged?NativeDeviceEventKind.AudioEndpointTopology:NativeDeviceEventKind.AudioVolumeOrProperty);});bool disposeNow=false;lock(audioEventsGate){if(disposed)disposeNow=true;else{audioEvents=listener;audioNotifyReady=listener.Ready;}}if(disposeNow)listener.Dispose();}catch(Exception){SafeDiagnostic.Transition("audio_notifications","unavailable");}});
            try {string path=Path.Combine(DeviceSettings.DataDirectory,"low-battery-state.txt");if(!ReadingCache.HasReparsePointInPath(path)&&File.Exists(path)&&new FileInfo(path).Length<65536){string text=File.ReadAllText(path);lowBattery.Restore("mouse",text.Contains("mouse=1"));lowBattery.Restore("headset",text.Contains("headset=1"));foreach(System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text,@"(?m)^(device-[a-f0-9]{24})=1\r?$"))lowBattery.Restore(match.Groups[1].Value,true);}}catch(IOException ex){SafeDiagnostic.Transition("low_battery_state","restore:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("low_battery_state","restore:"+ex.GetType().Name);}
        }
        internal TrayContext(bool showPanel,Func<bool,MouseSnapshot> read,Func<int,DpiConfig> select) : this(showPanel,read,select,null,null) {}
        internal TrayContext(bool showPanel,Func<bool,MouseSnapshot> read,Func<int,DpiConfig> select,Func<HeadsetReading> headsetReader,Func<AudioReading> audioReader,bool diagnostics=false,Func<string,AudioReading> outputWriter=null,Func<bool,AudioReading> muteWriter=null,Func<string,int,AudioReading> volumeWriter=null,Func<bool> leftButtonReader=null,Func<AudioCommand,AudioReading> audioCommandRunner=null,GenericBatteryWorker wirelessReader=null,Func<DateTime> activityTime=null,Func<NativeDpiRequest,DpiConfig> nativeDpiWriter=null,Action<AudioBindings> configurationWriter=null,bool enableDevicePacks=false,FamilyMemoryStore familyMemoryStore=null,string dataDirectory=null) {
            Localization.SetLanguage(DeviceSettings.Current.Language);
            notifier=new BatteryNotifier(lowBattery);
            if(diagnostics)notifier.EnablePersistence(Path.Combine(DeviceSettings.DataDirectory,"battery-alert-state.txt"),fileWriter.Enqueue);
            persistStatus=diagnostics;
            if(diagnostics){UsbLinkReader=UsbLinkInspector.Inspect;RawInputRegistry=new RawInputRegistry();}
            persistWirelessCache=diagnostics||dataDirectory!=null;
            familyMemory=familyMemoryStore??(diagnostics?new FamilyMemoryStore():new FamilyMemoryStore((string)null));
            wirelessCachePath=Path.Combine(dataDirectory??DeviceSettings.DataDirectory,"wireless-cache.json");
            batteryHistoryPath=Path.Combine(dataDirectory??DeviceSettings.DataDirectory,"battery-history.json");
            dailySummaryPath=Path.Combine(dataDirectory??DeviceSettings.DataDirectory,"battery-daily-summary.json");
            if(persistStatus&&DeviceSettings.Current.RememberReadings){
                batteryHistory.LoadFromFile(batteryHistoryPath,activityTime!=null?activityTime():DateTime.UtcNow);
                dailySummary.LoadFromFile(dailySummaryPath);
            }
            readSnapshot=read;selectStage=select;readHeadset=headsetReader;readAudio=audioReader;writeOutput=outputWriter;writeMute=muteWriter;writeVolume=volumeWriter;
            writeAudioCommand=audioCommandRunner;
            writeNativeDpi=nativeDpiWriter;
            genericWorker=wirelessReader;
            activityClock=activityTime??new Func<DateTime>(delegate{return DateTime.UtcNow;});
            saveConfiguration=configurationWriter??DeviceSettings.SaveConfiguration;
            controlCenter=new ControlCenterController(this);
            desktopWidget=new DesktopWidgetController(this);
            localApi=new LocalApiController(this,dataDirectory);
            taskbarOverlay=new TaskbarBatteryOverlayController(this);
            activityTimer.Tick+=delegate{if(disposed)return;activityTimer.Stop();DrainActivityRefresh();};
            readLeftButton=leftButtonReader??new Func<bool>(NativeDisplay.IsLeftButtonPressed);
            if(diagnostics){if(genericWorker==null){
                genericWorker=new GenericBatteryWorker();
                genericWorker.UseFamilyMemory(familyMemory);
                if(enableDevicePacks){
                devicePacks=new DevicePackManager(Path.Combine(DeviceSettings.DataDirectory,"device-pack"),new UpdateHttp(AppRuntime.Version,15000),genericWorker.ActivatePack,DateTime.UtcNow);
                genericWorker.UseDevicePacks(devicePacks);devicePackChecks=new DevicePackController(devicePacks);
                }
            }else if(familyMemoryStore!=null)genericWorker.UseFamilyMemory(familyMemory);
            try{NativeMousePresent=MouseBattery.Enumerate().Count>0;}catch{NativeMousePresent=false;}}
            else if(genericWorker!=null&&familyMemoryStore!=null)genericWorker.UseFamilyMemory(familyMemory);
            var unused=dispatch.Handle;
            var menu=new ContextMenuStrip();
            var detail=new ToolStripMenuItem(Localization.T("tray.detail","设备电量与音频"));detail.Click+=delegate {ShowDetails();};menu.Items.Add(detail);
            var volumeMixerItem=new ToolStripMenuItem(Localization.T("tray.volume_mixer","应用音量混音器")){Name="TrayVolumeMixerMenuItem"};volumeMixerItem.Click+=delegate {ShowVolumeMixerFromWidget();};menu.Items.Add(volumeMixerItem);
            var controlCenterItem=new ToolStripMenuItem(Localization.T("tray.control_center","控制中心"));controlCenterItem.Click+=delegate {ShowControlCenter();};menu.Items.Add(controlCenterItem);
            var unlockWidgetItem=new ToolStripMenuItem(Localization.T("tray.unlock_widget","解锁桌面小组件（关闭穿透）")){Visible=false};
            unlockWidgetItem.Click+=delegate {
                var p=DeviceSettings.Current;
                if(p.DesktopWidget!=null&&p.DesktopWidget.ClickThrough){
                    p.DesktopWidget.ClickThrough=false;
                    try{SavePreferences(p);ConfigurationChanged(false);}catch(Exception ex){SafeDiagnostic.Transition("desktop_widget","unlock_save_failed:"+ex.GetType().Name);}
                }
            };
            menu.Items.Add(unlockWidgetItem);
            var rescueSkinPluginItem=new ToolStripMenuItem(Localization.T("tray.rescue_skin","归位并解锁桌面插件")){Visible=false};
            rescueSkinPluginItem.Click+=delegate {if(SkinPluginLauncher.IsRunning())SkinPluginLauncher.SendRescue();};
            menu.Items.Add(rescueSkinPluginItem);
            var scenesMenu=new ToolStripMenuItem("场景联动"){Name="TrayScenesMenu"};
            menu.Items.Add(scenesMenu);
            audioSettingsMenu.Text=Localization.T("tray.audio_settings","音源设置");
            menu.Items.Add(audioSettingsMenu);
            var settingsItem=new ToolStripMenuItem(Localization.T("tray.settings","设置"));settingsItem.Click+=delegate {ShowSettings();};menu.Items.Add(settingsItem);
            var checkUpdates=new ToolStripMenuItem(Localization.T("tray.check_updates","检查更新"));checkUpdates.Click+=delegate{if(UpdateAvailable)OpenUpdate();else CheckUpdates();};menu.Items.Add(checkUpdates);
            var localZipUpgradeItem=new ToolStripMenuItem(Localization.T("tray.local_zip_upgrade","从本地安装包更新…")) {Name="TrayLocalZipUpgradeMenuItem"};localZipUpgradeItem.Click+=delegate{if(updates!=null)updates.OpenLocalZipUpgrade();};menu.Items.Add(localZipUpgradeItem);
            var pinInstallItem=new ToolStripMenuItem(Localization.T("tray.pin_install","固定安装到本机程序目录…")) {Name="TrayPinInstallMenuItem",Visible=false};pinInstallItem.Click+=delegate{PromptOneClickFixedInstall();};menu.Items.Add(pinInstallItem);
            var myFeedback=new ToolStripMenuItem(Localization.T("tray.my_feedback","我的反馈"));myFeedback.Click+=delegate{OpenMyFeedback();};menu.Items.Add(myFeedback);
            var update=new ToolStripMenuItem(Localization.T("tray.refresh","刷新"));update.Click+=delegate {RefreshBattery();};menu.Items.Add(update);
            menu.Items.Add(new ToolStripSeparator());
            var exit=new ToolStripMenuItem(Localization.T("tray.exit","退出"));exit.Click+=delegate {ExitThread();};menu.Items.Add(exit);
            menu.Opening+=delegate {
                detail.Text=Localization.T("tray.detail","设备电量与音频");
                volumeMixerItem.Text=Localization.T("tray.volume_mixer","应用音量混音器");
                controlCenterItem.Text=Localization.T("tray.control_center","控制中心");
                unlockWidgetItem.Text=Localization.T("tray.unlock_widget","解锁桌面小组件（关闭穿透）");
                rescueSkinPluginItem.Text=Localization.T("tray.rescue_skin","归位并解锁桌面插件");
                update.Text=Localization.T("tray.refresh","刷新");
                audioSettingsMenu.Text=Localization.T("tray.audio_settings","音源设置");
                settingsItem.Text=Localization.T("tray.settings","设置");
                checkUpdates.Text=UpdateAvailable?Localization.Format("tray.view_update","查看新版本 {0}",updates.Version):Localization.T("tray.check_updates","检查更新");
                localZipUpgradeItem.Text=Localization.T("tray.local_zip_upgrade","从本地安装包更新…");
                localZipUpgradeItem.Visible=updates!=null;
                pinInstallItem.Text=Localization.T("tray.pin_install","固定安装到本机程序目录…");
                pinInstallItem.Visible=persistStatus&&PortableInstallGuide.IsPromptReady(Application.ExecutablePath,DeviceSettings.DataDirectory);
                int unread=FeedbackReplies!=null&&FeedbackReplies.Store!=null?FeedbackReplies.Store.Unread:0;
                myFeedback.Text=unread>0?Localization.Format("tray.my_feedback_unread","我的反馈（{0}）",unread):Localization.T("tray.my_feedback","我的反馈");
                exit.Text=Localization.T("tray.exit","退出");
                var dw=DeviceSettings.Current.DesktopWidget;
                unlockWidgetItem.Visible=dw!=null&&dw.Enabled&&dw.ClickThrough;
                rescueSkinPluginItem.Visible=SkinPluginLauncher.IsRunning();
                while(scenesMenu.DropDownItems.Count>0){var oldMi=scenesMenu.DropDownItems[0];scenesMenu.DropDownItems.RemoveAt(0);oldMi.Dispose();}
                var scCfg=(DeviceSettings.Current.SceneAutomation??new SceneAutomationSettings()).Clone();
                scCfg.EnsurePresets();
                for(int si=0;si<scCfg.Presets.Count;si++){
                    var rule=scCfg.Presets[si];
                    if(rule==null)continue;
                    string rId=rule.Id;
                    bool activeManual=scCfg.Enabled&&String.Equals(scCfg.ActiveManualSceneId,rId,StringComparison.OrdinalIgnoreCase);
                    var mi=new ToolStripMenuItem(rule.Name){Checked=activeManual};
                    mi.Click+=delegate{
                        var p=DeviceSettings.Current;
                        p.SceneAutomation.EnsurePresets();
                        if(activeManual){p.SceneAutomation.ActiveManualSceneId=null;}
                        else{p.SceneAutomation.Enabled=true;p.SceneAutomation.ActiveManualSceneId=rId;}
                        try{saveConfiguration(p);ConfigurationChanged(false);}catch(Exception ex){SafeDiagnostic.Transition("scene_tray","save_err:"+ex.GetType().Name);}
                    };
                    scenesMenu.DropDownItems.Add(mi);
                }
                if(!String.IsNullOrEmpty(scCfg.ActiveManualSceneId)){
                    scenesMenu.DropDownItems.Add(new ToolStripSeparator());
                    var clearMi=new ToolStripMenuItem("退出当前场景");
                    clearMi.Click+=delegate{
                        var p=DeviceSettings.Current;
                        p.SceneAutomation.EnsurePresets();
                        p.SceneAutomation.ActiveManualSceneId=null;
                        try{saveConfiguration(p);ConfigurationChanged(false);}catch(Exception ex){SafeDiagnostic.Transition("scene_tray","clear_err:"+ex.GetType().Name);}
                    };
                    scenesMenu.DropDownItems.Add(clearMi);
                }
                BuildAudioSettingsMenu();
            };
            ThemedContextMenu.Apply(menu);
            ConfigureTrayIcon(tray,menu);
            trayIcons=new TrayIconSet(new NativeTrayIcon(tray,diagnostics),delegate(string id){var extra=new NotifyIcon();ConfigureTrayIcon(extra,menu);return new NativeTrayIcon(extra,diagnostics);});
            if(diagnostics&&DeviceSettings.Current.RememberReadings)ReadingCache.Load(Path.Combine(DeviceSettings.DataDirectory,"readings-cache.json"),out LastGood,out lastKnownHeadset);
            if((diagnostics||dataDirectory!=null)&&DeviceSettings.Current.RememberReadings){
                foreach(var device in ReadingCache.LoadWireless(wirelessCachePath)){
                    wirelessCache[device.Id]=device;
                    if(device!=null&&String.Equals(device.Kind,"headset",StringComparison.OrdinalIgnoreCase)&&!String.IsNullOrEmpty(device.PhysicalId)&&headsetPhysicalIds.Count<64)headsetPhysicalIds.Add(device.PhysicalId);
                }
            }
            UpdateIcon();
            RecordCurrentAppearanceState();
            if(desktopWidget!=null)desktopWidget.ApplySettings();
            if(localApi!=null)localApi.ApplySettings();
            if(diagnostics&&DeviceSettings.Current.SkinPluginAutoStart)dispatch.BeginInvoke((MethodInvoker)delegate{TryAutoStartSkinPlugin();});
            if(diagnostics) {
                skinWatchdogTimer=new System.Windows.Forms.Timer {Interval=1000};
                skinWatchdogTimer.Tick+=delegate {
                    if(disposed||systemShuttingDown||sessionLocked||displayOff)return;
                    // Reuse the one-second heartbeat even when the background poll interval is long.
                    if(!FullscreenPaused())ResumeFullscreenPolling();
                    try {
                        string previous=SkinWatchdogStatus;
                        SkinPluginLauncher.PollWatchdog(DateTime.UtcNow);
                        if(previous!=SkinWatchdogStatus&&controlCenter!=null)controlCenter.NotifyDataChanged();
                    } catch(Exception ex){SafeDiagnostic.Transition("skin_plugin","watchdog_poll:"+ex.GetType().Name);}
                };
                skinWatchdogTimer.Start();
            }
            if(diagnostics)TryInitializeDefaultAutoStart();
            if(taskbarOverlay!=null)taskbarOverlay.ApplySettings();
            ApplyAudioHotkeys();
            ApplySceneAutomationSettings();
            refresh.Interval=DesiredRefreshIntervalMs();refresh.Tick+=delegate {
                if(disposed||displayOff)return;
                if(FullscreenPaused()){RequestAudioRead(false);return;}
                if(ResumeFullscreenPolling()||panelOpen)return;
                int desiredMs=DesiredRefreshIntervalMs();
                if(refresh.Interval!=desiredMs)refresh.Interval=desiredMs;
                bool fastWatch=IsFastOfflineHeadsetWatchActive();
                DateTime tickNow=DateTime.UtcNow;
                bool slowDue=!fastWatch||!WithinCooldown(tickNow,lastSlowBackgroundTickUtc,Math.Max(5.0,DeviceSettings.Current.BackgroundSeconds-2.0));
                if(slowDue){lastSlowBackgroundTickUtc=tickNow;RequestRead(true,false);RequestAudioRead(false);}
                RequestHeadsetRead(false);RequestWirelessRead(false);
            };refresh.Start();
            expiryTimer.Tick+=delegate{if(disposed)return;expiryTimer.Stop();UpdateIcon();};
            operationTimer.Interval=500;operationTimer.Tick+=delegate{if(disposed)return;if(audioBusy!=0&&audioOperationClock.IsRunning&&audioOperationClock.Elapsed.TotalSeconds>4){audioActionFailure="音频响应较慢，结果尚未确认";audioFailureAt=DateTime.UtcNow;if(details!=null&&!details.Disposing&&!details.IsDisposed)details.Invalidate();}};
            liveSync.Interval=2000;liveSync.Tick+=delegate {
                if(disposed||!panelOpen||details==null||details.IsDisposed||!details.Visible){liveSync.Stop();return;}
                DateTime syncNow=DateTime.UtcNow;
                bool batteryDue=Current==null||syncNow<Current.TimestampUtc||(syncNow-Current.TimestampUtc).TotalSeconds>=30;
                RequestRead(batteryDue,false);
                RequestHeadsetRead(false);RequestAudioRead(false);
                RequestWirelessRead(false);
            };
            tray.BalloonTipClicked+=delegate {balloonRoute.Click(OpenUpdate,delegate{ShowDetails(true);},delegate(long number){OpenMyFeedback(number);});};
            RefreshBattery(false);
            if(showPanel)dispatch.BeginInvoke((MethodInvoker)delegate {ShowDetails(true);});
        }
        void ConfigureTrayIcon(NotifyIcon notify,ContextMenuStrip menu){
            notify.ContextMenuStrip=menu;
            // MouseClick omits the second release of a Windows double-click.
            notify.MouseDown+=delegate(object sender,MouseEventArgs e){HandleTrayMouseDown(e.Button);};
            notify.MouseUp+=delegate(object sender,MouseEventArgs e){HandleTrayMouseUp(e.Button);};
        }
        void ShowDetails(bool fromLauncher=false) {
            if(details!=null&&!details.IsDisposed){details.Reveal();TriggerPopupOpenDpiSync();return;}
            details=new Details(this);details.OpenAnimated(fromLauncher);
            TriggerPopupOpenDpiSync();
        }
        void TriggerPopupOpenDpiSync() {
            if(disposed||clearingHistory||!DeviceSettings.Current.DpiControlEnabled||genericWorker==null||!genericWorker.Available)return;
            if(WithinCooldown(DateTime.UtcNow,genericFullCompleted,3.0)||WithinCooldown(DateTime.UtcNow,genericChecked,3.0))return;
            bool hasDpiMouse=false;
            for(int i=0;i<WirelessDevices.Length;i++) {
                var d=WirelessDevices[i];
                if(d!=null&&d.Kind=="mouse"&&d.Dpi!=null&&d.Dpi.Supported){hasDpiMouse=true;break;}
            }
            if(hasDpiMouse)RequestWirelessRead(true);
        }
        internal void ShowVolumeMixerFromWidget() {
            if(disposed)return;
            if(details!=null&&!details.IsDisposed){
                details.Reveal();
                details.ShowVolumeMixer();
                return;
            }
            details=new Details(this);
            details.OpenAnimated(false);
            details.ShowVolumeMixer();
        }
        internal void RequestUpdatedPanel() {
            if(disposed)return;
            if(taskbarOverlay!=null)taskbarOverlay.SchedulePostUpdateRecovery();
            if(updatedPanelRequest==null)updatedPanelRequest=new UpdatedPanelRequest(delegate{return TrayPanelPlacement.FindIcon(tray,DeviceSettings.Current.LastTrayIconPosition);},TrayPanelPlacement.Fallback,OpenUpdatedPanel);
            updatedPanelRequest.Start();
        }
        internal void OpenUpdatedPanel(TrayPanelAnchor placement) {
            if(disposed)return;
            if(details==null||details.IsDisposed)details=new Details(this);
            details.OpenUpdated(placement);
            if(!updatedNoticeShown){updatedNoticeShown=true;details.NoticeUpdated();}
            if(taskbarOverlay!=null)taskbarOverlay.NotifyPopupStateChanged();
        }
        internal bool LeftButtonPressed {get{return readLeftButton();}}
        internal bool OwnsDetails(Details popup){return !disposed&&details==popup;}
        internal void HandleTrayMouseDown(MouseButtons button) {
            if(button!=MouseButtons.Left||disposed)return;
            if(details!=null&&!details.IsDisposed&&details.ActivateFeedback()){trayPressPending=true;trayPressTarget=null;trayPressCloses=false;return;}
            trayPressPending=true;trayPressTarget=details!=null&&!details.IsDisposed?details:null;
            trayPressCloses=trayPressTarget!=null&&!trayPressTarget.IsClosing;
            if(!trayPressCloses&&trayPressTarget!=null)trayPressTarget.CancelDeferredDeactivation();
            if(DiagnosticsEnabled)SafeDiagnostic.Transition("tray_popup","down closes="+trayPressCloses+" hasTarget="+(trayPressTarget!=null));
        }
        internal void HandleTrayMouseUp(MouseButtons button) {
            if(button!=MouseButtons.Left||disposed)return;
            if(details!=null&&!details.IsDisposed&&details.ActivateFeedback()){
                trayPressPending=false;trayPressCloses=false;trayPressTarget=null;return;
            }
            var target=trayPressPending?trayPressTarget:details;
            // Up-only tray mirrors should also close a surviving popup, never reverse
            // a dismissal. With paired notifications the down-time intent wins.
            bool hadPendingPress=trayPressPending;
            bool close=trayPressPending?trayPressCloses:target!=null&&!target.IsDisposed;
            trayPressPending=false;trayPressCloses=false;trayPressTarget=null;
            if(DiagnosticsEnabled)SafeDiagnostic.Transition("tray_popup","up close="+close+" hadPending="+hadPendingPress+" dtClose="+(NowMonotonicMs()-lastDetailsDeactivateCloseMs));
            if(close){if(target!=null&&!target.IsDisposed&&OwnsDetails(target))target.CloseAnimated();return;}
            // Swallow only an unpaired trailing MouseUp immediately after deactivation close;
            // a fresh paired Down+Up (e.g. deliberate reopen after drag-out) must open normally.
            if(!hadPendingPress&&NowMonotonicMs()-lastDetailsDeactivateCloseMs<=220)return;
            var point=CursorPosition();bool defaults;var preferences=DeviceSettings.ReadSnapshot(out defaults);
            if(!defaults){
                preferences.LastTrayIconPosition=TrayIconPosition.Capture(point,Screen.FromPoint(point).Bounds);
                try{if(saveConfiguration==(Action<AudioBindings>)DeviceSettings.SaveConfiguration)DeviceSettings.SaveConfigurationIfLoaded(preferences);else saveConfiguration(preferences);}
                catch(Exception){SafeDiagnostic.Transition("tray_position","save_failed");}
            }
            if(details!=null&&!details.IsDisposed){details.Reveal();return;}
            details=new Details(this);details.OpenFromTray(point);
        }
        internal void ListenForShowRequest(ShowPanelSignal signal,bool updated=false) {
            signal.Listen(delegate {if(disposed)return;try {dispatch.BeginInvoke((MethodInvoker)delegate {if(disposed)return;if(updated)RequestUpdatedPanel();else ShowDetails(true);});}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("ipc_signal","show_dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("ipc_signal","show_dispatch:"+ex.GetType().Name);}});
        }
        internal void ListenForExitRequest(ShowPanelSignal signal){signal.Listen(delegate{if(disposed)return;try{dispatch.BeginInvoke((MethodInvoker)delegate{if(!disposed)ExitThread();});}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("ipc_signal","exit_dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("ipc_signal","exit_dispatch:"+ex.GetType().Name);}});}
        internal void NotifyTakeover(string previousVersion){
            if(disposed)return;
            string body=String.IsNullOrWhiteSpace(previousVersion)||String.Equals(previousVersion,AppRuntime.Version,StringComparison.OrdinalIgnoreCase)
                ?"已平滑切换到当前实例运行。"
                :"已结束旧版本 v"+previousVersion+" 并启动 v"+AppRuntime.Version+"。";
            try{
                dispatch.BeginInvoke((MethodInvoker)delegate{
                    if(!disposed)ShowBalloonIfTrayVisible(4500,"MyFinder 设备电量",body,ToolTipIcon.Info);
                });
            }catch(ObjectDisposedException ex){
                SafeDiagnostic.Transition("startup","takeover_balloon_failed:"+ex.GetType().Name);
            }catch(InvalidOperationException ex){
                SafeDiagnostic.Transition("startup","takeover_balloon_failed:"+ex.GetType().Name);
            }
        }
        public void ShowSettings() {
            if (details == null || details.IsDisposed) {
                details = new Details(this);
                details.OpenAtTrayAnchor(TrayPanelPlacement.ForSettings(tray, DeviceSettings.Current.LastTrayIconPosition));
            } else {
                details.Reveal();
            }
            details.ShowPreferences();
        }
        public void RefreshAudioDevices(){RequestAudioRead(true);}
        public void SetAudioScope(string deviceId){
            deviceId=String.IsNullOrWhiteSpace(deviceId)?null:deviceId;
            if(disposed){audioScopeDeviceId=deviceId;return;}
            if(String.Equals(audioScopeDeviceId,deviceId,StringComparison.Ordinal))return;
            if(deviceId!=null)DeviceSettings.ForAudioDevice(deviceId);
            audioScopeDeviceId=deviceId;ConfigurationChanged();
        }
        public void ConfigurationChanged(bool refreshAudio=true){
            Localization.SetLanguage(DeviceSettings.Current.Language);
            if(details!=null&&!details.IsDisposed&&!DeviceSettings.Current.PinHoverCardOnClick&&details.IsPinnedOpen){
                details.SetPinnedOpen(false);
                if(Form.ActiveForm!=details)details.CloseAnimated();
            }
            if(updates!=null)updates.ConfigurationChanged();
            if(feedbackChecks!=null)feedbackChecks.ConfigurationChanged();
            if(desktopWidget!=null)desktopWidget.ApplySettings();
            if(localApi!=null)localApi.ApplySettings();
            if(taskbarOverlay!=null)taskbarOverlay.ApplySettings();
            ApplyAudioHotkeys();
            bool dpiEnabled=DeviceSettings.Current.DpiControlEnabled;
            if(!dpiEnabled&&dpiControlWasEnabled){
                // Requests already taken by a worker thread carry the old epoch and stop before their write.
                Interlocked.Increment(ref nativeEpoch);Interlocked.Increment(ref wirelessDpiEpoch);
            }
            dpiControlWasEnabled=dpiEnabled;
            if(!dpiEnabled){
                pendingStage=-1;pendingNativeDpi=null;pendingWirelessDpi.Clear();ClearPendingControls();dpiActionFailure=null;
            }else{
                if(NativeMousePresent&&Dpi==null)RequestRead(false,true);
                if(WirelessDevices!=null&&WirelessDevices.Length>0)EvaluateLowBatteryEco(WirelessDevices);
            }
            string autoModeKey=DeviceSettings.Current==null?"off":AudioBindings.NormalizeAutoSwitchHeadsetAudio(DeviceSettings.Current.AutoSwitchHeadsetAudio);
            if(lastAutoSwitchModeKey!=null&&lastAutoSwitchModeKey!=autoModeKey)ResetHeadsetAutoSwitchBaseline();
            lastAutoSwitchModeKey=autoModeKey;
            int desiredRefreshMs=DesiredRefreshIntervalMs();
            if(refresh.Interval!=desiredRefreshMs)refresh.Interval=desiredRefreshMs;
            if(refreshAudio){
                Interlocked.Increment(ref audioGeneration);ClearPendingAudioCommands();audioNeedsReconcile=true;
                audioTargetInFlight=null;inputTargetInFlight=null;microphoneTargetInFlight=null;volumeTargetInFlight=null;audioActionFailure=null;
                if(audioEvents!=null)audioEvents.SetMicrophoneTarget(null);RequestAudioRead(true);
            }
            // Last: a scene that ends here queues its restores behind the invalidation above, not in front of it.
            ApplySceneAutomationSettings();
            UpdateIcon();
            RecordCurrentAppearanceState();
        }
        internal void ApplySceneAutomationSettings() {
            if(disposed)return;
            var cfg=DeviceSettings.Current.SceneAutomation;
            bool enabled=cfg!=null&&cfg.Enabled;
            if(!enabled){
                if(sceneWatchTimer!=null){sceneWatchTimer.Stop();sceneWatchTimer.Dispose();sceneWatchTimer=null;}
                var exitAct=sceneEngine.ForceExit(Audio==null?null:Audio.ActiveOutput,null);
                if(exitAct.Changed)ApplySceneAction(exitAct);
                return;
            }
            if(sceneWatchTimer==null){
                sceneWatchTimer=new System.Windows.Forms.Timer {Interval=2500};
                sceneWatchTimer.Tick+=delegate{if(!disposed&&!sessionLocked&&!systemShuttingDown&&!displayOff)PollSceneAutomation();};
                sceneWatchTimer.Start();
            }
            PollSceneAutomation();
        }
        void PollSceneAutomation() {
            if(disposed)return;
            var cfg=DeviceSettings.Current.SceneAutomation;
            string fgExe=null;bool isFs=false;
            if(cfg!=null&&cfg.Enabled&&String.IsNullOrEmpty(cfg.ActiveManualSceneId)){
                DesktopDisplayWatch.TryGetForegroundProcessInfo(out fgExe,out isFs);
            }
            // Restoring devices is decided by the scene records below, never by a loose DPI number.
            var action=sceneEngine.Evaluate(cfg,fgExe,isFs,Audio==null?null:Audio.ActiveOutput,null,DateTime.UtcNow);
            if(action.Changed){
                ApplySceneAction(action);
                if(controlCenter!=null)controlCenter.NotifyDataChanged();
            }else if(desktopWidget!=null)desktopWidget.SetSceneSuppressed(sceneEngine.HideDesktopOverlays);
        }
        void ApplySceneAction(SceneTransitionAction action) {
            if(action==null)return;
            try {
                if(desktopWidget!=null)desktopWidget.SetSceneSuppressed(action.HideDesktopOverlays);
                if(action.IsRestoring){
                    if(action.RestoreDevices){RestoreSceneAudio();RestoreSceneDpi();}
                    else{sceneDpi=null;sceneDpiPending=null;sceneAudio=null;sceneAudioPending=null;}
                    return;
                }
                if(!String.IsNullOrEmpty(action.TargetAudioOutput))ApplySceneAudio(action.TargetAudioOutput);
                if(action.TargetMouseDpi.HasValue)ApplySceneDpi(action.TargetMouseDpi.Value);
            } catch(Exception ex){
                SafeDiagnostic.Transition("scene_auto","apply_err:"+ex.GetType().Name);
            }
        }
        // ---- What a scene changed. Only a confirmed write creates a record, and only its record can undo it. ----
        const double SceneRestoreWindowSeconds=120;
        sealed class SceneAudioRecord {internal string Original,OriginalEndpoint,Written,WrittenEndpoint;internal AudioCommand Command;internal DateTime RestoreUntilUtc=DateTime.MinValue;}
        SceneDpiRecord sceneDpi,sceneDpiPending;
        SceneAudioRecord sceneAudio,sceneAudioPending;
        NativeDpiRequest nativeDpiInFlight;
        AudioCommand outputCommandInFlight;
        bool dpiControlWasEnabled=true;
        static bool SceneRestoreExpired(DateTime until){double left=(until-DateTime.UtcNow).TotalSeconds;return left<0||left>SceneRestoreWindowSeconds+5;}
        int? NativeDpiValue {get{return Dpi!=null&&Dpi.Stages!=null&&Dpi.ActiveStage>=0&&Dpi.ActiveStage<Dpi.Stages.Count?(int?)Dpi.Stages[Dpi.ActiveStage].XDpi:null;}}
        // Is the scene's last confirmed value still in place on the unit it was written to?
        bool SceneStillOwnsDpi(){
            if(sceneDpi==null)return false;
            if(sceneDpi.Native)return Dpi!=null&&sceneDpi.MayRestore(true,Dpi.DeviceKey,null,"native",Thread.VolatileRead(ref nativeEpoch),NativeDpiValue,Dpi.ActiveStage);
            var device=FindWirelessDpiDevice(sceneDpi.DeviceKey);
            return device!=null&&device.Dpi!=null&&sceneDpi.MayRestore(false,device.Id,device.PhysicalId,device.Provider,wirelessDpiGeneration,device.Dpi.Current,device.Dpi.ActiveStageIndex);
        }
        bool SceneDpiRunning(SceneDpiRecord record){return record.Request!=null&&(record.Native?Object.ReferenceEquals(nativeDpiInFlight,record.Request):Object.ReferenceEquals(wirelessDpiInFlight,record.Request));}
        bool SceneDpiQueued(SceneDpiRecord record){
            if(record.Request==null)return false;
            if(record.Native)return Object.ReferenceEquals(pendingNativeDpi,record.Request);
            foreach(var request in pendingWirelessDpi)if(Object.ReferenceEquals(request,record.Request))return true;
            return false;
        }
        void ApplySceneDpi(int target){
            if(!DeviceSettings.Current.DpiControlEnabled)return;
            var owned=SceneStillOwnsDpi()?sceneDpi:null;
            sceneDpi=owned;
            if(owned!=null)owned.RestoreUntilUtc=DateTime.MinValue;
            // A scene is active again: the write still under way belongs to it and is not undone on arrival.
            if(sceneDpiPending!=null)sceneDpiPending.RestoreUntilUtc=DateTime.MinValue;
            if((owned==null||owned.Native)&&CanSetNativeDpi){
                for(int i=0;i<Dpi.Stages.Count;i++)if(Dpi.Stages[i].XDpi==target){
                    if(NativeDpiValue==target)return;
                    var next=new SceneDpiRecord {Native=true,DeviceKey=Dpi.DeviceKey,Provider="native",Generation=Thread.VolatileRead(ref nativeEpoch),
                        OriginalDpi=owned!=null?owned.OriginalDpi:NativeDpiValue.Value,OriginalStage=owned!=null?owned.OriginalStage:Dpi.ActiveStage,WrittenDpi=target,WrittenStage=i};
                    var before=pendingNativeDpi??nativeDpiInFlight;
                    SelectDpiStage(i,NativeDpiToken);
                    var request=pendingNativeDpi??nativeDpiInFlight;
                    if(request!=null&&!Object.ReferenceEquals(request,before)){next.Request=request;sceneDpiPending=next;}
                    return;
                }
            }
            // One mouse at a time: a scene write that is still open must not be forgotten for another mouse.
            if(sceneDpiPending!=null&&(SceneDpiQueued(sceneDpiPending)||SceneDpiRunning(sceneDpiPending)))return;
            sceneDpiPending=null;
            foreach(var device in WirelessDevices){
                if(device==null||device.Kind!="mouse"||device.Dpi==null||owned!=null&&(owned.Native||device.Id!=owned.DeviceKey))continue;
                if(!CanSetWirelessDpi(device.Id,device.Dpi.TargetToken)||!device.Dpi.HasStage(target))continue;
                if(device.Dpi.Current==target)return;
                var next=new SceneDpiRecord {DeviceKey=device.Id,PhysicalId=device.PhysicalId,Provider=device.Provider,Generation=wirelessDpiGeneration,
                    OriginalDpi=owned!=null?owned.OriginalDpi:device.Dpi.Current.Value,OriginalStage=owned!=null?owned.OriginalStage:device.Dpi.ActiveStageIndex,WrittenDpi=target};
                next.Request=QueueWirelessDpi(device.Id,device.Dpi.TargetToken,target,null);
                if(next.Request!=null)sceneDpiPending=next;
                return;
            }
        }
        void FinishSceneDpi(object request,bool confirmed,int? value,int? stage){
            var record=sceneDpiPending;
            if(record==null||request==null||!Object.ReferenceEquals(record.Request,request))return;
            sceneDpiPending=null;record.Request=null;
            if(confirmed){
                record.Confirmed=true;if(value.HasValue)record.WrittenDpi=value.Value;record.WrittenStage=stage;
                sceneDpi=record;
            }else if(record.RestoreWanted&&sceneDpi!=null)sceneDpi.RestoreUntilUtc=record.RestoreUntilUtc;
        }
        void RestoreSceneDpi(){
            DateTime until=DateTime.UtcNow.AddSeconds(SceneRestoreWindowSeconds);
            var pending=sceneDpiPending;
            if(pending!=null){
                // Running: its confirmation decides. Still queued: it never needs to reach the mouse.
                if(SceneDpiRunning(pending)){pending.RestoreUntilUtc=until;return;}
                if(SceneDpiQueued(pending)){
                    if(pending.Native){pendingNativeDpi=null;pendingStage=-1;}
                    else{
                        var keep=pendingWirelessDpi.ToArray();pendingWirelessDpi.Clear();
                        foreach(var request in keep)if(!Object.ReferenceEquals(request,pending.Request))pendingWirelessDpi.Enqueue(request);
                    }
                }
                sceneDpiPending=null;
            }
            if(sceneDpi==null)return;
            sceneDpi.RestoreUntilUtc=until;ContinueSceneDpiRestore(true);
        }
        // Waits for a live reading (polling may have been paused by the game), then restores once or lets go.
        void ContinueSceneDpiRestore(bool requestRead=false){
            var record=sceneDpi;
            if(record==null||!record.RestoreWanted)return;
            if(SceneRestoreExpired(record.RestoreUntilUtc)||!DeviceSettings.Current.DpiControlEnabled){sceneDpi=null;return;}
            if(record.Native){
                if(record.Generation!=Thread.VolatileRead(ref nativeEpoch)||pendingStage>=0||switching){sceneDpi=null;return;}
                if(!CanSetNativeDpi){if(requestRead)RequestRead(false,true);return;}
                bool restore=SceneStillOwnsDpi();sceneDpi=null;
                int index=record.OriginalStage??-1;
                if(restore&&index>=0&&index<Dpi.Stages.Count&&Dpi.Stages[index].XDpi==record.OriginalDpi)SelectDpiStage(index,NativeDpiToken);
                return;
            }
            if(record.Generation!=wirelessDpiGeneration||HasPendingWirelessDpi(record.DeviceKey)){sceneDpi=null;return;}
            var device=FindWirelessDpiDevice(record.DeviceKey);
            if(device==null||device.Dpi==null||!CanSetWirelessDpi(device.Id,device.Dpi.TargetToken)){if(requestRead)RequestWirelessRead(true,record.DeviceKey);return;}
            bool owns=SceneStillOwnsDpi();sceneDpi=null;
            // A value outside the stored slots may only be put back when that does not rewrite a slot.
            if(owns&&(device.Dpi.HasStage(record.OriginalDpi)||device.Dpi.StageSource=="quick"))QueueWirelessDpi(device.Id,device.Dpi.TargetToken,record.OriginalDpi,record.OriginalStage);
        }
        static string EndpointFor(AudioReading audio,string output){return audio==null?null:output=="speaker"?audio.SpeakerId:output=="headset"?audio.HeadsetId:null;}
        bool SceneStillOwnsAudio(){
            return sceneAudio!=null&&Audio!=null&&Audio.ActiveOutput==sceneAudio.Written&&!String.IsNullOrEmpty(sceneAudio.WrittenEndpoint)
                &&AudioControl.SameId(EndpointFor(Audio,sceneAudio.Written),sceneAudio.WrittenEndpoint)&&AudioControl.SameId(EndpointFor(Audio,sceneAudio.Original),sceneAudio.OriginalEndpoint);
        }
        void ApplySceneAudio(string target){
            string current=Audio==null?null:Audio.ActiveOutput;
            if(!SceneStillOwnsAudio())sceneAudio=null;else sceneAudio.RestoreUntilUtc=DateTime.MinValue;
            if(sceneAudioPending!=null)sceneAudioPending.RestoreUntilUtc=DateTime.MinValue;
            string original=sceneAudio!=null?sceneAudio.Original:current,originalId=sceneAudio!=null?sceneAudio.OriginalEndpoint:EndpointFor(Audio,current);
            if(current==target&&pendingAudioOutput==null&&audioTargetInFlight==null)return;
            var before=pendingOutputCommand??outputCommandInFlight;
            SelectAudioOutput(target);
            var command=pendingOutputCommand??outputCommandInFlight;
            if(command==null||Object.ReferenceEquals(command,before)||command.Target!=target||String.IsNullOrEmpty(originalId))return;
            sceneAudioPending=new SceneAudioRecord {Original=original,OriginalEndpoint=originalId,Written=target,WrittenEndpoint=command.Endpoint,Command=command};
        }
        void FinishSceneAudio(AudioCommand command,AudioReading result){
            var record=sceneAudioPending;
            if(record==null||!Object.ReferenceEquals(record.Command,command))return;
            sceneAudioPending=null;record.Command=null;
            if(result!=null&&result.OperationSucceeded&&!result.OutcomeUnknown&&result.ActiveOutput==record.Written)sceneAudio=record.Written==record.Original?null:record;
            else if(record.RestoreUntilUtc!=DateTime.MinValue&&sceneAudio!=null)sceneAudio.RestoreUntilUtc=record.RestoreUntilUtc;
        }
        void RestoreSceneAudio(){
            DateTime until=DateTime.UtcNow.AddSeconds(SceneRestoreWindowSeconds);
            if(sceneAudioPending!=null){
                if(Object.ReferenceEquals(outputCommandInFlight,sceneAudioPending.Command)){sceneAudioPending.RestoreUntilUtc=until;return;}
                if(Object.ReferenceEquals(pendingOutputCommand,sceneAudioPending.Command)){pendingAudioOutput=null;pendingOutputCommand=null;}
                sceneAudioPending=null;
            }
            if(sceneAudio==null)return;
            sceneAudio.RestoreUntilUtc=until;ContinueSceneAudioRestore();
        }
        void ContinueSceneAudioRestore(){
            var record=sceneAudio;
            if(record==null||record.RestoreUntilUtc==DateTime.MinValue)return;
            if(SceneRestoreExpired(record.RestoreUntilUtc)||pendingAudioOutput!=null||audioTargetInFlight!=null){sceneAudio=null;return;}
            if(Audio==null||audioNeedsReconcile)return;
            bool restore=SceneStillOwnsAudio();sceneAudio=null;
            if(restore)SelectAudioOutput(record.Original);
        }
        internal void SavePreferences(AudioBindings preferences){saveConfiguration(preferences);}
        internal void SetVolumeCollapsed(bool collapsed) {
            var pref=DeviceSettings.Current;if(pref.VolumeCollapsed==collapsed)return;pref.VolumeCollapsed=collapsed;
            try{saveConfiguration(pref);ConfigurationChanged(false);}
            catch(Exception error){if(details!=null&&!details.IsDisposed)details.Notice("未保存："+error.Message);}
        }
        public PanelFeedback GetFeedback() {
            var now=DateTime.UtcNow;bool dpiEnabled=DeviceSettings.Current.DpiControlEnabled;
            return new PanelFeedback {PendingStage=dpiEnabled?(pendingStage>=0?pendingStage:stageInFlight):-1,
                PendingOutput=pendingAudioOutput??audioTargetInFlight,MicrophonePending=pendingMicrophoneMute.HasValue||microphoneTargetInFlight.HasValue,
                DpiFailure=dpiEnabled&&WithinCooldown(now,dpiFailureAt,10)?dpiActionFailure:null,
                AudioFailure=audioNeedsReconcile?"音频状态未确认，控制暂时停用":(WithinCooldown(now,audioFailureAt,10)?audioActionFailure:null),
                SessionNotice=!String.IsNullOrEmpty(sessionActionNotice)&&WithinCooldown(now,sessionNoticeAt,4)?sessionActionNotice:null,
                AudioBlocked=audioNeedsReconcile,
                ShowPendingHints=now<actionRequestedAt||(now-actionRequestedAt).TotalMilliseconds>=280,
                ManualRefreshing=manualRefresh&&(busy!=0||headsetBusy!=0||audioBusy!=0||pendingRead||genericBusy!=0)};
        }
        public void PanelOpened() {
            panelOpen=true;wasFullscreenBusy=false;liveSync.Start();RefreshBattery(false);
            if(WirelessLayout.CanShowInlineAppVolume(this))RefreshAudioSessions();
        }
        public void PanelClosed() {
            if(disposed)return;panelOpen=false;liveSync.Stop();FullscreenPaused();SaveStatus();
            if(taskbarOverlay!=null)taskbarOverlay.NotifyPopupStateChanged();
        }
        void ShowBalloonIfTrayVisible(int timeout,string title,string text,ToolTipIcon icon) {
            if(disposed||!tray.Visible)return;
            try{tray.ShowBalloonTip(timeout,title,text,icon);}catch(Exception ex){SafeDiagnostic.Transition("tray_balloon","show:"+ex.GetType().Name);}
        }
        internal bool EffectiveTrayIconVisible {
            get {
                var native=trayIcons!=null?trayIcons.First as NativeTrayIcon:null;
                return native==null||native.UserVisible;
            }
        }
        internal void NotifyTaskbarOverlayStatusChanged() {
            if(disposed)return;
            SyncTrayVisibility();
            if(controlCenter!=null)controlCenter.NotifyDataChanged();
        }
        void SyncTrayVisibility(AudioBindings preferences=null) {
            if(disposed||trayIcons==null)return;
            AudioBindings pref=preferences;
            if(pref==null){try{pref=DeviceSettings.Current;}catch{pref=new AudioBindings();}}
            bool showTray=TrayVisibilityPolicy.ShouldShowTrayIcon(pref,TaskbarOverlayStatusCode);
            trayIcons.SetAllUserVisible(showTray);
        }
        int startupHealthConfirmed;
        bool portableFirstReadingChecked;
        void BeginStartupHealthHandshake(){
            string bootToken=Environment.GetEnvironmentVariable("MYFINDER_UPDATE_HEALTH_TOKEN");
            #if MYFINDER_TESTS
            if(String.IsNullOrWhiteSpace(bootToken))return;
            #endif
            if(disposed||Interlocked.CompareExchange(ref startupHealthConfirmed,0,0)!=0)return;
            try{
                dispatch.BeginInvoke((MethodInvoker)delegate{
                    if(disposed)return;
                    ThreadPool.QueueUserWorkItem(delegate{
                        if(disposed||Interlocked.CompareExchange(ref startupHealthConfirmed,0,0)!=0)return;
                        string exe=Application.ExecutablePath;
                        string exeDir=Path.GetDirectoryName(exe);
                        string installRoot=String.IsNullOrEmpty(exeDir)?null:Path.GetDirectoryName(exeDir);
                        bool engineOk=GenericReady&&String.IsNullOrEmpty(GenericError);
                        if(!engineOk){
                            engineOk=UpdateHealthHandshake.ProbePythonEngineReady(installRoot,20000);
                        }
                        if(!engineOk||disposed)return;
                        int liveCount=CountLiveDevices();
                        bool legacyUpdater=!String.IsNullOrWhiteSpace(bootToken)&&!String.Equals(Environment.GetEnvironmentVariable("MYFINDER_UPDATE_HEALTH_V2"),"1",StringComparison.Ordinal);
                        if(UpdateHealthHandshake.WriteConfirmed(DeviceSettings.DataDirectory,processId,exe,AppRuntime.Version,true,true,liveCount,bootToken,!legacyUpdater)){
                            Interlocked.Exchange(ref startupHealthConfirmed,1);
                            SafeDiagnostic.Transition("update_health","confirmed:devices="+liveCount);
                        }else{
                            SafeDiagnostic.Transition("update_health","write_retry_pending");
                        }
                    });
                });
            }catch(Exception ex){
                SafeDiagnostic.Transition("update_health","schedule_failed:"+ex.GetType().Name);
            }
        }
        int CountLiveDevices(){
            int count=0;
            if(Current!=null&&Current.Percent>=0&&Current.Percent<=100)count++;
            if(Headset!=null&&Headset.Percent.HasValue)count++;
            if(WirelessDevices!=null){
                for(int i=0;i<WirelessDevices.Length;i++){
                    var d=WirelessDevices[i];
                    if(d!=null&&d.Online&&d.Percent.HasValue&&d.SourceQuality!="cached")count++;
                }
            }
            return count;
        }
        void NoteLiveBatteryForPortableGuide(){
            if(!persistStatus||portableFirstReadingChecked||disposed)return;
            if(CountLiveDevices()<=0)return;
            portableFirstReadingChecked=true;
            PortableInstallGuide.RecordFirstLiveReadingIfEligible(Application.ExecutablePath,DeviceSettings.DataDirectory,DateTime.UtcNow);
        }
        void PromptOneClickFixedInstall(){
            if(disposed)return;
            string exe=Application.ExecutablePath;
            string dataDir=DeviceSettings.DataDirectory;
            var helper=new UpdateProcess(exe,dataDir);
            if(!helper.CanInstallPortable){
                ThemedMessage.Show(null,Localization.T("tray.pin_install.title","一键固定安装到系统程序目录"),Localization.T("tray.pin_install.unavailable","当前便携目录缺少安装脚本或程序文件不完整，无法执行固定安装。"),MessageBoxButtons.OK);
                return;
            }
            string targetDir=helper.DefaultPortableInstallTarget();
            string prompt=Localization.Format("tray.pin_install.confirm","检测到当前正从便携解压目录运行，且已成功显示设备电量。\n将本程序固定安装到：\n{0}\n\n✓ 自动保留全部自定义设备真机图、电量历史、个人设置与支持者勋章\n（保留您当前的开机自启偏好，不强制开启自启，原解压目录不受影响。）",targetDir);
            var choice=ThemedMessage.Show(null,Localization.T("tray.pin_install.title","一键固定安装到系统程序目录"),prompt,MessageBoxButtons.YesNo,MessageBoxDefaultButton.Button1);
            if(choice!=DialogResult.Yes)return;
            try{
                string installRoot=helper.InstallDirectory;
                string installScript=Path.Combine(installRoot,@"scripts\Install-Startup.ps1");
                if(!File.Exists(installScript))throw new FileNotFoundException("Install-Startup.ps1 missing.",installScript);
                UpdatePaths.NoLinks(installScript);
                ShowBalloonIfTrayVisible(4000,Localization.T("tray.pin_install.title","一键固定安装到系统程序目录"),Localization.T("tray.pin_install.starting","正在固定安装到本机程序目录，完成后将自动重启…"),ToolTipIcon.Info);
                // 使用 -PreserveStartup 严格保留用户当前的自启偏好，绝不强制开启或覆盖已禁用自启。
                var startInfo=UpdateProcess.HelperStartInfo(installScript,new[]{"-InstallDirectory",targetDir,"-DataDirectory",dataDir,"-PreserveStartup"});
                ThreadPool.QueueUserWorkItem(delegate{
                    try{
                        using(var proc=Process.Start(startInfo)){
                            if(proc==null||!proc.WaitForExit(120000)||proc.ExitCode!=0){
                                throw new IOException("Fixed installation script returned non-zero exit code.");
                            }
                        }
                        PortableInstallGuide.MarkInstalled(dataDir,targetDir);
                        string installedExe=Path.Combine(targetDir,@"outputs\AtkMouseBattery.exe");
                        if(File.Exists(installedExe)){
                            using(Process.Start(new ProcessStartInfo(installedExe,"--show --takeover") {WorkingDirectory=Path.GetDirectoryName(installedExe),UseShellExecute=false})){}
                        }
                    }catch(Exception ex){
                        SafeDiagnostic.Transition("portable_pin_install","failed:"+ex.GetType().Name);
                        try{
                            dispatch.BeginInvoke((MethodInvoker)delegate{
                                if(!disposed)ThemedMessage.Show(null,Localization.T("tray.pin_install.title","一键固定安装到系统程序目录"),Localization.Format("tray.pin_install.failed","固定安装未能启动：{0}",SafeDiagnostic.Clean(ex.Message)),MessageBoxButtons.OK);
                            });
                        }catch(Exception uiEx){SafeDiagnostic.Transition("portable_pin_install","notify_err:"+uiEx.GetType().Name);}
                    }
                });
            }catch(Exception ex){
                SafeDiagnostic.Transition("portable_pin_install","launch_err:"+ex.GetType().Name);
                ThemedMessage.Show(null,Localization.T("tray.pin_install.title","一键固定安装到系统程序目录"),Localization.Format("tray.pin_install.failed","固定安装未能启动：{0}",SafeDiagnostic.Clean(ex.Message)),MessageBoxButtons.OK);
            }
        }
        void QueueNativeEvent(NativeDeviceEventKind kind){
            if(disposed||systemShuttingDown)return;
            eventBusCoalescer.ObserveEvent(kind,NativeDeviceEventBus.MonotonicMs());
            try{
                if(dispatch.IsHandleCreated){
                    dispatch.BeginInvoke((MethodInvoker)delegate{
                        if(!disposed&&!eventBusTimer.Enabled)eventBusTimer.Start();
                    });
                }
            }catch(ObjectDisposedException ex){SafeDiagnostic.Transition("native_event_bus","dispatch:"+ex.GetType().Name);}
            catch(InvalidOperationException ex){SafeDiagnostic.Transition("native_event_bus","dispatch:"+ex.GetType().Name);}
        }
        void UpdateIcon() {
            if(disposed)return;
            long obsMs=Interlocked.Exchange(ref pendingEventObservedMs,long.MinValue);
            if(obsMs!=long.MinValue)eventBusCoalescer.RecordUiApplied(obsMs,NativeDeviceEventBus.MonotonicMs());
            NoteLiveBatteryForPortableGuide();
            if(busy==0&&headsetBusy==0&&audioBusy==0&&genericBusy==0&&!pendingRead)manualRefresh=false;
            AudioBindings preferences;try{preferences=DeviceSettings.Current;}catch{preferences=new AudioBindings();}
            DateTime now=activityClock();var mouse=UiState.Mouse(Current,LastGood,now,nativeMouseInputUtc);var headset=UiState.Headset(Headset,now);
            RecordBatteryHistory(mouse,headset,now,preferences);
            var presentation=UiState.Tray(preferences.TraySource,mouse,headset);var shown=presentation.Battery;
            if(UseWirelessLayout||preferences.TrayGroups.Count>0||preferences.TraySource=="active"||!String.IsNullOrEmpty(preferences.TrayDeviceId)){presentation=WirelessTray(preferences.TraySource);shown=presentation.Battery;}
            bool dark=Style.Dark;int size=SystemInformation.SmallIconSize.Width;
            Color background=TrayGlyph.UpdateBadgeBackground(preferences.TrayIconStyle,shown.Percent,dark,shown.Percent.HasValue&&!shown.Fresh,Style.TaskbarDark);
            UpdateDotColor=UpdateBadge.ColorFor(ThemePalette.Current(dark).Accent,background,Style.TaskbarDark);
            presentation.UpdateColor=UpdateDotColor;presentation.UpdateBadge=updates!=null&&updates.BadgeVisible;
            string trayEtaKey=!String.IsNullOrEmpty(preferences.TrayDeviceId)?preferences.TrayDeviceId:(!String.IsNullOrEmpty(trayDeviceKey)?trayDeviceKey:(preferences.TraySource=="headset"?"native:headset":"native:mouse"));
            string trayEta=EstimatedRemainingText(trayEtaKey,shown,true);
            if(!String.IsNullOrEmpty(trayEta))presentation.Tooltip=BatteryEstimate.AppendTooltipEta(presentation.Tooltip,trayEta);
            presentation.Tooltip=UpdateBadge.Tooltip(presentation.Tooltip,updates==null?null:updates.Version);
            bool showTray=TrayVisibilityPolicy.ShouldShowTrayIcon(preferences,TaskbarOverlayStatusCode);
            trayIcons.SetAllUserVisible(showTray);
            if(trayIcons.First.Update(presentation,preferences.TrayIconStyle,dark,size))iconUpdates++;
            trayIcons.Sync(preferences.TrayGroups);
            trayIcons.SetAllUserVisible(showTray);
            foreach(string id in new List<string>(groupDeviceKeys.Keys))if(TrayConfiguration.Find(preferences,id)==null)groupDeviceKeys.Remove(id);
            if(preferences.TrayGroups.Count>0){
                var candidates=TrayCandidates(true);
                foreach(var group in preferences.TrayGroups){
                    var members=candidates.FindAll(delegate(WirelessCard card){return group.Members.Contains(card.Id)&&(card.Device==null||(card.Device.Online||card.Battery.Fresh)&&card.Device.ConnectionState!="disconnected");});
                    string previous;groupDeviceKeys.TryGetValue(group.Id,out previous);
                    var selected=TraySelection.Select(members,group.Source,group.DeviceId,activePhysicalId,activeNative,previous,true);
                    groupDeviceKeys[group.Id]=selected==null?null:selected.Id;
                    trayIcons.For(group.Id).Update(TraySelection.Present(members,selected,group.Name),TrayConfiguration.EffectiveGroupTrayIconStyle(preferences,group),dark,size);
                }
            }
            if(details!=null&&!details.Disposing&&!details.IsDisposed)details.SyncDevices();
            if(controlCenter!=null)controlCenter.NotifyDataChanged();
            if(desktopWidget!=null)desktopWidget.NotifyDataChanged();
            if(localApi!=null)localApi.NotifyDataChanged();
            if(taskbarOverlay!=null)taskbarOverlay.NotifyDataChanged();
            if(persistStatus)EvaluateBatteryNotifications(mouse,headset,now,preferences);
            ScheduleExpiry();
            SaveStatus();
        }
        void ScheduleExpiry(){
            expiryTimer.Stop();var now=activityClock();DateTime earliest=DateTime.MaxValue;
            double batteryWindow=UiState.FreshWindowSeconds()+0.1;
            double holdCap=UiState.ActiveInputHoldCapSeconds+0.1;
            Action<DateTime,double> add=delegate(DateTime time,double seconds){if(time==DateTime.MinValue||time>now.AddSeconds(5))return;var expiry=time.AddSeconds(seconds);if(expiry>now&&expiry<earliest)earliest=expiry;};
            if(Current!=null){add(Current.TimestampUtc,batteryWindow);add(Current.TimestampUtc,holdCap);add(nativeMouseInputUtc,batteryWindow);}
            if(Headset!=null){add(Headset.BatteryTimestampUtc,batteryWindow);add(Headset.ChargingTimestampUtc,batteryWindow);}
            foreach(var device in WirelessDevices){
                if(device==null)continue;
                if(device.Fresh||sessionConfirmedDevices.Contains(device.Id)){add(device.ConfirmedTime,batteryWindow);add(device.ConfirmedTime,holdCap);}
                if(device.SourceQuality=="system_property"&&device.Online)add(device.QueryTime,batteryWindow);
                if(sessionConfirmedDevices.Contains(device.Id))add(EffectiveActiveInputUtc(device),batteryWindow);
                if(device.Dpi!=null&&device.Dpi.Supported)add(device.Dpi.CheckedTime,90.1);
                if(device.Controls!=null&&device.Controls.Supported)add(device.Controls.CheckedTime,WirelessControls.LeaseSeconds+0.1);
            }
            if(earliest!=DateTime.MaxValue){expiryTimer.Interval=Math.Max(250,Math.Min(720000,(int)Math.Min(720000,(earliest-now).TotalMilliseconds)));expiryTimer.Start();}
        }
        TrayView WirelessTray(string source) {
            var pref=DeviceSettings.Current;var available=TrayCandidates(true);
            available.RemoveAll(delegate(WirelessCard card){return TrayConfiguration.Owner(pref,card.Id)!=TrayConfiguration.FirstId||card.Hidden&&card.Id!=pref.TrayDeviceId;});
            var selected=TraySelection.Select(available,source,pref.TrayDeviceId,activePhysicalId,activeNative,trayDeviceKey);
            trayDeviceKey=selected==null?null:selected.Id;
            return TraySelection.Present(available,selected,pref.TrayGroups.Count>0?TrayConfiguration.PrimaryName(pref):null);
        }
        List<WirelessCard> TrayCandidates(bool includeHidden){return WirelessLayout.Build(this,0,100000,includeHidden).All.FindAll(delegate(WirelessCard card){return card.Id!="empty"&&!card.AudioOnly&&!card.ShowcaseAudio&&!AudioBindings.IsShowcaseDeviceKey(card.Id)&&card.Battery!=null&&(card.Device!=null||card.NativeMouse||card.NativeHeadset);});}
        internal WirelessDevice PrimaryWirelessMouse(){
            var list=WirelessDevices;
            WirelessDevice fallback=null;
            foreach(var d in list){
                if(d==null||d.Kind!="mouse")continue;
                if(d.Percent.HasValue&&ViewWirelessDevice(d).Fresh)return d;
                if(fallback==null&&(d.Online||d.ConnectionState=="connected"||d.ConnectionState=="disconnected"))fallback=d;
            }
            return fallback;
        }
        internal WirelessDevice PrimaryWirelessBrowserDevice(){
            AudioBindings pref;try{pref=DeviceSettings.Current;}catch{pref=new AudioBindings();}
            var available=TrayCandidates(true);
            available.RemoveAll(delegate(WirelessCard card){return TrayConfiguration.Owner(pref,card.Id)!=TrayConfiguration.FirstId||card.Hidden&&card.Id!=pref.TrayDeviceId;});
            var selected=TraySelection.Select(available,pref.TraySource,pref.TrayDeviceId,activePhysicalId,activeNative,trayDeviceKey);
            if(selected!=null&&selected.Device!=null)return selected.Device;
            var list=WirelessDevices;
            foreach(var d in list){
                if(d==null||d.Kind!="mouse")continue;
                if(pref.HiddenDeviceIds.Contains(d.Id)&&d.Id!=pref.TrayDeviceId)continue;
                if(d.Percent.HasValue&&d.Fresh&&d.Online)return d;
            }
            return null;
        }
        internal WirelessDevice PrimaryWirelessHeadset(){
            var list=WirelessDevices;
            WirelessDevice fallback=null;
            foreach(var d in list){
                if(d==null||d.Kind!="headset")continue;
                if(d.Online&&d.ConnectionState=="connected")return d;
                if(fallback==null&&(d.Online||d.ConnectionState=="connected"||d.ConnectionState=="disconnected"))fallback=d;
            }
            return fallback;
        }
        void RecordBatteryHistory(BatteryView mouse,BatteryView headset,DateTime now,AudioBindings preferences) {
            if(clearingHistory||preferences==null||!preferences.RememberReadings)return;
            if(mouse!=null&&mouse.Fresh&&!mouse.Unconfirmed&&!mouse.ExternalChargeSpike&&mouse.Percent.HasValue){batteryHistory.Record("native:mouse",mouse.Percent.Value,mouse.Charging,now);dailySummary.RecordSample("native:mouse",mouse.Percent.Value,mouse.Charging,now);}
            if(headset!=null&&headset.Fresh&&!headset.Unconfirmed&&!headset.ExternalChargeSpike&&headset.Percent.HasValue){batteryHistory.Record("native:headset",headset.Percent.Value,headset.Charging,now);dailySummary.RecordSample("native:headset",headset.Percent.Value,headset.Charging,now);}
            foreach(var device in WirelessDevices) {
                if(device==null||String.IsNullOrEmpty(device.Id))continue;
                var view=ViewWirelessDevice(device,now);
                if(view.Fresh&&!view.Unconfirmed&&!view.ExternalChargeSpike&&view.Percent.HasValue){batteryHistory.Record(device.Id,view.Percent.Value,view.Charging,now);dailySummary.RecordSample(device.Id,view.Percent.Value,view.Charging,now);}
            }
        }
        internal bool DisplayOffForTest {get{return displayOff;}}
        internal void HandleDisplayOffChanged(bool isOff){
            if(disposed||displayOff==isOff)return;
            displayOff=isOff;
            if(isOff){
                activityTimer.Stop();
                deviceDebounce.Stop();
                hotplugDebounce.Stop();
                settleRepoll.Stop();
            }else if(!systemShuttingDown&&!sessionLocked){
                deviceDebounce.Stop();
                deviceDebounce.Start();
            }
        }
        internal void HandlePowerResume(){
            if(disposed)return;
            DateTime now=activityClock();
            notifier.NotifyResume(now);
            // Re-evaluate once the hold elapses so a deferred alert is delivered without waiting for the next poll.
            alertResumeTimer.Stop();
            alertResumeTimer.Interval=(int)BatteryNotifier.ResumeHold.TotalMilliseconds+250;
            alertResumeTimer.Start();
        }
        void EvaluateBatteryNotifications(BatteryView mouse,BatteryView headset,DateTime now,AudioBindings pref) {
            bool allowed=NativeDisplay.MayNotify()&&!(IsFullscreenBusy!=null&&IsFullscreenBusy())&&!sceneEngine.MuteBatteryPopups;
            notifier.UrgentMayBypassQuiet=!sceneEngine.MuteBatteryPopups;
            var batch=new BatteryAlertBatch();
            string resolvedMouse=EffectiveNativeMouseName(pref);
            string mouseName=String.IsNullOrWhiteSpace(resolvedMouse)?"鼠标":resolvedMouse;
            string headsetName=String.IsNullOrWhiteSpace(pref.HeadsetAlias)?"耳机":pref.HeadsetAlias;
            var wirelessById=new Dictionary<string,WirelessDevice>(StringComparer.Ordinal);
            foreach(var d in WirelessDevices)if(d!=null&&!String.IsNullOrEmpty(d.Id))wirelessById[d.Id]=d;
            Func<string,BatteryView> viewByKey=delegate(string key){
                if(key=="native:mouse")return mouse;
                if(key=="native:headset")return headset;
                WirelessDevice wd;
                return wirelessById.TryGetValue(key,out wd)?ViewWirelessDevice(wd,now):null;
            };
            var mergedSecondaryKeys=new HashSet<string>(StringComparer.Ordinal);
            if(pref.ManualMergedPairs!=null){
                foreach(var mp in pref.ManualMergedPairs){
                    if(mp!=null&&!String.IsNullOrEmpty(mp.SecondaryId))mergedSecondaryKeys.Add(mp.SecondaryId);
                }
            }
            Func<string,string,BatteryView,BatteryView> effectiveMergedView=delegate(string key,string label,BatteryView baseView){
                string partner=DeviceMergeHelper.PartnerId(pref,key);
                if(String.IsNullOrEmpty(partner))return baseView;
                return DeviceMergeHelper.SelectBestView(baseView,viewByKey(partner),label);
            };
            if((NativeMousePresent||Current!=null||LastGood!=null)&&!mergedSecondaryKeys.Contains("native:mouse"))
                notifier.ObserveDevice("mouse","native:mouse",mouseName,effectiveMergedView("native:mouse",mouseName,mouse),allowed,pref,muteTracker,now,batch,"mouse","native");
            if((ShowHeadset(Headset,Audio)||(Headset!=null&&Headset.ReceiverPresent))&&!mergedSecondaryKeys.Contains("native:headset"))
                notifier.ObserveDevice("headset","native:headset",headsetName,effectiveMergedView("native:headset",headsetName,headset),allowed,pref,muteTracker,now,batch,"headset","native");
            var observedMergedPrimaries=new HashSet<string>(StringComparer.Ordinal);
            foreach(var device in WirelessDevices) {
                if(device==null||String.IsNullOrEmpty(device.Id))continue;
                string canonical=DeviceMergeHelper.CanonicalId(pref,device.Id);
                if(canonical=="native:mouse"||canonical=="native:headset"){
                    // Native primary already observed above with merged view.
                    continue;
                }
                if(mergedSecondaryKeys.Contains(device.Id)){
                    // If primary is absent right now, observe once under canonical primary key so alerts still fire seamlessly.
                    if(!wirelessById.ContainsKey(canonical)&&observedMergedPrimaries.Add(canonical)){
                        string priName=pref.DeviceAliases!=null&&pref.DeviceAliases.ContainsKey(canonical)&&!String.IsNullOrWhiteSpace(pref.DeviceAliases[canonical])?pref.DeviceAliases[canonical]:device.Name;
                        var view=ViewWirelessDevice(device,now);
                        notifier.ObserveDevice(canonical,canonical,priName,view,allowed,pref,muteTracker,now,batch,device.Kind,device.Provider);
                    }
                    continue;
                }
                var devView=ViewWirelessDevice(device,now);
                string name;
                if(pref.DeviceAliases==null||!pref.DeviceAliases.TryGetValue(device.Id,out name)||String.IsNullOrWhiteSpace(name))name=device.Name;
                devView=effectiveMergedView(device.Id,name,devView);
                notifier.ObserveDevice(device.Id,device.Id,name,devView,allowed,pref,muteTracker,now,batch,device.Kind,device.Provider);
            }
            if(batch.LowBatteryLatchChanged)try {
                Directory.CreateDirectory(DeviceSettings.DataDirectory);
                var saved=new StringBuilder("mouse="+(lowBattery.IsLatched("mouse")?1:0)+"\nheadset="+(lowBattery.IsLatched("headset")?1:0));
                foreach(var device in WirelessDevices)if(device!=null&&!String.IsNullOrEmpty(device.Id)&&lowBattery.IsLatched(device.Id))saved.Append('\n').Append(device.Id).Append("=1");
                fileWriter.Enqueue(Path.Combine(DeviceSettings.DataDirectory,"low-battery-state.txt"),saved.ToString());
            }catch(IOException ex){SafeDiagnostic.Transition("low_battery_state","save_io:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("low_battery_state","save_auth:"+ex.GetType().Name);}

            // The native receiver only reports charging through its cable; other devices say which kind it is.
            Func<string,bool> isWired=delegate(string key){
                var view=effectiveMergedView(key,key,viewByKey(key));
                return view!=null&&view.Charging&&(view.WiredCharging||key=="native:mouse");
            };
            if(batch.Items.Count>0){
                lowBatterySound.TriggerForBatch(batch,pref.LowBatterySoundAlert);
                gamepadVibration.TriggerForBatch(batch,pref.GamepadVibrationAlert);
                if(pref.WebhookAlert!=null&&pref.WebhookAlert.Enabled)WebhookNotifier.SendForBatch(batch,pref.WebhookAlert,isWired);
            }

            if(batch.CriticalMessages.Count>0) {
                string text=String.Join(" · ",batch.CriticalMessages.ToArray());
                if(text.Length>240)text=SafeTruncate(text,237)+"…";
                balloonRoute.Set(TrayBalloonKind.LowBattery);
                ShowThemedBatteryToast(BatteryAlertSeverity.Critical,"外设电量严重不足",text,batch,ToolTipIcon.Error);
            } else if(batch.WarningMessages.Count>0) {
                string text=String.Join(" · ",batch.WarningMessages.ToArray());
                if(text.Length>240)text=text.Substring(0,237)+"…";
                balloonRoute.Set(TrayBalloonKind.LowBattery);
                ShowThemedBatteryToast(BatteryAlertSeverity.Warning,"外设电量较低",text,batch,ToolTipIcon.Warning);
            } else if(batch.ChargeGuardMessages.Count>0) {
                bool allWired=batch.Items.TrueForAll(delegate(BatteryAlertItem item){return item==null||item.Severity!=BatteryAlertSeverity.ChargeGuardTarget||isWired(item.DeviceKey);});
                string guarded=String.Join(" · ",batch.ChargeGuardMessages.ToArray());
                string text=allWired?Localization.Format("alert.charge_guard.toast.wired","{0} 已达护电池目标电量，建议拔线",guarded)
                    :Localization.Format("alert.charge_guard.toast.dock","{0} 已达护电池目标电量，建议停止充电或从充电底座取下",guarded);
                if(text.Length>240)text=SafeTruncate(text,237)+"…";
                balloonRoute.Set(TrayBalloonKind.LowBattery);
                ShowThemedBatteryToast(BatteryAlertSeverity.ChargeGuardTarget,"已达护电池目标电量",text,batch,ToolTipIcon.Info);
            } else if(batch.FullChargeMessages.Count>0) {
                string text=String.Join(" · ",batch.FullChargeMessages.ToArray())+" 已充满至 100%";
                if(text.Length>240)text=text.Substring(0,237)+"…";
                balloonRoute.Set(TrayBalloonKind.LowBattery);
                ShowThemedBatteryToast(BatteryAlertSeverity.FullCharge,"外设已充满电",text,batch,ToolTipIcon.Info);
            } else if(batch.ChargingStartedMessages.Count>0) {
                string text=String.Join(" · ",batch.ChargingStartedMessages.ToArray())+" 正在充电";
                if(text.Length>240)text=text.Substring(0,237)+"…";
                balloonRoute.Set(TrayBalloonKind.LowBattery);
                ShowThemedBatteryToast(BatteryAlertSeverity.StartedCharging,"外设开始充电",text,batch,ToolTipIcon.Info);
            }
        }
        internal void HandleToastAction(ToastActionKind action, ThemedToastRequest req) {
            if(disposed||req==null)return;
            DateTime nowUtc=ClockNow;
            if(action==ToastActionKind.SnoozeOneHour&&req.DeviceKeys!=null) {
                for(int i=0;i<req.DeviceKeys.Length;i++)muteTracker.Mute(req.DeviceKeys[i],TimeSpan.FromHours(1),nowUtc);
            } else if(action==ToastActionKind.MuteToday&&req.DeviceKeys!=null) {
                DateTime localNow=DateTime.Now;
                TimeSpan rest=localNow.Date.AddDays(1)-localNow;
                if(rest<TimeSpan.FromHours(1))rest=TimeSpan.FromHours(1);
                for(int i=0;i<req.DeviceKeys.Length;i++)muteTracker.Mute(req.DeviceKeys[i],rest,nowUtc);
            } else if(action==ToastActionKind.ViewDetails) {
                ShowControlCenter(ControlCenterPage.Devices);
            }
        }
        void ShowThemedBatteryToast(BatteryAlertSeverity severity,string title,string text,BatteryAlertBatch batch,ToolTipIcon fallbackIcon) {
            if(disposed)return;
            var keys=new List<string>();
            BatteryAlertItem primaryItem=null;
            int matchCount=0;
            if(batch!=null&&batch.Items!=null){
                for(int i=0;i<batch.Items.Count;i++){
                    var it=batch.Items[i];
                    if(it!=null&&it.Severity==severity){
                        matchCount++;
                        if(primaryItem==null)primaryItem=it;
                        if(!String.IsNullOrEmpty(it.DeviceKey)&&!keys.Contains(it.DeviceKey))keys.Add(it.DeviceKey);
                    }
                }
            }
            bool singleDevice=primaryItem!=null&&matchCount==1;
            var req=new ThemedToastRequest {
                Severity=severity,
                Title=title,
                Body=text,
                DeviceKeys=keys.ToArray(),
                PrimaryDeviceKey=keys.Count>0?keys[0]:null,
                DeviceName=singleDevice?primaryItem.DisplayName:null,
                DeviceKind=singleDevice?DeviceSettings.Current.ResolveDisplayKind(primaryItem.DeviceKey,primaryItem.Kind):null,
                Percent=singleDevice?primaryItem.Percent:null,
                Approximate=singleDevice&&primaryItem.Approximate,
                Charging=singleDevice&&primaryItem.Charging
            };
            LastToastRequest=req;
            try {
                if(activeToast!=null&&!activeToast.IsDisposed){activeToast.Close();activeToast.Dispose();}
                bool dark=Style.Dark;
                float scale=NativeDisplay.ScaleAt(CursorPosition());
                activeToast=new ThemedToastPopup(req,dark,scale,HandleToastAction);
                activeToast.ShowNonActivating();
            } catch(Exception ex) {
                SafeDiagnostic.Transition("themed_toast",ex.GetType().Name);
                ShowBalloonIfTrayVisible(5000,title,text,fallbackIcon);
            }
        }
        void SaveStatus() {
            if(!persistStatus)return;
            try {
                DateTime now=DateTime.UtcNow;
                if(!clearingHistory&&DeviceSettings.Current.RememberReadings) {
                    var nativeMouse=Current??LastGood;var nativeHeadset=Headset??lastKnownHeadset;
                    string nativePath=Path.Combine(DeviceSettings.DataDirectory,"readings-cache.json");
                    string nativeSig=ReadingCache.NativeCacheSignature(nativeMouse,nativeHeadset);
                    var nativeHealth=fileWriter.GetHealth(nativePath);
                    bool hasNative=nativeSig!="|";
                    if(lastNativeCacheWriteUtc==DateTime.MinValue||lastNativeCacheSignature!=nativeSig||!String.IsNullOrEmpty(nativeHealth.ErrorCode)||(hasNative&&(now-lastNativeCacheWriteUtc).TotalSeconds>=CacheHeartbeatSeconds)) {
                        lastNativeCacheSignature=nativeSig;
                        lastNativeCacheWriteUtc=now;
                        fileWriter.Enqueue(nativePath,ReadingCache.EncodeNative(nativeMouse,nativeHeadset));
                    }
                    QueueHistorySaves();
                }
                string statusPath=Path.Combine(DeviceSettings.DataDirectory,"status.json");
                string semanticKey;
                string statusJson=BuildStatusJsonWithKey(out semanticKey);
                var statusHealth=fileWriter.GetHealth(statusPath);
                if(lastStatusEnqueueUtc==DateTime.MinValue||lastStatusSemanticKey!=semanticKey||!String.IsNullOrEmpty(statusHealth.ErrorCode)||(now-lastStatusEnqueueUtc).TotalSeconds>=StatusHeartbeatSeconds) {
                    lastStatusSemanticKey=semanticKey;
                    lastStatusEnqueueUtc=now;
                    fileWriter.Enqueue(statusPath,statusJson);
                }
            } catch(IOException ex) {SafeDiagnostic.Transition("status_snapshot","save:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("status_snapshot","save:"+ex.GetType().Name);}
        }
        int historyQueuedVersion=-1,summaryQueuedVersion=-1;
        // The same version is queued once; it is queued again only after the writer gave up on it.
        bool SaveAlreadyQueued(string path,int version,int queuedVersion){
            if(version!=queuedVersion)return false;
            var health=fileWriter.GetHealth(path);
            return health.Pending||health.InFlight||String.IsNullOrEmpty(health.ErrorCode);
        }
        // The dirty flag falls only when that version really reached the disk.
        void QueueHistorySaves() {
            if(batteryHistory.IsDirty) {
                int version=batteryHistory.Version;
                if(!SaveAlreadyQueued(batteryHistoryPath,version,historyQueuedVersion)) {
                    historyQueuedVersion=version;
                    fileWriter.Enqueue(batteryHistoryPath,batteryHistory.EncodeJson(activityClock()),delegate{batteryHistory.MarkSaved(version);});
                }
            }
            if(dailySummary.IsDirty) {
                int version=dailySummary.Version;
                if(!SaveAlreadyQueued(dailySummaryPath,version,summaryQueuedVersion)) {
                    summaryQueuedVersion=version;
                    fileWriter.Enqueue(dailySummaryPath,dailySummary.EncodeJson(),delegate{dailySummary.MarkSaved(version);});
                }
            }
        }
        void EnqueueWirelessCache(bool force=false) {
            if(clearingHistory||!persistWirelessCache||!DeviceSettings.Current.RememberReadings)return;
            string signature=ReadingCache.WirelessCacheSignature(wirelessCache.Values);
            DateTime now=DateTime.UtcNow;
            var health=fileWriter.GetHealth(wirelessCachePath);
            if(!force&&lastWirelessCacheWriteUtc!=DateTime.MinValue&&lastWirelessCacheSignature==signature&&String.IsNullOrEmpty(health.ErrorCode)&&(wirelessCache.Count==0||(now-lastWirelessCacheWriteUtc).TotalSeconds<CacheHeartbeatSeconds))return;
            lastWirelessCacheSignature=signature;
            lastWirelessCacheWriteUtc=now;
            fileWriter.Enqueue(wirelessCachePath,ReadingCache.EncodeWireless(wirelessCache.Values));
        }
        internal string BuildStatusJson() {
            string ignored;
            return BuildStatusJsonWithKey(out ignored);
        }
        internal string BuildStatusJsonWithKey(out string semanticKey) {
                string path=Path.Combine(DeviceSettings.DataDirectory,"status.json");
                var persistence=fileWriter.GetHealth(path);
                DateTime now=DateTime.UtcNow;
                var current=Current;var dpi=Dpi;var headset=Headset;var audio=Audio;var wireless=WirelessDevices;var lastWirelessDpi=lastWirelessDpiResult;
                bool nativePresent=NativeMousePresent;
                var fallbackDevice=!nativePresent&&current==null?PrimaryWirelessBrowserDevice():null;
                var fallbackView=fallbackDevice!=null?ViewWirelessDevice(fallbackDevice,now):null;
                bool liveVerified=current!=null?UiState.Mouse(current,LastGood,now,nativeMouseInputUtc).Fresh:(fallbackView!=null&&fallbackView.Fresh&&fallbackDevice.ConnectionState!="disconnected");
                string percentJson=current!=null?current.Percent.ToString():(liveVerified&&fallbackView!=null&&fallbackView.Percent.HasValue?fallbackView.Percent.Value.ToString():"null");
                string chargingJson=current!=null?current.Charging.ToString().ToLowerInvariant():(liveVerified&&fallbackDevice!=null&&fallbackDevice.Charging.HasValue?fallbackDevice.Charging.Value.ToString().ToLowerInvariant():"null");
                string batteryCheckedJson=current!=null?"\""+current.TimestampUtc.ToString("o")+"\"":(fallbackDevice!=null&&fallbackDevice.ConfirmedTime!=DateTime.MinValue?"\""+fallbackDevice.ConfirmedTime.ToUniversalTime().ToString("o")+"\"":"null");
                DateTime syncAt=lastSyncUtc!=DateTime.MinValue?lastSyncUtc:(genericFullCompleted!=DateTime.MinValue?genericFullCompleted:genericChecked);
                string detailRaw=!nativePresent&&current==null&&ErrorMessage=="Not yet read"?(GenericError??(GenericReady?"":ErrorMessage)):ErrorMessage;
                string safe=Escape(SafeDiagnostic.Clean(detailRaw));
                bool useNativeHeadset=headset!=null&&headset.ReceiverPresent;
                var wHeadset=!useNativeHeadset?PrimaryWirelessHeadset():null;
                bool hReceiver=useNativeHeadset||wHeadset!=null;
                bool hVerified=useNativeHeadset?headset.ConnectionVerified:(wHeadset!=null&&(wHeadset.ConnectionState=="connected"||wHeadset.ConnectionState=="disconnected"));
                string hConnected=useNativeHeadset?(headset.ConnectionVerified?headset.Connected.ToString().ToLowerInvariant():"null"):(wHeadset!=null?(wHeadset.ConnectionState=="connected"?"true":wHeadset.ConnectionState=="disconnected"?"false":"null"):"null");
                string hPercent=useNativeHeadset?(headset.Percent.HasValue?headset.Percent.Value.ToString():"null"):(wHeadset!=null&&wHeadset.Online&&wHeadset.Percent.HasValue?wHeadset.Percent.Value.ToString():"null");
                string hDetail=useNativeHeadset?headset.Detail:(wHeadset!=null?"":(headset==null?(!nativePresent&&GenericReady?"":"Not yet read"):headset.Detail));
                var stages=new StringBuilder("[");
                if(dpi!=null&&dpi.Stages!=null)for(int i=0;i<dpi.Stages.Count;i++) {
                    if(i>0)stages.Append(',');stages.Append("{\"x\":").Append(dpi.Stages[i].XDpi).Append(",\"y\":").Append(dpi.Stages[i].YDpi).Append('}');
                }
                stages.Append(']');
                string pageName=details==null||details.IsDisposed?"closed":details.CurrentPage;
                string dpiJson=dpi!=null&&dpi.Stages!=null&&dpi.ActiveStage>=0&&dpi.ActiveStage<dpi.Stages.Count?dpi.Stages[dpi.ActiveStage].XDpi.ToString():"null";
                string activeStageJson=dpi!=null?dpi.ActiveStage.ToString():"null";
                string syncInterval=panelOpen?"2000":refresh.Interval.ToString();
                string audioOutput=Escape(audio==null?"unknown":audio.ActiveOutput);
                string audioVol=audio!=null&&audio.OutputVolumePercent.HasValue?audio.OutputVolumePercent.Value.ToString():"null";
                string audioMute=audio!=null&&audio.MicrophoneMuted.HasValue?audio.MicrophoneMuted.Value.ToString().ToLowerInvariant():"null";
                string audioErr=Escape(audio==null?"":SafeDiagnostic.Clean(audio.Error));
                string genericErr=Escape(SafeDiagnostic.Clean(GenericError));
                string readerHealth=Escape(GenericHealthSummary);
                string dpiErr=Escape(DpiError);
                string hDetailEsc=Escape(hDetail);
                string lastDpiReq=lastWirelessDpi==null?"null":lastWirelessDpi.RequestedDpi.ToString();
                string lastDpiConf=lastWirelessDpi!=null&&lastWirelessDpi.ConfirmedDpi.HasValue?lastWirelessDpi.ConfirmedDpi.Value.ToString():"null";
                string lastDpiOk=lastWirelessDpi==null?"null":lastWirelessDpi.Success.ToString().ToLowerInvariant();
                string lastDpiUnk=lastWirelessDpi==null?"null":lastWirelessDpi.OutcomeUnknown.ToString().ToLowerInvariant();
                string lastDpiErr=Escape(lastWirelessDpi==null?"":SafeDiagnostic.Clean(lastWirelessDpi.Error));
                string lastDpiAt=Escape(lastWirelessDpi==null?"":lastWirelessDpi.CheckedAtUtc);
                semanticKey=pageName+"|"+(busy!=0)+"|"+liveVerified+"|"+percentJson+"|"+chargingJson+"|"+NativeDpiVerified+"|"+nativeNeedsReconcile+"|"+discardedNativeResults
                    +"|"+dpiJson+"|"+activeStageJson+"|"+stages+"|"+panelOpen+"|"+syncInterval+"|"+pendingStage+"|"+completedSwitches
                    +"|"+safe+"|"+dpiErr+"|"+hReceiver+"|"+hVerified+"|"+hConnected+"|"+hPercent+"|"+hDetailEsc
                    +"|"+audioOutput+"|"+(audio!=null&&audio.HeadsetAvailable)+"|"+(audio!=null&&audio.SpeakerAvailable)+"|"+audioVol+"|"+audioMute+"|"+audioErr
                    +"|"+GenericReady+"|"+wireless.Length+"|"+genericErr+"|"+readerHealth+"|"+GenericFailureCount+"|"+GenericIdleCount+"|"+audioNeedsReconcile
                    +"|"+(wirelessDpiInFlight!=null)+"|"+pendingWirelessDpi.Count+"|"+wirelessDpiNeedsReconcile+"|"+lastDpiReq+"|"+lastDpiConf+"|"+lastDpiOk+"|"+lastDpiUnk+"|"+lastDpiErr+"|"+lastDpiAt;
                string json="{\"version\":\""+Escape(AppRuntime.Version)+"\",\"instanceId\":\""+instanceId+"\",\"processId\":"+processId+",\"processStartedAtUtc\":\""+processStartedAtUtc.ToString("o")+"\",\"snapshotGeneratedAtUtc\":\""+now.ToString("o")+"\",\"page\":\""+pageName+"\",\"liveVerified\":"+(liveVerified?"true":"false")+
                    ",\"percent\":"+percentJson+
                    ",\"charging\":"+chargingJson+
                    ",\"dpiLiveVerified\":"+NativeDpiVerified.ToString().ToLowerInvariant()+",\"nativeDpiReconcilePending\":"+nativeNeedsReconcile.ToString().ToLowerInvariant()+",\"discardedNativeResults\":"+discardedNativeResults+
                    ",\"dpi\":"+dpiJson+
                    ",\"activeStage\":"+activeStageJson+
                    ",\"stages\":"+stages+
                    ",\"panelOpen\":"+panelOpen.ToString().ToLowerInvariant()+",\"syncIntervalMs\":"+syncInterval+
                    ",\"busy\":"+(busy!=0?"true":"false")+",\"pendingStage\":"+pendingStage+
                    ",\"completedReads\":"+(completedReads+completedWirelessReads)+",\"completedSwitches\":"+completedSwitches+
                    ",\"iconUpdates\":"+iconUpdates+
                    ",\"batteryCheckedAtUtc\":"+batteryCheckedJson+
                    ",\"dpiCheckedAtUtc\":"+(dpi!=null?"\""+dpi.TimestampUtc.ToString("o")+"\"":"null")+
                    ",\"checkedAtUtc\":\""+syncAt.ToString("o")+"\",\"detail\":\""+safe+"\",\"dpiDetail\":\""+dpiErr+"\""+
                    ",\"headset\":{\"receiverPresent\":"+(hReceiver?"true":"false")+
                    ",\"connectionVerified\":"+(hVerified?"true":"false")+
                    ",\"connected\":"+hConnected+
                    ",\"percent\":"+hPercent+
                    ",\"detail\":\""+hDetailEsc+"\"}"+
                    ",\"audio\":{\"activeOutput\":\""+audioOutput+"\",\"headsetAvailable\":"+(audio!=null&&audio.HeadsetAvailable?"true":"false")+
                    ",\"speakerAvailable\":"+(audio!=null&&audio.SpeakerAvailable?"true":"false")+
                    ",\"volumePercent\":"+audioVol+
                    ",\"microphoneMuted\":"+audioMute+
                    ",\"error\":\""+audioErr+"\"},\"universalReady\":"+GenericReady.ToString().ToLowerInvariant()+",\"universalDeviceCount\":"+wireless.Length+",\"universalError\":\""+genericErr+"\",\"readerHealth\":\""+readerHealth+"\",\"readerFailures\":"+GenericFailureCount+",\"readerIdle\":"+GenericIdleCount+",\"audioReconcilePending\":"+audioNeedsReconcile.ToString().ToLowerInvariant()+
                    ",\"genericDpi\":{\"busy\":"+(wirelessDpiInFlight!=null).ToString().ToLowerInvariant()+",\"pendingCount\":"+pendingWirelessDpi.Count+",\"reconcilePending\":"+wirelessDpiNeedsReconcile.ToString().ToLowerInvariant()+
                    ",\"lastRequestedDpi\":"+lastDpiReq+",\"lastConfirmedDpi\":"+lastDpiConf+
                    ",\"lastSuccess\":"+lastDpiOk+",\"outcomeUnknown\":"+lastDpiUnk+
                    ",\"error\":\""+lastDpiErr+"\",\"checkedAtUtc\":\""+lastDpiAt+"\"},\"activityRefresh\":{\"listener\":\""+activityListenerState+"\",\"registered\":"+(mouseActivity!=null&&mouseActivity.Registered).ToString().ToLowerInvariant()+",\"rawInputMessages\":"+(mouseActivity==null?0:mouseActivity.RawInputMessages)+",\"mousePackets\":"+(mouseActivity==null?0:mouseActivity.MousePackets)+",\"headerReadFailures\":"+(mouseActivity==null?0:mouseActivity.HeaderReadFailures)+",\"resolvedSources\":"+(mouseActivity==null?0:mouseActivity.ResolvedSourceCount)+",\"unresolvedSources\":"+(mouseActivity==null?0:mouseActivity.UnresolvedSourceCount)+",\"events\":"+activityRefresh.Events+",\"freshSkipped\":"+activityRefresh.FreshSkipped+",\"coalesced\":"+activityRefresh.Coalesced+",\"cooldownSkipped\":"+activityRefresh.CooldownSkipped+",\"unsupportedSkipped\":"+activityRefresh.UnsupportedSkipped+",\"reads\":"+activityRefresh.Reads+",\"retries\":"+activityRefresh.Retries+",\"failures\":"+activityRefresh.Failures+",\"deferred\":"+activityRefresh.Deferred+",\"pendingSources\":"+activityRefresh.Pending+"}}";
                var eb=eventBusCoalescer.Snapshot();
                string ebJson=",\"eventBus\":{\"cmNotifyReady\":"+(nativeEventBus!=null&&nativeEventBus.CmNotifyReady).ToString().ToLowerInvariant()+",\"audioNotifyReady\":"+audioNotifyReady.ToString().ToLowerInvariant()+",\"topologyEvents\":"+eb.TopologyEvents+",\"volumeEvents\":"+eb.VolumeEvents+",\"coalescedCount\":"+eb.CoalescedCount+",\"lastLatencyMs\":"+eb.LastLatencyMs+",\"p95LatencyMs\":"+eb.P95LatencyMs+"}";
                json=json.Substring(0,json.Length-1)+ebJson+",\"persistence\":{\"lastSuccessfulStatusWriteUtc\":"+JsonTime(persistence.LastSuccessUtc)+",\"lastFailureUtc\":"+JsonTime(persistence.LastFailureUtc)+",\"failureCount\":"+persistence.FailureCount+",\"errorCode\":\""+Escape(persistence.ErrorCode)+"\",\"inFlight\":"+persistence.InFlight.ToString().ToLowerInvariant()+"}}";
                return json;
        }
        internal static string Escape(string value) {
            if(String.IsNullOrEmpty(value))return "";
            var sb=new StringBuilder(value.Length+8);
            for(int i=0;i<value.Length;i++){
                char c=value[i];
                if(c=='\\')sb.Append("\\\\");
                else if(c=='"')sb.Append("\\\"");
                else if(c=='\r'||c=='\n')sb.Append(' ');
                else if(c=='\t')sb.Append("\\t");
                else if(c=='\b')sb.Append("\\b");
                else if(c=='\f')sb.Append("\\f");
                else if(c<0x20){sb.Append("\\u");sb.Append(((int)c).ToString("x4",System.Globalization.CultureInfo.InvariantCulture));}
                else sb.Append(c);
            }
            return sb.ToString();
        }
        static string JsonTime(DateTime value){return value==DateTime.MinValue?"null":"\""+value.ToString("o")+"\"";}
        public void RefreshBattery(bool manual=true) {
            manualRefresh|=manual;
            RequestRead(true,true,manual);
            RequestHeadsetRead(true,manual);RequestAudioRead(true);
            QueueWirelessRead(true,null,null,false,manual);
        }
        internal void RefreshHotplug() {
            if(disposed||systemShuttingDown||SystemShutdown.IsShuttingDown)return;
            RequestRead(true,true);
            RequestHeadsetRead(true);
            RequestWirelessHotplugSync();
        }
        public void RefreshDevice(string device) {
            manualRefresh=true;
            if(device=="mouse")RequestRead(true,true,true);
            else if(device=="headset")RequestHeadsetRead(true,true);
            else RefreshBattery();
            UpdateIcon();
        }
        public void RefreshWireless(string deviceId=null){manualRefresh=true;QueueWirelessRead(true,deviceId,null,false,true);UpdateIcon();}
        internal void HandleMouseActivity(MouseActivitySource source){
            if(disposed||sessionLocked||displayOff||source==null)return;
            if(source.IsNativeAtk)NativeMousePresent=true;
            DateTime now=activityClock();
            bool revived=false;
            if(source.IsNativeAtk){
                bool before=UiState.Mouse(Current,LastGood,now,nativeMouseInputUtc).Fresh;
                nativeMouseInputUtc=now;
                revived=!before&&UiState.Mouse(Current,LastGood,now,nativeMouseInputUtc).Fresh;
            }else if(!String.IsNullOrEmpty(source.PhysicalId)){
                var onlyKeyboard=source.Kind=="keyboard"?SingleWirelessKeyboard():null;
                bool singleWirelessKb=MayStandInForKeyboard(source,onlyKeyboard);
                if(source.Kind=="keyboard")observedKeyboardSources.Add(source.PhysicalId);
                bool anyStaleBefore=false;
                foreach(var d in WirelessDevices){
                    if(d==null)continue;
                    bool match=(d.PhysicalId==source.PhysicalId&&d.Kind==source.Kind)
                        ||(singleWirelessKb&&d.Kind=="keyboard"&&d.SourceQuality!="system_property");
                    if(match&&!ViewWirelessDevice(d,now).Fresh){anyStaleBefore=true;break;}
                }
                activeInputUtc[source.PhysicalId+":"+source.Kind]=now;
                if(singleWirelessKb)lastAnyKeyboardInputUtc=now;
                if(anyStaleBefore){
                    foreach(var d in WirelessDevices){
                        if(d==null)continue;
                        bool match=(d.PhysicalId==source.PhysicalId&&d.Kind==source.Kind)
                            ||(singleWirelessKb&&d.Kind=="keyboard"&&d.SourceQuality!="system_property");
                        if(match&&ViewWirelessDevice(d,now).Fresh){revived=true;break;}
                    }
                }
            }
            bool switchedIcon=false;
            // Independent from refresh scheduling: a fresh reading makes Record return false.
            if((source.Kind=="mouse"||source.IsNativeAtk)&&(activePhysicalId!=source.PhysicalId||activeNative!=source.IsNativeAtk)&&(activeSwitchedAt==DateTime.MinValue||now<activeSwitchedAt||(now-activeSwitchedAt).TotalSeconds>=3)) {
                activePhysicalId=source.PhysicalId;activeNative=source.IsNativeAtk;activeSwitchedAt=now;
                var pref=DeviceSettings.Current;
                if(pref.TraySource=="active"||pref.TrayGroups.Exists(delegate(TrayGroup group){return group.Source=="active";})) {UpdateIcon();switchedIcon=true;}
            }
            if(revived&&!switchedIcon)UpdateIcon();
            // The heartbeat will refresh every receiver on exit. Avoid rechecking the foreground
            // window for every raw input packet while the application is frozen.
            if(wasFullscreenBusy&&!panelOpen&&DeviceSettings.Current.PausePollingInFullscreen)return;
            if(!source.IsNativeAtk&&genericWorker!=null&&genericWorker.IsPollingPaused(null,source.PhysicalId,DateTime.UtcNow))return;
            if(activityRefresh.Record(source.PhysicalId,source.IsNativeAtk,FreshActivitySource(source.PhysicalId,source.IsNativeAtk),activityClock()))DrainActivityRefresh();
        }
        internal void HotplugTopologyChanged(){
            if(disposed)return;
            // Non-destructive hotplug invalidation: protect DPI targets & raw-input maps
            // without wiping sessionConfirmedDevices / activeInputUtc of other unaffected online devices.
            Interlocked.Increment(ref nativeEpoch);pendingNativeDpi=null;pendingStage=-1;nativeNeedsReconcile=true;
            idleSkippedKeyboardPhysicalIds.Clear();idleSkippedStampUtc=DateTime.MinValue;observedKeyboardSources.Clear();
            if(mouseActivity!=null)mouseActivity.InvalidateTopology();
            activityRefresh.TopologyChanged();
            nativeActivityInFlight=null;genericActivityInFlight=null;activityTimer.Stop();
        }
        internal void ActivityTopologyChanged(){
            if(disposed)return;Interlocked.Increment(ref nativeEpoch);pendingNativeDpi=null;pendingStage=-1;nativeNeedsReconcile=true;
            DpiError="设备连接已变化，等待重新确认";
            sessionConfirmedDevices.Clear();idleSkippedKeyboardPhysicalIds.Clear();idleSkippedStampUtc=DateTime.MinValue;observedKeyboardSources.Clear();activeInputUtc.Clear();nativeMouseInputUtc=DateTime.MinValue;
            if(mouseActivity!=null)mouseActivity.InvalidateTopology();activityRefresh.TopologyChanged();nativeActivityInFlight=null;genericActivityInFlight=null;activityTimer.Stop();UpdateIcon();
        }
        bool FreshActivitySource(string physicalId,bool native){
            DateTime now=activityClock();
            double renewal=UiState.ActivityRenewalSeconds();
            if(native)return Current!=null&&String.IsNullOrEmpty(ErrorMessage)&&UiState.Recent(Current.TimestampUtc,now,renewal);
            bool found=false;foreach(var device in WirelessDevices)if(device.PhysicalId==physicalId&&(device.Kind=="mouse"||device.Kind=="keyboard")){
                found=true;if(!device.Online||device.ConnectionState!="connected"||!device.Fresh||!device.Percent.HasValue||device.SourceQuality=="cached"||device.SourceQuality=="system_property"||!UiState.Recent(device.ConfirmedTime,now,renewal))return false;
            }
            return found;
        }
        bool ActivityCanStart(bool native){return !disposed&&!sessionLocked&&!displayOff&&!clearingHistory&&(native?busy==0&&pendingStage<0&&!pendingRead:genericWorker!=null&&genericWorker.Available&&genericBusy==0&&!genericQueued&&pendingWirelessDpi.Count==0&&pendingControls.Count==0);}
        void DrainActivityRefresh(){
            if(disposed)return;activityTimer.Stop();
            if(activityRefresh.Pending>0&&FullscreenPaused())return;
            ActivityRefreshRequest request;while((request=activityRefresh.Take(activityClock(),FreshActivitySource,ActivityCanStart))!=null){
                if(request.IsNativeAtk){NativeMousePresent=true;nativeActivityInFlight=request;RequestRead(true,true);}
                else{genericActivityInFlight=request;RequestWirelessRead(true,null,request.PhysicalId);}
            }
            var due=activityRefresh.NextDue(ActivityCanStart);if(due.HasValue){activityTimer.Interval=Math.Max(50,Math.Min(30000,(int)Math.Max(0,(due.Value-activityClock()).TotalMilliseconds)));activityTimer.Start();}
        }
        void CompleteNativeActivity(){
            var request=nativeActivityInFlight;if(request==null)return;nativeActivityInFlight=null;activityRefresh.Complete(request,FreshActivitySource(request.PhysicalId,true),false,activityClock());
        }
        static bool HealthyPhysicalWithoutMouse(WirelessSnapshot snapshot,string physicalId){
            if(snapshot==null||!String.IsNullOrEmpty(snapshot.Error))return false;
            foreach(var device in snapshot.Devices??new WirelessDevice[0])if(device.PhysicalId==physicalId&&(device.Kind=="mouse"||device.Kind=="keyboard"))return false;
            // A reader can have a mouse or keyboard even when its card was suppressed.
            // Do not disable activity recovery based on presentation alone.
            bool hiddenInput=Array.Exists(snapshot.Suppressed??new SuppressedDevice[0],delegate(SuppressedDevice d){return d!=null&&(d.Kind=="mouse"||d.Kind=="keyboard");});
            bool matched=false;foreach(var health in snapshot.Health??new ReaderHealth[0])if(health.PhysicalId==physicalId){matched=true;if(hiddenInput&&health.DeviceCount>0||health.State!="ok"&&health.State!="unsupported"&&health.State!="no_devices")return false;}
            return matched;
        }
        // ---- Device controls (polling rate, onboard memory, key layout, backlight) ----
        enum EcoStep {None,Apply,Restore}
        sealed class DeviceControlRequest {
            internal string DeviceId,PhysicalId,TargetToken,Provider,Op;internal object Value;internal int Epoch;internal int? ExpectedLive;internal EcoStep Eco;internal bool ByUser,RecordSaved,Sent;internal Action<bool,string> Completed;
        }
        sealed class ControlFailureState {internal string Op,Error;internal DateTime At;}
        readonly Queue<DeviceControlRequest> pendingControls=new Queue<DeviceControlRequest>();
        readonly Dictionary<string,ControlFailureState> controlFailures=new Dictionary<string,ControlFailureState>(StringComparer.Ordinal);
        DeviceControlRequest controlInFlight;
        internal static string DeviceControlMessage(string code){
            if(String.IsNullOrEmpty(code))return null;
            switch(code){
                case "device_control_disabled":return Localization.T("controls.error.disabled","设备控制已在设置中关闭。");
                case "device_paused":return Localization.T("controls.error.paused","设备正在让路给网页配置，请先恢复监控。");
                case "disconnected":case "control_device_unavailable":return Localization.T("controls.error.offline","设备未连接或正在休眠，请唤醒后再试。");
                case "stale_target":case "control_target_changed":case "control_receiver_changed":case "control_invalid_target":case "control_identity_unconfirmed":case "topology_unavailable":return Localization.T("controls.error.stale","设备状态已变化，正在重新读取，请稍后再试。");
                case "outcome_unknown":case "control_readback_unconfirmed":case "control_write_unacknowledged":return Localization.T("controls.error.unknown","没有收到设备的确认，正在重新读取实际状态。");
                case "control_readback_mismatch":case "control_rejected":case "control_write_rejected":return Localization.T("controls.error.rejected","设备没有接受这次更改，已保持实际设置。");
                case "control_requires_host_mode":return Localization.T("controls.error.needs_host","板载内存模式下不能直接改，请先切回驱动托管。");
                case "control_requires_onboard_mode":return Localization.T("controls.error.needs_onboard","请先开启板载内存，再切换配置槽。");
                case "control_profile_slot_disabled":return Localization.T("controls.error.slot_disabled","这个配置槽没有启用。");
                case "control_unsupported":case "control_unsupported_op":case "control_unknown_op":case "control_unsupported_value":case "control_invalid_value":case "invalid_request":return Localization.T("controls.error.unsupported","设备当前不支持这个选项。");
                case "control_current_changed":return Localization.T("controls.error.changed","设备上的设置刚被改过，已保留现在的值。");
                case "control_budget_exceeded":return Localization.T("controls.error.budget","这次更改需要的写入次数超出安全上限，已停止。");
                case "eco_save_failed":return Localization.T("controls.error.eco_save","原设置没有保存成功，已取消省电切换。");
                case "onboard_buttons_blank":return Localization.T("controls.preflight.buttons","板载内存里没有按键设置，开启后按键会失灵。请先用官方驱动保存一次配置。");
                case "onboard_dpi_empty":return Localization.T("controls.preflight.dpi","板载内存里没有 DPI 档位。请先用官方驱动保存一次配置。");
                case "onboard_crc_invalid":case "onboard_format_unverified":return Localization.T("controls.preflight.format","板载内存的内容无法确认完好，为安全起见不能开启。");
                case "onboard_profile_unknown":case "onboard_read_failed":case "onboard_unknown":return Localization.T("controls.preflight.unread","还没有读到板载内存的内容，请移动鼠标唤醒后重试。");
                default:return Localization.T("controls.error.failed","这次操作没有完成，请稍后再试。");
            }
        }
        bool HasPendingControl(string id,string op=null){
            if(controlInFlight!=null&&controlInFlight.DeviceId==id&&(op==null||controlInFlight.Op==op))return true;
            foreach(var request in pendingControls)if(request.DeviceId==id&&(op==null||request.Op==op))return true;
            return false;
        }
        internal bool IsControlPending(string deviceId){return HasPendingControl(deviceId);}
        bool WebYieldActive(string deviceId){return genericWorker!=null&&genericWorker.GetWebYieldRemainingSeconds(deviceId)>0;}
        bool HasControlLease(WirelessDevice device,bool allowWhenDpiDisabled=false){
            return !disposed&&!clearingHistory&&!wirelessDpiNeedsReconcile&&genericWorker!=null&&genericWorker.Available&&DeviceSettings.Current.DpiControlEnabled
                &&device!=null&&device.Controls!=null&&device.Controls.HasLease(device,device.Controls.TargetToken)&&!WebYieldActive(device.Id);
        }
        public bool CanControlDevice(string deviceId,string targetToken){
            var device=FindWirelessDpiDevice(deviceId);
            return HasControlLease(device)&&String.Equals(device.Controls.TargetToken,targetToken,StringComparison.Ordinal)&&!HasPendingControl(deviceId);
        }
        internal string DeviceControlFailure(string deviceId){
            ControlFailureState failure;
            return controlFailures.TryGetValue(deviceId??"",out failure)&&WithinCooldown(DateTime.UtcNow,failure.At,30)?DeviceControlMessage(failure.Error):null;
        }
        public bool SetDeviceControl(string deviceId,string targetToken,string op,object value,Action<bool,string> completed=null){
            string problem=!CanControlDevice(deviceId,targetToken)?(WebYieldActive(deviceId)?"device_paused":"stale_target"):FindWirelessDpiDevice(deviceId).Controls.RequestError(op,value);
            if(problem==null){
                var device=FindWirelessDpiDevice(deviceId);object live=device.Controls.LiveValue(op);
                if(live!=null&&live.Equals(value))return false;
                controlFailures.Remove(deviceId);
                pendingControls.Enqueue(new DeviceControlRequest {DeviceId=deviceId,PhysicalId=device.PhysicalId,TargetToken=targetToken,Provider=device.Provider,Op=op,Value=value,Epoch=wirelessDpiEpoch,ByUser=true,Completed=completed});
                RunPendingControls();UpdateIcon();RefreshSmartControls();return true;
            }
            if(HasPendingControl(deviceId))return false;
            if(problem=="stale_target"&&FindWirelessDpiDevice(deviceId)!=null)RequestWirelessRead(true,deviceId);
            NotifyControl(DeviceControlMessage(problem));if(completed!=null)completed(false,problem);
            return false;
        }
        // Stores the DPI in use first, because the stored profile takes over once onboard memory is on.
        internal bool EnableOnboardMemory(string deviceId,string targetToken){
            var device=FindWirelessDpiDevice(deviceId);if(device==null||device.Controls==null)return false;
            string blocked=device.Controls.RequestError(WirelessControls.SetOnboardMode,"onboard");
            if(blocked!=null){NotifyControl(DeviceControlMessage(blocked));return false;}
            if(!device.Controls.CanPersistOnboardDpi)return SetDeviceControl(deviceId,targetToken,WirelessControls.SetOnboardMode,"onboard");
            return SetDeviceControl(deviceId,targetToken,WirelessControls.PersistOnboardDpi,null,delegate(bool ok,string code){
                var current=FindWirelessDpiDevice(deviceId);
                if(ok&&current!=null&&current.Controls!=null)SetDeviceControl(deviceId,current.Controls.TargetToken,WirelessControls.SetOnboardMode,"onboard");
            });
        }
        void NotifyControl(string message){var form=ActiveControlCenter;if(!String.IsNullOrEmpty(message)&&form!=null&&!form.IsDisposed)form.ShowExternalNotice(message);}
        void RefreshSmartControls(){var form=ActiveControlCenter;if(form!=null&&!form.IsDisposed)form.RefreshSmartControls();}
        void ClearPendingControls(){
            if(pendingControls.Count==0)return;
            var dropped=pendingControls.ToArray();pendingControls.Clear();
            foreach(var request in dropped)if(request.ByUser)controlFailures[request.DeviceId]=new ControlFailureState {Op=request.Op,Error="stale_target",At=DateTime.UtcNow};
        }
        // A queued request was decided on an older reading. The unit, its token, its value and (for eco) the
        // reason to act are all checked again right before the write.
        string QueuedControlProblem(DeviceControlRequest request,WirelessDevice device){
            if(request.Epoch!=wirelessDpiEpoch||device==null||device.Provider!=request.Provider||device.PhysicalId!=request.PhysicalId
                ||!HasControlLease(device,request.Eco==EcoStep.Restore)||request.TargetToken!=null&&device.Controls.TargetToken!=request.TargetToken)return "stale_target";
            if(request.ExpectedLive.HasValue){
                object live=device.Controls.LiveValue(request.Op);
                if(live==null)return "stale_target";
                if(!live.Equals(request.ExpectedLive.Value))return "control_current_changed";
            }
            if(request.Eco!=EcoStep.None&&!EcoStillWanted(request,device,DeviceSettings.Current))return "stale_target";
            return device.Controls.RequestError(request.Op,request.Value);
        }
        bool EcoStillWanted(DeviceControlRequest request,WirelessDevice device,AudioBindings pref){
            var eco=pref.LowBatteryEco;if(eco==null)return false;
            if(request.Eco==EcoStep.Restore){
                int saved;
                return EcoRecords(eco,request.Op).TryGetValue(device.Id,out saved)&&request.Value is int&&saved==(int)request.Value&&EcoRestoreDue(device,pref);
            }
            if(!EcoLow(device,pref))return false;
            return request.ByUser||eco.Enabled&&!ecoGuard.Suppressed(device.Id)&&(request.Op==WirelessControls.SetPollingRate?eco.DropHighPollingTo1000Hz:eco.TurnOffKeyboardBacklight);
        }
        void RunPendingControls(){
            if(disposed||clearingHistory||genericBusy!=0||wirelessDpiNeedsReconcile||genericWorker==null)return;
            while(pendingControls.Count>0){
                var request=pendingControls.Dequeue();var device=FindWirelessDpiDevice(request.DeviceId);
                string problem=QueuedControlProblem(request,device);
                if(problem==null&&request.Eco==EcoStep.Apply){
                    request.RecordSaved=SaveEcoState(request.DeviceId,request.Op,request.ExpectedLive);
                    if(!request.RecordSaved)problem="eco_save_failed";
                }
                if(problem!=null){CompleteControl(request,problem,false);continue;}
                request.Sent=true;
                string token=device.Controls.TargetToken;controlInFlight=request;genericBusy=1;genericTarget=request.DeviceId;
                ThreadPool.QueueUserWorkItem(delegate{
                    WirelessSnapshot snapshot;
                    try{snapshot=Thread.VolatileRead(ref wirelessDpiEpoch)==request.Epoch?genericWorker.SetControl(request.DeviceId,token,request.Op,request.Value,request.ExpectedLive,delegate{return !disposed&&Thread.VolatileRead(ref wirelessDpiEpoch)==request.Epoch;}):new WirelessSnapshot {Error="stale_target",ControlResult=new WirelessControlResult {Error="stale_target"}};}
                    catch(Exception ex){SafeDiagnostic.Transition("device_control","set:"+ex.GetType().Name);snapshot=new WirelessSnapshot {Error="outcome_unknown",ControlResult=new WirelessControlResult {OutcomeUnknown=true,Error="outcome_unknown"}};}
                    if(disposed)return;
                    try{dispatch.BeginInvoke((MethodInvoker)delegate{if(!disposed)FinishControl(request,snapshot);});}
                    catch(ObjectDisposedException ex){SafeDiagnostic.Transition("device_control","dispatch:"+ex.GetType().Name);}
                    catch(InvalidOperationException ex){SafeDiagnostic.Transition("device_control","dispatch:"+ex.GetType().Name);}
                });
                return;
            }
        }
        void FinishControl(DeviceControlRequest request,WirelessSnapshot snapshot){
            genericBusy=0;genericTarget=null;controlInFlight=null;
            var result=snapshot.ControlResult??new WirelessControlResult {OutcomeUnknown=true,Error="outcome_unknown"};
            bool current=request.Epoch==wirelessDpiEpoch;
            // A refused or unconfirmed write carries no device list; it must not wipe the cards.
            if(current&&String.IsNullOrEmpty(snapshot.Error))ApplyWireless(snapshot,true);
            bool ok=result.Success&&!result.OutcomeUnknown&&String.IsNullOrEmpty(snapshot.Error);
            string error=ok?null:String.IsNullOrEmpty(result.Error)?"control_error":result.Error;
            if(!current||result.OutcomeUnknown){BlockWirelessDpi();genericQueued=true;genericQueuedTarget=null;}
            else if(error=="stale_target"||error=="disconnected"||error=="control_device_unavailable"||error=="control_current_changed"){genericQueued=true;genericQueuedTarget=null;}
            CompleteControl(request,error,!ok&&result.OutcomeUnknown);
            UpdateIcon();ContinueWirelessQueue();RefreshSmartControls();
        }
        void CompleteControl(DeviceControlRequest request,string error,bool unknown){
            bool ok=error==null;DateTime now=DateTime.UtcNow;
            // Withdrawn because the situation changed: not the device's fault, so it is no strike against it.
            bool cancelled=!ok&&!unknown&&(error=="stale_target"||error=="control_current_changed"||error=="device_paused"||error=="device_control_disabled");
            if(request.Eco==EcoStep.Apply){
                if(ok)ecoGuard.Succeeded(request.DeviceId,request.Op);
                else{
                    if(!cancelled||request.Sent)ecoGuard.Failed(request.DeviceId,request.Op,now,!cancelled);
                    if(!unknown&&request.RecordSaved)ForgetEcoState(request.DeviceId,request.Op);
                }
            }else if(request.Eco==EcoStep.Restore){
                // A value the device no longer offers can never be restored, so the record would only mislead.
                if(ok||error=="control_invalid_value"||error=="control_unsupported"){ecoGuard.Succeeded(request.DeviceId,request.Op);ForgetEcoState(request.DeviceId,request.Op);}
                else if(!cancelled||request.Sent)ecoGuard.Failed(request.DeviceId,request.Op,now,false);
                if(!HasPendingControl(request.DeviceId)&&!IsDeviceInEco(request.DeviceId))SetEcoRestoreRequested(request.DeviceId,false);
            }else if(ok&&(request.Op==WirelessControls.SetPollingRate||request.Op==WirelessControls.SetBacklight)){
                // The user picked a value: it replaces the remembered one, and eco leaves the device alone until it recovers.
                ForgetEcoState(request.DeviceId,request.Op);ecoGuard.Suppress(request.DeviceId);
            }
            if(ok)controlFailures.Remove(request.DeviceId);
            else if(!cancelled||request.ByUser)controlFailures[request.DeviceId]=new ControlFailureState {Op=request.Op,Error=error,At=now};
            if(!ok&&request.ByUser)NotifyControl(DeviceControlMessage(error));
            if(request.Completed!=null)request.Completed(ok,error);
        }
        // Set for the real tray only: offline fixtures never touch the USB tree or the process-wide Raw Input table.
        internal Func<string,UsbLinkSnapshot> UsbLinkReader;
        internal IRawInputRegistry RawInputRegistry;
        // A write or a re-read is under way, so capabilities that are switched off right now will come back.
        internal bool ControlsSettling(string deviceId){return wirelessDpiNeedsReconcile||HasPendingControl(deviceId)||WebYieldActive(deviceId);}
        // ---- Web configurator yield ----
        readonly System.Windows.Forms.Timer webYieldTimer=new System.Windows.Forms.Timer {Interval=1000};
        readonly HashSet<string> webYieldDevices=new HashSet<string>(StringComparer.Ordinal);
        // One operation may use its full 45-second budget and the stop that follows it; after that the page is not opened.
        internal const int WebYieldReleaseWaitSeconds=60;
        sealed class WebYieldOpen {internal int Seconds;internal DateTime GiveUpUtc;internal Action Ready;}
        readonly Dictionary<string,WebYieldOpen> webYieldPendingOpens=new Dictionary<string,WebYieldOpen>(StringComparer.Ordinal);
        bool DeviceAccessReleased {get{return genericBusy==0&&!probeToggleBusy&&!familyOpBusy&&genericWorker!=null&&genericWorker.DeviceAccessReleased;}}
        bool webYieldTimerWired;
        public int GetWebYieldRemainingSeconds(string deviceId){return genericWorker==null?0:genericWorker.GetWebYieldRemainingSeconds(deviceId);}
        // "ready" runs once no read is in flight, so the page opens on a receiver that is really free, and the
        // countdown starts at that moment. If the receiver never becomes free the page is not opened at all.
        public bool PauseDeviceForWebDriver(string deviceId,int seconds=90,Action ready=null){
            var device=FindWirelessDpiDevice(deviceId);
            if(disposed||genericWorker==null||device==null||seconds<=0)return false;
            genericWorker.PauseDevicePollingUntil(deviceId,DateTime.UtcNow.AddSeconds(seconds),device.PhysicalId);
            if(genericWorker.GetWebYieldRemainingSeconds(deviceId)==0)return false;
            webYieldDevices.Add(deviceId);
            if(!webYieldTimerWired){webYieldTimerWired=true;webYieldTimer.Tick+=delegate{TickWebYield();};}
            webYieldTimer.Start();
            webYieldPendingOpens.Remove(deviceId);
            if(ready!=null){
                if(DeviceAccessReleased)ready();
                else webYieldPendingOpens[deviceId]=new WebYieldOpen {Seconds=seconds,GiveUpUtc=DateTime.UtcNow.AddSeconds(WebYieldReleaseWaitSeconds),Ready=ready};
            }
            RefreshSmartControls();return true;
        }
        public void ResumeDeviceFromWebDriver(string deviceId){
            if(disposed||genericWorker==null)return;
            webYieldPendingOpens.Remove(deviceId);
            bool resumed=genericWorker.ResumeDevicePolling(deviceId);webYieldDevices.RemoveWhere(delegate(string id){return genericWorker.GetWebYieldRemainingSeconds(id)==0;});
            if(webYieldDevices.Count==0){webYieldTimer.Stop();webYieldPendingOpens.Clear();}
            if(resumed)RequestWirelessRead(true,deviceId);
            RefreshSmartControls();
        }
        void OpenPendingWebDriver(){
            if(webYieldPendingOpens.Count==0||!DeviceAccessReleased)return;
            var entries=new List<KeyValuePair<string,WebYieldOpen>>(webYieldPendingOpens);
            webYieldPendingOpens.Clear();
            foreach(var entry in entries){
                if(genericWorker.GetWebYieldRemainingSeconds(entry.Key)==0)continue;
                HoldWebYield(entry.Key,entry.Value.Seconds);entry.Value.Ready();
            }
            RefreshSmartControls();
        }
        void HoldWebYield(string deviceId,int seconds){
            var device=FindWirelessDpiDevice(deviceId);
            genericWorker.PauseDevicePollingUntil(deviceId,DateTime.UtcNow.AddSeconds(seconds),device==null?null:device.PhysicalId);
        }
        internal void TickWebYield(){
            if(disposed||genericWorker==null)return;
            if(webYieldPendingOpens.Count>0){
                if(DeviceAccessReleased)OpenPendingWebDriver();
                else{
                    DateTime now=DateTime.UtcNow;
                    foreach(var entry in new List<KeyValuePair<string,WebYieldOpen>>(webYieldPendingOpens)){
                        double left=(entry.Value.GiveUpUtc-now).TotalSeconds;
                        // Still waiting: the pause must outlive the wait.
                        if(left>0&&left<=WebYieldReleaseWaitSeconds+5){HoldWebYield(entry.Key,entry.Value.Seconds);continue;}
                        ResumeDeviceFromWebDriver(entry.Key);
                        NotifyControl(Localization.T("controls.web.not_released","设备还在被读取，这次没有打开网页配置，请稍后再试。"));
                    }
                }
            }
            var expired=new List<string>();foreach(string id in webYieldDevices)if(genericWorker.GetWebYieldRemainingSeconds(id)==0)expired.Add(id);
            foreach(string id in expired){webYieldDevices.Remove(id);webYieldPendingOpens.Remove(id);}
            if(webYieldDevices.Count==0)webYieldTimer.Stop();
            if(expired.Count>0){RequestWirelessRead(true,expired.Count==1?expired[0]:null);RefreshSmartControls();}
            else{var form=ActiveControlCenter;if(form!=null&&!form.IsDisposed)form.UpdateWebYieldCountdown();}
        }
        // ---- Low-battery eco ----
        readonly LowBatteryEcoGuard ecoGuard=new LowBatteryEcoGuard();
        readonly HashSet<string> ecoRestoreRequested=new HashSet<string>(StringComparer.Ordinal);
        static Dictionary<string,int> EcoRecords(LowBatteryEcoSettings eco,string op){return op==WirelessControls.SetPollingRate?eco.SavedPollingHz:eco.SavedBacklightLevel;}
        bool UpdateEcoRecord(string deviceId,string op,int? original){
            var pref=DeviceSettings.Current;var records=EcoRecords(pref.LowBatteryEco,op);
            if(original.HasValue){if(records.Count>=LowBatteryEcoSettings.MaxSavedDevices&&!records.ContainsKey(deviceId))return false;records[deviceId]=original.Value;}
            else if(!records.Remove(deviceId))return true;
            try{saveConfiguration(pref);return true;}
            catch(Exception ex){SafeDiagnostic.Transition("low_battery_eco","save:"+ex.GetType().Name);return false;}
        }
        // The original value is on disk before the device changes, so a restart can still put it back. Settings
        // drop values they cannot store, so the record is read back; without it the device is left alone.
        bool SaveEcoState(string deviceId,string op,int? original){
            if(!original.HasValue||original.Value<=EcoValue(op)||!UpdateEcoRecord(deviceId,op,original))return false;
            int stored;
            return EcoRecords(DeviceSettings.Current.LowBatteryEco,op).TryGetValue(deviceId,out stored)&&stored==original.Value;
        }
        static int EcoValue(string op){return op==WirelessControls.SetPollingRate?LowBatteryEcoSettings.EcoPollingHz:0;}
        void ForgetEcoState(string deviceId,string op){UpdateEcoRecord(deviceId,op,null);}
        void SetEcoRestoreRequested(string deviceId,bool wanted){
            if(wanted)ecoRestoreRequested.Add(deviceId);else ecoRestoreRequested.Remove(deviceId);
            var pref=DeviceSettings.Current;
            if(pref.LowBatteryEco!=null&&pref.LowBatteryEco.SetRestoreRequested(deviceId,wanted)){
                try{saveConfiguration(pref);}
                catch(Exception ex){SafeDiagnostic.Transition("low_battery_eco","restore_flag:"+ex.GetType().Name);}
            }
        }
        internal bool IsDeviceInEco(string deviceId){return DeviceSettings.Current.LowBatteryEco.HasSaved(deviceId);}
        static bool EcoReadingUsable(WirelessDevice device){return device!=null&&GenericBatteryWorker.IsValidDeviceId(device.Id)&&device.Online&&device.Fresh&&device.Percent.HasValue;}
        static bool EcoLow(WirelessDevice device,AudioBindings pref){return EcoReadingUsable(device)&&device.Charging!=true&&device.Percent.Value<=pref.EffectiveWarningThreshold(device.Id);}
        internal static bool EcoOffers(WirelessDevice device,AudioBindings pref){
            return EcoLow(device,pref)&&device.Controls!=null&&!pref.LowBatteryEco.HasSaved(device.Id)&&(EcoCanDropPolling(device.Controls)||EcoCanDimBacklight(device.Controls));
        }
        static bool EcoCanDropPolling(WirelessControls controls){return controls.CurrentPollingHz>LowBatteryEcoSettings.EcoPollingHz&&controls.RequestError(WirelessControls.SetPollingRate,LowBatteryEcoSettings.EcoPollingHz)==null;}
        static bool EcoCanDimBacklight(WirelessControls controls){return controls.BacklightLevel>0&&controls.RequestError(WirelessControls.SetBacklight,0)==null;}
        bool QueueEco(WirelessDevice device,string op,int value,EcoStep step,bool byUser){
            if(HasPendingControl(device.Id,op)||!byUser&&!ecoGuard.Allows(device.Id,op,DateTime.UtcNow))return false;
            // Eco only ever lowers a value, and restoring only ever leaves the eco value.
            object live=device.Controls.LiveValue(op);
            if(!(live is int)||(step==EcoStep.Apply?(int)live<=value:(int)live!=EcoValue(op)||value<=EcoValue(op)))return false;
            pendingControls.Enqueue(new DeviceControlRequest {DeviceId=device.Id,PhysicalId=device.PhysicalId,TargetToken=device.Controls.TargetToken,Provider=device.Provider,Op=op,Value=value,ExpectedLive=(int)live,Epoch=wirelessDpiEpoch,Eco=step,ByUser=byUser});return true;
        }
        bool EcoRestoreRequested(string deviceId,LowBatteryEcoSettings eco){return ecoRestoreRequested.Contains(deviceId)||eco.IsRestoreRequested(deviceId);}
        bool EcoRestoreDue(WirelessDevice device,AudioBindings pref){
            var eco=pref.LowBatteryEco;if(!EcoReadingUsable(device))return false;
            int restoreAt=Math.Max(eco.RestoreThresholdPercent,Math.Min(100,pref.EffectiveWarningThreshold(device.Id)+5));
            return EcoRestoreRequested(device.Id,eco)||eco.AutoRestoreOnCharge&&(device.Charging==true||device.Percent.Value>=restoreAt);
        }
        bool QueueEcoApply(WirelessDevice device,bool polling,bool backlight,bool byUser){
            bool queued=false;
            if(polling&&EcoCanDropPolling(device.Controls))queued|=QueueEco(device,WirelessControls.SetPollingRate,LowBatteryEcoSettings.EcoPollingHz,EcoStep.Apply,byUser);
            if(backlight&&EcoCanDimBacklight(device.Controls))queued|=QueueEco(device,WirelessControls.SetBacklight,0,EcoStep.Apply,byUser);
            return queued;
        }
        bool QueueEcoRestore(WirelessDevice device,LowBatteryEcoSettings eco,bool byUser){
            bool queued=false;int value;
            if(eco.SavedPollingHz.TryGetValue(device.Id,out value))queued|=QueueEco(device,WirelessControls.SetPollingRate,value,EcoStep.Restore,byUser);
            if(eco.SavedBacklightLevel.TryGetValue(device.Id,out value))queued|=QueueEco(device,WirelessControls.SetBacklight,value,EcoStep.Restore,byUser);
            return queued;
        }
        // One click applies every saving the device supports, whatever the automation toggles say.
        public bool TriggerEcoForDevice(string deviceId){
            var device=FindWirelessDpiDevice(deviceId);var pref=DeviceSettings.Current;
            if(!HasControlLease(device)||!EcoLow(device,pref)||!QueueEcoApply(device,true,true,true))return false;
            RunPendingControls();RefreshSmartControls();return true;
        }
        public bool RestoreFromEcoForDevice(string deviceId){
            if(!IsDeviceInEco(deviceId))return false;
            // Restoring by hand while the battery is still low must not be undone by the next read, and survives restarts while asleep.
            ecoGuard.Suppress(deviceId);SetEcoRestoreRequested(deviceId,true);
            EvaluateLowBatteryEco(WirelessDevices);return HasPendingControl(deviceId);
        }
        // Devices that are asleep are restored on their next live read.
        internal int RestoreAllFromEco(){
            var ids=DeviceSettings.Current.LowBatteryEco.SavedDeviceIds();
            foreach(string id in ids){ecoGuard.Suppress(id);SetEcoRestoreRequested(id,true);}
            EvaluateLowBatteryEco(WirelessDevices);
            int waiting=0;foreach(string id in ids)if(!HasPendingControl(id))waiting++;
            return waiting;
        }
        public void EvaluateLowBatteryEco(WirelessDevice[] devices){
            if(disposed||devices==null||genericWorker==null)return;
            var pref=DeviceSettings.Current;var eco=pref.LowBatteryEco;
            if(eco==null||!eco.Enabled&&eco.SavedPollingHz.Count==0&&eco.SavedBacklightLevel.Count==0)return;
            bool changed=false;DateTime now=DateTime.UtcNow;
            foreach(var device in devices){
                if(!EcoReadingUsable(device))continue;
                bool savedBefore=eco.HasSaved(device.Id),requestedBefore=EcoRestoreRequested(device.Id,eco);
                if(!HasControlLease(device,savedBefore&&(requestedBefore||eco.AutoRestoreOnCharge)))continue;
                bool low=EcoLow(device,pref);if(!low)ecoGuard.ClearSuppression(device.Id);
                if(HasPendingControl(device.Id))continue;
                // Another program or a wake-up changed the value away from the eco value: never overwrite the user's new setting.
                if(eco.SavedPollingHz.ContainsKey(device.Id)&&device.Controls.CurrentPollingHz.HasValue&&device.Controls.CurrentPollingHz.Value!=LowBatteryEcoSettings.EcoPollingHz){eco.SavedPollingHz.Remove(device.Id);ForgetEcoState(device.Id,WirelessControls.SetPollingRate);ecoGuard.CoolDown(device.Id,WirelessControls.SetPollingRate,now);changed=true;}
                if(eco.SavedBacklightLevel.ContainsKey(device.Id)&&device.Controls.BacklightLevel.HasValue&&device.Controls.BacklightLevel.Value!=0){eco.SavedBacklightLevel.Remove(device.Id);ForgetEcoState(device.Id,WirelessControls.SetBacklight);ecoGuard.CoolDown(device.Id,WirelessControls.SetBacklight,now);changed=true;}
                bool saved=eco.HasSaved(device.Id),requested=EcoRestoreRequested(device.Id,eco);
                if(!saved)SetEcoRestoreRequested(device.Id,false);
                if(saved&&EcoRestoreDue(device,pref))changed|=QueueEcoRestore(device,eco,requested);
                else if(eco.Enabled&&low&&!ecoGuard.Suppressed(device.Id))changed|=QueueEcoApply(device,eco.DropHighPollingTo1000Hz&&!eco.SavedPollingHz.ContainsKey(device.Id),eco.TurnOffKeyboardBacklight&&!eco.SavedBacklightLevel.ContainsKey(device.Id),false);
            }
            if(changed){RunPendingControls();RefreshSmartControls();}
        }
        void ApplyWirelessRead(WirelessSnapshot snapshot,bool complete,bool physical){bool previous=applyingPhysicalSnapshot;applyingPhysicalSnapshot=physical;try{ApplyWireless(snapshot,complete);}finally{applyingPhysicalSnapshot=previous;}}
        WirelessDevice FindWirelessDpiDevice(string id){return Array.Find(WirelessDevices,delegate(WirelessDevice device){return device!=null&&device.Id==id;});}
        bool HasPendingWirelessDpi(string id){if(wirelessDpiInFlight!=null&&wirelessDpiInFlight.DeviceId==id)return true;foreach(var request in pendingWirelessDpi)if(request.DeviceId==id)return true;return false;}
        public bool CanSetWirelessDpi(string deviceId,string targetToken){
            if(!DeviceSettings.Current.DpiControlEnabled)return false;
            var device=FindWirelessDpiDevice(deviceId);
            return !disposed&&!clearingHistory&&!wirelessDpiNeedsReconcile&&!HasPendingWirelessDpi(deviceId)&&!WebYieldActive(deviceId)&&device!=null&&device.Dpi!=null&&device.Dpi.CanWrite(device,targetToken);
        }
        public bool CanEditWirelessDpiValue(string deviceId,string targetToken){
            if(!CanSetWirelessDpi(deviceId,targetToken))return false;
            var device=FindWirelessDpiDevice(deviceId);
            return device!=null&&device.Dpi!=null&&device.Dpi.CanEditCustomValue(device,targetToken);
        }
        public int? DesiredWirelessDpi(string deviceId,string targetToken){
            foreach(var request in pendingWirelessDpi)if(request.DeviceId==deviceId&&request.TargetToken==targetToken)return request.Dpi;
            return wirelessDpiInFlight!=null&&wirelessDpiInFlight.DeviceId==deviceId&&wirelessDpiInFlight.TargetToken==targetToken?(int?)wirelessDpiInFlight.Dpi:null;
        }
        public string WirelessDpiFailure(string deviceId,string targetToken){
            DpiFailureState failure;if(wirelessDpiFailures.TryGetValue(deviceId??"",out failure)&&failure.Token==targetToken&&WithinCooldown(DateTime.UtcNow,failure.At,15))return DpiFailureText(failure.Error);
            if(wirelessDpiNeedsReconcile)return "DPI状态待确认，正在重新读取。";
            var device=FindWirelessDpiDevice(deviceId);return device==null||device.Dpi==null?null:DpiFailureText(device.Dpi.Error);
        }
        static string DpiFailureText(string error){
            if(String.IsNullOrEmpty(error))return null;
            switch(error){
                case "current_changed":case "dpi_current_changed":return "DPI已被其他程序更改，请重新同步。";
                case "invalid_target":case "target_changed":case "stale_target":case "stale_snapshot":case "dpi_target_changed":case "dpi_receiver_changed":case "dpi_stale_target":case "dpi_invalid_target":case "dpi_request_cancelled":return "设备或接收器已改变，请重新同步。";
                case "unsupported":case "unsupported_dpi":case "invalid_dpi":case "dpi_invalid_value":case "dpi_unsupported_value":return "此设备不支持该DPI值。";
                case "dpi_out_of_range":return "输入的 DPI 超出设备支持范围。";
                case "dpi_device_readonly":return "设备板载配置已锁定（只读），无法直接修改 DPI 数值。";
                case "device_paused":return DeviceControlMessage("device_paused");
                case "control_budget_exceeded":return DeviceControlMessage("control_budget_exceeded");
                case "dpi_step_adjusted":return "已自动对齐至设备支持的最近 DPI 步进值。";
                case "offline":case "device_offline":case "device_missing":return "鼠标未连接或正在休眠。";
                case "timeout":case "write_timeout":case "outcome_unknown":return "DPI结果未确认，请先同步；未自动重试。";
                case "read_failed":case "write_failed":case "verify_failed":case "dpi_read_failed":case "dpi_readback_mismatch":case "dpi_readback_unconfirmed":return "DPI读写未能确认，请先同步。";
                default:return System.Text.RegularExpressions.Regex.IsMatch(error,@"^[a-z][a-z0-9_:-]*$")?"DPI控制暂不可用，请重新同步。":error;
            }
        }
        internal string WirelessDpiPresentationKey {get{
            var key=new StringBuilder(wirelessDpiNeedsReconcile?"blocked":"ready");
            foreach(var device in WirelessDevices)if(device.Dpi!=null)key.Append('|').Append(device.Id).Append(':').Append(DesiredWirelessDpi(device.Id,device.Dpi.TargetToken)).Append(':').Append(WirelessDpiFailure(device.Id,device.Dpi.TargetToken)).Append(':').Append(CanSetWirelessDpi(device.Id,device.Dpi.TargetToken));
            return key.ToString();
        }}
        public void SelectWirelessDpi(string deviceId,string targetToken,int dpi){QueueWirelessDpi(deviceId,targetToken,dpi,null);}
        internal void SelectWirelessDpi(string deviceId,string targetToken,int dpi,int? stageIndex){QueueWirelessDpi(deviceId,targetToken,dpi,stageIndex);}
        // The value names the slot unless two onboard slots share it. Only then is the index sent along: readers
        // without slot addressing refuse any index, and they never offer repeated values.
        internal static int? StageSlot(WirelessDpi dpi,int value,int? stageIndex){
            if(dpi==null||dpi.Stages==null||dpi.StageSource!="onboard"||!stageIndex.HasValue||stageIndex.Value<0||stageIndex.Value>=dpi.Stages.Length||dpi.Stages[stageIndex.Value]!=value)return null;
            return Array.IndexOf(dpi.Stages,value)!=Array.LastIndexOf(dpi.Stages,value)?stageIndex:null;
        }
        WirelessDpiRequest QueueWirelessDpi(string deviceId,string targetToken,int dpi,int? stageIndex){
            if(genericWorker==null||!genericWorker.Available||!CanSetWirelessDpi(deviceId,targetToken))return null;
            var device=FindWirelessDpiDevice(deviceId);
            if(device==null||device.Dpi==null||!WirelessDpi.ValidValue(dpi))return null;
            int? slot=StageSlot(device.Dpi,dpi,stageIndex);
            if(device.Dpi.Current==dpi&&(!slot.HasValue||slot==device.Dpi.ActiveStageIndex))return null;
            if(device.Dpi.HasStage(dpi)){
                var request=new WirelessDpiRequest(device.Id,targetToken,dpi,device.Dpi.Current.Value,device.Provider,device.Kind,wirelessDpiEpoch,"stage",slot);
                pendingWirelessDpi.Enqueue(request);
                wirelessDpiFailures.Remove(deviceId);RunPendingWirelessDpi();UpdateIcon();
                return request;
            }
            return device.Dpi.CanEditValue&&device.Dpi.IsInEditableRange(dpi)?QueueWirelessDpiEdit(deviceId,targetToken,dpi,null):null;
        }
        public void EditWirelessDpiValue(string deviceId,string targetToken,int dpi,int? stageIndex=null){QueueWirelessDpiEdit(deviceId,targetToken,dpi,stageIndex);}
        WirelessDpiRequest QueueWirelessDpiEdit(string deviceId,string targetToken,int dpi,int? stageIndex){
            if(genericWorker==null||!genericWorker.Available||!CanEditWirelessDpiValue(deviceId,targetToken))return null;
            var device=FindWirelessDpiDevice(deviceId);
            if(device==null||device.Dpi==null||!device.Dpi.Current.HasValue)return null;
            // Shortcut values are not slots: editing one sets the sensor value and has no slot to name.
            if(device.Dpi.StageSource!="onboard")stageIndex=null;
            if(stageIndex.HasValue&&(stageIndex.Value<0||stageIndex.Value>=device.Dpi.Stages.Length)){
                FailWirelessDpi(new WirelessDpiRequest(device.Id,targetToken,dpi,device.Dpi.Current.Value,device.Provider,device.Kind,wirelessDpiEpoch,"value",stageIndex),"dpi_target_changed");
                UpdateIcon();return null;
            }
            if(!device.Dpi.IsInEditableRange(dpi)){
                FailWirelessDpi(new WirelessDpiRequest(device.Id,targetToken,dpi,device.Dpi.Current.Value,device.Provider,device.Kind,wirelessDpiEpoch,"value",stageIndex),"dpi_out_of_range");
                UpdateIcon();
                return null;
            }
            var edit=new WirelessDpiRequest(device.Id,targetToken,device.Dpi.SnapToStep(dpi),device.Dpi.Current.Value,device.Provider,device.Kind,wirelessDpiEpoch,"value",stageIndex);
            pendingWirelessDpi.Enqueue(edit);
            wirelessDpiFailures.Remove(deviceId);RunPendingWirelessDpi();UpdateIcon();
            return edit;
        }
        void FailWirelessDpi(WirelessDpiRequest request,string error){wirelessDpiFailures[request.DeviceId]=new DpiFailureState {Token=request.TargetToken,Error=error,At=DateTime.UtcNow};}
        void BlockWirelessDpi(){
            Interlocked.Increment(ref wirelessDpiEpoch);wirelessDpiNeedsReconcile=true;pendingWirelessDpi.Clear();ClearPendingControls();
            foreach(var device in WirelessDevices)if(device!=null){GenericBatteryWorker.DisableDpi(device.Dpi);if(device.Controls!=null)device.Controls.DisableWrites();}
        }
        void ContinueWirelessQueue(){
            if(disposed||clearingHistory||genericBusy!=0)return;
            OpenPendingWebDriver();
            if(genericQueued){
                string target=genericQueuedTarget;
                bool hotplug=genericQueuedHotplug,manual=genericQueuedManual;
                genericQueued=false;genericQueuedTarget=null;genericQueuedHotplug=false;genericQueuedManual=false;
                if(hotplug&&target==null&&!manual)RequestWirelessHotplugSync();
                else QueueWirelessRead(true,target,null,false,manual);
            }
            else{
                ContinueSceneDpiRestore();
                RunPendingWirelessDpi();RunPendingControls();
                if(genericBusy==0&&genericQueuedBackground){genericQueuedBackground=false;RequestWirelessRead(false);}
                if(genericBusy==0)DrainActivityRefresh();
            }
        }
        void RunPendingWirelessDpi(){
            if(disposed||clearingHistory||genericBusy!=0||wirelessDpiNeedsReconcile||genericWorker==null)return;
            while(pendingWirelessDpi.Count>0){
                var request=pendingWirelessDpi.Dequeue();var device=FindWirelessDpiDevice(request.DeviceId);
                bool isValMode=request.Mode=="value";
                bool reqAllowed=request.Epoch==wirelessDpiEpoch&&device!=null&&device.Provider==request.Provider&&device.Kind==request.Kind&&device.Dpi!=null&&device.Dpi.CanWrite(device,request.TargetToken)&&device.Dpi.Current==request.ExpectedDpi&&(isValMode?(device.Dpi.CanEditValue&&device.Dpi.IsInEditableRange(request.Dpi)):device.Dpi.HasStage(request.Dpi))
                    &&(!request.StageIndex.HasValue||request.StageIndex.Value<device.Dpi.Stages.Length&&(isValMode||device.Dpi.Stages[request.StageIndex.Value]==request.Dpi));
                if(!reqAllowed){
                    FinishSceneDpi(request,false,null,null);
                    FailWirelessDpi(request,"设备或DPI状态已改变，请重新同步后选择。");continue;
                }
                wirelessDpiInFlight=request;genericBusy=1;genericTarget=request.DeviceId;
                ThreadPool.QueueUserWorkItem(delegate{
                    WirelessSnapshot snapshot;
                    try {snapshot=Thread.VolatileRead(ref wirelessDpiEpoch)==request.Epoch?genericWorker.SetDpi(request.DeviceId,request.TargetToken,request.Dpi,request.ExpectedDpi,request.Mode,request.StageIndex,delegate{return !disposed&&Thread.VolatileRead(ref wirelessDpiEpoch)==request.Epoch;}):new WirelessSnapshot {Error="读取组件已重置，DPI操作已取消。"};}
                    catch(Exception){snapshot=new WirelessSnapshot {Error="DPI控制结果未确认。",DpiResult=new WirelessDpiResult {DeviceId=request.DeviceId,TargetToken=request.TargetToken,RequestedDpi=request.Dpi,OutcomeUnknown=true,Error="DPI控制结果未确认。"}};}
                    if(disposed)return;
                    try{dispatch.BeginInvoke((MethodInvoker)delegate{
                        if(disposed)return;genericBusy=0;genericTarget=null;wirelessDpiInFlight=null;bool confirmed=false;
                        if(request.Epoch==wirelessDpiEpoch){
                            lastWirelessDpiResult=snapshot.DpiResult;
                            // A refused or unconfirmed write carries no device list: it says something about this
                            // mouse only and must not wipe the readings of every other device.
                            if(String.IsNullOrEmpty(snapshot.Error)||snapshot.DpiResult==null)ApplyWireless(snapshot,true);
                            bool stepAdjusted=snapshot.DpiResult!=null&&snapshot.DpiResult.Success&&!snapshot.DpiResult.OutcomeUnknown&&snapshot.DpiResult.Error=="dpi_step_adjusted";
                            if(snapshot.DpiResult==null||!snapshot.DpiResult.Success||snapshot.DpiResult.OutcomeUnknown||(!stepAdjusted&&!String.IsNullOrEmpty(snapshot.Error))){
                                string error=snapshot.DpiResult==null?snapshot.Error:snapshot.DpiResult.Error;FailWirelessDpi(request,String.IsNullOrEmpty(error)?"DPI操作未确认，请先同步。":error);
                                if(snapshot.DpiResult==null||snapshot.DpiResult.OutcomeUnknown){BlockWirelessDpi();genericQueued=true;genericQueuedTarget=null;}
                                else if(error!="dpi_device_readonly"&&error!="dpi_out_of_range"){
                                    var refused=FindWirelessDpiDevice(request.DeviceId);if(refused!=null)GenericBatteryWorker.DisableDpi(refused.Dpi);
                                    genericQueuedTarget=genericQueued&&genericQueuedTarget!=request.DeviceId?null:request.DeviceId;genericQueued=true;
                                }
                            }else {
                                confirmed=true;
                                wirelessDpiFailures.Remove(request.DeviceId);
                                if(stepAdjusted&&details!=null&&!details.IsDisposed)details.Notice("已对齐至 "+(snapshot.DpiResult.ConfirmedDpi??request.Dpi)+" DPI");
                            }
                        }else{BlockWirelessDpi();genericQueued=true;genericQueuedTarget=null;}
                        var written=confirmed?FindWirelessDpiDevice(request.DeviceId):null;
                        FinishSceneDpi(request,confirmed,confirmed?snapshot.DpiResult.ConfirmedDpi:null,written==null||written.Dpi==null?null:written.Dpi.ActiveStageIndex);
                        UpdateIcon();ContinueWirelessQueue();
                    });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("wireless_dpi","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("wireless_dpi","dispatch:"+ex.GetType().Name);}
                });
                return;
            }
        }
        static string FamilyErrorMessage(string code){
            if(code=="unknown_device")return "设备已断开，请重新连接后再试";
            if(code=="engine_not_ready")return "读取组件暂未就绪";
            if(code=="timeout")return "等待读取组件响应超时，请稍后重试";
            return "操作未完成，请稍后重试";
        }
        internal void RestartGenericForProbeFamilies(bool enabled,Action<bool,string> completed){
            if(disposed||probeToggleBusy)return;
            probeToggleBusy=true;
            if(details!=null&&!details.Disposing&&!details.IsDisposed)details.SyncDevices();
            ThreadPool.QueueUserWorkItem(delegate{
                bool ok=false;
                try{ok=genericWorker!=null&&genericWorker.Available&&genericWorker.RestartForProbeFamilies(enabled);}
                catch(Exception){ok=false;}
                if(disposed)return;
                try{dispatch.BeginInvoke((MethodInvoker)delegate{
                    if(disposed)return;
                    probeToggleBusy=false;
                    if(ok){
                        familyEpoch++;
                        GenericError=null;
                        UpdateIcon();
                        RequestWirelessRead(true);
                    }else{
                        GenericError="读取组件暂未就绪";
                        UpdateIcon();
                    }
                    if(completed!=null)completed(ok,ok?null:"已保存，读取组件暂未就绪");
                });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("probe_families","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("probe_families","dispatch:"+ex.GetType().Name);}
            });
        }
        internal void StopFamilyDevice(string deviceId,string displayName,Action<bool,string> completed){
            if(disposed||familyOpBusy)return;
            if(genericWorker==null||!genericWorker.Available){if(completed!=null)completed(false,FamilyErrorMessage("engine_not_ready"));return;}
            familyOpBusy=true;
            if(details!=null&&!details.Disposing&&!details.IsDisposed)details.SyncDevices();
            ThreadPool.QueueUserWorkItem(delegate{
                FamilyMemoryResult result;
                try{result=genericWorker.DisableFamilyDevice(deviceId);}
                catch(Exception){result=new FamilyMemoryResult {Ok=false,ErrorCode="engine_not_ready"};}
                if(disposed)return;
                try{dispatch.BeginInvoke((MethodInvoker)delegate{
                    if(disposed)return;
                    familyOpBusy=false;
                    if(!result.Ok||String.IsNullOrEmpty(result.MemoryKey)){
                        UpdateIcon();
                        if(completed!=null)completed(false,FamilyErrorMessage(result.ErrorCode));
                        return;
                    }
                    try{familyMemory.RecordDisable(result.FamilyMemoryJson,result.MemoryKey,displayName);}
                    catch(Exception){
                        if(genericWorker!=null)genericWorker.Reset();
                        UpdateIcon();
                        if(completed!=null)completed(false,"停读记录保存失败，请稍后重试");
                        return;
                    }
                    familyEpoch++;
                    WirelessDevices=Array.FindAll(WirelessDevices,delegate(WirelessDevice d){return d!=null&&d.Id!=deviceId;});
                    wirelessCache.Remove(deviceId);
                    wirelessDpiFailures.Remove(deviceId);
                    EnqueueWirelessCache(true);
                    UpdateIcon();
                    if(completed!=null)completed(true,"已停止读取");
                });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("family_stop","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("family_stop","dispatch:"+ex.GetType().Name);}
            });
        }
        internal void EnableFamilyDevice(string memoryKey,Action<bool,string,bool> completed){
            if(disposed||familyOpBusy)return;
            if(genericWorker==null||!genericWorker.Available){if(completed!=null)completed(false,FamilyErrorMessage("engine_not_ready"),false);return;}
            familyOpBusy=true;enablingMemoryKey=memoryKey;
            if(details!=null&&!details.Disposing&&!details.IsDisposed)details.SyncDevices();
            ThreadPool.QueueUserWorkItem(delegate{
                FamilyMemoryResult result;
                try{result=genericWorker.EnableFamilyDevice(memoryKey);}
                catch(Exception){result=new FamilyMemoryResult {Ok=false,ErrorCode="engine_not_ready"};}
                if(disposed)return;
                try{dispatch.BeginInvoke((MethodInvoker)delegate{
                    if(disposed)return;
                    familyOpBusy=false;enablingMemoryKey=null;
                    if(!result.Ok){
                        UpdateIcon();
                        if(completed!=null)completed(false,FamilyErrorMessage(result.ErrorCode),false);
                        return;
                    }
                    try{familyMemory.RecordEnable(result.FamilyMemoryJson,memoryKey);}
                    catch(Exception){
                        if(genericWorker!=null)genericWorker.Reset();
                        UpdateIcon();
                        if(completed!=null)completed(false,"停读记录保存失败，请稍后重试",false);
                        return;
                    }
                    familyEpoch++;
                    UpdateIcon();
                    if(completed!=null)completed(true,"已恢复，下一轮读取时生效",familyMemory.StoppedCount==0);
                });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("family_enable","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("family_enable","dispatch:"+ex.GetType().Name);}
            });
        }
        void RequestWirelessHotplugSync() {
            if(disposed||systemShuttingDown||SystemShutdown.IsShuttingDown||genericWorker==null)return;
            if(FullscreenPaused())return;
            if(clearingHistory){genericQueued=true;genericQueuedHotplug=true;genericQueuedTarget=null;return;}
            if(!genericWorker.Available){GenericError="请使用完整发行包以启用通用设备识别。";return;}
            if(genericBusy!=0){genericQueued=true;genericQueuedHotplug=true;genericQueuedTarget=null;return;}
            genericBusy=1;genericQueuedBackground=false;genericChecked=DateTime.UtcNow;genericTarget=null;genericPhysicalTarget=null;int epoch=historyGeneration;int currentFamilyEpoch=familyEpoch;bool parkEmptyReaders=!panelOpen;
            ThreadPool.QueueUserWorkItem(delegate {
                WirelessSnapshot snapshot;
                try {
                    snapshot=genericWorker.HotplugSync(delegate(WirelessSnapshot partial){if(disposed)return;try{dispatch.BeginInvoke((MethodInvoker)delegate{if(!disposed&&epoch==historyGeneration&&currentFamilyEpoch==familyEpoch)ApplyWirelessRead(partial,false,false);});}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("wireless_hotplug","partial_dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("wireless_hotplug","partial_dispatch:"+ex.GetType().Name);}},parkEmptyReaders);
                } catch(Exception ex) {
                    SafeDiagnostic.Transition("wireless_hotplug","sync:"+ex.GetType().Name);
                    snapshot=new WirelessSnapshot {Error="通用设备读取失败："+SafeDiagnostic.Clean(ex.Message)};
                }
                if(snapshot==null)snapshot=new WirelessSnapshot {Error="通用设备读取未返回结果。"};
                if(disposed)return;
                try{dispatch.BeginInvoke((MethodInvoker)delegate {
                    if(disposed)return;genericBusy=0;genericTarget=null;genericPhysicalTarget=null;genericFullCompleted=DateTime.UtcNow;
                    if(epoch==historyGeneration&&currentFamilyEpoch==familyEpoch)ApplyWirelessRead(snapshot,true,false);
                    int settleMs=WirelessSettleDelayMs(snapshot);
                    if(settleMs>0){settleRepoll.Stop();settleRepoll.Interval=settleMs;settleRepoll.Start();}
                    UpdateIcon();ContinueWirelessQueue();
                });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("wireless_hotplug","complete_dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("wireless_hotplug","complete_dispatch:"+ex.GetType().Name);}
            });
        }
        // #4244: bounded PMIC settle delay from a hotplug snapshot; 0 = no re-poll.
        internal static int WirelessSettleDelayMs(WirelessSnapshot snapshot){
            if(snapshot==null||snapshot.SettleRepollMs<=0)return 0;
            return Math.Max(500,Math.Min(10000,snapshot.SettleRepollMs));
        }
        void RequestWirelessRead(bool force,string deviceId=null,string physicalId=null,bool settle=false) {
            QueueWirelessRead(force,deviceId,physicalId,settle,false);
        }
        void QueueWirelessRead(bool force,string deviceId,string physicalId,bool settle,bool manualRead) {
            if(disposed||systemShuttingDown||SystemShutdown.IsShuttingDown||genericWorker==null)return;
            if(FullscreenPaused()&&!manualRead){
                if(physicalId!=null&&genericActivityInFlight!=null){
                    activityRefresh.MergePendingIntoFullPoll(genericActivityInFlight);
                    genericActivityInFlight=null;
                }
                return;
            }
            if(clearingHistory){genericQueued=true;genericQueuedTarget=null;genericQueuedManual|=manualRead;return;}
            if(!genericWorker.Available){GenericError="请使用完整发行包以启用通用设备识别。";return;}
            bool fullPoll=deviceId==null&&physicalId==null;
            if(genericBusy!=0){
                if(force){genericQueuedManual|=manualRead;genericQueuedTarget=genericQueued&&genericQueuedTarget!=deviceId?null:deviceId;genericQueued=true;}
                else if(fullPoll&&(genericTarget!=null||genericPhysicalTarget!=null||wirelessDpiInFlight!=null)){genericQueuedBackground=true;}
                return;
            }
            bool fastWatch=IsFastOfflineHeadsetWatchActive();
            double minWirelessInterval=panelOpen?7.5:(fastWatch?Math.Max(5.0,Math.Min(DeviceSettings.Current.BackgroundSeconds,12)-2.0):Math.Max(5.0,DeviceSettings.Current.BackgroundSeconds-5.0));
            DateTime cooldownRef=panelOpen?(genericFullCompleted!=DateTime.MinValue?genericFullCompleted:genericChecked):genericChecked;
            if(!force&&!settle&&WithinCooldown(DateTime.UtcNow,cooldownRef,minWirelessInterval))return;
            SyncKeyboardActivityClock();
            string[] skipIdle=(!force&&!settle&&!panelOpen&&fullPoll)
                ?CollectIdleKeyboardPhysicalIds(WirelessDevices,delegate(string pid){return LastActiveInputUtc(pid,"keyboard");},lastAnyKeyboardInputUtc,activityClock())
                :null;
            if(fullPoll) {
                genericQueuedBackground=false;
                genericChecked=DateTime.UtcNow;
                idleSkippedKeyboardPhysicalIds.Clear();
                if(skipIdle!=null&&skipIdle.Length>0){
                    for(int i=0;i<skipIdle.Length;i++)if(!String.IsNullOrEmpty(skipIdle[i]))idleSkippedKeyboardPhysicalIds.Add(skipIdle[i]);
                    idleSkippedStampUtc=activityClock();
                }else{
                    idleSkippedStampUtc=DateTime.MinValue;
                }
            }else if(!String.IsNullOrEmpty(physicalId)){
                idleSkippedKeyboardPhysicalIds.Remove(physicalId);
            }
            genericBusy=1;genericTarget=deviceId;genericPhysicalTarget=physicalId;int epoch=historyGeneration;int currentFamilyEpoch=familyEpoch;bool parkEmptyReaders=!panelOpen;var activity=genericActivityInFlight;
            ThreadPool.QueueUserWorkItem(delegate {
                WirelessSnapshot snapshot;
                try {
                    snapshot=genericWorker.Poll(force,deviceId,delegate(WirelessSnapshot partial){if(disposed)return;try{dispatch.BeginInvoke((MethodInvoker)delegate{if(!disposed&&epoch==historyGeneration&&currentFamilyEpoch==familyEpoch)ApplyWirelessRead(partial,false,physicalId!=null);});}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("wireless_read","partial_dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("wireless_read","partial_dispatch:"+ex.GetType().Name);}},parkEmptyReaders,physicalId,skipIdle,manualRead);
                } catch(Exception ex) {
                    SafeDiagnostic.Transition("wireless_read","poll:"+ex.GetType().Name);
                    snapshot=new WirelessSnapshot {Error="通用设备读取失败："+SafeDiagnostic.Clean(ex.Message)};
                }
                if(snapshot==null)snapshot=new WirelessSnapshot {Error="通用设备读取未返回结果。"};
                if(disposed)return;
                try{dispatch.BeginInvoke((MethodInvoker)delegate {
                    if(disposed)return;genericBusy=0;genericTarget=null;genericPhysicalTarget=null;
                    if(fullPoll)genericFullCompleted=DateTime.UtcNow;
                    if(epoch==historyGeneration&&currentFamilyEpoch==familyEpoch)ApplyWirelessRead(snapshot,true,physicalId!=null);
                    if(activity!=null){genericActivityInFlight=null;activityRefresh.Complete(activity,FreshActivitySource(activity.PhysicalId,false),epoch==historyGeneration&&currentFamilyEpoch==familyEpoch&&HealthyPhysicalWithoutMouse(snapshot,activity.PhysicalId),activityClock());}
                    UpdateIcon();ContinueWirelessQueue();
                });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("wireless_read","complete_dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("wireless_read","complete_dispatch:"+ex.GetType().Name);}
            });
        }
        void ApplyWireless(WirelessSnapshot snapshot,bool complete){
            if(clearingHistory||snapshot==null)return;
            if(String.IsNullOrEmpty(snapshot.Error)){
                if(snapshot.Generation>0&&snapshot.Generation!=wirelessDpiGeneration){wirelessDpiGeneration=snapshot.Generation;Interlocked.Increment(ref wirelessDpiEpoch);pendingWirelessDpi.Clear();ClearPendingControls();wirelessDpiFailures.Clear();}
                if(complete&&snapshot.DpiResult==null&&snapshot.ControlResult==null)wirelessDpiNeedsReconcile=false;
                GenericReady=true;GenericError=null;
                WirelessDevices=Array.FindAll(snapshot.Devices??new WirelessDevice[0],delegate(WirelessDevice d){return d!=null;});
                GenericHealth=Array.FindAll(snapshot.Health??new ReaderHealth[0],delegate(ReaderHealth h){return h!=null;});
                GenericFailureCount=0;GenericIdleCount=0;
                if(snapshot.Unadapted!=null)unadaptedDevices=snapshot.Unadapted;
                if(snapshot.Suppressed!=null)suppressedDevices=snapshot.Suppressed;
                var presentIds=complete&&!applyingPhysicalSnapshot?new HashSet<string>(StringComparer.Ordinal):null;
                foreach(var device in WirelessDevices){
                    if(device==null)continue;
                    if(presentIds!=null&&!String.IsNullOrEmpty(device.Id))presentIds.Add(device.Id);
                    if(device.Kind=="mouse"||device.Kind=="keyboard")activityRefresh.ObserveMouse(device.PhysicalId);
                    if(device.Fresh&&device.Online&&device.Percent.HasValue&&device.SourceQuality!="cached"&&device.SourceQuality!="system_property"&&!String.IsNullOrEmpty(device.Id))sessionConfirmedDevices.Add(device.Id);
                    else if(device.ConnectionState=="disconnected"&&!String.IsNullOrEmpty(device.Id))sessionConfirmedDevices.Remove(device.Id);
                }
                if(presentIds!=null&&sessionConfirmedDevices.Count>0){
                    sessionConfirmedDevices.RemoveWhere(delegate(string id){return !presentIds.Contains(id);});
                }
                foreach (var health in GenericHealth) {
                    if (health == null) continue;
                    if (health.State == "unavailable" && health.Reason == "no_measurement") {
                        bool hasDevice = health.DeviceCount > 0 || Array.Exists(WirelessDevices, device =>
                            device != null && device.Provider == health.Provider &&
                            (health.Scope != "device" ||
                                (!String.IsNullOrEmpty(health.PhysicalId) && device.PhysicalId == health.PhysicalId)));
                        if (hasDevice) GenericIdleCount++;
                        continue;
                    }
                    if (health.State == "error" || health.State == "timeout" ||
                        health.State == "unavailable" || health.State == "backoff") GenericFailureCount++;
                }
                GenericFailureCount=Math.Max(GenericFailureCount,(snapshot.Errors??new string[0]).Length);GenericHealthSummary=GenericFailureCount>0?"部分读取暂不可用（"+GenericFailureCount+"项）":null;
                GenericIdleSummary=GenericIdleCount>0&&GenericFailureCount==0?GenericIdleCount+" 台设备暂未取得读数":null;
                var pref=DeviceSettings.Current;
                DateTime nowUtc=DateTime.UtcNow;
                foreach(var device in WirelessDevices){
                    if(device==null||String.IsNullOrEmpty(device.Id))continue;
                    WirelessDevice cached;
                    // A legacy PID-only key cannot prove which physical device
                    // produced a historical reading, even if only one is here now.
                    if(pref.RememberReadings&&!device.Percent.HasValue&&wirelessCache.TryGetValue(device.Id,out cached)&&cached!=null&&device.SameCacheIdentity(cached)){
                        if(IsFreshCachedWirelessAge(nowUtc,cached.ConfirmedTime)){device.Percent=cached.Percent;device.ConfirmedAtUtc=cached.ConfirmedAtUtc;device.Fresh=false;device.Approximate=cached.Approximate;device.Unconfirmed=cached.Unconfirmed;device.Charging=null;device.SourceQuality="cached";}
                    }
                    if(device.Percent.HasValue)wirelessCache[device.Id]=device.BatteryCacheCopy();
                }
                foreach(string key in new List<string>(wirelessCache.Keys)){var c=wirelessCache[key];if(c==null||!IsFreshCachedWirelessAge(nowUtc,c.ConfirmedTime))wirelessCache.Remove(key);}
                if(pref.RememberReadings&&pref.KeepOfflineDevicesVisible&&wirelessCache.Count>0){
                    var liveIds=new HashSet<string>(StringComparer.Ordinal);
                    for(int wi=0;wi<WirelessDevices.Length;wi++){if(WirelessDevices[wi]!=null&&!String.IsNullOrEmpty(WirelessDevices[wi].Id))liveIds.Add(WirelessDevices[wi].Id);}
                    var offlineCached=new List<WirelessDevice>();
                    foreach(var kv in wirelessCache){
                        if(kv.Value==null||liveIds.Contains(kv.Key))continue;
                        var offCopy=kv.Value.BatteryCacheCopy();
                        offCopy.Online=false;offCopy.Fresh=false;offCopy.Charging=null;offCopy.SourceQuality="cached";offCopy.ConnectionState="offline";
                        offlineCached.Add(offCopy);
                    }
                    if(offlineCached.Count>0){
                        var merged=new List<WirelessDevice>(WirelessDevices.Length+offlineCached.Count);
                        merged.AddRange(WirelessDevices);
                        merged.AddRange(offlineCached);
                        WirelessDevices=merged.ToArray();
                    }
                }
                if(complete)EnqueueWirelessCache(false);
                if(complete&&snapshot.FamilyMemoryJson!=null)familyMemory.MergeFromSnapshot(snapshot.FamilyMemoryJson);
                if(!applyingPhysicalSnapshot){bool previous=NativeMousePresent;if(snapshot.NativeMousePresent.HasValue)NativeMousePresent=snapshot.NativeMousePresent.Value;if(NativeMousePresent&&!previous)RequestRead(true,false);}
                if(complete){completedWirelessReads++;if(!NativeMousePresent)lastSyncUtc=DateTime.UtcNow;}
            }else{GenericError=snapshot.Error;GenericHealthSummary="读取组件暂不可用";GenericIdleSummary=null;GenericIdleCount=0;sessionConfirmedDevices.Clear();BlockWirelessDpi();foreach(var device in WirelessDevices){if(device==null)continue;device.Fresh=false;device.Charging=null;}}
            UpdateReaderFailureGroup(snapshot,complete);
            if(complete){string state=GenericError??GenericHealthSummary??"ready";ThreadPool.QueueUserWorkItem(delegate{SafeDiagnostic.Transition("device_readers",state);});}
            UpdateIcon();
            if(complete&&!applyingPhysicalSnapshot&&!clearingHistory){
                initialWirelessSnapshotSeen=true;
            }
            if(complete&&String.IsNullOrEmpty(snapshot.Error)&&!applyingPhysicalSnapshot&&!clearingHistory){
                TrackKnownAdaptedDevices();
                EvaluateHeadsetAutoSwitch();
                if(snapshot.ControlResult==null&&snapshot.DpiResult==null)EvaluateLowBatteryEco(WirelessDevices);
                int desiredMs=DesiredRefreshIntervalMs();
                if(!disposed&&refresh.Interval!=desiredMs)refresh.Interval=desiredMs;
            }
        }
        internal void ResetHeadsetAutoSwitchBaseline(){
            pendingAutoAudioTarget=null;
            pendingAutoAudioAtUtc=DateTime.MinValue;
            headsetAutoSwitch.Reset(IsHeadsetConnectedForAutoSwitch());
        }
        internal static readonly HashSet<string> WirelessHeadsetProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "zhuaudio", "atk_headset", "mchose_headset", "hyperx_cloud3", "hyperx_cloud_flight",
            "hyperx_flight2", "hyperx_flight_s", "hyperx_stinger_core", "hecate_g5max",
            "darkrim_headset", "barracuda_x", "dareu_headset", "ikf_headset", "edifier_audio",
            "sony_inzone", "sony_inzone_h9", "razer_kraken_v3pro", "vgn_siren_v2",
            "moondrop", "asus_headset", "vgn_zhou",
            // #4701: additional registered headset/earbuds readers.
            "astro", "atk_mercury", "atk_n9_serial", "audeze", "barracuda",
            "blackshark_joybuds_ble", "dareu_hs", "hyperx", "hyperx_alpha2",
            "hyperx_cloud3s", "jbl", "logitech_centurion", "logitech_f2",
            "mchose_v9pro2", "misiom_scorpio", "steelseries_elite", "airpods_ble",
            // #4241 / #4701: readers that serve headsets AND mice/keyboards (see MixedKindHeadsetProviders).
            "families", "logitech", "razer", "steelseries", "corsair", "driver_queries"
        };
        // These providers also read mice/keyboards, so their receiver health only stands for a
        // headset when that receiver was seen carrying one; otherwise a sleeping mouse receiver
        // would hide a real USB headset from the fallback below.
        internal static readonly HashSet<string> MixedKindHeadsetProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "families", "logitech", "razer", "steelseries", "corsair", "driver_queries"
        };
        static bool IsWirelessHeadsetProviderHealth(ReaderHealth h, ICollection<string> knownHeadsetPhysicalIds) {
            if (h == null) return false;
            string provider = (h.Provider ?? "").Trim();
            if (!String.IsNullOrEmpty(provider) && WirelessHeadsetProviders.Contains(provider)) {
                if (!MixedKindHeadsetProviders.Contains(provider)) return true;
                if (!String.IsNullOrEmpty(h.PhysicalId) && knownHeadsetPhysicalIds != null && knownHeadsetPhysicalIds.Contains(h.PhysicalId)) return true;
            }
            string err = h.ErrorCode ?? "";
            return err.IndexOf("headset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                err.IndexOf("ZG4", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        // Reader states that prove the receiver is NOT carrying a reachable headset right now
        // (as opposed to ok / no receiver / no matching model).
        static bool IsOfflineReaderState(string state) {
            return String.Equals(state, "unavailable", StringComparison.OrdinalIgnoreCase)
                || String.Equals(state, "error", StringComparison.OrdinalIgnoreCase)
                || String.Equals(state, "timeout", StringComparison.OrdinalIgnoreCase)
                || String.Equals(state, "backoff", StringComparison.OrdinalIgnoreCase)
                || String.Equals(state, "deferred", StringComparison.OrdinalIgnoreCase);
        }
        internal static bool IsTrackedHeadsetConnected(
            HeadsetReading headset,
            DateTime nowUtc,
            WirelessDevice[] wirelessDevices,
            ReaderHealth[] genericHealth,
            AudioReading audio) {
            return IsTrackedHeadsetConnected(headset, nowUtc, wirelessDevices, genericHealth, audio, null);
        }
        internal static bool IsTrackedHeadsetConnected(
            HeadsetReading headset,
            DateTime nowUtc,
            WirelessDevice[] wirelessDevices,
            ReaderHealth[] genericHealth,
            AudioReading audio,
            ICollection<string> knownHeadsetPhysicalIds) {
            bool hasTrackedWirelessHeadset = false;
            bool wirelessHeadsetOnline = false;
            if (headset != null && headset.ReceiverPresent) {
                hasTrackedWirelessHeadset = true;
                var hv = UiState.Headset(headset, nowUtc);
                if (hv != null && hv.Fresh) wirelessHeadsetOnline = true;
            }
            if (wirelessDevices != null) {
                for (int i = 0; i < wirelessDevices.Length; i++) {
                    var d = wirelessDevices[i];
                    if (d == null || !String.Equals(d.Kind, "headset", StringComparison.OrdinalIgnoreCase)) continue;
                    hasTrackedWirelessHeadset = true;
                    if (d.Online && (d.Fresh || String.Equals(d.ConnectionState, "connected", StringComparison.OrdinalIgnoreCase))) {
                        wirelessHeadsetOnline = true;
                    }
                }
            }
            if (!hasTrackedWirelessHeadset && genericHealth != null) {
                for (int i = 0; i < genericHealth.Length; i++) {
                    var h = genericHealth[i];
                    // #4241: an offline 2.4G headset's receiver reports deviceCount=0 (no card), so the
                    // old `DeviceCount <= 0` skip let the always-present dongle endpoint
                    // (audio.HeadsetAvailable) masquerade as "headset connected".
                    if (h == null || !IsOfflineReaderState(h.State)) continue;
                    if (IsWirelessHeadsetProviderHealth(h, knownHeadsetPhysicalIds)) {
                        hasTrackedWirelessHeadset = true;
                        break;
                    }
                }
            }
            if (hasTrackedWirelessHeadset) return wirelessHeadsetOnline;
            return audio != null && audio.HeadsetAvailable && !String.IsNullOrEmpty(audio.HeadsetId);
        }
        readonly HashSet<string> headsetPhysicalIds=new HashSet<string>(StringComparer.Ordinal);
        // Opt-in: switch to a wireless headset that is already connected when the app starts.
        // Off by default (the silent startup baseline never hijacks audio). Persistence lives in
        // DeviceSettings (Wave 2); the policy and this hook are ready.
        internal bool AutoSwitchConnectedHeadsetAtStartup{get{return headsetAutoSwitch.SwitchConnectedAtStartup;}set{headsetAutoSwitch.SwitchConnectedAtStartup=value;}}
        bool IsHeadsetConnectedForAutoSwitch(){
            var devices=WirelessDevices;
            if(devices!=null){
                for(int i=0;i<devices.Length;i++){
                    var d=devices[i];
                    if(d!=null&&String.Equals(d.Kind,"headset",StringComparison.OrdinalIgnoreCase)&&!String.IsNullOrEmpty(d.PhysicalId)&&headsetPhysicalIds.Count<64)headsetPhysicalIds.Add(d.PhysicalId);
                }
            }
            return IsTrackedHeadsetConnected(Headset, activityClock(), WirelessDevices, GenericHealth, Audio, headsetPhysicalIds);
        }
        bool HasTrackedOfflineWirelessHeadset(){
            if(IsHeadsetConnectedForAutoSwitch())return false;
            if(headsetPhysicalIds.Count>0||(Headset!=null&&Headset.ReceiverPresent))return true;
            if(GenericHealth!=null){
                for(int i=0;i<GenericHealth.Length;i++){
                    var h=GenericHealth[i];
                    if(h!=null&&IsOfflineReaderState(h.State)&&IsWirelessHeadsetProviderHealth(h,headsetPhysicalIds))return true;
                }
            }
            return false;
        }
        bool IsFastOfflineHeadsetWatchActive(){
            var pref=DeviceSettings.Current;
            if(panelOpen||sessionLocked||displayOff||pref==null)return false;
            if(AudioBindings.NormalizeAutoSwitchHeadsetAudio(pref.AutoSwitchHeadsetAudio)=="off")return false;
            if(pref.PausePollingInFullscreen&&IsFullscreenBusy!=null&&IsFullscreenBusy())return false;
            return HasTrackedOfflineWirelessHeadset();
        }
        int DesiredRefreshIntervalMs(){
            if(sessionLocked)return Math.Max(300000,DeviceSettings.Current.BackgroundSeconds*1000);
            int secs=IsFastOfflineHeadsetWatchActive()?Math.Min(DeviceSettings.Current.BackgroundSeconds,12):DeviceSettings.Current.BackgroundSeconds;
            return Math.Max(1000,secs*1000);
        }
        void EvaluateHeadsetAutoSwitch(){
            if(disposed||systemShuttingDown||sessionLocked||clearingHistory||writeOutput==null)return;
            if(genericWorker!=null&&genericWorker.Available&&!initialWirelessSnapshotSeen)return;
            var pref=DeviceSettings.Current;
            string mode=pref==null?"off":AudioBindings.NormalizeAutoSwitchHeadsetAudio(pref.AutoSwitchHeadsetAudio);
            bool connected=IsHeadsetConnectedForAutoSwitch();
            bool audioReady=Audio!=null&&!audioNeedsReconcile;
            bool spkAvail=audioReady&&Audio.SpeakerAvailable&&!String.IsNullOrEmpty(Audio.SpeakerId);
            bool hstAvail=audioReady&&Audio.HeadsetAvailable&&!String.IsNullOrEmpty(Audio.HeadsetId);
            bool sameEp=spkAvail&&hstAvail&&AudioControl.SameId(Audio.SpeakerId,Audio.HeadsetId);
            string currentOut=pendingAudioOutput??audioTargetInFlight??(Audio==null?null:Audio.ActiveOutput);
            bool userBusy=pendingAudioOutput!=null||audioTargetInFlight!=null||pendingAudioHotkeyId!=0;
            bool endpointMissingForConnect;
            string target=headsetAutoSwitch.Evaluate(mode,connected,audioReady,hstAvail,spkAvail,sameEp,currentOut,userBusy,DateTime.UtcNow,out endpointMissingForConnect);
            if(endpointMissingForConnect&&mode!="off"){
                pendingAutoAudioTarget="headset";
                pendingAutoAudioAtUtc=DateTime.UtcNow;
                if(!WithinCooldown(DateTime.UtcNow,lastAutoAudioRefreshKickUtc,10.0)){
                    lastAutoAudioRefreshKickUtc=DateTime.UtcNow;
                    RequestAudioRead(true);
                }
                return;
            }
            if(!String.IsNullOrEmpty(target)){
                pendingAutoAudioTarget=null;
                SafeDiagnostic.Transition("audio_autoswitch",target);
                SelectAudioOutput(target);
            }
        }
        void TrackKnownAdaptedDevices(){
            if(disposed||WirelessDevices==null)return;
            var pref=DeviceSettings.Current;
            if(pref==null)return;
            var known=pref.KnownAdaptedDeviceIds??new List<string>();
            for(int i=0;i<known.Count;i++){
                if(!String.IsNullOrEmpty(known[i]))knownAdaptedRuntime.Add(known[i]);
            }
            var newlyAdapted=new List<WirelessDevice>();
            foreach(var device in WirelessDevices){
                if(device==null||String.IsNullOrEmpty(device.Id))continue;
                if(!device.Online||!device.Percent.HasValue||device.SourceQuality=="cached")continue;
                if(knownAdaptedRuntime.Add(device.Id))newlyAdapted.Add(device);
            }
            bool silentSeed=false;
            if(!knownAdaptedSeeded){
                if(known.Count==0){
                    // Do not lock in an empty baseline before any adapted device has reported on startup.
                    if(newlyAdapted.Count==0)return;
                    silentSeed=true;
                }
                knownAdaptedSeeded=true;
            }
            if(newlyAdapted.Count==0)return;
            if(saveConfiguration==(Action<AudioBindings>)DeviceSettings.SaveConfiguration){
                var next=pref.Clone();
                if(next.KnownAdaptedDeviceIds==null)next.KnownAdaptedDeviceIds=new List<string>();
                foreach(var dev in newlyAdapted){
                    if(!next.KnownAdaptedDeviceIds.Contains(dev.Id))next.KnownAdaptedDeviceIds.Add(dev.Id);
                }
                try{DeviceSettings.SaveConfigurationIfLoaded(next);}
                catch(Exception ex){SafeDiagnostic.Transition("known_adapted_devices","save_failed:"+ex.GetType().Name);}
            }
            if(silentSeed)return;
            foreach(var dev in newlyAdapted){
                if(taskbarOverlay!=null)taskbarOverlay.NotifyFirstAdapted(dev.Id);
                if(desktopWidget!=null)desktopWidget.NotifyFirstAdapted(dev.Id);
                if(localApi!=null)localApi.NotifyFirstAdapted(dev.Id,dev.Name,dev.Kind,dev.Percent);
            }
        }
        public bool IsDeviceRefreshing(string id){if(genericBusy==0)return false;if(genericPhysicalTarget!=null){var device=FindWirelessDpiDevice(id);return device!=null&&device.PhysicalId==genericPhysicalTarget;}return genericTarget==null||genericTarget==id;}
        public void ClearReadingHistory(){
            double clearWindow=UiState.FreshWindowSeconds();
            if(clearingHistory)return;clearingHistory=true;Interlocked.Increment(ref historyGeneration);BlockWirelessDpi();wirelessCache.Clear();lastWirelessCacheSignature=null;lastWirelessCacheWriteUtc=DateTime.MinValue;lastNativeCacheSignature=null;lastNativeCacheWriteUtc=DateTime.MinValue;batteryHistory.Clear();dailySummary.Clear();nativeChargeSpikeGuard.Reset();notifier.ClearTransient();sessionConfirmedDevices.Clear();activeInputUtc.Clear();nativeMouseInputUtc=DateTime.MinValue;lastAnyKeyboardInputUtc=DateTime.MinValue;if(Current==null||!UiState.Recent(Current.TimestampUtc,DateTime.UtcNow,clearWindow)){Current=null;LastGood=null;}else LastGood=Current;lastKnownHeadset=null;
            foreach(var device in WirelessDevices)if(!device.Fresh){device.Percent=null;device.ConfirmedAtUtc=null;device.Charging=null;device.SourceQuality="unknown";}
            if(Headset!=null&&!UiState.Recent(Headset.BatteryTimestampUtc,DateTime.UtcNow,clearWindow))Headset.Percent=null;
            ThreadPool.QueueUserWorkItem(delegate{bool ok=fileWriter.Flush(5000);if(ok)foreach(string path in new[]{Path.Combine(DeviceSettings.DataDirectory,"readings-cache.json"),wirelessCachePath,batteryHistoryPath,dailySummaryPath}){try{fileWriter.Forget(path);if(File.Exists(path))File.Delete(path);}catch(IOException){ok=false;}catch(UnauthorizedAccessException){ok=false;}catch(InvalidOperationException){ok=false;}}
                if(genericWorker!=null)genericWorker.Reset();if(!disposed)try{dispatch.BeginInvoke((MethodInvoker)delegate{if(disposed)return;clearingHistory=false;genericQueued=false;genericQueuedHotplug=false;genericQueuedManual=false;genericQueuedBackground=false;genericQueuedTarget=null;if(details!=null&&!details.Disposing&&!details.IsDisposed)details.Notice(ok?"历史读数已清除":"本地缓存仍被占用，请稍后重试");RefreshBattery(false);});}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("clear_history","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("clear_history","dispatch:"+ex.GetType().Name);}});UpdateIcon();
        }
        public string DiagnosticSummary() {
            var now=DateTime.UtcNow;var mouse=UiState.Mouse(Current,LastGood,now,nativeMouseInputUtc);var headset=UiState.Headset(Headset,now);
            var wMouse=!NativeMousePresent&&Current==null&&LastGood==null?PrimaryWirelessMouse():null;
            string mouseSummary=wMouse!=null?ViewWirelessDevice(wMouse,now).Tooltip:(!NativeMousePresent&&Current==null&&LastGood==null&&GenericReady?"未检测到原生鼠标":mouse.Tooltip);
            bool nativeHeadsetShown=ShowHeadset(Headset,Audio);
            var wHeadset=!nativeHeadsetShown&&(Headset==null||!Headset.ReceiverPresent)?PrimaryWirelessHeadset():null;
            string headsetSummary=wHeadset!=null?ViewWirelessDevice(wHeadset,now).Tooltip:headset.Tooltip;
            bool headsetConnected=nativeHeadsetShown||(wHeadset!=null&&wHeadset.Online&&wHeadset.ConnectionState=="connected");
            string startupWarn=StartupDiagnostics.DescribeWarning();
            var text="MyFinder Device Battery "+AppRuntime.Version+"\r\nWindows "+WindowsVersion.Read()+"\r\n诊断写入："+StorageHealthText+"\r\n鼠标："+mouseSummary+"\r\n耳机："+headsetSummary+
                "\r\n耳机无线："+(headsetConnected?"已确认连接":"未确认连接")+"\r\n音源："+(Audio==null?"未确认":Audio.ActiveOutput)+
                "\r\n鼠标DPI控制："+(DeviceSettings.Current.DpiControlEnabled?"已开启":"已关闭")+
                "\r\n后台间隔："+DeviceSettings.Current.BackgroundSeconds+"秒\r\n自启："+PopupPages.StartupState()+(String.IsNullOrEmpty(startupWarn)?"":"（"+startupWarn+"）");
            text+="\r\n软件更新："+UpdateStatus;if(!String.IsNullOrEmpty(UpdateFailure))text+="\r\n上次更新失败："+UpdateFailure;
            text+="\r\n"+DevicePackDiagnostic;
            text+="\r\n"+FeedbackReplies.Store.Diagnostic;
            if(!String.IsNullOrEmpty(ErrorMessage)&&(NativeMousePresent||Current!=null||LastGood!=null||ErrorMessage!="Not yet read"))text+="\r\n鼠标读取："+SafeDiagnostic.Clean(ErrorMessage);
            if(!String.IsNullOrEmpty(DpiError))text+="\r\nDPI读取："+SafeDiagnostic.Clean(DpiError);
            foreach(var device in WirelessDevices)text+="\r\n"+device.Kind+"："+ViewWirelessDevice(device,now).Tooltip+(device.ModelSource=="pack"?" | 来自数据包，待验证":"");
            text+="\r\n通用读取："+(GenericReady?"已就绪":GenericScanning?"识别中":"尚未就绪")+"\r\n读取健康："+(GenericError??GenericHealthSummary??GenericIdleSummary??"正常");foreach(var item in GenericHealth)if(item.State!="ok"&&item.State!="no_devices")text+="\r\n"+item.Provider+"："+item.State+" / "+item.ErrorCode;
            if((DeviceSettings.Current.TaskbarOverlay!=null&&DeviceSettings.Current.TaskbarOverlay.Enabled)||TaskbarOverlayStatusCode!="disabled")text+="\r\n任务栏浮层："+TaskbarOverlayDiagnostic; // hygiene:allow-cjk
            text+="\r\n未取得电量的设备（可能未适配，也可能正在休眠）";
            if(unadaptedDevices.Length==0)text+="\r\n无记录";
            foreach(var device in unadaptedDevices)text+="\r\n"+device.DiagnosticLine();
            text+="\r\n已隐藏的重复连接";
            if(suppressedDevices.Length==0)text+="\r\n无记录";
            foreach(var device in suppressedDevices)text+="\r\n"+FeedbackReport.CleanField(device.Name)+" | "+device.Kind;
            return String.Join(Environment.NewLine,Array.ConvertAll(text.Split(new[]{"\r\n"},StringSplitOptions.None),delegate(string line){return SafeDiagnostic.Clean(line);}));
        }
        internal FeedbackReport CreateFeedbackReport(){
            var cards=new List<WirelessDevice>();
            foreach(var card in WirelessLayout.Build(this,0,100000).All){
                if(card.Device!=null)cards.Add(card.Device);
                else if(card.NativeMouse){var reading=Current??LastGood;cards.Add(new WirelessDevice {Name=reading==null?"原生 ATK（未读到名称）":reading.Product,Kind="mouse",Provider="native_atk",Percent=card.Battery.Percent,MeasurementState=card.Battery.Fresh?"current":"cached",VendorId=0x373B,ProductId=0x1278});}
                else if(card.NativeHeadset)cards.Add(new WirelessDevice {Name=Headset.Product,Kind="headset",Provider="native_hyperx",Percent=card.Battery.Percent,MeasurementState=card.Battery.Fresh?"current":"cached",VendorId=0x03F0,ProductId=0x098D});
            }
            var privateValues=new List<string> {processId.ToString(),processStartedAtUtc.ToString("o"),instanceId};
            foreach(var device in WirelessDevices){privateValues.Add(device.Id);privateValues.Add(device.PhysicalId);}
            if(Current!=null)privateValues.Add(Current.DeviceKey);if(LastGood!=null)privateValues.Add(LastGood.DeviceKey);
            if(Audio!=null){
                privateValues.AddRange(new[]{Audio.SpeakerName,Audio.HeadsetName,Audio.MicrophoneName,Audio.SpeakerId,Audio.HeadsetId,Audio.MicrophoneId,Audio.ConsoleOutputId,Audio.MultimediaOutputId,Audio.CommunicationsOutputId,Audio.VolumeEndpointId});
                foreach(var device in Audio.Devices??new AudioDeviceChoice[0])if(device!=null){privateValues.Add(device.Name);privateValues.Add(device.Id);}
            }
            string engineStatus=!String.IsNullOrWhiteSpace(GenericError)
                ?GenericError
                :(!GenericReady&&WirelessDevices.Length==0&&unadaptedDevices.Length==0?(GenericScanning?"识别中":"尚未就绪"):null);
            string taskbarStatus=((DeviceSettings.Current.TaskbarOverlay!=null&&DeviceSettings.Current.TaskbarOverlay.Enabled)||TaskbarOverlayStatusCode!="disabled")
                ?TaskbarOverlayDiagnostic
                :null;
            string autoSwitchStatus=null;
            var autoPref=DeviceSettings.Current;
            string autoMode=autoPref==null?"off":AudioBindings.NormalizeAutoSwitchHeadsetAudio(autoPref.AutoSwitchHeadsetAudio);
            if(autoMode!="off"){
                string modeText=autoMode=="connect_and_restore"?"已开启（上线切换并断开切回）":"已开启（仅上线切换）"; // hygiene:allow-cjk
                bool hstOk=Audio!=null&&Audio.HeadsetAvailable&&!String.IsNullOrEmpty(Audio.HeadsetId);
                bool spkOk=Audio!=null&&Audio.SpeakerAvailable&&!String.IsNullOrEmpty(Audio.SpeakerId);
                bool sameEp=hstOk&&spkOk&&AudioControl.SameId(Audio.SpeakerId,Audio.HeadsetId);
                string hstState=Audio==null?"未就绪":(sameEp?"与扬声器冲突":(hstOk?"已就绪":"未绑定或多端点冲突")); // hygiene:allow-cjk
                string spkState=Audio==null?"未就绪":(sameEp?"与耳机冲突":(spkOk?"已就绪":"未就绪")); // hygiene:allow-cjk
                autoSwitchStatus=modeText+" | 耳机端点："+hstState+" | 扬声器端点："+spkState; // hygiene:allow-cjk
            }
            return new FeedbackReport(AppRuntime.Version,WindowsVersion.Read(),cards,suppressedDevices,unadaptedDevices,GenericHealth,privateValues,DevicePackDiagnostic,engineStatus,taskbarStatus,autoSwitchStatus);
        }
        internal string OpenFeedback(Action<string> copy=null,Action<string> open=null){
            var report=CreateFeedbackReport();
            return new FeedbackBrowserSubmission(report.FullText,report.IssueUrl).Open(copy??Clipboard.SetText,open??new Action<string>(OpenExternalUrl));
        }
        internal static bool ShowHeadset(HeadsetReading headset,AudioReading audio) {
            return VisualDesign.ShouldShowHeadset(headset);
        }
        void RequestHeadsetRead(bool force,bool manualRead=false) {
            if(disposed||readHeadset==null||(!manualRead&&FullscreenPaused()))return;
            if(headsetBusy!=0){if(force){pendingHeadsetRefresh=true;pendingHeadsetManual|=manualRead;}return;}
            double bgHeadset=Math.Max(5.0,DeviceSettings.Current.BackgroundSeconds-5.0);
            double interval=panelOpen?(headsetFailures==0?5.5:Math.Min(60,10*Math.Pow(2,Math.Min(headsetFailures-1,3)))):bgHeadset;
            if(!force&&WithinCooldown(DateTime.UtcNow,headsetCheckedUtc,interval))return;
            headsetBusy=1;
            ThreadPool.QueueUserWorkItem(delegate {
                HeadsetReading result;
                try {result=readHeadset();}catch(Exception e){result=new HeadsetReading {Detail=e.Message};}
                if(disposed)return;
                try {dispatch.BeginInvoke((MethodInvoker)delegate {
                    if(disposed)return;
                    headsetBusy=0;headsetCheckedUtc=DateTime.UtcNow;
                    if(result==null)result=new HeadsetReading {Detail="Headset query returned no state"};
                    if(result.ConnectionVerified) {
                        headsetFailures=0;
                        if(result.Connected&&!result.Percent.HasValue&&lastKnownHeadset!=null&&lastKnownHeadset.Connected) {
                            result.Percent=lastKnownHeadset.Percent;result.BatteryTimestampUtc=lastKnownHeadset.BatteryTimestampUtc;
                        }
                        lastKnownHeadset=result;
                    } else {
                        headsetFailures++;
                        if((result.ReceiverPresent||!result.ReceiverPresenceVerified)&&lastKnownHeadset!=null) {
                            result.ReceiverPresent=lastKnownHeadset.ReceiverPresent;
                            result.ConnectionTimestampUtc=lastKnownHeadset.ConnectionTimestampUtc;
                            result.Connected=lastKnownHeadset.Connected&&WithinCooldown(DateTime.UtcNow,lastKnownHeadset.ConnectionTimestampUtc,120);
                            if(result.Connected){result.Percent=lastKnownHeadset.Percent;result.BatteryTimestampUtc=lastKnownHeadset.BatteryTimestampUtc;}
                        }
                        if(!result.ReceiverPresent&&result.ReceiverPresenceVerified)lastKnownHeadset=null;
                    }
                    Headset=result;UpdateIcon();EvaluateHeadsetAutoSwitch();if(pendingHeadsetRefresh){bool manual=pendingHeadsetManual;pendingHeadsetRefresh=pendingHeadsetManual=false;RequestHeadsetRead(true,manual);}
                });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("headset_read","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("headset_read","dispatch:"+ex.GetType().Name);}
            });
        }
        void RequestAudioRead(bool force) {
            if(disposed||systemShuttingDown||SystemShutdown.IsShuttingDown||readAudio==null)return;
            bool mixerOpen=details!=null&&!details.IsDisposed&&details.IsVolumeMixerOpen;
            bool inlineOpen=details!=null&&!details.IsDisposed&&details.IsInlineAppVolumeOpen;
            bool sessionsOpen=mixerOpen||inlineOpen;
            bool draggingSession=sessionsOpen&&details.IsDraggingSessionVolume;
            if(!force&&draggingSession)return;
            bool wantSessions=sessionsOpen&&!draggingSession&&writeAudioCommand!=null;
            if(audioBusy!=0){if(force){if(wantSessions)pendingSessionRead=true;else pendingAudioRefresh=true;}return;}
            double minInterval=wantSessions?1.7:(panelOpen?(audioEvents!=null&&audioEvents.Ready?10:2):60);
            if(!force&&WithinCooldown(DateTime.UtcNow,audioCheckedUtc,minInterval))return;
            if(wantSessions){
                var cmd=AudioRequest("read",null);cmd.IncludeSessions=true;
                RunAudioOperation(delegate{return writeAudioCommand(cmd);},cmd);
            }else{
                RunAudioOperation(readAudio);
            }
        }
        void ClearPendingAudioCommands() {
            pendingAudioOutput=null;pendingAudioInput=null;pendingMicrophoneMute=null;pendingVolume=null;pendingVolumeEndpoint=null;
            pendingAudioHotkeyId=0;pendingAudioHotkeyAtUtc=DateTime.MinValue;
            pendingSessionRead=false;pendingSessionOps.Clear();
            pendingOutputCommand=null;pendingInputCommand=null;pendingMuteCommand=null;pendingVolumeCommand=null;
        }
        AudioCommand AudioRequest(string operation,string endpoint) {
            return new AudioCommand {Operation=operation,Endpoint=endpoint,Settings=AudioScopeSettings};
        }
        void RunAudioOperation(Func<AudioReading> operation,AudioCommand command=null) {
            if(disposed||audioBusy!=0)return;
            var request=command??AudioRequest("read",null);int generation=audioGeneration;
            audioBusy=1;audioOperationClock.Restart();operationTimer.Start();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
            ThreadPool.QueueUserWorkItem(delegate {
                AudioReading result=null;try {if(Thread.VolatileRead(ref audioGeneration)==generation)result=writeAudioCommand!=null?writeAudioCommand(request):operation();}catch(Exception e){result=new AudioReading {Error=e.Message};}
                if(disposed)return;
                try {dispatch.BeginInvoke((MethodInvoker)delegate {
                    if(disposed)return;audioBusy=0;audioOperationClock.Stop();operationTimer.Stop();
                    bool wasWrite=request.Operation!="read";
                    string previousEndpoint=Audio==null?null:Audio.VolumeEndpointId;
                    AudioAppSession[] previousSessions=Audio!=null&&Audio.AppSessionsLoaded?Audio.AppSessions:null;
                    if(generation!=audioGeneration){pendingAudioRefresh=true;}
                    else {
                        if(result==null)result=new AudioReading {Error="音频接口未返回状态。",TimestampUtc=DateTime.UtcNow};
                        // Preserve loaded active sessions across routine background reads on the same output endpoint.
                        if(!result.AppSessionsLoaded&&previousSessions!=null&&!String.IsNullOrEmpty(previousEndpoint)&&AudioControl.SameId(previousEndpoint,result.VolumeEndpointId)) {
                            result.AppSessions=previousSessions;
                            result.AppSessionsLoaded=true;
                        }
                        Audio=result;
                        if(!String.IsNullOrEmpty(result.SessionNotice)){sessionActionNotice=result.SessionNotice;sessionNoticeAt=DateTime.UtcNow;}
                        if(result.OperationSucceeded&&!result.OutcomeUnknown){if(!wasWrite)audioNeedsReconcile=false;}
                        else {
                            audioNeedsReconcile=true;ClearPendingAudioCommands();pendingAudioRefresh|=wasWrite;
                            if(String.IsNullOrEmpty(result.Error))result.Error="音频状态未确认。";
                            audioActionFailure=result.Error;audioFailureAt=DateTime.UtcNow;
                            SafeDiagnostic.Transition("global_hotkeys","audio_execution_failed:"+result.Error);
                        }
                        if(audioEvents!=null)audioEvents.SetMicrophoneTarget(result.MicrophoneId);
                        if(result.OperationSucceeded&&!result.OutcomeUnknown&&details!=null&&!details.IsDisposed&&(details.IsVolumeMixerOpen||details.IsInlineAppVolumeOpen)&&!result.AppSessionsLoaded)pendingSessionRead=true;
                    }
                    microphoneTargetInFlight=null;audioTargetInFlight=null;inputTargetInFlight=null;volumeTargetInFlight=null;sessionKeyInFlight=null;sessionVolumeInFlight=null;sessionMuteInFlight=null;audioCheckedUtc=DateTime.UtcNow;
                    outputCommandInFlight=null;FinishSceneAudio(request,result);
                    int queuedHotkey=pendingAudioHotkeyId;DateTime queuedHotkeyAt=pendingAudioHotkeyAtUtc;
                    if(queuedHotkey!=0) {
                        pendingAudioHotkeyId=0;pendingAudioHotkeyAtUtc=DateTime.MinValue;
                        if(!audioNeedsReconcile&&Audio!=null&&!sessionLocked&&!systemShuttingDown&&WithinCooldown(DateTime.UtcNow,queuedHotkeyAt,5.0)) {
                            DispatchAudioHotkey(queuedHotkey);
                        } else { NotifyAudioHotkeyUnavailable(queuedHotkey); }
                    }
                    string queuedAuto=pendingAutoAudioTarget;DateTime queuedAutoAt=pendingAutoAudioAtUtc;
                    if(!String.IsNullOrEmpty(queuedAuto)) {
                        var curPref=DeviceSettings.Current;
                        string curMode=curPref==null?"off":AudioBindings.NormalizeAutoSwitchHeadsetAudio(curPref.AutoSwitchHeadsetAudio);
                        bool stillWanted=(queuedAuto=="headset"&&curMode!="off"&&IsHeadsetConnectedForAutoSwitch())
                            ||(queuedAuto=="speaker"&&curMode=="connect_and_restore"&&!IsHeadsetConnectedForAutoSwitch());
                        if(!stillWanted||!WithinCooldown(DateTime.UtcNow,queuedAutoAt,6.0)||sessionLocked||systemShuttingDown) {
                            pendingAutoAudioTarget=null;pendingAutoAudioAtUtc=DateTime.MinValue;
                        } else if(!audioNeedsReconcile&&Audio!=null&&pendingAudioOutput==null&&audioTargetInFlight==null&&pendingAudioHotkeyId==0) {
                            bool spkOk=Audio.SpeakerAvailable&&!String.IsNullOrEmpty(Audio.SpeakerId);
                            bool hstOk=Audio.HeadsetAvailable&&!String.IsNullOrEmpty(Audio.HeadsetId);
                            bool same=spkOk&&hstOk&&AudioControl.SameId(Audio.SpeakerId,Audio.HeadsetId);
                            if(!same&&((queuedAuto=="headset"&&hstOk)||(queuedAuto=="speaker"&&spkOk))) {
                                pendingAutoAudioTarget=null;pendingAutoAudioAtUtc=DateTime.MinValue;
                                string curOut=pendingAudioOutput??audioTargetInFlight??Audio.ActiveOutput;
                                headsetAutoSwitch.Reset(queuedAuto=="headset");
                                if(curOut!=queuedAuto){
                                    headsetAutoSwitch.RecordSwitch(DateTime.UtcNow);
                                    SafeDiagnostic.Transition("audio_autoswitch","deferred_"+queuedAuto);
                                    SelectAudioOutput(queuedAuto);
                                }
                            }
                        }
                    }
                    ContinueSceneAudioRestore();
                    EvaluateHeadsetAutoSwitch();
                    UpdateIcon();RunPendingAudio();
                });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("audio_read","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("audio_read","dispatch:"+ex.GetType().Name);}
            });
        }
        internal string PendingAudioInput {get{return pendingAudioInput??inputTargetInFlight;}}
        public void SelectAudioInput(string endpointId) {
            string targetId=String.IsNullOrWhiteSpace(endpointId)?null:endpointId.Trim();
            if(disposed||audioNeedsReconcile||String.IsNullOrEmpty(targetId)||(writeAudioCommand==null&&writeOutput==null))return;
            if(Audio==null||Audio.Devices==null)return;
            bool exists=false;
            for(int i=0;i<Audio.Devices.Length;i++){
                var d=Audio.Devices[i];
                if(d!=null&&d.Flow==1&&AudioControl.SameId(d.Id,targetId)){exists=true;break;}
            }
            if(!exists)return;
            if(AudioControl.SameId(targetId,pendingAudioInput)||(AudioControl.SameId(targetId,inputTargetInFlight)&&pendingAudioInput==null))return;
            audioActionFailure=null;actionRequestedAt=DateTime.UtcNow;
            pendingAudioInput=targetId;pendingInputCommand=AudioRequest("input",targetId);
            RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        public void SelectAudioOutputById(string endpointId) {
            string targetId=String.IsNullOrWhiteSpace(endpointId)?null:endpointId.Trim();
            if(disposed||audioNeedsReconcile||String.IsNullOrEmpty(targetId)||(writeAudioCommand==null&&writeOutput==null))return;
            if(Audio==null||Audio.Devices==null)return;
            bool exists=false;
            for(int i=0;i<Audio.Devices.Length;i++){
                var d=Audio.Devices[i];
                if(d!=null&&d.Flow==0&&AudioControl.SameId(d.Id,targetId)){exists=true;break;}
            }
            if(!exists)return;
            audioActionFailure=null;actionRequestedAt=DateTime.UtcNow;
            var cmd=AudioRequest("output-id",targetId);
            EnqueueSessionOp(new PendingSessionOp {SessionKey="output-id:"+targetId,Command=cmd});
            RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        public void ToggleAudioEndpointMute(string endpointId,bool mute) {
            string targetId=String.IsNullOrWhiteSpace(endpointId)?null:endpointId.Trim();
            if(disposed||audioNeedsReconcile||String.IsNullOrEmpty(targetId)||(writeAudioCommand==null&&writeMute==null))return;
            if(Audio==null||Audio.Devices==null)return;
            bool exists=false;
            for(int i=0;i<Audio.Devices.Length;i++){
                var d=Audio.Devices[i];
                if(d!=null&&AudioControl.SameId(d.Id,targetId)){exists=true;break;}
            }
            if(!exists)return;
            audioActionFailure=null;actionRequestedAt=DateTime.UtcNow;
            var cmd=AudioRequest("endpoint-mute",targetId);
            cmd.Mute=mute;
            EnqueueSessionOp(new PendingSessionOp {SessionKey="endpoint-mute:"+targetId,Mute=mute,Command=cmd});
            RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        public void SelectAudioOutput(string target) {
            pendingAutoAudioTarget=null;pendingAutoAudioAtUtc=DateTime.MinValue;
            if(writeOutput==null||audioNeedsReconcile||target!="speaker"&&target!="headset")return;
            if(Audio==null||target=="speaker"&&!Audio.SpeakerAvailable||target=="headset"&&!Audio.HeadsetAvailable)return;
            string endpoint=target=="speaker"?Audio.SpeakerId:Audio.HeadsetId;if(String.IsNullOrEmpty(endpoint))return;
            if(target==pendingAudioOutput||target==audioTargetInFlight&&pendingAudioOutput==null)return;
            audioActionFailure=null;sessionActionNotice=null;actionRequestedAt=DateTime.UtcNow;pendingSessionOps.Clear();if(details!=null&&!details.IsDisposed)details.ClearSessionPreview();pendingAudioOutput=target;pendingOutputCommand=AudioRequest("output",endpoint);pendingOutputCommand.Target=target;RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        internal void ApplyAudioHotkeys() {
            if(disposed||deviceEvents==null||deviceEvents.Handle==IntPtr.Zero)return;
            audioHotkeys.Apply(deviceEvents.Handle,DeviceSettings.Current.AudioHotkeys);
        }
        internal void SetAudioHotkeysSuspended(bool suspended) {
            audioHotkeys.SetSuspended(suspended);
        }
        internal string AudioHotkeyError(string slot) {
            return audioHotkeys.ErrorFor(slot);
        }
        public bool ToggleAudioOutput() {
            if(disposed||systemShuttingDown||audioNeedsReconcile||Audio==null)return false;
            bool spk=Audio.SpeakerAvailable&&!String.IsNullOrEmpty(Audio.SpeakerId);
            bool hst=Audio.HeadsetAvailable&&!String.IsNullOrEmpty(Audio.HeadsetId);
            if(spk&&hst&&AudioControl.SameId(Audio.SpeakerId,Audio.HeadsetId))return false;
            string current=pendingAudioOutput??audioTargetInFlight??Audio.ActiveOutput;
            string next=null;
            if(current=="speaker") {
                if(hst)next="headset";
            } else if(current=="headset") {
                if(spk)next="speaker";
            } else {
                if(hst)next="headset";
                else if(spk)next="speaker";
            }
            if(next==null)return false;
            SelectAudioOutput(next);
            return true;
        }
        bool CanDispatchAudioHotkey(int id) {
            if(Audio==null||audioNeedsReconcile)return false;
            bool spk=Audio.SpeakerAvailable&&!String.IsNullOrEmpty(Audio.SpeakerId);
            bool hst=Audio.HeadsetAvailable&&!String.IsNullOrEmpty(Audio.HeadsetId);
            if(id==GlobalHotkeyManager.IdToggleOutput) {
                if(spk&&hst&&AudioControl.SameId(Audio.SpeakerId,Audio.HeadsetId))return false;
                string current=pendingAudioOutput??audioTargetInFlight??Audio.ActiveOutput;
                if(current=="speaker")return hst;
                if(current=="headset")return spk;
                return hst||spk;
            }
            if(id==GlobalHotkeyManager.IdSwitchSpeaker)return spk;
            if(id==GlobalHotkeyManager.IdSwitchHeadset)return hst;
            if(id==GlobalHotkeyManager.IdToggleMicMute)return writeMute!=null&&Audio.MicrophoneAvailable&&!String.IsNullOrEmpty(Audio.MicrophoneId)&&Audio.MicrophoneMuted.HasValue;
            return false;
        }
        internal string AudioHotkeyReadinessWarning(string slot) {
            if(slot=="mic_mute") {
                if(Audio==null||!Audio.MicrophoneAvailable||String.IsNullOrEmpty(Audio.MicrophoneId)||!Audio.MicrophoneMuted.HasValue)return "当前未检测到可静音的默认麦克风";
                return null;
            }
            if(Audio==null)return "无可用输出设备，音频状态尚未就绪";
            if(!String.IsNullOrEmpty(audioActionFailure)&&WithinCooldown(DateTime.UtcNow,audioFailureAt,10))return audioActionFailure;
            if(audioNeedsReconcile)return "音频状态尚未确认，请稍后重试";
            bool spk=Audio.SpeakerAvailable&&!String.IsNullOrEmpty(Audio.SpeakerId);
            bool hst=Audio.HeadsetAvailable&&!String.IsNullOrEmpty(Audio.HeadsetId);
            if(slot=="toggle") {
                if(!spk&&!hst)return "尚未绑定扬声器与耳机端点，请先在上方手动绑定";
                if(!spk)return "未识别唯一扬声器端点，请先在上方「扬声器按钮」手动绑定";
                if(!hst)return "未识别唯一耳机端点，请先在上方「耳机按钮」手动绑定";
                if(AudioControl.SameId(Audio.SpeakerId,Audio.HeadsetId))return "扬声器与耳机绑定了同一音频设备，请分别绑定不同输出端点";
                return null;
            }
            if(slot=="speaker"&&!spk)return "未识别唯一扬声器端点，请先在上方「扬声器按钮」手动绑定";
            if(slot=="headset"&&!hst)return "未识别唯一耳机端点，请先在上方「耳机按钮」手动绑定";
            return null;
        }
        void NotifyAudioHotkeyUnavailable(int id) {
            string slot=id==GlobalHotkeyManager.IdToggleMicMute?"mic_mute":id==GlobalHotkeyManager.IdSwitchSpeaker?"speaker":id==GlobalHotkeyManager.IdSwitchHeadset?"headset":"toggle";
            string reason=AudioHotkeyReadinessWarning(slot)??"当前音频端点不可用，请先在控制中心「设置 → 音频设备」中检查绑定";
            SafeDiagnostic.Transition("global_hotkeys","dispatch_failed:id="+id+":reason="+reason);
            audioActionFailure=reason;
            audioFailureAt=DateTime.UtcNow;
            if(persistStatus&&!WithinCooldown(DateTime.UtcNow,lastAudioHotkeyNoticeUtc,3.0)) {
                lastAudioHotkeyNoticeUtc=DateTime.UtcNow;
                balloonRoute.Set(TrayBalloonKind.LowBattery);
                string title=id==GlobalHotkeyManager.IdToggleMicMute?"无法切换麦克风静音":"无法切换默认音频输出";
                ShowBalloonIfTrayVisible(4500,title,reason,ToolTipIcon.Info);
            }
        }
        void DispatchAudioHotkey(int id) {
            bool dispatched=false;
            if(id==GlobalHotkeyManager.IdToggleOutput)dispatched=ToggleAudioOutput();
            else if(id==GlobalHotkeyManager.IdSwitchSpeaker){if(CanDispatchAudioHotkey(id)){SelectAudioOutput("speaker");dispatched=true;}}
            else if(id==GlobalHotkeyManager.IdSwitchHeadset){if(CanDispatchAudioHotkey(id)){SelectAudioOutput("headset");dispatched=true;}}
            else if(id==GlobalHotkeyManager.IdToggleMicMute){if(CanDispatchAudioHotkey(id)){ToggleMicrophoneMute();dispatched=true;}}
            if(!dispatched)NotifyAudioHotkeyUnavailable(id);
            if(desktopWidget!=null)desktopWidget.NotifyDataChanged();
        }
        internal void HandleAudioHotkey(int id) {
            if(disposed||systemShuttingDown||sessionLocked){SafeDiagnostic.Transition("global_hotkeys","dispatch_blocked:session_or_shutdown");return;}
            if(Audio==null||audioNeedsReconcile||(!CanDispatchAudioHotkey(id)&&!WithinCooldown(DateTime.UtcNow,audioCheckedUtc,2.0))) {
                pendingAudioHotkeyId=id;
                pendingAudioHotkeyAtUtc=DateTime.UtcNow;
                RequestAudioRead(true);
                return;
            }
            pendingAudioHotkeyId=0;pendingAudioHotkeyAtUtc=DateTime.MinValue;
            DispatchAudioHotkey(id);
        }
        public void ToggleMicrophoneMute() {
            if(writeMute==null||audioNeedsReconcile||Audio==null||!Audio.MicrophoneAvailable||String.IsNullOrEmpty(Audio.MicrophoneId)||!Audio.MicrophoneMuted.HasValue)return;
            audioActionFailure=null;actionRequestedAt=DateTime.UtcNow;pendingMicrophoneMute=!(pendingMicrophoneMute??microphoneTargetInFlight??Audio.MicrophoneMuted.Value);pendingMuteCommand=AudioRequest("mute",Audio.MicrophoneId);pendingMuteCommand.Mute=pendingMicrophoneMute.Value;RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        public void SelectOutputVolume(string endpoint,int percent) {
            if(writeVolume==null||audioNeedsReconcile||Audio==null||String.IsNullOrEmpty(endpoint)||percent<0||percent>100)return;
            if(audioScopeDeviceId!=null&&(String.IsNullOrEmpty(Audio.VolumeEndpointId)||!AudioControl.SameId(endpoint,Audio.VolumeEndpointId)))return;
            audioActionFailure=null;pendingVolume=percent;pendingVolumeEndpoint=endpoint;pendingVolumeCommand=AudioRequest("volume",endpoint);pendingVolumeCommand.Percent=percent;RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        public void RefreshAudioSessions() {
            if(disposed||systemShuttingDown||SystemShutdown.IsShuttingDown||(writeAudioCommand==null&&readAudio==null))return;
            sessionActionNotice=null;
            pendingSessionRead=true;
            RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        void EnqueueSessionOp(PendingSessionOp op) {
            for(int i=pendingSessionOps.Count-1;i>=0;i--) {
                var existing=pendingSessionOps[i];
                if(String.Equals(existing.SessionKey,op.SessionKey,StringComparison.OrdinalIgnoreCase)
                    &&existing.Volume.HasValue==op.Volume.HasValue
                    &&existing.Mute.HasValue==op.Mute.HasValue
                    &&existing.IsRoute==op.IsRoute) {
                    pendingSessionOps.RemoveAt(i);
                }
            }
            if(pendingSessionOps.Count>=32)pendingSessionOps.RemoveAt(0);
            pendingSessionOps.Add(op);
        }
        public void SelectAppSessionVolume(string endpoint,string sessionKey,int percent) {
            if(audioNeedsReconcile||Audio==null||String.IsNullOrEmpty(endpoint)||String.IsNullOrEmpty(sessionKey)||percent<0||percent>100)return;
            if(writeAudioCommand==null)return;
            audioActionFailure=null;sessionActionNotice=null;
            var cmd=AudioRequest("session-volume",endpoint);
            cmd.SessionKey=sessionKey;cmd.Percent=percent;cmd.IncludeSessions=true;
            EnqueueSessionOp(new PendingSessionOp {SessionKey=sessionKey,Volume=percent,Command=cmd});
            RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        public void ToggleAppSessionMute(string endpoint,string sessionKey,bool mute) {
            if(audioNeedsReconcile||Audio==null||String.IsNullOrEmpty(endpoint)||String.IsNullOrEmpty(sessionKey))return;
            if(writeAudioCommand==null)return;
            audioActionFailure=null;sessionActionNotice=null;
            var cmd=AudioRequest("session-mute",endpoint);
            cmd.SessionKey=sessionKey;cmd.Mute=mute;cmd.IncludeSessions=true;
            EnqueueSessionOp(new PendingSessionOp {SessionKey=sessionKey,Mute=mute,Command=cmd});
            RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        public void SelectAppSessionOutput(string sourceEndpoint,string sessionKey,string targetEndpointId) {
            if(audioNeedsReconcile||Audio==null||String.IsNullOrEmpty(sessionKey))return;
            if(writeAudioCommand==null)return;
            string cleanTarget=String.IsNullOrWhiteSpace(targetEndpointId)?null:targetEndpointId.Trim();
            try {
                var pref=DeviceSettings.Current;
                pref.SetAppAudioRoute(sessionKey,cleanTarget);
                SavePreferences(pref);
            } catch(Exception ex) {
                SafeDiagnostic.Transition("app_audio_route","save_pref:"+ex.GetType().Name);
            }
            audioActionFailure=null;sessionActionNotice=null;
            var cmd=AudioRequest("session-route",sourceEndpoint);
            cmd.SessionKey=sessionKey;cmd.TargetEndpoint=cleanTarget;cmd.IncludeSessions=true;
            EnqueueSessionOp(new PendingSessionOp {SessionKey=sessionKey,IsRoute=true,RouteEndpoint=cleanTarget,Command=cmd});
            RunPendingAudio();
            if(details!=null&&!details.IsDisposed)details.Invalidate();
        }
        void RunPendingAudio() {
            if(disposed||audioBusy!=0)return;
            if(audioNeedsReconcile){if(pendingAudioRefresh||pendingSessionRead){bool wantSessions=pendingSessionRead;pendingAudioRefresh=false;pendingSessionRead=false;var cmd=AudioRequest("read",null);cmd.IncludeSessions=wantSessions;RunAudioOperation(wantSessions?(writeAudioCommand!=null?(Func<AudioReading>)delegate{return writeAudioCommand(cmd);}:readAudio):readAudio,cmd);}return;}
            if(pendingAudioOutput!=null) {
                string target=pendingAudioOutput;var command=pendingOutputCommand;pendingAudioOutput=null;pendingOutputCommand=null;audioTargetInFlight=target;outputCommandInFlight=command;
                RunAudioOperation(delegate {return writeOutput(target);},command);
            } else if(pendingAudioInput!=null) {
                string target=pendingAudioInput;var command=pendingInputCommand;pendingAudioInput=null;pendingInputCommand=null;inputTargetInFlight=target;
                RunAudioOperation(delegate {return writeAudioCommand!=null?writeAudioCommand(command):AudioControl.SwitchInput(target);},command);
            } else if(pendingMicrophoneMute.HasValue) {
                bool mute=pendingMicrophoneMute.Value;var command=pendingMuteCommand;pendingMicrophoneMute=null;pendingMuteCommand=null;
                microphoneTargetInFlight=mute;
                RunAudioOperation(delegate {return writeMute(mute);},command);
            } else if(pendingVolume.HasValue) {
                int value=pendingVolume.Value;string endpoint=pendingVolumeEndpoint;var command=pendingVolumeCommand;pendingVolume=null;pendingVolumeEndpoint=null;pendingVolumeCommand=null;volumeTargetInFlight=value;
                RunAudioOperation(delegate {return writeVolume(endpoint,value);},command);
            } else if(pendingSessionOps.Count>0) {
                var op=pendingSessionOps[0];pendingSessionOps.RemoveAt(0);
                sessionKeyInFlight=op.SessionKey;sessionVolumeInFlight=op.Volume;sessionMuteInFlight=op.Mute;
                RunAudioOperation(delegate {
                    if(writeAudioCommand!=null)return writeAudioCommand(op.Command);
                    if(op.Command!=null&&op.Command.Operation=="output-id")return AudioControl.SwitchOutputById(op.Command.Endpoint);
                    if(op.Command!=null&&op.Command.Operation=="endpoint-mute")return AudioControl.SetEndpointMute(op.Command.Endpoint,op.Command.Mute);
                    return new AudioReading {Error="音频命令不可用。",OperationSucceeded=false,TimestampUtc=DateTime.UtcNow};
                },op.Command);
            } else if(pendingSessionRead) {
                pendingSessionRead=false;var cmd=AudioRequest("read",null);cmd.IncludeSessions=true;
                RunAudioOperation(writeAudioCommand!=null?(Func<AudioReading>)delegate{return writeAudioCommand(cmd);}:readAudio,cmd);
            } else if(pendingAudioRefresh) {
                pendingAudioRefresh=false;RunAudioOperation(readAudio);
            }
        }
        void BuildAudioSettingsMenu() {
            while(audioSettingsMenu.DropDownItems.Count>0)audioSettingsMenu.DropDownItems[0].Dispose();
            AudioBindings bindings;
            try {bindings=DeviceSettings.Current;}
            catch(Exception e){bindings=new AudioBindings();audioSettingsMenu.DropDownItems.Add(new ToolStripMenuItem("无法读取设置："+e.Message){Enabled=false});}
            foreach(string roleValue in new[]{"speaker","headset","microphone"}) {
                string role=roleValue;
                var group=new ToolStripMenuItem(role=="speaker"?"扬声器按钮":role=="headset"?"耳机按钮":"麦克风按钮");
                string selected=bindings.EndpointFor(role);
                var automatic=new ToolStripMenuItem("自动识别（默认）"){Checked=String.IsNullOrEmpty(selected)};
                automatic.Click+=delegate {SaveAudioEndpoint(role,null);};group.DropDownItems.Add(automatic);
                group.DropDownItems.Add(new ToolStripSeparator());
                int count=0;bool selectedFound=false;
                if(Audio!=null&&Audio.Devices!=null)foreach(var device in Audio.Devices) {
                    if(device==null||device.Flow!=(role=="microphone"?1:0))continue;
                    string id=device.Id;
                    string label=String.IsNullOrWhiteSpace(device.Name)?"未命名设备":device.Name;
                    bool isSelected=String.Equals(id,selected,StringComparison.OrdinalIgnoreCase);
                    var item=new ToolStripMenuItem(label.Replace("&","&&")){Checked=isSelected,ToolTipText=device.InterfaceName??label};
                    item.Click+=delegate {SaveAudioEndpoint(role,id);};group.DropDownItems.Add(item);
                    count++;selectedFound|=isSelected;
                }
                if(count==0)group.DropDownItems.Add(new ToolStripMenuItem("未发现设备，请刷新列表"){Enabled=false});
                if(!String.IsNullOrEmpty(selected)&&!selectedFound)group.DropDownItems.Add(new ToolStripMenuItem("当前绑定设备未连接"){Enabled=false,Checked=true});
                audioSettingsMenu.DropDownItems.Add(group);
            }
            audioSettingsMenu.DropDownItems.Add(new ToolStripSeparator());
            var refreshDevices=new ToolStripMenuItem("刷新设备列表");refreshDevices.Click+=delegate {RequestAudioRead(true);};audioSettingsMenu.DropDownItems.Add(refreshDevices);
            var reset=new ToolStripMenuItem("恢复默认音源识别");reset.Click+=delegate {
                try {DeviceSettings.ResetAudio();ConfigurationChanged();}
                catch(Exception e){NotifyAudioSettingsSaveError(e);}
            };audioSettingsMenu.DropDownItems.Add(reset);
        }
        void SaveAudioEndpoint(string role,string id) {
            try {DeviceSettings.SetEndpoint(role,id);ConfigurationChanged();}
            catch(Exception e){NotifyAudioSettingsSaveError(e);}
        }
        void NotifyAudioSettingsSaveError(Exception error) {
            string message="无法保存音源设置："+SafeDiagnostic.Clean(error==null?"未知错误":error.Message);
            SafeDiagnostic.Transition("audio_settings","save_failed");
            if(details!=null&&!details.IsDisposed)details.Notice(message);
            if(controlCenter!=null&&controlCenter.IsOpen&&controlCenter.ActiveForm!=null&&!controlCenter.ActiveForm.IsDisposed)controlCenter.ActiveForm.ShowExternalNotice(message);
            ShowBalloonIfTrayVisible(5000,"设备电量",message.Length>240?message.Substring(0,240):message,ToolTipIcon.Warning);
        }
        void RequestRead(bool includeBattery,bool queueWhenBusy,bool manualRead=false) {
            if(persistStatus&&!NativeMousePresent)return;
            if(disposed||busy!=0&&!queueWhenBusy)return;
            pendingRead=true;pendingNativeManual|=manualRead;pendingBattery|=includeBattery;RunNext();
        }
        public void SelectDpiStage(int stage,string expectedToken=null) {
            if(!CanSetNativeDpi||Dpi.Stages==null||stage<0||stage>=Dpi.Stages.Count||expectedToken!=null&&expectedToken!=NativeDpiToken)return;
            if(UiState.SkipConfirmedStage(Dpi,DpiError,stage,switching||pendingStage>=0,DateTime.UtcNow))return;
            if(pendingStage==stage||stageInFlight==stage&&pendingStage<0)return;
            dpiActionFailure=null;actionRequestedAt=DateTime.UtcNow;
            int epoch=Thread.VolatileRead(ref nativeEpoch);
            pendingNativeDpi=new NativeDpiRequest(Dpi,stage,epoch,delegate{return !disposed&&DeviceSettings.Current.DpiControlEnabled&&Thread.VolatileRead(ref nativeEpoch)==epoch;});
            pendingStage=stage;RunNext();if(details!=null&&!details.IsDisposed)details.Invalidate();SaveStatus();
        }
        void RunNext() {
            if(disposed||busy!=0||pendingStage<0&&!pendingRead)return;
            int stage=pendingStage,epoch=Thread.VolatileRead(ref nativeEpoch);bool includeBattery=pendingBattery;var request=pendingNativeDpi;
            if(stage>=0){pendingStage=-1;pendingNativeDpi=null;}
            else {
                bool manual=pendingNativeManual;
                pendingRead=pendingBattery=pendingNativeManual=false;
                if(!manual&&FullscreenPaused()){
                    activityRefresh.MergePendingIntoFullPoll(nativeActivityInFlight);
                    nativeActivityInFlight=null;
                    return;
                }
            }
            busy=1;switching=stage>=0;stageInFlight=stage;nativeDpiInFlight=stage>=0?request:null;
            if(details!=null&&!details.IsDisposed)details.Invalidate();SaveStatus();
            ThreadPool.QueueUserWorkItem(delegate {
                MouseSnapshot snapshot=null;DpiConfig switched=null;string failure=null;
                try {if(stage>=0){if(request==null)throw new InvalidOperationException("Missing DPI target identity.");request.CheckCurrent();switched=writeNativeDpi!=null?writeNativeDpi(request):selectStage(stage);}else snapshot=readSnapshot(includeBattery);}catch(Exception e){failure=e.Message;}
                if(disposed)return;
                try {dispatch.BeginInvoke((MethodInvoker)delegate {
                    if(disposed)return;
                    nativeDpiInFlight=null;
                    if(epoch!=Thread.VolatileRead(ref nativeEpoch)){
                        FinishSceneDpi(request,false,null,null);
                        discardedNativeResults++;busy=0;switching=false;stageInFlight=-1;nativeNeedsReconcile=true;pendingRead=true;pendingBattery=true;UpdateIcon();RunNext();DrainActivityRefresh();return;
                    }
                    if(stage>=0) {
                        bool matched=switched!=null&&request!=null&&switched.DeviceKey==request.DeviceKey&&switched.ActiveStage==request.Stage&&switched.Stages!=null&&switched.Stages.Count==request.StageCount&&switched.Stages[request.Stage].XDpi==request.XDpi&&switched.Stages[request.Stage].YDpi==request.YDpi&&UiState.Recent(switched.TimestampUtc,DateTime.UtcNow,90);
                        if(matched){Dpi=switched;DpiError=switched.RefreshError??"";completedSwitches++;nativeNeedsReconcile=!String.IsNullOrEmpty(DpiError);}
                        else {DpiError=failure??"DPI switch did not return a verified target result";dpiActionFailure=DpiError;dpiFailureAt=DateTime.UtcNow;nativeNeedsReconcile=true;pendingStage=-1;pendingNativeDpi=null;}
                        FinishSceneDpi(request,matched,null,stage);
                        pendingRead=true;pendingBattery=true;
                    } else {
                        completedReads++;
                        if(snapshot!=null) {
                            string key=snapshot.DeviceKey??(snapshot.Dpi==null?null:snapshot.Dpi.DeviceKey);
                            if(MouseBattery.ValidDeviceKey(key)&&nativeDeviceKey!=null&&key!=nativeDeviceKey){Interlocked.Increment(ref nativeEpoch);pendingStage=-1;pendingNativeDpi=null;Dpi=null;LastGood=null;nativeChargeSpikeGuard.Reset();}
                            if(MouseBattery.ValidDeviceKey(key))nativeDeviceKey=key;
                            if(includeBattery){
                                var nextBat=snapshot.Battery;
                                if(nextBat!=null){
                                    bool spiked;
                                    int guardedPct=nativeChargeSpikeGuard.Observe(nextBat.Percent,nextBat.Charging,nextBat.TimestampUtc==DateTime.MinValue?activityClock():nextBat.TimestampUtc,out spiked);
                                    if(spiked){nextBat.Percent=guardedPct;nextBat.ExternalChargeSpike=true;}
                                }else{
                                    nativeChargeSpikeGuard.MarkOffline();
                                }
                                Current=nextBat;ErrorMessage=snapshot.BatteryError;if(Current!=null)LastGood=Current;
                            }
                            if(snapshot.Dpi!=null){Dpi=snapshot.Dpi;DpiError=snapshot.DpiError??"";}else DpiError=snapshot.DpiError??failure??"DPI read did not return a verified result";
                            nativeNeedsReconcile=snapshot.Dpi==null||!MouseBattery.ValidDeviceKey(snapshot.Dpi.DeviceKey)||!String.IsNullOrEmpty(DpiError);
                        } else {if(includeBattery){nativeChargeSpikeGuard.MarkOffline();Current=null;ErrorMessage=failure;}DpiError=failure;nativeNeedsReconcile=true;}
                    }
                    busy=0;switching=false;stageInFlight=-1;lastSyncUtc=DateTime.UtcNow;if(stage<0&&includeBattery)CompleteNativeActivity();ContinueSceneDpiRestore();UpdateIcon();RunNext();DrainActivityRefresh();
                });}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("native_read","dispatch:"+ex.GetType().Name);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("native_read","dispatch:"+ex.GetType().Name);}
            });
        }
        void HandleSessionEnding() {
            systemShuttingDown=true;
            SystemShutdown.NotifySessionEnding();
            if(disposed)return;
            activityTimer.Stop();refresh.Stop();liveSync.Stop();deviceDebounce.Stop();hotplugDebounce.Stop();settleRepoll.Stop();audioDebounce.Stop();eventBusTimer.Stop();
            if(genericWorker!=null){var worker=genericWorker;worker.MarkShuttingDown();ThreadPool.QueueUserWorkItem(delegate{worker.StopIfShuttingDown();});}
            if(persistStatus)AudioBrokerClient.BeginShutdown();
        }
        void HandleEndSession(bool ending) {
            if(ending){HandleSessionEnding();if(!disposed)ExitThread();return;}
            systemShuttingDown=false;
            SystemShutdown.ClearSessionEnding();
            if(disposed)return;
            if(genericWorker!=null)genericWorker.CancelShutdown();
            if(persistStatus)AudioBrokerClient.CancelShutdown();
            refresh.Start();
            if(panelOpen&&details!=null&&!details.IsDisposed&&details.Visible)liveSync.Start();
        }
        protected override void Dispose(bool disposing) {
            if(disposing&&!disposed)ExitThreadCore();
            base.Dispose(disposing);
        }
        protected override void ExitThreadCore() {
            if(disposed){base.ExitThreadCore();return;}
            if(persistStatus&&!systemShuttingDown){try{DeviceSettings.FlushLoadedConfiguration();}catch(Exception){SafeDiagnostic.Transition("settings","exit_flush_failed");}}
            if(powerModeHandler!=null){try{Microsoft.Win32.SystemEvents.PowerModeChanged-=powerModeHandler;}catch(Exception ex){SafeDiagnostic.Transition("exit_cleanup","power_mode:"+ex.GetType().Name);}powerModeHandler=null;}
            alertResumeTimer.Stop();alertResumeTimer.Dispose();webYieldTimer.Stop();webYieldTimer.Dispose();
            if(sessionEndingHandler!=null){try{Microsoft.Win32.SystemEvents.SessionEnding-=sessionEndingHandler;}catch(Exception ex){SafeDiagnostic.Transition("exit_cleanup","session_ending:"+ex.GetType().Name);}sessionEndingHandler=null;}
            if(updates!=null)updates.Dispose();
            if(activeToast!=null){if(!activeToast.IsDisposed)activeToast.Close();activeToast.Dispose();activeToast=null;}
            if(feedbackChecks!=null)feedbackChecks.Dispose();if(feedbackDialog!=null&&!feedbackDialog.IsDisposed)feedbackDialog.Close();
            if(controlCenter!=null)controlCenter.Dispose();
            if(desktopWidget!=null)desktopWidget.Dispose();
            if(localApi!=null)localApi.Dispose();
            if(taskbarOverlay!=null)taskbarOverlay.Dispose();
            gamepadVibration.Dispose();
            lowBatterySound.Dispose();
            CustomDeviceIconStore.ClearCache();
            if(devicePackChecks!=null)devicePackChecks.Dispose();
            if(updatedPanelRequest!=null)updatedPanelRequest.Dispose();
            IDisposable audioListenerToDispose;
            lock(audioEventsGate){disposed=true;audioListenerToDispose=audioEvents;audioEvents=null;}
            audioHotkeys.Dispose();SystemMonitorSampler.Shutdown();if(mouseActivity!=null)mouseActivity.Dispose();activityTimer.Stop();activityTimer.Dispose();activityRefresh.Dispose();refresh.Stop();refresh.Dispose();liveSync.Stop();liveSync.Dispose();deviceDebounce.Stop();deviceDebounce.Dispose();hotplugDebounce.Stop();hotplugDebounce.Dispose();settleRepoll.Stop();settleRepoll.Dispose();expiryTimer.Stop();expiryTimer.Dispose();audioDebounce.Stop();audioDebounce.Dispose();eventBusTimer.Stop();eventBusTimer.Dispose();operationTimer.Stop();operationTimer.Dispose();audioOperationClock.Stop();if(nativeEventBus!=null){nativeEventBus.Dispose();nativeEventBus=null;}if(deviceEvents!=null)deviceEvents.Dispose();if(audioListenerToDispose!=null){var listener=audioListenerToDispose;ThreadPool.QueueUserWorkItem(delegate{listener.Dispose();});}tray.Visible=false;
            if(genericWorker!=null)genericWorker.Dispose();
            if(skinWatchdogTimer!=null){skinWatchdogTimer.Stop();skinWatchdogTimer.Dispose();skinWatchdogTimer=null;}
            if(sceneWatchTimer!=null){sceneWatchTimer.Stop();sceneWatchTimer.Dispose();sceneWatchTimer=null;}
            bool keepHistory=persistStatus&&!clearingHistory&&DeviceSettings.Current.RememberReadings;
            if(keepHistory&&!systemShuttingDown){try{QueueHistorySaves();}catch(Exception ex){SafeDiagnostic.Transition("history_exit","encode:"+ex.GetType().Name);}}
            if(persistStatus){AudioBrokerClient.Shutdown();if(SkinPluginLauncher.IsRunning())SkinPluginLauncher.SendExit();}
            // Flushed before closing: a closed writer no longer retries.
            bool drained=fileWriter.Flush(2000);fileWriter.Close(drained?2000:0);
            if(keepHistory)SafeDiagnostic.Transition("history_exit",!drained?"flush_timeout":batteryHistory.IsDirty||dailySummary.IsDirty?"not_saved":"saved");
            if(details!=null)details.Close();var menu=tray.ContextMenuStrip;trayIcons.Dispose();if(menu!=null)menu.Dispose();dispatch.Dispose();base.ExitThreadCore();
        }
    }
    // Keeps automatic eco writes rare: a failed step waits, and after two failures it stays off for the session.
    internal sealed class LowBatteryEcoGuard {
        internal const double CooldownMinutes=30;internal const int MaxFailures=2;
        sealed class Step {internal DateTime Until;internal int Failures;}
        readonly Dictionary<string,Step> steps=new Dictionary<string,Step>(StringComparer.Ordinal);
        readonly HashSet<string> suppressed=new HashSet<string>(StringComparer.Ordinal);
        Step For(string id,string op){Step step;string key=id+"|"+op;if(!steps.TryGetValue(key,out step)){step=new Step();steps[key]=step;}return step;}
        internal bool Allows(string id,string op,DateTime now){Step step;return !steps.TryGetValue(id+"|"+op,out step)||step.Failures<MaxFailures&&(now>=step.Until||(step.Until-now).TotalMinutes>CooldownMinutes+1);}
        internal void CoolDown(string id,string op,DateTime now){For(id,op).Until=now.AddMinutes(CooldownMinutes);}
        internal void Failed(string id,string op,DateTime now,bool countFailure=true){var step=For(id,op);if(countFailure)step.Failures++;step.Until=now.AddMinutes(CooldownMinutes);}
        internal void Succeeded(string id,string op){steps.Remove(id+"|"+op);}
        internal void Suppress(string id){if(!String.IsNullOrEmpty(id))suppressed.Add(id);}
        internal void ClearSuppression(string id){if(id!=null)suppressed.Remove(id);}
        internal bool Suppressed(string id){return id!=null&&suppressed.Contains(id);}
    }
    internal sealed class HeadsetAutoSwitchPolicy {
        internal const double CooldownSeconds = 3.0;
        bool initialized;
        bool wasConnected;   // the last connection state that was acted on (or deliberately ignored)
        DateTime lastSwitchUtc = DateTime.MinValue;
        // Opt-in: a headset already connected at startup counts as a connect edge.
        internal bool SwitchConnectedAtStartup;

        internal void Reset(bool currentlyConnected) {
            initialized = true;
            wasConnected = currentlyConnected;
        }

        internal void RecordSwitch(DateTime nowUtc) {
            lastSwitchUtc = nowUtc;
        }

        internal string Evaluate(
            string mode,
            bool headsetConnected,
            bool audioReady,
            bool headsetEndpointAvailable,
            bool speakerEndpointAvailable,
            bool sameEndpoint,
            string currentActiveOutput,
            bool userBusy,
            DateTime nowUtc,
            out bool endpointMissingForConnect) {
            endpointMissingForConnect = false;
            string normalized = AudioBindings.NormalizeAutoSwitchHeadsetAudio(mode);
            if (!initialized) {
                // Silent startup baseline: never hijack audio when the app launches, unless the
                // user explicitly opted in to switching to an already-connected headset.
                initialized = true;
                wasConnected = SwitchConnectedAtStartup && normalized != "off" ? false : headsetConnected;
                if (wasConnected == headsetConnected) return null;
            }
            bool connectedEdge = !wasConnected && headsetConnected;
            bool disconnectedEdge = wasConnected && !headsetConnected;
            if (!connectedEdge && !disconnectedEdge) return null;

            // Deliberately ignored edges are consumed; edges that are only postponed (user busy,
            // cooldown, CoreAudio not ready yet) stay pending so the rising edge is never lost (#4241).
            if (normalized == "off" || sameEndpoint) { wasConnected = headsetConnected; return null; }
            // A disconnect is only acted on in connect_and_restore; elsewhere consume it at once so a
            // quick reconnect still produces its own rising edge.
            if (disconnectedEdge && normalized != "connect_and_restore") { wasConnected = false; return null; }
            if (userBusy) return null;
            if (TrayContext.WithinCooldown(nowUtc, lastSwitchUtc, CooldownSeconds)) return null;

            if (connectedEdge) {
                if (!audioReady || !headsetEndpointAvailable) {
                    // Keep wasConnected=false so binding/endpoint readiness later still triggers this edge (#4701).
                    endpointMissingForConnect = true;
                    return null;
                }
                wasConnected = true;
                if (currentActiveOutput == "headset") return null;
                lastSwitchUtc = nowUtc;
                return "headset";
            }
            if (!audioReady) return null;
            wasConnected = false;
            if (!speakerEndpointAvailable || currentActiveOutput == "speaker") return null;
            lastSwitchUtc = nowUtc;
            return "speaker";
        }
    }

    [System.Runtime.Serialization.DataContract]
    internal sealed class PortableInstallHintRecord {
        [System.Runtime.Serialization.DataMember(Name="schema")] public int Schema {get;set;}
        [System.Runtime.Serialization.DataMember(Name="eligible")] public bool Eligible {get;set;}
        [System.Runtime.Serialization.DataMember(Name="firstReadingUtc")] public string FirstReadingUtc {get;set;}
        [System.Runtime.Serialization.DataMember(Name="portableRoot")] public string PortableRoot {get;set;}
        [System.Runtime.Serialization.DataMember(Name="dismissed")] public bool Dismissed {get;set;}
        [System.Runtime.Serialization.DataMember(Name="installedAtUtc",EmitDefaultValue=false)] public string InstalledAtUtc {get;set;}
        [System.Runtime.Serialization.DataMember(Name="installedTarget",EmitDefaultValue=false)] public string InstalledTarget {get;set;}
    }

    internal static class PortableInstallGuide {
        internal const string FileName="portable-install-hint.json";
        internal static string HintPath(string dataDirectory){return Path.Combine(dataDirectory,FileName);}
        internal static bool IsEligiblePortableDirectory(string executablePath,string dataDirectory){
            if(String.IsNullOrWhiteSpace(executablePath)||String.IsNullOrWhiteSpace(dataDirectory))return false;
            if(TransientLocation.IsTransient(executablePath))return false;
            if(UpdateProcess.HasMatchingStableReceipt(executablePath,dataDirectory))return false;
            try{
                string exe=Path.GetFullPath(executablePath);
                string outputs=Path.GetDirectoryName(exe);
                string root=String.IsNullOrEmpty(outputs)?null:Path.GetDirectoryName(outputs);
                if(String.IsNullOrEmpty(root))return false;
                return File.Exists(Path.Combine(root,@"scripts\Install-Startup.ps1"))
                    &&File.Exists(Path.Combine(root,"package-manifest.json"));
            }catch(Exception ex){
                SafeDiagnostic.Transition("portable_guide","eligible_check:"+ex.GetType().Name);
                return false;
            }
        }
        internal static PortableInstallHintRecord TryLoad(string dataDirectory){
            if(String.IsNullOrWhiteSpace(dataDirectory))return null;
            try{
                string path=HintPath(dataDirectory);
                if(!File.Exists(path))return null;
                UpdatePaths.NoLinks(path);
                var rec=UpdateJson.ReadFile<PortableInstallHintRecord>(path,16384);
                return rec!=null&&rec.Schema==1?rec:null;
            }catch(Exception ex){
                SafeDiagnostic.Transition("portable_guide","load_failed:"+ex.GetType().Name);
                return null;
            }
        }
        internal static bool RecordFirstLiveReadingIfEligible(string executablePath,string dataDirectory,DateTime utcNow){
            if(!IsEligiblePortableDirectory(executablePath,dataDirectory))return false;
            try{
                var existing=TryLoad(dataDirectory);
                if(existing!=null&&!String.IsNullOrEmpty(existing.FirstReadingUtc))return false;
                string root=Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(executablePath)));
                var record=new PortableInstallHintRecord {
                    Schema=1,
                    Eligible=true,
                    FirstReadingUtc=utcNow.ToUniversalTime().ToString("o"),
                    PortableRoot=root,
                    Dismissed=false
                };
                AtomicText.Write(HintPath(dataDirectory),UpdateJson.Text(record));
                SafeDiagnostic.Transition("portable_guide","first_live_reading_recorded");
                return true;
            }catch(Exception ex){
                SafeDiagnostic.Transition("portable_guide","record_failed:"+ex.GetType().Name);
                return false;
            }
        }
        internal static bool IsPromptReady(string executablePath,string dataDirectory){
            if(!IsEligiblePortableDirectory(executablePath,dataDirectory))return false;
            var rec=TryLoad(dataDirectory);
            return rec!=null&&rec.Eligible&&!rec.Dismissed&&String.IsNullOrEmpty(rec.InstalledAtUtc);
        }
        internal static void MarkDismissed(string dataDirectory){
            try{
                var rec=TryLoad(dataDirectory)??new PortableInstallHintRecord {Schema=1};
                rec.Dismissed=true;
                AtomicText.Write(HintPath(dataDirectory),UpdateJson.Text(rec));
            }catch(Exception ex){
                SafeDiagnostic.Transition("portable_guide","dismiss_failed:"+ex.GetType().Name);
            }
        }
        internal static void MarkInstalled(string dataDirectory,string targetDirectory){
            try{
                var rec=TryLoad(dataDirectory)??new PortableInstallHintRecord {Schema=1};
                rec.Eligible=false;
                rec.InstalledAtUtc=DateTime.UtcNow.ToString("o");
                rec.InstalledTarget=targetDirectory;
                AtomicText.Write(HintPath(dataDirectory),UpdateJson.Text(rec));
            }catch(Exception ex){
                SafeDiagnostic.Transition("portable_guide","installed_mark_failed:"+ex.GetType().Name);
            }
        }
    }

    static class Program {
        [System.Runtime.Serialization.DataContract] sealed class PackageSmokeRelease {
            [System.Runtime.Serialization.DataMember(Name="schema")] public int Schema;
            [System.Runtime.Serialization.DataMember(Name="appId")] public string AppId;
            [System.Runtime.Serialization.DataMember(Name="version")] public string Version;
            [System.Runtime.Serialization.DataMember(Name="providerCount")] public int ProviderCount;
        }
        internal static bool TryMatchOfflineCliFlag(string[] args,out string flag,out bool validArity) {
            flag=null;validArity=false;
            if(args==null||args.Length==0||String.IsNullOrEmpty(args[0]))return false;
            string first=args[0];
            if(first=="--audio-broker"||first=="--exit"||first=="--package-smoke") {
                flag=first;validArity=args.Length==1;return true;
            }
            if(first=="--preview") {
                flag=first;validArity=args.Length==2;return true;
            }
            return false;
        }
        [STAThread] static void Main(string[] args) {
            // Offline entry points run before single-instance, UI, settings or hardware initialization.
            if(args.Length>0&&args[0]=="--verify-update-package"){
                try{
                    if(args.Length!=6)throw new ArgumentException("Expected archive, checksums, signature, version and destination.");
                    string version=args[4];if(UpdateVersion.Parse(version).CompareTo(UpdateVersion.Parse(AppRuntime.Version))<=0)throw new InvalidDataException("Update downgrade refused.");
                    byte[] sums=UpdateJson.ReadBytes(args[2],262144),signature=UpdateJson.ReadBytes(args[3],16384);
                    UpdatePackageVerifier.VerifyAndExtract(args[1],sums,signature,UpdateTrust.PublicKeyXml,args[5],version,CancellationToken.None);
                }catch(Exception){Environment.ExitCode=1;}return;
            }
            if(args.Length>0&&args[0]=="--verify-unpacked-package"){
                Environment.ExitCode=UpdatePackageVerifier.RunCliVerifyUnpacked(args);return;
            }
            if(args.Length>0&&args[0]=="--verify-local-zip"){
                Environment.ExitCode=UpdatePackageVerifier.RunCliVerifyLocalZip(args);return;
            }
            if(args.Length>0&&args[0]=="--validate-update-directory"){
                try{
                    if(args.Length!=3)throw new ArgumentException("Expected directory and version.");
                    UpdateVersion.Parse(args[2]);UpdatePackageVerifier.ValidateDirectory(Path.GetFullPath(args[1]),args[2],CancellationToken.None);
                }catch(Exception){Environment.ExitCode=1;}return;
            }
            if(args.Length>0&&args[0]=="--validate-update-archive"){
                try{
                    if(args.Length!=4)throw new ArgumentException("Expected archive, fresh directory and version.");
                    UpdatePackageVerifier.ExtractAndValidate(Path.GetFullPath(args[1]),Path.GetFullPath(args[2]),args[3],CancellationToken.None);
                }catch(Exception){Environment.ExitCode=1;}return;
            }
            string cliFlag;bool cliArityOk;
            if(TryMatchOfflineCliFlag(args,out cliFlag,out cliArityOk)) {
                if(cliFlag=="--audio-broker") {
                    if(!cliArityOk){Environment.ExitCode=1;return;}
                    AudioBrokerClient.RunServer();return;
                }
                if(cliFlag=="--exit") {
                    if(!cliArityOk){Environment.ExitCode=1;return;}
                    using(var stop=new ShowPanelSignal("Local\\MyFinderDeviceBattery.Exit"))stop.Request();return;
                }
                if(cliFlag=="--package-smoke") {
                    using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)) {AutoFlush=true}) {
                        if(!cliArityOk){output.WriteLine("{\"schema\":1,\"packageSmoke\":true,\"error\":\"invalid_arguments\"}");Environment.ExitCode=1;return;}
                        try{
                            string root=Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,".."));
                            var release=UpdateJson.ReadFile<PackageSmokeRelease>(Path.Combine(root,"release.json"),65536);
                            if(release==null||release.Schema!=1||release.AppId!="myfinder-device-battery"||release.Version!=AppRuntime.Version||release.ProviderCount<=0)throw new InvalidDataException("Invalid package reader count.");
                            using(var worker=new GenericBatteryWorker(null,true)){
                                var snapshot=worker.Poll(true);
                                bool ok=String.IsNullOrEmpty(snapshot.Error)&&snapshot.Errors!=null&&snapshot.Errors.Length==0&&snapshot.Complete&&
                                    snapshot.ProviderCount==release.ProviderCount&&snapshot.ImportedProviderCount==release.ProviderCount;
                                output.WriteLine("{\"schema\":1,\"packageSmoke\":true,\"version\":\""+TrayContext.Escape(AppRuntime.Version)+"\",\"providerCount\":"+snapshot.ProviderCount+",\"importedProviderCount\":"+snapshot.ImportedProviderCount+",\"error\":\""+(ok?"":"package_reader_failed")+"\"}");Environment.ExitCode=ok?0:1;
                            }
                        }catch(Exception){output.WriteLine("{\"schema\":1,\"packageSmoke\":true,\"error\":\"package_smoke_failed\"}");Environment.ExitCode=1;}
                    }
                    return;
                }
            }
            NativeDisplay.EnableDpiAwareness();
            UpdateHttp.ConfigureTls();
            if(cliFlag=="--preview") {
                if(!cliArityOk){Environment.ExitCode=1;return;}
                Directory.CreateDirectory(args[1]);
                using(var b=new Bitmap(900,430))
                using(var g=Graphics.FromImage(b)) {
                    g.Clear(Color.FromArgb(130,133,141));
                    using(var bar=new SolidBrush(Color.FromArgb(245,246,248)))g.FillRectangle(bar,0,0,b.Width,55);
                    using(var line=new Pen(Color.FromArgb(225,226,229),1))g.DrawLine(line,0,54,b.Width,54);
                    Style.Text(g,"Finder 菜单栏常态（只占小图标位）",13,FontStyle.Regular,Color.FromArgb(100,101,106),new RectangleF(24,8,420,36),StringAlignment.Near);
                    using(var trayPreview=TrayGlyph.Render(72,false,false,false,32))g.DrawImage(trayPreview,new RectangleF(820,14,27,27));
                    Style.Text(g,"点击后展开",12,FontStyle.Regular,Color.FromArgb(100,101,106),new RectangleF(670,8,135,36),StringAlignment.Far);
                    using(var shadow=new SolidBrush(Color.FromArgb(50,0,0,0)))g.FillRectangle(shadow,559,83,VisualDesign.PanelSize.Width,VisualDesign.PanelSize.Height);
                    g.TranslateTransform(548,72);Details.PaintPanel(g,null,null,null,false,null,null,false,false);g.ResetTransform();
                    Style.Text(g,"点击空白区域后动画缩回",13,FontStyle.Regular,Color.White,new RectangleF(560,350,280,28),StringAlignment.Center);
                    b.Save(Path.Combine(args[1],"appearance-preview.png"),ImageFormat.Png);
                }
                return;
            }
            var request=PanelStartup.Parse(args);
            bool takeoverRequested=PanelStartup.HasTakeover(args);
            bool tookOver=false;string previousVersion=null;
            bool fresh;using(var signal=new ShowPanelSignal())using(var updated=new ShowPanelSignal(PanelStartup.UpdatedSignalName))using(var stop=new ShowPanelSignal("Local\\MyFinderDeviceBattery.Exit"))using(var mutex=new Mutex(true,"Local\\ATK-A9-Air-Battery-Tray",out fresh)) {
                bool ownsMutex=fresh;
                if(!fresh&&takeoverRequested){
                    bool statePresent=RunningInstanceState.StateFileExists(DeviceSettings.DataDirectory);
                    RunningInstanceState running=statePresent?RunningInstanceState.TryLoad(DeviceSettings.DataDirectory):null;
                    var decision=TakeoverGuard.Decide(running,Application.ExecutablePath,AppRuntime.Version,TransientLocation.IsTransient(Application.ExecutablePath),statePresent);
                    if(decision!=TakeoverDecision.Allow&&decision!=TakeoverDecision.NotNeeded){
                        SafeDiagnostic.Transition("startup","takeover_refused:"+decision);
                        // Never kill the other instance, but still start if its owner already died (abandoned mutex).
                        try{if(mutex.WaitOne(0))ownsMutex=true;}catch(AbandonedMutexException){ownsMutex=true;}
                    }
                    if(decision==TakeoverDecision.Allow){
                        previousVersion=running!=null?running.Version:null;
                        stop.Request();
                        var waitClock=Stopwatch.StartNew();
                        while(waitClock.ElapsedMilliseconds<5000){
                            try{
                                if(mutex.WaitOne(200)){ownsMutex=true;tookOver=true;break;}
                            }catch(AbandonedMutexException){
                                ownsMutex=true;tookOver=true;break;
                            }
                        }
                    }
                }
                if(!ownsMutex){PanelStartup.Forward(request,signal,updated);return;}
                int currentPid=0;
                try{
                    currentPid=Process.GetCurrentProcess().Id;
                    RunningInstanceState.Save(DeviceSettings.DataDirectory,currentPid,Application.ExecutablePath,AppRuntime.Version);
                }catch(Exception ex){
                    SafeDiagnostic.Transition("startup","instance_state_init_failed:"+ex.GetType().Name);
                }
                try{
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                    Application.ThreadException+=delegate(object s,System.Threading.ThreadExceptionEventArgs te){LogUnhandledException("ui_thread_exception",te.Exception);};
                    AppDomain.CurrentDomain.UnhandledException+=delegate(object s,UnhandledExceptionEventArgs ue){LogUnhandledException("domain_unhandled_exception",ue.ExceptionObject as Exception);};
                    Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
                    DialogVisibility.ConsumeStartupShowCommand();
                    var context=new TrayContext(request==PanelOpenRequest.Launcher);context.ListenForShowRequest(signal);context.ListenForShowRequest(updated,true);context.ListenForExitRequest(stop);
                    if(tookOver)context.NotifyTakeover(previousVersion);
                    if(request==PanelOpenRequest.Updated)updated.Request();
                    Application.Run(context);
                }finally{
                    if(currentPid>0)RunningInstanceState.TryDelete(DeviceSettings.DataDirectory,currentPid);
                    if(ownsMutex){
                        try{mutex.ReleaseMutex();}
                        catch(ApplicationException ex){SafeDiagnostic.Transition("startup","mutex_release_failed:"+ex.GetType().Name);}
                    }
                }
            }
        }
        static void LogUnhandledException(string kind,Exception ex) {
            SafeDiagnostic.LogUnhandled(kind,ex);
        }
    }
}
