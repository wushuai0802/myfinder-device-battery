using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// All snapshots are fabricated. The child "python.exe" is this executable's
// JSON fixture, not Python/the engine; no listener or HID device is opened.
static class ActivityRefreshTests {
    const string PhysA="device-000000000000000000000001",PhysB="device-000000000000000000000002",PhysNative="device-000000000000000000000003";
    const string IdA="device-111111111111111111111111",IdB="device-222222222222222222222222";
    static readonly string Token=new string('a',64);
    const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    static int checks;
    static void Check(bool value,string label){if(!value)throw new Exception("FAIL "+label);checks++;}
    static void Pump(Func<bool> done){var end=DateTime.UtcNow.AddSeconds(7);while(!done()&&DateTime.UtcNow<end){Application.DoEvents();Thread.Sleep(5);}Check(done(),"fake operation completes within its deadline");}
    static object Field(object value,string name){return value.GetType().GetField(name,Private).GetValue(value);}
    static void Set(object value,string name,object field){value.GetType().GetField(name,Private).SetValue(value,field);}
    static object Call(object value,string name,params object[] args){return value.GetType().GetMethod(name,Private).Invoke(value,args);}
    static MouseActivitySource Source(string id,bool native=false){return new MouseActivitySource(id,native,native?(ushort)0x373B:(ushort)0x046D,native?(ushort)0x1278:(ushort)0xC547);}
    static void Policy(){
        var now=DateTime.UtcNow;var policy=new ActivityRefreshPolicy();
        for(int i=0;i<100;i++)policy.Record(PhysA,false,true,now);
        Check(policy.Reads==0&&policy.FreshSkipped==100&&policy.Pending==0,"fresh activity records memory counters without scheduling reads");
        policy.Record(PhysA,false,false,now);for(int i=0;i<100;i++)policy.Record(PhysA,false,false,now);
        Check(policy.Pending==1&&policy.Coalesced==100,"a packet burst coalesces into one source request");
        Check(policy.Take(now,delegate{return false;},delegate{return false;})==null&&policy.Deferred==1&&!policy.NextDue(delegate{return false;}).HasValue,"busy work retains the request without a spinning timer");
        var first=policy.Take(now,delegate{return false;},delegate{return true;});Check(first!=null&&first.PhysicalId==PhysA&&!first.Retry,"the deferred source resumes when its own channel becomes free");
        policy.Complete(first,false,false,now);Check(policy.Take(now.AddSeconds(1),delegate{return false;},delegate{return true;})==null,"wake retry waits a short bounded delay");
        var retry=policy.Take(now.AddSeconds(1.5),delegate{return false;},delegate{return true;});Check(retry!=null&&retry.Retry&&policy.Retries==1,"one delayed wake retry is allowed");
        policy.Complete(retry,false,false,now.AddSeconds(1.5));
        Check(policy.Pending==0&&!policy.NextDue(delegate{return true;}).HasValue,"exhausted retry stops its timer rather than polling indefinitely");
        for(int i=0;i<100;i++)policy.Record(PhysA,false,false,now.AddSeconds(2));Check(policy.Pending==0&&policy.CooldownSkipped==100,"continued activity cannot bypass failed-source backoff");
        policy.Record(PhysB,false,false,now.AddSeconds(2));var second=policy.Take(now.AddSeconds(2),delegate{return false;},delegate{return true;});
        Check(second!=null&&second.PhysicalId==PhysB,"one source's cooldown never suppresses another receiver");
        policy.Complete(second,false,true,now.AddSeconds(2));policy.Record(PhysB,false,false,now.AddDays(1));Check(policy.Pending==0&&policy.UnsupportedSkipped==1,"healthy unsupported sources stay suppressed until topology changes");
        policy.TopologyChanged();policy.ObserveMouse(PhysA);policy.Record(PhysA,false,false,now);first=policy.Take(now,delegate{return false;},delegate{return true;});policy.Complete(first,false,true,now);
        Check(policy.Pending==1,"a receiver previously seen with a mouse is not made unsupported when a sleeping slot disappears");
        policy.TopologyChanged();Check(policy.Pending==0,"topology invalidates old pending work and negative knowledge");
        policy.Record(PhysB,false,false,now);first=policy.Take(now,delegate{return true;},delegate{return true;});Check(first==null&&policy.Pending==0,"a timer or an existing read can satisfy queued activity without duplicate I/O");
        policy.Dispose();long events=policy.Events;policy.Record(PhysA,false,false,now);Check(policy.Events==events&&!policy.NextDue(delegate{return true;}).HasValue,"disposed policy ignores late callbacks and retry work");
    }
    static string Q(string value){return "\""+value+"\"";}
    static string Device(string id,string physical,bool fresh,string kind="mouse",int dpi=400){
        string stamp=DateTime.UtcNow.AddSeconds(fresh?0:-180).ToString("o");
        return "{\"id\":"+Q(id)+",\"physicalId\":"+Q(physical)+",\"kind\":"+Q(kind)+",\"name\":\"Fixture\",\"provider\":\"logitech\",\"percent\":80,\"online\":true,\"fresh\":"+fresh.ToString().ToLower()+",\"connectionState\":\"connected\",\"sourceQuality\":\"device\",\"confirmedAtUtc\":"+Q(stamp)+",\"dpi\":{\"supported\":true,\"canSet\":true,\"current\":"+dpi+",\"stages\":[400,800,1600],\"stageSource\":\"quick\",\"checkedAtUtc\":"+Q(DateTime.UtcNow.ToString("o"))+",\"targetToken\":"+Q(Token)+"}}";
    }
    static string Frame(long request,int generation,string devices,string health="",string result=null){return "{\"schema\":2,\"requestId\":"+request+",\"generation\":"+generation+",\"complete\":true,\"nativeMousePresent\":true,\"providerCount\":26,\"devices\":["+devices+"],\"health\":["+health+"],\"errors\":[]"+(result==null?"":",\"dpiResult\":"+result)+"}";}
    static string Health(string physical,string state){return "{\"physicalId\":"+Q(physical)+",\"provider\":\"logitech\",\"state\":"+Q(state)+",\"scope\":\"device\",\"deviceCount\":0}";}
    static string MakeWorker(string root,string mode){string path=Path.Combine(root,mode+"-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(Path.Combine(path,"runtime"));File.Copy(Assembly.GetExecutingAssembly().Location,Path.Combine(path,"runtime","python.exe"));File.WriteAllText(Path.Combine(path,"server.py"),"# fake JSON reader; no HID");return path;}
    static string[] Requests(string root){string path=Path.Combine(root,"requests.log");return File.Exists(path)?File.ReadAllLines(path):new string[0];}
    static string[] FreezeRequests(string root){
        string path=Path.Combine(root,"freeze.log");
        try{return File.Exists(path)?File.ReadAllLines(path):new string[0];}catch(IOException){return new string[0];}
    }
    static int PhysicalRequests(string root,string physical=null){return Array.FindAll(Requests(root),delegate(string line){return line.Contains("\"physicalId\":")&&(physical==null||line.Contains(Q(physical)));}).Length;}
    static void Transport(string root){
        string folder=MakeWorker(root,"stale");using(var worker=new GenericBatteryWorker(folder,false,2000)){
            Check(worker.Poll(true,IdA,null,false,PhysA).Error!=null&&Field(worker,"process")==null,"mutually exclusive refresh targets are rejected without starting a reader");
            Check(worker.Poll(true,null,null,false,"USB raw path").Error!=null&&Field(worker,"process")==null,"raw physical paths are never accepted as IPC targets");
            worker.SetFullscreenFreeze(true,1);
            Check(Field(worker,"process")==null,"freeze never starts a worker");
            worker.SetFullscreenFreeze(false,2);
            var snapshot=worker.Poll(true,null,null,false,PhysA);string request=Requests(folder)[0];
            Check(request.Contains("\"fullscreenFrozen\":false"),"Send includes an explicit default freeze state");
            worker.SetFullscreenFreeze(true,3);
            Pump(delegate{return FreezeRequests(folder).Length==1;});
            Check(FreezeRequests(folder)[0].Contains("\"frozen\":true,\"generation\":3")&&FreezeRequests(folder)[0].Contains("\"fullscreenFrozen\":true"),"one-way freeze carries the transition generation and state");
            worker.SetFullscreenFreeze(false,2);
            worker.SetFullscreenFreeze(false,3);
            Check(worker.FullscreenFrozen,"stale or duplicate freeze generations are ignored");
            worker.Poll(false);
            Check(Requests(folder)[1].Contains("\"fullscreenFrozen\":true")&&Requests(folder)[1].Contains("\"freezeGeneration\":3"),"ordinary commands inherit the paired freeze state and generation");
            Check(FreezeRequests(folder).Length==1,"stale or duplicate freeze generations emit no IPC notification");
            Check(snapshot.Error==null&&snapshot.Devices[0].PhysicalId==PhysA&&snapshot.Health[0].PhysicalId==PhysA&&request.Contains("\"physicalId\":"+Q(PhysA))&&!request.Contains("\"deviceId\""),"typed physical poll transports only its opaque receiver target and parses matching health");
            var invalid=GenericBatteryWorker.Parse(Frame(1,1,Device(IdA,"raw-path",false),Health("invalid","ok")));
            Check(invalid.Devices[0].PhysicalId==null&&invalid.Health[0].PhysicalId==null,"invalid device and health physical identifiers are removed");
        }
    }
    static DpiConfig NativeDpi(){var dpi=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("fixture-native"),ActiveStage=0,TimestampUtc=DateTime.UtcNow};dpi.Stages.Add(new DpiStage {XDpi=1200,YDpi=1200});return dpi;}
    static TrayContext Context(GenericBatteryWorker worker,Func<bool,MouseSnapshot> read,Func<DateTime> clock){
        var context=new TrayContext(false,read,delegate(int stage){throw new Exception("Native DPI must never be written");},null,null,false,null,null,null,delegate{return false;},null,worker,clock);
        Check(((System.Windows.Forms.Timer)Field(context,"refresh")).Enabled&&Field(context,"mouseActivity")==null,"test constructor preserves timer fallback without registering a live input listener");
        ((System.Windows.Forms.Timer)Field(context,"refresh")).Stop();return context;
    }
    static ActivityRefreshPolicy Policy(TrayContext context){return (ActivityRefreshPolicy)Field(context,"activityRefresh");}
    static void Controller(string root){
        string folder=MakeWorker(root,"stale");using(var worker=new GenericBatteryWorker(folder,false,2500)){
            TrayContext context=null;int nativeReads=0;DateTime now=DateTime.UtcNow;
            try{
                context=Context(worker,delegate(bool battery){Interlocked.Increment(ref nativeReads);return new MouseSnapshot {Dpi=NativeDpi(),Battery=new BatteryReading {Percent=60,TimestampUtc=now}};},delegate{return now;});
                Pump(delegate{return !context.IsRefreshing&&!context.GenericScanning&&context.WirelessDevices.Length==2;});
                context.WirelessDevices[0].Fresh=true;context.WirelessDevices[0].ConfirmedAtUtc=now.ToString("o");int reads=nativeReads,total=Requests(folder).Length;
                for(int i=0;i<100;i++){context.HandleMouseActivity(Source(PhysNative,true));context.HandleMouseActivity(Source(PhysA));}
                Check(nativeReads==reads&&Requests(folder).Length==total&&Policy(context).FreshSkipped==200,"fresh native and receiver activity performs no read, UI refresh or global scan");
                context.Current.TimestampUtc=now.AddMinutes(-3);context.NativeMousePresent=false;var previous=context.Current;Set(context,"busy",1);
                for(int i=0;i<100;i++)context.HandleMouseActivity(Source(PhysNative,true));
                Check(context.NativeMousePresent&&Object.ReferenceEquals(previous,context.Current)&&previous.TimestampUtc<now.AddMinutes(-2),"exact ATK activity restores receiver presence while leaving the old battery timestamp unchanged");
                Check(nativeReads==reads&&Policy(context).Pending==1,"native activity remains queued behind an existing native operation");
                Call(context,"ApplyWireless",new WirelessSnapshot {Schema=2,Generation=(int)Field(context,"wirelessDpiGeneration"),Complete=true,NativeMousePresent=false,Devices=context.WirelessDevices},true);
                Set(context,"busy",0);Call(context,"DrainActivityRefresh");Check(context.NativeMousePresent,"dispatch reasserts exact-source presence after an intervening full snapshot hides the receiver");
                Pump(delegate{return !context.IsRefreshing&&Policy(context).Pending==0;});
                Check(nativeReads==reads+1&&Requests(folder).Length==total&&context.Current.TimestampUtc==now,"stale ATK activity coalesces into exactly one real native read without generic traffic");
                context.WirelessDevices[0].Fresh=false;context.WirelessDevices[1].Fresh=false;var nativeDpi=context.Dpi;reads=nativeReads;context.NativeMousePresent=true;
                context.HandleMouseActivity(Source(PhysA));context.HandleMouseActivity(Source(PhysB));for(int i=0;i<100;i++)context.HandleMouseActivity(Source(PhysA));
                Pump(delegate{return !context.GenericScanning&&Policy(context).Pending==0;});
                Check(PhysicalRequests(folder,PhysA)==1&&PhysicalRequests(folder,PhysB)==1&&nativeReads==reads,"two active sources serialize receiver-specific reads without reading the other/native receiver");
                Check(context.NativeMousePresent,"a receiver-scoped response cannot overwrite native presence using its old global metadata");
                Check(Object.ReferenceEquals(nativeDpi,context.Dpi)&&context.WirelessDevices[0].Fresh&&context.WirelessDevices[1].Fresh,"activity never selects DPI or changes the native DPI model");
                now=now.AddSeconds(6);var first=context.WirelessDevices[0];var stale=GenericBatteryWorker.Parse(Frame(9,(int)Field(context,"wirelessDpiGeneration"),Device(IdB,PhysA,false))).Devices[0];context.WirelessDevices=new[]{first,stale};
                Check(!(bool)Call(context,"FreshActivitySource",PhysA,false),"one fresh mouse never hides another stale slot on the same receiver");
                int before=PhysicalRequests(folder);Set(context,"sessionLocked",true);context.HandleMouseActivity(Source(PhysA));Call(context,"DrainActivityRefresh");
                Check(PhysicalRequests(folder)==before&&!((System.Windows.Forms.Timer)Field(context,"activityTimer")).Enabled,"session lock suppresses new activity and retry scheduling");
                Set(context,"sessionLocked",false);context.HandleMouseActivity(Source(PhysA));Pump(delegate{return !context.GenericScanning&&Policy(context).Pending==0;});
                Check(PhysicalRequests(folder)==before+1,"activity can refresh the stale receiver after unlocking");
                // The desktop running the test may itself be fullscreen. Inject
                // both states so that a real foreground window cannot decide it.
                context.IsFullscreenBusy=delegate{return false;};
                reads=nativeReads;total=Requests(folder).Length;Set(context,"genericChecked",DateTime.MinValue);var timer=(System.Windows.Forms.Timer)Field(context,"refresh");Call(timer,"OnTick",EventArgs.Empty);
                Pump(delegate{return !context.IsRefreshing&&!context.GenericScanning;});Check(nativeReads==reads+1&&Requests(folder).Length==total+1,"the original background timer remains an independent read fallback");
                reads=nativeReads;total=Requests(folder).Length;Set(context,"genericChecked",DateTime.MinValue);
                context.IsFullscreenBusy=delegate{return true;};
                Call(timer,"OnTick",EventArgs.Empty);
                Check((bool)Field(context,"wasFullscreenBusy")&&!context.IsRefreshing&&!context.GenericScanning
                      &&nativeReads==reads&&Requests(folder).Length==total,"fullscreen pauses both background reads");
                int frozenReads=total;
                context.RefreshHotplug();
                Call(context,"RequestWirelessHotplugSync");
                Call(context,"RequestWirelessRead",true,null,PhysA,false);
                Call(context,"RequestWirelessRead",false,null,null,true);
                context.WirelessDevices[0].Fresh=false;
                context.HandleMouseActivity(Source(PhysA));
                Pump(delegate{return FreezeRequests(folder).Length==1;});
                Check(!context.GenericScanning&&nativeReads==reads&&Requests(folder).Length==frozenReads&&Policy(context).Pending==0,
                      "fullscreen coalesces hotplug, forced physical activity and settle without starting I/O");
                context.RefreshWireless();
                Call(context,"RequestWirelessRead",true,null,PhysA,false);
                Pump(delegate{return !context.GenericScanning;});
                Check(Requests(folder).Length==frozenReads+1&&Requests(folder)[frozenReads].Contains("\"manualRefresh\":true")
                    &&Requests(folder)[frozenReads].Contains("\"fullscreenFrozen\":false"),"only the explicit click bypasses freeze");
                context.IsFullscreenBusy=delegate{return false;};
                Call(timer,"OnTick",EventArgs.Empty);
                Pump(delegate{return !context.GenericScanning&&!context.IsRefreshing&&FreezeRequests(folder).Length==2;});
                Check(!(bool)Field(context,"wasFullscreenBusy")&&Requests(folder).Length==frozenReads+2&&nativeReads==reads+1
                    &&FreezeRequests(folder)[1].Contains("\"frozen\":false")&&Requests(folder)[frozenReads+1].Contains("\"force\":true"),
                    "exit thaws the worker and runs one merged full refresh despite cooldown");
                context.IsFullscreenBusy=delegate{return true;};Set(context,"panelOpen",true);
                Call(context,"RequestWirelessRead",false,null,null,true);
                Pump(delegate{return !context.GenericScanning;});
                Check(Requests(folder).Length==frozenReads+3,"open panel stays interactive");
                Set(context,"panelOpen",false);context.IsFullscreenBusy=delegate{return false;};
                Call(context,"RequestWirelessHotplugSync");Pump(delegate{return !context.GenericScanning;});
                Call(context,"RequestWirelessRead",true,null,PhysA,false);Pump(delegate{return !context.GenericScanning;});
                Check(Requests(folder).Length==frozenReads+5&&Requests(folder)[frozenReads+4].Contains(PhysA),"hotplug and activity resume");
                reads=nativeReads;total=Requests(folder).Length;context.ExitThread();context.HandleMouseActivity(Source(PhysNative,true));context.HandleMouseActivity(Source(PhysA));Call(context,"DrainActivityRefresh");
                Check(nativeReads==reads&&Requests(folder).Length==total,"disposed context rejects late activity and deferred work");context=null;
            }finally{if(context!=null)context.ExitThread();}
        }
    }
    static void BoundedFailures(string root){
        foreach(string mode in new[]{"unsupported","unavailable","forget"}){
            string folder=MakeWorker(root,mode);using(var worker=new GenericBatteryWorker(folder,false,2500)){
                TrayContext context=null;DateTime now=DateTime.UtcNow;
                try{
                    context=Context(worker,delegate{return new MouseSnapshot {Dpi=NativeDpi(),Battery=new BatteryReading {Percent=60,TimestampUtc=now}};},delegate{return now;});Pump(delegate{return !context.GenericScanning&&!context.IsRefreshing;});
                    context.HandleMouseActivity(Source(PhysA));Pump(delegate{return !context.GenericScanning;});
                    Check(PhysicalRequests(folder)==1,"first stale/unknown activity targets one receiver for "+mode);
                    if(mode=="unsupported"){
                        for(int i=0;i<100;i++)context.HandleMouseActivity(Source(PhysA));Check(PhysicalRequests(folder)==1&&Policy(context).UnsupportedSkipped==100,"healthy unknown non-mouse receiver is negatively cached");
                        context.ActivityTopologyChanged();context.HandleMouseActivity(Source(PhysA));Pump(delegate{return !context.GenericScanning;});Check(PhysicalRequests(folder)==2,"topology change re-enables discovery of an unsupported source");
                    }else{
                        now=now.AddMilliseconds(1600);Call(context,"DrainActivityRefresh");Pump(delegate{return !context.GenericScanning;});
                        Check(PhysicalRequests(folder)==2&&Policy(context).Retries==1&&Policy(context).Pending==0,"only one delayed wake retry runs for "+mode);
                        for(int i=0;i<100;i++)context.HandleMouseActivity(Source(PhysA));Check(PhysicalRequests(folder)==2&&Policy(context).CooldownSkipped==100,"failed wake reads back off without a continuing timer for "+mode);
                    }
                }finally{if(context!=null)context.ExitThread();}
            }
        }
    }
    static void DpiBusy(string root){
        string folder=MakeWorker(root,"dpi");using(var worker=new GenericBatteryWorker(folder,false,3000)){
            TrayContext context=null;DateTime now=DateTime.UtcNow;int nativeReads=0;
            try{
                context=Context(worker,delegate{nativeReads++;return new MouseSnapshot {Dpi=NativeDpi(),Battery=new BatteryReading {Percent=60,TimestampUtc=now}};},delegate{return now;});Pump(delegate{return !context.GenericScanning&&!context.IsRefreshing;});var native=context.Dpi;int baseline=nativeReads;
                context.SelectWirelessDpi(IdA,Token,800);Pump(delegate{return File.Exists(Path.Combine(folder,"write-entered"));});context.HandleMouseActivity(Source(PhysA));
                Check(context.DesiredWirelessDpi(IdA,Token)==800&&Policy(context).Pending==1&&PhysicalRequests(folder)==0,"activity stays deferred behind the exact in-flight DPI action without cancelling it");
                File.WriteAllText(Path.Combine(folder,"release-write"),"go");Pump(delegate{return !context.GenericScanning&&Policy(context).Pending==0;});
                Check(Array.FindAll(Requests(folder),delegate(string line){return line.Contains("\"command\":\"set_dpi\"");}).Length==1&&PhysicalRequests(folder)==1&&context.WirelessDevices[0].Dpi.Current==800,"deferred activity issues a read after DPI completes and never replays the write");
                Check(nativeReads==baseline&&Object.ReferenceEquals(context.Dpi,native),"receiver activity behind DPI does not touch native ATK reads or settings");
            }finally{File.WriteAllText(Path.Combine(folder,"release-write"),"go");if(context!=null)context.ExitThread();}
        }
    }
    static long Number(string json,string field){return Int64.Parse(Regex.Match(json,"\""+field+"\":([0-9]+)").Groups[1].Value);}
    static string Text(string json,string field){return Regex.Match(json,"\""+field+"\":\"([^\"]*)\"").Groups[1].Value;}
    static void FakeWorker(){
        string root=Directory.GetParent(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).FullName;string mode=Path.GetFileName(root);bool a=false,b=false;int dpi=400;
        using(var input=new StreamReader(Console.OpenStandardInput(),Encoding.UTF8))using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)){AutoFlush=true}){
            string line;while((line=input.ReadLine())!=null){
                if(Text(line,"command")=="set_fullscreen_freeze"){File.AppendAllText(Path.Combine(root,"freeze.log"),line+Environment.NewLine);continue;}
                File.AppendAllText(Path.Combine(root,"requests.log"),line+Environment.NewLine);long id=Number(line,"requestId");int generation=(int)Number(line,"generation");string physical=Text(line,"physicalId"),result=null;
                if(Text(line,"command")=="set_dpi"){
                    File.WriteAllText(Path.Combine(root,"write-entered"),"ready");var end=DateTime.UtcNow.AddSeconds(6);while(!File.Exists(Path.Combine(root,"release-write"))&&DateTime.UtcNow<end)Thread.Sleep(5);
                    dpi=(int)Number(line,"dpi");result="{\"deviceId\":"+Q(IdA)+",\"targetToken\":"+Q(Token)+",\"requestedDpi\":"+dpi+",\"confirmedDpi\":"+dpi+",\"success\":true,\"outcomeUnknown\":false,\"error\":null,\"checkedAtUtc\":"+Q(DateTime.UtcNow.ToString("o"))+"}";
                }
                if(physical==PhysA)a=true;if(physical==PhysB)b=true;
                bool unsupported=mode.StartsWith("unsupported"),unavailable=mode.StartsWith("unavailable"),forget=mode.StartsWith("forget")&&physical==PhysA;
                string devices=(unsupported||unavailable?"":Device(IdA,PhysA,mode.StartsWith("stale")?a:false,"mouse",dpi)+",")+Device(IdB,PhysB,b);
                if(forget)devices=Device(IdA,PhysA,false,"keyboard")+","+Device(IdB,PhysB,b);
                if(mode.StartsWith("dpi"))devices=Device(IdA,PhysA,a,"mouse",dpi)+","+Device(IdB,PhysB,b);
                string state=unavailable?"unavailable":unsupported?"unsupported":"ok";string health=physical.Length==0?"":Health(physical,state);
                string frame=Frame(id,generation,devices,health,result);if(physical.Length>0)frame=frame.Replace("\"nativeMousePresent\":true","\"nativeMousePresent\":false");output.WriteLine(frame);
            }
        }
    }
    static void PassiveHoldKeyboardRenewalAndIsolation(string root){
        string folder=MakeWorker(root,"stale");using(var worker=new GenericBatteryWorker(folder,false,2500)){
            TrayContext context=null;DateTime now=DateTime.UtcNow;
            try{
                context=Context(worker,delegate{return new MouseSnapshot {Dpi=NativeDpi(),Battery=new BatteryReading {Percent=88,TimestampUtc=now}};},delegate{return now;});
                Pump(delegate{return !context.GenericScanning&&!context.IsRefreshing;});

                // 1. Live confirmation recorded in ApplyWireless -> passive drain returning cached/online=false 15s later stays Fresh (colored)!
                var liveMouse=GenericBatteryWorker.Parse(Frame(10,1,Device(IdA,PhysA,true,"mouse"))).Devices[0];
                var sharedKb=GenericBatteryWorker.Parse(Frame(10,1,Device(IdB,PhysA,true,"keyboard"))).Devices[0];
                liveMouse.ConfirmedAtUtc=now.AddSeconds(-15).ToString("o");sharedKb.ConfirmedAtUtc=now.AddSeconds(-15).ToString("o");
                Call(context,"ApplyWireless",new WirelessSnapshot {Schema=2,Generation=1,Complete=true,Devices=new[]{liveMouse,sharedKb}},true);

                var passiveMouse=GenericBatteryWorker.Parse(Frame(11,1,Device(IdA,PhysA,false,"mouse"))).Devices[0];
                passiveMouse.Online=false;passiveMouse.Fresh=false;passiveMouse.SourceQuality="cached";passiveMouse.MeasurementState="cached";passiveMouse.ConnectionState="unconfirmed";passiveMouse.ConfirmedAtUtc=now.AddSeconds(-15).ToString("o");
                var passiveKb=GenericBatteryWorker.Parse(Frame(11,1,Device(IdB,PhysA,false,"keyboard"))).Devices[0];
                passiveKb.Online=false;passiveKb.Fresh=false;passiveKb.SourceQuality="cached";passiveKb.MeasurementState="cached";passiveKb.ConnectionState="unconfirmed";passiveKb.ConfirmedAtUtc=now.AddSeconds(-15).ToString("o");
                Call(context,"ApplyWireless",new WirelessSnapshot {Schema=2,Generation=1,Complete=true,Devices=new[]{passiveMouse,passiveKb}},true);
                Check(context.ViewWirelessDevice(passiveMouse,now).Fresh,"passive mouse stays colored within FreshWindowSeconds even when subsequent drain has no new push packet");

                // 2. Reading is 10 minutes old (>150s): moving ONLY the mouse keeps the mouse colored via activeInputFresh, while the untouched keyboard on the SAME receiver stays gray!
                passiveMouse.ConfirmedAtUtc=now.AddMinutes(-10).ToString("o");
                passiveKb.ConfirmedAtUtc=now.AddMinutes(-10).ToString("o");
                Check(!context.ViewWirelessDevice(passiveMouse,now).Fresh&&!context.ViewWirelessDevice(passiveKb,now).Fresh,"both devices turn gray after 10 minutes with no input");
                context.HandleMouseActivity(new MouseActivitySource(PhysA,false,0x046D,0xC547,"mouse"));
                Check(context.ViewWirelessDevice(passiveMouse,now).Fresh&&!context.ViewWirelessDevice(passiveKb,now).Fresh,"active mouse input revives mouse color immediately without falsely coloring an idle keyboard on the same receiver");
                Pump(delegate{return !context.GenericScanning&&Policy(context).Pending==0;});

                // 3. Typing on the keyboard triggers proactive pre-expiry renewal at 120s (while still Fresh < 150s, before turning gray!)
                now=now.AddSeconds(6); // clear 5s success cooldown from step 2
                var freshKb=GenericBatteryWorker.Parse(Frame(12,1,Device(IdB,PhysA,true,"keyboard"))).Devices[0];
                freshKb.ConfirmedAtUtc=now.AddSeconds(-120).ToString("o");
                var freshMouse=GenericBatteryWorker.Parse(Frame(12,1,Device(IdA,PhysA,true,"mouse"))).Devices[0];
                freshMouse.ConfirmedAtUtc=now.AddSeconds(-6).ToString("o");
                Call(context,"ApplyWireless",new WirelessSnapshot {Schema=2,Generation=1,Complete=true,Devices=new[]{freshMouse,freshKb}},true);
                Check(context.ViewWirelessDevice(freshKb,now).Fresh,"keyboard at 120s is still visually colored (<150s window)");
                int beforeKbReq=PhysicalRequests(folder,PhysA);
                context.HandleMouseActivity(new MouseActivitySource(PhysA,false,0x046D,0xC547,"keyboard"));
                Pump(delegate{return !context.GenericScanning;});
                Check(PhysicalRequests(folder,PhysA)==beforeKbReq+1,"keyboard activity at 120s proactively renews battery before 150s expiry so tray never flashes gray");

                // 4. Explicit disconnected state always turns gray immediately even if recently moved
                freshMouse.Online=false;freshMouse.Fresh=false;freshMouse.ConnectionState="disconnected";
                Call(context,"ApplyWireless",new WirelessSnapshot {Schema=2,Generation=1,Complete=true,Devices=new[]{freshMouse}},true);
                Check(!context.ViewWirelessDevice(freshMouse,now).Fresh,"explicitly disconnected device turns gray immediately despite recent input");

                // 5. Cold disk-cache device (never confirmed live in this session) stays gray even on mouse movement
                var coldDisk=GenericBatteryWorker.Parse(Frame(13,1,Device("device-999999999999999999999999",PhysB,false,"mouse"))).Devices[0];
                coldDisk.Online=false;coldDisk.Fresh=false;coldDisk.SourceQuality="cached";coldDisk.MeasurementState="cached";coldDisk.ConnectionState="unconfirmed";coldDisk.ConfirmedAtUtc=now.AddMinutes(-20).ToString("o");
                context.WirelessDevices=new[]{coldDisk};
                context.HandleMouseActivity(new MouseActivitySource(PhysB,false,0x046D,0xC547,"mouse"));
                Check(!context.ViewWirelessDevice(coldDisk,now).Fresh,"unconfirmed cold disk-cache entry cannot claim live color before a real session read");
                Pump(delegate{return !context.GenericScanning;});
            }finally{if(context!=null)context.ExitThread();}
        }
    }
    [STAThread] static int Main(string[] args){
        if(args.Length>0&&args[0]=="-I"){FakeWorker();return 0;}
        var cached=typeof(DeviceSettings).GetField("current",BindingFlags.NonPublic|BindingFlags.Static);object previous=cached.GetValue(null);
        try{
            DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false});string root=Path.Combine(Path.GetFullPath(args.Length>0?args[0]:"tmp"),"activity-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            Policy();ClockRollbackAndNullGuards();Transport(root);Controller(root);BoundedFailures(root);DpiBusy(root);PassiveHoldKeyboardRenewalAndIsolation(root);BackgroundFullPollNotStarved(root);
            Console.WriteLine("PASS "+checks+" activity refresh policy/physical IPC/deferred/DPI-safety checks; no live input or HID access");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally{cached.SetValue(null,previous);}
    }
    static void ClockRollbackAndNullGuards(){
        using(var policy=new ActivityRefreshPolicy()){
            var t0=new DateTime(2026,12,10,12,0,0,DateTimeKind.Utc);
            Check(policy.Take(t0,null,delegate{return true;})==null,"Take tolerates null fresh predicate");
            Check(policy.Take(t0,delegate{return false;},null)==null,"Take tolerates null canStart predicate");
            Check(policy.NextDue(null)==null,"NextDue tolerates null canStart predicate");
            policy.Complete(new ActivityRefreshRequest(null,false,false,0),false,false,t0);

            Check(policy.Record(PhysA,false,false,t0),"records initial activity");
            var req=policy.Take(t0,delegate{return false;},delegate{return true;});
            Check(req!=null,"takes initial request");
            policy.Complete(req,false,false,t0);
            // Scheduled retry is due at t0 + 1500ms; rolling system clock back 1 hour must not stall retry for 1 hour.
            var rolled=t0.AddHours(-1);
            var retry=policy.Take(rolled,delegate{return false;},delegate{return true;});
            Check(retry!=null&&retry.Retry,"Take re-anchors retry Due after backward clock jump");
            policy.Complete(retry,true,false,t0);
            // Cooldown is t0 + 5s; rolling clock back 1 hour must clear future-stamped cooldown.
            Check(policy.Record(PhysA,false,false,rolled),"Record clears stale future cooldown after backward clock jump");
        }

        // TrayApp hardening regressions: Style.Round zero/NaN bounds, RFC 8259 Escape, surrogate-safe truncate, WithinCooldown clock rollback, and null ApplyWireless snapshot/elements.
        using(var pEmpty=Style.Round(new System.Drawing.RectangleF(0,0,0,10),4f))
        using(var pZeroRad=Style.Round(new System.Drawing.RectangleF(0,0,20,10),0f))
        using(var pNan=Style.Round(new System.Drawing.RectangleF(0,0,float.NaN,10),4f)){
            Check(pEmpty.PointCount==0&&pNan.PointCount==0&&pZeroRad.PointCount==4,"Style.Round guards zero/NaN bounds and zero radius without ArgumentException");
        }
        string esc=TrayContext.Escape("a\tb\0c\u001fd\"e\\f\r\ng");
        Check(esc=="a\\tb\\u0000c\\u001fd\\\"e\\\\f  g","TrayContext.Escape escapes all RFC 8259 control characters < 0x20");
        string trunc=TrayContext.SafeTruncate(new string('x',7)+"\uD83D\uDE80tail",8);
        Check(trunc==new string('x',7)&&!Char.IsSurrogate(trunc[trunc.Length-1]),"TrayContext.SafeTruncate preserves UTF-16 surrogate pair boundary");
        Check(TrayContext.SafeTruncate(null,10)=="","TrayContext.SafeTruncate tolerates null message");

        var tNow=new DateTime(2026,12,11,9,0,0,DateTimeKind.Utc);
        Check(TrayContext.WithinCooldown(tNow,tNow.AddSeconds(-1),3.0),"WithinCooldown holds within forward cooldown window");
        Check(!TrayContext.WithinCooldown(tNow,tNow.AddHours(1),3.0),"WithinCooldown expires immediately on backward clock rollback");
        Check(TrayContext.IsFreshCachedWirelessAge(tNow,tNow.AddSeconds(2)),"IsFreshCachedWirelessAge keeps cached battery within 5s NTP jitter");
        Check(!TrayContext.IsFreshCachedWirelessAge(tNow,tNow.AddSeconds(6)),"IsFreshCachedWirelessAge rejects timestamp more than 5s in the future");
        Check(!TrayContext.IsFreshCachedWirelessAge(tNow,tNow.AddHours(1)),"IsFreshCachedWirelessAge rejects far-future cache timestamp");
        Check(TrayContext.IsFreshCachedWirelessAge(tNow,tNow.AddDays(-7)),"IsFreshCachedWirelessAge keeps cache up to 7 days old");
        Check(!TrayContext.IsFreshCachedWirelessAge(tNow,tNow.AddDays(-7.1)),"IsFreshCachedWirelessAge expires cache older than 7 days");
        Check(!TrayContext.IsFreshCachedWirelessAge(tNow,DateTime.MinValue),"IsFreshCachedWirelessAge rejects MinValue timestamp");

        var autoSwitch=new HeadsetAutoSwitchPolicy();
        bool missing;
        autoSwitch.Evaluate("connect",false,true,true,true,false,"speaker",false,tNow,out missing);
        autoSwitch.RecordSwitch(tNow.AddHours(2));
        string switched=autoSwitch.Evaluate("connect",true,true,true,true,false,"speaker",false,tNow,out missing);
        Check(switched=="headset","HeadsetAutoSwitchPolicy recovers immediately on backward clock rollback");

        var nullOwner=new TrayContext(false,delegate{return new MouseSnapshot();},delegate{return null;});
        try{
            Call(nullOwner,"ApplyWireless",null,true);
            Call(nullOwner,"ApplyWireless",new WirelessSnapshot{Schema=2,Complete=true,Devices=new WirelessDevice[]{null},Health=new ReaderHealth[]{null}},true);
            Check(true,"ApplyWireless tolerates null snapshot and null elements in Devices/Health");
        }finally{nullOwner.ExitThread();}
    }
    static int FullPollRequests(string folder){
        return Array.FindAll(Requests(folder),delegate(string line){
            return line.Contains("\"command\":\"poll\"")&&!line.Contains("\"physicalId\":\"")&&!line.Contains("\"deviceId\":\"");
        }).Length;
    }
    static void BackgroundFullPollNotStarved(string root){
        // 1. #2675/#2206: Targeted physical poll (activityRefresh for mouse/keyboard) must NOT overwrite
        //    genericChecked or starve the next background full poll for headsets and other devices.
        string folder=MakeWorker(root,"stale-starve");
        using(var worker=new GenericBatteryWorker(folder,false,2500)){
            TrayContext context=null;DateTime now=DateTime.UtcNow;
            try{
                context=Context(worker,delegate{return new MouseSnapshot {Dpi=NativeDpi(),Battery=new BatteryReading {Percent=60,TimestampUtc=now}};},delegate{return now;});
                context.IsFullscreenBusy=delegate{return false;};
                Pump(delegate{return !context.GenericScanning&&!context.IsRefreshing&&context.WirelessDevices.Length==2;});
                int fullBefore=FullPollRequests(folder);
                DateTime oldFullStart=DateTime.UtcNow.AddSeconds(-58);
                Set(context,"genericChecked",oldFullStart);
                context.WirelessDevices[0].Fresh=false;
                context.HandleMouseActivity(Source(PhysA));
                Pump(delegate{return !context.GenericScanning&&Policy(context).Pending==0;});
                Check(PhysicalRequests(folder,PhysA)==1,"targeted activity refresh ran for mouse");
                Check((DateTime)Field(context,"genericChecked")==oldFullStart,"targeted physical poll leaves full-poll genericChecked untouched");
                var timer=(System.Windows.Forms.Timer)Field(context,"refresh");
                Call(timer,"OnTick",EventArgs.Empty);
                Pump(delegate{return !context.GenericScanning&&!context.IsRefreshing;});
                Check(FullPollRequests(folder)==fullBefore+1,"background refresh tick runs full poll right after targeted physical poll without starving headsets");

                // 2. Slow full poll (e.g. 8s duration at BackgroundSeconds=60) never self-collides with refresh.Tick:
                //    genericChecked is anchored to full-poll start (-57s >= 55s) even though genericFullCompleted was -49s (< 55s).
                fullBefore=FullPollRequests(folder);
                Set(context,"genericChecked",DateTime.UtcNow.AddSeconds(-57));
                Set(context,"genericFullCompleted",DateTime.UtcNow.AddSeconds(-49));
                Call(timer,"OnTick",EventArgs.Empty);
                Pump(delegate{return !context.GenericScanning&&!context.IsRefreshing;});
                Check(FullPollRequests(folder)==fullBefore+1,"slow full poll (completed 49s ago, started 57s ago) still dispatches on 60s background tick");

                // While panelOpen=true, liveSync still respects 7.5s post-completion cooldown via genericFullCompleted.
                fullBefore=FullPollRequests(folder);
                Set(context,"panelOpen",true);
                Set(context,"genericChecked",DateTime.UtcNow.AddSeconds(-12));
                Set(context,"genericFullCompleted",DateTime.UtcNow.AddSeconds(-2));
                Call(context,"RequestWirelessRead",false,null,null,false);
                Check(!context.GenericScanning&&FullPollRequests(folder)==fullBefore,"open-panel cooldown still waits 7.5s after genericFullCompleted");
                Set(context,"panelOpen",false);
            }finally{if(context!=null)context.ExitThread();}
        }

        // 3. #2675: Single-mouse DPI write must NOT overwrite genericChecked, and a background refresh tick
        //    arriving while a DPI write holds genericBusy queues a background full poll instead of dropping the round.
        string dpiFolder=MakeWorker(root,"dpi");
        using(var worker=new GenericBatteryWorker(dpiFolder,false,3000)){
            TrayContext context=null;DateTime now=DateTime.UtcNow;
            try{
                context=Context(worker,delegate{return new MouseSnapshot {Dpi=NativeDpi(),Battery=new BatteryReading {Percent=60,TimestampUtc=now}};},delegate{return now;});
                context.IsFullscreenBusy=delegate{return false;};
                Pump(delegate{return !context.GenericScanning&&!context.IsRefreshing;});
                int fullBefore=FullPollRequests(dpiFolder);
                DateTime oldFullStart=DateTime.UtcNow.AddSeconds(-58);
                Set(context,"genericChecked",oldFullStart);
                context.SelectWirelessDpi(IdA,Token,800);
                Pump(delegate{return File.Exists(Path.Combine(dpiFolder,"write-entered"));});
                var timer=(System.Windows.Forms.Timer)Field(context,"refresh");
                Call(timer,"OnTick",EventArgs.Empty);
                Check((bool)Field(context,"genericQueuedBackground"),"background refresh tick during in-flight DPI write queues background full poll instead of dropping round");
                File.WriteAllText(Path.Combine(dpiFolder,"release-write"),"go");
                Pump(delegate{return !context.GenericScanning&&!(bool)Field(context,"genericQueuedBackground");});
                Check(FullPollRequests(dpiFolder)==fullBefore+1,"queued background full poll runs immediately after DPI write completes without being starved");
            }finally{
                File.WriteAllText(Path.Combine(dpiFolder,"release-write"),"go");
                if(context!=null)context.ExitThread();
            }
        }
    }
}
