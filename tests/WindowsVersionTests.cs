using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Version sources are injected; controller readers are offline fixtures.
static class WindowsVersionTests {
    const BindingFlags Static=BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public;
    static int checks,failures;
    static void Check(bool value,string name){if(!value)throw new Exception(name);checks++;}
    static void Run(string name,Action test){try{test();Console.WriteLine("PASS "+name);}catch(Exception error){failures++;Console.Error.WriteLine("FAIL "+name+": "+(error.InnerException??error).Message);}}
    static Type VersionType(){var type=typeof(StartupDiagnostics).Assembly.GetType("AtkBattery.WindowsVersion");Check(type!=null,"real Windows version reader exists");return type;}
    static string Read(Func<Version> native,Func<string,object> registry,Func<Version> fallback){
        return (string)VersionType().GetMethod("Read",Static,null,new[]{typeof(Func<Version>),typeof(Func<string,object>),typeof(Func<Version>)},null).Invoke(null,new object[]{native,registry,fallback});
    }
    static Version UnexpectedFallback(){throw new Exception("Environment.OSVersion must be the last resort");}
    static Dictionary<string,object> Registry(){return new Dictionary<string,object>{{"CurrentMajorVersionNumber",10},{"CurrentMinorVersionNumber",0},{"CurrentBuildNumber","26300"},{"UBR",1234}};}
    static Func<string,object> Reader(Dictionary<string,object> values){return delegate(string name){object value;return values.TryGetValue(name,out value)?value:null;};}
    static void NativePriority(){
        int calls=0;
        Check(Read(delegate{return new Version(10,0,26300);},delegate(string name){calls++;Check(name=="UBR","native success reads only the registry revision");return 1234;},UnexpectedFallback)=="10.0.26300.1234","native version plus registry revision");
        Check(calls==1,"native success does not query the registry version triplet");
        Check(Read(delegate{return new Version(10,0,26300);},delegate(string name){return null;},UnexpectedFallback)=="10.0.26300","missing revision is omitted");
        Check(Read(delegate{return new Version(10,0,26300);},delegate(string name){throw new UnauthorizedAccessException();},UnexpectedFallback)=="10.0.26300","registry access failure preserves native version");
        foreach(object revision in new object[]{0,"42",-1,"invalid",Int64.MaxValue}){
            string expected=revision is int&&(int)revision==0?"10.0.26300.0":revision is string&&(string)revision=="42"?"10.0.26300.42":"10.0.26300";
            Check(Read(delegate{return new Version(10,0,26300);},delegate(string name){return revision;},UnexpectedFallback)==expected,"revision format and validation: "+revision);
        }
    }
    static void RegistryFallback(){
        var values=Registry();
        Check(Read(delegate{return null;},Reader(values),UnexpectedFallback)=="10.0.26300.1234","registry supplies version when native call fails");
        Check(Read(delegate{throw new EntryPointNotFoundException();},Reader(values),UnexpectedFallback)=="10.0.26300.1234","unavailable native entry point uses registry");
        Check(Read(delegate{throw new DllNotFoundException();},Reader(values),UnexpectedFallback)=="10.0.26300.1234","unavailable native library uses registry");
        Check(Read(delegate{return new Version(10,0);},Reader(values),UnexpectedFallback)=="10.0.26300.1234","incomplete native result uses registry");
        values.Remove("UBR");Check(Read(delegate{return null;},Reader(values),UnexpectedFallback)=="10.0.26300","registry version without revision has three components");
        values["CurrentMinorVersionNumber"]=2;values["CurrentMajorVersionNumber"]=11;values["CurrentBuildNumber"]="30000";
        Check(Read(delegate{return null;},Reader(values),UnexpectedFallback)=="11.2.30000","registry version components are read rather than hardcoded");
        var previous=Thread.CurrentThread.CurrentCulture;
        try{Thread.CurrentThread.CurrentCulture=new CultureInfo("ar-SA");Check(Read(delegate{return null;},Reader(values),UnexpectedFallback)=="11.2.30000","version format is culture independent");}
        finally{Thread.CurrentThread.CurrentCulture=previous;}
    }
    static void EnvironmentFallback(){
        int fallbacks=0;Func<Version> fallback=delegate{fallbacks++;return new Version(6,2,9200,0);};
        Check(Read(delegate{throw new DllNotFoundException();},delegate(string name){throw new System.Security.SecurityException();},fallback)=="6.2.9200.0"&&fallbacks==1,"all sources failing returns the environment version unchanged once");
        foreach(string missing in new[]{"CurrentMajorVersionNumber","CurrentMinorVersionNumber","CurrentBuildNumber"}){
            var values=Registry();values.Remove(missing);Check(Read(delegate{return null;},Reader(values),fallback)=="6.2.9200.0","missing registry component falls back: "+missing);
        }
        foreach(object invalid in new object[]{"invalid",-1,Int64.MaxValue}){
            var values=Registry();values["CurrentBuildNumber"]=invalid;Check(Read(delegate{return null;},Reader(values),fallback)=="6.2.9200.0","invalid registry build falls back: "+invalid);
        }
    }
    static void Reports(){
        string expected=(string)VersionType().GetMethod("Read",Static,null,Type.EmptyTypes,null).Invoke(null,null);
        var previous=DeviceSettings.Current;DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,ReducedMotion=true});
        var owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("No device writes");});
        try{
            DateTime until=DateTime.UtcNow.AddSeconds(4);while(owner.IsRefreshing&&DateTime.UtcNow<until){Application.DoEvents();Thread.Sleep(2);}Check(!owner.IsRefreshing,"offline controller settles");
            Check(owner.CreateFeedbackReport().FullText.Contains("\r\nWindows "+expected+"\r\n"),"feedback report uses the real Windows version");
            Check(owner.DiagnosticSummary().Contains("\r\nWindows "+expected+"\r\n"),"diagnostic summary uses the same Windows version");
            Console.WriteLine("Live Windows version: "+expected);
        }finally{owner.ExitThread();owner.Dispose();DeviceSettings.UseTransientConfiguration(previous);}
    }
    static void AppRuntimeGuards(){
        bool nullReader=false;try{AppRuntime.ReadLineBounded(null,16);}catch(ArgumentNullException){nullReader=true;}
        Check(nullReader,"ReadLineBounded rejects null StreamReader");
        using(var reader=new System.IO.StreamReader(new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("abc\r\n")))) {
            bool negLimit=false;try{AppRuntime.ReadLineBounded(reader,-1);}catch(ArgumentOutOfRangeException){negLimit=true;}
            Check(negLimit,"ReadLineBounded rejects negative limit");
            Check(AppRuntime.ReadLineBounded(reader,3)=="abc","ReadLineBounded accepts exact-limit CRLF line");
            Check(AppRuntime.ReadLineBounded(reader,3)==null,"ReadLineBounded returns null at EOF");
        }
        using(var reader=new System.IO.StreamReader(new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("abcd\n")))) {
            bool overLimit=false;try{AppRuntime.ReadLineBounded(reader,3);}catch(System.IO.InvalidDataException){overLimit=true;}
            Check(overLimit,"ReadLineBounded rejects line exceeding limit");
        }
        bool nullProcess=false;try{using(new ChildProcessJob(null)){}}catch(ArgumentNullException){nullProcess=true;}
        Check(nullProcess,"ChildProcessJob rejects null process without leaking a Job handle");
        var finalizer=typeof(ChildProcessJob).GetMethod("Finalize",BindingFlags.Instance|BindingFlags.NonPublic);
        Check(finalizer!=null&&finalizer.DeclaringType==typeof(ChildProcessJob),"ChildProcessJob defines a finalizer to release kernel Job handles");
    }
    static void UpdateValidationGuards(){
        bool nullJson=false;try{UpdateJson.Read<UpdateReleaseIdentity>(null);}catch(System.IO.InvalidDataException){nullJson=true;}
        Check(nullJson,"UpdateJson.Read rejects null byte array with InvalidDataException");
        bool emptyJson=false;try{UpdateJson.Read<UpdateReleaseIdentity>(new byte[0]);}catch(System.IO.InvalidDataException){emptyJson=true;}
        Check(emptyJson,"UpdateJson.Read rejects empty byte array with InvalidDataException");

        bool nullKey=false;try{UpdatePackageVerifier.VerifySignature(new byte[]{1},new byte[]{1},null);}catch(System.IO.InvalidDataException){nullKey=true;}
        Check(nullKey,"VerifySignature rejects null publicKey with InvalidDataException instead of ArgumentNullException");
        bool blankKey=false;try{UpdatePackageVerifier.VerifySignature(new byte[]{1},new byte[]{1},"   ");}catch(System.IO.InvalidDataException){blankKey=true;}
        Check(blankKey,"VerifySignature rejects blank publicKey with InvalidDataException");

        string dir=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"myfinder-updval-"+Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try{
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir,"release.json"),"null");
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir,"package-manifest.json"),"null");
            bool nullDoc=false;try{UpdatePackageVerifier.ValidateDirectory(dir,"1.4.3",CancellationToken.None);}catch(System.IO.InvalidDataException){nullDoc=true;}
            Check(nullDoc,"ValidateDirectory rejects literal null release/manifest JSON with InvalidDataException");
        }finally{
            if(System.IO.Directory.Exists(dir))System.IO.Directory.Delete(dir,true);
        }

        string tricky=new string('a',UpdateText.MaxNotesLength-1)+"\uD83D\uDE80tail";
        string notes=UpdateText.Notes(tricky);
        Check(notes.Length==UpdateText.MaxNotesLength-1&&!Char.IsSurrogate(notes[notes.Length-1]),"UpdateText.Notes preserves UTF-16 surrogate boundary at MaxNotesLength");
        string bidi=UpdateText.Notes("hello\u202E\u2066\u200E\u200F\u061C\u2028world");
        Check(bidi=="hello\nworld","UpdateText.Notes strips Bidi format chars and normalizes line separator");

        foreach(string badAsset in new[]{".","..","a/b","a\\b",""}){
            bool rejected=false;
            try{UpdateTrust.SponsorAssetUrl("1.4.4",badAsset);}catch(System.IO.InvalidDataException){rejected=true;}
            Check(rejected,"SponsorAssetUrl rejects traversal/invalid asset name: "+badAsset);
        }
        Check(UpdateTrust.SponsorAssetUrl("1.4.4","SHA256SUMS.txt").EndsWith("/1.4.4/SHA256SUMS.txt",StringComparison.Ordinal),"SponsorAssetUrl accepts valid filename");

        Check(UpdateInstallPaths.HasReparseAncestor(@"C:\dir\sub",delegate{throw new UnauthorizedAccessException();}),"HasReparseAncestor fails closed on UnauthorizedAccessException");
        Check(UpdateInstallPaths.HasReparseAncestor(@"C:\dir\sub",delegate{throw new System.IO.IOException();}),"HasReparseAncestor fails closed on IOException");
        Check(!UpdateInstallPaths.HasReparseAncestor(@"C:\dir\sub",delegate{return System.IO.FileAttributes.Directory;}),"HasReparseAncestor allows normal directory chain");

        string stageParent=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"myfinder-updcanon-"+Guid.NewGuid().ToString("N"));
        string stageDir=System.IO.Path.Combine(stageParent,"stage");
        string dummySib=System.IO.Path.Combine(stageParent,"sib");
        System.IO.Directory.CreateDirectory(stageDir);
        System.IO.Directory.CreateDirectory(dummySib);
        try{
            var manifestFiles=new List<UpdateManifestFile>();
            foreach(string req in UpdatePackageVerifier.RequiredFiles){
                string full=System.IO.Path.Combine(stageDir,req.Replace('/',System.IO.Path.DirectorySeparatorChar));
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full));
                string content=req=="release.json"
                    ?"{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\"1.4.4\",\"configSchema\":1,\"engineSchema\":2}"
                    :"ok:"+req;
                System.IO.File.WriteAllText(full,content,new System.Text.UTF8Encoding(false));
                manifestFiles.Add(new UpdateManifestFile{Path=req,Length=new System.IO.FileInfo(full).Length,Sha256=UpdatePackageVerifier.HashFile(full)});
            }
            var manifest=new UpdateManifest{Schema=1,AppId="myfinder-device-battery",Version="1.4.4",ConfigSchema=1,EngineSchema=2,Files=manifestFiles.ToArray()};
            System.IO.File.WriteAllText(System.IO.Path.Combine(stageDir,"package-manifest.json"),UpdateJson.Text(manifest),new System.Text.UTF8Encoding(false));
            string nonCanonical=System.IO.Path.Combine(dummySib,"..","stage");
            UpdatePackageVerifier.ValidateDirectory(nonCanonical,"1.4.4",CancellationToken.None);
            Check(true,"ValidateDirectory accepts non-canonical directory path with .. segments");
        }finally{
            if(System.IO.Directory.Exists(stageParent))System.IO.Directory.Delete(stageParent,true);
        }
    }
    static void DiagnosticsHardeningGuards(){
        // 1. SafeDiagnostic.Clean strips C0/0x7F/C1/Bidi/lone surrogates while preserving valid pairs and path/MAC redaction
        string cleaned=SafeDiagnostic.Clean(@"C:\secret\a.log AA:BB:CC:DD:EE:FF ok"+"\x00\x07\x7F\x85\u202E\u2066\u200E\u200F\u061C\u2028\uD800\uDC00\uDC00\uD800\uD83D\uDDB1\t\r\nend");
        Check(cleaned=="[path] [device] ok\uD800\uDC00\uD83D\uDDB1   end","SafeDiagnostic.Clean strips control/Bidi/lone surrogates while preserving valid pairs and redactions");

        // 2. SnapshotHealth.Describe normalizes Local DateTime to UTC before measuring slow-write elapsed seconds
        DateTime attemptUtc=DateTime.UtcNow.AddSeconds(-1);
        var health=new SnapshotHealth{InFlight=true,LastAttemptUtc=attemptUtc};
        Check(health.Describe(attemptUtc.AddSeconds(1).ToLocalTime())=="正在保存","SnapshotHealth.Describe converts Local now to UTC instead of falsely flagging slow write");
        Check(health.Describe(attemptUtc.AddSeconds(6).ToLocalTime())=="写入响应较慢","SnapshotHealth.Describe reports slow write once >=5s elapsed in UTC");

        // 3. AtomicText.Write works through an ancestor junction.
        string root=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"myfinder-diag-guards-"+Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        string realDir=System.IO.Path.Combine(root,"real");
        string juncDir=System.IO.Path.Combine(root,"junc");
        System.IO.Directory.CreateDirectory(realDir);
        bool juncCreated=false;
        var prevDir=StartupDiagnostics.StartupDirectoryOverride;
        var prevExe=StartupDiagnostics.ExecutablePathOverride;
        var prevApp=StartupDiagnostics.ApprovalReaderOverride;
        var prevClr=StartupDiagnostics.ApprovalClearOverride;
        try{
            string okFile=System.IO.Path.Combine(realDir,"ok.txt");
            AtomicText.Write(okFile,"hello");
            Check(System.IO.File.ReadAllText(okFile)=="hello","AtomicText.Write writes valid local file cleanly");
            bool dirFailed=false;
            try{AtomicText.Write(realDir,"x");}
            catch(System.IO.IOException){dirFailed=true;}
            catch(UnauthorizedAccessException){dirFailed=true;}
            Check(dirFailed&&System.IO.Directory.GetFiles(root,"*.tmp").Length==0,"AtomicText.Write rejects directory target without leaving temp files");

            using(var mk=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe","/c mklink /J \""+juncDir+"\" \""+realDir+"\""){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true})){
                mk.WaitForExit(5000);
                juncCreated=mk.ExitCode==0&&System.IO.Directory.Exists(juncDir);
            }
            if(juncCreated){
                string juncFile=System.IO.Path.Combine(juncDir,"ok.txt");
                AtomicText.Write(juncFile,"updated");
                Check(System.IO.File.ReadAllText(okFile)=="updated","AtomicText.Write replaces a file through an ancestor junction");
            }

            // 4. StartupDiagnostics: shortcut writes through junctions, oversized .lnk guard, and cache invalidation
            string startupDir=System.IO.Path.Combine(root,"startup");
            System.IO.Directory.CreateDirectory(startupDir);
            string fakeExe=System.IO.Path.Combine(root,"AtkMouseBattery.exe");
            System.IO.File.WriteAllText(fakeExe,"stub");
            StartupDiagnostics.StartupDirectoryOverride=delegate{return startupDir;};
            StartupDiagnostics.ExecutablePathOverride=delegate{return fakeExe;};
            StartupDiagnostics.ApprovalReaderOverride=delegate{return null;};
            StartupDiagnostics.ApprovalClearOverride=delegate{};
            // This fixture lives under %TEMP%; the WP-02 temp-folder guard has its own coverage.
            TransientLocation.Override=delegate{return false;};
            StartupDiagnostics.InvalidateCache();

            string status,msg;
            Check(StartupDiagnostics.TrySetEnabled(true,out status,out msg)&&status=="已启用","StartupDiagnostics.TrySetEnabled writes the startup shortcut");

            // Concurrent InvalidateCache during Describe must not poison cache with stale result
            int calls=0;
            string emptyStartup=System.IO.Path.Combine(root,"startup-empty");
            System.IO.Directory.CreateDirectory(emptyStartup);
            StartupDiagnostics.StartupDirectoryOverride=delegate{
                calls++;
                if(calls==1){
                    StartupDiagnostics.InvalidateCache();
                    return emptyStartup;
                }
                return startupDir;
            };
            StartupDiagnostics.InvalidateCache();
            Check(StartupDiagnostics.Describe()=="未设置","first Describe observes empty directory");
            Check(StartupDiagnostics.Describe()=="已启用","InvalidateCache during in-flight Describe prevents stale cache write");

            // Oversized .lnk file (>256 KiB) fails closed to 无法确认
            string hugeDir=System.IO.Path.Combine(root,"startup-huge");
            System.IO.Directory.CreateDirectory(hugeDir);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(hugeDir,"MyFinder 设备电量.lnk"),new byte[256*1024+16]);
            StartupDiagnostics.StartupDirectoryOverride=delegate{return hugeDir;};
            StartupDiagnostics.InvalidateCache();
            Check(StartupDiagnostics.Describe()=="无法确认","StartupDiagnostics.ReadShortcut rejects oversized .lnk > 256 KiB");

            if(juncCreated){
                StartupDiagnostics.StartupDirectoryOverride=delegate{return juncDir;};
                StartupDiagnostics.InvalidateCache();
                string junctionShortcut=System.IO.Path.Combine(realDir,"MyFinder 设备电量.lnk");
                Check(StartupDiagnostics.TrySetEnabled(true,out status,out msg)&&status=="已启用"
                    &&System.IO.File.Exists(junctionShortcut),"StartupDiagnostics enables startup through a junction");
                Check(StartupDiagnostics.TrySetEnabled(false,out status,out msg)&&!System.IO.File.Exists(junctionShortcut),
                    "StartupDiagnostics disables startup through a junction");
            }
        }finally{
            StartupDiagnostics.StartupDirectoryOverride=prevDir;
            StartupDiagnostics.ExecutablePathOverride=prevExe;
            StartupDiagnostics.ApprovalReaderOverride=prevApp;
            StartupDiagnostics.ApprovalClearOverride=prevClr;
            TransientLocation.Override=null;
            StartupDiagnostics.InvalidateCache();
            if(juncCreated&&System.IO.Directory.Exists(juncDir)){
                try{System.IO.Directory.Delete(juncDir,false);}catch(System.IO.IOException ex){SafeDiagnostic.Transition("tests","diag_junc_cleanup:"+ex.GetType().Name);}
            }
            if(System.IO.Directory.Exists(root)){
                try{System.IO.Directory.Delete(root,true);}catch(Exception ex){SafeDiagnostic.Transition("tests","diag_cleanup:"+ex.GetType().Name);}
            }
        }
    }
    static void NativeSupportGuards(){
        // 1. All P/Invokes in NativeDisplay and DeviceEventsWindow pin DllImportSearchPath.System32
        int totalDll=0; bool allSys32=true;
        foreach(Type t in new[]{typeof(NativeDisplay),typeof(DeviceEventsWindow)}){
            foreach(var mi in t.GetMethods(BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public)){
                if(Attribute.IsDefined(mi,typeof(System.Runtime.InteropServices.DllImportAttribute))){
                    totalDll++;
                    var sp=(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute)Attribute.GetCustomAttribute(mi,typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute));
                    if(sp==null||sp.Paths!=System.Runtime.InteropServices.DllImportSearchPath.System32) allSys32=false;
                }
            }
        }
        Check(totalDll>=24&&allSys32,"NativeDisplay and DeviceEventsWindow pin all Win32/shcore/shell32/wtsapi32 P/Invokes to System32");

        // 2. WM_SETTINGCHANGE LParam pointer safety guard rejects null/small integer LParam while keeping valid pointers for both WParam==0 and SPI_* broadcasts
        Check(DeviceEventsWindow.ShouldReadSettingChangeArea(new IntPtr(0x002A),new IntPtr(0x100000)),"ShouldReadSettingChangeArea preserves PtrToStringUni for SPI_* broadcast with valid pointer LParam");
        Check(!DeviceEventsWindow.ShouldReadSettingChangeArea(IntPtr.Zero,IntPtr.Zero),"ShouldReadSettingChangeArea rejects null LParam");
        Check(!DeviceEventsWindow.ShouldReadSettingChangeArea(IntPtr.Zero,new IntPtr(42)),"ShouldReadSettingChangeArea rejects small non-pointer integer LParam");
        Check(DeviceEventsWindow.ShouldReadSettingChangeArea(IntPtr.Zero,new IntPtr(0x20000)),"ShouldReadSettingChangeArea allows valid user-space pointer with WParam==0");

        // 3. ShowPanelSignal safely waits for in-flight callback via Monitor.Wait without temporary wait-handle use-after-close
        string sigName="Local\\MyFinderTest.ShowPanel."+Guid.NewGuid().ToString("N");
        var entered=new ManualResetEventSlim(false);
        var release=new ManualResetEventSlim(false);
        int callbackCount=0;
        var sig=new ShowPanelSignal(sigName);
        sig.Listen(delegate{
            Interlocked.Increment(ref callbackCount);
            entered.Set();
            release.Wait(2000);
        });
        sig.Request();
        Check(entered.Wait(2000),"ShowPanelSignal delivers initial signal to listener");
        var disposeDone=new ManualResetEventSlim(false);
        var closer=new Thread((ThreadStart)delegate{sig.Dispose();disposeDone.Set();});
        closer.Start();
        Thread.Sleep(50);
        Check(!disposeDone.IsSet,"ShowPanelSignal.Dispose waits cleanly while callback is active");
        release.Set();
        Check(disposeDone.Wait(2000),"ShowPanelSignal.Dispose finishes promptly once callback completes");
        closer.Join(2000);
        entered.Dispose();
        release.Dispose();
        disposeDone.Dispose();
        Check(callbackCount==1,"ShowPanelSignal invoked callback once cleanly");
    }
    [STAThread] static int Main(){
        Run("native Windows version priority and revision format",NativePriority);Run("registry Windows version fallback",RegistryFallback);Run("environment Windows version fallback",EnvironmentFallback);Run("Windows version in reports",Reports);Run("AppRuntime bounded reader and ChildProcessJob lifetime",AppRuntimeGuards);Run("UpdateValidation null JSON/key and surrogate/bidi notes guards",UpdateValidationGuards);Run("Diagnostics junction, sanitization, clock, and startup cache race guards",DiagnosticsHardeningGuards);Run("NativeSupport System32 P/Invokes, WM_SETTINGCHANGE LParam, and ShowPanelSignal drain",NativeSupportGuards);
        Console.WriteLine(checks+" checks, "+failures+" failed groups");return failures==0?0:1;
    }
}
