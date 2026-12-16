using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AtkBattery;

static class RuntimeTests {
    static int checks;
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);checks++;}
    static bool Gone(int pid){try{using(var p=Process.GetProcessById(pid))return p.HasExited;}catch(ArgumentException){return true;}}
    static int Field(string line,string field){return Int32.Parse(Regex.Match(line,"\""+field+"\":([0-9]+)").Groups[1].Value);}
    static void FakeWorker(){string line;while((line=Console.ReadLine())!=null){if(line.Contains("exit"))return;int id=Field(line,"requestId"),generation=Field(line,"generation");
        if(AppDomain.CurrentDomain.BaseDirectory.Contains("hung")){Thread.Sleep(30000);return;}
        int child=0;if(AppDomain.CurrentDomain.BaseDirectory.Contains("descendant")){var p=Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--sleep") {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden});child=p.Id;p.Dispose();}
        string body="\"schema\":2,\"generation\":"+generation+",\"devices\":[],\"providerCount\":26,\"errors\":[\"childpid:"+child+"\"]";
        Console.WriteLine("{"+body+",\"requestId\":"+(id+100)+",\"complete\":true}");Console.WriteLine("{"+body+",\"requestId\":"+id+",\"complete\":false}");Console.WriteLine("{"+body+",\"requestId\":"+id+",\"complete\":true}");Console.Out.Flush();
    }}
    static void FakeAudio(){using(var input=new StreamReader(Console.OpenStandardInput(),Encoding.UTF8))using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)) {AutoFlush=true}){string line;while((line=input.ReadLine())!=null){var command=AudioBrokerClient.Decode<AudioCommand>(line);if(command.Target=="hang"){Thread.Sleep(30000);return;}output.WriteLine(AudioBrokerClient.Encode(new AudioResponse {Id=command.Id,Reading=new AudioReading {OperationSucceeded=true,TimestampUtc=DateTime.UtcNow,ActiveOutput="speaker"}}));}}}
    [STAThread] static int Main(string[] args){
        if(args.Length>0&&args[0]=="-I"){FakeWorker();return 0;}if(args.Length>0&&args[0]=="--audio-broker"){FakeAudio();return 0;}if(args.Length>0&&args[0]=="--sleep"){Thread.Sleep(30000);return 0;}
        try{
            string root=Path.Combine(Path.GetFullPath(args[0]),"runtime-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);Check(AppRuntime.Version!="unknown","test binaries use the product version source");
            string fake=Path.Combine(root,"reader with spaces");MakeWorker(fake);int partial=0;
            using(var worker=new GenericBatteryWorker(fake,false,3000)){var result=worker.Poll(true,null,delegate(WirelessSnapshot value){partial++;Check(!value.Complete,"only partial frames reach progress");});Check(result.Complete&&result.RequestId==1&&partial==1,"stale request IDs cannot replace the matching final result");Check(worker.Poll().RequestId==2,"requests have monotonic IDs");}
            string hung=Path.Combine(root,"hung reader");MakeWorker(hung);var watch=Stopwatch.StartNew();
            using(var worker=new GenericBatteryWorker(hung,false,300)){Check(worker.Poll().Error!=null&&watch.ElapsedMilliseconds<4000,"blocked reader is terminated within its bounded budget");Check(typeof(GenericBatteryWorker).GetField("process",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(worker)==null,"timed-out process reference is cleared");}
            string descendant=Path.Combine(root,"descendant reader");MakeWorker(descendant);int childId;
            using(var worker=new GenericBatteryWorker(descendant,false,3000)){var result=worker.Poll();childId=Int32.Parse(result.Errors[0].Split(':')[1]);Check(!Gone(childId),"fixture descendant exists before disposal");}for(int i=0;i<50&&!Gone(childId);i++)Thread.Sleep(20);Check(Gone(childId),"reader disposal kills its entire child tree");
            string binary=Path.Combine(root,"audio broker.exe");File.Copy(Assembly.GetExecutingAssembly().Location,binary);
            using(var broker=new AudioBrokerClient(binary,1200)){var initial=broker.Query(new AudioCommand {Operation="read"});Check(initial.OperationSucceeded,"audio broker uses local JSON with fake endpoints: "+initial.Error);watch.Restart();var timeout=broker.Query(new AudioCommand {Operation="output",Target="hang"});Check(timeout.OutcomeUnknown&&!timeout.OperationSucceeded&&watch.ElapsedMilliseconds<4500,"hanging write cannot be reported successful");Check(broker.Query(new AudioCommand {Operation="read"}).OperationSucceeded,"audio state can be reread after contained timeout");}
            string path=Path.Combine(root,"atomic.json");using(var writer=new SnapshotWriter()){for(int i=0;i<100;i++)writer.Enqueue(path,"{\"sequence\":"+i+"}");Check(writer.Flush(5000),"coalesced writer completes");Check(File.ReadAllText(path)=="{\"sequence\":99}","atomic writer retains newest pending snapshot");}Check(Directory.GetFiles(root,"*.tmp").Length==0,"atomic writes leave no staging files");
            SnapshotRegressions(root);
            AtomicReplaceAndDedupRegressions(root);
            ReadingCacheHardeningRegressions(root);
            DiagnosticsHardeningRegressions(root,binary);
            SkinPluginLauncherHardeningRegressions(root,binary);
            Check(StartupDiagnostics.Evaluate(binary,"",binary,null)=="已启用","missing approval follows Windows default");Check(StartupDiagnostics.Evaluate(binary,"",binary,new byte[]{3})=="Windows 已禁用","disabled startup is visible");Check(StartupDiagnostics.Evaluate(binary,"",binary,new byte[0])=="无法确认","empty approval stays unknown");Check(StartupDiagnostics.Evaluate(binary,"",binary,new byte[]{9})=="无法确认","unrecognized approval stays unknown");Check(StartupDiagnostics.Evaluate(binary,"--bad",binary,null)=="目标失效","invalid startup arguments are detected");
            bool limited=false;try{AppRuntime.ReadLineBounded(new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes("12345\n"))),4);}catch(InvalidDataException){limited=true;}Check(limited,"IPC line length is bounded before parsing");
            Console.WriteLine("PASS "+checks+" runtime isolation/IPC/atomic-write checks; no hardware accessed");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
    static void MakeWorker(string path){Directory.CreateDirectory(Path.Combine(path,"runtime"));File.Copy(Assembly.GetExecutingAssembly().Location,Path.Combine(path,"runtime","python.exe"));File.WriteAllText(Path.Combine(path,"server.py"),"# fixture: no hardware");}
    static void SnapshotRegressions(string root) {
        string path=Path.Combine(root,"latest.json");
        using(var entered=new ManualResetEvent(false))using(var release=new ManualResetEvent(false))using(var writer=new SnapshotWriter(delegate(string target,string value){if(value=="B"){entered.Set();release.WaitOne(3000);}AtomicText.Write(target,value);})) {
            writer.Enqueue(path,"A");Check(writer.Flush(3000),"initial A is committed");writer.Enqueue(path,"B");
            try {Check(entered.WaitOne(3000),"B entered a controlled in-flight write");writer.Enqueue(path.ToUpperInvariant(),"A");Check(!writer.Flush(10),"flush does not pretend an in-flight write is complete");bool refused=false;try{writer.Forget(path);}catch(InvalidOperationException){refused=true;}Check(refused,"history cannot forget an active path before flush");}
            finally {release.Set();}
            Check(writer.Flush(3000)&&File.ReadAllText(path)=="A","A-B-A preserves latest A including path case aliases");
            var health=writer.GetHealth(path);Check(health.LastSuccessUtc!=DateTime.MinValue&&health.FailureCount==0&&!health.InFlight&&!health.Pending,"successful persistence exposes an idle healthy snapshot");
        }
        int attempts=0;bool fail=true;
        using(var writer=new SnapshotWriter(delegate(string target,string value){Interlocked.Increment(ref attempts);if(fail)throw new UnauthorizedAccessException("sensitive path must not be exposed");AtomicText.Write(target,value);})) {
            writer.Enqueue(path,"C");Check(writer.Flush(5000)&&attempts==3,"failed persistence retries only twice and settles");
            var health=writer.GetHealth(path);Check(health.FailureCount==3&&health.ErrorCode=="access_denied"&&health.Describe(DateTime.UtcNow).IndexOf("sensitive",StringComparison.Ordinal)<0,"failure counters and safe access-denied feedback survive a failed log path");
            fail=false;writer.Enqueue(path,"C");Check(writer.Flush(3000)&&File.ReadAllText(path)=="C","a later enqueue recovers without a permanent watchdog");
            health=writer.GetHealth(path);Check(health.FailureCount==3&&health.ErrorCode==null&&health.LastSuccessUtc!=DateTime.MinValue,"success clears current failure but retains lifetime counters");
        }
        using(var entered=new ManualResetEvent(false))using(var release=new ManualResetEvent(false))using(var writer=new SnapshotWriter(delegate(string target,string value){if(value=="old"){entered.Set();release.WaitOne(3000);throw new IOException("fixture");}AtomicText.Write(target,value);})) {
            writer.Enqueue(path,"old");try{Check(entered.WaitOne(3000),"failed old write is in flight");writer.Enqueue(path,"new");}finally{release.Set();}
            Check(writer.Flush(3000)&&File.ReadAllText(path)=="new","retry never replaces a newer queued snapshot");
        }
        Check(new SnapshotHealth {InFlight=true,LastAttemptUtc=DateTime.UtcNow.AddSeconds(-6)}.Describe(DateTime.UtcNow)=="写入响应较慢","stalled writes remain busy and observable without starting overlapping workers");
    }
    static void AtomicReplaceAndDedupRegressions(string root) {
        string dir=Path.Combine(root,"replace-check");
        Directory.CreateDirectory(dir);
        string target=Path.Combine(dir,"status.json");
        for(int i=0;i<20;i++)AtomicText.Write(target,"{\"n\":"+i+"}");
        Check(File.ReadAllText(target)=="{\"n\":19}","repeated atomic writes preserve newest payload");
        Check(Directory.GetFiles(dir,"*.tmp").Length==0&&Directory.GetFiles(dir,"*~RF*").Length==0,"MoveFileExW replacement creates no .tmp or ReplaceFileW ~RF backup artifacts");

        string freshSrc=Path.Combine(dir,"src.tmp");
        string freshDst=Path.Combine(dir,"created.json");
        File.WriteAllText(freshSrc,"v1");
        AtomicText.ReplaceFile(freshSrc,freshDst);
        Check(!File.Exists(freshSrc)&&File.ReadAllText(freshDst)=="v1","ReplaceFile moves cleanly when destination does not yet exist");

        bool missingCaught=false;
        try{AtomicText.ReplaceFile(Path.Combine(dir,"missing.tmp"),freshDst);}catch(FileNotFoundException){missingCaught=true;}
        Check(missingCaught,"missing source maps to FileNotFoundException");

        string readonlyDst=Path.Combine(dir,"readonly.json");
        string src2=Path.Combine(dir,"src2.tmp");
        File.WriteAllText(readonlyDst,"locked");
        File.SetAttributes(readonlyDst,FileAttributes.ReadOnly);
        File.WriteAllText(src2,"new");
        bool deniedCaught=false;
        try{AtomicText.ReplaceFile(src2,readonlyDst);}catch(UnauthorizedAccessException){deniedCaught=true;}
        finally{File.SetAttributes(readonlyDst,FileAttributes.Normal);if(File.Exists(src2))File.Delete(src2);}
        Check(deniedCaught,"read-only target maps ERROR_ACCESS_DENIED to UnauthorizedAccessException");

        DateTime t1=DateTime.UtcNow.AddMinutes(-2),t2=DateTime.UtcNow.AddSeconds(-5);
        var d1a=new WirelessDevice {Id="dev:a",Name="Mouse A",Kind="mouse",Provider="pulsar",PhysicalId="p1",VendorId=0x373B,ProductId=0x10C9,Percent=60,ConfirmedAtUtc=t1.ToString("o")};
        var d1b=new WirelessDevice {Id="dev:b",Name="Headset B",Kind="headset",Provider="bluetooth",PhysicalId="p2",Percent=90,ConfirmedAtUtc=t1.ToString("o")};
        var d2a=new WirelessDevice {Id="dev:a",Name="Mouse A",Kind="mouse",Provider="pulsar",PhysicalId="p1",VendorId=0x373B,ProductId=0x10C9,Percent=60,ConfirmedAtUtc=t2.ToString("o")};
        var d2b=new WirelessDevice {Id="dev:b",Name="Headset B",Kind="headset",Provider="bluetooth",PhysicalId="p2",Percent=90,ConfirmedAtUtc=t2.ToString("o")};
        string sig1=ReadingCache.WirelessCacheSignature(new[]{d1a,d1b});
        string sig2=ReadingCache.WirelessCacheSignature(new[]{d2b,d2a});
        Check(sig1==sig2,"wireless cache signature ignores timestamp-only updates and collection order");
        d2a.Percent=59;
        Check(ReadingCache.WirelessCacheSignature(new[]{d2a,d2b})!=sig1,"wireless cache signature detects battery percent change immediately");
        Check(ReadingCache.WirelessCacheSignature(new[]{d2b})!=sig1,"wireless cache signature detects device removal immediately");

        string n1=ReadingCache.NativeCacheSignature(new BatteryReading {Percent=80,TimestampUtc=t1},new HeadsetReading {Percent=45,BatteryTimestampUtc=t1});
        string n2=ReadingCache.NativeCacheSignature(new BatteryReading {Percent=80,TimestampUtc=t2},new HeadsetReading {Percent=45,BatteryTimestampUtc=t2});
        string n3=ReadingCache.NativeCacheSignature(new BatteryReading {Percent=79,TimestampUtc=t2},new HeadsetReading {Percent=45,BatteryTimestampUtc=t2});
        Check(n1==n2&&n1!=n3,"native cache signature ignores timestamp-only updates and detects percent changes");

        DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=true,ReducedMotion=true});
        string dataDir=Path.Combine(root,"tray-dedup");
        Directory.CreateDirectory(dataDir);
        using(var owner=new AtkBatteryTray.TrayContext(false,delegate{return new MouseSnapshot();},delegate{return null;},null,null,dataDirectory:dataDir)) {
            string keyA,keyB;
            string jsonA=owner.BuildStatusJsonWithKey(out keyA);
            Thread.Sleep(15);
            string jsonB=owner.BuildStatusJsonWithKey(out keyB);
            Check(jsonA!=jsonB&&keyA==keyB,"status semantic key stays identical when only snapshotGeneratedAtUtc advances");

            var applyMethod=typeof(AtkBatteryTray.TrayContext).GetMethod("ApplyWireless",BindingFlags.NonPublic|BindingFlags.Instance);
            var saveStatusMethod=typeof(AtkBatteryTray.TrayContext).GetMethod("SaveStatus",BindingFlags.NonPublic|BindingFlags.Instance);
            var persistField=typeof(AtkBatteryTray.TrayContext).GetField("persistStatus",BindingFlags.NonPublic|BindingFlags.Instance);
            var writerField=typeof(AtkBatteryTray.TrayContext).GetField("fileWriter",BindingFlags.NonPublic|BindingFlags.Instance);
            var writer=(SnapshotWriter)writerField.GetValue(owner);
            string cachePath=Path.Combine(dataDir,"wireless-cache.json");
            applyMethod.Invoke(owner,new object[]{new WirelessSnapshot {Complete=true,NativeMousePresent=false,Devices=new[]{new WirelessDevice {Id="dev:a",Name="Mouse A",Kind="mouse",Provider="pulsar",Percent=60,Online=true,Fresh=true,ConnectionState="connected",ConfirmedAtUtc=t1.ToString("o")}}},true});
            Check(writer.Flush(3000)&&File.Exists(cachePath),"first wireless snapshot writes wireless-cache.json");
            DateTime firstSuccess=writer.GetHealth(cachePath).LastSuccessUtc;
            Thread.Sleep(25);
            applyMethod.Invoke(owner,new object[]{new WirelessSnapshot {Complete=true,NativeMousePresent=false,Devices=new[]{new WirelessDevice {Id="dev:a",Name="Mouse A",Kind="mouse",Provider="pulsar",Percent=60,Online=true,Fresh=true,ConnectionState="connected",ConfirmedAtUtc=t2.ToString("o")}}},true});
            Check(writer.Flush(3000),"second identical-percent snapshot settles cleanly");
            Check(writer.GetHealth(cachePath).LastSuccessUtc==firstSuccess,"unchanged wireless battery percent skips redundant wireless-cache.json write");
            Thread.Sleep(25);
            applyMethod.Invoke(owner,new object[]{new WirelessSnapshot {Complete=true,NativeMousePresent=false,Devices=new[]{new WirelessDevice {Id="dev:a",Name="Mouse A",Kind="mouse",Provider="pulsar",Percent=59,Online=true,Fresh=true,ConnectionState="connected",ConfirmedAtUtc=DateTime.UtcNow.ToString("o")}}},true});
            Check(writer.Flush(3000),"changed-percent snapshot settles cleanly");
            Check(writer.GetHealth(cachePath).LastSuccessUtc>firstSuccess&&File.ReadAllText(cachePath).Contains("\"percent\":59"),"changed wireless battery percent writes wireless-cache.json immediately");
            Check(Directory.GetFiles(dataDir,"*.tmp").Length==0&&Directory.GetFiles(dataDir,"*~RF*").Length==0,"tray data directory contains zero .tmp or ~RF backup files");

            string statusPath=Path.Combine(DeviceSettings.DataDirectory,"status.json");
            persistField.SetValue(owner,true);
            saveStatusMethod.Invoke(owner,null);
            Check(writer.Flush(3000)&&File.Exists(statusPath),"first SaveStatus writes status.json");
            DateTime firstStatusWrite=writer.GetHealth(statusPath).LastSuccessUtc;
            Thread.Sleep(25);
            saveStatusMethod.Invoke(owner,null);
            Check(writer.Flush(3000),"second unchanged SaveStatus settles cleanly");
            Check(writer.GetHealth(statusPath).LastSuccessUtc==firstStatusWrite,"unchanged status semantic key skips redundant status.json write");
            Thread.Sleep(25);
            applyMethod.Invoke(owner,new object[]{new WirelessSnapshot {Complete=true,NativeMousePresent=false,Devices=new[]{new WirelessDevice {Id="dev:a",Name="Mouse A",Kind="mouse",Provider="pulsar",Percent=58,Online=true,Fresh=true,ConnectionState="connected",ConfirmedAtUtc=DateTime.UtcNow.ToString("o")}}},true});
            Check(writer.Flush(3000),"state-changing SaveStatus settles cleanly");
            Check(writer.GetHealth(statusPath).LastSuccessUtc>firstStatusWrite&&File.ReadAllText(statusPath).Contains("\"percent\":58"),"semantic state change writes status.json immediately");
            Check(Directory.GetFiles(DeviceSettings.DataDirectory,"*.tmp").Length==0&&Directory.GetFiles(DeviceSettings.DataDirectory,"*~RF*").Length==0,"isolated data directory contains zero .tmp or ~RF backup files");
        }
    }
    static void ReadingCacheHardeningRegressions(string root) {
        string dir=Path.Combine(root,"reading-cache-hardening");
        Directory.CreateDirectory(dir);
        DateTime now=DateTime.UtcNow;

        // 1. Null & sparse device collections never throw in EncodeWireless/SaveWireless.
        Check(ReadingCache.EncodeWireless(null).Contains("\"devices\":[]"),"EncodeWireless handles null device list");
        string wirelessPath=Path.Combine(dir,"wireless.json");
        string validId="device-0123456789abcdef01234567";
        ReadingCache.SaveWireless(wirelessPath,new WirelessDevice[]{null,new WirelessDevice {Id=validId,Name="Mouse RC",Kind="mouse",Provider="pulsar",Percent=77,Online=true,Fresh=true,ConfirmedAtUtc=now.ToString("o")}});
        Check(File.Exists(wirelessPath)&&Directory.GetFiles(dir,"*.tmp").Length==0,"SaveWireless skips null elements and leaves no temp files");
        var loaded=ReadingCache.LoadWireless(wirelessPath);
        Check(loaded.Length==1&&loaded[0].Id==validId&&loaded[0].Percent==77&&!loaded[0].Online&&!loaded[0].Fresh,"LoadWireless round-trips bounded payload and marks cached offline");

        // 2. UTF-8 BOM, oversize, corrupt, and directory paths are safely handled.
        byte[] validBytes=File.ReadAllBytes(wirelessPath);
        byte[] bomBytes=new byte[validBytes.Length+3];
        bomBytes[0]=0xEF;bomBytes[1]=0xBB;bomBytes[2]=0xBF;
        Buffer.BlockCopy(validBytes,0,bomBytes,3,validBytes.Length);
        string bomPath=Path.Combine(dir,"wireless-bom.json");
        File.WriteAllBytes(bomPath,bomBytes);
        var bomLoaded=ReadingCache.LoadWireless(bomPath);
        Check(bomLoaded.Length==1&&bomLoaded[0].Percent==77,"LoadWireless accepts UTF-8 BOM cache file");

        string oversizeWireless=Path.Combine(dir,"oversize-wireless.json");
        File.WriteAllBytes(oversizeWireless,new byte[ReadingCache.MaxWirelessCacheBytes+16]);
        Check(ReadingCache.LoadWireless(oversizeWireless).Length==0,"LoadWireless rejects files exceeding MaxWirelessCacheBytes");

        string corruptWireless=Path.Combine(dir,"corrupt-wireless.json");
        File.WriteAllText(corruptWireless,"{{{not-json");
        Check(ReadingCache.LoadWireless(corruptWireless).Length==0,"LoadWireless returns empty on corrupt JSON");
        Check(ReadingCache.LoadWireless(dir).Length==0,"LoadWireless ignores directory path safely");

        // 3. Native Save recreates deleted cache file even with identical readings and rejects oversize loads.
        string nativePath=Path.Combine(dir,"native.json");
        var mouse=new BatteryReading {Percent=82,TimestampUtc=now};
        var headset=new HeadsetReading {Connected=true,Percent=64,BatteryTimestampUtc=now};
        ReadingCache.Save(nativePath,mouse,headset);
        Check(File.Exists(nativePath)&&Directory.GetFiles(dir,"*.tmp").Length==0,"native ReadingCache.Save creates cache with no .tmp artifacts");
        BatteryReading outM;HeadsetReading outH;
        ReadingCache.Load(nativePath,out outM,out outH);
        Check(outM!=null&&outM.Percent==82&&outH!=null&&outH.Percent==64,"native ReadingCache.Load round-trips mouse and headset readings");
        File.Delete(nativePath);
        ReadingCache.Save(nativePath,mouse,headset);
        Check(File.Exists(nativePath),"native ReadingCache.Save rebuilds file when previously saved cache was removed");

        string oversizeNative=Path.Combine(dir,"oversize-native.json");
        File.WriteAllBytes(oversizeNative,new byte[ReadingCache.MaxNativeCacheBytes+16]);
        ReadingCache.Load(oversizeNative,out outM,out outH);
        Check(outM==null&&outH==null,"native ReadingCache.Load rejects files exceeding MaxNativeCacheBytes");
        ReadingCache.Save(null,mouse,headset);
        ReadingCache.SaveWireless(null,null);
        Check(true,"null paths in Save/SaveWireless are safely ignored");

        // 4. Native UTF-8 BOM, malformed colon paths, wireless bounds & future-timestamp tolerance.
        byte[] nativeBytes=File.ReadAllBytes(nativePath);
        byte[] nativeBom=new byte[nativeBytes.Length+3];
        nativeBom[0]=0xEF;nativeBom[1]=0xBB;nativeBom[2]=0xBF;
        Buffer.BlockCopy(nativeBytes,0,nativeBom,3,nativeBytes.Length);
        string nativeBomPath=Path.Combine(dir,"native-bom.json");
        File.WriteAllBytes(nativeBomPath,nativeBom);
        ReadingCache.Load(nativeBomPath,out outM,out outH);
        Check(outM!=null&&outM.Percent==82&&outH!=null&&outH.Percent==64,"native ReadingCache.Load accepts UTF-8 BOM cache file");

        string badColonPath=Path.Combine(dir,"bad:colon.json");
        Check(ReadingCache.LoadWireless(badColonPath).Length==0,"LoadWireless handles malformed colon path without NotSupportedException");
        ReadingCache.Load(badColonPath,out outM,out outH);
        Check(outM==null&&outH==null,"native Load handles malformed colon path without NotSupportedException");
        ReadingCache.SaveWireless(badColonPath,new[]{new WirelessDevice {Id=validId,Name="BadPath",Kind="mouse",Provider="pulsar",Percent=50,Online=true,Fresh=true,ConfirmedAtUtc=now.ToString("o")}});
        ReadingCache.Save(badColonPath,mouse,headset);
        Check(true,"SaveWireless and Save handle malformed colon paths without NotSupportedException");

        var futureDev=new WirelessDevice {Id="device-future000000000000000001",Name="Future",Kind="mouse",Provider="pulsar",Percent=80,Online=true,Fresh=true,ConfirmedAtUtc=now.AddHours(2).ToString("o")};
        var skewDev=new WirelessDevice {Id="device-skew00000000000000000002",Name="Skew",Kind="mouse",Provider="pulsar",Percent=81,Online=true,Fresh=true,ConfirmedAtUtc=now.AddSeconds(3).ToString("o")};
        var outOfRangeLow=new WirelessDevice {Id="device-neg000000000000000000003",Name="Neg",Kind="mouse",Provider="pulsar",Percent=-5,Online=true,Fresh=true,ConfirmedAtUtc=now.ToString("o")};
        var outOfRangeHigh=new WirelessDevice {Id="device-high00000000000000000004",Name="High",Kind="mouse",Provider="pulsar",Percent=105,Online=true,Fresh=true,ConfirmedAtUtc=now.ToString("o")};
        string encodedBounds=ReadingCache.EncodeWireless(new[]{futureDev,skewDev,outOfRangeLow,outOfRangeHigh});
        Check(encodedBounds.Contains(skewDev.Id)&&!encodedBounds.Contains(futureDev.Id)&&!encodedBounds.Contains(outOfRangeLow.Id)&&!encodedBounds.Contains(outOfRangeHigh.Id),"EncodeWireless enforces 0..100 percent bounds and -5s future-timestamp tolerance");
        string sigBounds=ReadingCache.WirelessCacheSignature(new[]{futureDev,skewDev,outOfRangeLow,outOfRangeHigh});
        Check(sigBounds.Contains(skewDev.Id)&&!sigBounds.Contains(futureDev.Id)&&!sigBounds.Contains(outOfRangeLow.Id)&&!sigBounds.Contains(outOfRangeHigh.Id),"WirelessCacheSignature applies identical Valid bounds filtering");

        // 5. Ancestor directory junction (e.g. moved AppData) still allows Load/LoadWireless/Save/SaveWireless and shared-open reads.
        string realSub=Path.Combine(dir,"real-target");
        string juncSub=Path.Combine(dir,"junc-target");
        Directory.CreateDirectory(realSub);
        File.Copy(wirelessPath,Path.Combine(realSub,"wireless.json"),true);
        File.Copy(nativePath,Path.Combine(realSub,"native.json"),true);
        using(var mk=Process.Start(new ProcessStartInfo("cmd.exe","/c mklink /J \""+juncSub+"\" \""+realSub+"\"") {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true})){
            Check(mk!=null&&mk.WaitForExit(5000)&&mk.ExitCode==0,"create ReadingCache ancestor junction fixture");
        }
        try{
            string linkedWireless=Path.Combine(juncSub,"wireless.json");
            string linkedNative=Path.Combine(juncSub,"native.json");
            string linkedWriteWireless=Path.Combine(juncSub,"junction-wireless.json");
            string linkedWriteNative=Path.Combine(juncSub,"junction-native.json");
            Check(!ReadingCache.HasReparsePointInPath(linkedWireless),"ReadingCache.HasReparsePointInPath allows regular file beneath ancestor directory junction");
            using(var sharedHold=new FileStream(linkedWireless,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)){
                Check(ReadingCache.LoadWireless(linkedWireless).Length==1,"LoadWireless succeeds through ancestor directory junction even while shared-open");
            }
            ReadingCache.Load(linkedNative,out outM,out outH);
            Check(outM!=null&&outH!=null,"native Load succeeds through ancestor directory junction");
            ReadingCache.SaveWireless(linkedWriteWireless,new[]{skewDev});
            ReadingCache.Save(linkedWriteNative,mouse,headset);
            Check(File.Exists(Path.Combine(realSub,"junction-wireless.json"))&&File.Exists(Path.Combine(realSub,"junction-native.json")),"SaveWireless and Save succeed through ancestor directory junction");
        }finally{
            try{if(Directory.Exists(juncSub))Directory.Delete(juncSub,false);}catch(IOException ex){SafeDiagnostic.Transition("reading_cache","test_cleanup:"+ex.GetType().Name);}
        }

        // 6. Local-kind timestamps normalize to UTC in Save/Load/EncodeNative and concurrent Save/SaveWireless stay consistent.
        DateTime localNow=now.ToLocalTime();
        string localNativePath=Path.Combine(dir,"native-local.json");
        ReadingCache.Save(localNativePath,new BatteryReading {Percent=73,TimestampUtc=localNow},new HeadsetReading {Connected=true,Percent=55,BatteryTimestampUtc=localNow});
        ReadingCache.Load(localNativePath,out outM,out outH);
        Check(outM!=null&&outM.Percent==73&&outM.TimestampUtc.Kind==DateTimeKind.Utc&&outH!=null&&outH.Percent==55&&outH.BatteryTimestampUtc.Kind==DateTimeKind.Utc,"ReadingCache Save/Load normalizes DateTimeKind.Local timestamps to UTC");
        long epochMs=(long)(now-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds;
        string offsetJsonPath=Path.Combine(dir,"native-offset.json");
        File.WriteAllText(offsetJsonPath,"{\"HeadsetPercent\":51,\"HeadsetTime\":\"\\/Date("+epochMs+"+0800)\\/\",\"MousePercent\":69,\"MouseTime\":\"\\/Date("+epochMs+"+0800)\\/\"}");
        ReadingCache.Load(offsetJsonPath,out outM,out outH);
        Check(outM!=null&&outM.Percent==69&&outM.TimestampUtc.Kind==DateTimeKind.Utc&&outH!=null&&outH.Percent==51&&outH.BatteryTimestampUtc.Kind==DateTimeKind.Utc,"ReadingCache Load accepts offset JSON dates serialized as Local kind");

        string raceNativePath=Path.Combine(dir,"native-concurrent.json");
        string raceWirelessPath=Path.Combine(dir,"wireless-concurrent.json");
        var raceErrors=new System.Collections.Generic.List<Exception>();
        var threads=new Thread[4];
        for(int t=0;t<threads.Length;t++){
            int worker=t;
            threads[t]=new Thread((ThreadStart)delegate{
                try{
                    for(int i=0;i<25;i++){
                        int pct=10+(worker*25+i)%90;
                        DateTime stamp=DateTime.UtcNow;
                        ReadingCache.Save(raceNativePath,new BatteryReading {Percent=pct,TimestampUtc=stamp},new HeadsetReading {Connected=true,Percent=100-pct,BatteryTimestampUtc=stamp});
                        ReadingCache.SaveWireless(raceWirelessPath,new[]{new WirelessDevice {Id=validId,Name="Race",Kind="mouse",Provider="pulsar",Percent=pct,Online=true,Fresh=true,ConfirmedAtUtc=stamp.ToString("o")}});
                    }
                }catch(Exception ex){lock(raceErrors){raceErrors.Add(ex);}}
            });
            threads[t].Start();
        }
        foreach(var thread in threads)thread.Join();
        Check(raceErrors.Count==0,"concurrent ReadingCache.Save and SaveWireless throw zero exceptions");
        var finalStamp=DateTime.UtcNow;
        ReadingCache.Save(raceNativePath,new BatteryReading {Percent=91,TimestampUtc=finalStamp},new HeadsetReading {Connected=true,Percent=44,BatteryTimestampUtc=finalStamp});
        ReadingCache.Load(raceNativePath,out outM,out outH);
        Check(outM!=null&&outM.Percent==91&&outH!=null&&outH.Percent==44,"post-concurrency ReadingCache.Save commits exact final values without stale lastKey skew");
        var finalWireless=ReadingCache.LoadWireless(raceWirelessPath);
        Check(finalWireless.Length==1&&finalWireless[0].Id==validId,"concurrent ReadingCache.SaveWireless leaves valid readable cache on disk");
        Check(Directory.GetFiles(dir,"*.tmp").Length==0,"concurrent ReadingCache writes leave zero .tmp files");
    }
    static void DiagnosticsHardeningRegressions(string root,string binary) {
        // 1. AtomicText.Write null path/text guards
        bool badPath=false;try{AtomicText.Write(null,"x");}catch(ArgumentNullException){badPath=true;}
        Check(badPath,"AtomicText.Write rejects null path");
        bool badText=false;try{AtomicText.Write(Path.Combine(root,"null-text.json"),null);}catch(ArgumentNullException){badText=true;}
        Check(badText,"AtomicText.Write rejects null text");

        // 2. SnapshotWriter null-path guards & post-Dispose Flush safety (no ObjectDisposedException)
        var sw=new SnapshotWriter();
        sw.Enqueue(null,"x");
        sw.Enqueue("   ","x");
        Check(sw.GetHealth(null).LastSuccessUtc==DateTime.MinValue,"SnapshotWriter.GetHealth tolerates null path");
        sw.Forget(null);
        sw.Dispose();
        sw.Dispose();
        Check(sw.Flush(100),"SnapshotWriter.Flush after Dispose returns safely without ObjectDisposedException");

        // 3. SafeDiagnostic null category & surrogate-safe truncation
        SafeDiagnostic.Transition(null,"null-category-event");
        SafeDiagnostic.Transition("surrogate_diag",new string('a',319)+"😀tail");
        Check(true,"SafeDiagnostic.Transition handles null category and surrogate boundary safely");

        // 4. WindowsVersion.Read null delegates & StartupDiagnostics.Evaluate null/invalid expected path
        string ver=WindowsVersion.Read(null,null,delegate{return new Version(10,0,19045);});
        Check(ver=="10.0.19045","WindowsVersion.Read handles null native/registry delegates cleanly");
        Check(StartupDiagnostics.Evaluate(binary,"",null,null)=="目标失效","StartupDiagnostics.Evaluate handles null expected path safely");
        Check(StartupDiagnostics.Evaluate(binary,"","bad\0path",null)=="目标失效","StartupDiagnostics.Evaluate handles invalid expected path safely");

        // 5. StartupDiagnostics.Describe cache invalidates when system clock rolls back
        var prevDir=StartupDiagnostics.StartupDirectoryOverride;
        var prevExe=StartupDiagnostics.ExecutablePathOverride;
        var checkedField=typeof(StartupDiagnostics).GetField("checkedAt",BindingFlags.NonPublic|BindingFlags.Static);
        var cachedField=typeof(StartupDiagnostics).GetField("cached",BindingFlags.NonPublic|BindingFlags.Static);
        try {
            string emptyDir=Path.Combine(root,"startup-rollback");Directory.CreateDirectory(emptyDir);
            StartupDiagnostics.StartupDirectoryOverride=delegate{return emptyDir;};
            StartupDiagnostics.ExecutablePathOverride=delegate{return binary;};
            checkedField.SetValue(null,DateTime.UtcNow.AddHours(2));
            cachedField.SetValue(null,"已启用");
            Check(StartupDiagnostics.Describe()=="未设置","StartupDiagnostics.Describe ignores future-stamped cache after clock rollback");
        } finally {
            StartupDiagnostics.StartupDirectoryOverride=prevDir;
            StartupDiagnostics.ExecutablePathOverride=prevExe;
            StartupDiagnostics.InvalidateCache();
        }
    }
    static void SkinPluginLauncherHardeningRegressions(string root,string binary) {
        var origSettings=AtkBatteryTray.SkinPluginLauncher.SettingsPathOverride;
        var origLaunch=AtkBatteryTray.SkinPluginLauncher.LaunchActionOverride;
        var origRunning=AtkBatteryTray.SkinPluginLauncher.RunningStateOverride;
        var origUserSkins=AtkBatteryTray.SkinPluginLauncher.UserSkinsDirectoryOverride;
        var origOpenFolder=AtkBatteryTray.SkinPluginLauncher.OpenFolderActionOverride;
        string testDir=Path.Combine(root,"skin-launcher-hardening");
        Directory.CreateDirectory(testDir);
        string realTarget=Path.Combine(testDir,"real-target");
        Directory.CreateDirectory(realTarget);
        string junctionDir=Path.Combine(testDir,"junction-dir");
        bool junctionCreated=false;
        try {
            // 1. SanitizeSingleLine pre-trims, strips Bidi/line-separators, and preserves UTF-16 surrogate pairs.
            string padded="   hello\u202E\u200F\u061C\u2028world";
            Check(AtkBatteryTray.SkinPluginLauncher.SanitizeSingleLine(padded,12)=="hello world","SanitizeSingleLine pre-trims and strips Bidi and line separator");
            string surr=new string('x',7)+"\uD83D\uDE80tail";
            string cut=AtkBatteryTray.SkinPluginLauncher.SanitizeSingleLine(surr,8);
            Check(cut==new string('x',7)&&!Char.IsSurrogate(cut[cut.Length-1]),"SanitizeSingleLine never leaves dangling high surrogate on truncation");

            // 2. LaunchOrSwitchSkin rejects relative executable paths before Process.Start.
            AtkBatteryTray.SkinPluginLauncher.LaunchActionOverride=null;
            AtkBatteryTray.SkinPluginLauncher.RunningStateOverride=delegate{return false;};
            string relPath=Path.Combine("skin-rel","MyFinderSkinWidget.exe");
            string err;
            string savedCwd=Environment.CurrentDirectory;
            try {
                Directory.CreateDirectory(Path.Combine(testDir,"skin-rel"));
                File.Copy(binary,Path.Combine(testDir,"skin-rel","MyFinderSkinWidget.exe"),true);
                Environment.CurrentDirectory=testDir;
                Check(!AtkBatteryTray.SkinPluginLauncher.LaunchOrSwitchSkin(relPath,null,out err)&&err!=null&&err.Contains("绝对路径"),"LaunchOrSwitchSkin rejects relative executable path");
            } finally {
                Environment.CurrentDirectory=savedCwd;
            }

            // 3. Ancestor directory junctions (e.g. moved AppData) still allow ReadOptions/UpdateOptions and executable path validation.
            using(var mk=Process.Start(new ProcessStartInfo("cmd.exe","/c mklink /J \""+junctionDir+"\" \""+realTarget+"\"") {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true})) {
                mk.WaitForExit(5000);
                junctionCreated=mk.ExitCode==0&&Directory.Exists(junctionDir);
            }
            if(junctionCreated) {
                string linkedSettings=Path.Combine(junctionDir,"settings.json");
                Check(!AtkBatteryTray.SkinPluginLauncher.HasReparsePointInPath(linkedSettings),"HasReparsePointInPath allows normal settings file beneath ancestor directory junction");
                AtkBatteryTray.SkinPluginLauncher.SettingsPathOverride=delegate{return linkedSettings;};
                Check(AtkBatteryTray.SkinPluginLauncher.UpdateOptions(delegate(AtkBatteryTray.SkinPluginOptions o){o.TopMost=true;},out err)&&err==null,"UpdateOptions succeeds through ancestor directory junction");
                Check(File.Exists(Path.Combine(realTarget,"settings.json")),"settings file persisted inside junction target");
                using(var sharedHold=new FileStream(linkedSettings,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)){
                    Check(AtkBatteryTray.SkinPluginLauncher.ReadOptions().TopMost,"ReadOptions succeeds through ancestor directory junction even while shared-open");
                }

                string linkedExe=Path.Combine(junctionDir,"MyFinderSkinWidget.exe");
                File.Copy(binary,Path.Combine(realTarget,"MyFinderSkinWidget.exe"),true);
                Check(!AtkBatteryTray.SkinPluginLauncher.HasReparsePointInPath(linkedExe),"HasReparsePointInPath allows normal executable beneath ancestor directory junction");
            }

            // 4. UpdateOptions fails closed when SettingsWriteMutexName is held by another thread (no lost-update write without lock).
            string normalSettings=Path.Combine(testDir,"settings.json");
            AtkBatteryTray.SkinPluginLauncher.SettingsPathOverride=delegate{return normalSettings;};
            Check(AtkBatteryTray.SkinPluginLauncher.UpdateOptions(delegate(AtkBatteryTray.SkinPluginOptions o){o.OpacityPercent=88;},out err)&&err==null,"UpdateOptions succeeds cleanly when mutex is uncontested");
            Check(AtkBatteryTray.SkinPluginLauncher.ReadOptions().OpacityPercent==88,"UpdateOptions persisted expected opacity");

            var heldReady=new ManualResetEventSlim(false);
            var releaseLock=new ManualResetEventSlim(false);
            var holder=new Thread((ThreadStart)delegate {
                using(var m=new Mutex(false,AtkBatteryTray.SkinPluginLauncher.SettingsWriteMutexName)) {
                    bool own=false;
                    try { own=m.WaitOne(5000); } catch(AbandonedMutexException){ own=true; }
                    heldReady.Set();
                    releaseLock.Wait(5000);
                    if(own) m.ReleaseMutex();
                }
            }) {IsBackground=true};
            holder.Start();
            try {
                Check(heldReady.Wait(3000),"background thread acquired skin settings write mutex");
                Check(!AtkBatteryTray.SkinPluginLauncher.UpdateOptions(delegate(AtkBatteryTray.SkinPluginOptions o){o.OpacityPercent=50;},out err)&&err!=null&&err.Contains("其他进程写入"),"UpdateOptions fails fast on mutex timeout instead of clobbering settings unlocked");
                Check(AtkBatteryTray.SkinPluginLauncher.ReadOptions().OpacityPercent==88,"timed-out UpdateOptions leaves existing settings untouched");
            } finally {
                releaseLock.Set();
                holder.Join(3000);
                heldReady.Dispose();
                releaseLock.Dispose();
            }

            // 5. Watchdog NoteLaunch startup grace prevents duplicate cold-boot spawns while honoring deliberate exits.
            var wd=new AtkBatteryTray.SkinPluginWatchdog();
            DateTime t0=new DateTime(2026,12,16,0,0,0,DateTimeKind.Utc);
            wd.ManualReset();
            wd.NoteLaunch(t0,10.0);
            Check(!wd.Observe(t0.AddSeconds(1),false,null)&&wd.RestartCount==0&&wd.Status.Contains("正在启动"),"watchdog holds during startup grace at +1s");
            Check(!wd.Observe(t0.AddSeconds(9),false,null)&&wd.RestartCount==0,"watchdog holds during startup grace at +9s");
            Check(!wd.Observe(t0.AddSeconds(10),false,null)&&wd.Status.Contains("意外退出"),"watchdog enters normal crash backoff once startup grace expires");
            Check(wd.Observe(t0.AddSeconds(13),false,null)&&wd.RestartCount==1,"watchdog restarts 3s after grace expiry");
            wd.NoteLaunch(t0.AddSeconds(13),10.0);
            Check(!wd.Observe(t0.AddSeconds(16),true,null)&&wd.Status.Contains("运行正常"),"running plugin clears startup grace immediately");
            wd.NoteLaunch(t0.AddSeconds(20),10.0);
            Check(!wd.Observe(t0.AddSeconds(22),false,"user_exit")&&!wd.Observe(t0.AddSeconds(40),false,null),"deliberate user_exit during startup grace stops watchdog immediately");

            // 6. ReadExitReason ignores stale exit-state.json predating HostStartUtc when LastLaunchUtc is null.
            var origLaunchUtc=AtkBatteryTray.SkinPluginLauncher.LastLaunchUtc;
            var origHostStartUtc=AtkBatteryTray.SkinPluginLauncher.HostStartUtc;
            string origSkinEnv=Environment.GetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR");
            string exitDir=Path.Combine(testDir,"stale-exit-check");
            Directory.CreateDirectory(exitDir);
            try {
                Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR",exitDir);
                DateTime hostNow=DateTime.UtcNow;
                AtkBatteryTray.SkinPluginLauncher.LastLaunchUtc=null;
                AtkBatteryTray.SkinPluginLauncher.HostStartUtc=hostNow;
                File.WriteAllText(AtkBatteryTray.SkinPluginLauncher.ExitStatePath,"{\"reason\":\"host_exit\",\"pid\":4321,\"utc\":\""+hostNow.AddMinutes(-10).ToString("o")+"\"}");
                Check(AtkBatteryTray.SkinPluginLauncher.ReadExitReason()==null,"ReadExitReason ignores stale exit-state predating HostStartUtc when LastLaunchUtc is null");
                File.WriteAllText(AtkBatteryTray.SkinPluginLauncher.ExitStatePath,"{\"reason\":\"host_exit\",\"pid\":4321,\"utc\":\""+hostNow.AddSeconds(1).ToString("o")+"\"}");
                Check(AtkBatteryTray.SkinPluginLauncher.ReadExitReason()=="host_exit","ReadExitReason honors fresh exit-state after HostStartUtc when LastLaunchUtc is null");
            } finally {
                AtkBatteryTray.SkinPluginLauncher.LastLaunchUtc=origLaunchUtc;
                AtkBatteryTray.SkinPluginLauncher.HostStartUtc=origHostStartUtc;
                Environment.SetEnvironmentVariable("MYFINDER_SKIN_DATA_DIR",origSkinEnv);
            }
        } finally {
            AtkBatteryTray.SkinPluginLauncher.SettingsPathOverride=origSettings;
            AtkBatteryTray.SkinPluginLauncher.LaunchActionOverride=origLaunch;
            AtkBatteryTray.SkinPluginLauncher.RunningStateOverride=origRunning;
            AtkBatteryTray.SkinPluginLauncher.UserSkinsDirectoryOverride=origUserSkins;
            AtkBatteryTray.SkinPluginLauncher.OpenFolderActionOverride=origOpenFolder;
            if(junctionCreated&&Directory.Exists(junctionDir)) {
                try{Directory.Delete(junctionDir,false);}catch(IOException){ /* temp junction cleanup */ }
            }
        }
    }
}
