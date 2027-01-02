using System;
using System.Collections.Generic;
using System.IO;
using AtkBattery;
using AtkBatteryTray;

static class AudioSettingsTests {
    static int passed;
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);passed++;}
    static void Reject(Action operation,string name){bool rejected=false;try{operation();}catch{rejected=true;}Check(rejected,name);}
    static AudioEndpointInfo Output(string id,int? form,int flow=0){return new AudioEndpointInfo {Id=id,Flow=flow,FormFactor=form,Name="Unrelated name",InterfaceName="Other vendor"};}
    static void SpeakerFallbacks(){
        bool ambiguous;var automatic=new AudioBindings();
        var speaker=Output("usb",1);var headphones=Output("headphones",3);var hdmi=Output("hdmi",9);var spdif=Output("spdif",8);
        var endpoints=new List<AudioEndpointInfo> {speaker,headphones};
        Check(AudioControl.FindEndpoint(endpoints,"speaker",out ambiguous)==speaker&&!ambiguous,"a unique non-Realtek speaker resolves without a binding");
        endpoints.Add(hdmi);endpoints.Add(spdif);endpoints.Add(Output("second-speaker",1));
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"HDMI","usb",out ambiguous)==hdmi&&!ambiguous,"current known non-headphone default wins over memory and multiple speakers");
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"headphones","hdmi",out ambiguous)==hdmi&&!ambiguous,"headphone default returns to the remembered HDMI output");
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"headphones",null,out ambiguous)==null&&ambiguous,"multiple speakers without a usable default or memory are ambiguous");
        endpoints.RemoveAt(4);
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"headphones","unplugged",out ambiguous)==speaker&&!ambiguous,"unplugged memory falls back to the unique speaker before other output types");
        endpoints.Remove(speaker);endpoints.Remove(spdif);
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"headphones","unplugged",out ambiguous)==hdmi&&!ambiguous,"unplugged memory falls back to the unique known other output");
        endpoints.Add(spdif);
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"headphones",null,out ambiguous)==null&&ambiguous,"multiple other outputs without a speaker are ambiguous");
        foreach(int form in new[]{0,2,4,6,7,8,9}){
            var known=Output("known",form);endpoints=new List<AudioEndpointInfo> {headphones,known,Output("capture",1,1)};
            Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"headphones",null,out ambiguous)==known&&!ambiguous,"known render form factor "+form+" is eligible without name guessing");
        }
        foreach(int? form in new int?[]{null,-1,10,11,99}){
            var unknown=Output("unknown",form);unknown.Name="Speakers";
            endpoints=new List<AudioEndpointInfo> {headphones,Output("headset",5),unknown,Output("capture",1,1)};
            Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"unknown","unknown",out ambiguous)==null&&!ambiguous,"unknown form factor "+form+", headphones and capture endpoints never qualify");
            endpoints.Add(speaker);
            Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"unknown","unknown",out ambiguous)==speaker&&!ambiguous,"unknown endpoints do not make a unique speaker ambiguous");
        }
        var realtek=Output("realtek",1);realtek.InterfaceName="Realtek(R) Audio";
        endpoints=new List<AudioEndpointInfo> {speaker,headphones,hdmi,spdif,realtek};
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"hdmi","spdif",out ambiguous)==hdmi&&!ambiguous,"active non-headphone output wins over idle onboard Realtek");
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"headphones","spdif",out ambiguous)==spdif&&!ambiguous,"remembered non-headphone output wins over idle onboard Realtek");
        Check(AudioControl.FindEndpoint(endpoints,"speaker",automatic,"headphones",null,out ambiguous)==realtek&&!ambiguous,"legacy Realtek rule remains tie-breaker when no active or remembered external output exists");
        var explicitBinding=new AudioBindings {SpeakerEndpointId="headphones"};
        Check(AudioControl.FindEndpoint(endpoints,"speaker",explicitBinding,"hdmi","usb",out ambiguous)==headphones&&!ambiguous,"explicit bindings retain the user-selected output regardless of endpoint type");
        explicitBinding.SpeakerEndpointId="unplugged";
        Check(AudioControl.FindEndpoint(endpoints,"speaker",explicitBinding,"hdmi","usb",out ambiguous)==null&&!ambiguous,"an absent explicit speaker binding cannot fall through to automatic selection");
        endpoints.Remove(realtek);
        var memory=new SpeakerEndpointMemory();
        Check(memory.FindSpeaker(endpoints,automatic,"hdmi",out ambiguous)==hdmi,"a global known default seeds session memory");
        var scoped=new AudioBindings {ExplicitAudioBindingsOnly=true};
        Check(memory.FindSpeaker(endpoints,scoped,"spdif",out ambiguous)==null&&!ambiguous,"device-only scopes do not select an automatic speaker");
        scoped.SpeakerEndpointId="spdif";
        Check(memory.FindSpeaker(endpoints,scoped,"spdif",out ambiguous)==spdif,"device-only scopes keep explicit bindings");
        Check(memory.FindSpeaker(endpoints,automatic,"headphones",out ambiguous)==hdmi,"device-only reads and explicit device bindings do not overwrite global session memory");
        Check(new SpeakerEndpointMemory().FindSpeaker(endpoints,automatic,"headphones",out ambiguous)==speaker,"session memory is isolated from a fresh resolver");
        Check(memory.FindSpeaker(endpoints,automatic,"spdif",out ambiguous)==spdif&&memory.FindSpeaker(endpoints,automatic,"headphones",out ambiguous)==spdif,"the most recently observed eligible default replaces older memory");
        endpoints.Remove(spdif);
        Check(memory.FindSpeaker(endpoints,automatic,"headphones",out ambiguous)==speaker,"removed remembered outputs are revalidated against the current inventory");
        Check(automatic.SpeakerEndpointId==null&&automatic.HeadsetEndpointId==null,"automatic selection leaves configuration bindings untouched");
        int errors=0;var threads=new System.Threading.Thread[6];
        memory.FindSpeaker(endpoints,automatic,"hdmi",out ambiguous);
        for(int i=0;i<threads.Length;i++){
            threads[i]=new System.Threading.Thread(delegate(){
                for(int j=0;j<100;j++){
                    bool multiple;
                    if(memory.FindSpeaker(endpoints,scoped,"usb",out multiple)!=null||multiple||memory.FindSpeaker(endpoints,automatic,"headphones",out multiple)!=hdmi||multiple)System.Threading.Interlocked.Increment(ref errors);
                }
            });threads[i].Start();
        }
        foreach(var thread in threads)Check(thread.Join(5000),"concurrent fake endpoint resolver completes");
        Check(errors==0,"concurrent scoped reads cannot overwrite remembered global output");
    }
    static AudioBindings HeadsetBindings(AudioEndpointInfo receiver,bool hyperx){
        if(hyperx){receiver.InterfaceName="HyperX Cloud Alpha Wireless";return new AudioBindings();}
        return new AudioBindings {HeadsetEndpointId=receiver.Id.ToUpperInvariant()};
    }
    static void SpeakerExcludesHeadset(){
        foreach(bool hyperx in new[]{false,true}){
            bool ambiguous;var receiver=Output("receiver",1);var realSpeaker=Output("speaker",1);
            var bindings=HeadsetBindings(receiver,hyperx);var endpoints=new List<AudioEndpointInfo> {receiver,realSpeaker};
            var headset=AudioControl.FindEndpoint(endpoints,"headset",bindings,out ambiguous);
            Check(headset==receiver&&!ambiguous,"speaker-form-factor receiver resolves as the bound or HyperX headset");
            var speaker=new SpeakerEndpointMemory().FindSpeaker(endpoints,bindings,"RECEIVER",out ambiguous);
            Check(speaker==realSpeaker&&!ambiguous&&speaker.Id!=headset.Id,"default speaker-form-factor headset cannot also become the automatic speaker");
        }
    }
    static void HeadsetPreservesSpeakerMemory(){
        foreach(bool hyperx in new[]{false,true}){
            bool ambiguous;var receiver=Output("receiver",1);var hdmi=Output("hdmi",9);
            var bindings=HeadsetBindings(receiver,hyperx);var endpoints=new List<AudioEndpointInfo> {receiver,Output("speaker",1),hdmi,Output("spdif",8)};
            var memory=new SpeakerEndpointMemory();
            Check(memory.FindSpeaker(endpoints,bindings,"HDMI",out ambiguous)==hdmi&&!ambiguous,"a real HDMI default seeds memory before switching to the headset");
            Check(memory.FindSpeaker(endpoints,bindings,"RECEIVER",out ambiguous)==hdmi&&!ambiguous,"switching to the speaker-form-factor headset retains the remembered HDMI target");
            Check(memory.FindSpeaker(endpoints,bindings,null,out ambiguous)==hdmi&&!ambiguous,"the headset default does not overwrite HDMI memory");
        }
    }
    static void HeadsetOnlyHasNoSpeaker(){
        foreach(bool hyperx in new[]{false,true}){
            bool ambiguous;var receiver=Output("receiver",1);var bindings=HeadsetBindings(receiver,hyperx);
            var endpoints=new List<AudioEndpointInfo> {receiver};
            var headset=AudioControl.FindEndpoint(endpoints,"headset",bindings,out ambiguous);
            Check(headset==receiver&&!ambiguous,"the only output remains available as the headset");
            Check(new SpeakerEndpointMemory().FindSpeaker(endpoints,bindings,"RECEIVER",out ambiguous)==null&&!ambiguous,"a lone speaker-form-factor headset leaves the speaker unavailable");
        }
    }
    static void HeadsetSpeakerFallbackRules(){
        bool ambiguous;var receiver=Output("receiver",1);var realSpeaker=Output("speaker",1);var hdmi=Output("hdmi",9);
        var endpoints=new List<AudioEndpointInfo> {receiver,realSpeaker,hdmi};var bindings=HeadsetBindings(receiver,false);
        Check(AudioControl.FindEndpoint(endpoints,"speaker",bindings,null,"RECEIVER",out ambiguous)==realSpeaker&&!ambiguous,"headset memory is skipped and the headset is excluded from unique-speaker counting");
        var memory=new SpeakerEndpointMemory();
        Check(memory.FindSpeaker(endpoints,new AudioBindings(),"receiver",out ambiguous)==receiver,"an output can be remembered before it is assigned to the headset button");
        Check(memory.FindSpeaker(endpoints,bindings,null,out ambiguous)==realSpeaker&&!ambiguous,"new headset bindings invalidate a previously remembered speaker target");
        endpoints.Remove(realSpeaker);receiver.FormFactor=9;
        Check(AudioControl.FindEndpoint(endpoints,"speaker",bindings,null,"RECEIVER",out ambiguous)==hdmi&&!ambiguous,"the bound headset is excluded from unique-other-output counting");
        endpoints.Add(Output("spdif",8));
        Check(AudioControl.FindEndpoint(endpoints,"speaker",bindings,null,"RECEIVER",out ambiguous)==null&&ambiguous,"multiple remaining other outputs stay ambiguous");
        endpoints.Add(realSpeaker);endpoints.Add(Output("second-speaker",1));receiver.FormFactor=1;
        Check(AudioControl.FindEndpoint(endpoints,"speaker",bindings,null,"RECEIVER",out ambiguous)==null&&ambiguous,"multiple remaining speakers stay ambiguous");
        bindings.SpeakerEndpointId="receiver";
        Check(memory.FindSpeaker(endpoints,bindings,"receiver",out ambiguous)==receiver&&!ambiguous,"explicit speaker bindings retain priority even when shared with the headset");
        bindings.SpeakerEndpointId=null;receiver.InterfaceName="Realtek(R) Audio";
        Check(memory.FindSpeaker(endpoints,bindings,"receiver",out ambiguous)==null&&ambiguous,"legacy Realtek bound as headset is excluded from automatic speaker selection");
        endpoints.RemoveAt(endpoints.Count-1);
        Check(memory.FindSpeaker(endpoints,bindings,"receiver",out ambiguous)==realSpeaker&&!ambiguous,"with Realtek bound as headset, the remaining unique speaker resolves cleanly");
        bindings.ExplicitAudioBindingsOnly=true;
        Check(memory.FindSpeaker(endpoints,bindings,"receiver",out ambiguous)==null&&!ambiguous,"device-only scopes still require an explicit speaker binding");
        bindings.SpeakerEndpointId="receiver";
        Check(memory.FindSpeaker(endpoints,bindings,"receiver",out ambiguous)==receiver&&!ambiguous,"device-only scopes preserve explicit shared endpoint bindings");
    }
    static void HotkeyUnavailableDiagnostics() {
        var previous=DeviceSettings.Current;
        DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,ReducedMotion=true});
        try {
            using(var owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Battery=new BatteryReading {Percent=60,TimestampUtc=DateTime.UtcNow}};},delegate(int stage){return new DpiConfig();},null,
                delegate{return new AudioReading {OperationSucceeded=true,TimestampUtc=DateTime.UtcNow};},false)) {
                var until=DateTime.UtcNow.AddSeconds(5);
                while(owner.IsAudioBusy&&DateTime.UtcNow<until){System.Windows.Forms.Application.DoEvents();System.Threading.Thread.Sleep(2);}
                var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                owner.Audio=null;
                Check(owner.AudioHotkeyReadinessWarning("toggle").Contains("无可用输出设备"),"missing audio snapshot has actionable unavailable reason");
                owner.Audio=new AudioReading {OperationSucceeded=true};
                typeof(TrayContext).GetField("audioCheckedUtc",flags).SetValue(owner,DateTime.UtcNow);
                typeof(TrayContext).GetField("audioNeedsReconcile",flags).SetValue(owner,false);
                owner.HandleAudioHotkey(GlobalHotkeyManager.IdSwitchSpeaker);
                Check(!String.IsNullOrEmpty(owner.GetFeedback().AudioFailure),"hotkey dispatch without an output surfaces failure");
                owner.Audio=new AudioReading {OperationSucceeded=true,MicrophoneAvailable=false};
                Check(!String.IsNullOrEmpty(owner.AudioHotkeyReadinessWarning("mic_mute")),"mic mute hotkey warns when no microphone is available");
                int muteCalls=0;bool? lastMuteArg=null;
                typeof(TrayContext).GetField("writeMute",flags).SetValue(owner,(Func<bool,AudioReading>)delegate(bool mute){muteCalls++;lastMuteArg=mute;return new AudioReading {OperationSucceeded=true,MicrophoneAvailable=true,MicrophoneId="mic-1",MicrophoneMuted=mute,TimestampUtc=DateTime.UtcNow};});
                owner.Audio=new AudioReading {OperationSucceeded=true,MicrophoneAvailable=true,MicrophoneId="mic-1",MicrophoneMuted=false,TimestampUtc=DateTime.UtcNow};
                typeof(TrayContext).GetField("audioCheckedUtc",flags).SetValue(owner,DateTime.UtcNow);
                typeof(TrayContext).GetField("audioNeedsReconcile",flags).SetValue(owner,false);
                Check(String.IsNullOrEmpty(owner.AudioHotkeyReadinessWarning("mic_mute")),"mic mute hotkey ready when default mic is present");
                owner.HandleAudioHotkey(GlobalHotkeyManager.IdToggleMicMute);
                var waitMute=DateTime.UtcNow.AddSeconds(3);
                while(muteCalls==0&&DateTime.UtcNow<waitMute){System.Windows.Forms.Application.DoEvents();System.Threading.Thread.Sleep(5);}
                Check(muteCalls==1&&lastMuteArg==true,"#3780 mic mute hotkey dispatches ToggleMicrophoneMute (calls="+muteCalls+", mute="+lastMuteArg+")");
                var hkDup=new AudioHotkeySettings {ToggleOutput="Ctrl+Alt+M",SwitchSpeaker="Ctrl+Alt+S",SwitchHeadset="Ctrl+Alt+H",ToggleMicMute="ctrl+alt+m"};
                hkDup.Normalize();
                Check(hkDup.ToggleMicMute==null,"#3780 ToggleMicMute deduplicates against ToggleOutput");
                hkDup.ToggleMicMute="Ctrl+Alt+K";
                string rtPath=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"mf-mic-hk-rt-"+Guid.NewGuid().ToString("N")+".json");
                try {
                    var prefRt=new AudioBindings {AudioHotkeys=hkDup};
                    DeviceSettings.SaveBindings(rtPath,prefRt);
                    var loadedRt=DeviceSettings.LoadBindings(rtPath);
                    Check(loadedRt.AudioHotkeys!=null&&loadedRt.AudioHotkeys.ToggleMicMute=="Ctrl+Alt+K","#3780 ToggleMicMute persists round-trip");
                } finally { if(System.IO.File.Exists(rtPath))System.IO.File.Delete(rtPath); }
                var prevRegMic=GlobalHotkeyManager.RegisterOverride;var prevUnregMic=GlobalHotkeyManager.UnregisterOverride;
                try {
                    int regMic=0,unregMic=0;
                    GlobalHotkeyManager.RegisterOverride=delegate(IntPtr h,int id,uint m,uint v){if(id==GlobalHotkeyManager.IdToggleMicMute)regMic++;return true;};
                    GlobalHotkeyManager.UnregisterOverride=delegate(IntPtr h,int id){if(id==GlobalHotkeyManager.IdToggleMicMute)unregMic++;return true;};
                    using(var mgr=new GlobalHotkeyManager()) {
                        mgr.Apply(new IntPtr(321),new AudioHotkeySettings {ToggleMicMute="Ctrl+Alt+K"});
                        Check(regMic==1&&mgr.IsRegistered(GlobalHotkeyManager.IdToggleMicMute),"#3780 GlobalHotkeyManager registers IdToggleMicMute");
                    }
                    Check(unregMic==1,"#3780 GlobalHotkeyManager unregisters IdToggleMicMute on dispose");
                } finally { GlobalHotkeyManager.RegisterOverride=prevRegMic;GlobalHotkeyManager.UnregisterOverride=prevUnregMic; }
                owner.Audio=new AudioReading {OperationSucceeded=true};
                typeof(TrayContext).GetField("audioActionFailure",flags).SetValue(owner,"权限不足（Win32 5）");
                typeof(TrayContext).GetField("audioFailureAt",flags).SetValue(owner,DateTime.UtcNow);
                typeof(TrayContext).GetField("audioNeedsReconcile",flags).SetValue(owner,true);
                Check(owner.AudioHotkeyReadinessWarning("speaker").Contains("权限不足"),"audio setting retains the concrete runtime failure during reconcile");
                owner.ExitThread();
            }
        } finally {DeviceSettings.UseTransientConfiguration(previous);}
    }
    static void HotkeyWin32Diagnostics() {
        Check(GlobalHotkeyManager.RegistrationFailure(1409)=="热键已被其他程序占用（Win32 1409），请更换快捷键","Win32 1409 has exact occupied guidance");
        Check(GlobalHotkeyManager.RegistrationFailure(5).Contains("Win32 5")&&!GlobalHotkeyManager.RegistrationFailure(5).Contains("占用"),"access denied is not mislabeled as occupied");
        var register=GlobalHotkeyManager.RegisterOverride;var unregister=GlobalHotkeyManager.UnregisterOverride;var last=GlobalHotkeyManager.LastErrorOverride;
        try {
            GlobalHotkeyManager.RegisterOverride=delegate{return false;};GlobalHotkeyManager.UnregisterOverride=delegate{return true;};
            foreach(int code in new[]{1409,5,87,0}) {
                int error=code;GlobalHotkeyManager.LastErrorOverride=delegate{return error;};
                using(var manager=new GlobalHotkeyManager()) {
                    manager.Apply(new IntPtr(123),new AudioHotkeySettings {ToggleOutput="Ctrl+Alt+J"});
                    Check(manager.ErrorFor("toggle")==GlobalHotkeyManager.RegistrationFailure(code),"registration retains immediate Win32 code "+code);
                }
            }
        } finally {GlobalHotkeyManager.RegisterOverride=register;GlobalHotkeyManager.UnregisterOverride=unregister;GlobalHotkeyManager.LastErrorOverride=last;}
    }

    static int Main(string[] args) {
        try {
            HotkeyWin32Diagnostics();
            HotkeyUnavailableDiagnostics();
            SpeakerFallbacks();
            SpeakerExcludesHeadset();
            HeadsetPreservesSpeakerMemory();
            HeadsetOnlyHasNoSpeaker();
            HeadsetSpeakerFallbackRules();
            string root=Path.Combine(Path.GetFullPath(args[0]),"audio-settings-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string path=Path.Combine(root,"audio-settings.json");
            var defaults=DeviceSettings.LoadBindings(path);
            Check(defaults.EndpointFor("speaker")==null&&defaults.EndpointFor("headset")==null&&defaults.EndpointFor("microphone")==null,"missing file uses automatic bindings");
            Check(defaults.TraySource=="active"&&defaults.LowBatteryNotifications&&defaults.IncludeBetaUpdates,"new installations follow active USB mice, enable low-battery notifications, and include beta updates by default");
            Check(defaults.Theme=="auto"&&defaults.RememberReadings&&defaults.WarningThreshold==20&&defaults.BackgroundSeconds==60,"display preferences have conservative defaults");
            var settings=new AudioBindings();
            settings.SetEndpoint("speaker","{render}.USB-\u626c\u58f0\u5668");
            settings.SetEndpoint("headset","{render}.HDMI");
            settings.SetEndpoint("microphone","{capture}.USB");
            settings.TraySource="lowest";settings.LowBatteryNotifications=true;
            DeviceSettings.SaveBindings(path,settings);
            var loaded=DeviceSettings.LoadBindings(path);
            Check(loaded.TraySource=="lowest"&&loaded.LowBatteryNotifications,"tray and notification preferences roundtrip with audio bindings");
            loaded.LowBatteryNotifications=false;
            DeviceSettings.SaveBindings(path,loaded);
            var disabledNotify=DeviceSettings.LoadBindings(path);
            Check(!disabledNotify.LowBatteryNotifications&&File.ReadAllText(path).Contains("\"LowBatteryNotifications\":false"),"explicitly disabling low-battery notifications persists false in JSON");
            loaded.LowBatteryNotifications=true;
            DeviceSettings.SaveBindings(path,loaded);
            foreach(string role in new[]{"speaker","headset","microphone"})Check(loaded.EndpointFor(role)==settings.EndpointFor(role),"roundtrip "+role);
            var mapped=loaded.Clone();const string mappedId="device-000000000000000000000001";
            mapped.AudioDeviceBindings[mappedId]=new AudioEndpointBindings {HeadsetEndpointId="mapped-render",MicrophoneEndpointId="mapped-capture"};
            DeviceSettings.SaveBindings(path,mapped);var mappedLoaded=DeviceSettings.LoadBindings(path);
            Check(mappedLoaded.HeadsetEndpointId==loaded.HeadsetEndpointId&&mappedLoaded.AudioDeviceBindings[mappedId].HeadsetEndpointId=="mapped-render"&&mappedLoaded.AudioDeviceBindings[mappedId].MicrophoneEndpointId=="mapped-capture","stable-device audio mapping roundtrips without replacing global endpoints");
            var mappedClone=mappedLoaded.Clone();mappedClone.AudioDeviceBindings[mappedId].HeadsetEndpointId="changed";
            Check(mappedLoaded.AudioDeviceBindings[mappedId].HeadsetEndpointId=="mapped-render","editable device mapping copies cannot mutate saved binding objects");
            var clone=loaded.Clone();clone.SetEndpoint("speaker",null);
            Check(loaded.SpeakerEndpointId!=null,"editing a copy does not change saved bindings");
            DeviceSettings.SaveBindings(path,clone);
            loaded=DeviceSettings.LoadBindings(path);
            Check(loaded.SpeakerEndpointId==null&&loaded.HeadsetEndpointId==settings.HeadsetEndpointId,"reset one role preserves the other roles");
            var endpoints=new List<AudioEndpointInfo> {
                new AudioEndpointInfo {Id="realtek",Name="Speakers",InterfaceName="Realtek(R) Audio",Flow=0,FormFactor=1},
                new AudioEndpointInfo {Id="usb",Name="USB DAC",InterfaceName="USB Audio",Flow=0,FormFactor=1},
                new AudioEndpointInfo {Id="hyperx",Name="Headphones",InterfaceName="HyperX Cloud Alpha Wireless",Flow=0},
                new AudioEndpointInfo {Id="mic",Name="USB Mic",InterfaceName="USB Audio",Flow=1}
            };
            bool ambiguous;
            Check(AudioControl.FindEndpoint(endpoints,"speaker",out ambiguous).Id=="realtek"&&!ambiguous,"default speaker detection is preserved");
            Check(AudioControl.FindEndpoint(endpoints,"headset",out ambiguous).Id=="hyperx"&&!ambiguous,"default headset detection is preserved");
            var namedOutput=new AudioReading {ConsoleOutputId="speaker",SpeakerId="speaker",SpeakerName="Fallback speaker",HeadsetId="headset",HeadsetName="Fallback headset"};
            Check(UiState.CurrentOutputName(namedOutput)=="Fallback speaker"&&UiState.EndpointName(namedOutput,"speaker")=="设备未连接","current output retains its known speaker name while absent binding-list entries keep their original qualifier");
            namedOutput.Devices=new[]{new AudioDeviceChoice {Id="speaker",Name="Enumerated speaker",Flow=0}};
            bool listPreferred=UiState.CurrentOutputName(namedOutput)=="Enumerated speaker";namedOutput.ConsoleOutputId="headset";
            Check(listPreferred&&UiState.CurrentOutputName(namedOutput)=="Fallback headset","current output prefers device-list names and falls back to the matching headset name");
            namedOutput.ConsoleOutputId="other-live-output";bool unknownNamed=UiState.CurrentOutputName(namedOutput)=="当前系统输出（名称未确认）";namedOutput.ConsoleOutputId=null;
            Check(unknownNamed&&UiState.CurrentOutputName(namedOutput)=="未检测到系统输出","an existing unnamed current endpoint is distinct from having no system output");
            var manual=new AudioBindings {SpeakerEndpointId="USB",HeadsetEndpointId="realtek",MicrophoneEndpointId="mic"};
            Check(AudioControl.FindEndpoint(endpoints,"speaker",manual,out ambiguous).Id=="usb","explicit output ID overrides vendor detection, case-insensitively");
            Check(AudioControl.FindEndpoint(endpoints,"headset",manual,out ambiguous).Id=="realtek","headset button accepts a user-selected output");
            Check(AudioControl.FindEndpoint(endpoints,"microphone",manual,out ambiguous).Id=="mic","microphone uses the selected recording endpoint");
            var explicitOnly=new AudioBindings {ExplicitAudioBindingsOnly=true};
            Check(AudioControl.FindEndpoint(endpoints,"speaker",explicitOnly,out ambiguous)==null&&AudioControl.FindEndpoint(endpoints,"headset",explicitOnly,out ambiguous)==null&&AudioControl.FindEndpoint(endpoints,"microphone",explicitOnly,out ambiguous)==null,"unmapped device scopes never inherit global vendor detection");
            explicitOnly.HeadsetEndpointId="usb";explicitOnly.MicrophoneEndpointId="mic";
            Check(AudioControl.FindEndpoint(endpoints,"headset",explicitOnly,out ambiguous).Id=="usb"&&AudioControl.FindEndpoint(endpoints,"microphone",explicitOnly,out ambiguous).Id=="mic","explicit device scopes resolve only their selected endpoints");
            manual.SpeakerEndpointId="unplugged";
            Check(AudioControl.FindEndpoint(endpoints,"speaker",manual,out ambiguous)==null,"missing explicit output never falls back to a different device");
            manual.SpeakerEndpointId="mic";
            Check(AudioControl.FindEndpoint(endpoints,"speaker",manual,out ambiguous)==null,"a recording endpoint cannot become an output");
            manual.MicrophoneEndpointId="usb";
            Check(AudioControl.FindEndpoint(endpoints,"microphone",manual,out ambiguous)==null,"an output cannot become a microphone");
            manual.SpeakerEndpointId="usb";
            endpoints.Add(new AudioEndpointInfo {Id="usb",Name="Duplicate",Flow=0});
            Check(AudioControl.FindEndpoint(endpoints,"speaker",manual,out ambiguous)==null&&ambiguous,"duplicate explicit IDs are rejected");
            Check(AudioControl.FindEndpoint(endpoints,"unknown",manual,out ambiguous)==null,"unknown roles are rejected");
            Reject(delegate {manual.SetEndpoint("other","usb");},"unknown setting role is rejected");
            Reject(delegate {manual.SetEndpoint("speaker",new string('x',4097));},"oversized endpoint IDs are rejected");
            var old=File.ReadAllBytes(path);
            using(var held=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None)) {
                Reject(delegate {DeviceSettings.SaveBindings(path,new AudioBindings());},"failed atomic replace is surfaced");
            }
            Check(Convert.ToBase64String(old)==Convert.ToBase64String(File.ReadAllBytes(path)),"failed save preserves the old settings");
            Check(Directory.GetFiles(root,"*.tmp").Length==0,"temporary settings are cleaned up after failure");
            using(var concurrentWriter=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)) {
                var sharedRead=DeviceSettings.LoadBindings(path);
                Check(sharedRead.HeadsetEndpointId==settings.HeadsetEndpointId,"LoadBindings opens settings with ReadWrite|Delete sharing while another handle is open");
                DeviceSettings.PreserveUnreadSettingsFile(path);
                Check(File.Exists(path+".unread.bak")&&Directory.GetFiles(root,".audio-unread-*.tmp").Length==0,"PreserveUnreadSettingsFile reads with ReadWrite|Delete sharing and cleans temporary files");
            }
            if(File.Exists(path+".unread.bak"))File.Delete(path+".unread.bak");
            File.WriteAllText(path,"{\"SchemaVersion\":2}");
            Reject(delegate {DeviceSettings.LoadBindings(path);},"unknown settings schema is rejected");
            File.WriteAllText(path,"{broken");
            Reject(delegate {DeviceSettings.LoadBindings(path);},"invalid JSON is rejected");
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"SpeakerEndpointId\":\"legacy\"}");
            loaded=DeviceSettings.LoadBindings(path);
            Check(loaded.TraySource=="mouse"&&!loaded.LowBatteryNotifications&&loaded.SpeakerEndpointId=="legacy","old settings migrate without losing endpoint bindings");
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"SpeakerEndpointId\":\"legacy\",\"LowBatteryNotifications\":\"bad\"}");
            var strippedMalformed=DeviceSettings.LoadBindings(path);
            Check(!strippedMalformed.LowBatteryNotifications&&strippedMalformed.SpeakerEndpointId=="legacy","malformed LowBatteryNotifications node falls back safely to false without discarding other bindings");
            Check(loaded.Theme=="auto"&&loaded.RememberReadings&&loaded.WarningThreshold==20&&loaded.MouseAlias=="ATK A9 Air+","missing new properties migrate without losing defaults");
            loaded.Theme="dark";loaded.RememberReadings=false;loaded.ReducedMotion=true;loaded.WarningThreshold=15;loaded.BackgroundSeconds=120;loaded.MouseAlias="办公鼠标";
            DeviceSettings.SaveBindings(path,loaded);loaded=DeviceSettings.LoadBindings(path);
            Check(loaded.Theme=="dark"&&!loaded.RememberReadings&&loaded.ReducedMotion&&loaded.WarningThreshold==15&&loaded.BackgroundSeconds==120&&loaded.MouseAlias=="办公鼠标","new preferences roundtrip including explicit false");
            loaded.TrayDeviceId="device-000000000000000000000001";DeviceSettings.SaveBindings(path,loaded);loaded=DeviceSettings.LoadBindings(path);
            Check(loaded.TrayDeviceId=="device-000000000000000000000001"&&loaded.Clone().TrayDeviceId==loaded.TrayDeviceId,"a fixed tray device survives save and editable cloning");
            var invalidPin=loaded.Clone();invalidPin.TrayDeviceId="device\ninvalid";Reject(delegate{DeviceSettings.SaveBindings(path,invalidPin);},"tray identifiers cannot contain control characters");
            invalidPin=loaded.Clone();invalidPin.TrayDeviceId=new string('x',65);Reject(delegate{DeviceSettings.SaveBindings(path,invalidPin);},"oversized tray identifiers cannot overwrite valid settings");
            var invalid=loaded.Clone();invalid.WarningThreshold=0;Reject(delegate{DeviceSettings.SaveBindings(path,invalid);},"invalid warning threshold cannot overwrite settings");
            invalid=loaded.Clone();invalid.MouseAlias="bad\nname";Reject(delegate{DeviceSettings.SaveBindings(path,invalid);},"alias cannot inject control characters");
            string cache=Path.Combine(root,"readings-cache.json");var confirmed=DateTime.UtcNow.AddMinutes(-3);
            ReadingCache.Save(cache,new BatteryReading {Percent=37,TimestampUtc=confirmed},new HeadsetReading {Percent=48,BatteryTimestampUtc=confirmed});
            BatteryReading savedMouse;HeadsetReading savedHeadset;ReadingCache.Load(cache,out savedMouse,out savedHeadset);
            Check(savedMouse!=null&&savedMouse.Percent==37&&Math.Abs((savedMouse.TimestampUtc-confirmed).TotalMilliseconds)<1,"cached mouse retains its original confirmation time");
            Check(savedHeadset!=null&&savedHeadset.Percent==48&&!savedHeadset.ConnectionVerified&&!savedHeadset.ReceiverPresent,"saved battery cannot claim a live headset radio connection");
            ReadingCache.Save(cache,new BatteryReading {Percent=100,TimestampUtc=DateTime.UtcNow.AddHours(1)},null);ReadingCache.Load(cache,out savedMouse,out savedHeadset);
            Check(savedMouse==null&&savedHeadset==null,"future-dated readings are not trusted");
            File.WriteAllText(cache,"{broken");ReadingCache.Load(cache,out savedMouse,out savedHeadset);Check(savedMouse==null&&savedHeadset==null,"corrupt cache does not prevent startup");
            // #2759: power-loss zero-filled JSON files must not throw XmlException and should be auto-purged.
            string zeroNative=Path.Combine(root,"readings-zeroed.json");
            File.WriteAllBytes(zeroNative,new byte[256]);
            ReadingCache.Load(zeroNative,out savedMouse,out savedHeadset);
            Check(savedMouse==null&&savedHeadset==null&&!File.Exists(zeroNative),"#2759 zero-filled native cache does not throw and is purged");
            string zeroWireless=Path.Combine(root,"wireless-zeroed.json");
            File.WriteAllBytes(zeroWireless,new byte[256]);
            var zeroList=ReadingCache.LoadWireless(zeroWireless);
            Check(zeroList!=null&&zeroList.Length==0&&!File.Exists(zeroWireless),"#2759 zero-filled wireless cache does not throw and is purged");
            var zeroParsed=GenericBatteryWorker.Parse(new string('\0',32));
            Check(zeroParsed!=null&&!String.IsNullOrEmpty(zeroParsed.Error),"#2759 GenericBatteryWorker.Parse rejects zero-filled input without XmlException");
            string badWireless=Path.Combine(root,"wireless-truncated.json");
            File.WriteAllText(badWireless,"{\"schema\":2,\"devices\":[");
            var badList=ReadingCache.LoadWireless(badWireless);
            Check(badList!=null&&badList.Length==0&&!File.Exists(badWireless),"#2759 truncated wireless cache does not throw and is purged");
            loaded.TraySource="unknown";Reject(delegate {DeviceSettings.SaveBindings(path,loaded);},"invalid tray mode is rejected before saving");
            loaded.TraySource="lowest";
            Check(defaults.SupporterToken==null&&defaults.SupporterActivationLease==null&&defaults.SupporterBadgeStyle==null&&!defaults.HideSupporterBadge,"supporter preferences default to unset and visible");
            loaded.SupporterToken="  MF-SUP1.test_payload\r\n .test_signature ";loaded.SupporterActivationLease="  MF-LEASE1.lease_payload\r\n .lease_sig ";loaded.SupporterBadgeStyle="Coffee";loaded.HideSupporterBadge=true;
            DeviceSettings.SaveBindings(path,loaded);
            var supLoaded=DeviceSettings.LoadBindings(path);
            Check(supLoaded.SupporterToken=="MF-SUP1.test_payload.test_signature"&&supLoaded.SupporterActivationLease=="MF-LEASE1.lease_payload.lease_sig"&&supLoaded.SupporterBadgeStyle=="coffee"&&supLoaded.HideSupporterBadge,"supporter token, activation lease (with whitespace stripped), normalized style, and hide flag roundtrip");
            var supClone=supLoaded.Clone();supClone.SupporterBadgeStyle="bolt";supClone.SupporterActivationLease="MF-LEASE1.other.sig";supClone.HideSupporterBadge=false;
            Check(supLoaded.SupporterBadgeStyle=="coffee"&&supLoaded.SupporterActivationLease=="MF-LEASE1.lease_payload.lease_sig"&&supLoaded.HideSupporterBadge,"cloning preserves original supporter fields including lease");
            var badToken=supLoaded.Clone();badToken.SupporterToken="MF-SUP1.bad\x01token.sig";
            Reject(delegate{DeviceSettings.SaveBindings(path,badToken);},"supporter token rejects non-whitespace control characters");
            badToken=supLoaded.Clone();badToken.SupporterToken=new string('a',2049);
            Reject(delegate{DeviceSettings.SaveBindings(path,badToken);},"oversized supporter token is rejected");
            badToken=supLoaded.Clone();badToken.SupporterActivationLease="MF-LEASE1.bad\x01lease.sig";
            Reject(delegate{DeviceSettings.SaveBindings(path,badToken);},"supporter lease rejects non-whitespace control characters");
            badToken=supLoaded.Clone();badToken.SupporterActivationLease=new string('b',2049);
            Reject(delegate{DeviceSettings.SaveBindings(path,badToken);},"oversized supporter lease is rejected");
            badToken=supLoaded.Clone();badToken.SupporterBadgeStyle="nonexistent";
            DeviceSettings.SaveBindings(path,badToken);
            Check(DeviceSettings.LoadBindings(path).SupporterBadgeStyle==null,"unknown badge style normalizes cleanly to null");
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"SupporterToken\":123,\"SupporterActivationLease\":456,\"SupporterBadgeStyle\":[\"bad\"],\"HideSupporterBadge\":\"bad\"}");
            var recoveredSup=DeviceSettings.LoadBindings(path);
            Check(recoveredSup.SupporterToken==null&&recoveredSup.SupporterActivationLease==null&&recoveredSup.SupporterBadgeStyle==null&&!recoveredSup.HideSupporterBadge,"malformed supporter JSON fields fall back safely without throwing");

            // #2770 HiddenNoBatteryDeviceIds persistence, deduplication, deep clone, and malformed JSON sanitization
            Check(defaults.HiddenNoBatteryDeviceIds!=null&&defaults.HiddenNoBatteryDeviceIds.Count==0&&!defaults.IsNoBatteryDeviceHidden("unadapted:1234:5678"),"hidden no-battery device list defaults to empty");
            var nbCfg=new AudioBindings();
            const string nbKey1="unadapted:1234:5678:AABBCCDD";
            const string nbKey2="unadapted:2345:6789:11223344";
            DeviceSettings.SetNoBatteryDeviceHidden(nbCfg,nbKey1,true);
            DeviceSettings.SetNoBatteryDeviceHidden(nbCfg,nbKey1,true);
            DeviceSettings.SetNoBatteryDeviceHidden(nbCfg,nbKey2,true);
            Check(nbCfg.HiddenNoBatteryDeviceIds.Count==2&&nbCfg.IsNoBatteryDeviceHidden(nbKey1)&&nbCfg.HiddenDeviceIds.Count==0,"SetNoBatteryDeviceHidden deduplicates entries without affecting tray HiddenDeviceIds");
            DeviceSettings.SaveBindings(path,nbCfg);
            var nbLoaded=DeviceSettings.LoadBindings(path);
            Check(nbLoaded.HiddenNoBatteryDeviceIds.Count==2&&nbLoaded.IsNoBatteryDeviceHidden(nbKey1)&&nbLoaded.IsNoBatteryDeviceHidden(nbKey2),"HiddenNoBatteryDeviceIds roundtrips cleanly");
            var nbClone=nbLoaded.Clone();
            DeviceSettings.SetNoBatteryDeviceHidden(nbClone,nbKey1,false);
            Check(nbLoaded.IsNoBatteryDeviceHidden(nbKey1)&&!nbClone.IsNoBatteryDeviceHidden(nbKey1),"cloning HiddenNoBatteryDeviceIds isolates mutations");
            DeviceSettings.ClearHiddenNoBatteryDevices(nbClone);
            Check(nbClone.HiddenNoBatteryDeviceIds.Count==0&&nbLoaded.HiddenNoBatteryDeviceIds.Count==2,"ClearHiddenNoBatteryDevices clears clone only");
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"SpeakerEndpointId\":\"legacy\",\"HiddenNoBatteryDeviceIds\":\"bad\"}");
            var nbBadType=DeviceSettings.LoadBindings(path);
            Check(nbBadType.HiddenNoBatteryDeviceIds.Count==0&&nbBadType.SpeakerEndpointId=="legacy","malformed non-array HiddenNoBatteryDeviceIds node falls back to empty without discarding other bindings");
            string overlongId=new string('x',65);
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"HiddenNoBatteryDeviceIds\":[\"  "+nbKey1+"  \",\"\",\""+nbKey1+"\",\"bad\\nctrl\",\""+overlongId+"\"]}");
            var nbSanitized=DeviceSettings.LoadBindings(path);
            Check(nbSanitized.HiddenNoBatteryDeviceIds.Count==1&&nbSanitized.IsNoBatteryDeviceHidden(nbKey1),"LoadBindings trims, deduplicates, and filters invalid HiddenNoBatteryDeviceIds entries");
            var badNbSave=nbLoaded.Clone();badNbSave.HiddenNoBatteryDeviceIds.Add("bad\nid");
            Reject(delegate{DeviceSettings.SaveBindings(path,badNbSave);},"control chars in HiddenNoBatteryDeviceIds are rejected on direct save");
            badNbSave=nbLoaded.Clone();badNbSave.HiddenNoBatteryDeviceIds.Add(overlongId);
            Reject(delegate{DeviceSettings.SaveBindings(path,badNbSave);},"oversized entries in HiddenNoBatteryDeviceIds are rejected on direct save");

            // #128 PrioritizeLowestBattery & #2857 AlwaysShowAudioSwitchCard round-trip, Clone, and malformed JSON resilience
            Check(!defaults.AlwaysShowAudioSwitchCard&&defaults.TaskbarOverlay!=null&&!defaults.TaskbarOverlay.PrioritizeLowestBattery,"AlwaysShowAudioSwitchCard and PrioritizeLowestBattery default to false");
            var uxCfg=new AudioBindings { AlwaysShowAudioSwitchCard=true };
            uxCfg.TaskbarOverlay.PrioritizeLowestBattery=true;
            DeviceSettings.SaveBindings(path,uxCfg);
            var uxLoaded=DeviceSettings.LoadBindings(path);
            Check(uxLoaded.AlwaysShowAudioSwitchCard&&uxLoaded.TaskbarOverlay.PrioritizeLowestBattery,"AlwaysShowAudioSwitchCard and TaskbarOverlay.PrioritizeLowestBattery roundtrip cleanly");
            var uxClone=uxLoaded.Clone();
            uxClone.AlwaysShowAudioSwitchCard=false;
            uxClone.TaskbarOverlay.PrioritizeLowestBattery=false;
            Check(uxLoaded.AlwaysShowAudioSwitchCard&&uxLoaded.TaskbarOverlay.PrioritizeLowestBattery,"Clone isolates AlwaysShowAudioSwitchCard and TaskbarOverlay.PrioritizeLowestBattery");
            File.WriteAllText(path,"{\"SchemaVersion\":1,\"AlwaysShowAudioSwitchCard\":\"bad\",\"HideMainPanelVolume\":\"bad\",\"SpeakerEndpointId\":\"spk-ok\"}");
            var uxBad=DeviceSettings.LoadBindings(path);
            Check(!uxBad.AlwaysShowAudioSwitchCard&&!uxBad.HideMainPanelVolume&&uxBad.SpeakerEndpointId=="spk-ok","malformed AlwaysShowAudioSwitchCard/HideMainPanelVolume boolean nodes fall back cleanly without discarding other bindings");

            // #1029 30%/40% warning thresholds & #2887 HideMainPanelVolume roundtrip + invalid rejection
            Check(!defaults.HideMainPanelVolume,"HideMainPanelVolume defaults to false (#2887)");
            var thCfg=loaded.Clone();
            foreach(int th in new[]{30,40}){
                thCfg.WarningThreshold=th;
                thCfg.SetDeviceWarningThreshold("dev-th-40",th);
                DeviceSettings.SaveBindings(path,thCfg);
                var thLoaded=DeviceSettings.LoadBindings(path);
                Check(thLoaded.WarningThreshold==th&&thLoaded.EffectiveWarningThreshold("dev-th-40")==th,"warning threshold "+th+"% persists for global and per-device overrides (#1029)");
            }
            var thInvalid=thCfg.Clone();thInvalid.WarningThreshold=45;
            Reject(delegate{DeviceSettings.SaveBindings(path,thInvalid);},"unsupported warning threshold 45 is rejected (#1029)");
            var hideCfg=thCfg.Clone();hideCfg.HideMainPanelVolume=true;
            DeviceSettings.SaveBindings(path,hideCfg);
            var hideLoaded=DeviceSettings.LoadBindings(path);
            Check(hideLoaded.HideMainPanelVolume,"HideMainPanelVolume=true persists across SaveBindings/LoadBindings (#2887)");
            var hideClone=hideLoaded.Clone();hideClone.HideMainPanelVolume=false;
            Check(hideLoaded.HideMainPanelVolume&&!hideClone.HideMainPanelVolume,"Clone isolates HideMainPanelVolume (#2887)");

            // BatteryHistoryStore.LoadFromFile path/reparse/size hardening & Clear() state reset
            var historyNow=new DateTime(2026,12,10,8,0,0,DateTimeKind.Utc);
            var historyStore=new BatteryHistoryStore();
            Check(historyStore.Record("dev-history-guard",82,false,historyNow.AddMinutes(-30)),"history store records valid sample");
            string histPath=Path.Combine(root,"battery-history-guard.json");
            File.WriteAllText(histPath,historyStore.EncodeJson(historyNow),new System.Text.UTF8Encoding(true));
            var historyRestored=new BatteryHistoryStore();
            Check(historyRestored.LoadFromFile(histPath,historyNow)&&historyRestored.Snapshot("dev-history-guard",historyNow).Count==1,"history LoadFromFile loads UTF-8 BOM JSON cleanly");
            Check(!historyRestored.LoadFromFile(@"\\invalid-unc-host\share\history.json",historyNow),"history LoadFromFile rejects UNC paths without network access");
            Check(!historyRestored.LoadFromFile(histPath+"\n",historyNow),"history LoadFromFile rejects control characters in path");
            Check(!historyRestored.LoadFromFile("C:\\bad:stream:path.json",historyNow),"history LoadFromFile rejects malformed colon paths safely");
            Check(!historyRestored.LoadFromFile(root,historyNow),"history LoadFromFile rejects directories");
            string bigHistPath=Path.Combine(root,"battery-history-oversized.json");
            File.WriteAllBytes(bigHistPath,new byte[BatteryHistoryStore.MaxFileBytes+16]);
            Check(!historyRestored.LoadFromFile(bigHistPath,historyNow),"history LoadFromFile rejects files exceeding MaxFileBytes");
            string multibyteOversized=new string('电',200000); // 200k UTF-16 chars, 600k UTF-8 bytes > 512 KB
            Check(!historyRestored.LoadJson(multibyteOversized,historyNow),"history LoadJson enforces UTF-8 byte cap on multibyte input");
            historyRestored.Clear();
            Check(historyRestored.Record("dev-history-guard",79,false,historyNow.AddMinutes(-20))&&historyRestored.Record("dev-history-guard",78,false,historyNow),"history Clear resets series and pendingSessionStart cleanly");
            var clearedSnap=historyRestored.Snapshot("dev-history-guard",historyNow);
            Check(clearedSnap.Count==2&&clearedSnap[0].IsSegmentStart&&!clearedSnap[1].IsSegmentStart,"post-Clear continuous samples keep expected segment boundaries");

            // GlobalHotkeys strict F-key parsing & post-Dispose registration guard
            ParsedHotkey parsedKey;
            Check(!GlobalHotkeySpec.TryParse("F 1",out parsedKey),"whitespace-padded function key F 1 is rejected");
            Check(!GlobalHotkeySpec.TryParse("Ctrl+F 2",out parsedKey),"whitespace-padded function key Ctrl+F 2 is rejected");
            Check(!GlobalHotkeySpec.TryParse("F\t3",out parsedKey),"tab-padded function key F\\t3 is rejected");
            Check(!GlobalHotkeySpec.TryParse("Ctrl+F+1",out parsedKey),"signed function key Ctrl+F+1 is rejected");
            Check(GlobalHotkeySpec.TryParse("Ctrl+Alt+F9",out parsedKey)&&parsedKey.Canonical=="Ctrl+Alt+F9","valid function key Ctrl+Alt+F9 parses cleanly");
            Check(GlobalHotkeySpec.TryParse("Ctrl+Num+",out parsedKey)&&parsedKey.Canonical=="Ctrl+Num+","trailing plus token Ctrl+Num+ still parses cleanly");
            string buildErr;
            Check(!GlobalHotkeySpec.TryBuild(0x8000u,System.Windows.Forms.Keys.A,out parsedKey,out buildErr)&&buildErr!=null,"TryBuild rejects unknown modifier bits instead of allowing bare key");
            Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModAlt|GlobalHotkeySpec.ModNoRepeat,System.Windows.Forms.Keys.F4,out parsedKey,out buildErr),"TryBuild rejects ModNoRepeat or extra bits attempting to bypass Alt+F4 system combo guard");
            Check(!GlobalHotkeySpec.TryBuild(GlobalHotkeySpec.ModWin|0x100u,System.Windows.Forms.Keys.L,out parsedKey,out buildErr),"TryBuild rejects unknown bits attempting to bypass Win+L system combo guard");

            int registerCalls=0;
            int unregisterCalls=0;
            var prevReg=GlobalHotkeyManager.RegisterOverride;
            var prevUnreg=GlobalHotkeyManager.UnregisterOverride;
            try{
                GlobalHotkeyManager.RegisterOverride=delegate(IntPtr h,int id,uint mods,uint vk){registerCalls++;return true;};
                GlobalHotkeyManager.UnregisterOverride=delegate(IntPtr h,int id){unregisterCalls++;return true;};
                var hotkeys=new GlobalHotkeyManager();
                var hkSettings=new AudioHotkeySettings {ToggleOutput="Ctrl+Alt+F9",SwitchSpeaker="invalid-key"};
                hotkeys.Apply(new IntPtr(1234),hkSettings);
                Check(registerCalls==1&&hotkeys.IsRegistered(GlobalHotkeyManager.IdToggleOutput)&&hotkeys.ErrorFor("speaker")!=null,"active GlobalHotkeyManager registers configured hotkey and records invalid slot error");
                hotkeys.SetSuspended(true);
                Check(unregisterCalls==1&&!hotkeys.IsRegistered(GlobalHotkeyManager.IdToggleOutput),"SetSuspended(true) unregisters active hotkey");
                hotkeys.Dispose();
                Check(hotkeys.ErrorFor("speaker")==null,"Dispose clears recorded slotErrors");
                hotkeys.SetSuspended(false);
                hotkeys.Apply(new IntPtr(1234),hkSettings);
                Check(registerCalls==1&&!hotkeys.IsRegistered(GlobalHotkeyManager.IdToggleOutput),"disposed GlobalHotkeyManager ignores SetSuspended(false) and Apply without re-registering");
                hotkeys.Dispose();
                Check(unregisterCalls==1,"Dispose is idempotent");

                Check(!GlobalHotkeySpec.TryParse("Ctrl\n+A",out parsedKey),"GlobalHotkeySpec.TryParse rejects embedded control characters");
                int hkDllCount=0; bool hkAllSys32=true;
                foreach(var mi in typeof(GlobalHotkeyManager).GetMethods(System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public)) {
                    if(Attribute.IsDefined(mi,typeof(System.Runtime.InteropServices.DllImportAttribute))) {
                        hkDllCount++;
                        var sp=(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(mi,typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
                        if(sp==null||sp.Paths!=System.Runtime.InteropServices.DllImportSearchPath.System32) hkAllSys32=false;
                    }
                }
                Check(hkDllCount==2&&hkAllSys32,"GlobalHotkeyManager pins all user32.dll P/Invokes to DllImportSearchPath.System32");

                var raceMgr=new GlobalHotkeyManager();
                Exception raceErr=null;
                var startRace=new System.Threading.ManualResetEventSlim(false);
                var workers=new System.Threading.Thread[4];
                for(int wi=0;wi<workers.Length;wi++) {
                    int idx=wi;
                    workers[wi]=new System.Threading.Thread(delegate() {
                        startRace.Wait();
                        try {
                            for(int it=0;it<40;it++) {
                                if(idx==0) raceMgr.Apply(new IntPtr(999),hkSettings);
                                else if(idx==1) { raceMgr.IsRegistered(GlobalHotkeyManager.IdToggleOutput); raceMgr.ErrorFor("speaker"); }
                                else if(idx==2) raceMgr.SetSuspended((it&1)==0);
                                else if(it==20) raceMgr.Dispose();
                            }
                        } catch(Exception ex) { raceErr=ex; }
                    });
                    workers[wi].Start();
                }
                startRace.Set();
                for(int wi=0;wi<workers.Length;wi++) workers[wi].Join();
                raceMgr.Dispose();
                startRace.Dispose();
                Check(raceErr==null&&!raceMgr.IsRegistered(GlobalHotkeyManager.IdToggleOutput),"concurrent GlobalHotkeyManager Apply/Read/SetSuspended/Dispose never throws or leaves stale registrations");
            }finally{
                GlobalHotkeyManager.RegisterOverride=prevReg;
                GlobalHotkeyManager.UnregisterOverride=prevUnreg;
            }

            // AudioEvents null callback guard, PropertyChangeThrottle rollback, and deferred COM cleanup on Refresh/Dispose race
            bool nullListenerRejected=false;
            try{AudioControl.Listen(null);}catch(ArgumentNullException){nullListenerRejected=true;}
            Check(nullListenerRejected,"AudioControl.Listen rejects null callback before initializing COM");

            var throttle=new AudioControl.PropertyChangeThrottle(1500);
            Check(throttle.ShouldAllow(5000),"PropertyChangeThrottle allows initial event");
            Check(!throttle.ShouldAllow(6000),"PropertyChangeThrottle suppresses event inside cooldown window");
            Check(throttle.ShouldAllow(6500),"PropertyChangeThrottle allows event at cooldown boundary");
            Check(throttle.ShouldAllow(1000),"PropertyChangeThrottle recovers immediately when timestamp jumps backward");
            var zeroThrottle=new AudioControl.PropertyChangeThrottle(-5);
            Check(zeroThrottle.ShouldAllow(100)&&zeroThrottle.ShouldAllow(100),"negative cooldown clamps to 0ms");

            var listener=(AudioControl.NotificationListener)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(AudioControl.NotificationListener));
            var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            typeof(AudioControl.NotificationListener).GetField("gate",flags).SetValue(listener,new object());
            typeof(AudioControl.NotificationListener).GetField("volumes",flags).SetValue(listener,new List<object>());
            typeof(AudioControl.NotificationListener).GetField("propertyThrottle",flags).SetValue(listener,new AudioControl.PropertyChangeThrottle(0));
            int callbackInvocations=0;
            typeof(AudioControl.NotificationListener).GetField("changed",flags).SetValue(listener,(Action)delegate{callbackInvocations++;});
            listener.Dispose();
            listener.Dispose();
            typeof(AudioControl.NotificationListener).GetMethod("Refresh",flags).Invoke(listener,null);
            Check(listener.OnDeviceStateChanged("ep",1)==0&&listener.OnNotify(IntPtr.Zero)==0&&callbackInvocations==0,"disposed NotificationListener runs Refresh cleanup safely and suppresses callbacks");

            // SettingsForm null context guard, null audio device entry guard, empty-picker reset guard, and GDI Font disposal
            bool nullSettingsContextRejected=false;
            try{using(new SettingsForm(null)){}}catch(ArgumentNullException){nullSettingsContextRejected=true;}
            Check(nullSettingsContextRejected,"SettingsForm rejects null TrayContext");

            var prevTransient=DeviceSettings.Current;
            try{
                DeviceSettings.UseTransientConfiguration(new AudioBindings());
                using(var ctx=new TrayContext(false,
                    delegate(bool b){return new MouseSnapshot();},
                    delegate(int s){return null;},
                    null,
                    delegate{return new AudioReading {TimestampUtc=DateTime.UtcNow,Devices=new AudioDeviceChoice[]{null,new AudioDeviceChoice {Id="spk-1",Name="Test Speaker",Flow=0}}};},
                    false,null,null,null,
                    delegate{return false;},
                    null,null,null,null,
                    delegate(AudioBindings b){DeviceSettings.UseTransientConfiguration(b);})){
                    ctx.Audio=new AudioReading {TimestampUtc=DateTime.UtcNow,Devices=new AudioDeviceChoice[]{null,new AudioDeviceChoice {Id="spk-1",Name="Test Speaker",Flow=0}}};
                    System.Drawing.Font ownedFont;
                    using(var form=new SettingsForm(ctx)){
                        var sfFlags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                        ownedFont=(System.Drawing.Font)typeof(SettingsForm).GetField("formFont",sfFlags).GetValue(form);
                        Check(ownedFont!=null,"SettingsForm tracks its owned GDI Font");
                        var spk=(System.Windows.Forms.ComboBox)typeof(SettingsForm).GetField("speaker",sfFlags).GetValue(form);
                        var hst=(System.Windows.Forms.ComboBox)typeof(SettingsForm).GetField("headset",sfFlags).GetValue(form);
                        var mic=(System.Windows.Forms.ComboBox)typeof(SettingsForm).GetField("microphone",sfFlags).GetValue(form);
                        Check(spk.Items.Count==2&&hst.Items.Count==2&&mic.Items.Count==1,"SettingsForm skips null AudioDeviceChoice entries while populating pickers");
                        // Clear pickers to simulate an empty-list state and verify reset button does not throw ArgumentOutOfRangeException
                        spk.Items.Clear();hst.Items.Clear();mic.Items.Clear();
                        System.Windows.Forms.Button resetBtn=null;
                        var queue=new Queue<System.Windows.Forms.Control>();queue.Enqueue(form);
                        while(queue.Count>0){
                            var c=queue.Dequeue();
                            var b=c as System.Windows.Forms.Button;
                            if(b!=null&&b.Text=="重置音源"){resetBtn=b;break;}
                            foreach(System.Windows.Forms.Control child in c.Controls)queue.Enqueue(child);
                        }
                        Check(resetBtn!=null,"SettingsForm contains reset audio button");
                        resetBtn.PerformClick();
                        Check(true,"SettingsForm reset button guards empty ComboBox lists without throwing");

                        // Null device.Id must NOT match unbound null id; device.Name strips control/Bidi/lone surrogates
                        ctx.Audio=new AudioReading {
                            TimestampUtc=DateTime.UtcNow,
                            Devices=new AudioDeviceChoice[]{
                                new AudioDeviceChoice {Id=null,Name="Bad\u0007\u202E\uD800NullId",Flow=0},
                                new AudioDeviceChoice {Id="spk-2",Name="Clean\u202E\u0007Speaker\uD83D\uDE80",Flow=0}
                            }
                        };
                        form.Populate(false);
                        Check(spk.SelectedIndex==0,"SettingsForm does not select null-Id audio device when binding is unset");
                        Check(spk.Items[1].ToString()=="BadNullId"&&spk.Items[2].ToString()=="CleanSpeaker\uD83D\uDE80","SettingsForm sanitizes control/Bidi/lone surrogates in audio device choices");

                        // ScaleControl ignores NaN/Infinity/negative scale factors without ArgumentOutOfRangeException
                        var scaleMethod=typeof(SettingsForm).GetMethod("ScaleControl",sfFlags,null,new Type[]{typeof(System.Drawing.SizeF),typeof(System.Windows.Forms.BoundsSpecified)},null);
                        var beforeMin=form.MinimumSize;
                        scaleMethod.Invoke(form,new object[]{new System.Drawing.SizeF(Single.NaN,1f),System.Windows.Forms.BoundsSpecified.All});
                        scaleMethod.Invoke(form,new object[]{new System.Drawing.SizeF(-2f,Single.PositiveInfinity),System.Windows.Forms.BoundsSpecified.All});
                        Check(form.MinimumSize==beforeMin,"SettingsForm.ScaleControl ignores non-finite and negative scale factors");
                    }
                    bool fontDisposed=false;
                    try{var ignored=ownedFont.Height;}catch(ArgumentException){fontDisposed=true;}
                    Check(fontDisposed,"SettingsForm.Dispose releases its created GDI Font");

                    // AudioUpdated after Dispose safely no-ops
                    using(var disposedForm=new SettingsForm(ctx)) {
                        disposedForm.Dispose();
                        disposedForm.AudioUpdated();
                        Check(disposedForm.IsDisposed,"SettingsForm.AudioUpdated safely no-ops after Dispose");
                    }
                }

                // Reminders page: invalid CustomWavPath normalization, safe filename display, and save-failure toggle rollback
                var badWavPipe=new LowBatterySoundAlertSettings {Mode="custom_wav",CustomWavPath="C:\\bad|alert.wav"};
                badWavPipe.Normalize();
                Check(badWavPipe.CustomWavPath==null,"LowBatterySoundAlertSettings.Normalize rejects pipe character in CustomWavPath");
                var badWavBidi=new LowBatterySoundAlertSettings {Mode="custom_wav",CustomWavPath="C:\\alert\u202E.wav"};
                badWavBidi.Normalize();
                Check(badWavBidi.CustomWavPath==null,"LowBatterySoundAlertSettings.Normalize rejects Unicode Bidi in CustomWavPath");
                var goodWav=new LowBatterySoundAlertSettings {Mode="custom_wav",CustomWavPath="C:\\sounds\\low.wav"};
                goodWav.Normalize();
                Check(goodWav.CustomWavPath=="C:\\sounds\\low.wav","LowBatterySoundAlertSettings.Normalize preserves valid .wav path");
                Check(ControlCenterForm.SafeWavDisplayName("C:\\bad|alert.wav")==null&&ControlCenterForm.SafeWavDisplayName("C:\\a<b.wav")==null,"ControlCenterForm.SafeWavDisplayName handles invalid path chars without throwing");
                Check(ControlCenterForm.SafeWavDisplayName("C:\\sounds\\low\u202E.wav")=="low.wav","ControlCenterForm.SafeWavDisplayName strips Bidi characters from displayed filename");

                var badMemPref=new AudioBindings();
                badMemPref.LowBatterySoundAlert=new LowBatterySoundAlertSettings {Mode="custom_wav",CustomWavPath="C:\\bad|in-memory.wav"};
                DeviceSettings.UseTransientConfiguration(badMemPref);
                bool failSave=true;
                using(var remCtx=new TrayContext(false,
                    delegate(bool b){return new MouseSnapshot();},
                    delegate(int s){return null;},
                    null,null,false,null,null,null,
                    delegate{return false;},
                    null,null,null,null,
                    delegate(AudioBindings b){if(failSave)throw new IOException("simulated save failure");DeviceSettings.UseTransientConfiguration(b);})){
                    using(var cc=new ControlCenterForm(remCtx,ControlCenterPage.Reminders,null,null)){
                        cc.Opacity=0;cc.ShowInTaskbar=false;cc.Show();System.Windows.Forms.Application.DoEvents();
                        var soundToggle=cc.Controls.Find("LowBatterySoundToggle",true)[0] as ControlCenterToggle;
                        var vibeToggle=cc.Controls.Find("GamepadVibrateToggle",true)[0] as ControlCenterToggle;
                        Check(soundToggle!=null&&!soundToggle.Checked&&vibeToggle!=null&&!vibeToggle.Checked,"Reminders page builds cleanly even when CustomWavPath contains invalid path chars");
                        soundToggle.GetType().GetMethod("OnClick",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(soundToggle,new object[]{EventArgs.Empty});
                        vibeToggle.GetType().GetMethod("OnClick",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(vibeToggle,new object[]{EventArgs.Empty});
                        System.Windows.Forms.Application.DoEvents();
                        Check(!soundToggle.Checked&&!vibeToggle.Checked,"Reminders toggles revert visual state when SavePreferences fails");
                        cc.Close();
                    }
                }

                // ShowcaseDeviceEntry persistence, Clone, Validate sanitization, and XML non-array resilience
                string scPath=Path.Combine(root,"showcase-settings.json");
                var scPref=new AudioBindings();
                var usbEntry=new ShowcaseDeviceEntry {
                    Id=DeviceSettings.BuildUsbShowcaseKey(0x05AC,0x024F,"INFI75-1.1"),
                    Name="INFI75-1.1",Kind="keyboard",Subtitle="USB 有线 · 桌面展示",TransportLabel="USB 有线",
                    VendorId=0x05AC,ProductId=0x024F,AudioRole="none",ShowInTrayPanel=true,Hidden=false,
                    ActionType="url",ActionTarget="https://example.com/driver",BadgeTag="磁轴 · 8K",SpecsText="佳达隆磁玉轴",AcquiredDate="2026-10-01",AmbientStyle="gold"
                };
                var badUrlEntry=new ShowcaseDeviceEntry {
                    Id=DeviceSettings.BuildCustomShowcaseKey(),
                    Name="Unsafe Url Card",Kind="other",AudioRole="none",ShowInTrayPanel=true,
                    ActionType="url",ActionTarget="javascript:alert(1)",AmbientStyle="aurora"
                };
                var micEntry=new ShowcaseDeviceEntry {
                    Id=DeviceSettings.BuildAudioShowcaseKey("ep-mic-1"),
                    Name="桌面独立麦克风",Kind="mic",Subtitle="独立麦克风",TransportLabel="音频外设",
                    AudioRole="input",InputEndpointId="ep-mic-1",ShowInTrayPanel=true,Hidden=false
                };
                DeviceSettings.UpsertShowcaseDevice(scPref,usbEntry,true);
                DeviceSettings.UpsertShowcaseDevice(scPref,badUrlEntry,true);
                DeviceSettings.UpsertShowcaseDevice(scPref,micEntry,true);
                Check(DeviceSettings.FindShowcaseDevice(scPref,usbEntry.Id).ShowInTrayPanel,"non-audio showcase entry preserves ShowInTrayPanel=true (#3710)");
                Check(DeviceSettings.FindShowcaseDevice(scPref,usbEntry.Id).ActionTarget=="https://example.com/driver","safe https url persists");
                Check(DeviceSettings.FindShowcaseDevice(scPref,badUrlEntry.Id).ActionTarget==null,"unsafe javascript url is stripped");
                Check(DeviceSettings.FindShowcaseDevice(scPref,usbEntry.Id).EffectiveAmbientStyle(null)=="subtle","collector ambient style degrades to subtle without supporter badge");
                Check(DeviceSettings.FindShowcaseDevice(scPref,micEntry.Id).ShowInTrayPanel,"audio showcase entry preserves ShowInTrayPanel=true");
                DeviceSettings.RemoveShowcaseDevice(scPref,badUrlEntry.Id);
                DeviceSettings.SetShowcaseDeviceHidden(scPref,usbEntry.Id,true);
                Check(DeviceSettings.FindShowcaseDevice(scPref,usbEntry.Id).Hidden&&!scPref.HiddenDeviceIds.Contains(usbEntry.Id),"showcase eye hide stores on entry without polluting HiddenDeviceIds");
                scPref.HiddenDeviceIds.Add(usbEntry.Id);
                DeviceSettings.SaveBindings(scPath,scPref);
                var scLoaded=DeviceSettings.LoadBindings(scPath);
                Check(scLoaded.ShowcaseDevices.Count==2&&!scLoaded.HiddenDeviceIds.Contains(usbEntry.Id),"showcase roundtrip saves entries and strips showcase keys from HiddenDeviceIds");
                var scClone=scLoaded.Clone();scClone.ShowcaseDevices[0].Name="Modified";
                Check(scLoaded.ShowcaseDevices[0].Name=="INFI75-1.1","Clone deep-copies ShowcaseDevices");
                // Malformed non-array ShowcaseDevices node must not discard other settings
                File.WriteAllText(scPath,"{\"SchemaVersion\":1,\"MouseAlias\":\"KeepMe\",\"ShowcaseDevices\":\"oops\"}");
                var scRepaired=DeviceSettings.LoadBindings(scPath);
                Check(scRepaired.MouseAlias=="KeepMe"&&scRepaired.ShowcaseDevices.Count==0,"malformed ShowcaseDevices XML node is safely dropped without discarding settings");
                // Cap at 48, reject invalid prefix & duplicate IDs
                var capPref=new AudioBindings();
                capPref.ShowcaseDevices.Add(new ShowcaseDeviceEntry {Id="not-showcase:1",Name="BadPrefix"});
                for(int i=0;i<52;i++)capPref.ShowcaseDevices.Add(new ShowcaseDeviceEntry {Id="showcase:custom:ITEM"+i.ToString("D4"),Name="Item "+i});
                capPref.ShowcaseDevices.Add(new ShowcaseDeviceEntry {Id="showcase:custom:ITEM0000",Name="Duplicate"});
                DeviceSettings.SaveBindings(scPath,capPref);
                var capLoaded=DeviceSettings.LoadBindings(scPath);
                Check(capLoaded.ShowcaseDevices.Count==48&&capLoaded.ShowcaseDevices[0].Id=="showcase:custom:ITEM0000","Validate enforces showcase: prefix, dedup, and 48-card cap");
                Check(DeviceSettings.RemoveShowcaseDevice(capLoaded,"showcase:custom:ITEM0000")&&DeviceSettings.FindShowcaseDevice(capLoaded,"showcase:custom:ITEM0000")==null,"RemoveShowcaseDevice removes entry cleanly");

                // Phase 1: 9 new showcase hardware/desk categories & deterministic hardware showcase key persistence
                string[] newKinds=new[]{"monitor","gpu","cpu","pc_case","mousepad","lightbar","dock","audio_interface","chair"};
                var hwPref=new AudioBindings();
                string hwKeyA=DeviceSettings.BuildHardwareShowcaseKey("gpu","NVIDIA GeForce RTX 4090");
                string hwKeyB=DeviceSettings.BuildHardwareShowcaseKey("gpu","nvidia geforce rtx 4090");
                Check(hwKeyA==hwKeyB&&AudioBindings.IsShowcaseDeviceKey(hwKeyA)&&hwKeyA.StartsWith("showcase:hw:gpu:",StringComparison.Ordinal),"BuildHardwareShowcaseKey is deterministic and valid");
                for(int ki=0;ki<newKinds.Length;ki++) {
                    DeviceSettings.UpsertShowcaseDevice(hwPref,new ShowcaseDeviceEntry {
                        Id=DeviceSettings.BuildHardwareShowcaseKey(newKinds[ki],"sample-"+ki),
                        Name="Sample "+newKinds[ki],
                        Kind=newKinds[ki],
                        Subtitle="测试副标题",
                        SpecsText="测试规格",
                        AudioRole="none",
                        ShowInTrayPanel=false
                    },true);
                }
                DeviceSettings.SaveBindings(scPath,hwPref);
                var hwLoaded=DeviceSettings.LoadBindings(scPath);
                Check(hwLoaded.ShowcaseDevices.Count==newKinds.Length,"all 9 new showcase kinds persist count");
                for(int ki=0;ki<newKinds.Length;ki++) {
                    Check(hwLoaded.ShowcaseDevices[ki].Kind==newKinds[ki],"showcase kind roundtrips: "+newKinds[ki]);
                }

                // Order 80/81/82: WebhookAlert, SceneAutomation, and PopupDeviceVisualMode
                var proCfg=new AudioBindings();
                Check(proCfg.PopupDeviceVisualMode=="photo","PopupDeviceVisualMode defaults to photo");
                proCfg.PopupDeviceVisualMode="photo_everywhere";
                proCfg.WebhookAlert=new WebhookAlertSettings {
                    Enabled=true,
                    Template="feishu",
                    Url="https://open.feishu.cn/open-apis/bot/v2/hook/test-1234",
                    NotifyLow=true,
                    NotifyCritical=true,
                    NotifyFullCharge=false,
                    NotifyCharging=true
                };
                proCfg.TaskbarOverlay=new TaskbarOverlaySettings { Enabled=true, PreferDevicePhoto=true };
                proCfg.SceneAutomation=new SceneAutomationSettings { Enabled=true, ActiveManualSceneId="gaming" };
                proCfg.SceneAutomation.EnsurePresets();
                DeviceSettings.SaveBindings(scPath,proCfg);
                var proLoaded=DeviceSettings.LoadBindings(scPath);
                Check(proLoaded.PopupDeviceVisualMode=="photo_everywhere","PopupDeviceVisualMode roundtrips");
                Check(proLoaded.TaskbarOverlay!=null&&proLoaded.TaskbarOverlay.PreferDevicePhoto==true,"#3853 TaskbarOverlay.PreferDevicePhoto=true roundtrips");
                Check(proLoaded.WebhookAlert!=null&&proLoaded.WebhookAlert.Enabled&&proLoaded.WebhookAlert.Template=="feishu"&&proLoaded.WebhookAlert.NotifyCharging&&!proLoaded.WebhookAlert.NotifyFullCharge,"WebhookAlert roundtrips");
                Check(proLoaded.SceneAutomation!=null&&proLoaded.SceneAutomation.Enabled&&proLoaded.SceneAutomation.ActiveManualSceneId=="gaming"&&proLoaded.SceneAutomation.Presets.Count==3,"SceneAutomation roundtrips");
                var proClone=proLoaded.Clone();
                proClone.WebhookAlert.Template="bark";
                proClone.SceneAutomation.Presets[0].Name="Mutated";
                proClone.PopupDeviceVisualMode="icon";
                proClone.TaskbarOverlay.PreferDevicePhoto=false;
                Check(proLoaded.WebhookAlert.Template=="feishu"&&proLoaded.SceneAutomation.Presets[0].Name=="游戏模式"&&proLoaded.PopupDeviceVisualMode=="photo_everywhere"&&proLoaded.TaskbarOverlay.PreferDevicePhoto==true,"Clone isolates WebhookAlert, SceneAutomation, PopupDeviceVisualMode, and PreferDevicePhoto");
                proCfg.TaskbarOverlay.PreferDevicePhoto=false;
                DeviceSettings.SaveBindings(scPath,proCfg);
                Check(DeviceSettings.LoadBindings(scPath).TaskbarOverlay.PreferDevicePhoto==false,"#3853 TaskbarOverlay.PreferDevicePhoto=false roundtrips");
                proCfg.TaskbarOverlay.PreferDevicePhoto=null;
                DeviceSettings.SaveBindings(scPath,proCfg);
                Check(DeviceSettings.LoadBindings(scPath).TaskbarOverlay.PreferDevicePhoto==null,"#3853 TaskbarOverlay.PreferDevicePhoto=null roundtrips");
                File.WriteAllText(scPath,"{\"SchemaVersion\":1,\"MouseAlias\":\"Safe\",\"WebhookAlert\":\"bad\",\"SceneAutomation\":123,\"PopupDeviceVisualMode\":\"unknown_mode\"}");
                var proRepaired=DeviceSettings.LoadBindings(scPath);
                Check(proRepaired.MouseAlias=="Safe"&&proRepaired.WebhookAlert!=null&&!proRepaired.WebhookAlert.Enabled&&proRepaired.SceneAutomation!=null&&!proRepaired.SceneAutomation.Enabled&&proRepaired.PopupDeviceVisualMode=="photo","malformed WebhookAlert/SceneAutomation/PopupDeviceVisualMode fall back cleanly");
            }finally{DeviceSettings.UseTransientConfiguration(prevTransient);}

            Console.WriteLine("PASS "+passed+" audio/settings tests; no audio endpoint opened or changed");
            return 0;
        } catch(Exception error){Console.Error.WriteLine(error.ToString());return 1;}
    }
}
