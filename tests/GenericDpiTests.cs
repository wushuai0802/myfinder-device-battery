using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// The portable "python.exe" below is a copy of this fixture. It speaks JSON
// only, never loads the engine, imports a provider, or opens a HID endpoint.
static class GenericDpiTests {
    const string IdA="device-000000000000000000000001",IdB="device-000000000000000000000002";
    static readonly string TokenA=new string('a',64),TokenB=new string('b',64);
    const BindingFlags Private=BindingFlags.NonPublic|BindingFlags.Instance;
    static int checks;
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);checks++;}
    static void Pump(Func<bool> done){var deadline=DateTime.UtcNow.AddSeconds(7);while(!done()&&DateTime.UtcNow<deadline){Application.DoEvents();Thread.Sleep(5);}Check(done(),"fake operation finishes within its deadline");}
    static string Q(string value){return "\""+value+"\"";}
    static string Device(string id,string token,int current=400,bool canSet=true,string provider="logitech",string kind="mouse",string stages="400,800,1600",string stamp=null){
        stamp=stamp??DateTime.UtcNow.ToString("o");
        return "{\"id\":"+Q(id)+",\"name\":\"Fixture GPW\",\"kind\":"+Q(kind)+",\"provider\":"+Q(provider)+",\"percent\":80,\"fresh\":true,\"online\":true,\"sourceQuality\":\"device\",\"connectionState\":\"connected\",\"confirmedAtUtc\":"+Q(stamp)+",\"dpi\":{\"supported\":true,\"canSet\":"+canSet.ToString().ToLower()+",\"current\":"+current+",\"stages\":["+stages+"],\"stageSource\":\"quick\",\"checkedAtUtc\":"+Q(stamp)+",\"targetToken\":"+Q(token)+",\"error\":null}}";
    }
    static string Frame(long request=1,int generation=1,string devices=null,string result=null){return "{\"schema\":2,\"requestId\":"+request+",\"generation\":"+generation+",\"complete\":true,\"nativeMousePresent\":true,\"providerCount\":26,\"devices\":["+(devices??Device(IdA,TokenA))+"],\"health\":[],\"errors\":[]"+(result==null?"":",\"dpiResult\":"+result)+"}";}
    static object Field(object value,string name){return value.GetType().GetField(name,Private).GetValue(value);}
    static void SetField(object value,string name,object field){value.GetType().GetField(name,Private).SetValue(value,field);}
    static object Call(object value,string name,params object[] args){return value.GetType().GetMethod(name,Private).Invoke(value,args);}
    static string MakeWorker(string root,string mode){
        string folder=Path.Combine(root,mode+"-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(Path.Combine(folder,"runtime"));
        File.Copy(Assembly.GetExecutingAssembly().Location,Path.Combine(folder,"runtime","python.exe"));File.WriteAllText(Path.Combine(folder,"server.py"),"# fixture only: no hardware");return folder;
    }
    static int WriteCount(string root){string path=Path.Combine(root,"writes.log");return File.Exists(path)?File.ReadAllLines(path).Length:0;}
    static void Release(string root,string gate){File.WriteAllText(Path.Combine(root,"release-"+gate),"go");}
    static void ParserAndCache(string root){
        var device=GenericBatteryWorker.Parse(Frame()).Devices[0];
        Check(device.Dpi.Supported&&device.Dpi.CanSet&&device.Dpi.Current==400&&device.Dpi.TargetToken==TokenA&&device.Dpi.Stages.Length==3,"valid live DPI capability is parsed independently of native ATK state");
        string compx=Device(IdA,TokenA,provider:"pulsar").Replace("\"stageSource\":\"quick\"","\"stageSource\":\"onboard\"");
        var onboard=GenericBatteryWorker.Parse(Frame(devices:compx)).Devices[0];
        Check(onboard.Dpi.Supported&&onboard.Dpi.CanSet&&onboard.Dpi.StageSource=="onboard","pulsar onboard stages survive the generic parser and write gate");
        var pack=GenericBatteryWorker.Parse(Frame(devices:compx.Replace("\"dpi\":","\"modelSource\":\"pack\",\"dpi\":"))).Devices[0];
        Check(!pack.Dpi.Supported&&!pack.Dpi.CanSet&&pack.Dpi.TargetToken==null,"pack-origin pulsar devices cannot expose a DPI write lease");
        Check(!GenericBatteryWorker.Parse(Frame(devices:Device(IdA,TokenA,provider:"pulsar"))).Devices[0].Dpi.CanSet,"pulsar cannot advertise software quick DPI");
        string familiesOnboard=Device(IdA,TokenA,provider:"families").Replace("\"stageSource\":\"quick\"","\"stageSource\":\"onboard\"");
        string bound=Frame(devices:familiesOnboard.Replace("\"dpi\":","\"modelSource\":\"pack\",\"packVersion\":4,\"modelReference\":\"family:dareu_jm_24g\",\"packControlOps\":[\"set_dpi\"],\"dpi\":"))
            .Replace("\"schema\":2","\"schema\":2,\"devicePack\":{\"loaded\":true,\"loader\":2,\"version\":4}");
        Check(GenericBatteryWorker.Parse(bound).Devices[0].Dpi.CanSet,"bound pack adapter may activate onboard stage");
        Check(!GenericBatteryWorker.Parse(bound.Replace("\"version\":4","\"version\":5")).Devices[0].Dpi.CanSet,"stale pack adapter cannot switch");
        Check(GenericBatteryWorker.Parse(Frame(devices:familiesOnboard)).Devices[0].Dpi.CanSet,"families onboard stages survive the generic parser and write gate");
        Check(!GenericBatteryWorker.Parse(Frame(devices:Device(IdA,TokenA,provider:"families"))).Devices[0].Dpi.CanSet,"families cannot advertise software quick DPI");
        foreach(string brand in new[]{"razer","mchose","asus","asus_omni","lamzu","gwolves"}){
            Check(GenericBatteryWorker.Parse(Frame(devices:Device(IdA,TokenA,provider:brand))).Devices[0].Dpi.CanSet,brand+" quick DPI is accepted by host gate");
            string brandOnboard=Device(IdA,TokenA,provider:brand).Replace("\"stageSource\":\"quick\"","\"stageSource\":\"onboard\"");
            Check(GenericBatteryWorker.Parse(Frame(devices:brandOnboard)).Devices[0].Dpi.CanSet,brand+" onboard DPI is accepted by host gate");
        }
        string readOnlyGpw=Device(IdA,null,1600,false,"logitech","mouse","400,800,1600,3200").Replace("\"stageSource\":\"quick\"","\"stageSource\":\"onboard\"").Replace("\"targetToken\":\"\"","\"targetToken\":null");
        var parsedReadOnly=GenericBatteryWorker.Parse(Frame(devices:readOnlyGpw)).Devices[0];
        Check(parsedReadOnly.Dpi.Supported&&!parsedReadOnly.Dpi.CanSet&&parsedReadOnly.Dpi.Current==1600&&parsedReadOnly.Dpi.Stages.Length==4&&parsedReadOnly.Dpi.TargetToken==null&&WirelessLayout.DpiFresh(parsedReadOnly)&&WirelessLayout.DpiSubtitle(parsedReadOnly,null,null)=="DPI · 1600","read-only onboard DPI preserves live current value and stages without a write lease");
        string original=device.Key;device.Dpi.Current=800;Check(device.Key!=original,"DPI changes participate in the wireless presentation key");
        foreach(string body in new[]{Device(IdA,TokenA,400,true,"logitech","mouse","400,400,800"),Device(IdA,TokenA,400,true,"logitech","mouse","0,800"),Device(IdA,TokenA,400,true,"logitech","mouse","50,100,200,400,800,1600,3200,6400,12800"),Device(IdA,"bad"),Device(IdA,TokenA,400,true,"bluetooth"),Device(IdA,TokenA,400,true,"xinput"),Device(IdA,TokenA,400,true,"standard_hid"),Device(IdA,TokenA,400,true,"unknown"),Device(IdA,TokenA,400,true,"logitech","keyboard"),Device(IdA,TokenA,1),Device(IdA,TokenA,400,true,"logitech","mouse","400,800",DateTime.UtcNow.AddMinutes(-2).ToString("o")),Device(IdA,TokenA,400,true,"logitech","mouse","400,800",DateTime.UtcNow.AddMinutes(1).ToString("o"))}){
            var invalid=GenericBatteryWorker.Parse(Frame(1,1,body)).Devices[0];Check(!invalid.Dpi.CanSet&&invalid.Dpi.TargetToken==null,"invalid, stale or unsupported DPI capability loses its write lease");
        }
        var offline=GenericBatteryWorker.Parse(Frame().Replace("\"online\":true","\"online\":false")).Devices[0];Check(!offline.Dpi.CanSet&&offline.Dpi.TargetToken==null,"offline snapshots cannot preserve DPI write capability");
        var failed=GenericBatteryWorker.Parse(Frame().Replace("\"error\":null","\"error\":\"read_failed\"")).Devices[0];Check(!failed.Dpi.CanSet&&failed.Dpi.TargetToken==null,"failed DPI reads cannot preserve their token");
        var live=GenericBatteryWorker.Parse(Frame()).Devices[0];string cache=ReadingCache.EncodeWireless(new[]{live});
        Check(!cache.Contains(TokenA)&&cache.Contains("\"canSet\":false"),"serializing historical readings never exports an actionable DPI token or capability");
        string path=Path.Combine(root,"cache.json");File.WriteAllText(path,cache);var restored=ReadingCache.LoadWireless(path);
        Check(restored.Length==1&&restored[0].Dpi!=null&&!restored[0].Dpi.CanSet&&restored[0].Dpi.TargetToken==null&&!restored[0].Online,"reading cache reload remains read-only even with a recent DPI timestamp");
        Check(live.BatteryCacheCopy().Dpi==null&&live.Dpi.CanSet,"in-memory battery history also strips DPI without mutating the live model");
    }
    static void Transport(string root){
        string folder=MakeWorker(root,"normal");
        using(var worker=new GenericBatteryWorker(folder,false,2000)){
            Check(worker.SetDpi(IdA,TokenA,800,400).DpiResult.Success==false&&Field(worker,"process")==null,"writing cannot start a worker or invent a lease before a poll");
            var initial=worker.Poll();Check(initial.Error==null&&initial.Devices[0].Dpi.CanSet,"live poll grants a lease for the current worker lifetime");
            Check(!worker.SetDpi(IdA,TokenA,900,400).DpiResult.Success&&WriteCount(folder)==0,"unsupported values never reach the fake child");
            Check(!worker.SetDpi(IdA,TokenB,800,400).DpiResult.Success&&WriteCount(folder)==0,"mismatched target tokens cannot reach the child");
            Check(!worker.SetDpi(IdA,TokenA,800,800).DpiResult.Success&&WriteCount(folder)==0,"mismatched expected current DPI is rejected before dispatch");
            var changed=worker.SetDpi(IdA,TokenA,800,400);Check(changed.DpiResult.Success&&changed.DpiResult.ConfirmedDpi==800&&changed.Devices[0].Dpi.Current==800&&WriteCount(folder)==1,"one typed set_dpi command succeeds only with matching confirmed full readback");
            var restore=worker.SetDpi(IdA,TokenA,400,800);Check(restore.DpiResult.Success&&restore.Devices[0].Dpi.Current==400&&WriteCount(folder)==2,"a subsequent user command uses the newly confirmed current value");
            worker.Reset();Check(!worker.SetDpi(IdA,TokenA,800,400).DpiResult.Success&&Field(worker,"process")==null,"reset drops leases and forbids writes before another poll");
        }
        foreach(string mode in new[]{"bad-token","bad-provider","bad-kind","bad-cap","bad-stage"}){
            folder=MakeWorker(root,mode);using(var worker=new GenericBatteryWorker(folder,false,2000)){
                worker.Poll();var result=worker.SetDpi(IdA,TokenA,800,400);
                Check(!result.DpiResult.Success&&result.DpiResult.OutcomeUnknown&&WriteCount(folder)==1,mode+" success claim cannot bypass snapshot target, capability or stage validation");
                Check(!worker.SetDpi(IdA,TokenA,800,400).DpiResult.Success&&WriteCount(folder)==1,mode+" unconfirmed result never retries its write");
            }
        }
        folder=MakeWorker(root,"timeout");using(var worker=new GenericBatteryWorker(folder,false,600)){
            worker.Poll();var result=worker.SetDpi(IdA,TokenA,800,400);Check(result.DpiResult.OutcomeUnknown&&!result.DpiResult.Success&&WriteCount(folder)==1,"timed-out write stays unknown and is issued only once");
            Check(!worker.SetDpi(IdA,TokenA,800,400).DpiResult.Success&&WriteCount(folder)==1,"timeout requires a fresh poll before any later user write");
        }
    }
    static void QueryWaitDoesNotCrossLifetime(string root){
        string folder=MakeWorker(root,"normal");using(var worker=new GenericBatteryWorker(folder,false,2000)){
            int first=worker.Poll().Generation;object gate=Field(worker,"query");WirelessSnapshot result=null;
            var caller=new Thread(delegate(){result=worker.SetDpi(IdA,TokenA,800,400);});caller.IsBackground=true;
            Monitor.Enter(gate);
            try{
                caller.Start();Pump(delegate{return (caller.ThreadState&System.Threading.ThreadState.WaitSleepJoin)!=0;});
                worker.Reset();Check(worker.Poll().Generation!=first,"fixture restarts its child with the same stable target token and current DPI");
            }finally{Monitor.Exit(gate);}
            Pump(delegate{return caller.Join(0);});Check(result!=null&&!result.DpiResult.Success&&WriteCount(folder)==0,"a queued worker call cannot use a new lifetime's matching-looking lease");
        }
    }
    static void CompXTransport(string root){
        foreach(string mode in new[]{"compx","compx-swap"}){
            string folder=MakeWorker(root,mode);using(var worker=new GenericBatteryWorker(folder,false,2000)){
                var initial=worker.Poll();Check(initial.Devices[0].Dpi.CanSet&&initial.Devices[0].Provider=="pulsar","pulsar poll grants an onboard lease");
                Check(!worker.SetDpi(IdA,TokenB,800,400).DpiResult.Success&&!worker.SetDpi(IdA,TokenA,800,800).DpiResult.Success&&WriteCount(folder)==0,"pulsar stale token and expected value never dispatch");
                var result=worker.SetDpi(IdA,TokenA,800,400);
                if(mode=="compx"){
                    Check(result.DpiResult.Success&&result.Devices[0].Dpi.Current==800&&WriteCount(folder)==1,"pulsar confirmed onboard switch passes IPC readback validation");
                    Check(worker.SetDpi(IdA,TokenA,400,800).DpiResult.Success&&WriteCount(folder)==2,"pulsar next user action uses newly confirmed current DPI");
                }else Check(!result.DpiResult.Success&&result.DpiResult.OutcomeUnknown&&WriteCount(folder)==1,"a supported provider swap cannot confirm the former provider's write");
            }
        }
    }
    static void UnconfirmedTerminationQuarantines(string root){
        string folder=MakeWorker(root,"normal");bool confirm=false;
        using(var worker=new GenericBatteryWorker(folder,false,2000,delegate(Process child){if(!confirm)return false;try{if(!child.HasExited)child.Kill();return child.WaitForExit(1000);}catch(InvalidOperationException){return true;}})){
            worker.Poll();var old=(Process)Field(worker,"process");worker.Reset();
            Check(Object.ReferenceEquals(Field(worker,"process"),old)&&(bool)Field(worker,"quarantined"),"unconfirmed termination retains and quarantines the old process reference");
            Check(worker.Poll().Error!=null&&Object.ReferenceEquals(Field(worker,"process"),old),"quarantine prevents creating a replacement worker while termination is unconfirmed");
            Check(!worker.SetDpi(IdA,TokenA,800,400).DpiResult.Success&&WriteCount(folder)==0,"quarantine forbids DPI writes even with a matching old token");
            confirm=true;Check(worker.Poll().Error==null&&!Object.ReferenceEquals(Field(worker,"process"),old),"a confirmed exit permits a fresh read and a new worker lifetime");
        }
    }
    static DpiConfig NativeDpi(){var dpi=new DpiConfig {DeviceKey=MouseBattery.DeviceKey("fixture-native"),ActiveStage=0,TimestampUtc=DateTime.UtcNow};dpi.Stages.Add(new DpiStage {XDpi=1200,YDpi=1200});return dpi;}
    static TrayContext Context(GenericBatteryWorker worker,Action nativeWrite){return new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Dpi=NativeDpi(),Battery=battery?new BatteryReading {Percent=60,TimestampUtc=DateTime.UtcNow}:null};},delegate(int stage){nativeWrite();return NativeDpi();},null,null,false,null,null,null,delegate{return false;},null,worker);}
    static void Controller(string root){
        string folder=MakeWorker(root,"wait-write");using(var worker=new GenericBatteryWorker(folder,false,2000)){
            TrayContext context=null;int nativeWrites=0;
            try{
                context=Context(worker,delegate{nativeWrites++;});Pump(delegate{return !context.GenericScanning&&context.WirelessDevices.Length==2&&context.Dpi!=null;});var native=context.Dpi;
                context.SelectWirelessDpi(IdA,TokenA,800);Pump(delegate{return File.Exists(Path.Combine(folder,"write-entered"));});
                Check(context.DesiredWirelessDpi(IdA,TokenA)==800&&!context.CanSetWirelessDpi(IdA,TokenA)&&context.WirelessDevices[0].Dpi.Current==400,"pending feedback preserves the old confirmed DPI and disables repeated writes to the same device");
                context.SelectWirelessDpi(IdA,TokenA,1600);context.SelectWirelessDpi(IdB,TokenB,1600);
                Check(context.DesiredWirelessDpi(IdA,TokenA)==800&&context.DesiredWirelessDpi(IdB,TokenB)==1600,"another device has its own immutable pending target without rewriting the active action");
                Release(folder,"write");Pump(delegate{return !context.GenericScanning&&!context.DesiredWirelessDpi(IdB,TokenB).HasValue;});
                Check(WriteCount(folder)==2&&context.WirelessDevices[0].Dpi.Current==800&&context.WirelessDevices[1].Dpi.Current==1600,"two independent generic devices serialize their own value and target through one worker");
                Check(nativeWrites==0&&Object.ReferenceEquals(context.Dpi,native)&&context.Dpi.Stages[0].XDpi==1200,"generic DPI never calls the native ATK selector or replaces owner.Dpi");
            }finally{Release(folder,"write");if(context!=null)context.ExitThread();}
        }
        folder=MakeWorker(root,"unknown");using(var worker=new GenericBatteryWorker(folder,false,2000)){
            TrayContext context=null;
            try{
                context=Context(worker,delegate{throw new Exception("Native DPI writer must not run");});Pump(delegate{return !context.GenericScanning&&context.WirelessDevices.Length==2;});
                context.SelectWirelessDpi(IdA,TokenA,800);Pump(delegate{return File.Exists(Path.Combine(folder,"write-entered"));});context.SelectWirelessDpi(IdB,TokenB,1600);Release(folder,"write");
                Pump(delegate{return !context.GenericScanning&&context.CanSetWirelessDpi(IdA,TokenA);});
                Check(WriteCount(folder)==1&&context.WirelessDevices[0].Dpi.Current==800&&context.WirelessDevices[1].Dpi.Current==400&&!context.DesiredWirelessDpi(IdB,TokenB).HasValue,"unknown result clears every queued write and performs only a read reconciliation");
                var last=(WirelessDpiResult)Field(context,"lastWirelessDpiResult");Check(last!=null&&last.OutcomeUnknown&&!last.Success,"read reconciliation does not rewrite the original unknown action as success");
            }finally{Release(folder,"write");if(context!=null)context.ExitThread();}
        }
        foreach(bool restart in new[]{false,true}){
            folder=MakeWorker(root,"normal");using(var worker=new GenericBatteryWorker(folder,false,2000)){
                TrayContext context=null;
                try{
                    context=Context(worker,delegate{throw new Exception("Native DPI writer must not run");});Pump(delegate{return !context.GenericScanning&&context.WirelessDevices.Length==2;});
                    SetField(context,"genericBusy",1);context.SelectWirelessDpi(IdA,TokenA,800);Check(context.DesiredWirelessDpi(IdA,TokenA)==800,"fixture queues a click behind an active generic operation");
                    WirelessSnapshot next;if(restart){worker.Reset();next=worker.Poll();}else next=GenericBatteryWorker.Parse(Frame(9,context.WirelessDevices.Length>0?(int)Field(context,"wirelessDpiGeneration"):1,Device(IdA,TokenB)+","+Device(IdB,TokenB)));
                    Call(context,"ApplyWireless",next,true);SetField(context,"genericBusy",0);Call(context,"ContinueWirelessQueue");
                    Check(WriteCount(folder)==0&&!context.DesiredWirelessDpi(IdA,TokenA).HasValue,restart?"a new snapshot generation cancels old pending actions even when token/current are unchanged":"a changed physical token cancels a queued action before dispatch");
                }finally{if(context!=null)context.ExitThread();}
            }
        }
    }
    static long Number(string json,string field){return Int64.Parse(Regex.Match(json,"\""+field+"\":([0-9]+)").Groups[1].Value);}
    static string Text(string json,string field){return Regex.Match(json,"\""+field+"\":\"([^\"]*)\"").Groups[1].Value;}
    static void Gate(string root,string gate){File.WriteAllText(Path.Combine(root,gate+"-entered"),"ready");var until=DateTime.UtcNow.AddSeconds(6);while(!File.Exists(Path.Combine(root,"release-"+gate))&&DateTime.UtcNow<until)Thread.Sleep(5);}
    static void FakeWorker(){
        string folder=Directory.GetParent(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).FullName;string mode=Path.GetFileName(folder);int a=400,b=400;
        using(var input=new StreamReader(Console.OpenStandardInput(),Encoding.UTF8))using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)) {AutoFlush=true}){
            string line;while((line=input.ReadLine())!=null){
                long request=Number(line,"requestId");int generation=(int)Number(line,"generation");string command=Text(line,"command");string result=null,token=TokenA,provider="logitech",kind="mouse",stages="400,800,1600";bool canSet=true;
                if(command=="set_dpi"){
                    File.AppendAllText(Path.Combine(folder,"writes.log"),line+Environment.NewLine);
                    if(mode.StartsWith("timeout")){Thread.Sleep(30000);return;}
                    if(mode.StartsWith("wait-write")||mode.StartsWith("unknown"))Gate(folder,"write");
                    int dpi=(int)Number(line,"dpi");string id=Text(line,"deviceId"),submitted=Text(line,"targetToken");if(id==IdA)a=dpi;else b=dpi;
                    bool unknown=mode.StartsWith("unknown");result="{\"deviceId\":"+Q(id)+",\"targetToken\":"+Q(submitted)+",\"requestedDpi\":"+dpi+",\"confirmedDpi\":"+dpi+",\"success\":"+(!unknown).ToString().ToLower()+",\"outcomeUnknown\":"+unknown.ToString().ToLower()+",\"error\":"+(unknown?"\"outcome_unknown\"":"null")+",\"checkedAtUtc\":"+Q(DateTime.UtcNow.ToString("o"))+"}";
                    if(mode.StartsWith("bad-token"))token=TokenB;if(mode.StartsWith("bad-provider"))provider="other";if(mode.StartsWith("bad-kind"))kind="keyboard";if(mode.StartsWith("bad-cap")||unknown)canSet=false;if(mode.StartsWith("bad-stage"))stages="400,1600";
                    if(mode.StartsWith("value-mode-rotate")){token=TokenB;stages="400,"+dpi+",1600";}
                }
                string devices=Device(IdA,token,a,canSet,provider,kind,stages)+","+Device(IdB,TokenB,b);
                if(mode.StartsWith("compx")){
                    devices=devices.Replace("\"provider\":\"logitech\"","\"provider\":\"pulsar\"").Replace("\"stageSource\":\"quick\"","\"stageSource\":\"onboard\"");
                    if(mode.StartsWith("compx-swap")&&command=="set_dpi")devices=devices.Replace("\"provider\":\"pulsar\"","\"provider\":\"logitech\"");
                }
                if(mode.StartsWith("value-mode")){
                    devices=devices.Replace("\"canSet\":true","\"canSet\":true,\"canEditValue\":true,\"minDpi\":100,\"maxDpi\":20000,\"stepDpi\":50");
                }
                output.WriteLine(Frame(request+100,generation,devices,result));output.WriteLine(Frame(request,generation,devices,result));
            }
        }
    }
    static void ContractACustomDpiAndBudsParsing(string root){
        string stamp=DateTime.UtcNow.ToString("o");
        // 1. Contract A custom DPI value fields + duplicate stage tolerance when canEditValue==true
        string editableJson="{\"id\":"+Q(IdA)+",\"name\":\"Razer Viper V3 Pro\",\"kind\":\"mouse\",\"provider\":\"razer\",\"percent\":82,\"fresh\":true,\"online\":true,\"sourceQuality\":\"device\",\"connectionState\":\"connected\",\"confirmedAtUtc\":"+Q(stamp)+",\"dpi\":{\"supported\":true,\"canSet\":true,\"canEditValue\":true,\"current\":1600,\"stages\":[800,1600,1600,3200],\"activeStageIndex\":1,\"minDpi\":100,\"maxDpi\":20000,\"stepDpi\":50,\"stageSource\":\"onboard\",\"checkedAtUtc\":"+Q(stamp)+",\"targetToken\":"+Q(TokenA)+",\"error\":null}}";
        var edDev=GenericBatteryWorker.Parse(Frame(1,1,editableJson)).Devices[0];
        Check(edDev.Dpi!=null&&edDev.Dpi.CanSet&&edDev.Dpi.CanEditValue&&edDev.Dpi.EffectiveMinDpi==100&&edDev.Dpi.EffectiveMaxDpi==20000&&edDev.Dpi.EffectiveStepDpi==50&&edDev.Dpi.ActiveStageIndex==1,"Contract A editable DPI fields parse cleanly including duplicate stages");
        Check(edDev.Dpi.CanEditCustomValue(edDev,TokenA)&&edDev.Dpi.SnapToStep(1624)==1600&&edDev.Dpi.SnapToStep(1626)==1650,"CanEditCustomValue and SnapToStep behave accurately");
        string edCache=ReadingCache.EncodeWireless(new[]{edDev});
        Check(!edCache.Contains("\"canEditValue\":true")&&!edCache.Contains(TokenA),"ReadingCache never exports canEditValue=true or targetToken");

        // Old engine without canEditValue defaults CanEditValue=false cleanly
        var oldDev=GenericBatteryWorker.Parse(Frame()).Devices[0];
        Check(oldDev.Dpi!=null&&!oldDev.Dpi.CanEditValue&&!oldDev.Dpi.CanEditCustomValue(oldDev,TokenA),"legacy engine without canEditValue safely defaults CanEditValue=false");

        // 2. InlineDpiEditValidator & headless InlineDpiEditPopup commit/cancel
        int snapped;bool wasSnapped;string err;
        Check(!InlineDpiEditValidator.TryValidate("abc",100,20000,50,out snapped,out wasSnapped,out err)&&!String.IsNullOrEmpty(err),"validator rejects non-integer input");
        Check(!InlineDpiEditValidator.TryValidate("50",100,20000,50,out snapped,out wasSnapped,out err),"validator rejects value below minDpi");
        Check(!InlineDpiEditValidator.TryValidate("25000",100,20000,50,out snapped,out wasSnapped,out err),"validator rejects value above maxDpi");
        Check(InlineDpiEditValidator.TryValidate("1620",100,20000,50,out snapped,out wasSnapped,out err)&&snapped==1600&&wasSnapped,"validator snaps in-range value to nearest stepDpi");
        Check(InlineDpiEditValidator.TryValidate("1600",100,20000,50,out snapped,out wasSnapped,out err)&&snapped==1600&&!wasSnapped,"validator accepts exact step value without snap flag");

        int committedVal=0;bool cancelled=false;
        using(var pop=new InlineDpiEditPopup(new System.Drawing.Rectangle(100,100,60,24),1600,100,20000,50,true,1.5f,delegate(int v,bool s){committedVal=v;},delegate{cancelled=true;})){
            pop.InputText="1850";
            Check(pop.IsInputValid&&pop.CommitAndClose()&&committedVal==1850&&!cancelled,"InlineDpiEditPopup commits valid input at 150% DPI");
        }
        using(var pop2=new InlineDpiEditPopup(new System.Drawing.Rectangle(100,100,60,24),1600,100,20000,50,false,1.0f,delegate(int v,bool s){committedVal=-1;},delegate{cancelled=true;})){
            pop2.InputText="99999";
            Check(!pop2.IsInputValid&&!pop2.CommitAndClose(),"InlineDpiEditPopup blocks commit on out-of-range value");
            pop2.CancelAndClose();
            Check(cancelled&&committedVal==1850,"InlineDpiEditPopup cancels cleanly with zero writes");
        }

        // 3. Contract B earbuds + buds triple battery & phone kind parsing
        string budsJson="{\"id\":"+Q(IdA)+",\"name\":\"AirPods Pro\",\"kind\":\"earbuds\",\"provider\":\"airpods_ble\",\"transport\":\"BLE 广播\",\"percent\":75,\"fresh\":true,\"online\":true,\"sourceQuality\":\"device\",\"connectionState\":\"connected\",\"confirmedAtUtc\":"+Q(stamp)+",\"buds\":{\"left\":80,\"right\":75,\"case\":92,\"leftCharging\":false,\"rightCharging\":false,\"caseCharging\":true,\"leftInCase\":false,\"rightInCase\":false}}";
        string phoneJson="{\"id\":"+Q(IdB)+",\"name\":\"Pixel 9 Pro\",\"kind\":\"phone\",\"provider\":\"phone_link\",\"transport\":\"手机连接\",\"percent\":64,\"fresh\":true,\"online\":true,\"sourceQuality\":\"device\",\"connectionState\":\"connected\",\"confirmedAtUtc\":"+Q(stamp)+"}";
        var bSnap=GenericBatteryWorker.Parse(Frame(2,1,budsJson+","+phoneJson));
        Check(bSnap.Devices.Length==2&&bSnap.Devices[0].Kind=="earbuds"&&bSnap.Devices[0].Buds!=null&&bSnap.Devices[0].Buds.Left==80&&bSnap.Devices[0].Buds.Right==75&&bSnap.Devices[0].Buds.Case==92&&bSnap.Devices[0].Buds.CaseCharging,"Contract B earbuds and buds triple battery parse accurately");
        Check(bSnap.Devices[0].Buds.FormatTripleSummary().Contains("左 80%")&&bSnap.Devices[0].Buds.FormatTripleSummary().Contains("右 75%")&&bSnap.Devices[0].Buds.FormatTripleSummary().Contains("盒 92%"),"buds triple summary formats L/R/Case cleanly");
        Check(bSnap.Devices[1].Kind=="phone"&&bSnap.Devices[1].Buds==null,"Contract B phone kind parses with null buds");

        // 4. Value-mode transport & step_adjusted acceptance
        string folder=MakeWorker(root,"value-mode");
        using(var worker=new GenericBatteryWorker(folder,false,2000)){
            var init=worker.Poll();
            Check(init.Devices[0].Dpi.CanEditValue,"value-mode worker poll exposes CanEditValue");
            Check(!worker.SetDpi(IdA,TokenA,25000,400,"value",0).DpiResult.Success&&WriteCount(folder)==0,"out-of-range value write rejected before dispatch");
            var res=worker.SetDpi(IdA,TokenA,1850,400,"value",1);
            Check(res.DpiResult.Success&&res.DpiResult.ConfirmedDpi==1850&&res.Devices[0].Dpi.Current==1850&&WriteCount(folder)==1,"Contract A mode=value write succeeds with confirmed readback");
        }
        // 5. Value-mode token rotation (onboard stages change -> new targetToken -> lease rotates cleanly)
        string rotFolder=MakeWorker(root,"value-mode-rotate");
        using(var worker=new GenericBatteryWorker(rotFolder,false,2000)){
            var init=worker.Poll();
            Check(init.Devices[0].Dpi.TargetToken==TokenA&&init.Devices[0].Dpi.CanEditValue,"value-mode-rotate starts with TokenA");
            var res=worker.SetDpi(IdA,TokenA,1850,400,"value",1);
            Check(res.DpiResult.Success&&res.DpiResult.TargetToken==TokenA&&res.Devices[0].Dpi.TargetToken==TokenB&&res.Devices[0].Dpi.Current==1850&&WriteCount(rotFolder)==1,"value-mode edit accepts rotated valid device targetToken without killing engine");
            Check(!worker.SetDpi(IdA,TokenA,1600,1850,"stage",null).DpiResult.Success&&WriteCount(rotFolder)==1,"stale TokenA is rejected after rotation");
            var followUp=worker.SetDpi(IdA,TokenB,1600,1850,"stage",null);
            Check(followUp.DpiResult.Success&&followUp.Devices[0].Dpi.Current==1600&&WriteCount(rotFolder)==2,"subsequent stage switch succeeds using newly rotated TokenB lease");
        }
    }
    static void GenericBatteryHardeningGuards(){
        // 1. Trailing-newline IPC injection rejected by strict \A...\z device/token regexes
        Check(GenericBatteryWorker.IsValidDeviceId(IdA),"IsValidDeviceId accepts canonical device ID");
        Check(!GenericBatteryWorker.IsValidDeviceId(IdA+"\n"),"IsValidDeviceId rejects trailing newline");
        Check(WirelessDpi.ValidToken(TokenA),"ValidToken accepts canonical 64-hex token");
        Check(!WirelessDpi.ValidToken(TokenA+"\n"),"ValidToken rejects trailing newline");
        using(var worker=new GenericBatteryWorker(Path.GetTempPath(),false,500)){
            Check(!String.IsNullOrEmpty(worker.Poll(false,IdA+"\n").Error),"Poll rejects deviceId with trailing newline before IPC");
            Check(!worker.SetDpi(IdA+"\n",TokenA,800,400).DpiResult.Success,"SetDpi rejects deviceId with trailing newline");
            Check(!worker.SetDpi(IdA,TokenA+"\n",800,400).DpiResult.Success,"SetDpi rejects targetToken with trailing newline");
        }

        // 2. UTC timestamps without 'Z' suffix must assume UTC rather than shifting by local timezone offset
        var utcNoSuffix=DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss",System.Globalization.CultureInfo.InvariantCulture);
        var dev=new WirelessDevice {ConfirmedAtUtc=utcNoSuffix,QueriedAtUtc=utcNoSuffix};
        Check(Math.Abs((dev.ConfirmedTime-DateTime.UtcNow).TotalSeconds)<10&&dev.ConfirmedTime.Kind==DateTimeKind.Utc,"ConfirmedTime treats offset-free timestamp as UTC");
        Check(Math.Abs((dev.QueryTime-DateTime.UtcNow).TotalSeconds)<10&&dev.QueryTime.Kind==DateTimeKind.Utc,"QueryTime treats offset-free timestamp as UTC");
        var dpi=new WirelessDpi {CheckedAtUtc=utcNoSuffix};
        Check(Math.Abs((dpi.CheckedTime-DateTime.UtcNow).TotalSeconds)<10&&dpi.CheckedTime.Kind==DateTimeKind.Utc,"WirelessDpi.CheckedTime treats offset-free timestamp as UTC");
        string noZSnap="{\"id\":"+Q(IdA)+",\"name\":\"UTC Mouse\",\"kind\":\"mouse\",\"provider\":\"logitech\",\"percent\":82,\"fresh\":true,\"online\":true,\"sourceQuality\":\"device\",\"connectionState\":\"connected\",\"confirmedAtUtc\":"+Q(utcNoSuffix)+"}";
        var parsed=GenericBatteryWorker.Parse(Frame(2,1,noZSnap));
        Check(parsed.Devices.Length==1&&parsed.Devices[0].Percent==82&&parsed.Devices[0].Fresh,"Parse keeps fresh battery for UTC timestamp lacking Z suffix");

        // 3. Surrogate-safe truncation and Unicode Bidi stripping in CleanField / CleanProduct / Parse
        string bidiAndEmoji=new string('A',79)+"😀\u202eTAIL";
        string cleanedField=FeedbackReport.CleanField(bidiAndEmoji);
        Check(cleanedField.Length<=80&&!cleanedField.Contains("\u202e"),"CleanField strips Bidi chars and bounds length");
        for(int i=0;i<cleanedField.Length;i++)if(Char.IsHighSurrogate(cleanedField[i]))Check(i+1<cleanedField.Length&&Char.IsLowSurrogate(cleanedField[++i]),"CleanField never leaves orphan high surrogate");
        string prodClean=UnadaptedDevice.CleanProduct(new string('B',47)+"😀\u2066Z");
        Check(prodClean.Length<=48&&!prodClean.Contains("\u2066"),"CleanProduct strips Bidi chars and bounds length");
        for(int i=0;i<prodClean.Length;i++)if(Char.IsHighSurrogate(prodClean[i]))Check(i+1<prodClean.Length&&Char.IsLowSurrogate(prodClean[++i]),"CleanProduct never leaves orphan high surrogate");

        // 4. FeedbackReport ctor accepts null collections without throwing
        var emptyReport=new FeedbackReport("1.4.3","11",null,null,null,null,null);
        Check(emptyReport.FullText.Contains("MyFinder Device Battery 1.4.3"),"FeedbackReport tolerates null IEnumerable parameters");
    }
    [STAThread] static int Main(string[] args){
        if(args.Length>0&&args[0]=="-I"){FakeWorker();return 0;}
        var current=typeof(DeviceSettings).GetField("current",BindingFlags.NonPublic|BindingFlags.Static);object previous=current.GetValue(null);
        try{
            var settings=new AudioBindings {RememberReadings=false};DeviceSettings.UseTransientConfiguration(settings);
            string root=Path.Combine(Path.GetFullPath(args.Length>0?args[0]:"tmp"),"generic-dpi-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            ParserAndCache(root);Transport(root);CompXTransport(root);QueryWaitDoesNotCrossLifetime(root);UnconfirmedTerminationQuarantines(root);Controller(root);ContractACustomDpiAndBudsParsing(root);GenericBatteryHardeningGuards();
            Console.WriteLine("PASS "+checks+" generic DPI parser/IPC/lifetime/queue regressions; all hardware and writers are fake");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally{current.SetValue(null,previous);}
    }
}
