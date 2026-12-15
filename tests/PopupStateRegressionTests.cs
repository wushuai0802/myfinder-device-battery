using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Hidden, owned windows and fake readers/writers only. Configuration changes
// use the transient cache; this suite never saves the user's settings.
static class PopupStateRegressionTests {
    const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    static int checks;
    static object Field(object target,string name){return target.GetType().GetField(name,Private).GetValue(target);}
    static object Call(object target,string name,params object[] values){return target.GetType().GetMethod(name,Private).Invoke(target,values);}
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL: "+name);checks++;}
    static void Reject(Action action,string name){bool rejected=false;try{action();}catch(ArgumentException){rejected=true;}catch(InvalidDataException){rejected=true;}Check(rejected,name);}
    static void Pump(Func<bool> done) {
        var watch=Stopwatch.StartNew();
        while(!done()&&watch.ElapsedMilliseconds<3000){Application.DoEvents();Thread.Sleep(2);}
        Check(done(),"fake controller settles");
    }
    static AudioReading Audio(int volume=55) {
        return new AudioReading {OperationSucceeded=true,ConsoleOutputId="speaker",MultimediaOutputId="speaker",ActiveOutput="speaker",SpeakerId="speaker",HeadsetId="headset",MicrophoneId="mic",SpeakerAvailable=true,HeadsetAvailable=true,MicrophoneAvailable=true,MicrophoneMuted=false,OutputVolumePercent=volume,VolumeEndpointId="speaker",Devices=new AudioDeviceChoice[0]};
    }
    static DpiConfig Dpi() {
        var value=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("fixture-native"),ActiveStage=1,TimestampUtc=DateTime.UtcNow};
        foreach(int dpi in new[]{400,800,1200,1600})value.Stages.Add(new DpiStage {XDpi=dpi,YDpi=dpi});
        return value;
    }
    static WirelessDevice Device(string id,string name,int percent) {
        return new WirelessDevice {Id=id,Name=name,Kind="mouse",Percent=percent,Provider="fixture",Transport="2.4G",Online=true,Fresh=true,ConnectionState="connected",SourceQuality="verified",MeasurementState="measured",ConfirmedAtUtc=DateTime.UtcNow.ToString("o")};
    }
    sealed class Fixture:IDisposable {
        internal readonly TrayContext Owner;
        internal readonly Details Popup;
        internal readonly PopupNavigation Navigation;
        internal int VolumeWrites,LastVolume=-1;
        internal string LastEndpoint;
        internal Fixture() {
            DeviceSettings.UseTransientConfiguration(new AudioBindings {PanelLayout="bar",ReducedMotion=true,RememberReadings=false,Theme="light",VolumeCollapsed=false});
            Owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Battery=battery?new BatteryReading {Percent=85,TimestampUtc=DateTime.UtcNow}:null,Dpi=Dpi()};},
                delegate(int stage){throw new Exception("Unexpected DPI write");},delegate{return new HeadsetReading {ConnectionVerified=true,Connected=false};},delegate{return Audio();},false,
                delegate(string endpoint){throw new Exception("Unexpected output write");},delegate(bool muted){throw new Exception("Unexpected microphone write");},
                delegate(string endpoint,int volume){LastEndpoint=endpoint;LastVolume=volume;Interlocked.Increment(ref VolumeWrites);return Audio(volume);},delegate{return false;});
            Pump(delegate{return Owner.Current!=null&&Owner.Audio!=null&&!Owner.IsRefreshing&&!Owner.IsAudioBusy&&!Owner.IsHeadsetRefreshing;});
            Popup=new Details(Owner);typeof(TrayContext).GetField("details",Private).SetValue(Owner,Popup);
            Navigation=(PopupNavigation)Field(Popup,"navigation");
        }
        internal void Page(PopupPage page){Navigation.Page=page;Navigation.Offset=0;Call(Popup,"UpdateLayoutSize");}
        internal List<PopupControl> Controls(){return (List<PopupControl>)Call(Popup,"ControlsForPage");}
        internal PopupControl Control(int id) {
            var result=Controls().Find(delegate(PopupControl row){return row.Id==id;});
            if(result==null)throw new Exception("Missing fixture control "+id);return result;
        }
        internal MouseEventArgs At(PopupControl control,float fraction) {
            float scale=(float)Field(Popup,"dpiScale");
            return new MouseEventArgs(MouseButtons.Left,1,(int)((control.Rect.Left+control.Rect.Width*fraction)*scale),(int)((control.Rect.Top+control.Rect.Height/2)*scale),0);
        }
        internal void Mouse(string name,MouseEventArgs args){typeof(Control).GetMethod(name,Private).Invoke(Popup,new object[]{args});}
        internal void Click(int id){var point=At(Control(id),.5f);Mouse("OnMouseDown",point);Mouse("OnMouseUp",point);}
        internal void FindPageWith(int id){for(int i=0;i<20&&!Controls().Exists(delegate(PopupControl row){return row.Id==id;});i++){if(!Controls().Exists(delegate(PopupControl row){return row.Id==8;}))throw new Exception("Unreachable fixture control "+id);Click(8);}}
        internal void BeginVolume(){Page(PopupPage.Audio);Mouse("OnMouseDown",At(Control(240),.4f));Check((bool)Field(Popup,"draggingVolume")&&Popup.Capture,"volume drag acquires capture");}
        internal void CheckCancelled(string name) {
            Check(!(bool)Field(Popup,"draggingVolume")&&!Popup.Capture&&Navigation.VolumePreview==-1&&Field(Popup,"volumeEndpoint")==null&&Field(Popup,"pressedControl")==null&&(int)Field(Popup,"pressedAction")==-1,name);
        }
        public void Dispose(){Owner.ExitThread();if(!Popup.IsDisposed)Popup.Dispose();Owner.Dispose();}
    }
    static void InputModeAndTooltips() {
        using(var fixture=new Fixture()) {
            fixture.Page(PopupPage.Main);var moreBtn=fixture.Control(1);fixture.Mouse("OnMouseMove",fixture.At(moreBtn,.5f));
            fixture.Click(1);Check(fixture.Navigation.Page==PopupPage.More&&(string)Field(fixture.Popup,"lastHoverTip")==null,"pointer navigation dismisses the previous tooltip immediately");
            fixture.Click(6);var feedback=(PanelFeedback)Call(fixture.Popup,"Feedback");
            Check(fixture.Navigation.Page==PopupPage.Main&&feedback.KeyboardFocus==-1&&!(bool)Field(fixture.Popup,"keyboardFocusVisible"),"returning with the mouse does not leave a keyboard focus outline on the button or card");
            var message=Message.Create(IntPtr.Zero,0,IntPtr.Zero,IntPtr.Zero);
            Call(fixture.Popup,"FocusControl",fixture.Control(1));Call(fixture.Popup,"ProcessCmdKey",message,Keys.Enter);
            Check(fixture.Navigation.Page==PopupPage.More,"keyboard activation opens More page");
            Call(fixture.Popup,"ProcessCmdKey",message,Keys.Escape);feedback=(PanelFeedback)Call(fixture.Popup,"Feedback");
            Check(fixture.Navigation.Page==PopupPage.Main&&feedback.KeyboardFocus==1&&(bool)Field(fixture.Popup,"keyboardFocusVisible"),"keyboard return retains a visible focus on its originating control");
            fixture.Click(2);
            Check(fixture.Owner.ActiveControlCenter!=null&&fixture.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Devices&&fixture.Owner.ActiveControlCenter.SelectedDeviceKey=="native:mouse","clicking native mouse opens Control Center Devices with mouse selected");
            fixture.Owner.ActiveControlCenter.Close();
            fixture.Mouse("OnMouseMove",fixture.At(fixture.Control(2),.5f));
            var handle=fixture.Popup.Handle;
            var tree=(AccessibleObject)Call(fixture.Popup,"CreateAccessibilityInstance");var rows=fixture.Controls();int index=rows.FindIndex(delegate(PopupControl row){return row.Id==2;});
            tree.GetChild(index).Select(AccessibleSelection.TakeFocus);feedback=(PanelFeedback)Call(fixture.Popup,"Feedback");
            Check(feedback.KeyboardFocus==2&&(string)Field(fixture.Popup,"lastHoverTip")==null,"assistive focus restores the visible keyboard cue and hides obsolete pointer help");
            Check(fixture.VolumeWrites==0,"focus and tooltip navigation performs no audio write");
        }
        // Grid layout regression: clicking More and returning via mouse Back must not turn on the blue keyboard focus ring.
        var previousSettings=DeviceSettings.Current.Clone();
        try {
            using(var fixture=new Fixture()) {
                var pref=DeviceSettings.Current.Clone();pref.PanelLayout="grid";DeviceSettings.UseTransientConfiguration(pref);
                fixture.Page(PopupPage.Main);
                var tile=fixture.Controls().Find(delegate(PopupControl c){return c.DeviceKey=="native:mouse"&&(c.Id==2||c.Id>=1000&&c.Id<2000);});
                Check(tile!=null,"grid fixture exposes native mouse tile");
                fixture.Click(1);
                Check(fixture.Navigation.Page==PopupPage.More,"mouse click on More opens secondary page in grid layout");
                fixture.Click(6);
                fixture.Mouse("OnMouseMove",fixture.At(tile,.5f));
                var feedback=(PanelFeedback)Call(fixture.Popup,"Feedback");
                Check(fixture.Navigation.Page==PopupPage.Main&&feedback.KeyboardFocus==-1&&!(bool)Field(fixture.Popup,"keyboardFocusVisible")&&(int)Field(fixture.Popup,"keyboardFocus")==-1&&Field(fixture.Popup,"keyboardFocusKey")==null,
                    "returning with the mouse in grid layout leaves no keyboard focus ring on the device card");
                var message=Message.Create(IntPtr.Zero,0,IntPtr.Zero,IntPtr.Zero);
                Call(fixture.Popup,"FocusControl",fixture.Control(1));Call(fixture.Popup,"ProcessCmdKey",message,Keys.Enter);
                Check(fixture.Navigation.Page==PopupPage.More,"keyboard Enter on More opens secondary page");
                Call(fixture.Popup,"ProcessCmdKey",message,Keys.Escape);feedback=(PanelFeedback)Call(fixture.Popup,"Feedback");
                Check(fixture.Navigation.Page==PopupPage.Main&&(bool)Field(fixture.Popup,"keyboardFocusVisible")&&feedback.KeyboardFocus==1,
                    "keyboard Escape return in grid layout still restores visible keyboard focus on the originating control");
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(previousSettings);
        }
    }
    static void DeviceSettingsAndOrganization() {
        string directory=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"organization-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        string legacyPath=Path.Combine(directory,"legacy.json");File.WriteAllText(legacyPath,"{\"SchemaVersion\":1,\"TraySource\":\"lowest\",\"Theme\":\"light\"}");
        var old=DeviceSettings.LoadBindings(legacyPath);
        Check(old.HiddenDeviceIds.Count==0&&old.DeviceOrder.Count==0&&old.AudioDeviceBindings.Count==0&&!old.ExplicitAudioBindingsOnly,"old schema-1 settings default to unchanged visibility, order and automatic global audio");
        var settings=new AudioBindings {SpeakerEndpointId="global-speaker",HeadsetEndpointId="global-headset",MicrophoneEndpointId="global-mic"};
        settings.HiddenDeviceIds.Add("device-b");settings.DeviceOrder.AddRange(new[]{"device-c","device-a"});settings.AudioDeviceBindings["device-a"]=new AudioEndpointBindings {HeadsetEndpointId="a-output",MicrophoneEndpointId="a-mic"};
        var clone=settings.Clone();clone.HiddenDeviceIds.Clear();clone.DeviceOrder.Reverse();clone.AudioDeviceBindings["device-a"].MicrophoneEndpointId="changed";
        Check(settings.HiddenDeviceIds.Count==1&&settings.DeviceOrder[0]=="device-c"&&settings.AudioDeviceBindings["device-a"].MicrophoneEndpointId=="a-mic","cloning settings isolates presentation collections and each device audio mapping");
        string path=Path.Combine(directory,"settings.json");DeviceSettings.SaveBindings(path,settings);var loaded=DeviceSettings.LoadBindings(path);
        Check(loaded.HiddenDeviceIds[0]=="device-b"&&loaded.DeviceOrder[0]=="device-c"&&loaded.AudioDeviceBindings["device-a"].HeadsetEndpointId=="a-output","bounded visibility, order and device audio mappings round-trip in an isolated file");
        byte[] originalSettings=File.ReadAllBytes(path);var oversized=settings.Clone();
        for(int i=0;i<8;i++)oversized.AudioDeviceBindings["large-"+i]=new AudioEndpointBindings {SpeakerEndpointId=new string('a',4096),HeadsetEndpointId=new string('b',4096),MicrophoneEndpointId=new string('c',4096)};
        Reject(delegate{DeviceSettings.SaveBindings(path,oversized);},"individually valid audio mappings cannot serialize settings beyond the readable 64 KiB limit");
        byte[] unchanged=File.ReadAllBytes(path);bool identical=originalSettings.Length==unchanged.Length;for(int i=0;identical&&i<originalSettings.Length;i++)identical=originalSettings[i]==unchanged[i];
        Check(identical&&Directory.GetFiles(directory,".audio-*.tmp").Length==0,"oversized settings leave the original bytes intact and no staging file behind");
        DeviceSettings.UseTransientConfiguration(loaded);var scoped=DeviceSettings.ForAudioDevice("device-a");var unbound=DeviceSettings.ForAudioDevice("device-other");
        Check(scoped.ExplicitAudioBindingsOnly&&scoped.SpeakerEndpointId==null&&scoped.HeadsetEndpointId=="a-output"&&scoped.MicrophoneEndpointId=="a-mic","scoped audio uses only the selected device's explicit mapping");
        Check(unbound.ExplicitAudioBindingsOnly&&unbound.SpeakerEndpointId==null&&unbound.HeadsetEndpointId==null&&unbound.MicrophoneEndpointId==null&&DeviceSettings.ForAudioDevice(null).HeadsetEndpointId=="global-headset","unbound devices never inherit the global HyperX mapping and global settings stay intact");
        scoped.AudioDeviceBindings["device-a"].MicrophoneEndpointId="local-only";Check(DeviceSettings.Current.AudioDeviceBindings["device-a"].MicrophoneEndpointId=="a-mic","audio request snapshots cannot mutate cached device mappings");
        var invalid=settings.Clone();invalid.HiddenDeviceIds.Add("device-b");Reject(delegate{DeviceSettings.UseTransientConfiguration(invalid);},"duplicate hidden identifiers are rejected");
        invalid=settings.Clone();invalid.DeviceOrder.Add("bad\nidentifier");Reject(delegate{DeviceSettings.UseTransientConfiguration(invalid);},"control characters in ordered identifiers are rejected");
        invalid=settings.Clone();invalid.AudioDeviceBindings[" "]=new AudioEndpointBindings();Reject(delegate{DeviceSettings.UseTransientConfiguration(invalid);},"blank scoped audio identifiers are rejected");
        invalid=settings.Clone();invalid.AudioDeviceBindings["device-a"]=null;Reject(delegate{DeviceSettings.UseTransientConfiguration(invalid);},"null scoped audio bindings are rejected");
        invalid=settings.Clone();invalid.AudioDeviceBindings["device-a"].HeadsetEndpointId=new string('x',4097);Reject(delegate{DeviceSettings.UseTransientConfiguration(invalid);},"oversized scoped endpoint IDs are rejected");
        var bounded=new AudioBindings();for(int i=0;i<128;i++){bounded.HiddenDeviceIds.Add("hidden-"+i);bounded.DeviceOrder.Add("order-"+i);bounded.AudioDeviceBindings["audio-"+i]=new AudioEndpointBindings();}
        DeviceSettings.UseTransientConfiguration(bounded);Check(DeviceSettings.Current.HiddenDeviceIds.Count==128,"128 bounded presentation and mapping entries are accepted");
        bounded.HiddenDeviceIds.Add("overflow");Reject(delegate{DeviceSettings.UseTransientConfiguration(bounded);},"more than 128 hidden identifiers are rejected");bounded.HiddenDeviceIds.Remove("overflow");
        bounded.DeviceOrder.Add("overflow");Reject(delegate{DeviceSettings.UseTransientConfiguration(bounded);},"more than 128 ordered identifiers are rejected");bounded.DeviceOrder.Remove("overflow");
        bounded.AudioDeviceBindings["overflow"]=new AudioEndpointBindings();Reject(delegate{DeviceSettings.UseTransientConfiguration(bounded);},"more than 128 scoped audio mappings are rejected");

        using(var fixture=new Fixture()) {
            var owner=fixture.Owner;owner.NativeMousePresent=false;owner.GenericReady=true;
            var a=Device("device-a","A",70);var b=Device("device-b","B",60);var c=Device("device-c",new string('长',32),50);var original=new[]{a,b,c};owner.WirelessDevices=original;
            var pref=DeviceSettings.Current;pref.DeviceOrder.AddRange(new[]{c.Id,a.Id});pref.TrayDeviceId=c.Id;DeviceSettings.UseTransientConfiguration(pref);
            var layout=WirelessLayout.Build(owner,0,1000);Check(layout.All[0].Id==c.Id&&layout.All[1].Id==a.Id&&layout.All[2].Id==b.Id,"explicit stable order precedes otherwise unchanged discovery order");
            DeviceSettings.SetDeviceHidden(pref,c.Id,true);DeviceSettings.UseTransientConfiguration(pref);owner.ConfigurationChanged(false);layout=WirelessLayout.Build(owner,0,1000);
            var managed=WirelessLayout.Build(owner,0,1000,true);
            Check(layout.All.Count==2&&layout.All[0].Id==a.Id&&managed.All.Count==3&&managed.All[0].Hidden,"hidden devices leave the primary layout and stay restorable in management");
            Check(Present(owner,"auto").Battery.Name==c.Name,"a hidden device remains selected when explicitly pinned in the first group");
            Check(owner.WirelessDevices==original&&owner.WirelessDevices[2]==c&&c.Fresh&&c.Percent==50&&DeviceSettings.Current.TrayDeviceId==c.Id,"hiding a pinned device preserves discovery state, reading evidence and the pin");
            pref.TrayDeviceId=null;DeviceSettings.UseTransientConfiguration(pref);owner.ConfigurationChanged(false);
            Check(Present(owner,"lowest").Battery.Name==b.Name,"clearing the pin excludes the hidden lower-battery device from automatic selection");
            pref.TrayDeviceId=c.Id;DeviceSettings.UseTransientConfiguration(pref);owner.ConfigurationChanged(false);
            Check(Present(owner,"auto").Battery.Name==c.Name,"pinning the hidden device again restores it to first-group selection");
            DeviceSettings.MoveDevice(pref,a.Id,0,new[]{c.Id,a.Id,b.Id});DeviceSettings.UseTransientConfiguration(pref);
            Check(pref.DeviceOrder[0]==a.Id,"moving upward or to top preserves every device identity");
            DeviceSettings.MoveDevice(pref,a.Id,1,new[]{a.Id,c.Id,b.Id});Check(pref.DeviceOrder[1]==a.Id,"one-step downward ordering updates the intended stable device");
            DeviceSettings.MoveDevice(pref,a.Id,0,new[]{c.Id,a.Id,b.Id});Check(pref.DeviceOrder[0]==a.Id,"moving upward or to top again preserves every device identity");
            DeviceSettings.SetDeviceHidden(pref,c.Id,false);DeviceSettings.UseTransientConfiguration(pref);Check(WirelessLayout.Build(owner,0,1000).All.Exists(delegate(WirelessCard card){return card.Id==c.Id;}),"restoring visibility returns the original device to the primary layout");
            DeviceSettings.SetDeviceHidden(pref,"offline-hidden",true);DeviceSettings.UseTransientConfiguration(pref);managed=WirelessLayout.Build(owner,0,1000,true);
            Check(managed.All.Exists(delegate(WirelessCard card){return card.Id=="offline-hidden"&&card.Hidden;}),"a hidden device remains restorable while disconnected and absent from discovery");
        }
    }
    static void DeviceAudioNavigation() {
        using(var fixture=new Fixture()) {
            fixture.Owner.NativeMousePresent=false;fixture.Owner.GenericReady=true;var headset=Device("generic-headset","Generic headset",80);headset.Kind="headset";fixture.Owner.WirelessDevices=new[]{headset};
            // Verify Control Center Settings exposes per-headset audio binding scope (1:1 parity after PopupPage de-nesting)
            using(var cc=new ControlCenterForm(fixture.Owner,ControlCenterPage.Settings,null,null)){
                Check(cc.Controls.Find("AudioBindScopeRow",true).Length==1,"Control Center Settings exposes per-headset AudioBindScopeRow when wireless headset is present");
            }
            // Clicking "更换按钮绑定" on PopupPage.Audio opens Control Center Settings
            fixture.Page(PopupPage.Audio);
            fixture.Click(203);
            Check(fixture.Owner.ActiveControlCenter!=null&&fixture.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Settings,"PopupPage.Audio binding button routes to Control Center Settings");
            fixture.Owner.ActiveControlCenter.Close();
            Check(fixture.VolumeWrites==0,"audio navigation performs no physical audio write or settings save");
        }
        // #1141: Global Audio page allows hiding/restoring the 3.5mm wired headset (native:audio) card directly (transient settings only)
        var wiredAudio=Audio();
        wiredAudio.HeadsetName="3.5mm 有线耳机";
        wiredAudio.Devices=new[]{new AudioDeviceChoice {Id="headset",Name="3.5mm 有线耳机",Flow=0,FormFactor=3}};
        DeviceSettings.UseTransientConfiguration(new AudioBindings {PanelLayout="bar",ReducedMotion=true,RememberReadings=false,Theme="light",VolumeCollapsed=false});
        using(var owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Battery=battery?new BatteryReading {Percent=85,TimestampUtc=DateTime.UtcNow}:null,Dpi=Dpi()};},
            delegate(int stage){throw new Exception("Unexpected DPI write");},delegate{return new HeadsetReading {ConnectionVerified=true,Connected=false};},delegate{return wiredAudio;},false,
            null,null,null,delegate{return false;},null,null,null,null,
            delegate(AudioBindings pref){DeviceSettings.UseTransientConfiguration(pref);})){
            Pump(delegate{return owner.Current!=null&&owner.Audio!=null&&!owner.IsRefreshing&&!owner.IsAudioBusy&&!owner.IsHeadsetRefreshing;});
            owner.GenericReady=true;owner.WirelessDevices=new WirelessDevice[0];owner.Headset=null;
            using(var popup=new Details(owner)){
                typeof(TrayContext).GetField("details",Private).SetValue(owner,popup);
                var nav=(PopupNavigation)Field(popup,"navigation");
                nav.Page=PopupPage.Audio;nav.AudioDeviceKey=null;nav.AudioDeviceName=null;nav.Offset=0;
                Call(popup,"UpdateLayoutSize");
                var rows=(List<PopupControl>)Call(popup,"ControlsForPage");
                var hideAudio=rows.Find(delegate(PopupControl r){return r.Id==252;});
                Check(hideAudio!=null&&hideAudio.DeviceKey=="native:audio"&&hideAudio.Checked,"global Audio page exposes native:audio visibility toggle checked by default");
                Call(popup,"PerformAction",hideAudio);
                Check(DeviceSettings.Current.HiddenDeviceIds.Contains("native:audio"),"toggling native:audio off persists in HiddenDeviceIds");
                Check(!WirelessLayout.Build(owner,0,1000,false).All.Exists(delegate(WirelessCard card){return card.Id=="native:audio";}),"hidden native:audio is omitted from main panel");
                rows=(List<PopupControl>)Call(popup,"ControlsForPage");
                hideAudio=rows.Find(delegate(PopupControl r){return r.Id==252;});
                Check(hideAudio!=null&&!hideAudio.Checked,"global Audio page keeps unchecked toggle so user can restore native:audio");
                Call(popup,"PerformAction",hideAudio);
                Check(!DeviceSettings.Current.HiddenDeviceIds.Contains("native:audio"),"toggling native:audio back on restores it cleanly");
            }
            owner.ExitThread();
        }
    }
    static void MainSystemVolume() {
        using(var fixture=new Fixture()) {
            fixture.Page(PopupPage.Main);var slider=fixture.Control(240);var originalName=fixture.Control(2);string originalIdentity=originalName.StableKey;
            Check(fixture.Controls().FindAll(delegate(PopupControl row){return row.Id==240&&row.Slider;}).Count==1&&slider.Enabled&&slider.Value=="55%","main popup exposes one directly usable global system volume slider");
            var headerPoint=fixture.At(slider,.25f);fixture.Mouse("OnMouseDown",headerPoint);int preview=fixture.Navigation.VolumePreview;
            Check(fixture.VolumeWrites==0&&fixture.Control(240).Value==preview+"%"&&((PanelFeedback)Call(fixture.Popup,"Feedback")).VolumePreview==preview,"drag preview updates main presentation immediately without an audio write");
            fixture.Mouse("OnMouseUp",headerPoint);Pump(delegate{return !fixture.Owner.IsAudioBusy;});
            Check(fixture.VolumeWrites==1&&fixture.LastEndpoint=="speaker"&&fixture.LastVolume==preview,"main slider release commits its original global output endpoint exactly once");
            Call(fixture.Popup,"FocusControl",fixture.Control(240));var message=Message.Create(IntPtr.Zero,0,IntPtr.Zero,IntPtr.Zero);Call(fixture.Popup,"ProcessCmdKey",message,Keys.Right);
            Pump(delegate{return !fixture.Owner.IsAudioBusy;});Check(fixture.VolumeWrites==2&&fixture.LastVolume==Math.Min(100,preview+2),"main volume accepts keyboard two-percent adjustment through the existing confirmed queue");
            var tree=(AccessibleObject)Call(fixture.Popup,"CreateAccessibilityInstance");var rows=fixture.Controls();var child=tree.GetChild(rows.FindIndex(delegate(PopupControl row){return row.Id==240;}));
            child.Value="67%";Pump(delegate{return !fixture.Owner.IsAudioBusy;});Check(fixture.VolumeWrites==3&&fixture.LastVolume==67&&child.Role==AccessibleRole.Slider,"main volume exposes bounded percentage adjustment to assistive clients");
            fixture.Mouse("OnMouseDown",fixture.At(fixture.Control(240),.8f));fixture.Popup.Capture=false;fixture.CheckCancelled("main slider capture loss clears the same pointer transaction");fixture.Click(1);
            Check(fixture.Navigation.Page==PopupPage.More&&fixture.VolumeWrites==3,"a cancelled main volume drag cannot swallow the next more-options click");fixture.Click(6);
            Check(fixture.Control(2).StableKey==originalIdentity,"adding volume does not change the device header's hit or action identity");
            var external=Audio(24);external.ConsoleOutputId="other-output";external.VolumeEndpointId="other-output";external.Devices=new[]{new AudioDeviceChoice {Id="other-output",Name="外部切换后的系统输出",Flow=0}};fixture.Owner.Audio=external;fixture.Popup.SyncDevices();
            Check(fixture.Control(240).Value=="24%"&&fixture.Control(240).Detail=="外部切换后的系统输出","external output and volume changes refresh the main slider's current name and percentage");
            fixture.Mouse("OnMouseDown",fixture.At(fixture.Control(240),.7f));fixture.Owner.Audio=Audio(32);fixture.Popup.SyncDevices();fixture.CheckCancelled("main volume cancels when its actual output identity changes");
            fixture.Mouse("OnMouseUp",fixture.At(fixture.Control(240),.7f));Check(fixture.VolumeWrites==3,"main drag never sends a stale request to the newly selected output");
            var noOutput=new AudioReading {OperationSucceeded=true,Devices=new AudioDeviceChoice[0]};fixture.Owner.Audio=noOutput;fixture.Popup.SyncDevices();slider=fixture.Control(240);
            Check(!slider.Enabled&&slider.Value=="不可用"&&PopupPages.Hit(fixture.Controls(),new PointF(slider.Rect.Left+20,slider.Rect.Top+20))==null,"no default output disables the main volume pointer target explicitly");
            rows=fixture.Controls();child=tree.GetChild(rows.FindIndex(delegate(PopupControl row){return row.Id==240;}));child.Value="90%";Check(fixture.VolumeWrites==3&&(child.State&AccessibleStates.Unavailable)!=0,"missing output rejects accessible writes too");
            fixture.Owner.Audio=Audio(55);fixture.Popup.SyncDevices();var blocked=typeof(TrayContext).GetField("audioNeedsReconcile",Private);blocked.SetValue(fixture.Owner,true);
            Check(!fixture.Control(240).Enabled,"unknown audio state disables main volume until a complete read is confirmed");blocked.SetValue(fixture.Owner,false);

            fixture.Owner.NativeMousePresent=false;fixture.Owner.GenericReady=true;fixture.Owner.WirelessDevices=new[]{Device("one","鼠标",80),Device("two","键盘",60),Device("three","耳机",40)};
            var layout=WirelessLayout.Build(fixture.Owner,0,260);var controls=PopupPages.Build(fixture.Owner,new PopupNavigation(),false,layout);int count=controls.FindAll(delegate(PopupControl row){return row.Id==240;}).Count;
            Check(count==1&&layout.Paged&&layout.Size.Height<=260&&layout.VolumeRect.Bottom<=layout.Footer,"small-screen wireless pagination reserves space for a single shared volume row and footer");
            bool disjoint=true;for(int a=0;a<controls.Count;a++)for(int b=a+1;b<controls.Count;b++)disjoint&=!controls[a].Rect.IntersectsWith(controls[b].Rect);
            Check(disjoint&&layout.Cards.TrueForAll(delegate(WirelessCard card){return card.Height==66;}),"shared volume keeps compact card heights, transparent gaps and disjoint hit regions");
            string output=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"main-volume-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(output);
            foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f})foreach(bool dark in new[]{false,true})foreach(bool highContrast in new[]{false,true}) {
                VisualDesign.HighContrastOverride=highContrast;var size=UiState.ScaleSize(layout.Size,scale);
                using(var image=new Bitmap(size.Width,size.Height))using(var graphics=Graphics.FromImage(image)) {
                    graphics.Clear(Color.Transparent);graphics.ScaleTransform(scale,scale);CompactRenderer.PaintWireless(graphics,fixture.Owner,layout,dark,new PanelFeedback {KeyboardFocus=240});
                    Check(image.GetPixel((int)(130*scale),(int)((layout.VolumeTop-4)*scale)).A==0,"volume surface preserves its transparent card gap at scale "+scale);
                    image.Save(Path.Combine(output,"main-"+scale.ToString(System.Globalization.CultureInfo.InvariantCulture)+(dark?"-dark":"-light")+(highContrast?"-contrast":"")+".png"));
                }
            }
            VisualDesign.HighContrastOverride=null;Console.WriteLine("Main volume previews: "+output);
        }
    }
    static void CaptureCancellation() {
        using(var fixture=new Fixture()) {
            fixture.BeginVolume();fixture.Popup.Capture=false;
            fixture.CheckCancelled("capture loss atomically clears drag, preview, endpoint and pressed target");
            fixture.Click(203);
            Check(fixture.Owner.ActiveControlCenter!=null&&fixture.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Settings&&fixture.VolumeWrites==0,"next button click after capture loss reaches Control Center Settings without a volume write");
            fixture.Owner.ActiveControlCenter.Close();

            fixture.BeginVolume();var slider=fixture.Control(240);var release=fixture.At(slider,.8f);
            fixture.Mouse("OnMouseMove",release);int expected=fixture.Navigation.VolumePreview;
            fixture.Mouse("OnMouseUp",release);
            Pump(delegate{return !fixture.Owner.IsAudioBusy;});
            Check(fixture.VolumeWrites==1&&fixture.LastEndpoint=="speaker"&&fixture.LastVolume==expected&&expected>=0,"normal release commits the captured endpoint and value exactly once");
            fixture.CheckCancelled("normal release also clears all pointer state");

            fixture.BeginVolume();var cancel=Message.Create(fixture.Popup.Handle,0x001F,IntPtr.Zero,IntPtr.Zero);
            Call(fixture.Popup,"WndProc",cancel);
            fixture.CheckCancelled("WM_CANCELMODE abandons the drag without waiting for mouse-up");
            fixture.Mouse("OnMouseUp",fixture.At(fixture.Control(240),.5f));
            Check(fixture.VolumeWrites==1,"mouse-up after cancelled input cannot submit a stale preview");

            fixture.BeginVolume();var changed=Audio();changed.VolumeEndpointId="external-output";changed.ConsoleOutputId="external-output";fixture.Owner.Audio=changed;fixture.Popup.SyncDevices();
            fixture.CheckCancelled("a confirmed external output switch cancels a drag bound to the previous endpoint");
            fixture.Mouse("OnMouseUp",fixture.At(fixture.Control(240),.5f));
            Check(fixture.VolumeWrites==1,"releasing after an output switch never submits to the former endpoint");fixture.Owner.Audio=Audio();fixture.Popup.SyncDevices();

            fixture.BeginVolume();changed=Audio();changed.VolumeEndpointId="external-output";changed.ConsoleOutputId="external-output";fixture.Owner.Audio=changed;
            fixture.Mouse("OnMouseUp",fixture.At(fixture.Control(240),.5f));
            Check(fixture.VolumeWrites==1,"mouse-up rechecks the current endpoint even before a device repaint");fixture.Owner.Audio=Audio();fixture.Popup.SyncDevices();

            fixture.BeginVolume();fixture.Popup.CloseAnimated();
            fixture.CheckCancelled("closing the popup cancels the drag before disposal");
            Check(fixture.VolumeWrites==1,"closing does not commit an abandoned volume preview");
        }
    }
    static void PinRendering() {
        using(var fixture=new Fixture()) {
            fixture.Page(PopupPage.Audio);var rows=fixture.Controls();var mic=fixture.Control(102);
            var handle=fixture.Popup.Handle;
            var tree=(AccessibleObject)Call(fixture.Popup,"CreateAccessibilityInstance");
            var child=tree.GetChild(rows.FindIndex(delegate(PopupControl row){return row.StableKey==mic.StableKey;}));
            child.Select(AccessibleSelection.TakeFocus);
            Check((child.State&AccessibleStates.Checked)==0,"accessible mic toggle begins unchecked");
            Check((bool)Call(fixture.Popup,"RenderLayeredFrame"),"hidden owned popup publishes its initial frame");
            string before=(string)Field(fixture.Popup,"lastPresentedKey");
            var mutedAudio=Audio();mutedAudio.MicrophoneMuted=true;fixture.Owner.Audio=mutedAudio;
            fixture.Owner.ConfigurationChanged(false);
            Check(fixture.Control(102).Checked&&(child.State&AccessibleStates.Checked)!=0,"toggle state updates while accessible focus stays on the same action");
            Check((bool)Call(fixture.Popup,"RenderLayeredFrame")&&(string)Field(fixture.Popup,"lastPresentedKey")!=before,"changing only the toggle state invalidates the layered frame cache");
            Check((int)Field(fixture.Popup,"keyboardFocus")==102&&(int)Field(fixture.Popup,"pressedAction")==-1,"toggle refresh does not rely on pointer feedback or a focus change");
            string mutedKey=(string)Field(fixture.Popup,"lastPresentedKey");fixture.Owner.Audio=Audio();
            fixture.Owner.ConfigurationChanged(false);Call(fixture.Popup,"RenderLayeredFrame");
            Check(!fixture.Control(102).Checked&&(child.State&AccessibleStates.Checked)==0&&(string)Field(fixture.Popup,"lastPresentedKey")!=mutedKey,"unmuting refreshes the same focused control immediately");
        }
    }
    static TrayView Present(TrayContext owner,string source){return (TrayView)Call(owner,"WirelessTray",source);}
    static void TraySelectionAndTooltips() {
        using(var fixture=new Fixture()) {
            var owner=fixture.Owner;owner.NativeMousePresent=false;owner.GenericReady=true;
            var a=Device("device-a","Fixture A",50);var b=Device("device-b","Fixture B",50);owner.WirelessDevices=new[]{b,a};
            var pref=DeviceSettings.Current;pref.TraySource="lowest";DeviceSettings.UseTransientConfiguration(pref);
            Check(Present(owner,"lowest").Battery.Name==b.Name,"lowest initially selects the first equal reading");
            owner.WirelessDevices=new[]{a,b};Check(Present(owner,"lowest").Battery.Name==b.Name,"lowest keeps an equal previous choice stable after reorder");
            pref.TrayDeviceId=a.Id;DeviceSettings.UseTransientConfiguration(pref);
            Check(Present(owner,"lowest").Battery.Name==a.Name,"an available explicit pin wins over the previous equal lowest choice");
            a.Percent=75;Check(Present(owner,"lowest").Battery.Name==a.Name,"an available pin also wins over a lower unpinned reading");
            a.Fresh=false;Check(Present(owner,"lowest").Battery.Name==b.Name,"an unavailable pin yields to a confirmed current reading");
            a.Fresh=true;Check(Present(owner,"lowest").Battery.Name==a.Name,"a recovered explicit pin wins again");
            pref.TrayDeviceId=null;DeviceSettings.UseTransientConfiguration(pref);
            Check(Present(owner,"lowest").Battery.Name==b.Name,"unpinning restores ordinary lowest selection");

            var bluetooth=Device("bt-fixture","Bluetooth",55);bluetooth.Kind="keyboard";bluetooth.Provider="bluetooth";bluetooth.Transport="Bluetooth";
            bluetooth.Fresh=false;bluetooth.SourceQuality="system_property";bluetooth.MeasurementState="system_property";bluetooth.ConfirmedAtUtc=null;bluetooth.QueriedAtUtc=DateTime.UtcNow.ToString("o");
            owner.WirelessDevices=new[]{bluetooth};pref.TraySource="auto";pref.DeviceAliases[bluetooth.Id]="桌面键盘";DeviceSettings.UseTransientConfiguration(pref);
            var system=Present(owner,"auto");var view=WirelessLayout.View(bluetooth);
            Check(system.Tooltip==view.TooltipFor("桌面键盘")&&system.Tooltip.Contains("系统提供")&&system.Tooltip.Contains("最近查询 "+view.QueryText)&&!system.Tooltip.Contains("上次"),"Bluetooth tray preserves alias, system source and actual query time through the shared formatter");
            bluetooth.QueriedAtUtc=null;system=Present(owner,"auto");
            Check(system.Tooltip.Contains("系统提供")&&!system.Tooltip.Contains("最近查询")&&!system.Tooltip.Contains("上次 ）"),"missing Bluetooth query time does not invent an empty historical timestamp");

            var history=Device("history","历史鼠标",33);history.Fresh=false;history.ConfirmedAtUtc=DateTime.UtcNow.AddHours(-2).ToString("o");owner.WirelessDevices=new[]{history};
            var historical=Present(owner,"auto");Check(historical.Tooltip==WirelessLayout.View(history).Tooltip&&historical.Tooltip.Contains("上次"),"historical tray values preserve the original confirmation time");
            history.ConfirmedAtUtc=null;Check(Present(owner,"auto").Tooltip.Contains("历史读数，时间未知"),"history without a timestamp stays explicitly unknown in the tray");
            var current=Device("current","当前鼠标",80);current.Charging=true;current.ChargingCheckedAtUtc=DateTime.UtcNow.ToString("o");owner.WirelessDevices=new[]{current};
            var live=Present(owner,"auto");Check(live.Tooltip==WirelessLayout.View(current).Tooltip&&live.Tooltip.Contains("充电中")&&!live.Tooltip.Contains("上次"),"a current tray measurement keeps its current charging qualifier");
            var extras=new List<WirelessDevice>{bluetooth};for(int i=0;i<8;i++)extras.Add(Device("extra-"+i,"Extra "+i,90));owner.WirelessDevices=extras.ToArray();
            Check(Present(owner,"keyboard").Tooltip.StartsWith("桌面键盘 55%（系统提供）")&&Present(owner,"keyboard").Tooltip.Length<=63,"selected-device qualifier is retained before the bounded secondary device summary");
            Check(!fixture.Popup.Visible&&!owner.DiagnosticsEnabled&&fixture.VolumeWrites==0,"tray checks use no visible UI, persistence or physical writes");
        }
    }
    static Bitmap VolumeSurface(AudioReading audio,PanelFeedback feedback,bool dark,float scale) {
        var size=UiState.ScaleSize(new Size(268,VisualDesign.SystemVolumeHeight+8),scale);var image=new Bitmap(size.Width,size.Height,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using(var drawing=Graphics.FromImage(image)) {
            drawing.Clear(Color.Transparent);drawing.ScaleTransform(scale,scale);
            drawing.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;drawing.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;drawing.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            CompactRenderer.SystemVolume(drawing,new RectangleF(4,4,260,VisualDesign.SystemVolumeHeight),audio,dark,feedback);
        }
        return image;
    }
    static bool PixelsChanged(Bitmap before,Bitmap after,RectangleF logical,float scale) {
        int left=Math.Max(0,(int)Math.Floor(logical.Left*scale)),top=Math.Max(0,(int)Math.Floor(logical.Top*scale));
        int right=Math.Min(before.Width,(int)Math.Ceiling(logical.Right*scale)),bottom=Math.Min(before.Height,(int)Math.Ceiling(logical.Bottom*scale));
        for(int y=top;y<bottom;y++)for(int x=left;x<right;x++)if(before.GetPixel(x,y)!=after.GetPixel(x,y))return true;return false;
    }
    static void VolumeSurfaceFeedback() {
        string output=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"volume-surface-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(output);
        var audio=Audio(13);audio.Devices=new[]{new AudioDeviceChoice {Id="speaker",Name="扬声器 (Realtek(R) Audio)",Flow=0}};
        var full=new RectangleF(0,0,268,VisualDesign.SystemVolumeHeight+8);var leftEdge=new RectangleF(4,19,3,6);var topEdge=new RectangleF(104,4,50,2);
        foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f})foreach(bool dark in new[]{false,true})foreach(bool highContrast in new[]{false,true}) {
            VisualDesign.HighContrastOverride=highContrast;
            using(var normal=VolumeSurface(audio,new PanelFeedback(),dark,scale))
            using(var hover=VolumeSurface(audio,new PanelFeedback {HoverAction=240},dark,scale))
            using(var pressed=VolumeSurface(audio,new PanelFeedback {PressedAction=240},dark,scale))
            using(var focused=VolumeSurface(audio,new PanelFeedback {HoverAction=240,KeyboardFocus=240},dark,scale))
            using(var disabled=VolumeSurface(null,new PanelFeedback(),dark,scale))
            using(var disabledHover=VolumeSurface(null,new PanelFeedback {HoverAction=240,PressedAction=240},dark,scale)) {
                Check(!PixelsChanged(normal,hover,leftEdge,scale)&&!PixelsChanged(normal,hover,topEdge,scale),"volume hover preserves the required card clearance at "+scale+" dark="+dark+" contrast="+highContrast);
                Check(!PixelsChanged(normal,pressed,leftEdge,scale)&&!PixelsChanged(normal,pressed,topEdge,scale),"volume press preserves the same card clearance at "+scale);
                Check(PixelsChanged(normal,hover,new RectangleF(14,14,204,26),scale)&&PixelsChanged(normal,pressed,new RectangleF(14,14,204,26),scale),"enabled volume still provides visible inset hover and press feedback at "+scale);
                Check(PixelsChanged(hover,focused,full,scale),"keyboard focus remains visually distinct from card hover at "+scale);
                Check(!PixelsChanged(disabled,disabledHover,full,scale),"disabled volume does not gain interactive background feedback at "+scale);
                bool clear=true;foreach(var image in new[]{normal,hover,pressed,focused})clear&=image.GetPixel((int)(4*scale),(int)(4*scale)).A==0&&image.GetPixel((int)(2*scale),(int)(28*scale)).A==0&&image.GetPixel((int)(134*scale),(int)(2*scale)).A==0;
                Check(clear,"volume feedback preserves transparent rounded corners and the external gap at "+scale);
                if(scale==1f||scale==1.25f||scale==1.75f) {
                    string suffix=scale.ToString(System.Globalization.CultureInfo.InvariantCulture)+(dark?"-dark":"-light")+(highContrast?"-contrast":"");
                    normal.Save(Path.Combine(output,"normal-"+suffix+".png"));hover.Save(Path.Combine(output,"hover-"+suffix+".png"));pressed.Save(Path.Combine(output,"pressed-"+suffix+".png"));focused.Save(Path.Combine(output,"focus-"+suffix+".png"));
                }
            }
        }
        VisualDesign.HighContrastOverride=null;Console.WriteLine("Volume surface previews: "+output);
    }
    static void UiStateHardeningGuards() {
        var audioWithNull=new AudioReading {Devices=new[]{null,new AudioDeviceChoice {Id=null,Name="Broken"},new AudioDeviceChoice {Id="ep-1",Name="Speaker"}}};
        Check(UiState.AudioCard(audioWithNull,null)==null,"AudioCard tolerates null preferences");
        Check(UiState.EndpointName(audioWithNull,null)=="未检测到"&&UiState.EndpointName(audioWithNull,"ep-1")=="Speaker","EndpointName guards null id/device and never matches null device.Id");

        // Surrogate-safe 63-char Tray tooltip truncation and null BatteryView guards
        string emojiName=new string('A',56)+"\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00";
        var tray=UiState.Tray("mouse",new BatteryView {Name=emojiName,Percent=88,Fresh=true},null);
        Check(tray.Tooltip.Length<=63&&!Char.IsHighSurrogate(tray.Tooltip[tray.Tooltip.Length-2]),"Tray truncates tooltip cleanly without splitting UTF-16 surrogate pairs and tolerates null headset");
        Check(UiState.Tray("lowest",null,new BatteryView {Name="耳机",Percent=70,Fresh=true}).DeviceKind=="headset","Tray(lowest) tolerates null mouse view");

        // SyncText empty timestamp, ScaleSize & LogicalPoint non-finite / zero-scale guards
        Check(UiState.SyncText(new BatteryView {Percent=50,Fresh=false,ConfirmedAt=DateTime.MinValue},DateTime.UtcNow)=="历史读数 · 时间未知","SyncText avoids dangling '上次确认 ' when ConfirmedAt is MinValue");
        Check(UiState.ScaleSize(new Size(100,50),float.NaN)==new Size(100,50)&&UiState.ScaleSize(new Size(100,50),0f)==new Size(100,50),"ScaleSize falls back safely on NaN or zero scale");
        Check(UiState.ScaleSize(new Size(int.MaxValue,int.MaxValue),2f)==new Size(16384,16384),"ScaleSize clamps huge sizes without int overflow");
        var lp=UiState.LogicalPoint(new Point(40,20),0f);
        Check(!Single.IsNaN(lp.X)&&!Single.IsInfinity(lp.X)&&lp.X==40f,"LogicalPoint guards zero scale against divide-by-zero");

        // LowBatteryPolicy null guards
        var low=new LowBatteryPolicy();
        Check(!low.IsLatched(null)&&!low.Observe(null,new BatteryView {Percent=5,Fresh=true},true)&&!low.Observe("dev-a",null,true),"LowBatteryPolicy guards null device and null battery");

        // FullChargePolicy clock rollback recovery
        var full=new FullChargePolicy();
        var t0=new DateTime(2026,12,10,12,0,0,DateTimeKind.Utc);
        Check(!full.Observe("m1",new BatteryView {Percent=80,Fresh=true,Charging=true},true,t0),"FullChargePolicy initializes below full");
        Check(full.Observe("m1",new BatteryView {Percent=100,Fresh=true,Charging=true},true,t0.AddMinutes(10)),"FullChargePolicy triggers first full charge alert");
        Check(!full.Observe("m1",new BatteryView {Percent=90,Fresh=true,Charging=false},true,t0.AddMinutes(11)),"FullChargePolicy resets below ResetPercent");
        Check(full.Observe("m1",new BatteryView {Percent=100,Fresh=true,Charging=true},true,t0.AddMinutes(-30)),"FullChargePolicy recovers instead of staying permanently muted after backward clock jump");

        // ExternalChargeSpikeGuard clock rollback recovery
        var guard=new ExternalChargeSpikeGuard();
        bool spiked;
        guard.Observe(60,false,t0,out spiked);
        guard.Observe(100,false,t0.AddSeconds(30),out spiked);
        Check(spiked&&guard.IsSpikeActive,"ExternalChargeSpikeGuard activates on rapid jump");
        // Clock rolls back 1 hour: re-anchors spikeStartedUtc so subsequent soak still completes cleanly
        guard.Observe(100,false,t0.AddHours(-1),out spiked);
        Check(spiked&&guard.IsSpikeActive,"ExternalChargeSpikeGuard re-anchors on clock rollback while staying active");
        int afterSoak=guard.Observe(100,false,t0.AddHours(-1).AddSeconds(2000),out spiked);
        Check(!spiked&&!guard.IsSpikeActive&&afterSoak==100,"ExternalChargeSpikeGuard exits soak normally after clock rollback instead of staying wedged");
        // Clock rolls back while rising from 50% -> 100%: must not treat elapsed=0 as an impossible instant jump
        var rollbackGuard=new ExternalChargeSpikeGuard();
        rollbackGuard.Observe(50,false,t0,out spiked);
        int afterRollbackJump=rollbackGuard.Observe(100,false,t0.AddHours(-1),out spiked);
        Check(!spiked&&!rollbackGuard.IsSpikeActive&&afterRollbackJump==100,"ExternalChargeSpikeGuard does not falsely trigger spike across backward clock jump");
        rollbackGuard.Observe(40,false,t0.AddSeconds(10),out spiked);
        int fwdJump=rollbackGuard.Observe(100,false,t0.AddSeconds(20),out spiked);
        Check(spiked&&rollbackGuard.IsSpikeActive&&fwdJump==40,"ExternalChargeSpikeGuard still catches rapid forward jump after clock rollback");
    }
    static void PopupPagesGridHitInlineMuteAndNullGuards() {
        var prev=DeviceSettings.Current.Clone();
        try {
            // 1. Grid layout wireless DPI chips must use GridLayout.Segment hit rects, not card-layout WirelessLayout.DpiRect
            using(var fixture=new Fixture()) {
                var gridPref=DeviceSettings.Current.Clone();
                gridPref.PanelLayout="grid";
                gridPref.DpiControlEnabled=true;
                DeviceSettings.UseTransientConfiguration(gridPref);
                fixture.Owner.NativeMousePresent=false;
                fixture.Owner.GenericReady=true;
                var mouse=Device("grid-gpw","Grid GPW",82);
                mouse.Provider="logitech";
                mouse.Dpi=new WirelessDpi {
                    Supported=true,CanSet=true,Current=800,Stages=new[]{400,800,1600,3200},
                    StageSource="onboard",CheckedAtUtc=DateTime.UtcNow.ToString("o"),TargetToken=new string('a',64)
                };
                fixture.Owner.WirelessDevices=new[]{mouse};
                var layout=WirelessLayout.Build(fixture.Owner,0,520,false,0,true);
                Check(layout.Grid!=null&&layout.Grid.Groups.Count>0,"grid layout builds DPI control group for wireless mouse");
                var dpiGroup=layout.Grid.Groups.Find(delegate(GridControlGroup grp){return grp!=null&&!grp.Audio&&grp.Card!=null&&grp.Card.Id==mouse.Id;});
                Check(dpiGroup!=null&&dpiGroup.Count==4,"grid DPI group exposes all 4 wireless stages");
                var controls=PopupPages.Build(fixture.Owner,new PopupNavigation(),false,layout);
                for(int i=0;i<4;i++) {
                    int dpiVal=mouse.Dpi.Stages[i];
                    var ctrl=controls.Find(delegate(PopupControl c){return c.DeviceKey==mouse.Id&&c.DpiValue==dpiVal;});
                    var expected=GridLayout.Segment(dpiGroup,i);
                    Check(ctrl!=null&&ctrl.Rect==expected&&ctrl.VisibleRect.Width>0&&ctrl.VisibleRect.Height>0,"grid wireless DPI chip "+dpiVal+" uses GridLayout.Segment coordinates inside viewport");
                    var hit=PopupPages.Hit(controls,new PointF(expected.X+expected.Width/2f,expected.Y+expected.Height/2f));
                    Check(hit==ctrl,"PopupPages.Hit resolves grid wireless DPI chip "+dpiVal+" at its grid segment center");
                }
                // Even if global PanelLayout flips away from grid after layout snapshot is built, BuildGrid stays faithful to layout.Grid segments
                var barSnapshotPref=DeviceSettings.Current.Clone();
                barSnapshotPref.PanelLayout="bar";
                DeviceSettings.UseTransientConfiguration(barSnapshotPref);
                var snapshotControls=PopupPages.Build(fixture.Owner,new PopupNavigation(),false,layout);
                var firstChip=snapshotControls.Find(delegate(PopupControl c){return c.DeviceKey==mouse.Id&&c.DpiValue==400;});
                Check(firstChip!=null&&firstChip.Rect==GridLayout.Segment(dpiGroup,0),"BuildGrid keeps GridLayout.Segment coordinates even when global PanelLayout flips after layout snapshot");
            }

            // 2. Inline app mute buttons use session-keyed ActionKey so focus follows the session across reorders/closures
            using(var fixture=new Fixture()) {
                var ringPref=DeviceSettings.Current.Clone();
                ringPref.PanelLayout="ring";
                ringPref.InlineAppVolume=true;
                ringPref.VolumeCollapsed=false;
                ringPref.HideMainPanelVolume=false;
                DeviceSettings.UseTransientConfiguration(ringPref);
                var sA=new AudioAppSession {Key="app:alpha",DisplayName="Alpha Player",EndpointId="speaker",VolumePercent=70,Muted=false,SessionCount=1};
                var sB=new AudioAppSession {Key="app:beta",DisplayName="Beta Voice",EndpointId="speaker",VolumePercent=50,Muted=true,SessionCount=1};
                var audio=Audio(60);
                audio.AppSessionsLoaded=true;
                audio.AppSessions=new[]{sA,sB};
                fixture.Owner.Audio=audio;
                fixture.Owner.NativeMousePresent=false;
                fixture.Owner.GenericReady=true;
                fixture.Owner.WirelessDevices=new[]{Device("inline-m","Mouse",75)};
                var layout1=WirelessLayout.Build(fixture.Owner,0,600,false,0,true);
                Check(layout1.InlineApps&&layout1.InlineRows.Count==2,"inline app rows built for two sessions");
                var rows1=PopupPages.Build(fixture.Owner,new PopupNavigation(),false,layout1);
                var muteB1=rows1.Find(delegate(PopupControl c){return c.Id>=PopupPages.SessionMuteIdBase&&c.Id<PopupPages.SessionRouteIdBase&&c.SessionKey=="app:beta";});
                Check(muteB1!=null&&muteB1.ActionKey=="session:mute:app:beta","inline app mute button carries stable session:mute ActionKey");
                string stableKey=muteB1.StableKey;

                audio.AppSessions=new[]{sB};
                var layout2=WirelessLayout.Build(fixture.Owner,0,600,false,0,true);
                var rows2=PopupPages.Build(fixture.Owner,new PopupNavigation(),false,layout2);
                var muteB2=rows2.Find(delegate(PopupControl c){return c.Id>=PopupPages.SessionMuteIdBase&&c.Id<PopupPages.SessionRouteIdBase&&c.SessionKey=="app:beta";});
                Check(muteB2!=null&&muteB2.Id!=muteB1.Id&&muteB2.StableKey==stableKey,"inline app mute StableKey survives index shift when earlier session closes");
                Check(PopupPages.ReconcileFocus(rows2,stableKey,0)==muteB2,"ReconcileFocus keeps keyboard focus on Beta Voice mute button after Alpha closes");
            }

            // 3. Null guards: Title(null), null HiddenDeviceIds on Audio page, Paint null/out-of-range master volume
            Check(!String.IsNullOrEmpty(PopupPages.Title(null)),"PopupPages.Title(null) returns safe default title");
            using(var fixture=new Fixture()) {
                var nullHid=DeviceSettings.Current.Clone();
                nullHid.HiddenDeviceIds=null;
                DeviceSettings.UseTransientConfiguration(nullHid);
                var audioRows=PopupPages.Build(fixture.Owner,new PopupNavigation {Page=PopupPage.Audio},false);
                Check(audioRows.Count>0,"PopupPages.Build(Audio) tolerates null HiddenDeviceIds");
                PopupPages.Paint(null,fixture.Owner,new PopupNavigation(),audioRows,false,-1,-1,-1);
                using(var bmp=new Bitmap(260,320))using(var g=Graphics.FromImage(bmp)) {
                    PopupPages.Paint(g,fixture.Owner,new PopupNavigation {Page=PopupPage.Audio,VolumePreview=180},audioRows,false,-1,-1,-1);
                    PopupPages.Paint(g,fixture.Owner,new PopupNavigation(),null,false,-1,-1,-1);
                }
                Check(true,"PopupPages.Paint tolerates null inputs and clamps out-of-range master volume");
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }
    static void WirelessLayoutHiddenMergeAliasAndClockGuards() {
        var prev=DeviceSettings.Current.Clone();
        try {
            using(var fixture=new Fixture()) {
                var owner=fixture.Owner;
                owner.NativeMousePresent=false;
                owner.GenericReady=true;

                // 1. Blank/whitespace aliases must fall back to device/default names rather than emitting blank card titles
                var pref=DeviceSettings.Current.Clone();
                pref.HiddenDeviceIds=new List<string>{"native:mouse","native:headset","dev-hidden-blank"};
                DeviceSettings.UseTransientConfiguration(pref);
                var livePref=DeviceSettings.Current;
                livePref.MouseAlias="   ";
                livePref.HeadsetAlias="";
                livePref.DeviceAliases["dev-blank"]="  \t ";
                livePref.DeviceAliases["dev-hidden-blank"]="   ";
                var blankDev=Device("dev-blank","Real Mouse",80);
                owner.WirelessDevices=new[]{blankDev};
                var layoutBlank=WirelessLayout.Build(owner,0,600,true);
                var cBlank=layoutBlank.All.Find(delegate(WirelessCard c){return c.Id=="dev-blank";});
                var cHidMouse=layoutBlank.All.Find(delegate(WirelessCard c){return c.Id=="native:mouse";});
                var cHidHeadset=layoutBlank.All.Find(delegate(WirelessCard c){return c.Id=="native:headset";});
                var cHidDev=layoutBlank.All.Find(delegate(WirelessCard c){return c.Id=="dev-hidden-blank";});
                Check(cBlank!=null&&cBlank.Name=="Real Mouse","whitespace device alias falls back to device name");
                Check(cHidMouse!=null&&cHidMouse.Name=="ATK A9 Air+","whitespace MouseAlias falls back to default mouse name");
                Check(cHidHeadset!=null&&cHidHeadset.Name=="HyperX Cloud Alpha","empty HeadsetAlias falls back to default headset name");
                Check(cHidDev!=null&&cHidDev.Name=="已隐藏设备","whitespace hidden device alias falls back to hidden label");

                // 2. Manual merge + includeHidden must NOT emit duplicate offline card for merged SecondaryId
                var prefMerge=DeviceSettings.Current.Clone();
                prefMerge.ManualMergedPairs=new List<DeviceMergePair>{
                    new DeviceMergePair {PrimaryId="pair-24g",PrimaryName="Mouse 2.4G",SecondaryId="pair-bt",SecondaryName="Mouse BT"}
                };
                prefMerge.HiddenDeviceIds=new List<string>{"pair-bt"};
                DeviceSettings.UseTransientConfiguration(prefMerge);
                owner.WirelessDevices=new[]{Device("pair-24g","Mouse 2.4G",70),Device("pair-bt","Mouse BT",68)};
                var layoutMergedActive=WirelessLayout.Build(owner,0,600,true);
                Check(layoutMergedActive.All.FindAll(delegate(WirelessCard c){return c.Id=="pair-24g"||c.Id=="pair-bt";}).Count==1,"includeHidden does not duplicate merged SecondaryId when both connections are present");

                // Secondary online only (projected under PrimaryId) + SecondaryId in HiddenDeviceIds
                owner.WirelessDevices=new[]{Device("pair-bt","Mouse BT",68)};
                var layoutMergedProjected=WirelessLayout.Build(owner,0,600,true);
                Check(layoutMergedProjected.All.FindAll(delegate(WirelessCard c){return c.Id=="pair-24g"||c.Id=="pair-bt";}).Count==1,"includeHidden does not duplicate merged SecondaryId when projected onto PrimaryId");

                // Both offline and both hidden -> emit only PrimaryId with MergedPartnerId populated
                prefMerge.HiddenDeviceIds=new List<string>{"pair-24g","pair-bt"};
                DeviceSettings.UseTransientConfiguration(prefMerge);
                owner.WirelessDevices=new WirelessDevice[0];
                var layoutBothHidden=WirelessLayout.Build(owner,0,600,true);
                var offlinePri=layoutBothHidden.All.Find(delegate(WirelessCard c){return c.Id=="pair-24g";});
                var offlineSec=layoutBothHidden.All.Find(delegate(WirelessCard c){return c.Id=="pair-bt";});
                Check(offlinePri!=null&&offlineSec==null&&offlinePri.MergedPartnerId=="pair-bt","when both merged endpoints are offline and hidden, only PrimaryId is synthesized");

                // 3. Explicit clock DpiFreshAt / DpiSubtitleAt work deterministically without wall-clock drift and preserve single-overload GetMethod reflection for DpiFresh/DpiSubtitle
                var baseTime=new DateTime(2026,12,14,6,0,0,DateTimeKind.Utc);
                var dpiDev=Device("dpi-clk","DPI Mouse",90);
                dpiDev.Online=true;dpiDev.ConnectionState="connected";
                dpiDev.Dpi=new WirelessDpi {Supported=true,Current=1600,CanSet=false,Stages=new[]{800,1600},CheckedAtUtc=baseTime.ToString("o")};
                Check(WirelessLayout.DpiFreshAt(dpiDev,baseTime.AddSeconds(30)),"DpiFreshAt returns true within 90s of explicit clock");
                Check(!WirelessLayout.DpiFreshAt(dpiDev,baseTime.AddSeconds(95)),"DpiFreshAt returns false after 90s on explicit clock");
                Check(WirelessLayout.DpiSubtitleAt(dpiDev,null,null,baseTime.AddSeconds(30))=="DPI · 1600","DpiSubtitleAt omits stale prefix when fresh");
                Check(WirelessLayout.DpiSubtitleAt(dpiDev,null,null,baseTime.AddSeconds(95))=="DPI · 上次 1600","DpiSubtitleAt includes stale prefix when expired");
                var singleFresh=typeof(WirelessLayout).GetMethod("DpiFresh",BindingFlags.Static|BindingFlags.NonPublic);
                var singleSub=typeof(WirelessLayout).GetMethod("DpiSubtitle",BindingFlags.Static|BindingFlags.NonPublic);
                Check(singleFresh!=null&&singleSub!=null,"DpiFresh and DpiSubtitle remain unambiguous for GetMethod reflection");

                // 4. DeviceMergeHelper SelectBestView Percent/QueriedAt priority & persistence alignment with DeviceSettings
                var tBase=new DateTime(2026,12,15,10,0,0,DateTimeKind.Utc);
                var freshNoPct=new BatteryView {Fresh=true,Percent=null,SystemProvided=false,ConfirmedAt=tBase};
                var freshWithPct=new BatteryView {Fresh=true,Percent=62,SystemProvided=true,ConfirmedAt=tBase};
                var pickedPct=DeviceMergeHelper.SelectBestView(freshNoPct,freshWithPct,"Merged");
                Check(pickedPct.Percent==62,"SelectBestView prefers fresh view with Percent over fresh view missing Percent");

                var sysOld=new BatteryView {Fresh=true,Percent=40,SystemProvided=true,ConfirmedAt=DateTime.MinValue,QueriedAt=tBase};
                var sysNew=new BatteryView {Fresh=true,Percent=45,SystemProvided=true,ConfirmedAt=DateTime.MinValue,QueriedAt=tBase.AddSeconds(20)};
                var pickedSys=DeviceMergeHelper.SelectBestView(sysOld,sysNew,"MergedSys");
                Check(pickedSys.Percent==45,"SelectBestView breaks equal ConfirmedAt ties on SystemProvided views using QueriedAt");

                var alignPref=new AudioBindings();
                Check(!DeviceMergeHelper.MergeDevices(alignPref,new string('a',65),"dev-ok","A","B"),"MergeDevices rejects endpoint keys exceeding DeviceSettings 64-char limit");
                Check(!DeviceMergeHelper.MergeDevices(alignPref,"dev\nbad","dev-ok","A","B"),"MergeDevices rejects endpoint keys with control characters");
                Check(!DeviceMergeHelper.MergeDevices(alignPref,"dev\u202Ebad","dev-ok","A","B"),"MergeDevices rejects endpoint keys with Bidi characters");

                string longModel=new string('x',120);
                var dupCards=new[]{
                    new WirelessCard {Id="dev-long-1",Name=longModel+" 2.4G",Kind="mouse",Battery=new BatteryView {Fresh=true,Percent=80,SystemProvided=false}},
                    new WirelessCard {Id="dev-long-2",Name=longModel+" Bluetooth",Kind="mouse",Battery=new BatteryView {Fresh=true,Percent=78,SystemProvided=true}}
                };
                var longSug=DeviceMergeHelper.FindDuplicateOnlinePair(dupCards,alignPref);
                Check(longSug!=null&&longSug.PromptKey.Length<=DeviceMergeHelper.MaxDismissedPromptKeyLength,"FindDuplicateOnlinePair bounds promptKey to DeviceSettings 96-char cap");
                DeviceMergeHelper.DismissPrompt(alignPref,longSug.PromptKey);
                Check(DeviceMergeHelper.FindDuplicateOnlinePair(dupCards,alignPref)==null,"dismissed long promptKey stays suppressed across 96-char normalization");
                Check(DeviceMergeHelper.MaxDismissedPrompts==64,"MaxDismissedPrompts aligns with DeviceSettings 64-entry persistence cap");
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(prev);
        }
    }
    [STAThread] static int Main() {
        var cached=typeof(DeviceSettings).GetField("current",BindingFlags.Static|BindingFlags.NonPublic);object previous=cached.GetValue(null);
        try {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            NativeDisplay.EnableDpiAwareness();Application.EnableVisualStyles();
            CaptureCancellation();PinRendering();TraySelectionAndTooltips();InputModeAndTooltips();DeviceSettingsAndOrganization();DeviceAudioNavigation();MainSystemVolume();VolumeSurfaceFeedback();UiStateHardeningGuards();PopupPagesGridHitInlineMuteAndNullGuards();WirelessLayoutHiddenMergeAliasAndClockGuards();
            Console.WriteLine("PASS "+checks+" popup/tray state regression checks; hidden owned windows, transient settings and fake hardware only");
            return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally{VisualDesign.HighContrastOverride=null;cached.SetValue(null,previous);}
    }
}
