using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class WirelessTests {
    static int checks;
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);checks++;}
    static WirelessDevice Device(string suffix,string kind,int level,bool approximate=false) {
        return new WirelessDevice {Id="device-"+suffix.PadLeft(24,'0'),Name=kind=="keyboard"?"Lofree Hyzen":kind=="headset"?"Razer Headset":"Logitech Mouse",Kind=kind,Percent=level,Fresh=true,Online=true,Provider="fixture",Transport="USB / 2.4G",ConfirmedAtUtc=DateTime.UtcNow.ToString("o"),Approximate=approximate};
    }
    static Bitmap Scene(TrayContext owner,WirelessLayout layout,PanelFeedback feedback,bool dark=false) {
        var image=new Bitmap(layout.Size.Width,layout.Size.Height,PixelFormat.Format32bppPArgb);
        using(var drawing=Graphics.FromImage(image)){drawing.Clear(Color.Transparent);CompactRenderer.PaintWireless(drawing,owner,layout,dark,feedback);}return image;
    }
    static bool Changed(Bitmap left,Bitmap right,RectangleF rect) {
        for(int y=(int)rect.Top;y<Math.Min(left.Height,rect.Bottom);y++)for(int x=(int)rect.Left;x<Math.Min(left.Width,rect.Right);x++)if(left.GetPixel(x,y)!=right.GetPixel(x,y))return true;return false;
    }
    static void GamepadPresentation(TrayContext owner,string output) {
        var previous=DeviceSettings.Current;
        try {
            foreach(string style in new[]{"ocean","native","amber","mist"})foreach(bool dark in new[]{false,true})foreach(bool contrast in new[]{false,true}) {
                var pref=previous.Clone();pref.ThemeStyle=style;DeviceSettings.UseTransientConfiguration(pref);VisualDesign.HighContrastOverride=contrast;
                foreach(string kind in new[]{"gamepad","unknown","info"}) {
                    var device=Device("pad",kind,65);device.Name="Flydigi APEX5";owner.WirelessDevices=new[]{device};
                    var layout=WirelessLayout.Build(owner,0,1000);
                    var icon=Rectangle.Round(VisualDesign.HeaderIconRect(0));
                    using(var card=Scene(owner,layout,new PanelFeedback(),dark))using(var expected=new Bitmap(icon.Width,icon.Height,PixelFormat.Format32bppPArgb)) {
                        using(var g=Graphics.FromImage(expected)) {
                            g.Clear(ThemePalette.Current(dark).Track);g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;g.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                            CompactRenderer.DrawSymbol(g,kind=="gamepad"?"gamepad":(kind=="info"?"info":"power"),new RectangleF(0,0,icon.Width,icon.Height),ThemePalette.Current(dark).Foreground);
                        }
                        using(var actual=card.Clone(icon,PixelFormat.Format32bppPArgb))
                            Check(!Changed(actual,expected,new RectangleF(0,0,icon.Width,icon.Height)),kind+" card uses its symbol and theme foreground in "+style+" / "+dark+" / "+contrast);
                        if(kind=="gamepad")card.Save(Path.Combine(output,"gamepad-"+style+"-"+(dark?"dark":"light")+(contrast?"-contrast":"")+".png"));
                    }
                    Check(GridLayout.KindName(kind)==(kind=="gamepad"?"手柄":"设备"),kind+" kind label");
                }
                using(var pad=new Bitmap(40,40))using(var info=new Bitmap(40,40)) {
                    using(var g=Graphics.FromImage(pad))CompactRenderer.DrawSymbol(g,"gamepad",new RectangleF(0,0,40,40),ThemePalette.Current(dark).Foreground);
                    using(var g=Graphics.FromImage(info))CompactRenderer.DrawSymbol(g,"info",new RectangleF(0,0,40,40),ThemePalette.Current(dark).Foreground);
                    Check(Changed(pad,info,new RectangleF(0,0,40,40)),"gamepad has a distinct silhouette from info");
                }
                foreach(int size in new[]{16,20,24,32})using(var pad=TrayGlyph.RenderDevice(65,false,dark,false,size,"gamepad"))using(var unknown=TrayGlyph.RenderDevice(65,false,dark,false,size,"unknown"))using(var legacy=TrayGlyph.RenderDevice(65,false,dark,false,size,"device")) {
                    Check(Changed(pad,unknown,new RectangleF(0,0,size,size*.62f)),"gamepad tray symbol differs from the generic device at "+size);
                    Check(!Changed(unknown,legacy,new RectangleF(0,0,size,size)),"unknown tray types keep the existing fallback at "+size);
                }
            }
        }finally {VisualDesign.HighContrastOverride=null;DeviceSettings.UseTransientConfiguration(previous);}
    }
    static void UnconfirmedReadings(TrayContext owner,string output,string legacyJson) {
        var previous=DeviceSettings.Current;
        try {
            foreach(int schema in new[]{1,2}){
                string json=legacyJson.Replace("\"schema\":1","\"schema\":"+schema);
                Check(!GenericBatteryWorker.Parse(json).Devices[0].Unconfirmed,"old schema "+schema+" snapshot defaults to confirmed");
                var parsed=GenericBatteryWorker.Parse(json.Replace("\"percent\":42","\"percent\":42,\"unconfirmed\":true")).Devices[0];
                Check(parsed.Unconfirmed&&!parsed.Approximate&&parsed.Percent==42,"schema "+schema+" sanitizer preserves independent unconfirmed evidence");
                string cache=Path.Combine(output,"unconfirmed-cache-"+schema+".json");ReadingCache.SaveWireless(cache,new[]{parsed});
                Check(ReadingCache.LoadWireless(cache)[0].Unconfirmed,"unconfirmed evidence survives the historical cache");
            }
            var device=Device("u","keyboard",10);device.Unconfirmed=true;device.ConnectionState="connected";device.MeasurementState="current";device.Provider="mchose_by_keyboard";
            var value=WirelessLayout.View(device);Check(value.Fresh&&value.Unconfirmed&&!value.Approximate&&value.Tooltip.Contains("10%（待确认）"),"unconfirmed does not fabricate stale or approximate evidence");
            var policy=new LowBatteryPolicy();foreach(int level in new[]{0,10,20,100}){value.Percent=level;Check(!policy.Observe(device.Id,value,true)&&!policy.IsLatched(device.Id),"unconfirmed reading cannot trigger or latch a low battery alert at "+level);}
            policy.Restore(device.Id,true);Check(!policy.Observe(device.Id,value,true)&&policy.IsLatched(device.Id),"unconfirmed readings cannot rearm a prior alert");
            policy=new LowBatteryPolicy();value.Percent=10;value.Unconfirmed=false;Check(policy.Observe(device.Id,value,true),"confirmed low readings still notify");
            policy=new LowBatteryPolicy();value.Approximate=true;Check(policy.Observe(device.Id,value,true),"existing approximate readings still notify");
            owner.WirelessDevices=new[]{device};
            Check(owner.DiagnosticSummary().Contains("10%（待确认）")&&owner.CreateFeedbackReport().FullText.Contains("10%（待确认）"),"local and feedback diagnostics disclose unconfirmed readings");
            device.Percent=100;
            foreach(string fontSize in new[]{"normal","large"})foreach(bool dark in new[]{false,true})foreach(bool contrast in new[]{false,true})foreach(float scale in new[]{1f,1.25f,1.5f,2f}){
                var pref=previous.Clone();pref.FontSize=fontSize;DeviceSettings.UseTransientConfiguration(pref);VisualDesign.HighContrastOverride=contrast;
                device.Unconfirmed=false;var layout=WirelessLayout.Build(owner,0,1000);string deviceKey=device.Key,batteryKey=layout.Cards[0].Battery.Key;
                var size=UiState.ScaleSize(layout.Size,scale);
                using(var before=new Bitmap(size.Width,size.Height))using(var after=new Bitmap(size.Width,size.Height)){
                    using(var g=Graphics.FromImage(before)){g.ScaleTransform(scale,scale);CompactRenderer.PaintWireless(g,owner,layout,dark,new PanelFeedback());}
                    device.Unconfirmed=true;layout=WirelessLayout.Build(owner,0,1000);
                    Check(device.Key!=deviceKey&&layout.Cards[0].Battery.Key!=batteryKey,"unconfirmed evidence invalidates device and battery paint keys");
                    using(var g=Graphics.FromImage(after)){g.ScaleTransform(scale,scale);CompactRenderer.PaintWireless(g,owner,layout,dark,new PanelFeedback());}
                    int left=VisualDesign.LargeFont?194:164,top=VisualDesign.LargeFont?44:38;
                    Check(Changed(before,after,new RectangleF(left*scale,top*scale,(VisualDesign.PanelWidth-left-8)*scale,17*scale)),"card renders a visible unconfirmed marker at "+fontSize+" / "+dark+" / "+contrast+" / "+scale);
                    if(!contrast&&scale==1f)after.Save(Path.Combine(output,"unconfirmed-"+fontSize+"-"+(dark?"dark":"light")+".png"));
                }
                var trayBefore=WirelessLayout.View(device);device.Unconfirmed=false;var trayAfter=WirelessLayout.View(device);
                using(var before=TrayGlyph.Render(trayBefore.Percent,trayBefore.Charging,dark,!trayBefore.Fresh,32,trayBefore.Approximate))using(var after=TrayGlyph.Render(trayAfter.Percent,trayAfter.Charging,dark,!trayAfter.Fresh,32,trayAfter.Approximate))Check(!Changed(before,after,new RectangleF(0,0,32,32)),"tray digits stay unchanged");
            }
        }finally{VisualDesign.HighContrastOverride=null;DeviceSettings.UseTransientConfiguration(previous);}
    }
    // ---- Track A hardening: pure rules behind scene restores, saves, audio mutations and keyboard evidence ----
    static void SceneOwnership() {
        var scene=new ScenePresetRule {Id="focus",Name="Focus",Enabled=true,AutoTrigger=true,ProcessNames="app.exe",RestoreOnExit=true,MuteBatteryPopups=true,HideDesktopOverlays=true};
        var cfg=new SceneAutomationSettings {Enabled=true};cfg.Presets.Add(scene);DateTime t=DateTime.UtcNow;
        var engine=new SceneAutomationEngine();engine.Evaluate(cfg,"app.exe",false,"speaker",1200,t);
        var exit=engine.ForceExit("speaker",1200);
        Check(exit.Changed&&exit.IsRestoring&&exit.TargetAudioOutput==null&&!exit.TargetMouseDpi.HasValue,"a scene without DPI or audio actions restores neither");
        Check(engine.ActiveSceneId==null&&!engine.MuteBatteryPopups&&!engine.HideDesktopOverlays&&!engine.ForceExit(null,null).Changed,"a forced exit clears mute and hide at once, and only once");
        scene.TargetDpi=800;scene.TargetAudioOutput="headset";
        engine.Evaluate(cfg,"app.exe",false,"speaker",1200,t);
        engine.Evaluate(cfg,"other.exe",false,"headset",800,t.AddSeconds(1));
        exit=engine.ForceExit("headset",800);Check(exit.TargetAudioOutput=="speaker"&&exit.TargetMouseDpi==1200,"a forced exit does not wait for the running exit debounce");
        engine.Evaluate(cfg,"app.exe",false,"speaker",1200,t);
        exit=engine.ForceExit("speaker",1600);Check(exit.TargetAudioOutput==null&&!exit.TargetMouseDpi.HasValue,"values the user changed during the scene are kept");
        var record=new SceneDpiRecord {DeviceKey="a",PhysicalId="p",Provider="logitech",Generation=4,OriginalDpi=800,WrittenDpi=1600,WrittenStage=2};
        Check(!record.MayRestore(false,"a","p","logitech",4,1600,2),"an unconfirmed scene write is never undone");record.Confirmed=true;
        Check(record.MayRestore(false,"a","p","logitech",4,1600,2),"the exact unit with the scene value may be restored");
        Check(!record.MayRestore(false,"b","p","logitech",4,1600,2)&&!record.MayRestore(false,"a","q","logitech",4,1600,2)&&!record.MayRestore(true,"a","p","logitech",4,1600,2)&&!record.MayRestore(false,"a","p","razer",4,1600,2),"another device, receiver or reader is never restored");
        Check(!record.MayRestore(false,"a","p","logitech",5,1600,2)&&!record.MayRestore(false,"a","p","logitech",4,1200,2)&&!record.MayRestore(false,"a","p","logitech",4,1600,1),"a new generation, value or slot ends the scene's ownership");
    }
    static void VersionedSaves(string output) {
        int failures=0,saved=0;bool fail=true;string path=Path.Combine(output,"versioned.json");
        var store=new BatteryDailySummaryStore();store.RecordSample("device-000000000000000000000001",80,false,DateTime.UtcNow);
        using(var writer=new SnapshotWriter(delegate(string p,string text){if(fail){Interlocked.Increment(ref failures);throw new IOException("disk full");}})) {
            int version=store.Version;writer.Enqueue(path,store.EncodeJson(),delegate{Interlocked.Increment(ref saved);store.MarkSaved(version);});
            Check(writer.Flush(4000)&&failures==3&&saved==0&&store.IsDirty,"a failed save is never acknowledged and the data stays dirty");
            fail=false;writer.Enqueue(path,store.EncodeJson(),delegate{Interlocked.Increment(ref saved);store.MarkSaved(version);});
            Check(writer.Flush(4000)&&saved==1&&!store.IsDirty,"the dirty flag falls once the text is on disk");
            writer.Enqueue(path,store.EncodeJson(),delegate{Interlocked.Increment(ref saved);});Check(saved==2,"text that is already on disk is acknowledged directly");
            store.RecordSample("device-000000000000000000000001",79,false,DateTime.UtcNow);store.MarkSaved(version);Check(store.IsDirty,"an older version cannot acknowledge newer samples");
            int old=0,latest=0;writer.Enqueue(path,"old",delegate{old++;});writer.Enqueue(path,"new",delegate{latest++;});
            Check(writer.Flush(4000)&&old==0&&latest==1,"only the version that was written is acknowledged");
        }
        var release=new ManualResetEvent(false);var slow=new SnapshotWriter(delegate{release.WaitOne(4000);});
        slow.Enqueue(path,"slow");Check(!slow.Close(150),"closing reports writes that did not finish");release.Set();
    }
    static void SessionTally() {
        var tally=new SessionMutationTally();tally.Record(0,true);Check(tally.Ok&&tally.Succeeded==1,"one changed session is a success");
        tally.Record(unchecked((int)0x88890004),true);tally.Record(unchecked((int)0x80004005),false);Check(tally.Ok&&tally.Vanished==2&&tally.Found==3,"sessions that ended on their own are not failures");
        tally.Record(unchecked((int)0x80070005),true);Check(!tally.Ok&&tally.Failed==1&&tally.Describe()==SessionMutationTally.PartialText(1,1),"one refused session makes the result a partial failure");
        var refused=new SessionMutationTally();refused.Record(unchecked((int)0x80070005),true);Check(!refused.Ok&&refused.Describe().Contains("80070005"),"a full refusal names its reason");
        Check(new SessionMutationTally().Ok&&!new SessionMutationTally {Error="list"}.Ok,"an empty list is fine, an unreadable one is not");
    }
    static void KeyboardEvidence(TrayContext owner) {
        foreach(string path in new[]{@"\\?\ACPI#PNP0303#4&1",@"\??\ACPI#PNP0303#4&1",@"\\?\HID#ConvertedDevice&Col01#5&1",@"\\?\HID#INTC816&Col01#3&1",@"\\?\ROOT#RDP_KBD#0000"})Check(MouseActivityNative.IsUnrelatedKeyboardPath(path),"built-in or virtual keyboard: "+path);
        foreach(string path in new[]{@"\\?\HID#VID_3151&PID_4011&MI_00#7&1",@"\\?\HID#{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&02046d#8&1",@"\\?\HID#{00001124-0000-1000-8000-00805f9b34fb}_VID&0002046d#8&1",null})Check(!MouseActivityNative.IsUnrelatedKeyboardPath(path),"possible wireless keyboard: "+path);
        var before=owner.WirelessDevices;
        try {
            string own="device-0000000000000000000000c1",other="device-0000000000000000000000c2";
            var keyboard=Device("k1","keyboard",60);keyboard.PhysicalId=own;owner.WirelessDevices=new[]{keyboard};
            var foreign=new MouseActivitySource(other,false,0x17EF,0x6099,"keyboard");
            Check(owner.MayStandInForKeyboard(foreign,keyboard),"an unidentified single keyboard keeps the compatibility path");
            keyboard.VendorId=0x3151;keyboard.ProductId=0x4011;
            Check(!owner.MayStandInForKeyboard(foreign,keyboard)&&owner.MayStandInForKeyboard(new MouseActivitySource(other,false,0x3151,0x4011,"keyboard"),keyboard),"another vendor's keyboard cannot keep it alive");
            owner.HandleMouseActivity(foreign);
            Check(owner.LastActiveInputUtc(own,"keyboard")==DateTime.MinValue&&(DateTime)typeof(TrayContext).GetField("lastAnyKeyboardInputUtc",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(owner)==DateTime.MinValue,"unrelated typing leaves the wireless keyboard idle");
            keyboard.VendorId=null;keyboard.ProductId=null;owner.HandleMouseActivity(new MouseActivitySource(own,false,0x3151,0x4011,"keyboard"));
            Check(!owner.MayStandInForKeyboard(foreign,keyboard),"once the keyboard's own source is known, nothing stands in for it");
        } finally {owner.WirelessDevices=before;}
    }
    static void ChargeWordingAndSampler() {
        Check(WebhookNotifier.FullChargeText("M",true).Contains("拔线")&&!WebhookNotifier.FullChargeText("M",false).Contains("拔线"),"only a cable is unplugged after a full charge");
        Check(WebhookNotifier.ChargeGuardText("M",80,true).Contains("80%")&&WebhookNotifier.ChargeGuardText("M",80,true).Contains("拔线")&&!WebhookNotifier.ChargeGuardText("M",80,false).Contains("拔线"),"the charge guard follows the same rule");
        DateTime now=DateTime.UtcNow;
        Check(SystemMonitorSampler.InitDue(DateTime.MinValue,now)&&!SystemMonitorSampler.InitDue(now.AddSeconds(20),now)&&SystemMonitorSampler.InitDue(now,now)&&SystemMonitorSampler.InitDue(now.AddHours(1),now),"counter opening backs off after a failure and survives a clock change");
    }
    [STAThread] static int Main(string[] args) {
        if(args.Length>0&&args[0]=="-I") {
            string line;while((line=Console.ReadLine())!=null){if(line.Contains("exit"))break;Console.WriteLine("{\"schema\":1,\"devices\":[],\"nativeMousePresent\":false,\"providerCount\":26}");Console.Out.Flush();}return 0;
        }
        var current=typeof(DeviceSettings).GetField("current",BindingFlags.Static|BindingFlags.NonPublic);object previous=current.GetValue(null);TrayContext owner=null;
        try {
            NativeDisplay.EnableDpiAwareness();Application.EnableVisualStyles();current.SetValue(null,new AudioBindings {PanelLayout="bar",VolumeCollapsed=false});
            string output=Path.Combine(Path.GetFullPath(args[0]),"wireless-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(output);
            SceneOwnership();VersionedSaves(output);SessionTally();ChargeWordingAndSampler();
            Check(GenericBatteryWorker.Parse("{broken").Error!=null,"invalid worker output cannot replace verified data");
            string json="{\"schema\":1,\"devices\":[{\"id\":\"device-000000000000000000000001\",\"name\":\"Keyboard\\nInjected\",\"kind\":\"keyboard\",\"percent\":42,\"online\":true,\"fresh\":true,\"confirmedAtUtc\":\""+DateTime.UtcNow.ToString("o")+"\"}]}";
            var snapshot=GenericBatteryWorker.Parse(json);Check(snapshot.Devices.Length==1&&snapshot.Devices[0].Percent==42&&snapshot.Devices[0].Fresh,"valid integer battery reports are accepted");
            Check(!snapshot.Devices[0].Name.Contains("\n"),"untrusted device names do not inject controls");
            {
                // T61: the native A9 Air+ receiver card absorbs its own cable connection.
                Func<int,int,WirelessDevice> wired=delegate(int twinVid,int twinPid){return new WirelessDevice {Id="w-"+twinPid.ToString("X4"),Kind="mouse",VendorId=twinVid,ProductId=twinPid};};
                var twin=wired(0x373B,0x1293);
                Check(WirelessLayout.WiredTwin(new[]{wired(0x3554,0xF503),twin})==twin,"the native mouse's exact cable identity is its twin");
                Check(WirelessLayout.WiredTwin(new[]{twin,wired(0x373B,0x1293)})==null,"two cables of the same model are never folded");
                Check(WirelessLayout.WiredTwin(new[]{wired(0x373B,0x1278),wired(0x3554,0x1293)})==null,"other identities are not twins");
                var receiverStale=new BatteryView {Name="ATK A9 Air+",Percent=35,Fresh=false};
                var receiverNow=new BatteryView {Name="ATK A9 Air+",Percent=36,Fresh=true};
                var charging=new BatteryView {Name="ATK A9 Air",Percent=60,Fresh=true,Charging=true};
                var cableIdle=new BatteryView {Name="ATK A9 Air",Percent=58,Fresh=true};
                BatteryView merged;
                Check(WirelessLayout.FoldTwin(receiverStale,charging,out merged)&&merged.Name=="ATK A9 Air+"&&merged.Percent==60&&merged.Charging&&merged.Fresh,"stale receiver card shows the charging cable reading under the native name");
                Check(WirelessLayout.FoldTwin(receiverNow,charging,out merged)&&merged.Percent==60&&merged.Charging,"a charging cable wins over a fresh receiver reading");
                Check(!WirelessLayout.FoldTwin(receiverNow,cableIdle,out merged)&&merged==receiverNow,"two fresh, not charging readings stay two cards");
                var cableStale=new BatteryView {Name="ATK A9 Air",Percent=60,Fresh=false};
                Check(WirelessLayout.FoldTwin(receiverNow,cableStale,out merged)&&merged==receiverNow,"after unplugging, the receiver reading is shown and the stale cable card stays folded");
            }
            var sameModelA=Device("a","keyboard",42);var sameModelB=Device("b","keyboard",42);
            Check(!sameModelA.SameCacheIdentity(sameModelB),"same-model history cannot migrate between different physical identities");
            Check(sameModelA.SameCacheIdentity(Device("a","keyboard",42)),"exact device/provider/type identity can retain history");
            Check(GenericBatteryWorker.Parse(json.Replace("\"percent\":42","\"percent\":200")).Devices[0].Percent==null,"invalid levels are not clamped into fake percentages");
            var cache=Path.Combine(output,"wireless-cache.json");ReadingCache.SaveWireless(cache,snapshot.Devices);var restored=ReadingCache.LoadWireless(cache);
            Check(restored.Length==1&&restored[0].Percent==42&&!restored[0].Fresh&&!restored[0].Online,"disk cache cannot claim a connected device");
            owner=new TrayContext(false,delegate(bool include){return new MouseSnapshot();},delegate(int stage){return null;});
            owner.NativeMousePresent=false;owner.GenericReady=true;KeyboardEvidence(owner);GamepadPresentation(owner,output);UnconfirmedReadings(owner,output,json);
            owner.NativeMousePresent=false;owner.GenericReady=true;owner.WirelessDevices=new[]{Device("1","mouse",75),Device("2","keyboard",42,true),Device("3","headset",19)};
            var navigation=new PopupNavigation();var layout=WirelessLayout.Build(owner,0,500);
            Check(layout.Cards.Count==3&&layout.Size==new Size(260,296),"three generic cards retain their compact geometry above one shared volume row and footer card");
            Check(layout.All.TrueForAll(delegate(WirelessCard c){return c.Name!="ATK A9 Air+";}),"another PC does not get a phantom ATK card");
            Check(layout.Cards[1].Kind=="keyboard"&&layout.Cards[1].Battery.Approximate,"keyboard and coarse-level capabilities reach the UI");
            var controls=PopupPages.Build(owner,navigation,false,layout);bool disjoint=true;for(int a=0;a<controls.Count;a++)for(int b=a+1;b<controls.Count;b++)disjoint&=!controls[a].Rect.IntersectsWith(controls[b].Rect);Check(disjoint,"dynamic card hit areas do not overlap");
            foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f})foreach(bool dark in new[]{false,true})foreach(bool contrast in new[]{false,true}) {
                VisualDesign.HighContrastOverride=contrast;
                var size=UiState.ScaleSize(layout.Size,scale);using(var bitmap=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppPArgb))using(var graphics=Graphics.FromImage(bitmap)) {
                    graphics.Clear(Color.Transparent);graphics.ScaleTransform(scale,scale);CompactRenderer.PaintWireless(graphics,owner,layout,dark,new PanelFeedback());
                    float gapY=layout.Cards[0].Top+layout.Cards[0].Height+VisualDesign.CardGap/2f;Check(bitmap.GetPixel((int)(130*scale),(int)(gapY*scale)).A==0,"wireless cards retain their transparent gap at "+scale);
                    bitmap.Save(Path.Combine(output,"three-cards-"+(contrast?"contrast-":"")+(dark?"dark-":"light-")+scale.ToString(System.Globalization.CultureInfo.InvariantCulture)+".png"));
                }
            }
            VisualDesign.HighContrastOverride=null;
            var system=Device("4","keyboard",70);system.SourceQuality="system_property";system.QueriedAtUtc=DateTime.UtcNow.ToString("o");
            var systemView=WirelessLayout.View(system);
            // #3953: a silent cached charging device (e.g. switched off on dock) must NOT be
            // artificially kept Fresh=true, Charging=false by activity from another mouse.
            {
                DateTime nowUtc=new DateTime(2026,12,23,16,0,0,DateTimeKind.Utc);
                var dockMouse=new WirelessDevice {
                    Id="rapoo-vt3s-dock",Name="Rapoo VT3S PRO V2",Kind="mouse",Provider="rapoo",
                    Percent=1,Online=true,Fresh=false,Charging=true,MeasurementState="cached",
                    ConnectionState="connected",
                    ConfirmedAtUtc=nowUtc.AddMinutes(-5).ToString("o"),
                    ChargingCheckedAtUtc=nowUtc.AddMinutes(-5).ToString("o")
                };
                var dockView=WirelessLayout.View(dockMouse,nowUtc,true,nowUtc.AddSeconds(-5));
                Check(!dockView.Fresh&&!dockView.Charging,"#3953 stale cached charging mouse stays non-fresh despite other mouse activity");
                var notifier=new BatteryNotifier(new LowBatteryPolicy());
                var batch=new BatteryAlertBatch();
                var sev=notifier.ObserveDevice(dockMouse.Id,dockMouse.Id,dockMouse.Name,dockView,true,new AudioBindings {LowBatteryNotifications=true,CriticalBatteryNotifications=true,CriticalThreshold=10,WarningThreshold=20},null,nowUtc,batch,"mouse","rapoo");
                Check(sev==BatteryAlertSeverity.None&&batch.CriticalMessages.Count==0&&batch.WarningMessages.Count==0,"#3953 stale cached charging mouse never fires critical/low battery alert");

                var liveMouse=new WirelessDevice {
                    Id="active-discharging",Name="Active Mouse",Kind="mouse",Provider="rapoo",
                    Percent=50,Online=true,Fresh=false,Charging=false,MeasurementState="cached",
                    ConnectionState="connected",
                    ConfirmedAtUtc=nowUtc.AddMinutes(-5).ToString("o")
                };
                var liveView=WirelessLayout.View(liveMouse,nowUtc,true,nowUtc.AddSeconds(-5));
                Check(liveView.Fresh&&!liveView.Charging,"normal discharging mouse still holds fresh on active input");
            }
            Check(systemView.Fresh&&systemView.SystemProvided&&systemView.Tooltip.Contains("系统提供")&&WirelessLayout.Subtitle(system,systemView).Contains("最近查询")&&!new LowBatteryPolicy().Observe("bt",new BatteryView {Percent=10,Fresh=true,SystemProvided=true},true),"connected Windows-provided Bluetooth battery renders colored while preserving system attribution and suppressing OS-cached low-battery alerts");
            system.Online=false;Check(!WirelessLayout.View(system).Fresh&&WirelessLayout.View(system).SystemProvided,"disconnected Windows-provided battery turns gray immediately");
            system.Online=true;system.MeasurementState="cached";Check(!WirelessLayout.View(system).Fresh,"cached miss-grace Bluetooth reading does not claim live color");
            system.MeasurementState="current";
            var savedCfg=DeviceSettings.Current;
            try{
                DeviceSettings.UseTransientConfiguration(new AudioBindings {BackgroundSeconds=60});Check(UiState.FreshWindowSeconds()==150.0,"60s background interval uses 150s freshness window");
                DeviceSettings.UseTransientConfiguration(new AudioBindings {BackgroundSeconds=120});Check(UiState.FreshWindowSeconds()==270.0,"120s background interval scales freshness window to 270s");
                DeviceSettings.UseTransientConfiguration(new AudioBindings {BackgroundSeconds=300});Check(UiState.FreshWindowSeconds()==675.0,"300s background interval scales freshness window to 675s");
            }finally{DeviceSettings.UseTransientConfiguration(savedCfg);}
            system.Charging=true;system.ChargingCheckedAtUtc=DateTime.UtcNow.AddMinutes(-4).ToString("o");
            Check(!WirelessLayout.View(system).Charging,"expired charging evidence cannot revive on a system property query");
            var stale=Device("5","keyboard",33);stale.Fresh=false;stale.ConfirmedAtUtc=null;
            Check(WirelessLayout.View(stale).Tooltip.Contains("时间未知"),"history without an original timestamp does not invent a confirmation time");
            stale.ConnectionState="unconfirmed";Check(WirelessLayout.Subtitle(stale,WirelessLayout.View(stale))=="连接待确认","cached presence does not claim a confirmed wireless link");
            var gpUnconfirmed=new WirelessDevice {Id="gp-unconfirmed",Name="Xbox Pad",Kind="gamepad",Transport="2.4G",Percent=67,Fresh=false,Online=false,ConnectionState="unconfirmed",ConfirmedAtUtc=DateTime.UtcNow.ToString("o")};
            var gpView=WirelessLayout.View(gpUnconfirmed,DateTime.UtcNow,true,DateTime.UtcNow);
            Check(!gpView.Fresh&&WirelessLayout.Subtitle(gpUnconfirmed,gpView)=="连接待确认","unconfirmed gamepad does not stay fresh from passive window and shows 连接待确认");
            stale.RefreshScope="provider";Check(WirelessLayout.RefreshText(stale).Contains("同组"),"provider-wide refresh scope is disclosed");
            var many=new List<WirelessDevice>();for(int i=1;i<=9;i++)many.Add(Device(i.ToString(),"keyboard",60));owner.WirelessDevices=many.ToArray();layout=WirelessLayout.Build(owner,0,260);
            Check(layout.Paged&&layout.Size.Height<=260,"many devices fit inside a bounded popup");
            controls=PopupPages.Build(owner,navigation,false,layout);
            using(var baseline=Scene(owner,layout,new PanelFeedback()))foreach(int id in new[]{0,1,903}) {
                var control=controls.Find(delegate(PopupControl c){return c.Id==id;});
                using(var hover=Scene(owner,layout,new PanelFeedback {HoverAction=id}))Check(Changed(baseline,hover,control.Rect),"footer hover is visible for action "+id);
                using(var pressed=Scene(owner,layout,new PanelFeedback {PressedAction=id}))Check(Changed(baseline,pressed,control.Rect),"footer pressed feedback is visible for action "+id);
                using(var focus=Scene(owner,layout,new PanelFeedback {KeyboardFocus=id}))Check(Changed(baseline,focus,control.Rect),"footer keyboard focus is visible for action "+id);
            }
            var oldTarget=controls.Find(delegate(PopupControl c){return c.Id==2001;});string identity=oldTarget.StableKey;
            var reordered=(WirelessDevice[])owner.WirelessDevices.Clone();var firstDevice=reordered[0];reordered[0]=reordered[1];reordered[1]=firstDevice;owner.WirelessDevices=reordered;
            var moved=PopupPages.Build(owner,navigation,false,WirelessLayout.Build(owner,0,260));var same=PopupPages.FindStable(moved,identity);
            Check(same!=null&&same.Id!=oldTarget.Id&&PopupPages.SameAction(oldTarget,same),"device insertion or reorder preserves the original action target");
            Check(!PopupPages.SameAction(oldTarget,moved.Find(delegate(PopupControl c){return c.Id==oldTarget.Id;})),"an old numeric slot cannot transfer an action to a different device");
            Check(PopupPages.ReconcileFocus(moved,identity,controls.IndexOf(oldTarget))==same,"keyboard focus follows stable device identity");
            navigation.Go(PopupPage.More,oldTarget.Id,identity);navigation.Back();
            Check(navigation.ReturnedFocusKey==identity&&PopupPages.FindStable(moved,navigation.ReturnedFocusKey)==same,"return navigation preserves the original device across hotplug");
            moved.Remove(same);Check(PopupPages.FindStable(moved,identity)==null&&PopupPages.ReconcileFocus(moved,identity,moved.Count-1)!=null,"removed focus falls back to a remaining enabled target");
            var next=WirelessLayout.Build(owner,layout.End,260);Check(next.Start==layout.End&&next.Cards.Count>0,"the next page exposes additional devices");
            AccessibilityChecks();
            owner.WirelessDevices=new WirelessDevice[0];layout=WirelessLayout.Build(owner,0,260);Check(layout.All.Count==1&&layout.All[0].Id=="empty"&&layout.All[0].Name=="无线设备","empty discovery is honest and brand-neutral");
            owner.GenericHealthSummary="部分读取暂不可用（1项）";owner.GenericFailureCount=1;layout=WirelessLayout.Build(owner,0,260);
            Check(layout.All[0].Subtitle=="点这里查看原因"&&owner.GenericFailureCount==1&&owner.GenericHealthSummary=="部分读取暂不可用（1项）","empty partial failure offers help without changing reader health evidence");
            owner.GenericHealthSummary=null;owner.GenericFailureCount=0;owner.WirelessDevices=new[]{system};
            using(var cc=new ControlCenterForm(owner,ControlCenterPage.Devices,null,null)){
                var items=cc.BuildDeviceItems();
                var sysItem=items.Find(delegate(ControlCenterDeviceItem it){return it.Key==system.Id;});
                Check(sysItem!=null&&sysItem.VerificationText.Contains("C 级"),"a protocol-backed device is not presented as a locally verified model");
            }
            owner.WirelessDevices=new WirelessDevice[0];
            string fake=Path.Combine(output,"worker with spaces");Directory.CreateDirectory(Path.Combine(fake,"runtime"));File.Copy(Assembly.GetExecutingAssembly().Location,Path.Combine(fake,"runtime","python.exe"));File.WriteAllText(Path.Combine(fake,"server.py"),"# fake worker");
            int pid;
            using(var worker=new GenericBatteryWorker(fake)) {
                Check(worker.Available,"a complete portable worker is detected without consulting PATH");var value=worker.Poll();Check(value.Error==null&&value.ProviderCount==26,"local pipe IPC works from a path containing spaces");
                var process=(Process)typeof(GenericBatteryWorker).GetField("process",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(worker);pid=process.Id;
            }
            bool exited=false;for(int i=0;i<30&&!exited;i++){try{using(var process=Process.GetProcessById(pid))exited=process.HasExited;}catch(ArgumentException){exited=true;}if(!exited)Thread.Sleep(20);}
            Check(exited,"closing the widget worker leaves no background process");
            ShutdownChecks(fake);
            GenericBatteryPumpAndStartLifecycleChecks(fake);
            WirelessStatusAndDiagnosticsSync();
            DeviceMergeHelperGuards();
            WirelessLayoutGuards();
            Console.WriteLine("PASS "+checks+" universal battery checks; hardware access replaced with fixtures");Console.WriteLine("Universal UI previews: "+output);return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally{VisualDesign.HighContrastOverride=null;if(owner!=null)owner.ExitThread();current.SetValue(null,previous);}
    }
    static void ShutdownChecks(string fakeWorkerRoot) {
        bool osShuttingDown=true;
        using(var worker=new GenericBatteryWorker(fakeWorkerRoot,false,5000,null,null,0,delegate{return osShuttingDown;})) {
            var snap=worker.Poll(true);
            Check(!String.IsNullOrEmpty(snap.Error),"worker poll refuses to start during OS shutdown");
            var proc=(Process)typeof(GenericBatteryWorker).GetField("process",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(worker);
            Check(proc==null,"no python child process is spawned while OS is shutting down");
        }
        osShuttingDown=false;
        int stopPid;
        using(var worker=new GenericBatteryWorker(fakeWorkerRoot,false,5000,null,null,0,delegate{return osShuttingDown;})) {
            var ok=worker.Poll(true);
            Check(ok.Error==null,"worker polls normally before shutdown");
            var proc=(Process)typeof(GenericBatteryWorker).GetField("process",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(worker);
            Check(proc!=null&&!proc.HasExited,"worker child process runs before shutdown");
            stopPid=proc.Id;
            worker.BeginShutdown();
            var after=worker.Poll(true);
            Check(!String.IsNullOrEmpty(after.Error),"worker refuses to respawn after BeginShutdown");
            var procAfter=(Process)typeof(GenericBatteryWorker).GetField("process",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(worker);
            Check(procAfter==null,"no new python process spawned after BeginShutdown");
            worker.CancelShutdown();
            var resumed=worker.Poll(true);
            Check(resumed.Error==null,"cancelling shutdown allows worker polling to resume");
        }
        bool stopped=false;for(int i=0;i<30&&!stopped;i++){try{using(var p=Process.GetProcessById(stopPid))stopped=p.HasExited;}catch(ArgumentException){stopped=true;}if(!stopped)Thread.Sleep(20);}
        Check(stopped,"BeginShutdown terminates the existing python child process");
        using(var audio=new AudioBrokerClient(Assembly.GetExecutingAssembly().Location,2000,delegate{return true;})) {
            var reading=audio.Query(new AudioCommand {Operation="read"});
            Check(!String.IsNullOrEmpty(reading.Error),"audio broker refuses to spawn during OS shutdown");
            var proc=(Process)typeof(AudioBrokerClient).GetField("process",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(audio);
            Check(proc==null,"no audio broker child process spawned while OS is shutting down");
        }
        int endingCount=0;bool? endSessionArg=null;
        using(var win=new DeviceEventsWindow(delegate{},null,null,null,delegate{endingCount++;},delegate(bool ending){endSessionArg=ending;})) {
            var wndProc=typeof(DeviceEventsWindow).GetMethod("WndProc",BindingFlags.Instance|BindingFlags.NonPublic);
            var qMsg=Message.Create(win.Handle,0x0011,IntPtr.Zero,IntPtr.Zero);
            object[] qArgs=new object[]{qMsg};wndProc.Invoke(win,qArgs);
            qMsg=(Message)qArgs[0];
            Check(endingCount==1&&qMsg.Result==new IntPtr(1),"WM_QUERYENDSESSION invokes sessionEnding and allows shutdown");
            var eMsg=Message.Create(win.Handle,0x0016,IntPtr.Zero,IntPtr.Zero);
            object[] eArgs=new object[]{eMsg};wndProc.Invoke(win,eArgs);
            Check(endSessionArg.HasValue&&!endSessionArg.Value,"WM_ENDSESSION(0) reports cancelled shutdown");
            var eMsg2=Message.Create(win.Handle,0x0016,new IntPtr(1),IntPtr.Zero);
            object[] eArgs2=new object[]{eMsg2};wndProc.Invoke(win,eArgs2);
            Check(endSessionArg.HasValue&&endSessionArg.Value,"WM_ENDSESSION(1) reports confirmed shutdown");
        }
    }
    static void AccessibilityChecks() {
        using(var host=new Form {Location=new Point(42,57),ClientSize=new Size(520,300),AccessibleName="设备电量"}) {
            var handle=host.Handle;int invoked=0,focus=10,volume=-1;
            var button=new PopupControl {Id=10,DeviceKey="device-a",ActionKey="refresh",Text="同步键盘",Rect=new RectangleF(10,20,100,30),Busy=true};
            var toggle=new PopupControl {Id=20,Text="Windows麦克风静音",Toggle=true,Checked=true,Rect=new RectangleF(10,55,100,30)};
            var slider=new PopupControl {Id=240,Text="系统输出音量",Slider=true,Value="40%",Rect=new RectangleF(10,90,200,50)};
            var information=new PopupControl {Id=-1,Text="最近确认",Value="12:30",Information=true,Rect=new RectangleF(10,145,200,30)};
            var rows=new List<PopupControl> {button,toggle,slider,information};
            var tree=new PopupAccessibility(host,delegate{return rows;},delegate{return focus;},delegate(PopupControl row){invoked=row.Id;},delegate{return 1.75f;},delegate(PopupControl row){focus=row.Id;},delegate(PopupControl row,int value){volume=value;});
            var accessible=tree.GetChild(0);
            Check(tree.GetChildCount()==rows.Count&&accessible.Role==AccessibleRole.PushButton,"accessibility exposes the same control list used for hit testing");
            var expected=host.RectangleToScreen(Rectangle.FromLTRB(17,35,193,88));
            Check(accessible.Bounds==expected&&tree.HitTest(expected.X+2,expected.Y+2)==accessible,"accessible bounds use actual screen coordinates at fractional scale");
            Check((accessible.State&AccessibleStates.Busy)!=0&&(accessible.State&AccessibleStates.Focused)!=0,"assistive clients receive busy and focused states");
            Check(tree.GetChild(1).Role==AccessibleRole.CheckButton&&(tree.GetChild(1).State&AccessibleStates.Checked)!=0&&tree.GetChild(1).Value=="开启","toggle state and value are available without relying on color");
            tree.GetChild(2).Value="65%";Check(volume==65&&tree.GetChild(2).Role==AccessibleRole.Slider,"accessible slider accepts bounded percentages");
            tree.GetChild(2).Value="101";Check(volume==65,"invalid accessible slider writes are ignored");
            tree.GetChild(3).DoDefaultAction();Check(invoked==0&&(tree.GetChild(3).State&AccessibleStates.ReadOnly)!=0,"informational rows never invoke an operation");
            rows[0]=new PopupControl {Id=55,DeviceKey="device-b",ActionKey="refresh",Text="另一台键盘"};accessible.DoDefaultAction();Check(invoked==0&&(accessible.State&AccessibleStates.Unavailable)!=0,"removed accessible targets cannot operate a new device in the same slot");
            rows.Add(new PopupControl {Id=77,DeviceKey="device-a",ActionKey="refresh",Text="同步键盘"});accessible.DoDefaultAction();Check(invoked==77,"accessible actions resolve the same stable device after a reorder");
            tree.GetChild(1).Select(AccessibleSelection.TakeFocus);Check(focus==20,"accessible focus requests select their visual control");
            rows[1].Enabled=false;tree.GetChild(1).DoDefaultAction();Check(invoked==77&&(tree.GetChild(1).State&AccessibleStates.Unavailable)!=0,"disabled controls reject accessible actions");
        }
    }
    static void WirelessStatusAndDiagnosticsSync() {
        var apply=typeof(TrayContext).GetMethod("ApplyWirelessRead",BindingFlags.Instance|BindingFlags.NonPublic);
        using(var ctx=new TrayContext(false,delegate(bool include){return new MouseSnapshot();},delegate(int stage){return null;})) {
            ctx.NativeMousePresent=false;
            var mouse=Device("m1","mouse",71);mouse.Charging=false;mouse.ConnectionState="connected";mouse.MeasurementState="current";
            var headset=Device("h1","headset",84);headset.ConnectionState="connected";headset.MeasurementState="current";
            apply.Invoke(ctx,new object[]{new WirelessSnapshot {Devices=new[]{mouse,headset},NativeMousePresent=false,Complete=true},true,false});
            string status=ctx.BuildStatusJson();
            Check(status.Contains("\"liveVerified\":true")&&status.Contains("\"percent\":71")&&status.Contains("\"charging\":false"),"status.json reflects active wireless battery when native mouse is absent");
            Check(status.Contains("\"completedReads\":1")&&status.Contains("\"detail\":\"\"")&&!status.Contains("Not yet read"),"status.json clears Not yet read and increments completedReads after wireless sync");
            Check(status.Contains("\"headset\":{\"receiverPresent\":true,\"connectionVerified\":true,\"connected\":true,\"percent\":84,\"detail\":\"\"}"),"status.json reflects connected wireless headset");
            Check(!status.Contains("Logitech Mouse")&&!status.Contains("Razer Headset"),"status.json does not leak wireless device names");
            string summary=ctx.DiagnosticSummary();
            Check(summary.Contains("鼠标：Logitech Mouse 71%")&&summary.Contains("耳机无线：已确认连接")&&!summary.Contains("鼠标读取：Not yet read"),"DiagnosticSummary reflects wireless mouse and connected headset without Not yet read");
            using(var cc=new ControlCenterForm(ctx,ControlCenterPage.Diagnostics,null,null)){
                Check(cc.CurrentPage==ControlCenterPage.Diagnostics,"Control Center diagnostics opens cleanly for wireless devices");
            }
        }
    }
    static void DeviceMergeHelperGuards() {
        var pref=new AudioBindings();
        pref.ManualMergedPairs.Add(new DeviceMergePair {PrimaryId="dev-self",SecondaryId="dev-self"});
        pref.ManualMergedPairs.Add(new DeviceMergePair {PrimaryId="dev-empty",SecondaryId=""});
        bool isPrimary;
        Check(DeviceMergeHelper.FindPairFor(pref,"dev-self",out isPrimary)==null&&DeviceMergeHelper.PartnerId(pref,"dev-self")==null,"FindPairFor ignores malformed self-loop pair");
        Check(DeviceMergeHelper.FindPairFor(pref,"dev-empty",out isPrimary)==null,"FindPairFor ignores malformed empty-endpoint pair");

        Check(DeviceMergeHelper.MergeDevices(pref,"dev-a","dev-b","Mouse\r\nBad","BT\tName"),"MergeDevices sanitizes control characters in stored names");
        var merged=DeviceMergeHelper.FindPairFor(pref,"dev-a",out isPrimary);
        Check(merged!=null&&merged.PrimaryName=="MouseBad"&&merged.SecondaryName=="BTName","stored merge names strip control characters");

        DeviceMergeHelper.DismissPrompt(pref,"mouse:bad\nkey");
        Check(pref.DismissedMergePromptKeys.Count==0,"DismissPrompt rejects prompt keys containing control characters");
        for(int i=0;i<DeviceMergeHelper.MaxDismissedPrompts+20;i++)DeviceMergeHelper.DismissPrompt(pref,"mouse:model-"+i);
        Check(pref.DismissedMergePromptKeys.Count==DeviceMergeHelper.MaxDismissedPrompts,"DismissPrompt caps dismissed list length");

        var sameCardA=new WirelessCard {Id="same-id",Name="GPW 2.4G",Kind="mouse",Battery=new BatteryView {Fresh=true,Percent=70}};
        var sameCardB=new WirelessCard {Id="same-id",Name="GPW BT",Kind="mouse",Battery=new BatteryView {Fresh=true,Percent=70,SystemProvided=true}};
        Check(DeviceMergeHelper.FindDuplicateOnlinePair(new[]{sameCardA,sameCardB},new AudioBindings())==null,"FindDuplicateOnlinePair never suggests merging a device ID with itself");

        // Surrogate-pair-safe 128-char truncation & Bidi stripping in stored names and DismissPrompt.
        var bidiPref=new AudioBindings();
        string nearLimit=new string('A',127)+"\uD83D\uDE00";
        Check(DeviceMergeHelper.MergeDevices(bidiPref,"dev-surr-1","dev-surr-2",nearLimit,"Mouse\u202ESpoof\u2066Name\u200F"),"MergeDevices accepts names needing surrogate/Bidi sanitization");
        var surrPair=DeviceMergeHelper.FindPairFor(bidiPref,"dev-surr-1",out isPrimary);
        Check(surrPair!=null&&surrPair.PrimaryName.Length==127&&!Char.IsSurrogate(surrPair.PrimaryName[126]),"CleanDisplayName stops before splitting a UTF-16 surrogate pair at index 127");
        Check(surrPair.SecondaryName=="MouseSpoofName","CleanDisplayName strips Unicode Bidi format characters");
        DeviceMergeHelper.DismissPrompt(bidiPref,"mouse:spoof\u202Ekey");
        Check(bidiPref.DismissedMergePromptKeys.Count==0,"DismissPrompt rejects prompt keys containing Unicode Bidi characters");

        // Persisted unnormalized pair keys (legacy "mouse" / padded IDs) still resolve, canonicalize, re-merge, and unmerge cleanly.
        var selfLegacyPref=new AudioBindings();
        selfLegacyPref.ManualMergedPairs.Add(new DeviceMergePair {PrimaryId="mouse",SecondaryId="native:mouse"});
        Check(DeviceMergeHelper.FindPairFor(selfLegacyPref,"native:mouse",out isPrimary)==null,"FindPairFor skips normalized self-loop pair (mouse == native:mouse)");

        var legacyPref=new AudioBindings();
        legacyPref.ManualMergedPairs.Add(null);
        legacyPref.ManualMergedPairs.Add(new DeviceMergePair {PrimaryId="mouse",SecondaryId=" dev-bt "});
        legacyPref.ManualMergedPairs.Add(new DeviceMergePair {PrimaryId="other-1",SecondaryId="other-2"});
        Check(!DeviceMergeHelper.UnmergeDevice(legacyPref,"unrelated-id"),"UnmergeDevice returns false when only stray null entries are compacted");
        Check(DeviceMergeHelper.FindPairFor(legacyPref,"native:mouse",out isPrimary)!=null&&isPrimary,"FindPairFor matches persisted unnormalized PrimaryId");
        Check(DeviceMergeHelper.CanonicalId(legacyPref,"dev-bt")=="native:mouse"&&DeviceMergeHelper.PartnerId(legacyPref,"native:mouse")=="dev-bt","CanonicalId and PartnerId return normalized endpoint IDs");
        Check(DeviceMergeHelper.UnmergeDevice(legacyPref,"native:mouse")&&legacyPref.ManualMergedPairs.Count==1&&legacyPref.ManualMergedPairs[0].PrimaryId=="other-1","UnmergeDevice removes persisted unnormalized pair while preserving unrelated pairs");

        // Duplicate detection skips invalid/empty/native:audio IDs and normalized self-duplicates ("mouse" vs "native:mouse").
        var dupNormA=new WirelessCard {Id="mouse",Name="GPW 2.4G",Kind="mouse",Battery=new BatteryView {Fresh=true,Percent=75}};
        var dupNormB=new WirelessCard {Id="native:mouse",Name="GPW BT",Kind="mouse",Battery=new BatteryView {Fresh=true,Percent=75,SystemProvided=true}};
        var dupAudio=new WirelessCard {Id="native:audio",Name="GPW Audio",Kind="mouse",Battery=new BatteryView {Fresh=true,Percent=75}};
        var dupBlank=new WirelessCard {Id="   ",Name="GPW Blank",Kind="mouse",Battery=new BatteryView {Fresh=true,Percent=75}};
        Check(DeviceMergeHelper.FindDuplicateOnlinePair(new[]{dupNormA,dupNormB,dupAudio,dupBlank},new AudioBindings())==null,"FindDuplicateOnlinePair rejects invalid, native:audio, and normalized-duplicate IDs");

        // Half-offline cross-transport duplicate pair detection via FindDuplicateDevicePair (preserving FindDuplicateOnlinePair strictness)
        var cardOnline24g=new WirelessCard {Id="dev-24g",Name="Keychron Q1 Pro 2.4G",Kind="keyboard",Device=new WirelessDevice {Id="dev-24g",Provider="keychron",Transport="2.4G"},Battery=new BatteryView {Fresh=true,Percent=82,SystemProvided=false}};
        var cardOfflineBt=new WirelessCard {Id="dev-bt",Name="Keychron Q1 Pro BT",Kind="keyboard",Device=new WirelessDevice {Id="dev-bt",Provider="ble",Transport="Bluetooth"},Battery=new BatteryView {Fresh=false,Percent=78,SystemProvided=true}};
        var prefDup=new AudioBindings();
        Check(DeviceMergeHelper.FindDuplicateOnlinePair(new[]{cardOnline24g,cardOfflineBt},prefDup)==null,"FindDuplicateOnlinePair stays strictly both-online");
        var halfSug=DeviceMergeHelper.FindDuplicateDevicePair(new[]{cardOfflineBt,cardOnline24g},prefDup);
        Check(halfSug!=null&&!halfSug.BothOnline&&halfSug.PrimaryId=="dev-24g"&&halfSug.SecondaryId=="dev-bt","FindDuplicateDevicePair detects 1-online + 1-offline cross-transport duplicate and prioritizes online card");
        var sameTransportOffline=new WirelessCard {Id="dev-24g-b",Name="Keychron Q1 Pro 2.4G",Kind="keyboard",Device=new WirelessDevice {Id="dev-24g-b",Provider="keychron",Transport="2.4G"},Battery=new BatteryView {Fresh=false,Percent=60,SystemProvided=false}};
        Check(DeviceMergeHelper.FindDuplicateDevicePair(new[]{cardOnline24g,sameTransportOffline},prefDup)==null,"FindDuplicateDevicePair does not falsely merge two identical-transport mice/keyboards");
    }
    static void WirelessLayoutGuards() {
        Check(WirelessLayout.Build(null,0,500).All.Count==0,"Build(null) returns empty layout safely");
        Check(WirelessLayout.View(null).Percent==null,"View(null) returns empty BatteryView safely");
        Check(WirelessLayout.Subtitle(null,new BatteryView())==""&&WirelessLayout.Subtitle(new WirelessDevice(),null)=="","Subtitle guards null device or BatteryView");
        Check(WirelessLayout.DpiSubtitle(null,null,null).EndsWith("未读取")&&WirelessLayout.DpiSubtitle(new WirelessDevice(),null,null).EndsWith("未读取"),"DpiSubtitle guards null device and null Dpi");
        Check(WirelessLayout.DpiRect(null,0).IsEmpty,"DpiRect(null) returns empty");
        Check(!String.IsNullOrEmpty(WirelessLayout.EmptyReason(null,false)),"EmptyReason(null,false) returns safe fallback");

        var now=new DateTime(2026,12,10,10,0,0,DateTimeKind.Utc);
        var noZ=new WirelessDevice {Id="dev-utc",Name="Test Mouse",Kind="mouse",Percent=60,Fresh=true,Online=true,ConnectionState="connected",Charging=true,ConfirmedAtUtc="2026-12-10T09:59:50Z",ChargingCheckedAtUtc="2026-12-10T09:59:50"};
        var viewNoZ=WirelessLayout.View(noZ,now,false,DateTime.MinValue);
        Check(viewNoZ.Fresh&&viewNoZ.Charging,"ChargingCheckedAtUtc without trailing Z is parsed as UTC instead of local time");

        var saved=DeviceSettings.Current;
        try{
            var pref=new AudioBindings();pref.DeviceAliases=null;pref.HiddenDeviceIds.Add("hidden-dev");DeviceSettings.UseTransientConfiguration(pref);
            using(var ctx=new TrayContext(false,delegate(bool include){return new MouseSnapshot();},delegate(int stage){return null;})){
                ctx.NativeMousePresent=true;
                var liveNow=DateTime.UtcNow;
                ctx.Current=new BatteryReading {Percent=50,TimestampUtc=liveNow.AddHours(-2)};
                ctx.WirelessDevices=null;
                var nullDevLayout=WirelessLayout.Build(ctx,0,800,true);
                Check(nullDevLayout.All.Exists(delegate(WirelessCard c){return c.Id=="hidden-dev";}),"Build handles null WirelessDevices and null DeviceAliases cleanly");

                var wiredNativeTwin=new WirelessDevice {Id="wired-twin",Name="ATK A9 Air+ Wired",Kind="mouse",VendorId=0x373B,ProductId=0x1293,Transport="USB",ChargingSource="wired",Percent=88,Fresh=true,Online=true,ConnectionState="connected",Charging=true,ConfirmedAtUtc=liveNow.ToString("o"),ChargingCheckedAtUtc=liveNow.ToString("o")};
                var otherWireless=new WirelessDevice {Id="other-wl",Name="ATK A9 Air+ 2.4G",Kind="mouse",VendorId=0x373B,ProductId=0x9999,Transport="2.4G",Percent=40,Fresh=true,Online=true,ConnectionState="connected",Charging=false,ConfirmedAtUtc=liveNow.ToString("o")};
                var badIdDevice=new WirelessDevice {Id=null,Name="Broken",Kind="mouse"};
                ctx.WirelessDevices=new[]{wiredNativeTwin,otherWireless,badIdDevice};
                var dedupLayout=WirelessLayout.Build(ctx,0,800);
                var nativeCard=dedupLayout.All.Find(delegate(WirelessCard c){return c.Id=="native:mouse";});
                var otherCard=dedupLayout.All.Find(delegate(WirelessCard c){return c.Id=="other-wl";});
                Check(nativeCard!=null&&nativeCard.Battery.Percent==88&&otherCard!=null&&otherCard.Battery.Percent==40,"WiredTwin folded into native:mouse is excluded from FindGenericWiredTwins and not double-folded");
            }
        }finally{DeviceSettings.UseTransientConfiguration(saved);}
    }
    sealed class BlockingStream:Stream {
        readonly ManualResetEventSlim gate=new ManualResetEventSlim(false);
        public void Release(){gate.Set();}
        public override bool CanRead{get{return true;}}
        public override bool CanSeek{get{return false;}}
        public override bool CanWrite{get{return false;}}
        public override long Length{get{throw new NotSupportedException();}}
        public override long Position{get{throw new NotSupportedException();}set{throw new NotSupportedException();}}
        public override void Flush(){}
        public override int Read(byte[] buffer,int offset,int count){gate.Wait(3000);return 0;}
        public override long Seek(long offset,SeekOrigin origin){throw new NotSupportedException();}
        public override void SetLength(long value){throw new NotSupportedException();}
        public override void Write(byte[] buffer,int offset,int count){throw new NotSupportedException();}
        protected override void Dispose(bool disposing){if(disposing){gate.Set();gate.Dispose();}base.Dispose(disposing);}
    }
    static void GenericBatteryPumpAndStartLifecycleChecks(string fakeWorkerRoot) {
        var pumpType=typeof(GenericBatteryWorker).GetNestedType("ProcessStdoutPump",BindingFlags.NonPublic);
        var tryTake=pumpType.GetMethod("TryTake",BindingFlags.Instance|BindingFlags.NonPublic);
        var queueField=pumpType.GetField("queue",BindingFlags.Instance|BindingFlags.NonPublic);
        var stopField=pumpType.GetField("stop",BindingFlags.Instance|BindingFlags.NonPublic);
        var ownersField=pumpType.GetField("owners",BindingFlags.Instance|BindingFlags.NonPublic);

        // 1. Disposing ProcessStdoutPump yields an EOF frame from TryTake instead of false/timeout,
        //    and ref-counted ReleaseOwner disposes queue & CancellationTokenSource even when Join(200) times out.
        using(var blocking=new BlockingStream())
        using(var reader=new StreamReader(blocking)) {
            var pump=(IDisposable)Activator.CreateInstance(pumpType,BindingFlags.Instance|BindingFlags.NonPublic,null,new object[]{reader},null);
            pump.Dispose();
            pump.Dispose(); // idempotent
            var args=new object[]{2000,CancellationToken.None,null};
            bool got=(bool)tryTake.Invoke(pump,args);
            object frame=args[2];
            bool isEof=frame!=null&&(bool)frame.GetType().GetField("Eof",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(frame);
            Check(got&&isEof,"ProcessStdoutPump.TryTake classifies completed/disposed pump as EOF rather than timeout");
            blocking.Release();
            var deadline=Stopwatch.StartNew();
            while((int)ownersField.GetValue(pump)!=0&&deadline.ElapsedMilliseconds<2000)Thread.Sleep(15);
            Check((int)ownersField.GetValue(pump)==0,"ProcessStdoutPump ref-count reaches 0 after delayed reader thread exits");
            bool queueDisposed=false;
            try{var unused=((IDisposable)queueField.GetValue(pump));var takeMethod=unused.GetType().GetMethod("Take",Type.EmptyTypes);takeMethod.Invoke(unused,null);}
            catch(TargetInvocationException tie){queueDisposed=tie.InnerException is ObjectDisposedException||tie.InnerException is InvalidOperationException;}
            Check(queueDisposed,"ProcessStdoutPump disposes BlockingCollection even after Join(200) timeout");
            bool ctsDisposed=false;
            try{var _=((CancellationTokenSource)stopField.GetValue(pump)).Token;}
            catch(ObjectDisposedException){ctsDisposed=true;}
            Check(ctsDisposed,"ProcessStdoutPump disposes CancellationTokenSource even after Join(200) timeout");
        }

        // 2. BeginShutdown does not deadlock on lock(lifecycle) while Start() waits on SendFamilyMemoryCore.
        var familyStore=new FamilyMemoryStore((string)null);
        const string memKey="xiberia|unit-0123456789abcdef01234567";
        familyStore.RecordDisable("{\""+memKey+"\":{\"working\":\"bat\",\"rounds\":1,\"retired\":[],\"disabled\":true,\"silentPolls\":0}}",memKey,"Mouse A");
        using(var worker=new GenericBatteryWorker(fakeWorkerRoot,false,8000)) {
            worker.UseFamilyMemory(familyStore);
            var pollDone=new ManualResetEventSlim(false);
            WirelessSnapshot snap=null;
            var workerThread=new Thread((ThreadStart)delegate{
                snap=worker.Poll(true);
                pollDone.Set();
            });
            workerThread.Start();
            // Wait briefly for child process spawn inside Start() before issuing BeginShutdown()
            var spawnWait=Stopwatch.StartNew();
            var procField=typeof(GenericBatteryWorker).GetField("process",BindingFlags.Instance|BindingFlags.NonPublic);
            while(procField.GetValue(worker)==null&&spawnWait.ElapsedMilliseconds<2000)Thread.Sleep(15);
            var shutdownClock=Stopwatch.StartNew();
            worker.BeginShutdown();
            shutdownClock.Stop();
            Check(shutdownClock.ElapsedMilliseconds<3000,"BeginShutdown completes promptly instead of blocking on Start() IPC lock ("+shutdownClock.ElapsedMilliseconds+"ms)");
            Check(pollDone.Wait(4000)&&snap!=null&&!String.IsNullOrEmpty(snap.Error),"in-flight Start()/Poll() aborts cleanly when BeginShutdown stops the child");
            Check(procField.GetValue(worker)==null,"aborted Start() leaves no orphaned child process");
        }
    }
}
