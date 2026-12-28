using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Hidden windows, fake readers and injected clipboard/browser/configuration only.
// All files live next to the test executable, which must be built under TEMP.
static class UiMenusTests {
    const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    const string SupportUrl="https://github.com/wushuai0802/myfinder-device-battery/blob/main/docs/compatibility.md";
    static int checks,failures;
    static object Field(object target,string name){return target.GetType().GetField(name,Private).GetValue(target);}
    static void Set(object target,string name,object value){target.GetType().GetField(name,Private).SetValue(target,value);}
    static object Call(object target,string name,params object[] args){return target.GetType().GetMethod(name,Private|BindingFlags.Public).Invoke(target,args);}
    static void Check(bool value,string message){if(!value)throw new Exception(message);checks++;}
    static void Run(string name,Action action){try{action();Console.WriteLine("PASS "+name);}catch(Exception error){failures++;Console.Error.WriteLine("FAIL "+name+": "+(error.InnerException??error).Message);}}
    static void Pump(Func<bool> ready){DateTime until=DateTime.UtcNow.AddSeconds(5);while(!ready()&&DateTime.UtcNow<until){Application.DoEvents();Thread.Sleep(2);}Check(ready(),"fake readers settle");}
    static WirelessDevice Device(string id,string name,string kind="mouse"){
        return new WirelessDevice {Id=id,Name=name,Kind=kind,Percent=65,Online=true,Fresh=true,ConnectionState="connected",MeasurementState="current",ConfirmedAtUtc=DateTime.UtcNow.ToString("o")};
    }
    static List<PopupControl> Rows(TrayContext owner,PopupPage page){return PopupPages.Build(owner,new PopupNavigation {Page=page,VisibleChoices=100},false);}
    static string Texts(List<PopupControl> rows){return String.Join("|",rows.FindAll(delegate(PopupControl row){return row.Id!=6;}).ConvertAll(delegate(PopupControl row){return row.Text;}).ToArray());}
    static int Selected(List<PopupControl> rows){return rows.FindAll(delegate(PopupControl row){return row.Selected;}).Count;}
    sealed class Fixture:IDisposable {
        internal readonly TrayContext Owner;
        internal readonly Details Popup;
        internal readonly PopupNavigation Navigation;
        internal int Reads,Saves;
        internal string Copied,Opened;
        readonly Func<bool> previousSkinRunningOverride;
        internal Fixture(){
            previousSkinRunningOverride=SkinPluginLauncher.RunningStateOverride;
            SkinPluginLauncher.RunningStateOverride=delegate{return false;};
            DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,ReducedMotion=true,VolumeCollapsed=false});
            Owner=new TrayContext(false,delegate(bool battery){Interlocked.Increment(ref Reads);return new MouseSnapshot();},delegate(int stage){throw new Exception("No DPI writes");},null,null,false,
                null,null,null,delegate{return false;},null,null,null,null,delegate(AudioBindings settings){Saves++;DeviceSettings.UseTransientConfiguration(settings);});
            Pump(delegate{return !Owner.IsRefreshing;});((System.Windows.Forms.Timer)Field(Owner,"refresh")).Stop();Owner.GenericReady=true;Owner.NativeMousePresent=false;
            var constructor=typeof(Details).GetConstructor(new[]{typeof(TrayContext),typeof(Action<string>),typeof(Action<string>)});
            Popup=constructor==null?new Details(Owner):(Details)constructor.Invoke(new object[]{Owner,new Action<string>(delegate(string text){Copied=text;}),new Action<string>(delegate(string url){Opened=url;})});
            Set(Owner,"details",Popup);Navigation=(PopupNavigation)Field(Popup,"navigation");
        }
        internal List<PopupControl> Controls(){return (List<PopupControl>)Call(Popup,"ControlsForPage");}
        internal void Page(PopupPage page){Navigation.Page=page;Navigation.Offset=0;Call(Popup,"UpdateLayoutSize");}
        internal PopupControl Find(string text){
            for(int attempt=0;attempt<50;attempt++){
                var rows=Controls();var row=rows.Find(delegate(PopupControl item){return item.Text==text;});if(row!=null)return row;
                var next=rows.Find(delegate(PopupControl item){return item.Id==8;});if(next==null)break;Activate(next);
            }
            throw new Exception("unreachable row: "+text);
        }
        internal PopupControl ById(int id){var row=Controls().Find(delegate(PopupControl item){return item.Id==id;});Check(row!=null,"visible action "+id);return row;}
        internal void Activate(PopupControl row){Call(Popup,"PerformAction",row);}
        internal void Feedback(PopupControl row,string category){
            Exception failure=null;bool shown=false;string beforeCopy=Copied,beforeOpen=Opened;
            using(var timer=new System.Windows.Forms.Timer {Interval=10}){
                timer.Tick+=delegate{
                    foreach(Form window in Application.OpenForms){
                        var form=window as FeedbackForm;if(form==null)continue;timer.Stop();
                        try{
                            shown=true;Check(form.SelectedCategory==category,"entry selects the correct feedback type");
                            Check((bool)Field(Popup,"ignoreDeactivate"),"the panel keeps its modal deactivation guard");
                            Check(Copied==beforeCopy&&Opened==beforeOpen,"opening feedback does not copy or open a browser");
                            // Explicitly inject the empty relay so this fallback test stays offline.
                            Set(form,"relay","");Set(Field(form,"client"),"relay","");
                            ((TextBox)form.Controls.Find("Description",true)[0]).Text="设备连接以后没有显示";
                            ((Button)form.Controls.Find("SubmitFeedback",true)[0]).PerformClick();
                            Check(Copied.StartsWith("类型："+FeedbackInput.CategoryLabel(category))&&Copied.Contains(Owner.CreateFeedbackReport().FullText),"browser fallback retains category and full sanitized diagnostics");
                            Check(Opened.Length<=6000&&Uri.UnescapeDataString(Opened).Contains("设备连接以后没有显示"),"browser prefill includes the entered description");
                        }catch(Exception error){failure=error;}finally{form.Close();}
                        break;
                    }
                };
                timer.Start();Activate(row);
            }
            if(failure!=null)throw failure;Check(shown,"entry opens the modal feedback form");Check(!(bool)Field(Popup,"ignoreDeactivate"),"modal deactivation guard is released");
        }
        internal void Key(Keys key){Call(Popup,"ProcessCmdKey",Message.Create(IntPtr.Zero,0,IntPtr.Zero,IntPtr.Zero),key);}
        internal void Click(PopupControl row){
            float scale=(float)Field(Popup,"dpiScale");var point=new MouseEventArgs(MouseButtons.Left,1,(int)((row.Rect.X+row.Rect.Width/2)*scale),(int)((row.Rect.Y+row.Rect.Height/2)*scale),0);
            typeof(Control).GetMethod("OnMouseDown",Private).Invoke(Popup,new object[]{point});typeof(Control).GetMethod("OnMouseUp",Private).Invoke(Popup,new object[]{point});
        }
        internal void Update(bool available){
            if(!available){Set(Owner,"updates",null);return;}
            var controller=(UpdateController)FormatterServices.GetUninitializedObject(typeof(UpdateController));
            Set(controller,"available",new UpdateRelease {Tag="v9.8.7"});Set(Owner,"updates",controller);
        }
        public void Dispose(){SkinPluginLauncher.RunningStateOverride=previousSkinRunningOverride;Set(Owner,"updates",null);Owner.ExitThread();if(!Popup.IsDisposed)Popup.Dispose();Owner.Dispose();}
    }
    static void MoreRows(){
        using(var f=new Fixture()){
            const string expected="打开控制中心|音源与麦克风|应用音量混音器|外观与设置|诊断与反馈|退出";
            var baseRows=Rows(f.Owner,PopupPage.More);
            Check(Texts(baseRows)==expected,"slim more options contains the six quick-action rows without an update: "+Texts(baseRows));
            var ccRow=baseRows.Find(delegate(PopupControl row){return row.Id==PopupPages.ControlCenterEntryId;});
            Check(ccRow!=null&&ccRow.Value=="设备与设置"&&ccRow.Icon=="window","more options highlights Control Center entry when no resident surface is enabled");
            f.Update(true);var rows=Rows(f.Owner,PopupPage.More);
            Check(Texts(rows)=="有新版本 9.8.7|"+expected&&rows[1].Id==260,"available update is first and keeps action 260 without paginating exit away");
            f.Update(false);Check(Texts(Rows(f.Owner,PopupPage.More))==expected,"the update row disappears when no release is available");
            Check(Rows(f.Owner,PopupPage.Main).Exists(delegate(PopupControl row){return row.Id==0&&row.Enabled;}),"sync-all remains on the main footer");
            Check(Enum.GetValues(typeof(PopupPage)).Length==4,"tray popup stays strictly slim with 4 quick-action pages");
        }
    }
    static void ControlCenterPlacementEntries(){
        using(var f=new Fixture()){
            var pref=DeviceSettings.Current;
            pref.DesktopWidget.Enabled=false;pref.TaskbarOverlay.Enabled=false;DeviceSettings.UseTransientConfiguration(pref);
            var moreNone=Rows(f.Owner,PopupPage.More).Find(delegate(PopupControl r){return r.Id==PopupPages.ControlCenterEntryId;});
            Check(moreNone!=null&&moreNone.Value=="设备与设置","more menu control center row exposes default hint");

            pref.DesktopWidget.Enabled=true;pref.TaskbarOverlay.Enabled=false;DeviceSettings.UseTransientConfiguration(pref);
            Check(Rows(f.Owner,PopupPage.More).Find(delegate(PopupControl r){return r.Id==PopupPages.ControlCenterEntryId;}).Value=="桌面小组件","more menu reflects active desktop widget");

            pref.DesktopWidget.Enabled=false;pref.TaskbarOverlay.Enabled=true;DeviceSettings.UseTransientConfiguration(pref);
            Check(Rows(f.Owner,PopupPage.More).Find(delegate(PopupControl r){return r.Id==PopupPages.ControlCenterEntryId;}).Value=="任务栏电量","more menu reflects active taskbar overlay");

            pref.DesktopWidget.Enabled=true;pref.TaskbarOverlay.Enabled=true;DeviceSettings.UseTransientConfiguration(pref);
            Check(Rows(f.Owner,PopupPage.More).Find(delegate(PopupControl r){return r.Id==PopupPages.ControlCenterEntryId;}).Value=="桌面与任务栏","more menu reflects both placement modes active");

            // Activating from PopupPage.More routes directly to unified Control Center pages.
            f.Page(PopupPage.More);
            f.Activate(f.Find("打开控制中心"));
            Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"activating control center in more menu opens Devices page");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();

            f.Page(PopupPage.More);
            f.Activate(f.Find("外观与设置"));
            Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Settings,"activating settings in more menu opens Control Center Settings");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();

            f.Page(PopupPage.More);
            f.Activate(f.Find("诊断与反馈"));
            Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Diagnostics,"activating diagnostics in more menu opens Control Center Diagnostics");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();

            // Standalone desktop card plugin running states and tray context menu rescue symmetry.
            int trayRescues=0;
            var prevRescue=SkinPluginLauncher.RescueActionOverride;
            SkinPluginLauncher.RescueActionOverride=delegate{trayRescues++;};
            try{
                SkinPluginLauncher.RunningStateOverride=delegate{return true;};
                pref.DesktopWidget.Enabled=false;pref.TaskbarOverlay.Enabled=false;DeviceSettings.UseTransientConfiguration(pref);
                Check(Rows(f.Owner,PopupPage.More).Find(delegate(PopupControl r){return r.Id==PopupPages.ControlCenterEntryId;}).Value=="桌面插件","more menu reflects running desktop card plugin");

                pref.DesktopWidget.Enabled=true;pref.TaskbarOverlay.Enabled=false;DeviceSettings.UseTransientConfiguration(pref);
                Check(Rows(f.Owner,PopupPage.More).Find(delegate(PopupControl r){return r.Id==PopupPages.ControlCenterEntryId;}).Value=="多处常驻","more menu shows multi-surface label when both widget and plugin are active");

                pref.DesktopWidget.Enabled=false;pref.TaskbarOverlay.Enabled=true;DeviceSettings.UseTransientConfiguration(pref);
                Check(Rows(f.Owner,PopupPage.More).Find(delegate(PopupControl r){return r.Id==PopupPages.ControlCenterEntryId;}).Value=="桌面与任务栏","more menu combines desktop plugin and taskbar overlay cleanly");

                var trayMenu=((NotifyIcon)Field(f.Owner,"tray")).ContextMenuStrip;
                ToolStripMenuItem rescueItem=null;
                foreach(ToolStripItem item in trayMenu.Items)if(item.Text=="归位并解锁桌面插件")rescueItem=(ToolStripMenuItem)item;
                Check(rescueItem!=null,"tray context menu contains rescue item for desktop plugin");
                Call(trayMenu,"OnOpening",new System.ComponentModel.CancelEventArgs());
                Check(rescueItem.Available,"tray rescue item is available while desktop plugin is running");
                rescueItem.PerformClick();
                Check(trayRescues==1,"clicking tray rescue item invokes SkinPluginLauncher.SendRescue");

                SkinPluginLauncher.RunningStateOverride=delegate{return false;};
                Call(trayMenu,"OnOpening",new System.ComponentModel.CancelEventArgs());
                Check(!rescueItem.Available,"tray rescue item hides when desktop plugin is not running");
                rescueItem.PerformClick();
                Check(trayRescues==1,"clicking rescue item after plugin stops is a safe no-op");
            }finally{
                SkinPluginLauncher.RescueActionOverride=prevRescue;
                SkinPluginLauncher.RunningStateOverride=delegate{return false;};
            }

            // Cramped 360px height guard holds even when an update is available in large-font mode.
            pref.FontSize="large";DeviceSettings.UseTransientConfiguration(pref);
            f.Update(true);
            var crampedNav=new PopupNavigation {Page=PopupPage.More,VisibleChoices=7,MaximumHeight=360};
            var crampedRows=PopupPages.Build(f.Owner,crampedNav,true);
            Check(PopupPages.SizeFor(crampedRows).Height<=360,"more menu with update still fits 360px work area in large-font mode");
            f.Update(false);
        }
    }
    static void PreferenceOrder(){
        string tempRoot=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"ui-startup-"+Guid.NewGuid().ToString("N"));
        string startupDir=Path.Combine(tempRoot,"startup");
        string fakeExe=Path.Combine(tempRoot,"AtkMouseBattery.exe");
        Directory.CreateDirectory(startupDir);
        File.WriteAllText(fakeExe,"stub");
        byte[] fakeApproval=null;
        StartupDiagnostics.StartupDirectoryOverride=delegate{return startupDir;};
        StartupDiagnostics.ExecutablePathOverride=delegate{return fakeExe;};
        StartupDiagnostics.ApprovalReaderOverride=delegate{return fakeApproval;};
        StartupDiagnostics.InvalidateCache();
        try{
            using(var f=new Fixture()){
                Check(DeviceSettings.Current.CheckFeedbackReplies&&DeviceSettings.Current.IncludeBetaUpdates&&DeviceSettings.Current.DpiControlEnabled,"default settings flags stay enabled");
                Check(!StartupDiagnostics.IsEnabled(),"autostart starts off in clean startup folder");
                string nextState,err;
                Check(StartupDiagnostics.TrySetEnabled(true,out nextState,out err)&&StartupDiagnostics.IsEnabled()&&File.Exists(Path.Combine(startupDir,"MyFinder 设备电量.lnk")),"enabling autostart creates startup shortcut");
                Check(StartupDiagnostics.TrySetEnabled(false,out nextState,out err)&&!StartupDiagnostics.IsEnabled()&&!File.Exists(Path.Combine(startupDir,"MyFinder 设备电量.lnk")),"disabling autostart deletes startup shortcut");
                Check(StartupDiagnostics.TrySetEnabled(true,out nextState,out err),"re-enabling shortcut succeeds");
                fakeApproval=new byte[]{3,0,0,0,0,0,0,0,0,0,0,0};
                StartupDiagnostics.InvalidateCache();
                Check(!StartupDiagnostics.TrySetEnabled(true,out nextState,out err)&&!StartupDiagnostics.IsEnabled()&&err!=null&&err.Contains("任务管理器"),"disabled Windows startup approval on existing shortcut blocks enable with Task Manager guidance");
            }
        }finally{
            StartupDiagnostics.StartupDirectoryOverride=null;
            StartupDiagnostics.ExecutablePathOverride=null;
            StartupDiagnostics.ApprovalReaderOverride=null;
            StartupDiagnostics.ApprovalClearOverride=null;
            StartupDiagnostics.InvalidateCache();
            try{if(Directory.Exists(tempRoot))Directory.Delete(tempRoot,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    static bool IsInteger(float value){return Math.Abs(value-(float)Math.Round(value))<.001f;}
    static void FontSizePreferencesAndLayout(){
        string root=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"ui-font-settings-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);string path=Path.Combine(root,"settings.json");
        Check(new AudioBindings().FontSize=="normal"&&DeviceSettings.LoadBindings(path).FontSize=="normal","new and missing configurations default FontSize to normal");
        File.WriteAllText(path,"{\"SchemaVersion\":1,\"Theme\":\"dark\",\"MouseAlias\":\"保留鼠标\"}");
        var legacy=DeviceSettings.LoadBindings(path);Check(legacy.FontSize=="normal"&&legacy.Theme=="dark"&&legacy.MouseAlias=="保留鼠标","legacy configuration defaults FontSize to normal without losing fields");
        foreach(string mode in new[]{"normal","large","unknown",null}){
            var candidate=legacy.Clone();candidate.FontSize=mode;DeviceSettings.SaveBindings(path,candidate);
            var loaded=DeviceSettings.LoadBindings(path);string expected=mode=="large"?"large":"normal";
            Check(loaded.FontSize==expected&&loaded.Clone().FontSize==expected&&loaded.MouseAlias=="保留鼠标","FontSize round-trips and normalizes: "+(mode??"null"));
        }
        File.WriteAllText(path,"{\"SchemaVersion\":1,\"FontSize\":{},\"MouseAlias\":\"对象回退\"}");
        var malformed=DeviceSettings.LoadBindings(path);Check(malformed.FontSize=="normal"&&malformed.MouseAlias=="对象回退","non-string FontSize falls back to normal");
        using(var f=new Fixture()){
            f.Owner.NativeMousePresent=true;f.Owner.Current=new BatteryReading {Percent=82,TimestampUtc=DateTime.UtcNow};
            f.Owner.Dpi=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("font-test"),ActiveStage=1,TimestampUtc=DateTime.UtcNow};
            foreach(int v in new[]{400,800,1600,3200})f.Owner.Dpi.Stages.Add(new DpiStage {XDpi=v,YDpi=v});
            f.Owner.Headset=new HeadsetReading {Connected=true,ConnectionVerified=true,ReceiverPresent=true,Percent=64,BatteryTimestampUtc=DateTime.UtcNow};
            f.Owner.Audio=new AudioReading {TimestampUtc=DateTime.UtcNow,SpeakerAvailable=true,SpeakerId="speaker",SpeakerName="桌面扬声器",HeadsetAvailable=true,HeadsetId="headset",HeadsetName="无线耳机",MicrophoneAvailable=true,MicrophoneId="mic",MicrophoneMuted=false,ActiveOutput="speaker",ConsoleOutputId="speaker",MultimediaOutputId="speaker",VolumeEndpointId="speaker",OutputVolumePercent=50,Devices=new[]{new AudioDeviceChoice {Id="speaker",Name="桌面扬声器",Flow=0,FormFactor=1},new AudioDeviceChoice {Id="headset",Name="无线耳机",Flow=0,FormFactor=3},new AudioDeviceChoice {Id="mic",Name="无线麦克风",Flow=1}}};
            f.Owner.WirelessDevices=new[]{Device("w-mouse","无线鼠标"),Device("w-kbd","无线键盘","keyboard"),Device("w-pad","无线手柄","gamepad")};
            var largePref=DeviceSettings.Current.Clone();largePref.FontSize="large";f.Owner.SavePreferences(largePref);
            Check(DeviceSettings.Current.FontSize=="large"&&VisualDesign.LargeFont&&VisualDesign.PanelWidth==300&&VisualDesign.DeviceNameFontSize==14f&&VisualDesign.SubtitleFontSize==13f,"large mode enlarges font and panel metrics");
            foreach(string fontMode in new[]{"normal","large"}){
                var pref=DeviceSettings.Current;pref.FontSize=fontMode;DeviceSettings.UseTransientConfiguration(pref);
                var observed=new List<DrawnLabel>();CompactRenderer.LabelObserver=observed.Add;
                try{
                    var mainSize=VisualDesign.PanelSizeFor(true,f.Owner.Dpi);
                    using(var bmp=new Bitmap(mainSize.Width,mainSize.Height))using(var g=Graphics.FromImage(bmp))CompactRenderer.Paint(g,f.Owner.Current,null,null,false,f.Owner.Dpi,null,false,false,f.Owner.Headset,f.Owner.Audio);
                    var wirelessLayout=WirelessLayout.Build(f.Owner,0,1000);
                    using(var bmp=new Bitmap(wirelessLayout.Size.Width,wirelessLayout.Size.Height))using(var g=Graphics.FromImage(bmp))CompactRenderer.PaintWireless(g,f.Owner,wirelessLayout,false,new PanelFeedback());
                    foreach(PopupPage page in Enum.GetValues(typeof(PopupPage)))if(page!=PopupPage.Main){
                        var nav=new PopupNavigation {Page=page,VisibleChoices=7,MaximumHeight=360};
                        var pageRows=PopupPages.Build(f.Owner,nav,true);var sz=PopupPages.SizeFor(pageRows);
                        Check(sz.Width==VisualDesign.PanelWidth&&sz.Height<=360,"page "+page+" fits within 360px work area in "+fontMode+" mode (actual "+sz+")");
                        float bottom=0;
                        foreach(var item in pageRows){
                            if(item.Id==6||item.Id==PopupPages.VolumeMixerRefreshId||(page==PopupPage.Audio&&item.Id==PopupPages.VolumeMixerEntryId))continue;
                            Check(item.Rect.Top>=bottom&&item.Rect.Left>=0&&item.Rect.Right<=sz.Width&&item.Rect.Bottom<=sz.Height-(VisualDesign.LargeFont?32:28),"row "+item.Text+" on "+page+" does not overlap or overflow in "+fontMode);
                            bottom=item.Rect.Bottom;
                        }
                        using(var bmp=new Bitmap(sz.Width,sz.Height))using(var g=Graphics.FromImage(bmp))PopupPages.Paint(g,f.Owner,nav,pageRows,false,-1,-1,-1);
                    }
                    Check(observed.Count>20,"96 DPI observer captured key labels in "+fontMode);
                    foreach(var label in observed){
                        Check(IsInteger(label.FontSize),"96 DPI font size is integer for "+label.Text+": "+label.FontSize);
                        Check(IsInteger(label.DeviceRect.X)&&IsInteger(label.DeviceRect.Y)&&IsInteger(label.DeviceRect.Width)&&IsInteger(label.DeviceRect.Height),"96 DPI label coordinates are integers for "+label.Text+": "+label.DeviceRect);
                    }
                }finally{CompactRenderer.LabelObserver=null;}
            }
            var reset=DeviceSettings.Current;reset.FontSize="normal";DeviceSettings.UseTransientConfiguration(reset);
        }
    }
    static void PanelLayoutPreferences(){
        foreach(string font in new[]{"normal","large"})foreach(bool wireless in new[]{false,true})foreach(bool headset in new[]{false,true})using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.FontSize=font;pref.VolumeCollapsed=false;DeviceSettings.UseTransientConfiguration(pref);
            f.Owner.NativeMousePresent=true;f.Owner.GenericReady=wireless;f.Owner.Current=new BatteryReading {Percent=85,TimestampUtc=DateTime.UtcNow};f.Owner.Dpi=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("ring-choice"),ActiveStage=0,TimestampUtc=DateTime.UtcNow};foreach(int value in new[]{400,800,1600,3200})f.Owner.Dpi.Stages.Add(new DpiStage {XDpi=value,YDpi=value});
            f.Owner.Headset=headset?new HeadsetReading {Connected=true,ConnectionVerified=true,Percent=50,BatteryTimestampUtc=DateTime.UtcNow}:null;f.Owner.Audio=new AudioReading {Devices=new AudioDeviceChoice[0]};f.Popup.SyncDevices();
            int saves=f.Saves;
            foreach(int index in new[]{1,0,2}){
                int beforeSave=f.Saves;
                var nextPref=DeviceSettings.Current.Clone();nextPref.PanelLayout=PanelLayouts.Keys[index];f.Owner.SavePreferences(nextPref);f.Owner.ConfigurationChanged(false);
                Check(f.Saves==beforeSave+1&&DeviceSettings.Current.PanelLayout==PanelLayouts.Keys[index],"choosing a layout saves through the existing configuration writer");
                f.Page(PopupPage.Main);var expected=wireless?WirelessLayout.Build(f.Owner,0,10000).Size:VisualDesign.PanelSizeFor(headset,f.Owner.Dpi);float scale=(float)Field(f.Popup,"dpiScale");Check(f.Popup.ClientSize==UiState.ScaleSize(expected,scale),"switching layout updates the actual popup height: "+font+" / "+wireless+" / "+headset+" / "+PanelLayouts.Keys[index]);
                Call(f.Popup,"UpdateFallbackRegion");if(PanelLayouts.Keys[index]!="grid")Check(f.Popup.Region.IsVisible(VisualDesign.PanelWidth/2f*scale,(VisualDesign.MouseCardHeight(f.Owner.Dpi)+.5f)*scale)==VisualDesign.RingLayout,"fallback window uses a continuous ring panel and preserves the bar's gaps");
                var controls=f.Controls();var name=controls.Find(delegate(PopupControl item){return item.Id==2;});f.Activate(name);
                Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"device row opens Control Center Devices page");
                if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
            }
            var grid=WirelessLayout.Build(f.Owner,0,10000).Size;pref=DeviceSettings.Current;pref.PanelLayout="ring";DeviceSettings.UseTransientConfiguration(pref);Check(WirelessLayout.Build(f.Owner,0,10000).Size!=grid,"grid no longer uses the temporary ring geometry");
            f.Page(PopupPage.Main);f.Popup.SyncDevices();pref=DeviceSettings.Current;pref.ReducedMotion=false;pref.PanelLayout="bar";DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);
            if(!PopupPages.Reduced){Check(((System.Windows.Forms.Timer)Field(f.Popup,"pageAnimation")).Enabled,"layout height change uses the existing animation timer");Pump(delegate{return !((System.Windows.Forms.Timer)Field(f.Popup,"pageAnimation")).Enabled;});}
            var settled=wireless?WirelessLayout.Build(f.Owner,0,10000).Size:VisualDesign.PanelSizeFor(headset,f.Owner.Dpi);Check(f.Popup.ClientSize==UiState.ScaleSize(settled,(float)Field(f.Popup,"dpiScale")),"animated layout change settles at the calculated height");
        }
    }
    static void LayoutThumbnails(){
        Check(Enum.GetValues(typeof(PopupPage)).Length==4,"PopupPage has exactly 4 quick-action pages");
        foreach(string font in new[]{"normal","large"})foreach(bool dark in new[]{false,true})foreach(bool contrast in new[]{false,true})using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.FontSize=font;DeviceSettings.UseTransientConfiguration(pref);VisualDesign.HighContrastOverride=contrast;
            foreach(var page in new[]{PopupPage.More,PopupPage.Audio,PopupPage.VolumeMixer}){
                var nav=new PopupNavigation {Page=page,VisibleChoices=100};var rows=PopupPages.Build(f.Owner,nav,false);var size=PopupPages.SizeFor(rows);
                using(var image=new Bitmap(size.Width,size.Height))using(var g=Graphics.FromImage(image))PopupPages.Paint(g,f.Owner,nav,rows,dark,-1,-1,-1);
                Check(size.Width==VisualDesign.PanelWidth&&size.Height>60,"slim page renders cleanly: "+page);
            }
        }
        VisualDesign.HighContrastOverride=false;
    }
    static void ShowcaseTimerLifecycle(){
        using(var f=new Fixture()){
            var pref=DeviceSettings.Current;
            pref.ReducedMotion=true;
            pref.ShowcaseDevices.Add(new ShowcaseDeviceEntry {
                Id="showcase:audio:TEST1234",Name="Test monitor",Kind="speaker",ShowInTrayPanel=true,
                AudioRole="output",OutputEndpointId="synthetic-output",AmbientStyle="none"
            });
            DeviceSettings.UseTransientConfiguration(pref);
            var timer=(System.Windows.Forms.Timer)Field(f.Popup,"showcaseAnimTimer");
            f.Popup.Opacity=0;
            f.Popup.Show();
            Call(f.Popup,"SyncShowcaseAnimTimer");
            Check(!timer.Enabled&&Field(f.Popup,"showcaseMotionHandle")==null,"static card with disconnected endpoint is idle");
            var endpoint=new AudioDeviceChoice {Id="synthetic-output",Name="Test monitor",Flow=0};
            f.Owner.Audio=new AudioReading {Devices=new[]{endpoint}};
            // Check transitions synchronously, without pumping a timer or reading real audio.
            f.Page(PopupPage.Main);
            Check(timer.Enabled&&timer.Interval==100,"visible audio meter enables 100ms sampling");
            endpoint.Muted=true;
            f.Page(PopupPage.Main);
            Check(!timer.Enabled,"muting the last meter stops polling");
            endpoint.Muted=false;
            f.Page(PopupPage.Main);
            Check(timer.Enabled,"unmuting resumes sampling");
            f.Page(PopupPage.More);
            Check(!timer.Enabled,"leaving the main page stops sampling");
            f.Page(PopupPage.Main);
            f.Popup.Hide();
            Check(!timer.Enabled&&Field(f.Popup,"showcaseMotionHandle")==null,"hiding the popup stops both animation sources");
            f.Popup.Show();
            Check(timer.Enabled,"showing the popup restarts the visible meter");
            bool? reduced = PopupPages.ReducedOverride;
            try {
                PopupPages.ReducedOverride = false;
                f.Popup.CloseAnimated();
                Check(!timer.Enabled&&Field(f.Popup,"showcaseMotionHandle")==null,"close stops sampling immediately");
                f.Popup.Reveal();
                Check(timer.Enabled,"reversing a close restores the visible meter");
                PopupPages.ReducedOverride = true;
                f.Popup.CloseAnimated();
                Check(!timer.Enabled && f.Popup.IsDisposed,"instant close disposes the panel and stops sampling");
            } finally { PopupPages.ReducedOverride = reduced; }
        }
    }
    static void OpeningLifecycle(){
        Check(typeof(Details).GetField("batteryProgress",Private)!=null,"popup owns independent UI-only fill progress");
        int timers=0;foreach(var field in typeof(Details).GetFields(Private))if(field.FieldType==typeof(System.Windows.Forms.Timer))timers++;Check(timers==7,"opening fill adds no resident timer (6 base + showcaseAnimTimer)");
        foreach(string layout in PanelLayouts.Keys)using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.PanelLayout=layout;pref.ReducedMotion=false;DeviceSettings.UseTransientConfiguration(pref);
            Call(f.Popup,"BeginBatteryOpening");Call(f.Popup,"AnimateTo",1f,190f);var timer=(System.Windows.Forms.Timer)Field(f.Popup,"animation");var clock=(Stopwatch)Field(f.Popup,"motionClock");
            if(!PopupPages.Reduced){
                Check((float)Field(f.Popup,"batteryProgress")==0&&timer.Enabled,"opening starts empty using the existing motion timer");
                Call(f.Popup,"AdvanceMotion",120f);Check(Math.Abs((float)Field(f.Popup,"batteryProgress")-.875f)<.0001,"middle frame is eased at 120ms");
                f.Owner.Current=new BatteryReading {Percent=34,TimestampUtc=DateTime.UtcNow};f.Popup.SyncDevices();Check((float)Field(f.Popup,"batteryProgress")==.875f,"refresh never restarts the opening animation");
                Call(f.Popup,"AdvanceMotion",190f);Check((float)Field(f.Popup,"animationProgress")==1&&timer.Enabled,"fill continues after the 190ms window fade");
                Call(f.Popup,"AdvanceMotion",240f);
            }
            Check((float)Field(f.Popup,"batteryProgress")==1&&!timer.Enabled&&!clock.IsRunning,"opening finishes fully filled with timer and clock stopped");
            int invalidations=0;f.Popup.Invalidated+=delegate{invalidations++;};Call(f.Popup,"AdvanceMotion",400f);Check(invalidations==0,"settled animation does not request more frames");
            f.Owner.Current=new BatteryReading {Percent=99,TimestampUtc=DateTime.UtcNow};f.Popup.SyncDevices();Check((float)Field(f.Popup,"batteryProgress")==1&&!timer.Enabled,"later readings appear directly without replay");
            Call(f.Popup,"BeginBatteryOpening");Call(f.Popup,"AnimateTo",1f,190f);if(!PopupPages.Reduced)Call(f.Popup,"AdvanceMotion",60f);
            f.Popup.CloseAnimated();Check((float)Field(f.Popup,"batteryProgress")==1&&!(bool)Field(f.Popup,"batteryOpening"),"closing cancels incomplete fill");
            if(f.Popup.IsDisposed)continue;
            // Exercise the production reopen branch without showing or activating a window.
            Set(f.Popup,"closing",false);Call(f.Popup,"BeginBatteryOpening");Call(f.Popup,"AnimateTo",1f,190f);
            Check((float)Field(f.Popup,"batteryProgress")==0,"reopening begins a fresh fill rather than retaining a partial value");
            pref=DeviceSettings.Current;pref.ReducedMotion=true;DeviceSettings.UseTransientConfiguration(pref);Call(f.Popup,"AdvanceMotion",80f);
            Check((float)Field(f.Popup,"batteryProgress")==1&&!timer.Enabled&&!clock.IsRunning,"enabling reduced motion during opening settles immediately");
            Call(f.Popup,"BeginBatteryOpening");Call(f.Popup,"AnimateTo",1f,190f);Check((float)Field(f.Popup,"batteryProgress")==1&&!timer.Enabled,"reduced-motion reopening starts in the final state");
            f.Popup.Dispose();Check(!clock.IsRunning,"destroyed popup retains no motion clock");
        }
    }
    static Bitmap HiddenOpeningFrame(Details popup,float progress){
        Set(popup,"batteryProgress",progress);var image=new Bitmap(popup.ClientSize.Width,popup.ClientSize.Height);
        using(var g=Graphics.FromImage(image)){float scale=(float)Field(popup,"dpiScale");g.ScaleTransform(scale,scale);Call(popup,"PaintContent",g);}return image;
    }
    static void OpeningPresentation(){
        foreach(string layout in PanelLayouts.Keys)foreach(bool wireless in new[]{false,true})using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.PanelLayout=layout;pref.ReducedMotion=false;DeviceSettings.UseTransientConfiguration(pref);
            f.Owner.NativeMousePresent=true;f.Owner.GenericReady=wireless;f.Owner.Current=new BatteryReading {Percent=100,TimestampUtc=DateTime.UtcNow};f.Popup.SyncDevices();
            ((System.Windows.Forms.Timer)Field(f.Popup,"pageAnimation")).Stop();Set(f.Popup,"pageProgress",1f);Call(f.Popup,"UpdateLayoutSize");
            using(var start=HiddenOpeningFrame(f.Popup,0))using(var end=HiddenOpeningFrame(f.Popup,1)){
                bool different=false;for(int y=0;y<start.Height&&!different;y++)for(int x=0;x<start.Width;x++)if(start.GetPixel(x,y)!=end.GetPixel(x,y)){different=true;break;}
                Check(different==!PopupPages.Reduced,"Details forwards fill progress through its actual paint path: "+layout+" / wireless="+wireless);
            }
            var handle=f.Popup.Handle;Set(f.Popup,"batteryProgress",.99999f);Check((bool)Call(f.Popup,"RenderLayeredFrame"),"hidden near-final layered frame renders");string partial=(string)Field(f.Popup,"lastPresentedKey");
            Set(f.Popup,"batteryProgress",1f);Check((bool)Call(f.Popup,"RenderLayeredFrame"),"hidden final layered frame renders");Check(partial!=(string)Field(f.Popup,"lastPresentedKey"),"exact full circle is never skipped by rounded presentation cache keys");
            Check(!f.Popup.Visible,"presentation regression never shows a real or fixture window");
        }
    }
    static DpiConfig GridDpi(int count=4){var dpi=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("grid-input"),ActiveStage=0,TimestampUtc=DateTime.UtcNow};for(int i=0;i<count;i++)dpi.Stages.Add(new DpiStage {XDpi=(i+1)*400,YDpi=(i+1)*400});return dpi;}
    static WirelessDevice GridMouse(int index){
        var device=Device("device-"+index.ToString().PadLeft(24,'0'),"溢出鼠标 "+index);device.Provider="logitech";
        device.Dpi=new WirelessDpi {Supported=true,CanSet=true,Current=800,Stages=new[]{400,800,1200,1600,2000,2400,2800,3200},TargetToken=new string((char)('a'+index),64),StageSource="onboard",CheckedAtUtc=DateTime.UtcNow.ToString("o")};return device;
    }
    static void Wheel(Fixture f,float x,float y,int delta){float scale=(float)Field(f.Popup,"dpiScale");typeof(Control).GetMethod("OnMouseWheel",Private).Invoke(f.Popup,new object[]{new MouseEventArgs(MouseButtons.None,0,(int)(x*scale),(int)(y*scale),delta)});}
    static void GridOverflowSetup(Fixture f,string font,bool audio,bool collapsed,float scale){
        var pref=DeviceSettings.Current;pref.PanelLayout="grid";pref.FontSize=font;pref.VolumeCollapsed=collapsed;DeviceSettings.UseTransientConfiguration(pref);
        f.Owner.NativeMousePresent=true;f.Owner.GenericReady=true;f.Owner.Current=new BatteryReading {Percent=85,TimestampUtc=DateTime.UtcNow};f.Owner.Dpi=GridDpi(8);
        f.Owner.WirelessDevices=new[]{GridMouse(0),GridMouse(1),GridMouse(2),GridMouse(3)};
        f.Owner.Headset=audio?new HeadsetReading {Connected=true,ConnectionVerified=true,Percent=50,BatteryTimestampUtc=DateTime.UtcNow}:null;
        f.Owner.Audio=new AudioReading {TimestampUtc=DateTime.UtcNow,OperationSucceeded=true,ActiveOutput="speaker",ConsoleOutputId="speaker",SpeakerAvailable=true,SpeakerId="speaker",SpeakerName="扬声器",HeadsetAvailable=true,HeadsetId="headset",HeadsetName="耳机",MicrophoneAvailable=true,MicrophoneId="mic",MicrophoneName="麦克风",MicrophoneMuted=false,VolumeEndpointId="speaker",OutputVolumePercent=55,Devices=new AudioDeviceChoice[0]};
        Set(f.Owner,"nativeNeedsReconcile",false);Set(f.Owner,"audioNeedsReconcile",false);f.Owner.DpiError=null;
        Set(f.Popup,"dpiScale",scale);Set(f.Popup,"updatedAnchor",new TrayPanelAnchor(new Point(300,(int)(544*scale)-20),new Rectangle(0,0,(int)(800*scale),(int)(544*scale)),TaskbarEdge.Bottom));f.Page(PopupPage.Main);f.Popup.SyncDevices();
    }
    static void GridOverflowKeyboardAndWheel(){
        foreach(string font in new[]{"normal","large"})foreach(bool audio in new[]{false,true})foreach(bool collapsed in new[]{false,true})foreach(float scale in new[]{1f,1.25f,1.5f,2f})using(var f=new Fixture()){
            GridOverflowSetup(f,font,audio,collapsed,scale);var first=(WirelessLayout)Call(f.Popup,"MainWireless");var rows=f.Controls();
            Check(first.Size.Height==520&&f.Popup.ClientSize==UiState.ScaleSize(first.Size,scale),"actual popup uses the 520 logical pixel work-area limit at every monitor scale");
            var stages=rows.FindAll(delegate(PopupControl row){return row.Viewport.HasValue&&row.Enabled&&!row.Information;});Check(stages.Count==(audio?43:40),"all DPI and optional audio controls remain keyboard accessible");
            f.Key(Keys.Tab);f.Key(Keys.Tab);Check((int)Field(f.Popup,"keyboardFocus")==10,"Tab enters native DPI from a tile");
            foreach(var expected in stages){
                var live=PopupPages.FindStable(f.Controls(),(string)Field(f.Popup,"keyboardFocusKey"));Check(live!=null&&live.StableKey==expected.StableKey&&live.VisibleRect==live.Rect,"Tab automatically reveals every stage and audio/mic target in order");
                Check(((WirelessLayout)Call(f.Popup,"MainWireless")).Grid.Controls==first.Grid.Controls&&f.Navigation.DeviceScroll==0,"keyboard reveal moves neither the card nor the tile page");f.Key(Keys.Tab);
            }
            // Reverse traversal enters the last group from fixed volume, then
            // reveals every earlier group without dropping offscreen targets.
            Call(f.Popup,"FocusControl",f.Controls().Find(delegate(PopupControl row){return row.Id==(collapsed?PopupPages.VolumeMixerEntryId:240);}));
            for(int i=stages.Count-1;i>=0;i--){f.Key(Keys.Tab|Keys.Shift);var live=PopupPages.FindStable(f.Controls(),(string)Field(f.Popup,"keyboardFocusKey"));Check(live!=null&&live.StableKey==stages[i].StableKey&&live.VisibleRect==live.Rect,"Shift+Tab automatically reveals all groups in reverse order");}
            Set(f.Popup,"keyboardFocus",-1);Set(f.Popup,"keyboardFocusKey",null);
            for(int i=0;i<10;i++)Wheel(f,30,first.Grid.Viewport.Top+20,-120);
            var bottom=(WirelessLayout)Call(f.Popup,"MainWireless");Check(bottom.Grid.ScrollOffset==bottom.Grid.MaximumScroll&&f.Navigation.DeviceScroll==0,"unfocused wheel over groups reaches the final group without paging tiles");
            var last=bottom.Grid.Groups[bottom.Grid.Groups.Count-1];Check(bottom.Grid.Viewport.Contains(last.Track),"bottom group is fully visible and cannot extend into fixed volume");
            Wheel(f,30,bottom.VolumeTop+15,120);Check(((WirelessLayout)Call(f.Popup,"MainWireless")).Grid.ScrollOffset==bottom.Grid.ScrollOffset&&f.Navigation.DeviceScroll==0,"wheel over expanded or collapsed system volume never scrolls groups or tiles");
            Wheel(f,30,30,-120);var paged=(WirelessLayout)Call(f.Popup,"MainWireless");Check(paged.Start==2&&paged.Grid.ScrollOffset==bottom.Grid.ScrollOffset&&paged.Grid.Controls==bottom.Grid.Controls,"unfocused wheel over tiles preserves the independent group offset and fixed card");
            for(int i=0;i<10;i++)Wheel(f,30,first.Grid.Viewport.Top+20,120);
            Check(((WirelessLayout)Call(f.Popup,"MainWireless")).Grid.ScrollOffset==0&&f.Navigation.DeviceScroll==2,"wheel scrolls all the way back up without changing the tile page");
            Call(f.Popup,"UpdateFallbackRegion");Check(f.Popup.Region.IsVisible(30*scale,(first.VolumeTop+10)*scale)&&f.Popup.Region.IsVisible(20*scale,(first.Footer+15)*scale),"fallback window region retains the fixed volume and footer");
            Check(!f.Popup.Region.IsVisible(130*scale,(first.Grid.Controls.Top-4)*scale),"fallback keeps the gap above the fixed card transparent");
            var tile=f.Controls().Find(delegate(PopupControl row){return !row.Viewport.HasValue&&row.Id>=1000&&row.Id<2000;});
            string tileKey=tile.StableKey;Call(f.Popup,"FocusControl",tile);f.Key(Keys.Enter);Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"Enter opens paged tile details in Control Center");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
            Check((string)Field(f.Popup,"keyboardFocusKey")==tileKey,"tile retains its stable identity");
            f.Key(Keys.Space);Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"Space opens tile details in Control Center after group scrolling");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
        }
    }
    static void GridOverflowAccessibilityAndMutation(){
        foreach(string font in new[]{"normal","large"})using(var f=new Fixture()){
            GridOverflowSetup(f,font,true,false,1.5f);Set(f.Popup,"gridControlScroll",31);var handle=f.Popup.Handle;var tree=(AccessibleObject)Call(f.Popup,"CreateAccessibilityInstance");var rows=f.Controls();
            var partial=rows.Find(delegate(PopupControl row){return row.Viewport.HasValue&&row.Enabled&&!row.Information&&!row.VisibleRect.IsEmpty&&row.VisibleRect!=row.Rect;});Check(partial!=null,"the actual popup contains an enabled partially clipped stage");
            var partialPoint=new MouseEventArgs(MouseButtons.Left,1,(int)((partial.VisibleRect.X+partial.VisibleRect.Width/2)*1.5f),(int)((partial.VisibleRect.Y+partial.VisibleRect.Height/2)*1.5f),0);
            typeof(Control).GetMethod("OnMouseMove",Private).Invoke(f.Popup,new object[]{partialPoint});typeof(Control).GetMethod("OnMouseDown",Private).Invoke(f.Popup,new object[]{partialPoint});
            Check((int)Field(f.Popup,"hoverAction")==partial.Id&&((PopupControl)Field(f.Popup,"pressedControl")).StableKey==partial.StableKey,"hover and press use the visible part of a partially clipped control");Call(f.Popup,"ClearGridPointer");
            var croppedPoint=new MouseEventArgs(MouseButtons.Left,1,partialPoint.X,(int)((partial.Rect.Top+.25f)*1.5f),0);
            typeof(Control).GetMethod("OnMouseMove",Private).Invoke(f.Popup,new object[]{croppedPoint});typeof(Control).GetMethod("OnMouseDown",Private).Invoke(f.Popup,new object[]{croppedPoint});
            var cropped=(PopupControl)Field(f.Popup,"pressedControl");Check((int)Field(f.Popup,"hoverAction")!=partial.Id&&(cropped==null||cropped.StableKey!=partial.StableKey),"the cropped part cannot hover or capture that control");Call(f.Popup,"ClearGridPointer");
            for(int i=0;i<rows.Count;i++){
                var row=rows[i];var child=tree.GetChild(i);var visible=row.VisibleRect;
                if(visible.IsEmpty){Check(child.Bounds.IsEmpty&&(child.State&AccessibleStates.Offscreen)!=0,"fully clipped controls expose no accessible screen bounds");continue;}
                var expected=Rectangle.FromLTRB((int)Math.Floor(visible.Left*1.5f),(int)Math.Floor(visible.Top*1.5f),(int)Math.Ceiling(visible.Right*1.5f),(int)Math.Ceiling(visible.Bottom*1.5f));
                Check(child.Bounds==f.Popup.RectangleToScreen(expected),"accessibility locations use the same clipped and scaled rectangles, including distinct headings");
            }
            var last=rows.FindLast(delegate(PopupControl row){return row.DpiValue>0;});var accessible=tree.GetChild(rows.IndexOf(last));accessible.Select(AccessibleSelection.TakeFocus);
            var live=PopupPages.FindStable(f.Controls(),last.StableKey);Check(live.VisibleRect==live.Rect&&(string)Field(f.Popup,"keyboardFocusKey")==last.StableKey,"screen-reader focus automatically reveals an offscreen DPI control");
            int savedScroll=(int)Field(f.Popup,"gridControlScroll");Call(f.Popup,"Go",PopupPage.More);f.Key(Keys.Escape);Check((int)Field(f.Popup,"gridControlScroll")==savedScroll&&(string)Field(f.Popup,"keyboardFocusKey")==last.StableKey,"page round trip retains and reveals the same group identity");
            var point=new MouseEventArgs(MouseButtons.Left,1,(int)((live.VisibleRect.X+live.VisibleRect.Width/2)*1.5f),(int)((live.VisibleRect.Y+live.VisibleRect.Height/2)*1.5f),0);
            typeof(Control).GetMethod("OnMouseDown",Private).Invoke(f.Popup,new object[]{point});Check(Field(f.Popup,"pressedControl")!=null,"visible stage captures its original identity before mutation");
            var pref=DeviceSettings.Current;pref.DeviceOrder=new List<string>{f.Owner.WirelessDevices[3].Id,f.Owner.WirelessDevices[2].Id,f.Owner.WirelessDevices[1].Id,f.Owner.WirelessDevices[0].Id,"native:mouse","native:headset"};DeviceSettings.UseTransientConfiguration(pref);f.Popup.SyncDevices();
            Check(Field(f.Popup,"pressedControl")==null&&(int)Field(f.Popup,"hoverAction")==-1,"group reorder cancels captured pointer and hover state");
            live=PopupPages.FindStable(f.Controls(),last.StableKey);
            Check(live!=null&&live.Id!=last.Id&&live.DeviceKey==last.DeviceKey&&PopupPages.SameAction(last,live)&&(string)Field(f.Popup,"keyboardFocusKey")==last.StableKey,"keyboard and cached accessible targets follow identity, not a reused numeric slot");
            Check(accessible.Bounds==f.Popup.RectangleToScreen(Rectangle.FromLTRB((int)Math.Floor(live.VisibleRect.Left*1.5f),(int)Math.Floor(live.VisibleRect.Top*1.5f),(int)Math.Ceiling(live.VisibleRect.Right*1.5f),(int)Math.Ceiling(live.VisibleRect.Bottom*1.5f))),"cached accessibility child resolves its moved target");
            typeof(Control).GetMethod("OnMouseUp",Private).Invoke(f.Popup,new object[]{point});accessible.Select(AccessibleSelection.TakeFocus);
            pref=DeviceSettings.Current;pref.HiddenDeviceIds.Add(last.DeviceKey);DeviceSettings.UseTransientConfiguration(pref);f.Popup.SyncDevices();
            Check(!f.Controls().Exists(delegate(PopupControl row){return row.DeviceKey==last.DeviceKey;})&&Field(f.Popup,"keyboardFocusKey")==null,"hiding the focused mouse removes its controls without transferring focus to a stale index");
            Check(accessible.Bounds.IsEmpty&&(accessible.State&AccessibleStates.Unavailable)!=0,"cached accessibility actions retire when the mouse is hidden");
            var layout=(WirelessLayout)Call(f.Popup,"MainWireless");Set(f.Popup,"gridControlScroll",layout.Grid.MaximumScroll);layout=(WirelessLayout)Call(f.Popup,"MainWireless");
            var visibleRows=f.Controls();var hidden=visibleRows.Find(delegate(PopupControl row){return row.Viewport.HasValue&&!row.Information&&row.VisibleRect.IsEmpty;});
            var tile=visibleRows.Find(delegate(PopupControl row){return row.Id>=0&&!row.Viewport.HasValue&&row.Rect.Top==0;});var hit=PopupPages.Hit(visibleRows,new PointF(tile.Rect.X+20,tile.Rect.Y+20));Check(hit==tile&&hit!=hidden,"offscreen controls cannot intercept the tile viewport");
            var volume=visibleRows.Find(delegate(PopupControl row){return row.Id==240;});Check(PopupPages.Hit(visibleRows,new PointF(volume.Rect.X+20,volume.Rect.Y+10))==volume,"offscreen controls cannot intercept fixed volume");
            f.Owner.WirelessDevices=new WirelessDevice[0];f.Owner.Headset=null;f.Popup.SyncDevices();layout=(WirelessLayout)Call(f.Popup,"MainWireless");Check(!layout.Grid.Overflow&&layout.Grid.ScrollOffset==0&&(int)Field(f.Popup,"gridControlScroll")==0,"group reduction clamps and clears obsolete control scrolling");
            foreach(string other in new[]{"ring","bar","grid"}){pref=DeviceSettings.Current;pref.PanelLayout=other;DeviceSettings.UseTransientConfiguration(pref);f.Popup.SyncDevices();Check((int)Field(f.Popup,"gridControlScroll")==0,"layout switches reset grid-only scrolling without changing other layouts");}
        }
    }
    static string QuickControls(List<PopupControl> controls,float top){return String.Join("|",controls.FindAll(delegate(PopupControl c){return c.Rect.Top>=top&&c.Id!=0&&c.Id!=1&&c.Id!=902&&c.Id!=903;}).ConvertAll(delegate(PopupControl c){return c.StableKey+":"+c.Rect+":"+c.Text;}).ToArray());}
    static void GridInputAndRegion(){
        foreach(string font in new[]{"normal","large"})foreach(bool wireless in new[]{false,true})using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.PanelLayout="grid";pref.FontSize=font;DeviceSettings.UseTransientConfiguration(pref);f.Owner.NativeMousePresent=true;f.Owner.GenericReady=wireless;f.Owner.Current=new BatteryReading {Percent=85,TimestampUtc=DateTime.UtcNow};f.Owner.Dpi=GridDpi();f.Owner.Headset=new HeadsetReading {Connected=true,ConnectionVerified=true,Percent=50,BatteryTimestampUtc=DateTime.UtcNow};f.Owner.Audio=new AudioReading {Devices=new AudioDeviceChoice[0]};
            if(wireless)f.Owner.WirelessDevices=new[]{Device("grid-a","第一台键盘","keyboard"),Device("grid-b","第二台键盘","keyboard"),Device("grid-c","手柄","gamepad")};
            Set(f.Owner,"nativeNeedsReconcile",false);f.Owner.DpiError=null;f.Popup.SyncDevices();f.Page(PopupPage.Main);var layout=(WirelessLayout)Call(f.Popup,"MainWireless");var tiles=f.Controls().FindAll(delegate(PopupControl c){return c.Id>=0&&c.Rect.Bottom<=layout.Grid.Controls.Top;});
            f.Key(Keys.Tab);Check((string)Field(f.Popup,"keyboardFocusKey")==tiles[0].StableKey,"first Tab enters the grid");f.Key(Keys.Right);Check((string)Field(f.Popup,"keyboardFocusKey")==tiles[1].StableKey,"Right stays within the current grid row");
            if(wireless){f.Key(Keys.Down);Check((string)Field(f.Popup,"keyboardFocusKey")==tiles[3].StableKey,"Down keeps the column");f.Key(Keys.Left);Check((string)Field(f.Popup,"keyboardFocusKey")==tiles[2].StableKey,"Left moves to the adjacent column");f.Key(Keys.Down);Check((string)Field(f.Popup,"keyboardFocusKey")==tiles[4].StableKey,"Down enters the odd spanning last tile");f.Key(Keys.Up);Check((string)Field(f.Popup,"keyboardFocusKey")==tiles[2].StableKey,"Up from a wide tile resolves a spatially adjacent tile");}
            f.Key(Keys.Tab);Check((int)Field(f.Popup,"keyboardFocus")==10,"Tab enters fixed DPI controls from any focused tile");
            string snapshot=QuickControls(f.Controls(),layout.Grid.Controls.Top);
            foreach(var tile in tiles){
                Check(!tile.Selected,"tiles have no selected state");f.Click(tile);
                Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"one pointer click opens Control Center Devices page");
                if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
                Check(f.Navigation.Page==PopupPage.Main&&QuickControls(f.Controls(),layout.Grid.Controls.Top)==snapshot,"returning from any tile leaves the fixed controls unchanged");
                Call(f.Popup,"FocusControl",tile);f.Key(Keys.Enter);Check(f.Owner.ControlCenterOpen,"Enter opens Control Center tile details");
                if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
                Call(f.Popup,"FocusControl",tile);f.Key(Keys.Space);Check(f.Owner.ControlCenterOpen,"Space opens Control Center tile details");
                if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
            }
            foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f}){Set(f.Popup,"dpiScale",scale);f.Page(PopupPage.Main);layout=(WirelessLayout)Call(f.Popup,"MainWireless");Call(f.Popup,"UpdateFallbackRegion");
                Check(!f.Popup.Region.IsVisible((GridLayout.TileWidth+4)*scale,GridLayout.TileHeight/2f*scale),"fallback region releases the transparent column gap at every DPI scale");Check(!f.Popup.Region.IsVisible(VisualDesign.PanelWidth/2f*scale,(layout.Grid.Controls.Top-4)*scale),"fallback region releases the gap above fixed controls");Check(f.Popup.Region.IsVisible(VisualDesign.PanelWidth/2f*scale,(layout.Grid.Controls.Top+layout.Grid.Controls.Height/2)*scale),"fixed controls stay in the fallback region");
                foreach(var control in f.Controls())if(control.Id>=0&&!control.Information)Check(control.Rect.Bottom*scale<=f.Popup.ClientSize.Height+1,"all actual input targets fit the scaled client");
            }
        }
    }
    static void GridScrollAndAnimation(){
        foreach(string font in new[]{"normal","large"})using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.PanelLayout="grid";pref.FontSize=font;DeviceSettings.UseTransientConfiguration(pref);f.Owner.NativeMousePresent=true;f.Owner.Current=new BatteryReading {Percent=85,TimestampUtc=DateTime.UtcNow};f.Owner.Dpi=GridDpi(8);f.Owner.Headset=null;f.Owner.Audio=new AudioReading {Devices=new AudioDeviceChoice[0]};var devices=new List<WirelessDevice>();for(int i=0;i<18;i++)devices.Add(Device("scroll-"+i,"设备 "+i,"keyboard"));f.Owner.WirelessDevices=devices.ToArray();Set(f.Popup,"dpiScale",2f);f.Page(PopupPage.Main);f.Popup.SyncDevices();
            var first=(WirelessLayout)Call(f.Popup,"MainWireless");Check(first.Paged,"bounded screen pages the grid");string controls=QuickControls(f.Controls(),first.Grid.Controls.Top);
            Action<float,int> wheel=delegate(float y,int delta){typeof(Control).GetMethod("OnMouseWheel",Private).Invoke(f.Popup,new object[]{new MouseEventArgs(MouseButtons.None,0,30,(int)(y*2),delta)});};
            wheel(first.Grid.Controls.Top+20,-120);Check(f.Navigation.DeviceScroll==0,"wheel over the fixed control card never scrolls tiles (groups may scroll only on overflow)");wheel(30,-120);var next=(WirelessLayout)Call(f.Popup,"MainWireless");Check(next.Start==2&&next.Grid.Controls==first.Grid.Controls&&QuickControls(f.Controls(),next.Grid.Controls.Top)==controls,"wheel over tiles scrolls exactly one row without moving or replacing controls");
            f.Activate(f.ById(902));Check(((WirelessLayout)Call(f.Popup,"MainWireless")).Start==0,"previous page returns to the first full row");f.Activate(f.ById(903));next=(WirelessLayout)Call(f.Popup,"MainWireless");Check(next.Start==first.End&&next.Start%2==0,"next page starts on a grid row boundary");
            f.Navigation.DeviceScroll=0;f.Page(PopupPage.Main);var last=first.Cards[first.Cards.Count-1];Call(f.Popup,"FocusControl",f.Controls().Find(delegate(PopupControl c){return c.DeviceKey==last.Id&&c.Id>=1000&&c.Id<2000;}));int index=first.All.IndexOf(last);f.Key(Keys.Down);next=(WirelessLayout)Call(f.Popup,"MainWireless");var focused=f.Controls().Find(delegate(PopupControl c){return c.StableKey==(string)Field(f.Popup,"keyboardFocusKey");});Check(next.Start==2&&focused.DeviceKey==first.All[index+2].Id,"Down at a viewport edge reveals the next row and preserves its column");
            f.Owner.WirelessDevices=new WirelessDevice[0];f.Navigation.DeviceScroll=0;Set(f.Popup,"dpiScale",1f);f.Page(PopupPage.Main);f.Popup.SyncDevices();int oldHeight=f.Popup.ClientSize.Height;
            pref=DeviceSettings.Current;pref.ReducedMotion=false;DeviceSettings.UseTransientConfiguration(pref);f.Owner.Dpi=null;f.Owner.ConfigurationChanged(false);
            if(!PopupPages.Reduced){Check(((System.Windows.Forms.Timer)Field(f.Popup,"pageAnimation")).Enabled,"DPI group removal uses the existing height animation");Pump(delegate{return !((System.Windows.Forms.Timer)Field(f.Popup,"pageAnimation")).Enabled;});}
            var settled=(WirelessLayout)Call(f.Popup,"MainWireless");Check(f.Popup.ClientSize.Height==settled.Size.Height&&f.Popup.ClientSize.Height<oldHeight,"control group removal settles at the newly calculated height");
        }
    }
    static void HelpActions(){
        using(var f=new Fixture()){
            f.Owner.WirelessDevices=new[]{Device("help-device","帮助设备")};
            f.Page(PopupPage.More);var entry=f.Find("诊断与反馈");Call(f.Popup,"FocusControl",entry);f.Key(Keys.Enter);
            Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Diagnostics,"keyboard entry opens Control Center Diagnostics");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
        }
    }
    static void EmptyCard(){
        using(var f=new Fixture()){
            var layout=WirelessLayout.Build(f.Owner,0,1000);Check(layout.All[0].Id=="empty"&&layout.All[0].Subtitle=="点这里查看原因","empty card shows the requested reason hint");
            var rows=f.Controls();var card=rows.Find(delegate(PopupControl row){return row.DeviceKey=="empty"&&row.Enabled;});Check(card!=null,"empty card has an enabled hit target");
            Check(PopupPages.Hit(rows,new PointF(220,layout.All[0].Top+30))==card,"the empty card, including its meter area, opens Control Center");
            f.Click(card);Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"pointer click opens Control Center from empty card");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
            Call(f.Popup,"FocusControl",card);f.Key(Keys.Space);Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"keyboard space opens Control Center from empty card");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
            var handle=f.Popup.Handle;var tree=(AccessibleObject)Call(f.Popup,"CreateAccessibilityInstance");rows=f.Controls();int index=rows.FindIndex(delegate(PopupControl row){return row.StableKey==card.StableKey;});
            Check(tree.GetChild(index).Description=="点这里查看原因","empty card exposes useful screen-reader description");
            tree.GetChild(index).DoDefaultAction();Check(f.Owner.ControlCenterOpen,"screen-reader default action opens Control Center");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
            Set(f.Owner,"genericBusy",1);layout=WirelessLayout.Build(f.Owner,0,1000);Check(layout.All[0].Subtitle=="正在识别设备…","scanning retains its existing hint");
            rows=f.Controls();Check(!rows.Exists(delegate(PopupControl row){return row.DeviceKey=="empty"&&row.Enabled;}),"scanning card is unavailable to pointer and keyboard");
            tree.GetChild(index).DoDefaultAction();Check(!f.Owner.ControlCenterOpen,"an existing accessible child cannot open Control Center after scanning starts");
            f.Activate(card);Check(!f.Owner.ControlCenterOpen,"router also rejects a stale empty-card action during scanning");
        }
    }
    static void HiddenEmptyCard(){
        using(var f=new Fixture()){
            var device=Device("hidden-mouse","隐藏鼠标");f.Owner.WirelessDevices=new[]{device};
            var pref=DeviceSettings.Current;pref.HiddenDeviceIds.Add(device.Id);DeviceSettings.UseTransientConfiguration(pref);
            f.Owner.GenericError="fixture error";
            var layout=WirelessLayout.Build(f.Owner,0,1000);
            Check(layout.All.Count==1&&layout.All[0].Id=="empty"&&layout.All[0].Subtitle=="设备已隐藏，可在设备管理中恢复","all-hidden card retains the original recovery reason ahead of reader errors");
            var card=f.Controls().Find(delegate(PopupControl row){return row.DeviceKey=="empty";});
            Check(card!=null&&card.Enabled&&card.Detail==layout.All[0].Subtitle,"hidden empty-card target describes recovery");
            f.Click(card);Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"hidden empty-card click opens Control Center Devices");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
            Call(f.Popup,"FocusControl",card);f.Key(Keys.Enter);Check(f.Owner.ControlCenterOpen,"hidden empty-card keyboard action opens Control Center Devices");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
            Set(f.Owner,"genericBusy",1);layout=WirelessLayout.Build(f.Owner,0,1000);
            Check(layout.All[0].Subtitle=="正在识别设备…"&&!f.Controls().Exists(delegate(PopupControl row){return row.DeviceKey=="empty"&&row.Enabled;}),"scanning still disables an all-hidden empty card");
            f.Activate(card);Check(!f.Owner.ControlCenterOpen,"stale hidden-card action is rejected during scanning");Set(f.Owner,"genericBusy",0);
            f.Owner.WirelessDevices=new WirelessDevice[0];
            Check(WirelessLayout.Build(f.Owner,0,1000).All[0].Subtitle=="点这里查看原因","offline hidden settings alone do not claim all detected devices are hidden");
        }
    }
    static void EmptyReasonsAndBounds(){
        using(var f=new Fixture()){
            f.Owner.GenericReady=false;f.Owner.GenericError="fixture error";f.Owner.GenericFailureCount=1;f.Owner.GenericHealthSummary="fixture health";
            Check(WirelessLayout.Build(f.Owner,0,1000).All[0].Subtitle=="点这里查看原因","reader-unavailable subtitle");
            Set(f.Owner,"genericBusy",1);Check(WirelessLayout.Build(f.Owner,0,1000).All[0].Subtitle=="正在识别设备…","scanning subtitle");Set(f.Owner,"genericBusy",0);
            f.Owner.GenericReady=true;f.Owner.GenericError=null;f.Owner.GenericFailureCount=0;f.Owner.GenericHealthSummary=null;
            Check(WirelessLayout.Build(f.Owner,0,1000).All[0].Subtitle=="点这里查看原因","no-device subtitle");
            var device=Device("hidden-reason","隐藏键盘","keyboard");f.Owner.WirelessDevices=new[]{device};
            var pref=DeviceSettings.Current;pref.HiddenDeviceIds.Add(device.Id);DeviceSettings.UseTransientConfiguration(pref);
            Check(WirelessLayout.Build(f.Owner,0,1000).All[0].Subtitle=="设备已隐藏，可在设备管理中恢复","all-hidden subtitle");
        }
    }
    static void HiddenDetails(){
        using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.HiddenDeviceIds.Add("hidden-generic");DeviceSettings.UseTransientConfiguration(pref);
            f.Owner.WirelessDevices=new[]{Device("hidden-generic","隐藏鼠标")};
            f.Owner.ShowControlCenterForDevice(ControlCenterPage.Devices,"hidden-generic");
            Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null&&f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices,"hidden device remains reachable via unified Control Center");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
        }
    }
    static void TrayRulesAndPins(){
        using(var f=new Fixture()){
            f.Owner.NativeMousePresent=true;f.Owner.WirelessDevices=new[]{Device("mouse-a","鼠标 A"),Device("keyboard-b","键盘 B","keyboard"),Device("hidden-c","隐藏设备")};
            foreach(string source in new[]{"active","lowest","auto","mouse","headset","keyboard"}){
                var pref=DeviceSettings.Current.Clone();pref.TraySource=source;pref.TrayDeviceId=null;f.Owner.SavePreferences(pref);
                Check(DeviceSettings.Current.TraySource==source&&DeviceSettings.Current.TrayDeviceId==null,"tray source saves cleanly: "+source);
            }
            var pinned=DeviceSettings.Current.Clone();pinned.TrayDeviceId="mouse-a";f.Owner.SavePreferences(pinned);
            Check(DeviceSettings.Current.TrayDeviceId=="mouse-a","tray fixed device persists");
        }
    }
    static void HiddenFixedDevices(){
        using(var f=new Fixture()){
            var device=Device("hidden-pin","隐藏设备");f.Owner.WirelessDevices=new[]{device};
            var pref=DeviceSettings.Current.Clone();pref.HiddenDeviceIds.Add(device.Id);pref.DeviceAliases[device.Id]="隐藏设备别名";pref.TrayDeviceId=device.Id;f.Owner.SavePreferences(pref);
            Check(DeviceSettings.Current.TrayDeviceId==device.Id&&DeviceSettings.Current.HiddenDeviceIds.Contains(device.Id),"hidden fixed device persists cleanly");
        }
    }
    static void LegacyVolumeDefaults(){
        string root=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"ui-menu-settings-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);string path=Path.Combine(root,"settings.json");
        var fresh=DeviceSettings.LoadBindings(path);Check(fresh.VolumeCollapsed&&fresh.TraySource=="active","missing configuration defaults to collapsed volume and active tray");
        using(var f=new Fixture()){
            DeviceSettings.UseTransientConfiguration(fresh);var rows=f.Controls();Check(!rows.Exists(delegate(PopupControl row){return row.Id==240;})&&rows.Exists(delegate(PopupControl row){return row.Id==241&&row.Text=="展开系统音量";}),"a new installation actually starts with the main volume slider collapsed");
        }
        File.WriteAllText(path,"{\"SchemaVersion\":1}");var old=DeviceSettings.LoadBindings(path);Check(!old.VolumeCollapsed&&old.TraySource=="mouse","old omitted fields keep expanded volume and mouse tray");
        foreach(string source in new[]{"active","auto","mouse","headset","keyboard","lowest"}){
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"TraySource\":\""+source+"\"}");var loaded=DeviceSettings.LoadBindings(path);Check(!loaded.VolumeCollapsed&&loaded.TraySource==source,"legacy configuration without VolumeCollapsed keeps expanded volume: "+source);
        }
        foreach(bool collapsed in new[]{false,true})foreach(string source in new[]{"active","auto","mouse","headset","keyboard","lowest"}){
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"VolumeCollapsed\":"+(collapsed?"true":"false")+",\"TraySource\":\""+source+"\",\"TrayDeviceId\":\"offline-pin\"}");var loaded=DeviceSettings.LoadBindings(path);
            Check(loaded.VolumeCollapsed==collapsed&&loaded.TraySource==source&&loaded.TrayDeviceId=="offline-pin","legacy explicit values survive: "+source+"/"+collapsed);DeviceSettings.SaveBindings(path,loaded);loaded=DeviceSettings.LoadBindings(path);
            Check(loaded.SchemaVersion==1&&loaded.Clone().VolumeCollapsed==collapsed&&loaded.TraySource==source&&loaded.TrayDeviceId=="offline-pin","configuration format and explicit values round-trip unchanged");
        }
        typeof(DeviceSettings).GetMethod("UseDefaults",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,null);
        Check(!DeviceSettings.Current.VolumeCollapsed,"an unreadable existing configuration retains the prior expanded fallback");DeviceSettings.UseTransientConfiguration(old);
    }
    static void NativePins(){
        using(var f=new Fixture()){
            f.Owner.NativeMousePresent=true;f.Owner.Headset=new HeadsetReading {Connected=true,ConnectionVerified=true,ReceiverPresent=true,Percent=80,BatteryTimestampUtc=DateTime.UtcNow};
            foreach(string id in new[]{"native:mouse","native:headset"}){
                var pref=DeviceSettings.Current.Clone();pref.TrayDeviceId=id;f.Owner.SavePreferences(pref);
                Check(DeviceSettings.Current.TrayDeviceId==id,"native pin persists: "+id);
            }
        }
    }
    static void TrayPaginationAndIdentity(){
        using(var f=new Fixture()){
            var nav=new PopupNavigation {Page=PopupPage.Audio,VisibleChoices=2};var seen=new HashSet<string>();
            for(int offset=0;offset<10;offset+=2){nav.Offset=offset;var page=PopupPages.Build(f.Owner,nav,false);foreach(var row in page)if(row.Id!=6&&row.Id!=7&&row.Id!=8)seen.Add(row.Text);Check(PopupPages.SizeFor(page).Width==260&&PopupPages.SizeFor(page).Height<300,"slim audio page uses bounded pagination");}
            Check(seen.Count>=5,"pagination reaches all slim audio rows");
        }
    }
    static void HelpAccessibilityAndBounds(){
        using(var f=new Fixture()){
            f.Owner.WirelessDevices=new[]{Device("help-device","帮助设备")};
            f.Page(PopupPage.More);var handle=f.Popup.Handle;var tree=(AccessibleObject)Call(f.Popup,"CreateAccessibilityInstance");var controls=f.Controls();
            for(int i=0;i<controls.Count;i++){
                var row=controls[i];var child=tree.GetChild(i);string expectedName=String.IsNullOrEmpty(row.AccessibleName)?row.Text:row.AccessibleName;
                Check(child.Name==expectedName&&child.Description==row.Detail,"more page uses shared screen-reader text model");
                Check(child.Role==(row.Information?AccessibleRole.StaticText:AccessibleRole.PushButton),"more page uses existing accessible control roles");
            }
            f.Key(Keys.Tab);Check((int)Field(f.Popup,"keyboardFocus")==6,"more page keyboard navigation starts with shared back control");
            f.Key(Keys.Tab);Check((int)Field(f.Popup,"keyboardFocus")==PopupPages.ControlCenterEntryId,"Tab reaches Control Center entry immediately");
        }
    }
    static void SkinPluginLauncherOrderAndGuards(){
        string root=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"skin-launcher-test-"+Guid.NewGuid().ToString("N"));
        string exeDir=Path.Combine(root,"plugin");
        string builtInDir=Path.Combine(exeDir,"skins");
        string userDir=Path.Combine(root,"user-skins");
        string settingsPath=Path.Combine(root,"settings.json");
        string fakeExe=Path.Combine(exeDir,"MyFinderSkinWidget.exe");
        string openedDir=null;
        Directory.CreateDirectory(builtInDir);
        Directory.CreateDirectory(userDir);
        File.WriteAllText(fakeExe,"stub");
        // Omit "category" to exercise DefaultCategoryFor alongside BuiltInOrder ranking.
        File.WriteAllText(Path.Combine(builtInDir,"bento-glass.json"),"{\"name\":\"Bento\"}",new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(builtInDir,"pro-telemetry-dock.json"),"{\"name\":\"Pro Dock\"}",new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(builtInDir,"tws-earbuds-studio.json"),"{\"name\":\"TWS Studio\"}",new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(builtInDir,"obsidian-ultra-slim.json"),"{\"name\":\"Obsidian Slim\"}",new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(userDir,"aaa-custom.json"),"{\"name\":\"Custom\"}",new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(builtInDir,"skin.schema.json"),"{\"title\":\"MyFinder Transparent Skin Widget Schema v2\"}",new System.Text.UTF8Encoding(false));

        var prevUser=SkinPluginLauncher.UserSkinsDirectoryOverride;
        var prevSettings=SkinPluginLauncher.SettingsPathOverride;
        var prevOpen=SkinPluginLauncher.OpenFolderActionOverride;
        SkinPluginLauncher.UserSkinsDirectoryOverride=delegate{return userDir;};
        SkinPluginLauncher.SettingsPathOverride=delegate{return settingsPath;};
        SkinPluginLauncher.OpenFolderActionOverride=delegate(string dir){openedDir=dir;};
        try{
            var skins=SkinPluginLauncher.DiscoverSkins(fakeExe);
            Check(skins.Count==5,"discovers 4 built-in + 1 custom skin");
            Check(skins[0].FileName=="bento-glass.json"&&skins[1].FileName=="pro-telemetry-dock.json"&&skins[2].FileName=="tws-earbuds-studio.json"&&skins[3].FileName=="obsidian-ultra-slim.json"&&skins[4].FileName=="aaa-custom.json","newer built-in skins sort ahead of custom skins in deterministic built-in order");
            Check(skins[1].Category=="card"&&skins[2].Category=="card"&&skins[3].Category=="compact","DefaultCategoryFor classifies pro-telemetry-dock and tws-earbuds-studio as card and obsidian-ultra-slim as compact");

            // Schema copy: initial copy -> refreshes outdated MyFinder schema -> preserves user-authored & oversized (>256KB) files
            SkinPluginLauncher.OpenUserSkinsFolder(fakeExe);
            string dstSchema=Path.Combine(userDir,"skin.schema.json");
            Check(openedDir==userDir&&File.Exists(dstSchema)&&File.ReadAllText(dstSchema).Contains("v2"),"OpenUserSkinsFolder copies built-in schema into empty user directory");

            File.WriteAllText(dstSchema,"{\"title\":\"MyFinder Transparent Skin Widget Schema v1\"}",new System.Text.UTF8Encoding(false));
            SkinPluginLauncher.OpenUserSkinsFolder(fakeExe);
            Check(File.ReadAllText(dstSchema).Contains("v2"),"OpenUserSkinsFolder upgrades older MyFinder-owned schema file");

            File.WriteAllText(dstSchema,"{\"title\":\"User Custom Schema\"}",new System.Text.UTF8Encoding(false));
            SkinPluginLauncher.OpenUserSkinsFolder(fakeExe);
            Check(File.ReadAllText(dstSchema).Contains("User Custom Schema"),"OpenUserSkinsFolder preserves non-MyFinder user schema file");

            File.WriteAllText(dstSchema,new string('x',270000),new System.Text.UTF8Encoding(false));
            SkinPluginLauncher.OpenUserSkinsFolder(fakeExe);
            Check(new FileInfo(dstSchema).Length==270000,"OpenUserSkinsFolder skips unbounded read/overwrite on oversized (>256KB) schema file");

            string err;
            Check(SkinPluginLauncher.UpdateOptions(delegate(SkinPluginOptions o){o.SkinName="pro-telemetry-dock.json";o.OpacityPercent=90;},out err)&&err==null,"UpdateOptions persists pro-telemetry-dock.json cleanly");
            var opts=SkinPluginLauncher.ReadOptions();
            Check(opts.SkinName=="pro-telemetry-dock.json"&&opts.OpacityPercent==90,"ReadOptions round-trips persisted options");
            Check(Directory.GetFiles(root,"*.tmp.*").Length==0,"SaveSettingsDto leaves zero temp files behind");

            // Handle verification, UNC/blank path fail-closed, oversized settings fallback, and watchdog clock-skew/overflow guards
            Check(!SkinPluginLauncher.TryVerifyOpenedLocalHandle(null),"TryVerifyOpenedLocalHandle rejects null handle");
            Check(SkinPluginLauncher.HasReparsePointInPath(null)&&SkinPluginLauncher.HasReparsePointInPath(@"\\server\share\skins"),"HasReparsePointInPath fails closed on null and UNC paths");
            SkinPluginLauncher.SettingsPathOverride=delegate{return @"\\server\share\settings.json";};
            Check(!SkinPluginLauncher.UpdateOptions(delegate(SkinPluginOptions o){o.TopMost=true;},out err)&&err!=null&&err.Contains("非本地"),"UpdateOptions refuses UNC settings path");
            SkinPluginLauncher.SettingsPathOverride=delegate{return settingsPath;};

            string bigSettings=Path.Combine(root,"oversized-settings.json");
            File.WriteAllText(bigSettings,new string(' ',40000),new System.Text.UTF8Encoding(false));
            SkinPluginLauncher.SettingsPathOverride=delegate{return bigSettings;};
            Check(SkinPluginLauncher.ReadOptions().SkinName==SkinPluginLauncher.DefaultSkinFileName,"ReadOptions rejects oversized >32 KiB settings without unbounded read");
            SkinPluginLauncher.SettingsPathOverride=delegate{return settingsPath;};

            var wd=new SkinPluginWatchdog();
            DateTime t0=new DateTime(2026,12,14,10,0,0,DateTimeKind.Utc);
            wd.Observe(t0,true,null);
            Check(!wd.Observe(t0.AddSeconds(1),false,null),"watchdog arms backoff timer on unexpected exit");
            // Large backward clock jump (>35s) re-anchors nextAttempt instead of stalling indefinitely
            Check(!wd.Observe(t0.AddHours(-1),false,null),"watchdog re-anchors backoff on backward clock jump");
            Check(wd.Observe(t0.AddHours(-1).AddSeconds(3),false,null),"watchdog triggers restart 3s after re-anchored backward clock");
            // Near DateTime.MaxValue does not overflow when computing nextAttempt
            var wdMax=new SkinPluginWatchdog();
            DateTime nearMax=DateTime.SpecifyKind(DateTime.MaxValue.AddSeconds(-1),DateTimeKind.Utc);
            wdMax.Observe(nearMax,true,null);
            Check(!wdMax.Observe(nearMax,false,null),"watchdog near DateTime.MaxValue clamps nextAttempt without ArgumentOutOfRangeException");
        }finally{
            SkinPluginLauncher.UserSkinsDirectoryOverride=prevUser;
            SkinPluginLauncher.SettingsPathOverride=prevSettings;
            SkinPluginLauncher.OpenFolderActionOverride=prevOpen;
            try{if(Directory.Exists(root))Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    [STAThread] static int Main(string[] args){
        var cached=typeof(DeviceSettings).GetField("current",BindingFlags.Static|BindingFlags.NonPublic);object previous=cached.GetValue(null);
        try{
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);NativeDisplay.EnableDpiAwareness();Application.EnableVisualStyles();
            Run("showcase timer lifecycle",ShowcaseTimerLifecycle);
            Run("layout preview bounds, names, checkmarks and chooser isolation",LayoutThumbnails);Run("opening fill lifetime, refresh, reopen and reduced motion",OpeningLifecycle);Run("hidden popup paint paths and exact final-frame presentation",OpeningPresentation);
            if(args.Length==1&&args[0]=="--polish"){Run("layout preferences, immediate save and popup heights",PanelLayoutPreferences);Console.WriteLine(checks+" checks, "+failures+" failed groups");return failures==0?0:1;}
            Run("grid overflow keyboard reveal and independent pointer wheel matrix",GridOverflowKeyboardAndWheel);
            Run("grid overflow accessibility clipping, mutation and stable identity",GridOverflowAccessibilityAndMutation);
            if(args.Length==1&&args[0]=="--grid-overflow")return failures==0?0:1;
            Run("grid pointer, spatial keyboard, focus and fallback region",GridInputAndRegion);Run("grid whole-row scroll, fixed controls and group height animation",GridScrollAndAnimation);
            if(args.Length==1&&args[0]=="--grid")return failures==0?0:1;
            Run("layout preferences, immediate save and popup heights",PanelLayoutPreferences);
            Run("more-options rows",MoreRows);Run("control center and desktop placement entries",ControlCenterPlacementEntries);Run("preference order",PreferenceOrder);Run("font size preferences, large layout and 96 DPI integer coordinates",FontSizePreferencesAndLayout);Run("help actions and routes",HelpActions);Run("empty-card entry",EmptyCard);Run("hidden empty-card recovery",HiddenEmptyCard);Run("empty reasons and wrapped bounds",EmptyReasonsAndBounds);Run("hidden detail access",HiddenDetails);Run("tray rules and fixed devices",TrayRulesAndPins);Run("hidden fixed devices",HiddenFixedDevices);Run("native pin consistency",NativePins);Run("tray pagination and identity",TrayPaginationAndIdentity);Run("new and legacy volume defaults",LegacyVolumeDefaults);Run("help accessibility and bounds",HelpAccessibilityAndBounds);Run("SkinPluginLauncher built-in ordering, schema bounds, and atomic settings",SkinPluginLauncherOrderAndGuards);Run("ThemedContextMenu font lifecycle, dynamic dropdowns, and disposed guards",ThemedContextMenuLifecycleAndGuards);Run("ThemedContextMenu six themes, high contrast, and static wiring scan",ThemedContextMenuSixThemesAndStaticScan);Run("PopupPages DPI stages, VolumeTrack bounds, and null wireless guards",PopupPagesSafetyGuards);Run("ThemedToastPopup NaN/Infinity scale and lifecycle guards",ThemedToastPopupScaleAndLifecycleGuards);
            Console.WriteLine(checks+" checks, "+failures+" failed groups; fake devices, no real clipboard/browser/settings writes");return failures==0?0:1;
        }finally{VisualDesign.HighContrastOverride=null;cached.SetValue(null,previous);}
    }
    static void PopupPagesSafetyGuards(){
        // 1. VolumeTrack clamps narrow width to >= 0 and VolumeAt handles zero/negative/NaN safely
        var narrowRow=new RectangleF(0,0,20,80);
        var track=PopupPages.VolumeTrack(narrowRow);
        Check(track.Width==0f,"VolumeTrack clamps narrow row width to 0 instead of negative");
        Check(PopupPages.VolumeAt(narrowRow,5f)==0&&PopupPages.VolumeAt(narrowRow,float.NaN)==0,"VolumeAt returns 0 safely on zero-width track or NaN x");
        Check(PopupPages.VolumeAt((PopupControl)null,50f)==0,"VolumeAt(PopupControl) handles null control safely");

        // 2. Null controls list guards
        Check(PopupPages.FindStable(null,"k")==null&&PopupPages.ReconcileFocus(null,"k",0)==null&&PopupPages.Hit(null,PointF.Empty)==null,"FindStable/ReconcileFocus/Hit handle null controls list safely");
        Check(PopupPages.SizeFor(null).Height>0,"SizeFor handles null controls list safely");

        // 3. BuildWireless, BuildGrid, and WithIdentity handle null Dpi.Stages and null WirelessDevices / null elements cleanly
        using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.PanelLayout="ring";DeviceSettings.UseTransientConfiguration(pref);
            f.Owner.NativeMousePresent=true;f.Owner.GenericReady=true;
            f.Owner.Current=new BatteryReading {Percent=80,TimestampUtc=DateTime.UtcNow};
            f.Owner.Dpi=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("null-stages"),Stages=null};
            f.Owner.WirelessDevices=null;
            var nativeCard=new WirelessCard {Id="native:mouse",Name="ATK Mouse",NativeMouse=true,Battery=UiState.Mouse(f.Owner.Current,null,DateTime.UtcNow),Dpi=f.Owner.Dpi};
            var wirelessCard=new WirelessCard {Id="device-000000000000000000000001",Name="Wireless Mouse",Battery=new BatteryView {Percent=60,Fresh=true}};
            var layout=new WirelessLayout();
            layout.All.Add(nativeCard);layout.All.Add(wirelessCard);
            layout.Cards.Add(nativeCard);layout.Cards.Add(wirelessCard);
            var rows=PopupPages.Build(f.Owner,new PopupNavigation {Page=PopupPage.Main},true,layout);
            Check(rows!=null&&rows.Count>0,"PopupPages.Build survives null Dpi.Stages and null WirelessDevices in ring layout");
            f.Owner.WirelessDevices=new WirelessDevice[]{null};
            pref=DeviceSettings.Current;pref.PanelLayout="grid";DeviceSettings.UseTransientConfiguration(pref);
            layout.Grid=new GridLayout();
            layout.Grid.Groups.Add(new GridControlGroup {Card=nativeCard,Count=2});
            rows=PopupPages.Build(f.Owner,new PopupNavigation {Page=PopupPage.Main},true,layout);
            Check(rows!=null&&rows.Count>0,"PopupPages.Build survives null Dpi.Stages and null WirelessDevices element in grid layout");
        }
    }
    static void ThemedContextMenuLifecycleAndGuards(){
        ThemedContextMenu.Apply(null);
        var disposedMenu=new ContextMenuStrip();
        disposedMenu.Dispose();
        ThemedContextMenu.Apply(disposedMenu);
        ThemedContextMenu.SyncMenuTheme(disposedMenu);
        Check(true,"Apply and SyncMenuTheme safely no-op on null or disposed ContextMenuStrip");

        using(var menu=new ContextMenuStrip()){
            var parentItem=new ToolStripMenuItem("动态子菜单");
            var dynamicDrop=new ToolStripDropDownMenu();
            parentItem.DropDown=dynamicDrop;
            menu.Items.Add(parentItem);
            ThemedContextMenu.Apply(menu);
            Check(ReferenceEquals(dynamicDrop.Renderer,menu.Renderer)&&!dynamicDrop.ShowImageMargin,"SyncItem styles empty attached DropDown submenus");
        }

        ThemedContextMenu.DisposeSharedFonts();
        using(var rebuilt=new ContextMenuStrip()){
            rebuilt.Items.Add(new ToolStripMenuItem("重建字体测试"));
            ThemedContextMenu.Apply(rebuilt);
            Check(rebuilt.Font!=null&&rebuilt.Font.Height>0,"shared menu fonts recreate cleanly after DisposeSharedFonts");
            // Verify renderer overrides tolerate null event args without throwing NullReferenceException
            var renderer=rebuilt.Renderer;
            var invokeFlags=BindingFlags.Instance|BindingFlags.NonPublic;
            renderer.GetType().GetMethod("OnRenderItemText",invokeFlags).Invoke(renderer,new object[]{null});
            renderer.GetType().GetMethod("OnRenderItemCheck",invokeFlags).Invoke(renderer,new object[]{null});
            renderer.GetType().GetMethod("OnRenderSeparator",invokeFlags).Invoke(renderer,new object[]{null});
            renderer.GetType().GetMethod("OnRenderArrow",invokeFlags).Invoke(renderer,new object[]{null});
            Check(true,"ThemedMenuRenderer overrides ignore null render args safely");
        }
        var clamped=ThemedContextMenu.ComputeSafeTopLevelLocation(new Rectangle(5000,5000,-100,-200),new Point(100,100),new Rectangle(0,0,1920,1080),new Rectangle(0,0,1920,1040),null,false);
        Check(clamped.X<=1918&&clamped.Y<=1036,"ComputeSafeTopLevelLocation clamps negative menu dimensions inside work area");

        // All ThemedContextMenu P/Invokes (including dwmapi.dll) pin DllImportSearchPath.System32
        foreach (Type menuType in new[] { typeof(ThemedContextMenu), typeof(MyFinder.SharedUi.NoActivateMenuHost) }) {
            int cmDllCount=0; bool cmAllSys32=true;
            foreach(var mi in menuType.GetMethods(BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public)){
                if(Attribute.IsDefined(mi,typeof(System.Runtime.InteropServices.DllImportAttribute))){
                    cmDllCount++;
                    var sp=(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(mi,typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
                    if(sp==null||sp.Paths!=System.Runtime.InteropServices.DllImportSearchPath.System32) cmAllSys32=false;
                }
            }
            Check(cmDllCount==(menuType==typeof(ThemedContextMenu) ? 2 : 7)&&cmAllSys32,
                menuType.Name+" pins all dwmapi/user32 P/Invokes to DllImportSearchPath.System32");
        }

        // Renderer saves and restores Graphics state (no PixelOffsetMode/SmoothingMode leak) and skips zero-size items
        using(var renderMenu=new ContextMenuStrip()){
            var item=new ToolStripMenuItem("高亮项") { Size=new Size(140,28) };
            item.Select();
            renderMenu.Items.Add(item);
            renderMenu.Size=new Size(160,40);
            ThemedContextMenu.Apply(renderMenu);
            var renderer=renderMenu.Renderer;
            var invokeFlags=BindingFlags.Instance|BindingFlags.NonPublic;
            using(var bmp=new Bitmap(160,40))using(var g=Graphics.FromImage(bmp)){
                g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.None;
                g.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.Default;
                renderer.GetType().GetMethod("OnRenderMenuItemBackground",invokeFlags).Invoke(renderer,new object[]{new ToolStripItemRenderEventArgs(g,item)});
                Check(g.SmoothingMode==System.Drawing.Drawing2D.SmoothingMode.None&&g.PixelOffsetMode==System.Drawing.Drawing2D.PixelOffsetMode.Default,"OnRenderMenuItemBackground restores Graphics SmoothingMode and PixelOffsetMode");
                renderer.GetType().GetMethod("OnRenderItemCheck",invokeFlags).Invoke(renderer,new object[]{new ToolStripItemImageRenderEventArgs(g,item,Rectangle.Empty)});
                renderer.GetType().GetMethod("OnRenderArrow",invokeFlags).Invoke(renderer,new object[]{new ToolStripArrowRenderEventArgs(g,item,Rectangle.Empty,Color.White,ArrowDirection.Right)});
                Check(g.SmoothingMode==System.Drawing.Drawing2D.SmoothingMode.None,"OnRenderItemCheck and OnRenderArrow restore Graphics SmoothingMode");
                var zeroItem=new ToolStripMenuItem("空尺寸") { AutoSize=false, Size=Size.Empty };
                renderer.GetType().GetMethod("OnRenderItemText",invokeFlags).Invoke(renderer,new object[]{new ToolStripItemTextRenderEventArgs(g,zeroItem,"空尺寸",Rectangle.Empty,Color.White,renderMenu.Font,TextFormatFlags.Right)});
                Check(true,"ThemedMenuRenderer safely skips zero-size items without throwing");
            }
        }
    }
    static void ThemedToastPopupScaleAndLifecycleGuards(){
        var req=new ThemedToastRequest {
            Severity=BatteryAlertSeverity.Warning,
            Title="低电量提醒",
            Body="鼠标电量仅剩 15%，请及时充电。",
            DeviceKind="mouse",
            Percent=15
        };
        foreach(float badScale in new[]{float.NaN,float.PositiveInfinity,float.NegativeInfinity,-2f,0f,10f}){
            using(var toast=new ThemedToastPopup(req,true,badScale,null)){
                float uiScale=(float)Field(toast,"uiScale");
                Check(!Single.IsNaN(uiScale)&&!Single.IsInfinity(uiScale)&&uiScale>=1f&&uiScale<=3f,"ThemedToastPopup clamps invalid initial scale: "+badScale);
                Check(toast.ClientSize.Width>100&&toast.ClientSize.Height>60,"ThemedToastPopup builds positive bounds for scale: "+badScale);
                using(var bmp=new Bitmap(toast.ClientSize.Width,toast.ClientSize.Height))
                using(var g=Graphics.FromImage(bmp)){
                    typeof(ThemedToastPopup).GetMethod("OnPaint",Private).Invoke(toast,new object[]{new PaintEventArgs(g,new Rectangle(Point.Empty,toast.ClientSize))});
                }
            }
        }
        int fired=0;
        var disposedToast=new ThemedToastPopup(req,false,1.5f,delegate{fired++;});
        disposedToast.UpdateAppearance(true,float.NaN);
        float afterNan=(float)Field(disposedToast,"uiScale");
        Check(afterNan==1f,"UpdateAppearance resets NaN scale to 1f");
        disposedToast.UpdateAppearance(false,float.PositiveInfinity);
        float afterInf=(float)Field(disposedToast,"uiScale");
        Check(afterInf==1f,"UpdateAppearance resets Infinity scale to 1f");
        disposedToast.Dispose();
        disposedToast.TriggerAction(ToastActionKind.Dismiss);
        disposedToast.TriggerAction(ToastActionKind.Dismiss);
        Check(fired==1,"TriggerAction after Dispose does not throw and remains single-fire");
    }
    static string BuildTestDonorToken(System.Security.Cryptography.RSACryptoServiceProvider rsa){
        string json="{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\"RC9Test\",\"badge\":\"star\",\"tier\":\"supporter\",\"issued\":\"2026-12-28\",\"key_id\":\"primary\"}";
        byte[] payload=System.Text.Encoding.UTF8.GetBytes(json);
        byte[] sig=rsa.SignData(payload,System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
        return SupporterBadgeVerifier.TokenPrefix+Convert.ToBase64String(payload).TrimEnd('=').Replace('+','-').Replace('/','_')+"."+Convert.ToBase64String(sig).TrimEnd('=').Replace('+','-').Replace('/','_');
    }
    static bool CloseTo(Color a,Color b,int tol){
        return Math.Abs(a.R-b.R)<=tol&&Math.Abs(a.G-b.G)<=tol&&Math.Abs(a.B-b.B)<=tol;
    }
    static Bitmap RenderMenuSample(string style,bool dark,bool hc,string donorToken){
        DeviceSettings.UseTransientConfiguration(new AudioBindings {ThemeStyle=style,Theme=dark?"dark":"light",SupporterToken=donorToken,ReducedMotion=true,RememberReadings=false});
        VisualDesign.HighContrastOverride=hc;
        var invokeFlags=BindingFlags.Instance|BindingFlags.NonPublic;
        using(var menu=new ContextMenuStrip {AutoSize=false,Size=new Size(200,96)}){
            var hoverItem=new ToolStripMenuItem("悬停项") {AutoSize=false,Size=new Size(192,28),Checked=true};
            hoverItem.Select();
            var sep=new ToolStripSeparator {AutoSize=false,Size=new Size(192,8)};
            var subItem=new ToolStripMenuItem("子菜单") {AutoSize=false,Size=new Size(192,28)};
            subItem.DropDownItems.Add(new ToolStripMenuItem("子项"));
            menu.Items.Add(hoverItem);
            menu.Items.Add(sep);
            menu.Items.Add(subItem);
            ThemedContextMenu.Apply(menu);
            var renderer=menu.Renderer;
            var bmp=new Bitmap(200,96);
            using(var g=Graphics.FromImage(bmp)){
                g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.None;
                g.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.Default;
                var bgArgs=new ToolStripRenderEventArgs(g,menu,new Rectangle(0,0,200,96),menu.BackColor);
                renderer.GetType().GetMethod("OnRenderToolStripBackground",invokeFlags).Invoke(renderer,new object[]{bgArgs});
                renderer.GetType().GetMethod("OnRenderToolStripBorder",invokeFlags).Invoke(renderer,new object[]{bgArgs});
                renderer.GetType().GetMethod("OnRenderMenuItemBackground",invokeFlags).Invoke(renderer,new object[]{new ToolStripItemRenderEventArgs(g,hoverItem)});
                renderer.GetType().GetMethod("OnRenderItemCheck",invokeFlags).Invoke(renderer,new object[]{new ToolStripItemImageRenderEventArgs(g,hoverItem,new Rectangle(0,0,24,28))});
                renderer.GetType().GetMethod("OnRenderItemText",invokeFlags).Invoke(renderer,new object[]{new ToolStripItemTextRenderEventArgs(g,hoverItem,"悬停项",new Rectangle(28,0,140,28),menu.ForeColor,menu.Font,TextFormatFlags.Left)});
                var sepState=g.Save();g.TranslateTransform(0,32);
                renderer.GetType().GetMethod("OnRenderSeparator",invokeFlags).Invoke(renderer,new object[]{new ToolStripSeparatorRenderEventArgs(g,sep,false)});
                g.Restore(sepState);
                var subState=g.Save();g.TranslateTransform(0,44);
                renderer.GetType().GetMethod("OnRenderArrow",invokeFlags).Invoke(renderer,new object[]{new ToolStripArrowRenderEventArgs(g,subItem,new Rectangle(170,0,20,28),menu.ForeColor,ArrowDirection.Right)});
                g.Restore(subState);
                Check(g.SmoothingMode==System.Drawing.Drawing2D.SmoothingMode.None&&g.PixelOffsetMode==System.Drawing.Drawing2D.PixelOffsetMode.Default,"Graphics state restored after rendering "+style+" dark="+dark+" hc="+hc);
            }
            return bmp;
        }
    }
    static int BitmapDiff(Bitmap a,Bitmap b){
        int diff=0;
        for(int y=0;y<a.Height;y+=2)for(int x=0;x<a.Width;x+=2)if(a.GetPixel(x,y).ToArgb()!=b.GetPixel(x,y).ToArgb())diff++;
        return diff;
    }
    static void ThemedContextMenuSixThemesAndStaticScan(){
        var prevPref=DeviceSettings.Current;
        var prevPub=SupporterBadgeVerifier.PublicKeyOverride;
        var prevHc=VisualDesign.HighContrastOverride;
        try{
            string donorToken;
            using(var rsa=new System.Security.Cryptography.RSACryptoServiceProvider(2048)){
                rsa.PersistKeyInCsp=false;
                SupporterBadgeVerifier.PublicKeyOverride=rsa.ToXmlString(false);
                donorToken=BuildTestDonorToken(rsa);
            }
            string[] keys=MyFinder.SharedUi.ThemeTokens6.Keys;
            foreach(bool dark in new[]{false,true}){
                var shots=new Dictionary<string,Bitmap>();
                try{
                    foreach(string key in keys){
                        int expectedCorner=key=="nothing"?1:2;
                        Check(ThemedContextMenu.ResolveDwmCornerPreference(key,false)==expectedCorner,"DWM corner for "+key+" is "+expectedCorner);
                        Check(ThemedContextMenu.ResolveDwmCornerPreference(key,true)==0,"DWM corner high contrast returns DWMWCP_DEFAULT for "+key);
                        var tokens=MyFinder.SharedUi.ThemeTokens6.Get(key,dark);
                        Color border=ThemedContextMenu.ResolveMenuBorderColor(tokens,false);
                        Check(MyFinder.SharedUi.ThemeTokens6.ContrastRatio(border,tokens.OpaqueSurface)>=1.25,"menu border contrast >= 1.25 for "+key+" dark="+dark);
                        Check(ThemedContextMenu.ResolveMenuBorderColor(tokens,true)==SystemColors.WindowText,"high contrast menu border uses WindowText");

                        Bitmap normal=RenderMenuSample(key,dark,false,donorToken);
                        shots[key]=normal;
                        using(Bitmap hcBmp=RenderMenuSample(key,dark,true,donorToken)){
                            Check(BitmapDiff(normal,hcBmp)>200,"high contrast visibly strips decorative theme paint for "+key+" dark="+dark);
                        }
                        if(key=="leica"){
                            Color brass=dark?Color.FromArgb(212,172,98):Color.FromArgb(142,100,32);
                            bool foundBrass=false;
                            for(int y=4;y<24&&!foundBrass;y++)for(int x=6;x<=12&&!foundBrass;x++)if(CloseTo(normal.GetPixel(x,y),brass,12))foundBrass=true;
                            Check(foundBrass,"leica hover renders brass left indicator bar (dark="+dark+")");
                            using(Bitmap hcLeica=RenderMenuSample("leica",dark,true,donorToken)){
                                bool hcBrass=false;
                                for(int y=4;y<24&&!hcBrass;y++)for(int x=6;x<=12&&!hcBrass;x++)if(CloseTo(hcLeica.GetPixel(x,y),brass,12))hcBrass=true;
                                Check(!hcBrass,"high contrast disables leica brass bar (dark="+dark+")");
                            }
                        }
                        if(key=="retro"){
                            Color lip=dark?Color.FromArgb(16,19,22):Color.FromArgb(157,167,166);
                            Check(CloseTo(normal.GetPixel(100,93),lip,4)&&CloseTo(normal.GetPixel(100,94),lip,4),"retro menu renders solid 2px bottom keycap lip (dark="+dark+")");
                        }
                        if(key=="nothing"){
                            Color red=dark?Color.FromArgb(255,85,56):Color.FromArgb(214,54,29);
                            bool foundRed=false;
                            for(int y=6;y<22&&!foundRed;y++)for(int x=10;x<=24&&!foundRed;x++)if(CloseTo(normal.GetPixel(x,y),red,18))foundRed=true;
                            Check(foundRed,"nothing menu renders vermilion checkmark accent (dark="+dark+")");
                        }
                    }
                    for(int i=0;i<keys.Length;i++)for(int j=i+1;j<keys.Length;j++){
                        Check(BitmapDiff(shots[keys[i]],shots[keys[j]])>120,"distinct rendered output between "+keys[i]+" and "+keys[j]+" (dark="+dark+")");
                    }
                }finally{
                    foreach(var kv in shots)if(kv.Value!=null)kv.Value.Dispose();
                }
            }
        }finally{
            VisualDesign.HighContrastOverride=prevHc;
            SupporterBadgeVerifier.PublicKeyOverride=prevPub;
            DeviceSettings.UseTransientConfiguration(prevPref);
        }

        // Static scan: verify all 10 ContextMenuStrip creations across the 5 Control Center files call ThemedContextMenu.Apply
        string repoRoot=Environment.CurrentDirectory;
        string[] relFiles={
            Path.Combine("scripts","src","ControlCenter","ControlCenterForm.Devices.cs"),
            Path.Combine("scripts","src","ControlCenter","ControlCenterForm.Plugins.cs"),
            Path.Combine("scripts","src","ControlCenter","ControlCenterForm.Reminders.cs"),
            Path.Combine("scripts","src","ControlCenter","ControlCenterForm.Settings.cs"),
            Path.Combine("scripts","src","ControlCenter","ShowcaseDialogs.cs")
        };
        if(!File.Exists(Path.Combine(repoRoot,relFiles[0])))throw new Exception("Cannot locate repository root from "+repoRoot);
        var rxCreate=new System.Text.RegularExpressions.Regex(@"\bvar\s+(\w+)\s*=\s*new\s+ContextMenuStrip\b");
        int totalMenus=0;
        foreach(string rel in relFiles){
            string[] lines=File.ReadAllLines(Path.Combine(repoRoot,rel));
            for(int i=0;i<lines.Length;i++){
                var m=rxCreate.Match(lines[i]);
                if(!m.Success)continue;
                totalMenus++;
                string varName=m.Groups[1].Value;
                bool applied=false;
                int limit=Math.Min(lines.Length,i+80);
                for(int j=i+1;j<limit;j++){
                    if(lines[j].Contains("ThemedContextMenu.Apply("+varName+")")){applied=true;break;}
                }
                Check(applied,rel+":"+(i+1)+" calls ThemedContextMenu.Apply("+varName+") before showing");
            }
        }
        Check(totalMenus==10,"static scan verified exact 10 ContextMenuStrip sites (actual "+totalMenus+")");
    }
}
