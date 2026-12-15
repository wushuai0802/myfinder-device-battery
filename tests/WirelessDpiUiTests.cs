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
    [STAThread] static int Main(string[] args) {
        var cached=typeof(DeviceSettings).GetField("current",BindingFlags.NonPublic|BindingFlags.Static);object previous=cached.GetValue(null);TrayContext owner=null;
        try {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);NativeDisplay.EnableDpiAwareness();Application.EnableVisualStyles();owner=Owner();
            string root=args.Length==0?AppDomain.CurrentDomain.BaseDirectory:Path.GetFullPath(args[0]);string output=Path.Combine(root,"wireless-dpi-ui-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(output);
            CapabilityAndGeometry(owner);FreshnessAndSource(owner);IdentityAndAccessibility(owner);PendingPresentation(owner,output);Rendering(owner,output);DpiControlToggle(owner,output);CustomDpiStagesAndSync(owner,output);
            Console.WriteLine("PASS "+checks+" generic DPI UI checks; isolated fake snapshots, hidden owned accessibility host, no hardware or settings writes");Console.WriteLine("Generic DPI previews: "+output);return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally {VisualDesign.HighContrastOverride=null;if(owner!=null){owner.ExitThread();owner.Dispose();}cached.SetValue(null,previous);}
    }
}
