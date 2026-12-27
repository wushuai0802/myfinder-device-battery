using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// UI-only fixtures: no real generic worker, HID, audio write or settings save.
static class WirelessDpiUiTests {
    const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    static int checks;
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL: "+name);checks++;}
    static void Pump(Func<bool> done) {
        var watch=Stopwatch.StartNew();while(!done()&&watch.ElapsedMilliseconds<3000){Application.DoEvents();Thread.Sleep(2);}Check(done(),"fake readers settle");
    }
    static DpiConfig NativeDpi() {
        var result=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("fixture-native"),ActiveStage=7,TimestampUtc=DateTime.UtcNow};
        foreach(int value in new[]{400,800,1200,1600,2400,3200,4800,6400})result.Stages.Add(new DpiStage {XDpi=value,YDpi=value});return result;
    }
    static WirelessDevice Device(string suffix,string source="onboard",int[] stages=null) {
        return new WirelessDevice {Id="device-"+suffix.PadLeft(24,'0'),Name="Fixture GPW "+suffix,Kind="mouse",Percent=78,Provider="logitech",Transport="2.4G",Online=true,Fresh=true,ConnectionState="connected",SourceQuality="verified",MeasurementState="measured",ConfirmedAtUtc=DateTime.UtcNow.ToString("o"),Dpi=new WirelessDpi {Supported=true,CanSet=true,Current=800,Stages=stages??new[]{400,800,1600,3200},StageSource=source,CheckedAtUtc=DateTime.UtcNow.ToString("o"),TargetToken=new string(suffix[0],64)}};
    }
    static TrayContext Owner() {
        DeviceSettings.UseTransientConfiguration(new AudioBindings {PanelLayout="bar",RememberReadings=false,Theme="light",ReducedMotion=true,LowBatteryNotifications=false});
        var owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Battery=battery?new BatteryReading {Percent=80,TimestampUtc=DateTime.UtcNow}:null,Dpi=NativeDpi()};},
            delegate(int stage){throw new Exception("Unexpected native DPI write");},delegate{return new HeadsetReading {Connected=false,ConnectionVerified=true};},delegate{return new AudioReading {OperationSucceeded=true,Devices=new AudioDeviceChoice[0]};},false,
            delegate(string id){throw new Exception("Unexpected audio write");},delegate(bool mute){throw new Exception("Unexpected microphone write");},delegate(string id,int value){throw new Exception("Unexpected volume write");},delegate{return false;});
        Pump(delegate{return owner.Audio!=null&&!owner.IsRefreshing&&!owner.IsAudioBusy&&!owner.IsHeadsetRefreshing;});owner.NativeMousePresent=false;owner.GenericReady=true;owner.Dpi=NativeDpi();return owner;
    }
    static List<PopupControl> Controls(TrayContext owner,int height=1000){return PopupPages.Build(owner,new PopupNavigation(),false,WirelessLayout.Build(owner,0,height));}
    static PopupControl Stage(List<PopupControl> rows,string id,int value){return rows.Find(delegate(PopupControl row){return row.DeviceKey==id&&row.DpiValue==value;});}
    static bool Changed(Bitmap left,Bitmap right,RectangleF rectangle,float scale) {
        for(int y=Math.Max(0,(int)Math.Floor(rectangle.Top*scale));y<Math.Min(left.Height,(int)Math.Ceiling(rectangle.Bottom*scale));y++)for(int x=Math.Max(0,(int)Math.Floor(rectangle.Left*scale));x<Math.Min(left.Width,(int)Math.Ceiling(rectangle.Right*scale));x++)if(left.GetPixel(x,y)!=right.GetPixel(x,y))return true;return false;
    }
    static Bitmap Render(TrayContext owner,WirelessLayout layout,bool dark,float scale,PanelFeedback feedback) {
        var size=UiState.ScaleSize(layout.Size,scale);var image=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppPArgb);
        using(var graphics=Graphics.FromImage(image)){graphics.Clear(Color.Transparent);graphics.ScaleTransform(scale,scale);CompactRenderer.PaintWireless(graphics,owner,layout,dark,feedback);}return image;
    }
    static void CapabilityAndGeometry(TrayContext owner) {
        var gpw=Device("a");var ordinary=Device("b");ordinary.Dpi=null;var keyboard=Device("c");keyboard.Kind="keyboard";owner.WirelessDevices=new[]{gpw,ordinary,keyboard};
        var layout=WirelessLayout.Build(owner,0,1000);var rows=Controls(owner);
        Check(layout.All[0].Height==106&&layout.All[1].Height==66&&layout.All[2].Height==66,"only a supported mouse with its own stages expands the generic card");
        Check(rows.FindAll(delegate(PopupControl row){return row.DpiValue>0;}).Count==4&&Stage(rows,gpw.Id,800).Selected,"generic confirmed value is selected using the device model");
        Check(Stage(rows,gpw.Id,800).Enabled&&!Stage(rows,gpw.Id,1600).Selected&&Stage(rows,ordinary.Id,800)==null,"ordinary devices never inherit the native ATK DPI model or controls");
        Check(rows.TrueForAll(delegate(PopupControl row){return row.DpiValue<=0||row.Id>=3000&&row.TargetToken==gpw.Dpi.TargetToken;}),"generic DPI actions carry their own token and use a separate action range");
        bool disjoint=true;for(int i=0;i<rows.Count;i++)for(int j=i+1;j<rows.Count;j++)disjoint&=!rows[i].Rect.IntersectsWith(rows[j].Rect);Check(disjoint,"DPI stages, device header, refresh, volume and footer have disjoint hit areas");
        foreach(int count in new[]{1,4,5,8}) {
            var values=new[]{400,800,1200,1600,2400,3200,4800,6400};var stages=new int[count];Array.Copy(values,stages,count);gpw.Dpi.Stages=stages;gpw.Dpi.Current=stages[0];owner.WirelessDevices=new[]{gpw};layout=WirelessLayout.Build(owner,0,260);rows=Controls(owner,260);
            Check(layout.All[0].Height==(count>4?134:106)&&rows.FindAll(delegate(PopupControl row){return row.DpiValue>0;}).Count==count,"one to eight device stages reserve the correct compact DPI rows");
            if(count>4)Check(Stage(rows,gpw.Id,stages[4]).Rect.Top-Stage(rows,gpw.Id,stages[0]).Rect.Bottom==2,"wrapped generic DPI stages retain the specified two-pixel row gap");
            Check(layout.Size.Height<=260&&rows.TrueForAll(delegate(PopupControl row){return row.Rect.Left>=0&&row.Rect.Right<=260&&row.Rect.Bottom<=layout.Size.Height;}),"expanded DPI geometry fits the bounded 260-pixel popup");
        }
        gpw.Dpi.Stages=new int[0];Check(WirelessLayout.Build(owner,0,1000).All[0].Height==66,"a supported read without a stage list does not create an empty DPI row");
        gpw.Dpi.Stages=new[]{400,800,1600,3200};gpw.Dpi.Current=800;gpw.Dpi.Supported=false;Check(WirelessLayout.Build(owner,0,1000).All[0].Height==66&&Controls(owner).FindAll(delegate(PopupControl row){return row.DpiValue>0;}).Count==0,"unsupported DPI metadata leaves the original compact card unchanged");gpw.Dpi.Supported=true;
        owner.NativeMousePresent=true;owner.WirelessDevices=new[]{gpw};layout=WirelessLayout.Build(owner,0,1000);rows=Controls(owner);
        Check(layout.All[0].NativeMouse&&layout.All[0].Height==134&&layout.All[1].Height==106,"native ATK and generic GPW card sizes use independent stage lists");
        Check(rows.FindAll(delegate(PopupControl row){return row.Id>=10&&row.Id<18&&row.DeviceKey=="native:mouse";}).Count==8&&Stage(rows,gpw.Id,800).Selected,"adding generic DPI preserves all native ATK actions and confirmed state");owner.NativeMousePresent=false;
    }
    static void FreshnessAndSource(TrayContext owner) {
        var gpw=Device("a","quick");owner.WirelessDevices=new[]{gpw};var rows=Controls(owner);
        Check(Stage(rows,gpw.Id,800).Text.Contains("快捷DPI")&&Stage(rows,gpw.Id,800).Detail.Contains("不代表设备板载"),"quick values are described as software shortcuts rather than stored device presets");
        Check(WirelessLayout.DpiSubtitle(gpw,null,null).StartsWith("快捷DPI"),"the card subtitle distinguishes quick DPI");
        gpw.Dpi.StageSource="onboard";Check(WirelessLayout.DpiSubtitle(gpw,null,null).StartsWith("DPI ·"),"actual onboard presets retain the DPI label");
        var states=new Action[]{delegate{gpw.Dpi.CheckedAtUtc=DateTime.UtcNow.AddSeconds(-91).ToString("o");},delegate{gpw.ConnectionState="unconfirmed";},delegate{gpw.Online=false;},delegate{gpw.Dpi.TargetToken=null;},delegate{gpw.Dpi.Current=null;},delegate{gpw.Dpi.Error="DPI读取待确认";},delegate{gpw.Dpi.CanSet=false;}};
        foreach(var change in states) {
            gpw=Device("a");owner.WirelessDevices=new[]{gpw};change();rows=Controls(owner);var stage=Stage(rows,gpw.Id,1600);var refresh=rows.Find(delegate(PopupControl row){return row.Id>=2000&&row.Id<3000;});
            Check(stage!=null&&!stage.Enabled&&refresh!=null&&refresh.Enabled,"unconfirmed or read-only DPI disables writes while keeping read refresh available");
            Check(PopupPages.Hit(rows,new PointF(stage.Rect.Left+stage.Rect.Width/2,stage.Rect.Top+stage.Rect.Height/2))==null,"disabled DPI cannot be activated by pointer hit testing");
        }
        gpw=Device("a");gpw.Fresh=false;gpw.ConfirmedAtUtc=DateTime.UtcNow.AddMinutes(-4).ToString("o");owner.WirelessDevices=new[]{gpw};
        Check(Stage(Controls(owner),gpw.Id,1600).Enabled,"battery history does not replace independent fresh DPI evidence");
        gpw.Dpi.StageSource="quick";gpw.Dpi.CheckedAtUtc=DateTime.UtcNow.AddMinutes(-4).ToString("o");
        Check(!WirelessLayout.DpiFresh(gpw)&&WirelessLayout.DpiSubtitle(gpw,null,null)=="快捷DPI · 上次 800","stale quick DPI subtitle exposes stale current value and shortcut source");
        var compx=Device("c");compx.Provider="pulsar";owner.WirelessDevices=new[]{compx};
        Check(Stage(Controls(owner),compx.Id,1600).Enabled&&Stage(Controls(owner),compx.Id,800).Selected&&WirelessLayout.DpiSubtitle(compx,null,null).StartsWith("DPI ·"),"pulsar uses the existing onboard row, selection and switch controls");
        compx.ModelSource="pack";Check(!Stage(Controls(owner),compx.Id,1600).Enabled,"pack-origin pulsar cannot activate a DPI stage");
        var readOnlyGpw=Device("r","onboard",new[]{400,800,1600,3200});readOnlyGpw.Dpi.CanSet=false;readOnlyGpw.Dpi.Current=1600;readOnlyGpw.Dpi.TargetToken=null;readOnlyGpw.Dpi.Error=null;owner.WirelessDevices=new[]{readOnlyGpw};
        var roRows=Controls(owner);var roCurrent=Stage(roRows,readOnlyGpw.Id,1600);var roOther=Stage(roRows,readOnlyGpw.Id,800);
        Check(WirelessLayout.DpiFresh(readOnlyGpw)&&WirelessLayout.DpiSubtitle(readOnlyGpw,null,null)=="DPI · 1600","read-only onboard DPI shows live current DPI without stale prefix or error");
        Check(roCurrent!=null&&roCurrent.Selected&&!roCurrent.Enabled&&roOther!=null&&!roOther.Selected&&!roOther.Enabled,"read-only onboard DPI highlights the current stage while disabling all stage writes");
        Check(PopupPages.Hit(roRows,new PointF(roCurrent.Rect.Left+roCurrent.Rect.Width/2,roCurrent.Rect.Top+roCurrent.Rect.Height/2))==null&&PopupPages.Hit(roRows,new PointF(roOther.Rect.Left+roOther.Rect.Width/2,roOther.Rect.Top+roOther.Rect.Height/2))==null,"read-only DPI stages cannot be clicked");
        using(var cc=new ControlCenterForm(owner,ControlCenterPage.Devices,null,null)){
            var item=cc.BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it){return it.Key==readOnlyGpw.Id;});
            Check(item!=null&&item.CurrentDpi==1600&&!item.HasWritableDpi,"Control Center reports fresh read-only DPI without writable stages");
        }
    }
    static void IdentityAndAccessibility(TrayContext owner) {
        var a=Device("a");var b=Device("b");owner.WirelessDevices=new[]{a,b};var rows=Controls(owner);var pressed=Stage(rows,a.Id,1600);string identity=pressed.StableKey;
        using(var host=new Form {ClientSize=new Size(520,800)}) {
            var handle=host.Handle;PopupControl invoked=null;int calls=0;
            var tree=new PopupAccessibility(host,delegate{return rows;},delegate{return pressed.Id;},delegate(PopupControl row){invoked=row;calls++;},delegate{return 1.75f;},delegate(PopupControl row){},null);
            var accessible=tree.GetChild(rows.IndexOf(pressed));var confirmed=tree.GetChild(rows.IndexOf(Stage(rows,a.Id,800)));
            Check((confirmed.State&AccessibleStates.Selected)!=0&&(accessible.State&AccessibleStates.Selected)==0&&accessible.Role==AccessibleRole.PushButton&&accessible.Name.Contains(a.Name),"MSAA identifies the mouse and actual confirmed stage without selecting a different target");
            owner.WirelessDevices=new[]{b,a};rows=Controls(owner);var moved=Stage(rows,a.Id,1600);
            Check(moved.Id!=pressed.Id&&moved.StableKey==identity&&PopupPages.SameAction(pressed,moved)&&!PopupPages.SameAction(pressed,rows.Find(delegate(PopupControl row){return row.Id==pressed.Id;})),"a device reorder cannot redirect a captured DPI action to the new occupant of its numeric slot");
            Check(PopupPages.ReconcileFocus(rows,identity,1)==moved,"keyboard focus follows device, value and token after a reorder");accessible.DoDefaultAction();
            Check(calls==1&&invoked.DeviceKey==a.Id&&invoked.DpiValue==1600&&invoked.TargetToken==a.Dpi.TargetToken,"accessible activation resolves the original device DPI action after a reorder");
            a.Dpi.Stages=new[]{3200,1600,800,400};rows=Controls(owner);Check(SameStageIdentity(rows,identity,a.Id,1600),"reordered stage values retain their logical action identity");
            a.Dpi.TargetToken=new string('c',64);rows=Controls(owner);accessible.DoDefaultAction();
            Check(calls==1&&PopupPages.FindStable(rows,identity)==null&&(accessible.State&AccessibleStates.Unavailable)!=0&&!PopupPages.SameAction(pressed,Stage(rows,a.Id,1600)),"a changed device target token retires old pointer and accessibility actions");
            owner.WirelessDevices=new[]{b};rows=Controls(owner);accessible.DoDefaultAction();Check(calls==1,"removing the original device cannot transfer its accessible action to another mouse");
            owner.WirelessDevices=new[]{a};a.Dpi.CheckedAtUtc=DateTime.UtcNow.AddMinutes(-4).ToString("o");rows=Controls(owner);var disabled=tree.GetChild(rows.IndexOf(Stage(rows,a.Id,1600)));disabled.DoDefaultAction();
            Check(calls==1&&(disabled.State&AccessibleStates.Unavailable)!=0,"stale DPI rejects accessible invocation as well as pointer hits");
        }
    }
    static bool SameStageIdentity(List<PopupControl> rows,string identity,string id,int value){var row=Stage(rows,id,value);return row!=null&&row.StableKey==identity;}
    static void PendingPresentation(TrayContext owner,string output) {
        var a=Device("a");var b=Device("b");owner.WirelessDevices=new[]{a,b};var layout=WirelessLayout.Build(owner,0,1000);var original=Controls(owner);
        var queue=(Queue<WirelessDpiRequest>)typeof(TrayContext).GetField("pendingWirelessDpi",Private).GetValue(owner);
        var blocked=typeof(TrayContext).GetField("wirelessDpiNeedsReconcile",Private);object previousBlocked=blocked.GetValue(owner);
        int epoch=(int)typeof(TrayContext).GetField("historyGeneration",Private).GetValue(owner);
        try {
            using(var before=Render(owner,layout,false,1.75f,new PanelFeedback())) {
                queue.Enqueue(new WirelessDpiRequest(a.Id,a.Dpi.TargetToken,1600,800,a.Provider,a.Kind,epoch));var rows=Controls(owner);var current=Stage(rows,a.Id,800);var pending=Stage(rows,a.Id,1600);
                Check(current.Selected&&pending.Busy&&!pending.Selected&&!pending.Enabled&&!current.Enabled&&a.Dpi.Current==800,"pending disables duplicate writes but preserves the actual confirmed value and separate target state");
                Check(Stage(rows,b.Id,1600).Enabled&&!Stage(rows,b.Id,1600).Busy,"pending DPI feedback remains isolated to the requested device");
                var labels=new List<DrawnLabel>();CompactRenderer.LabelObserver=labels.Add;
                try{using(var after=Render(owner,layout,false,1.75f,new PanelFeedback())) {
                    Check(Changed(before,after,pending.Rect,1.75f)&&!Changed(before,after,current.Rect,1.75f),"pending outline is distinct while the last confirmed selection keeps its visual highlight");
                    Check(labels.Exists(delegate(DrawnLabel label){return label.Text=="1600…";})&&!labels.Exists(delegate(DrawnLabel label){return label.Text=="800…";}),"only the generic pending target receives the existing ellipsis hint");
                    after.Save(Path.Combine(output,"pending-onboard-1.75-light.png"));
                }}finally{CompactRenderer.LabelObserver=null;}
                using(var after=Render(owner,layout,true,1.75f,new PanelFeedback()))after.Save(Path.Combine(output,"pending-onboard-1.75-dark.png"));
                Check(WirelessLayout.DpiSubtitle(a,owner.DesiredWirelessDpi(a.Id,a.Dpi.TargetToken),null).Contains("等待 1600"),"the subtitle names the pending target without replacing current DPI");
                a.Dpi.TargetToken=new string('c',64);rows=Controls(owner);
                Check(!owner.DesiredWirelessDpi(a.Id,a.Dpi.TargetToken).HasValue&&!Stage(rows,a.Id,1600).Busy,"a replacement target token cannot inherit the former token's pending state");
            }
            queue.Clear();blocked.SetValue(owner,true);var blockedRows=Controls(owner);
            Check(blockedRows.TrueForAll(delegate(PopupControl row){return row.DpiValue<=0||!row.Enabled&&!row.Selected;})&&owner.WirelessDpiFailure(b.Id,b.Dpi.TargetToken).Contains("待确认"),"unknown-result reconciliation suppresses current selection and offers a clear temporary status");
        }finally {queue.Clear();blocked.SetValue(owner,previousBlocked);}
    }
    static void Rendering(TrayContext owner,string output) {
        var gpw=Device("a","quick",new[]{400,800,1200,1600,2400,3200,4800,6400});gpw.Name="Fixture GPW 设备名称与长名称布局检查";owner.WirelessDevices=new[]{gpw};var layout=WirelessLayout.Build(owner,0,260);var rows=Controls(owner,260);var target=Stage(rows,gpw.Id,1600);
        foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f})foreach(bool dark in new[]{false,true})foreach(bool contrast in new[]{false,true}) {
            VisualDesign.HighContrastOverride=contrast;
            using(var baseline=Render(owner,layout,dark,scale,new PanelFeedback()))
            using(var hover=Render(owner,layout,dark,scale,new PanelFeedback {HoverAction=target.Id}))
            using(var pressed=Render(owner,layout,dark,scale,new PanelFeedback {PressedAction=target.Id}))
            using(var focused=Render(owner,layout,dark,scale,new PanelFeedback {KeyboardFocus=target.Id})) {
                Check(Changed(baseline,hover,target.Rect,scale)&&Changed(baseline,pressed,target.Rect,scale)&&Changed(baseline,focused,target.Rect,scale),"generic DPI has visible hover, press and keyboard focus at "+scale+" dark="+dark+" contrast="+contrast);
                Check(baseline.GetPixel((int)(130*scale),(int)((layout.VolumeTop-4)*scale)).A==0,"expanded generic DPI preserves the transparent gap above global volume at "+scale);
                string suffix=scale.ToString(System.Globalization.CultureInfo.InvariantCulture)+(dark?"-dark":"-light")+(contrast?"-contrast":"");baseline.Save(Path.Combine(output,"quick-eight-"+suffix+".png"));
            }
        }
        VisualDesign.HighContrastOverride=null;gpw.Dpi.StageSource="onboard";gpw.Dpi.Stages=new[]{400,800,1600,3200};layout=WirelessLayout.Build(owner,0,260);
        foreach(bool dark in new[]{false,true})using(var image=Render(owner,layout,dark,1.75f,new PanelFeedback()))image.Save(Path.Combine(output,"onboard-four-1.75"+(dark?"-dark":"-light")+".png"));
    }
    static void DpiControlToggle(TrayContext owner,string output) {
        var gpw=Device("a","onboard",new[]{400,800,1600,3200});
        owner.WirelessDevices=new[]{gpw};
        var pref=DeviceSettings.Current;
        Check(pref.DpiControlEnabled,"DPI control is enabled by default");
        Check(owner.CanSetWirelessDpi(gpw.Id,gpw.Dpi.TargetToken),"wireless DPI is writable while DPI control is enabled");
        try {
            pref.DpiControlEnabled=false;DeviceSettings.UseTransientConfiguration(pref);
            owner.ConfigurationChanged(false);
            Check(!owner.CanSetWirelessDpi(gpw.Id,gpw.Dpi.TargetToken),"disabling DPI control blocks wireless DPI writes");
            Check(WirelessLayout.DpiStageCount(gpw)==0,"disabling DPI control hides wireless mouse DPI stage count");
            Check(VisualDesign.MouseCardHeight(owner.Dpi)==VisualDesign.GenericCardHeight,"disabling DPI control collapses native mouse card to generic height");
            foreach(string panelLayout in new[]{"bar","ring","grid"}) {
                pref.PanelLayout=panelLayout;DeviceSettings.UseTransientConfiguration(pref);
                var layout=WirelessLayout.Build(owner,0,1000);
                var mouseCard=layout.All.Find(delegate(WirelessCard c){return c.Id==gpw.Id;});
                Check(mouseCard!=null&&(panelLayout=="grid"||mouseCard.Height==VisualDesign.GenericCardHeight),"disabled DPI collapses wireless mouse card height in "+panelLayout);
                if(panelLayout=="grid")Check(!layout.Grid.Groups.Exists(delegate(GridControlGroup g){return !g.Audio;}),"disabled DPI removes grid DPI control groups");
                var rows=PopupPages.Build(owner,new PopupNavigation(),false,layout);
                Check(!rows.Exists(delegate(PopupControl r){return r.DpiValue>0||(r.Id>=10&&r.Id<18);}),"disabled DPI removes all stage controls in "+panelLayout);
            }
            using(var cc=new ControlCenterForm(owner,ControlCenterPage.Settings,null,null)){
                var toggle=cc.Controls.Find("DpiControlSettingRow",true);
                Check(toggle!=null&&toggle.Length==1,"Control Center Settings exposes DPI control toggle");
            }
            Check(owner.DiagnosticSummary().Contains("鼠标DPI控制：已关闭"),"diagnostic summary reports disabled DPI control state");
            string path=Path.Combine(output,"dpi-toggle-settings.json");
            DeviceSettings.SaveBindings(path,pref);
            var loaded=DeviceSettings.LoadBindings(path);
            Check(!loaded.DpiControlEnabled&&!loaded.Clone().DpiControlEnabled,"disabled DPI control persists across save/load and clone");
            File.WriteAllText(path,"{\"SchemaVersion\":1}");
            Check(DeviceSettings.LoadBindings(path).DpiControlEnabled,"legacy settings file missing DpiControlEnabled defaults to enabled");
        } finally {
            pref.PanelLayout="bar";pref.DpiControlEnabled=true;DeviceSettings.UseTransientConfiguration(pref);
            owner.ConfigurationChanged(false);
        }
        Check(owner.CanSetWirelessDpi(gpw.Id,gpw.Dpi.TargetToken)&&WirelessLayout.DpiStageCount(gpw)==4,"re-enabling DPI control restores stages and writability");
    }
    static void CustomDpiStagesAndSync(TrayContext owner,string output) {
        // 1. Parser accepts 1-6 custom values with comma/Chinese comma/space/slash, snaps step, rejects >6 or out of range
        int[] parsed; bool adjusted; string err;
        Check(WirelessLayout.TryParseCustomDpiStages("800，1600 / 3200",100,20000,50,null,out parsed,out adjusted,out err)&&parsed.Length==3&&parsed[0]==800&&parsed[1]==1600&&parsed[2]==3200&&!adjusted,
            "#1985: TryParseCustomDpiStages parses 3 custom stages across mixed separators");
        Check(WirelessLayout.TryParseCustomDpiStages("824, 1600, 1600",100,20000,50,null,out parsed,out adjusted,out err)&&parsed.Length==2&&parsed[0]==800&&parsed[1]==1600&&adjusted,
            "#1985: TryParseCustomDpiStages snaps to step and deduplicates");
        Check(!WirelessLayout.TryParseCustomDpiStages("100,200,300,400,500,600,700",100,20000,50,null,out parsed,out adjusted,out err),
            "#1985: TryParseCustomDpiStages rejects >6 custom stages");
        Check(!WirelessLayout.TryParseCustomDpiStages("400, 900",100,20000,50,new[]{400,800,1600,3200},out parsed,out adjusted,out err),
            "#1985: TryParseCustomDpiStages restricts read-only-stage mice to hardware onboard stages");
        Check(WirelessLayout.TryParseCustomDpiStages("800, 1600, 3200",100,20000,50,new[]{400,800,1600,3200},out parsed,out adjusted,out err)&&parsed.Length==3,
            "#1985: TryParseCustomDpiStages allows choosing a 3-stage subset on onboard-only mice");

        // 2. EffectiveDpiStages resolves custom 3 stages across editable & onboard mice and restores defaults when cleared
        var editable=Device("a","quick",new[]{400,800,1600,3200});
        editable.Dpi.CanEditValue=true;
        editable.Dpi.MinDpi=100;editable.Dpi.MaxDpi=20000;editable.Dpi.StepDpi=50;
        owner.WirelessDevices=new[]{editable};
        var pref=DeviceSettings.Current.Clone();
        try {
            pref.SetDeviceCustomDpiStages(editable.Id,new[]{800,1200,2400});
            DeviceSettings.UseTransientConfiguration(pref);
            int[] eff=WirelessLayout.EffectiveDpiStages(editable,pref);
            Check(eff.Length==3&&eff[0]==800&&eff[1]==1200&&eff[2]==2400&&WirelessLayout.DpiStageCount(editable)==3&&WirelessLayout.DpiLabel(editable)=="自定义DPI",
                "#1985: EffectiveDpiStages exposes user's 3 custom stages (including arbitrary 1200/2400 on editable mouse)");

            var rows=Controls(owner);
            Check(Stage(rows,editable.Id,1200)!=null&&Stage(rows,editable.Id,400)==null,
                "#1985: PopupPages renders custom 1200 DPI chip and omits removed 400 DPI chip");

            // Clicking custom value 1200 (not in hardware [400,800,1600,3200]) routes through mode="value"
            var pendingField=typeof(TrayContext).GetField("pendingWirelessDpi",BindingFlags.NonPublic|BindingFlags.Instance);
            var queue=(Queue<WirelessDpiRequest>)pendingField.GetValue(owner);
            var busyField=typeof(TrayContext).GetField("genericBusy",BindingFlags.NonPublic|BindingFlags.Instance);
            var workerField=typeof(TrayContext).GetField("genericWorker",BindingFlags.NonPublic|BindingFlags.Instance);
            int prevBusy=(int)busyField.GetValue(owner);
            object prevWorker=workerField.GetValue(owner);
            string fakeEng=Path.Combine(output,"fake-engine");
            Directory.CreateDirectory(Path.Combine(fakeEng,"runtime"));
            File.WriteAllText(Path.Combine(fakeEng,"server.py"),"");
            File.WriteAllText(Path.Combine(fakeEng,"runtime","python.exe"),"");
            using(var stubWorker=new GenericBatteryWorker(fakeEng,false)) {
                workerField.SetValue(owner,stubWorker);
                busyField.SetValue(owner,1);
                try {
                    queue.Clear();
                    owner.SelectWirelessDpi(editable.Id,editable.Dpi.TargetToken,1200);
                    Check(queue.Count==1,"#1985: SelectWirelessDpi enqueues custom DPI value not in hardware stages when CanEditValue=true");
                    var req=queue.Peek();
                    Check(req.Mode=="value"&&req.Dpi==1200,"#1985: custom DPI click routes through Contract A value mode cleanly");
                } finally {
                    queue.Clear();
                    busyField.SetValue(owner,prevBusy);
                    workerField.SetValue(owner,prevWorker);
                }
            }

            // Persistence & XML type guard
            string cfgPath=Path.Combine(output,"custom-dpi-settings.json");
            DeviceSettings.SaveBindings(cfgPath,pref);
            var reloaded=DeviceSettings.LoadBindings(cfgPath);
            int[] savedStages=reloaded.CustomDpiStagesForDevice(editable.Id);
            Check(savedStages!=null&&savedStages.Length==3&&savedStages[1]==1200,"#1985: DeviceCustomDpiStages survives SaveBindings/LoadBindings");
            File.WriteAllText(cfgPath,"{\"SchemaVersion\":1,\"DeviceCustomDpiStages\":\"bad\"}");
            Check(DeviceSettings.LoadBindings(cfgPath).DeviceCustomDpiStages.Count==0,"#1985: malformed DeviceCustomDpiStages JSON is stripped safely");

            // CustomDpiStagesDialog constructs and validates live
            using(var dlg=new CustomDpiStagesDialog("GPW4\r\n",new[]{800,1200,2400},editable.Dpi.Stages,true,100,20000,50)) {
                Check(dlg.Input.Text=="800, 1200, 2400"&&dlg.HintLabel.Text.Contains("3 个档位"),"#1985: CustomDpiStagesDialog initializes with current custom stages");
                Check(dlg.HintLabel.MaximumSize.Width>=120,"CustomDpiStagesDialog binds HintLabel MaximumSize for wrapping");
                Check(dlg.HintLabel.Font!=null&&dlg.HintLabel.Font.SizeInPoints<11f,"CustomDpiStagesDialog renders HintLabel with description font rather than title font");
                dlg.Input.Text="100,200,300,400,500,600,700";
                Check(dlg.HintLabel.Text.Contains("最多支持设置 6 个"),"#1985: CustomDpiStagesDialog displays live validation error for >6 stages");
            }
            // CustomDpiStagesDialog rejects non-empty custom values when !canEditValue and hardwareStages is empty/null
            using(var roDlg=new CustomDpiStagesDialog("ReadOnlyMouse",new[]{800},new int[0],false,100,20000,50)) {
                Check(roDlg.HintLabel.Text.Contains("未提供可选板载档位"),"CustomDpiStagesDialog rejects custom stages when non-editable device has no hardware stages");
                Control[] saveBtns=roDlg.Controls.Find("CustomDpiSaveButton",true);
                Check(saveBtns.Length==1&&!saveBtns[0].Enabled,"CustomDpiStagesDialog disables Save when non-editable device has no hardware stages");
                roDlg.Input.Text="";
                Check(saveBtns[0].Enabled,"CustomDpiStagesDialog still allows blank reset when non-editable device has no hardware stages");
            }
            // InlineDpiEditPopup runs initial validation in constructor for out-of-range / off-step initialValue
            using(var invalidInit=new InlineDpiEditPopup(new Rectangle(100,100,40,20),50,100,20000,50,true,1f,null,null)) {
                Check(!invalidInit.IsInputValid,"InlineDpiEditPopup validates out-of-range initialValue in constructor");
            }
            using(var snappedInit=new InlineDpiEditPopup(new Rectangle(100,100,40,20),825,100,20000,50,true,1f,null,null)) {
                Control[] hints=snappedInit.Controls.Find("InlineDpiHintLabel",true);
                Check(snappedInit.IsInputValid&&hints.Length==1&&hints[0].Text.Contains("将对齐至 800"),"InlineDpiEditPopup displays step-snap hint immediately for off-step initialValue");
            }
            // InlineDpiEditPopup non-finite dpiScale clamping and post-Dispose callback suppression
            int cancelCalls=0;
            foreach(float badScale in new[]{Single.NaN,Single.PositiveInfinity,Single.NegativeInfinity,0f,99f}) {
                var popup=new InlineDpiEditPopup(new Rectangle(100,100,40,20),800,100,20000,50,true,badScale,null,delegate{cancelCalls++;});
                Check(popup.Width>=120&&popup.Width<=720&&popup.Height>=44&&popup.Height<=200,"InlineDpiEditPopup normalizes dpiScale="+badScale+" safely");
                popup.Dispose();
                popup.Dispose();
                popup.CancelAndClose();
                Check(!popup.CommitAndClose(),"disposed InlineDpiEditPopup suppresses CommitAndClose and CancelAndClose");
                popup.InputText="1600";
                Check(popup.InputText=="","disposed InlineDpiEditPopup InputText getter/setter stay safe without throwing");
            }
            Check(cancelCalls==0,"disposing InlineDpiEditPopup directly suppresses onCancel callback");

            // Closing InlineDpiEditPopup via Close() (Alt+F4 / WM_CLOSE path) invokes onCancel exactly once; Commit/Cancel never double-fire
            int closeCancels=0;
            using(var closePop=new InlineDpiEditPopup(new Rectangle(100,100,40,20),800,100,20000,50,true,1f,null,delegate{closeCancels++;})) {
                closePop.Opacity=0;closePop.Show();Application.DoEvents();
                closePop.Close();Application.DoEvents();
            }
            Check(closeCancels==1,"closing InlineDpiEditPopup via Close()/WM_CLOSE fires onCancel exactly once");

            int commitCalls=0,commitCancels=0,committedDpi=0;
            using(var commitPop=new InlineDpiEditPopup(new Rectangle(100,100,40,20),800,100,20000,50,true,1f,delegate(int v,bool s){commitCalls++;committedDpi=v;},delegate{commitCancels++;})) {
                commitPop.Opacity=0;commitPop.Show();Application.DoEvents();
                commitPop.InputText="1600";
                Check(commitPop.CommitAndClose(),"CommitAndClose succeeds on live shown popup");
                Application.DoEvents();
            }
            Check(commitCalls==1&&committedDpi==1600&&commitCancels==0,"CommitAndClose invokes onCommit once and never triggers onCancel during FormClosed");

            int explicitCancels=0;
            using(var cancelPop=new InlineDpiEditPopup(new Rectangle(100,100,40,20),800,100,20000,50,true,1f,null,delegate{explicitCancels++;})) {
                cancelPop.Opacity=0;cancelPop.Show();Application.DoEvents();
                cancelPop.CancelAndClose();Application.DoEvents();
            }
            Check(explicitCancels==1,"CancelAndClose invokes onCancel exactly once without double-firing on FormClosed");

            // InlineDpiEditValidator step alignment when (hi - lo) % step != 0 and consistent AwayFromZero midpoint snapping
            int snapVal; bool wasSnap; string valErr;
            Check(InlineDpiEditValidator.TryValidate("65535",50,65535,50,out snapVal,out wasSnap,out valErr)&&snapVal==65500&&wasSnap,
                "TryValidate aligns upper bound to max step-aligned multiple when (hi - lo) % step != 0");
            Check(InlineDpiEditValidator.TryValidate("1025",100,20000,50,out snapVal,out wasSnap,out valErr)&&snapVal==1000&&wasSnap,
                "TryValidate keeps 1025 on the existing midpoint-to-even rule (1000), same as shortcut stages and hid_guard");
            Check(InlineDpiEditValidator.TryValidate("1075",100,20000,50,out snapVal,out wasSnap,out valErr)&&snapVal==1100&&wasSnap,
                "TryValidate rounds 1075 midpoint to even (1100)");

            // Duplicate onboard values (Razer V4 [800,800,1600]) edit the slot at the shown position, not the first match
            var dupDevice=Device("d",stages:new[]{800,800,1600});
            Check(WirelessLayout.HardwareStageIndex(dupDevice,1,800)==1&&WirelessLayout.HardwareStageIndex(dupDevice,0,800)==0&&WirelessLayout.HardwareStageIndex(dupDevice,2,1600)==2,
                "HardwareStageIndex keeps the positional slot for repeated onboard DPI values");
            Check(WirelessLayout.HardwareStageIndex(dupDevice,1,1600)==2&&WirelessLayout.HardwareStageIndex(dupDevice,5,800)==0&&WirelessLayout.HardwareStageIndex(dupDevice,0,999)==-1,
                "HardwareStageIndex falls back to value lookup when the position does not hold that value");

            // Shared SanitizeDeviceName strips controls, Bidi overrides/marks, and lone surrogates while keeping valid pairs
            string validPair="\uD83D\uDDB1"; // U+1F5B1 computer mouse
            string sanitized=InlineDpiEditValidator.SanitizeDeviceName("GPW4\r\n\u202E\u200F\u2066\u061C\uD800"+validPair+"\uDC00\x85");
            Check(sanitized=="GPW4"+validPair,"SanitizeDeviceName strips controls, Bidi marks/overrides, and lone surrogates while preserving valid surrogate pairs");
            Check(InlineDpiEditValidator.SanitizeDeviceName("\u202E\u200F\uDC00\uD800")=="鼠标",
                "SanitizeDeviceName falls back to default label when only unsafe chars remain");
        } finally {
            pref.SetDeviceCustomDpiStages(editable.Id,null);
            DeviceSettings.UseTransientConfiguration(pref);
        }
        Check(WirelessLayout.DpiStageCount(editable)==4&&!WirelessLayout.HasCustomDpiStages(editable),
            "#1985: clearing custom DPI stages restores hardware defaults");
    }
    // ---- WP-22: device controls, web yield, USB link and low-battery eco ----
    // The "python.exe" of these fixtures is a copy of this executable: JSON only, no engine, no HID.
    const string CtlA="device-0000000000000000000000a1",CtlB="device-0000000000000000000000b1",CtlC="device-0000000000000000000000c1";
    const string PhysShared="device-0000000000000000000000f1",PhysOther="device-0000000000000000000000f2";
    static readonly string CtlToken=new string('c',64);
    static string Q(string value){return value==null?"null":"\""+value+"\"";}
    static string ControlsJson(int hz,int backlight,string token,string stamp,string extra="") {
        return "{\"supported\":true,\"pollingRatesHz\":[1000,500,4000,8000,500,9000],\"currentPollingHz\":"+hz+",\"canSetPollingRate\":true,\"onboardMode\":\"host\",\"canSwitchOnboardMode\":true,\"onboardPreflightOk\":false,\"onboardPreflightReason\":\"onboard_buttons_blank\",\"activeProfileSlot\":1,\"profileSlotCount\":3,\"enabledProfileSlots\":[1,3],\"canSwitchProfileSlot\":true,\"canPersistOnboardDpi\":true,\"keyLayoutMode\":\"win\",\"canSwitchKeyLayout\":true,\"backlightLevel\":"+backlight+",\"maxBacklightLevel\":5,\"canSetBacklight\":true,\"webDriverUrl\":\"https://control.openmouse.app/\",\"webDriverLabel\":\"OpenMouse\",\"targetToken\":"+Q(token)+",\"checkedAtUtc\":"+Q(stamp)+",\"error\":null"+extra+"}";
    }
    static string ControlDevice(string id,string physical,string controls,int percent=15,bool charging=false,string extra="") {
        string now=DateTime.UtcNow.ToString("o");
        return "{\"id\":"+Q(id)+",\"physicalId\":"+Q(physical)+",\"name\":\"Fixture Pro\",\"kind\":\"mouse\",\"provider\":\"logitech\",\"transport\":\"USB / 2.4G\",\"percent\":"+percent+",\"charging\":"+(charging?"true":"false")+",\"fresh\":true,\"online\":true,\"sourceQuality\":\"device\",\"connectionState\":\"connected\",\"confirmedAtUtc\":"+Q(now)+extra+(controls==null?"":",\"controls\":"+controls)+"}";
    }
    static string ControlFrame(string devices,long request=1,int generation=1,string result=null,string dpiResult=null){return "{\"schema\":2,\"requestId\":"+request+",\"generation\":"+generation+",\"complete\":true,\"devices\":["+devices+"],\"health\":[],\"errors\":[]"+(result==null?"":",\"controlResult\":"+result)+(dpiResult==null?"":",\"dpiResult\":"+dpiResult)+"}";}
    static string DpiJson(int current,string stages,string token,string stamp){return ",\"dpi\":{\"supported\":true,\"canSet\":true,\"canEditValue\":false,\"current\":"+current+",\"stages\":["+stages+"],\"stageSource\":\"onboard\",\"checkedAtUtc\":"+Q(stamp)+",\"targetToken\":"+Q(token)+",\"error\":null}";}
    static WirelessDevice ParseControls(string controls,string extra=""){return GenericBatteryWorker.Parse(ControlFrame(ControlDevice(CtlA,PhysShared,controls,15,false,extra))).Devices[0];}
    static string Match(string json,string pattern){return System.Text.RegularExpressions.Regex.Match(json,pattern).Groups[1].Value;}
    static void FakeControlWorker() {
        string folder=Directory.GetParent(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).FullName,mode=Path.GetFileName(folder);int hz=4000,backlight=3,dpiA=800,dpiC=1200;
        string state=Path.Combine(folder,"state.txt");
        using(var input=new StreamReader(Console.OpenStandardInput(),System.Text.Encoding.UTF8))using(var output=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false)){AutoFlush=true}) {
            string line;while((line=input.ReadLine())!=null) {
                File.AppendAllText(Path.Combine(folder,"commands.log"),line+"\n");
                long request=Int64.Parse(Match(line,"\"requestId\":([0-9]+)"));int generation=Int32.Parse(Match(line,"\"generation\":([0-9]+)"));string result=null;
                int percent=15;bool charging=false;if(File.Exists(state)){string text=File.ReadAllText(state);charging=text.StartsWith("+");percent=Int32.Parse(text.TrimStart('+'));}
                if(line.Contains("\"command\":\"set_control\"")) {
                    if(mode.StartsWith("timeout")){Thread.Sleep(30000);return;}
                    string op=Match(line,"\"op\":\"([a-z_]+)\""),raw=Match(line,"\"value\":([^,}]+)[,}]");
                    bool unknown=mode.StartsWith("unknown"),refuse=mode.StartsWith("refuse");string confirmed=mode.StartsWith("mismatch")?"500":raw;
                    if(!refuse&&!unknown){if(op=="set_polling_rate")hz=Int32.Parse(raw);if(op=="set_backlight")backlight=Int32.Parse(raw);}
                    result="{\"deviceId\":"+Q(Match(line,"\"deviceId\":\"([^\"]+)\""))+",\"targetToken\":"+Q(Match(line,"\"targetToken\":\"([^\"]+)\""))+",\"op\":"+Q(op)+",\"requestedValue\":"+raw+",\"confirmedValue\":"+(unknown||refuse?"null":confirmed)+",\"success\":"+(unknown||refuse?"false":"true")+",\"outcomeUnknown\":"+(unknown?"true":"false")+",\"error\":"+(unknown?"\"outcome_unknown\"":refuse?"\"control_rejected\"":"null")+",\"checkedAtUtc\":"+Q(DateTime.UtcNow.ToString("o"))+"}";
                }
                string stamp=DateTime.UtcNow.ToString("o");
                if(mode.StartsWith("dpi")) {
                    string dpiResult=null;
                    if(line.Contains("\"command\":\"set_dpi\"")) {
                        string id=Match(line,"\"deviceId\":\"([^\"]+)\"");int dpi=Int32.Parse(Match(line,"\"dpi\":([0-9]+)"));if(id==CtlA)dpiA=dpi;else dpiC=dpi;
                        dpiResult="{\"deviceId\":"+Q(id)+",\"targetToken\":"+Q(Match(line,"\"targetToken\":\"([^\"]+)\""))+",\"requestedDpi\":"+dpi+",\"confirmedDpi\":"+dpi+",\"success\":true,\"outcomeUnknown\":false,\"error\":null,\"checkedAtUtc\":"+Q(stamp)+"}";
                    }
                    output.WriteLine(ControlFrame(ControlDevice(CtlA,PhysShared,null,70,false,DpiJson(dpiA,"400,800",CtlToken,stamp))+","+ControlDevice(CtlC,PhysOther,null,80,false,DpiJson(dpiC,"800,1200,1600",CtlToken,stamp)),request,generation,null,dpiResult));
                    continue;
                }
                output.WriteLine(ControlFrame(ControlDevice(CtlA,PhysShared,ControlsJson(hz,backlight,CtlToken,stamp),percent,charging)+","+ControlDevice(CtlB,PhysShared,null,80)+","+ControlDevice(CtlC,PhysOther,null,80),request,generation,result));
            }
        }
    }
    static string ControlFolder(string output,string mode) {
        string folder=Path.Combine(output,mode+"-"+Guid.NewGuid().ToString("N").Substring(0,8));Directory.CreateDirectory(Path.Combine(folder,"runtime"));
        File.Copy(Assembly.GetExecutingAssembly().Location,Path.Combine(folder,"runtime","python.exe"));File.WriteAllText(Path.Combine(folder,"server.py"),"# fixture only");return folder;
    }
    static string[] Commands(string folder,string name){string path=Path.Combine(folder,"commands.log");return File.Exists(path)?Array.FindAll(File.ReadAllLines(path),delegate(string line){return line.Contains("\"command\":\""+name+"\"");}):new string[0];}
    static object Private_(object target,string name){return target.GetType().GetField(name,Private).GetValue(target);}
    static void ControlsParsing() {
        string now=DateTime.UtcNow.ToString("o");
        var c=ParseControls(ControlsJson(4000,3,CtlToken,now)).Controls;
        Check(c!=null&&String.Join(",",c.PollingRatesHz)=="500,1000,4000,8000"&&c.CurrentPollingHz==4000&&c.CanSetPollingRate&&c.TargetToken==CtlToken,"controls parse with sorted, de-duplicated and bounded polling rates");
        Check(c.OnboardMode=="host"&&c.OnboardPreflightOk==false&&c.OnboardPreflightReason=="onboard_buttons_blank"&&c.ProfileSlotCount==3&&c.EnabledProfileSlots.Length==2&&c.KeyLayoutMode=="win"&&c.BacklightLevel==3&&c.WebDriverLabel=="OpenMouse","every other control field reaches the model");
        Check(c.RequestError("set_polling_rate",1000)==null&&c.RequestError("set_polling_rate",2000)=="control_invalid_value"&&c.RequestError("set_polling_rate","1000")=="control_invalid_value"&&c.RequestError("format",1)=="control_unknown_op","only offered polling rates and known operations are valid");
        Check(c.RequestError("set_profile_slot",2)=="control_profile_slot_disabled"&&c.RequestError("set_profile_slot",3)==null&&c.RequestError("set_profile_slot",4)=="control_invalid_value","profile slots respect the enabled list");
        Check(c.RequestError("set_onboard_mode","onboard")=="onboard_buttons_blank"&&c.RequestError("set_onboard_mode","host")==null&&c.RequestError("persist_onboard_dpi",null)==null&&c.RequestError("persist_onboard_dpi",49)=="control_invalid_value"&&c.RequestError("set_backlight",6)=="control_invalid_value"&&c.RequestError("set_backlight",0)==null,"onboard memory needs a passed check; DPI and backlight are bounded");

        var live=ParseControls(ControlsJson(4000,3,CtlToken,now));string cache=ReadingCache.EncodeWireless(new[]{live});
        Check(!cache.Contains(CtlToken)&&!cache.Contains("canSetPollingRate\":true")&&!cache.Contains("canSetBacklight\":true"),"a serialized device never carries a control token or a write capability");
        Check(live.BatteryCacheCopy().Controls==null&&live.Controls.TargetToken==CtlToken,"battery history drops controls without touching the live device");
        string key=live.Key;live.Controls.CurrentPollingHz=1000;Check(live.Key!=key,"control changes refresh the presentation key");

        foreach(string bad in new[]{ControlsJson(4000,3,CtlToken,DateTime.UtcNow.AddSeconds(-91).ToString("o")),ControlsJson(4000,3,CtlToken,DateTime.UtcNow.AddSeconds(30).ToString("o")),ControlsJson(4000,3,"short",now),ControlsJson(4000,3,null,now),ControlsJson(4000,3,CtlToken,now).Replace("\"error\":null","\"error\":\"control_read_failed\"")}) {
            var expired=ParseControls(bad).Controls;Check(expired!=null&&expired.TargetToken==null&&!expired.CanSetPollingRate&&!expired.CanSetBacklight&&expired.CurrentPollingHz==4000,"expired, future, malformed or failed reads keep their values but lose every write");
        }
        Check(ParseControls(ControlsJson(4000,3,CtlToken,now),",\"modelSource\":\"pack\"").Controls==null,"device packs cannot introduce controls");
        Check(ParseControls("{\"supported\":true,\"webDriverUrl\":\"https://launcher.keychron.com/\",\"webDriverLabel\":\"Keychron Launcher\"}").Controls.WebDriverUrl=="https://launcher.keychron.com/","a portal-only device keeps its portal");

        foreach(string good in new[]{"https://control.openmouse.app","https://control.openmouse.app/","https://launcher.keychron.com/#/keymap","https://control.openmouse.app/a?b=1"})Check(WirelessControls.SafeWebDriverUrl(good)==good,"allowlisted portal "+good);
        foreach(string evil in new[]{null,"","http://control.openmouse.app/","https://evil.example/","https://control.openmouse.app.evil.example/","https://control.openmouse.app:443/","https://control.openmouse.app:8443/","https://user@control.openmouse.app/","https://control.openmouse.app@evil.example/","https://control.openmouse.app\\@evil.example/","HTTPS://CONTROL.OPENMOUSE.APP/","https://control.openmouse.app/\n","https://control.openmouse.app/ x","javascript:alert(1)","file:///c:/x"}) {
            Check(WirelessControls.SafeWebDriverUrl(evil)==null,"rejected portal "+evil);
        }
        Check(ParseControls(ControlsJson(4000,3,CtlToken,now).Replace("https://control.openmouse.app/","http://control.openmouse.app/")).Controls.WebDriverUrl==null,"the parser applies the client allowlist too");

        string claim="{\"deviceId\":"+Q(CtlA)+",\"targetToken\":"+Q(CtlToken)+",\"op\":\"set_polling_rate\",\"requestedValue\":1000,\"confirmedValue\":VALUE,\"success\":true,\"outcomeUnknown\":UNKNOWN,\"error\":null,\"checkedAtUtc\":"+Q(now)+"}";
        var ok=GenericBatteryWorker.Parse(ControlFrame("",1,1,claim.Replace("VALUE","1000").Replace("UNKNOWN","false"))).ControlResult;Check(ok.Success&&(int)ok.ConfirmedValue==1000,"a confirmed result is accepted");
        foreach(string bad in new[]{claim.Replace("VALUE","500").Replace("UNKNOWN","false"),claim.Replace("VALUE","null").Replace("UNKNOWN","false"),claim.Replace("VALUE","\"1000\"").Replace("UNKNOWN","false"),claim.Replace("VALUE","1000").Replace("UNKNOWN","true")}) {
            var result=GenericBatteryWorker.Parse(ControlFrame("",1,1,bad)).ControlResult;Check(!result.Success&&result.OutcomeUnknown,"a success claim without a matching read-back becomes an unknown outcome");
        }
    }
    static void ControlTransport(string output) {
        string folder=ControlFolder(output,"normal");
        using(var worker=new GenericBatteryWorker(folder,false,4000)) {
            Check(!worker.SetControl(CtlA,CtlToken,"set_polling_rate",1000).ControlResult.Success&&Private_(worker,"process")==null,"a control write needs a lease from a live poll");
            worker.Poll();
            Check(!worker.SetControl(CtlA,new string('d',64),"set_polling_rate",1000).ControlResult.Success&&!worker.SetControl(CtlA,CtlToken+"\n","set_polling_rate",1000).ControlResult.Success&&!worker.SetControl(CtlA,CtlToken,"set_polling_rate",2000).ControlResult.Success&&!worker.SetControl(CtlA,CtlToken,"erase",1).ControlResult.Success&&!worker.SetControl(CtlA,CtlToken,"set_polling_rate",1.5).ControlResult.Success&&!worker.SetControl(CtlB,CtlToken,"set_polling_rate",1000).ControlResult.Success&&Commands(folder,"set_control").Length==0,"wrong token, value, operation, type or device never reaches the engine");
            var set=worker.SetControl(CtlA,CtlToken,"set_polling_rate",1000);
            Check(set.ControlResult.Success&&set.Devices[0].Controls.CurrentPollingHz==1000&&Commands(folder,"set_control").Length==1,"a confirmed change succeeds once");
            Check(System.Text.RegularExpressions.Regex.IsMatch(Commands(folder,"set_control")[0],"^\\{\"command\":\"set_control\",\"requestId\":\\d+,\"generation\":1,\"deviceId\":\""+CtlA+"\",\"targetToken\":\""+CtlToken+"\",\"op\":\"set_polling_rate\",\"value\":1000,\"allowReadWithVendorApp\":\\{\\},\"fullscreenFrozen\":false\\}$"),"the control command has exactly the agreed shape");
            Check(worker.SetControl(CtlA,CtlToken,"set_key_layout","mac").ControlResult.OutcomeUnknown,"a reply whose live layout still differs is not confirmed");
        }
        folder=ControlFolder(output,"normal");
        using(var worker=new GenericBatteryWorker(folder,false,4000)) {
            worker.Poll();var leases=(System.Collections.IDictionary)Private_(worker,"controlLeases");var lease=leases[CtlA];
            lease.GetType().GetField("Checked",Private).SetValue(lease,DateTime.UtcNow.AddSeconds(-91));
            Check(worker.SetControl(CtlA,CtlToken,"set_polling_rate",1000).ControlResult.Error=="stale_target"&&Commands(folder,"set_control").Length==0,"a lease older than 90 seconds expires");
            worker.Poll();worker.Reset();Check(leases.Count==0&&!worker.SetControl(CtlA,CtlToken,"set_polling_rate",1000).ControlResult.Success,"a reset drops every control lease");
        }
        foreach(string mode in new[]{"unknown","mismatch","timeout"}) {
            folder=ControlFolder(output,mode);
            using(var worker=new GenericBatteryWorker(folder,false,mode=="timeout"?700:4000)) {
                worker.Poll();var result=worker.SetControl(CtlA,CtlToken,"set_polling_rate",1000);
                Check(!result.ControlResult.Success&&result.ControlResult.OutcomeUnknown,mode+" leaves the outcome unknown");
                Check(Array.Find(result.Devices??new WirelessDevice[0],delegate(WirelessDevice d){return d.Id==CtlA&&d.Controls.TargetToken!=null;})==null,mode+" reply offers no further write");
                Check(!worker.SetControl(CtlA,CtlToken,"set_polling_rate",1000).ControlResult.Success&&Commands(folder,"set_control").Length==1,mode+" is never retried and locks the device");
                Thread.Sleep(20);Check(worker.Poll().Devices[0].Controls.CanSetPollingRate,mode+" is unlocked by a newer read only");
            }
        }
    }
    static void WebYield(string output) {
        string folder=ControlFolder(output,"normal");
        using(var worker=new GenericBatteryWorker(folder,false,4000)) {
            worker.Poll();worker.PauseDevicePollingUntil(CtlA,DateTime.UtcNow.AddSeconds(90));
            int left=worker.GetWebYieldRemainingSeconds(CtlA);
            Check(left>=88&&left<=90&&worker.GetWebYieldRemainingSeconds(CtlB)==left&&worker.GetWebYieldRemainingSeconds(CtlC)==0,"the pause covers every device on the same receiver and nothing else");
            Check(String.Join(",",worker.GetPausedDeviceIds(DateTime.UtcNow))==CtlA&&Array.IndexOf(worker.GetPausedSkipIds(DateTime.UtcNow),PhysShared)>=0,"device and receiver ids are both skipped");
            worker.Poll(true);worker.Poll(true,CtlA);worker.Poll(true,null,null,false,PhysShared);worker.HotplugSync();worker.Poll(false,null,null,false,null,new[]{PhysOther});
            var polls=Commands(folder,"poll");Check(polls.Length==6&&Commands(folder,"hotplug_sync").Length==0,"every read during a pause is a poll");
            for(int i=1;i<polls.Length;i++)Check(polls[i].Contains("\"force\":false")&&polls[i].Contains("\"skipIdlePhysicalIds\":[")&&polls[i].Contains(CtlA)&&polls[i].Contains(PhysShared)&&!polls[i].Contains("\"deviceId\"")&&!polls[i].Contains("\"physicalId\""),"forced, targeted and hotplug reads all leave the paused receiver out");
            Check(polls[5].Contains(PhysOther),"the idle keyboard skip list is kept");
            Check(worker.SetControl(CtlA,CtlToken,"set_polling_rate",1000).ControlResult.Error=="device_paused"&&!worker.SetDpi(CtlB,CtlToken,800,400).DpiResult.Success&&Commands(folder,"set_control").Length+Commands(folder,"set_dpi").Length==0,"a paused receiver accepts no write");
            worker.Poll(true,CtlC);Check(Commands(folder,"poll")[6].Contains("\"deviceId\":\""+CtlC+"\""),"another receiver can still be read directly");
            Check(worker.ResumeDevicePolling(CtlB)&&worker.GetPausedDeviceIds(DateTime.UtcNow).Length==0&&!worker.ResumeDevicePolling(CtlA),"resuming any device of the receiver ends the pause");
            worker.Poll(true);Check(Commands(folder,"poll")[7].Contains("\"force\":true")&&!Commands(folder,"poll")[7].Contains("skipIdle"),"reads are normal again after resuming");
            worker.PauseDevicePollingUntil(CtlA,DateTime.UtcNow.AddMilliseconds(150));Thread.Sleep(200);Check(worker.GetWebYieldRemainingSeconds(CtlA)==0&&worker.GetPausedSkipIds(DateTime.UtcNow).Length==0,"a pause ends by itself");
            worker.PauseDevicePollingUntil(CtlA,DateTime.UtcNow.AddDays(1));Check(worker.GetWebYieldRemainingSeconds(CtlA)<=GenericBatteryWorker.MaxYieldSeconds,"a pause has an upper limit");
            worker.PauseDevicePollingUntil("bad\"id",DateTime.UtcNow.AddSeconds(90));Check(worker.GetPausedDeviceIds(DateTime.UtcNow).Length==1,"malformed ids are ignored");
        }
    }
    static void UsbLink() {
        Check(UsbLinkInspector.ParseEndpointIntervalUs(UsbLinkSpeed.High,1)==125&&UsbLinkInspector.ParseEndpointIntervalUs(UsbLinkSpeed.High,4)==1000&&UsbLinkInspector.ParseEndpointIntervalUs(UsbLinkSpeed.Super,2)==250&&UsbLinkInspector.ParseEndpointIntervalUs(UsbLinkSpeed.Full,1)==1000&&UsbLinkInspector.ParseEndpointIntervalUs(UsbLinkSpeed.Low,10)==10000,"endpoint intervals follow the USB speed");
        Check(UsbLinkInspector.ParseEndpointIntervalUs(UsbLinkSpeed.High,0)==null&&UsbLinkInspector.ParseEndpointIntervalUs(UsbLinkSpeed.High,17)==null&&UsbLinkInspector.ParseEndpointIntervalUs(UsbLinkSpeed.Unknown,1)==null,"invalid intervals give nothing");
        var raw=new byte[35+22];raw[0]=3;raw[23]=2;raw[27]=2;raw[31]=1;
        new byte[]{7,5,0x01,3,64,0,1}.CopyTo(raw,35);new byte[]{7,5,0x81,3,64,0,1}.CopyTo(raw,46);
        var high=UsbLinkInspector.ParseConnectionInfo(raw,raw.Length);
        Check(high.Speed==UsbLinkSpeed.High&&high.PeriodUs==125&&high.MaxPollingHz==8000,"bInterval 1 at high speed is 125 us and 8000 Hz");
        raw[31]=0;Check(!UsbLinkInspector.ParseConnectionInfo(raw,raw.Length).HasData&&!UsbLinkInspector.ParseConnectionInfo(raw,10).HasData&&!UsbLinkInspector.ParseConnectionInfo(null,0).HasData,"an empty port or a short reply is no data");
        raw[31]=1;raw[27]=200;Check(UsbLinkInspector.ParseConnectionInfo(raw,raw.Length).MaxPollingHz==8000,"a wrong pipe count cannot read past the reply");
        Check(UsbLinkInspector.RefineSpeed(UsbLinkSpeed.High,2)==UsbLinkSpeed.High&&UsbLinkInspector.RefineSpeed(UsbLinkSpeed.Super,1)==UsbLinkSpeed.Super&&UsbLinkInspector.RefineSpeed(UsbLinkSpeed.Super,5)==UsbLinkSpeed.SuperPlus,"only an operating faster link changes the speed");
        Check(UsbLinkInspector.CountExternalHubs(new[]{@"USB\ROOT_HUB30\4&1"})==0&&UsbLinkInspector.CountExternalHubs(new[]{@"USB\VID_05E3&PID_0608\5&1",@"USB\ROOT_HUB30\4&1"})==1&&UsbLinkInspector.CountExternalHubs(new[]{@"USB\VID_05E3&PID_0608\5&1"})==null&&UsbLinkInspector.CountExternalHubs(new[]{@"PCI\X"})==null,"hub depth is known only up to a root hub");

        high.HubDepth=0;var good=UsbLinkInspector.EvaluateLinkHealth(high,8000,true);
        Check(good.HasData&&!good.Bottleneck&&good.Notice==null&&good.Summary.Contains("480 Mbps")&&good.Summary.Contains("8000 Hz"),"a direct high-speed receiver is fine");
        var full=new UsbLinkSnapshot {Speed=UsbLinkSpeed.Full,BInterval=1,HubDepth=2};var slow=UsbLinkInspector.EvaluateLinkHealth(full,4000,true);
        Check(slow.Warning=="当前插在全速接口/分线器（硬件上限 1000 Hz），建议改插主板高速口"&&slow.Notice=="2.4G 接收器经过 2 级分线器，若偶发断连建议用延长座直插主板","a full-speed port with a 4000 Hz target warns, and hubs give a notice");
        Check(!UsbLinkInspector.EvaluateLinkHealth(full,1000,false).Bottleneck&&UsbLinkInspector.EvaluateLinkHealth(full,1000,false).Notice==null,"1000 Hz over a wired full-speed port is normal");
        Check(UsbLinkInspector.EvaluateLinkHealth(new UsbLinkSnapshot {Speed=UsbLinkSpeed.High,BInterval=4},4000,false).Bottleneck,"a 1 ms endpoint limits a fast port too");
        Check(!UsbLinkInspector.EvaluateLinkHealth(null,8000,true).HasData&&!UsbLinkInspector.EvaluateLinkHealth(UsbLinkSnapshot.Empty,8000,true).HasData&&!UsbLinkInspector.Inspect("nonsense").HasData&&!UsbLinkInspector.Inspect(PhysShared).HasData,"unknown or denied links stay silent");
    }
    static void EcoSettings(string output) {
        var eco=new LowBatteryEcoSettings();Check(!eco.Enabled&&eco.DropHighPollingTo1000Hz&&eco.TurnOffKeyboardBacklight&&eco.AutoRestoreOnCharge&&eco.RestoreThresholdPercent==50,"eco is off by default with its three options on");
        var bindings=new AudioBindings();bindings.LowBatteryEco.Enabled=true;bindings.LowBatteryEco.AutoRestoreOnCharge=false;bindings.LowBatteryEco.SavedPollingHz[CtlA]=4000;bindings.LowBatteryEco.SavedBacklightLevel[CtlB]=3;
        var clone=bindings.Clone();clone.LowBatteryEco.SavedPollingHz.Clear();Check(bindings.LowBatteryEco.SavedPollingHz.Count==1,"cloned settings do not share saved states");
        string path=Path.Combine(output,"eco.json");DeviceSettings.SaveBindings(path,bindings);var loaded=DeviceSettings.LoadBindings(path).LowBatteryEco;
        Check(loaded.Enabled&&!loaded.AutoRestoreOnCharge&&loaded.SavedPollingHz[CtlA]==4000&&loaded.SavedBacklightLevel[CtlB]==3&&loaded.SavedDeviceIds().Count==2,"eco settings survive a save and load");
        foreach(string bad in new[]{"[]","7","\"x\"","null","{\"Enabled\":\"yes\",\"RestoreThresholdPercent\":1.5,\"SavedPollingHz\":5}","{\"SavedPollingHz\":[{\"Key\":\""+CtlA+"\"},{\"Key\":\""+CtlA+"\",\"Value\":\"x\"},7,{\"Key\":\"evil\",\"Value\":4000},{\"Key\":\""+CtlB+"\",\"Value\":99999}]}","{\"SavedPollingHz\":[{\"Key\":\""+CtlA+"\",\"Value\":0},{\"Key\":\""+CtlA+"\",\"Value\":0}]}"}) {
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"MouseAlias\":\"Kept\",\"LowBatteryEco\":"+bad+"}");var repaired=DeviceSettings.LoadBindings(path);
            Check(repaired.MouseAlias=="Kept"&&!repaired.LowBatteryEco.Enabled&&repaired.LowBatteryEco.RestoreThresholdPercent==50&&repaired.LowBatteryEco.SavedPollingHz.Count==0,"malformed eco data is dropped without losing other settings: "+bad);
        }
        var guard=new LowBatteryEcoGuard();DateTime t=DateTime.UtcNow;
        Check(guard.Allows("a","op",t),"a first attempt is allowed");guard.Failed("a","op",t);
        Check(!guard.Allows("a","op",t.AddMinutes(29))&&guard.Allows("a","op",t.AddMinutes(30))&&guard.Allows("a","other",t)&&guard.Allows("b","op",t),"a failure cools down one device operation only");
        guard.Failed("a","op",t);Check(!guard.Allows("a","op",t.AddDays(1)),"a second failure stops automatic tries for the session");guard.Succeeded("a","op");Check(guard.Allows("a","op",t),"a success clears the record");
    }
    static TrayContext ControlTray(GenericBatteryWorker worker) {
        return new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Battery=null,Dpi=null};},delegate(int stage){throw new Exception("Unexpected native DPI write");},null,null,false,null,null,null,delegate{return false;},null,worker,null,null,delegate(AudioBindings next){DeviceSettings.UseTransientConfiguration(next);});
    }
    static void PumpLong(Func<bool> done,string name){var watch=Stopwatch.StartNew();while(!done()&&watch.ElapsedMilliseconds<8000){Application.DoEvents();Thread.Sleep(3);}Check(done(),name);}
    static void Settle(TrayContext tray){int quiet=0;PumpLong(delegate{quiet=tray.GenericScanning?0:quiet+1;return quiet>12;},"fixture worker settles");}
    static void Reread(TrayContext tray){tray.RefreshWireless();Settle(tray);}
    static void EcoLoop(string output) {
        var before=DeviceSettings.Current;
        try {
            var pref=new AudioBindings {RememberReadings=false,LowBatteryNotifications=false,ReducedMotion=true};pref.LowBatteryEco.Enabled=true;DeviceSettings.UseTransientConfiguration(pref);
            string folder=ControlFolder(output,"normal"),state=Path.Combine(folder,"state.txt");File.WriteAllText(state,"60");
            using(var worker=new GenericBatteryWorker(folder,false,4000)) {
                TrayContext tray=null;try {
                    tray=ControlTray(worker);PumpLong(delegate{return tray.WirelessDevices.Length==3;},"tray reads the fixture");Settle(tray);
                    Check(Commands(folder,"set_control").Length==0,"a healthy battery is left alone");
                    File.WriteAllText(state,"15");Reread(tray);var sets=Commands(folder,"set_control");
                    Check(sets.Length==2&&sets[0].Contains("\"set_polling_rate\",\"value\":1000")&&sets[1].Contains("\"set_backlight\",\"value\":0"),"a low battery drops polling and backlight once");
                    var eco=DeviceSettings.Current.LowBatteryEco;Check(eco.SavedPollingHz[CtlA]==4000&&eco.SavedBacklightLevel[CtlA]==3&&tray.IsDeviceInEco(CtlA),"the original values are saved");
                    Reread(tray);File.WriteAllText(state,"49");Reread(tray);Check(Commands(folder,"set_control").Length==2,"nothing repeats while the device is in eco and below the restore level");
                    File.WriteAllText(state,"+20");Reread(tray);sets=Commands(folder,"set_control");
                    Check(sets.Length==4&&sets[2].Contains("\"value\":4000")&&sets[3].Contains("\"value\":3")&&!tray.IsDeviceInEco(CtlA),"charging restores both values once and clears the record");
                    Reread(tray);Check(Commands(folder,"set_control").Length==4,"a charging low battery does not enter eco again");
                    File.WriteAllText(state,"15");Reread(tray);Check(Commands(folder,"set_control").Length==6&&tray.RestoreFromEcoForDevice(CtlA),"eco applies again after unplugging and can be undone by hand");
                    Settle(tray);Reread(tray);Check(Commands(folder,"set_control").Length==8&&!tray.IsDeviceInEco(CtlA),"a manual restore on a low battery is not undone by the next read");
                    Check(tray.TriggerEcoForDevice(CtlA),"one click still works");Settle(tray);Check(Commands(folder,"set_control").Length==10&&tray.IsDeviceInEco(CtlA),"one click applies both savings");

                    bool opened=false;Check(tray.PauseDeviceForWebDriver(CtlA,90,delegate{opened=true;})&&opened&&!tray.CanControlDevice(CtlA,CtlToken),"the page opens once the receiver is idle and controls pause");
                    int polls=Commands(folder,"poll").Length;tray.HandleMouseActivity(new MouseActivitySource(PhysShared,false,0x046d,0xc54d));Settle(tray);Check(Commands(folder,"poll").Length==polls,"moving a paused mouse does not trigger a read");
                    tray.ResumeDeviceFromWebDriver(CtlA);Settle(tray);var after=Commands(folder,"poll");Check(after.Length==polls+1&&after[polls].Contains(CtlA)&&!after[polls].Contains("skipIdle")&&tray.CanControlDevice(CtlA,CtlToken),"resuming reads the device at once");
                    opened=false;File.WriteAllText(state,"60");tray.RefreshWireless();Check(tray.PauseDeviceForWebDriver(CtlA,90,delegate{opened=true;})&&!opened,"a running read delays the page");PumpLong(delegate{return opened;},"the page opens when the read has finished");
                    worker.PauseDevicePollingUntil(CtlA,DateTime.UtcNow.AddMilliseconds(30));Settle(tray);Thread.Sleep(50);polls=Commands(folder,"poll").Length;tray.TickWebYield();Settle(tray);Check(Commands(folder,"poll").Length==polls+1&&tray.GetWebYieldRemainingSeconds(CtlA)==0,"an expired pause reads the device again");
                } finally {if(tray!=null)tray.ExitThread();}
            }
            foreach(string mode in new[]{"refuse","unknown"}) {
                pref=new AudioBindings {RememberReadings=false,LowBatteryNotifications=false,ReducedMotion=true};pref.LowBatteryEco.Enabled=true;pref.LowBatteryEco.TurnOffKeyboardBacklight=false;DeviceSettings.UseTransientConfiguration(pref);
                folder=ControlFolder(output,mode);
                using(var worker=new GenericBatteryWorker(folder,false,4000)) {
                    TrayContext tray=null;try {
                        tray=ControlTray(worker);PumpLong(delegate{return Commands(folder,"set_control").Length==1;},"eco tries once");Settle(tray);
                        for(int i=0;i<4;i++)Reread(tray);
                        Check(Commands(folder,"set_control").Length==1&&!tray.IsDeviceInEco(CtlA)&&tray.WirelessDevices.Length==3,mode+": a failed eco change is not repeated on every read and leaves no false record");
                    } finally {if(tray!=null)tray.ExitThread();}
                }
            }
        } finally {DeviceSettings.UseTransientConfiguration(before);}
    }
    static void SetPrivate(TrayContext tray,string name,object value){typeof(TrayContext).GetField(name,Private).SetValue(tray,value);}
    static void Continue(TrayContext tray){SetPrivate(tray,"genericBusy",0);typeof(TrayContext).GetMethod("ContinueWirelessQueue",Private).Invoke(tray,null);Settle(tray);}
    // Decisions made on an older reading must not survive a change that arrives before the write.
    static void QueuedEcoIsRechecked(string output) {
        var before=DeviceSettings.Current;
        try {
            var pref=new AudioBindings {RememberReadings=false,LowBatteryNotifications=false,ReducedMotion=true};pref.LowBatteryEco.Enabled=true;pref.LowBatteryEco.TurnOffKeyboardBacklight=false;DeviceSettings.UseTransientConfiguration(pref);
            string folder=ControlFolder(output,"normal"),state=Path.Combine(folder,"state.txt");File.WriteAllText(state,"60");
            using(var worker=new GenericBatteryWorker(folder,false,4000)) {
                TrayContext tray=null;try {
                    tray=ControlTray(worker);PumpLong(delegate{return tray.WirelessDevices.Length==3;},"tray reads the fixture");Settle(tray);
                    SetPrivate(tray,"genericBusy",1);var device=tray.WirelessDevices[0];device.Percent=15;tray.EvaluateLowBatteryEco(tray.WirelessDevices);
                    Check(tray.IsControlPending(CtlA),"eco waits behind the running operation");
                    device.Controls.CurrentPollingHz=500;Continue(tray);
                    Check(Commands(folder,"set_control").Length==0&&!tray.IsDeviceInEco(CtlA)&&tray.DeviceControlFailure(CtlA)==null,"a 500 Hz choice made meanwhile is neither raised to 1000 Hz nor recorded");
                    SetPrivate(tray,"genericBusy",1);device=tray.WirelessDevices[0];device.Percent=15;device.Controls.CurrentPollingHz=4000;tray.EvaluateLowBatteryEco(tray.WirelessDevices);
                    Check(tray.IsControlPending(CtlA),"a cancelled step is no strike against the device");device.Charging=true;Continue(tray);
                    Check(Commands(folder,"set_control").Length==0,"eco is dropped when the device starts charging first");
                    File.WriteAllText(state,"15");Reread(tray);Check(Commands(folder,"set_control").Length==1&&tray.IsDeviceInEco(CtlA)&&Commands(folder,"set_control")[0].Contains("\"expectedLiveValue\":4000"),"the write names the value it expects to replace");
                    SetPrivate(tray,"genericBusy",1);device=tray.WirelessDevices[0];device.Charging=true;tray.EvaluateLowBatteryEco(tray.WirelessDevices);Check(tray.IsControlPending(CtlA),"a restore waits behind the running operation");
                    device.Controls.CurrentPollingHz=2000;Continue(tray);Check(Commands(folder,"set_control").Length==1,"a restore never overwrites a value that is no longer the eco value");
                } finally {if(tray!=null)tray.ExitThread();}
            }
            folder=ControlFolder(output,"normal");DeviceSettings.UseTransientConfiguration(pref);
            using(var worker=new GenericBatteryWorker(folder,false,4000)) {
                TrayContext tray=null;try {
                    tray=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("Unexpected native DPI write");},null,null,false,null,null,null,delegate{return false;},null,worker,null,null,
                        delegate(AudioBindings next){next.LowBatteryEco.SavedPollingHz.Clear();DeviceSettings.UseTransientConfiguration(next);});
                    PumpLong(delegate{return tray.WirelessDevices.Length==3;},"tray reads the fixture");Settle(tray);
                    Check(Commands(folder,"set_control").Length==0,"without a stored way back the device is left alone");
                } finally {if(tray!=null)tray.ExitThread();}
            }
        } finally {DeviceSettings.UseTransientConfiguration(before);}
    }
    static void WebYieldWaitsForRelease(string output) {
        var before=DeviceSettings.Current;
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,LowBatteryNotifications=false,ReducedMotion=true});
            string folder=ControlFolder(output,"normal");
            using(var worker=new GenericBatteryWorker(folder,false,4000)) {
                TrayContext tray=null;try {
                    tray=ControlTray(worker);PumpLong(delegate{return tray.WirelessDevices.Length==3;},"tray reads the fixture");Settle(tray);
                    int opened=0;SetPrivate(tray,"genericBusy",1);
                    Check(tray.PauseDeviceForWebDriver(CtlA,90,delegate{opened++;})&&opened==0,"the page waits for the running operation");
                    worker.PauseDevicePollingUntil(CtlA,DateTime.UtcNow.AddSeconds(5),PhysShared);tray.TickWebYield();
                    Check(opened==0&&tray.GetWebYieldRemainingSeconds(CtlA)>80,"waiting does not use up the browser's time");
                    worker.PauseDevicePollingUntil(CtlA,DateTime.UtcNow.AddSeconds(5),PhysShared);Continue(tray);
                    Check(opened==1&&tray.GetWebYieldRemainingSeconds(CtlA)>80,"the countdown starts when the receiver is released");
                    tray.ResumeDeviceFromWebDriver(CtlA);Settle(tray);SetPrivate(tray,"genericBusy",1);tray.PauseDeviceForWebDriver(CtlA,90,delegate{opened++;});
                    foreach(object entry in ((System.Collections.IDictionary)Private_(tray,"webYieldPendingOpens")).Values)entry.GetType().GetField("GiveUpUtc",Private).SetValue(entry,DateTime.UtcNow.AddSeconds(-1));
                    tray.TickWebYield();Check(opened==1&&tray.GetWebYieldRemainingSeconds(CtlA)==0,"a receiver that is never released is not handed to the browser");Continue(tray);
                } finally {if(tray!=null)tray.ExitThread();}
            }
        } finally {DeviceSettings.UseTransientConfiguration(before);}
    }
    static void UseScene(TrayContext tray,bool enabled,int? dpi) {
        var pref=DeviceSettings.Current;pref.SceneAutomation=new SceneAutomationSettings {Enabled=enabled,ActiveManualSceneId=enabled?"game":null};
        pref.SceneAutomation.Presets.Add(new ScenePresetRule {Id="game",Name="Game",Enabled=true,RestoreOnExit=true,TargetDpi=dpi});
        DeviceSettings.UseTransientConfiguration(pref);tray.ConfigurationChanged(false);Settle(tray);
    }
    static void SceneDpiOwnership(string output) {
        var before=DeviceSettings.Current;
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,LowBatteryNotifications=false,ReducedMotion=true});
            string folder=ControlFolder(output,"dpi");
            using(var worker=new GenericBatteryWorker(folder,false,4000)) {
                TrayContext tray=null;try {
                    tray=ControlTray(worker);PumpLong(delegate{return tray.WirelessDevices.Length==2;},"tray reads two mice");Settle(tray);
                    UseScene(tray,true,null);UseScene(tray,false,null);Check(Commands(folder,"set_dpi").Length==0,"a scene without DPI writes nothing, on entry or exit");
                    UseScene(tray,true,1600);var sets=Commands(folder,"set_dpi");Check(sets.Length==1&&sets[0].Contains(CtlC)&&sets[0].Contains("\"dpi\":1600"),"the scene changes the only mouse with that slot");
                    UseScene(tray,false,null);sets=Commands(folder,"set_dpi");
                    Check(sets.Length==2&&sets[1].Contains(CtlC)&&sets[1].Contains("\"dpi\":1200"),"switching the feature off restores the same mouse to its own former value");
                    UseScene(tray,true,1600);tray.SelectWirelessDpi(CtlC,CtlToken,800);Settle(tray);UseScene(tray,false,null);sets=Commands(folder,"set_dpi");
                    Check(sets.Length==4&&sets[3].Contains("\"dpi\":800"),"a value the user picked during the scene stays");

                    // A refusal inside the client says something about one mouse only.
                    var leases=(System.Collections.IDictionary)Private_(worker,"dpiLeases");leases.Remove(CtlC);int polls=Commands(folder,"poll").Length;
                    tray.SelectWirelessDpi(CtlC,CtlToken,1600);PumpLong(delegate{return !tray.DesiredWirelessDpi(CtlC,CtlToken).HasValue;},"the refusal returns");
                    Check(tray.WirelessDevices.Length==2&&tray.WirelessDevices[0].Fresh&&tray.WirelessDevices[1].Fresh&&String.IsNullOrEmpty(tray.GenericError)&&tray.CanSetWirelessDpi(CtlA,CtlToken)&&tray.WirelessDpiFailure(CtlC,CtlToken)!=null,"a local refusal keeps every other device fresh and writable");
                    Settle(tray);var after=Commands(folder,"poll");Check(after.Length==polls+1&&after[polls].Contains(CtlC)&&Commands(folder,"set_dpi").Length==4,"only the refused mouse is read again");
                } finally {if(tray!=null)tray.ExitThread();}
            }
        } finally {DeviceSettings.UseTransientConfiguration(before);}
    }
    static void DisabledDpiStopsStartedRequest() {
        var before=DeviceSettings.Current;TrayContext tray=null;int writes=0;var entered=new ManualResetEvent(false);var release=new ManualResetEvent(false);
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,ReducedMotion=true});
            Func<DpiConfig> table=delegate{var dpi=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("fixture-native"),ActiveStage=0,TimestampUtc=DateTime.UtcNow};foreach(int value in new[]{400,800})dpi.Stages.Add(new DpiStage {XDpi=value,YDpi=value});return dpi;};
            tray=new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Dpi=table()};},delegate(int stage){throw new Exception("Unbound writer");},null,null,false,null,null,null,delegate{return false;},null,null,null,
                delegate(NativeDpiRequest request){entered.Set();release.WaitOne(4000);request.CheckCurrent();writes++;var done=table();done.ActiveStage=request.Stage;return done;});
            Pump(delegate{return tray.CanSetNativeDpi&&!tray.IsRefreshing;});tray.SelectDpiStage(1);Pump(delegate{return entered.WaitOne(0);});
            var pref=DeviceSettings.Current;pref.DpiControlEnabled=false;DeviceSettings.UseTransientConfiguration(pref);tray.ConfigurationChanged(false);
            pref=DeviceSettings.Current;pref.DpiControlEnabled=true;DeviceSettings.UseTransientConfiguration(pref);tray.ConfigurationChanged(false);
            release.Set();Pump(delegate{return !tray.IsRefreshing;});Check(writes==0,"switching DPI control off revokes a started request, even if it is switched on again");
        } finally {release.Set();if(tray!=null)tray.ExitThread();DeviceSettings.UseTransientConfiguration(before);}
    }
    static void StageSlots() {
        var dpi=new WirelessDpi {Stages=new[]{800,800,1600},StageSource="onboard"};
        Check(TrayContext.StageSlot(dpi,800,1)==1&&TrayContext.StageSlot(dpi,800,0)==0,"repeated onboard values name their slot");
        Check(TrayContext.StageSlot(dpi,1600,2)==null&&TrayContext.StageSlot(dpi,800,null)==null&&TrayContext.StageSlot(dpi,1600,1)==null&&TrayContext.StageSlot(dpi,800,9)==null,"a unique value needs no slot and a wrong slot is never sent");
        dpi.StageSource="quick";Check(TrayContext.StageSlot(dpi,800,1)==null,"shortcut values are not slots");
        Check(GenericBatteryWorker.MatchesDpiReadback(new WirelessDpi {Current=800,Stages=new[]{800,800},ActiveStageIndex=0,StageSource="onboard"},800,false,1)==false,"the right value in the wrong slot is not a confirmation");
    }
    static void SmartCardWrites(string output) {
        var before=DeviceSettings.Current;
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,LowBatteryNotifications=false,ReducedMotion=true,OnboardingDismissed=true});
            string folder=ControlFolder(output,"normal");string opened=null;
            using(var worker=new GenericBatteryWorker(folder,false,4000)) {
                TrayContext tray=null;try {
                    tray=ControlTray(worker);PumpLong(delegate{return tray.WirelessDevices.Length==3;},"tray reads the fixture");Settle(tray);
                    using(var form=new ControlCenterForm(tray,ControlCenterPage.Devices,delegate{},delegate(string url){opened=url;})) {
                        typeof(ControlCenterForm).GetField("selectedDeviceKey",Private).SetValue(form,CtlA);form.RefreshSmartControls();
                        var web=form.Controls.Find("SmartWebDriverButton",true);var seg=form.Controls.Find("SmartPollingSegments",true);
                        Check(seg.Length==1&&seg[0].Enabled&&web.Length==1,"a leased device offers live controls");
                        ((Action<int>)Private_(seg[0],"onSelect"))(1);Settle(tray);form.RefreshSmartControls();
                        Check(Commands(folder,"set_control").Length==1&&tray.WirelessDevices[0].Controls.CurrentPollingHz==1000&&((ControlCenterSegments)form.Controls.Find("SmartPollingSegments",true)[0]).SelectedIndex==1,"choosing a rate writes it once and shows the confirmed value");
                        web=form.Controls.Find("SmartWebDriverButton",true);typeof(Control).GetMethod("OnClick",Private).Invoke(web[0],new object[]{EventArgs.Empty});form.RefreshSmartControls();
                        Check(opened=="https://control.openmouse.app/"&&tray.GetWebYieldRemainingSeconds(CtlA)>80&&form.Controls.Find("SmartWebYieldBanner",true).Length==1&&form.Controls.Find("SmartWebDriverButton",true).Length==0,"the portal opens after the pause starts and the banner replaces the button");
                        Check(!form.Controls.Find("SmartPollingSegments",true)[0].Enabled,"controls are read-only while the browser owns the receiver");
                        typeof(Control).GetMethod("OnClick",Private).Invoke(form.Controls.Find("SmartWebResumeButton",true)[0],new object[]{EventArgs.Empty});Settle(tray);form.RefreshSmartControls();
                        Check(tray.GetWebYieldRemainingSeconds(CtlA)==0&&form.Controls.Find("SmartWebDriverButton",true).Length==1,"resuming brings the normal card back");
                    }
                } finally {if(tray!=null)tray.ExitThread();}
            }
        } finally {DeviceSettings.UseTransientConfiguration(before);}
    }
    [STAThread] static int Main(string[] args) {
        if(args.Length>0&&args[0]=="-I"){FakeControlWorker();return 0;}
        var cached=typeof(DeviceSettings).GetField("current",BindingFlags.NonPublic|BindingFlags.Static);object previous=cached.GetValue(null);TrayContext owner=null;
        try {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);NativeDisplay.EnableDpiAwareness();Application.EnableVisualStyles();owner=Owner();
            string root=args.Length==0?AppDomain.CurrentDomain.BaseDirectory:Path.GetFullPath(args[0]);string output=Path.Combine(root,"wireless-dpi-ui-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(output);
            CapabilityAndGeometry(owner);FreshnessAndSource(owner);IdentityAndAccessibility(owner);PendingPresentation(owner,output);Rendering(owner,output);DpiControlToggle(owner,output);CustomDpiStagesAndSync(owner,output);
            ControlsParsing();ControlTransport(output);WebYield(output);UsbLink();EcoSettings(output);EcoLoop(output);QueuedEcoIsRechecked(output);WebYieldWaitsForRelease(output);SceneDpiOwnership(output);DisabledDpiStopsStartedRequest();StageSlots();SmartCardWrites(output);
            Console.WriteLine("PASS "+checks+" generic DPI UI checks; isolated fake snapshots, hidden owned accessibility host, no hardware or settings writes");Console.WriteLine("Generic DPI previews: "+output);return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally {VisualDesign.HighContrastOverride=null;if(owner!=null){owner.ExitThread();owner.Dispose();}cached.SetValue(null,previous);}
    }
}
