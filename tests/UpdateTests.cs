using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

static class UpdateTests {
    static int passed;
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);passed++;}
    static void Reject(Action action,string name){bool rejected=false;try{action();}catch(Exception){rejected=true;}Check(rejected,name);}
    static void Throws<T>(Action action,string name) where T:Exception {bool rejected=false;try{action();}catch(T){rejected=true;}Check(rejected,name);}
    static void HelperEnvironment(string root){
        const string sentinel="MYFINDER_UPDATE_TEST_ENV";
        string modules=Environment.GetEnvironmentVariable("PSModulePath"),previous=Environment.GetEnvironmentVariable(sentinel);
        try {
            string inherited=Path.Combine(root,"PowerShell 7 modules");
            Environment.SetEnvironmentVariable("PSModulePath",inherited);Environment.SetEnvironmentVariable(sentinel,"preserved");
            var start=UpdateProcess.HelperStartInfo(Path.Combine(root,"Apply-Update.ps1"),new string[0]);
            Check(!start.EnvironmentVariables.ContainsKey("PSModulePath"),"helper drops inherited PSModulePath");
            Check(Environment.GetEnvironmentVariable("PSModulePath")==inherited,"helper leaves parent PSModulePath unchanged");
            foreach(System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
                if(!((string)variable.Key).Equals("PSModulePath",StringComparison.OrdinalIgnoreCase))
                    Check(start.EnvironmentVariables[(string)variable.Key]==(string)variable.Value,"helper preserves environment variable "+variable.Key);
        }finally{Environment.SetEnvironmentVariable("PSModulePath",modules);Environment.SetEnvironmentVariable(sentinel,previous);}
    }
    static void FailureNotification(string root){
        string data=Path.Combine(root,"failure notification");Directory.CreateDirectory(data);
        string path=Path.Combine(data,"update-result.json"),reason="fixture hash validation failed";
        using(var dispatch=new Control()){
            dispatch.CreateControl();var handle=dispatch.Handle;
            foreach(string status in new[]{"failed","failed","success"}){
                bool notified=status=="failed"&&File.Exists(path);int changes=0,balloons=0;
                var result=new UpdateResult {Schema=1,Status=status,Version="1.3.6",Reason=reason,Notified=notified};
                string original=UpdateJson.Text(result);File.WriteAllText(path,original);
                var controller=(UpdateController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(UpdateController));
                var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                typeof(UpdateController).GetField("data",flags).SetValue(controller,data);
                typeof(UpdateController).GetField("dispatch",flags).SetValue(controller,dispatch);
                typeof(UpdateController).GetField("changed",flags).SetValue(controller,(Action)delegate{changes++;});
                typeof(UpdateController).GetField("balloon",flags).SetValue(controller,(Action<string,string,bool>)delegate(string title,string text,bool update){
                    balloons++;Check(title=="上次更新失败"&&text==reason&&!update,"failure notification shows the persisted reason");
                });
                typeof(UpdateController).GetMethod("Initialize",flags).Invoke(controller,null);Application.DoEvents();
                Check(controller.LastFailure==(status=="failed"?reason:null),"next launch exposes only failed update reasons");
                Check(changes==(status=="failed"?1:0)&&balloons==(status=="failed"&&!notified?1:0),"failure notification is shown once across launches");
                if(status=="success")Check(File.ReadAllText(path)==original,"success result path remains unchanged");
                else Check(UpdateJson.ReadFile<UpdateResult>(path,16384).Notified,"failure notification acknowledgement is persisted");
            }
        }
    }
    sealed class Http:IAuthorizedUpdateTransport {
        internal readonly Queue<UpdateResponse> Responses=new Queue<UpdateResponse>();
        internal readonly List<Uri> Requests=new List<Uri>();
        internal readonly List<string> SentETags=new List<string>();
        internal readonly List<bool> SentCompressed=new List<bool>();
        internal readonly List<string> SentSupporterTokens=new List<string>();
        internal bool Timeout;
        internal WebExceptionStatus? Failure;
        public UpdateResponse Get(Uri uri,CancellationToken token){return Get(uri,null,false,null,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,CancellationToken token){return Get(uri,ifNoneMatch,acceptCompressed,null,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,string supporterToken,CancellationToken token){token.ThrowIfCancellationRequested();Requests.Add(uri);SentETags.Add(ifNoneMatch);SentCompressed.Add(acceptCompressed);SentSupporterTokens.Add(supporterToken);if(Timeout||Failure.HasValue)throw new WebException("fixture network failure",Failure??WebExceptionStatus.Timeout);return Responses.Dequeue();}
        internal void Reply(string text,int status=200,string location=null,long length=-1,string retry=null,string remaining=null,string reset=null,string etag=null){Responses.Enqueue(new UpdateResponse(status,new MemoryStream(Encoding.UTF8.GetBytes(text)),length,location,retry,remaining,reset,etag));}
        internal void Bytes(byte[] bytes){Responses.Enqueue(new UpdateResponse(200,new MemoryStream(bytes),bytes.Length,null,null));}
    }
    sealed class Installer:IUpdateInstaller {
        internal bool Stable=true;internal int Starts;
        internal bool LastPortableInstall;
        internal string Root,Package;
        public bool IsStable(CancellationToken token){return Stable;}
        public void Start(PreparedUpdate update){Starts++;LastPortableInstall=update.PortableInstall;Root=update.InstallDirectory;Package=update.PackageDirectory;}
    }
    static void CatalogConnectionRecovery(string root,DateTime now){
        string path=Path.Combine(root,"connection-retry.json");
        var http=new Http {Timeout=true};
        var checker=new UpdateChecker(http,path,"1.3.11-beta.10",now.AddHours(-1));
        checker.Check(true,true,now);
        Check(checker.ErrorCode=="update_timeout"&&http.Requests.Count==1,"failed catalogue attempt is recorded");
        checker=new UpdateChecker(http,path,"1.3.11-beta.10",now);
        checker.Check(true,true,now.AddMinutes(15).AddTicks(-1));
        checker.Check(true,false,now.AddMinutes(15));
        Check(http.Requests.Count==1,"persisted recovery waits 15 minutes and respects automatic-check setting");
        checker.Check(true,true,now.AddMinutes(15));
        Check(http.Requests.Count==2&&checker.ErrorCode=="update_timeout","one early retry after transient failure");
        checker.Check(true,true,now.AddHours(6).AddMinutes(15).AddTicks(-1));
        Check(http.Requests.Count==2,"failed early retry returns to six-hour cadence");
        http.Timeout=false;
        http.Reply(UpdateJson.Text(new[]{Release("1.3.11-beta.12")}));
        var release=checker.Check(true,true,now.AddHours(6).AddMinutes(15));
        Check(release!=null&&release.Version=="1.3.11-beta.12","recovered network finds the next beta");
        checker.Check(true,true,now.AddHours(6).AddMinutes(30));
        Check(http.Requests.Count==3,"success restores normal automatic cadence");

        path=Path.Combine(root,"manual-network-recovery.json");
        http=new Http {Timeout=true};
        checker=new UpdateChecker(http,path,"1.3.11-beta.10",now.AddHours(-1));
        checker.Check(true,true,now);
        http.Timeout=false;http.Reply("limited",429,null,-1,"7200");http.Reply("web-limited",429,null,-1,"7200");
        checker.Check(false,false,now.AddMinutes(1));
        Check(http.Requests.Count==3,"manual check retries api then falls back to github.com web feed");
        checker.Check(true,true,now.AddMinutes(16));checker.Check(false,false,now.AddHours(1));
        Check(http.Requests.Count==3,"server limit wins over transient recovery and manual checks when both channels are limited");

        foreach(var failure in new[]{WebExceptionStatus.ConnectFailure,WebExceptionStatus.TrustFailure}){
            http=new Http {Failure=failure};
            checker=new UpdateChecker(http,Path.Combine(root,"retry-"+failure+".json"),"1.3.11-beta.10",now.AddHours(-1));
            checker.Check(true,true,now);
            http.Failure=null;http.Reply(UpdateJson.Text(new[]{Release("1.3.11-beta.12")}));
            release=checker.Check(true,true,now.AddMinutes(15));
            if(failure==WebExceptionStatus.ConnectFailure){
                Check(release!=null&&release.Version=="1.3.11-beta.12","connection recovery offers the beta on the early retry");
                checker.Check(true,true,now.AddMinutes(30));
                Check(http.Requests.Count==2,"successful early discovery clears recovery");
            }else Check(release==null&&http.Requests.Count==1,"TLS trust failure does not schedule an early request");
        }
    }
    sealed class Clock {
        internal double Seconds;
        internal TimeSpan Now(){return TimeSpan.FromSeconds(Seconds);}
    }
    sealed class SlowStream:MemoryStream {
        readonly Clock clock;readonly double[] delays;
        internal int Reads;internal Action OnRead;
        internal SlowStream(Clock timer,int bytes,params double[] waits):base(new byte[bytes]){clock=timer;delays=waits;}
        public override int Read(byte[] buffer,int offset,int count){
            if(Reads<delays.Length)clock.Seconds+=delays[Reads];Reads++;
            if(OnRead!=null)OnRead();return base.Read(buffer,offset,Math.Min(count,1));
        }
    }
    static Http SlowHttp(SlowStream body,long length){var http=new Http();http.Responses.Enqueue(new UpdateResponse(200,body,length,null,null));return http;}
    static void NetworkTimeouts(){
        var uri=new Uri("https://release-assets.githubusercontent.com/package.zip");
        var clock=new Clock();var body=new SlowStream(clock,8,Enumerable.Repeat(20.0,8).ToArray());var http=SlowHttp(body,8);
        using(var output=new MemoryStream()){
            int reports=0;
            UpdateNetwork.Download(http,uri,output,100,CancellationToken.None,delegate(long count,long total){reports++;Check(count==reports&&total==8,"slow transfer reports cumulative progress");},clock.Now);
            Check(clock.Seconds==160&&output.Length==8&&reports==8,"continuous slow download survives more than 120 seconds");
        }
        foreach(bool eof in new[]{false,true}){
            clock=new Clock();body=new SlowStream(clock,eof?1:2,1,45);http=SlowHttp(body,-1);
            using(var output=new MemoryStream()){
                Throws<TimeoutException>(()=>UpdateNetwork.Download(http,uri,output,100,CancellationToken.None,null,clock.Now),"45 second stall fails, including EOF="+eof);
                Check(output.Length==1&&clock.Seconds==46,"stalled transfer stops before writing late data");
            }
        }
        clock=new Clock();body=new SlowStream(clock,90,Enumerable.Repeat(20.0,90).ToArray());http=SlowHttp(body,90);
        using(var output=new MemoryStream()){
            Throws<TimeoutException>(()=>UpdateNetwork.Download(http,uri,output,100,CancellationToken.None,null,clock.Now),"active download still stops at the 30 minute total limit");
            Check(clock.Seconds==1800&&output.Length==89,"total limit is independent of continuing progress");
        }
        // Release metadata, checksums and signatures all use Fetch and retain its 120 second cap.
        foreach(var small in new[]{new Uri(UpdateTrust.ApiUrl),new Uri("https://github.com/SHA256SUMS.txt"),new Uri("https://github.com/SHA256SUMS.txt.sig")}){
            clock=new Clock();body=new SlowStream(clock,8,Enumerable.Repeat(20.0,8).ToArray());http=SlowHttp(body,8);
            Throws<TimeoutException>(()=>UpdateNetwork.Fetch(http,small,100,CancellationToken.None,null,clock.Now),"small request retains its total timeout: "+small.AbsolutePath);
            Check(clock.Seconds==140,"small request is not extended to the package deadline");
        }
        clock=new Clock();body=new SlowStream(clock,3);http=SlowHttp(body,3);
        using(var token=new CancellationTokenSource())using(var output=new MemoryStream()){
            Throws<OperationCanceledException>(()=>UpdateNetwork.Download(http,uri,output,100,token.Token,delegate(long count,long total){token.Cancel();},clock.Now),"cancel from progress is observed before another read");
            Check(body.Reads==1&&output.Length==1,"cancel does not attempt another potentially blocking read");
        }
        clock=new Clock();body=new SlowStream(clock,3);http=SlowHttp(body,3);
        using(var token=new CancellationTokenSource())using(var output=new MemoryStream()){
            body.OnRead=delegate{token.Cancel();throw new IOException("fixture aborted read");};
            Throws<OperationCanceledException>(()=>UpdateNetwork.Download(http,uri,output,100,token.Token,null,clock.Now),"aborted read is reported as cancellation");
            Check(body.Reads==1&&output.Length==0,"cancelled read writes no data");
        }
        clock=new Clock();body=new SlowStream(clock,3);http=SlowHttp(body,3);
        using(var token=new CancellationTokenSource())using(var output=new MemoryStream()){
            token.Cancel();Throws<OperationCanceledException>(()=>UpdateNetwork.Download(http,uri,output,100,token.Token,null,clock.Now),"pre-cancelled transfer is refused");
            Check(http.Requests.Count==0&&body.Reads==0,"pre-cancelled transfer sends no HTTP");
        }
    }
    static UpdateAsset Asset(string version,string name){return new UpdateAsset {Name=name,Size=100,Url="https://github.com/wushuai0802/myfinder-device-battery/releases/download/v"+version+"/"+name};}
    static UpdateRelease Release(string version,bool pre=false){return new UpdateRelease {Tag="v"+version,Prerelease=pre,Body="<script>bad()</script>\r\n[click](file:///C:/x)",Assets=new[]{Asset(version,UpdateTrust.ZipName(version)),Asset(version,"SHA256SUMS.txt"),Asset(version,"SHA256SUMS.txt.sig")}};}
    static void PlainReleaseNotes(){
        foreach(string text in new[]{"<script>bad()</script>\r\n[click](file:///C:/x)",@"{\rtf1\ansi\b This must remain literal RTF text\b0}","https://example.invalid/\r\nfile:///C:/x\r\n[click](javascript:bad())"}){
            var release=Release("1.3.6");release.Body=text;
            using(var dialog=new UpdateDialog(release,true)){
                // The visual brief requires 1.4x line spacing. Both native edit
                // types must preserve the same read-only, plain-text contract.
                var notes=dialog.Controls.Find("ReleaseNotes",true).Single() as TextBoxBase;
                Check(notes!=null&&notes.ReadOnly&&notes.Multiline,"release notes use a read-only native multiline text control");
                dialog.Opacity=0;dialog.ShowInTaskbar=false;dialog.Show();Application.DoEvents();
                Check(notes.Text.Replace("\r\n","\n")==text.Replace("\r\n","\n"),"HTML, RTF and URL release notes remain literal text after native handle creation");
                var rich=notes as RichTextBox;
                Check(rich==null||!rich.DetectUrls,"release notes do not generate active links");
            }
        }
    }
    static string Hash(byte[] bytes){using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();}
    static byte[] Zip(string version,string app="myfinder-device-battery",string extra=null,bool badHash=false,int attributes=0){
        var files=new Dictionary<string,byte[]>();
        files["release.json"]=Encoding.UTF8.GetBytes("{\"schema\":1,\"appId\":\""+app+"\",\"version\":\""+version+"\",\"assemblyVersion\":\"1.3.6.0\",\"configSchema\":1,\"engineSchema\":2}");
        foreach(string path in UpdatePackageVerifier.RequiredFiles)if(!files.ContainsKey(path))files[path]=Encoding.UTF8.GetBytes("fixture "+path);
        var rows=files.Select(p=>"{\"path\":\""+p.Key+"\",\"length\":"+p.Value.Length+",\"sha256\":\""+(badHash?new string('0',64):Hash(p.Value))+"\"}");
        files["package-manifest.json"]=Encoding.UTF8.GetBytes("{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\""+version+"\",\"configSchema\":1,\"engineSchema\":2,\"files\":["+String.Join(",",rows)+"]}");
        using(var output=new MemoryStream()){
            using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true)){
                foreach(var file in files)using(var stream=zip.CreateEntry(file.Key).Open())stream.Write(file.Value,0,file.Value.Length);
                if(extra!=null){var entry=zip.CreateEntry(extra);entry.ExternalAttributes=attributes;using(var stream=entry.Open())stream.WriteByte(1);}
            }return output.ToArray();
        }
    }
    // W0: online VerifyAndExtract keeps accepting the legacy clean ZIP, accepts a v2.3 offline ZIP whose embedded
    // package-manifest.json.sig verifies with the trusted key, and rejects tampered/foreign signatures and other extras.
    static void OnlineZipEmbeddedSignatureChecks(string root,RSACryptoServiceProvider key,RSACryptoServiceProvider other){
        string dir=Path.Combine(root,"online-embedded-sig");Directory.CreateDirectory(dir);
        string publicKey=key.ToXmlString(false),name=UpdateTrust.ZipName("1.3.6");
        Func<string,byte[],string> place=delegate(string tag,byte[] zipBytes){
            string folder=Path.Combine(dir,tag);Directory.CreateDirectory(folder);string zip=Path.Combine(folder,name);File.WriteAllBytes(zip,zipBytes);return zip;
        };
        Action<string,string> verify=delegate(string zip,string dest){
            byte[] sums=Encoding.UTF8.GetBytes(UpdatePackageVerifier.HashFile(zip)+"  "+name+"\n");
            UpdatePackageVerifier.VerifyAndExtract(zip,sums,key.SignData(sums,CryptoConfig.MapNameToOID("SHA256")),publicKey,Path.Combine(dir,dest),"1.3.6",CancellationToken.None,"");
        };
        byte[] clean=Zip("1.3.6");
        verify(place("clean",clean),"clean-out");
        Check(!File.Exists(Path.Combine(dir,"clean-out","package-manifest.json.sig")),"online VerifyAndExtract still accepts legacy clean ZIP");
        byte[] embedded=ZipWithEmbeddedManifestSig(clean,key);
        verify(place("embedded",embedded),"embedded-out");
        Check(File.Exists(Path.Combine(dir,"embedded-out","package-manifest.json.sig")),"online VerifyAndExtract accepts v2.3 offline ZIP with verified embedded signature");
        Throws<InvalidDataException>(delegate{verify(place("foreign",ZipWithEmbeddedManifestSig(clean,other)),"foreign-out");},"online VerifyAndExtract rejects embedded signature from an untrusted key");
        Check(!Directory.Exists(Path.Combine(dir,"foreign-out")),"rejected embedded signature leaves no extraction directory");
        byte[] tampered;
        using(var ms=new MemoryStream()){
            ms.Write(clean,0,clean.Length);ms.Position=0;
            using(var za=new ZipArchive(ms,ZipArchiveMode.Update,true)){
                byte[] sig=key.SignData(ReadZipManifestBytes(clean),CryptoConfig.MapNameToOID("SHA256"));sig[7]^=0x40;
                using(var s=za.CreateEntry("package-manifest.json.sig").Open())s.Write(sig,0,sig.Length);
            }
            tampered=ms.ToArray();
        }
        Throws<InvalidDataException>(delegate{verify(place("tampered",tampered),"tampered-out");},"online VerifyAndExtract rejects tampered embedded signature");
        Throws<InvalidDataException>(delegate{verify(place("junk",Zip("1.3.6",extra:"package-manifest.json.sig")),"junk-out");},"online VerifyAndExtract rejects unsigned placeholder signature");
        byte[] extraPlusSig;
        using(var ms=new MemoryStream()){
            ms.Write(embedded,0,embedded.Length);ms.Position=0;
            using(var za=new ZipArchive(ms,ZipArchiveMode.Update,true))using(var s=za.CreateEntry("outputs/extra.exe").Open())s.WriteByte(1);
            extraPlusSig=ms.ToArray();
        }
        Throws<InvalidDataException>(delegate{verify(place("extra",extraPlusSig),"extra-out");},"valid embedded signature does not admit unlisted payload files");
    }
    static void UnpackedPackages(string root,RSACryptoServiceProvider key,RSACryptoServiceProvider other){
        string directory=Path.Combine(root,"unpacked"),archive=Path.Combine(root,"unpacked.zip");
        File.WriteAllBytes(archive,Zip("1.3.6"));
        UpdatePackageVerifier.ExtractAndValidate(archive,directory,"1.3.6",CancellationToken.None);
        string manifest=Path.Combine(directory,"package-manifest.json"),signature=manifest+".sig",payload=Path.Combine(directory,"engine","server.py");
        byte[] originalManifest=File.ReadAllBytes(manifest),originalPayload=File.ReadAllBytes(payload);
        byte[] signed=key.SignData(originalManifest,CryptoConfig.MapNameToOID("SHA256"));string publicKey=key.ToXmlString(false);
        File.WriteAllBytes(signature,signed);
        Action verify=delegate{UpdatePackageVerifier.VerifyUnpackedDirectory(directory,"1.3.6",null,CancellationToken.None,publicKey);};
        verify();Check(true,"signed unpacked package accepts raw binary signature");
        byte[] largeManifest=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(originalManifest)+new string(' ',262144));
        File.WriteAllBytes(manifest,largeManifest);File.WriteAllBytes(signature,key.SignData(largeManifest,CryptoConfig.MapNameToOID("SHA256")));
        verify();Check(true,"signed manifest above checksum size limit remains valid within manifest limit");
        File.WriteAllBytes(manifest,originalManifest);File.WriteAllBytes(signature,signed);
        Throws<InvalidDataException>(delegate{UpdatePackageVerifier.VerifyAndExtract(archive,largeManifest,signed,publicKey,Path.Combine(root,"oversized-sums"),"1.3.6",CancellationToken.None);},"checksum verification retains its smaller size limit");
        Throws<InvalidDataException>(delegate{UpdatePackageVerifier.ValidateDirectory(directory,"1.3.6",CancellationToken.None);},"default ZIP directory gate rejects standalone signature");
        File.WriteAllBytes(archive,Zip("1.3.6",extra:"package-manifest.json.sig"));
        Throws<InvalidDataException>(delegate{UpdatePackageVerifier.ExtractAndValidate(archive,Path.Combine(root,"zip-with-signature"),"1.3.6",CancellationToken.None);},"ZIP extraction rejects unlisted standalone signature");
        OnlineZipEmbeddedSignatureChecks(root,key,other);
        string external=Path.Combine(root,"external.sig");File.WriteAllBytes(external,signed);
        UpdatePackageVerifier.VerifyUnpackedDirectory(directory,"1.3.6",external,CancellationToken.None,publicKey);
        Check(true,"explicit external signature verifies with root signature present");
        byte[] badRootSig=(byte[])signed.Clone();badRootSig[0]^=1;File.WriteAllBytes(signature,badRootSig);
        Throws<InvalidDataException>(delegate{UpdatePackageVerifier.VerifyUnpackedDirectory(directory,"1.3.6",external,CancellationToken.None,publicKey);},"external signature rejects tampered root signature content");
        File.WriteAllBytes(signature,signed);
        Throws<InvalidDataException>(delegate{UpdatePackageVerifier.VerifyUnpackedDirectory(directory,"1.3.6",null,CancellationToken.None,other.ToXmlString(false));},"unpacked package rejects wrong key");
        var changedPayload=(byte[])originalPayload.Clone();changedPayload[0]^=1;File.WriteAllBytes(payload,changedPayload);
        Throws<InvalidDataException>(verify,"unpacked payload hash tampering rejected");
        File.WriteAllBytes(payload,new byte[0]);Throws<InvalidDataException>(verify,"unpacked payload length tampering rejected");
        File.WriteAllBytes(payload,originalPayload);
        File.WriteAllText(manifest,Encoding.UTF8.GetString(originalManifest)+" ",new UTF8Encoding(false));
        Throws<InvalidDataException>(verify,"unpacked raw manifest byte tampering rejected");File.WriteAllBytes(manifest,originalManifest);
        File.Delete(signature);Throws<FileNotFoundException>(verify,"missing unpacked signature rejected");
        Throws<InvalidDataException>(delegate{UpdatePackageVerifier.VerifyUnpackedDirectory(directory,"1.3.6",external,CancellationToken.None,publicKey);},"external signature cannot bypass missing root signature");
        File.WriteAllBytes(signature,new byte[0]);Throws<InvalidDataException>(verify,"empty unpacked signature rejected");
        byte[] damaged=(byte[])signed.Clone();damaged[0]^=1;File.WriteAllBytes(signature,damaged);
        Throws<InvalidDataException>(verify,"corrupt unpacked signature rejected");File.WriteAllBytes(signature,signed);
        string evil=Path.Combine(directory,"evil.dll");File.WriteAllText(evil,"unlisted");
        Throws<InvalidDataException>(verify,"unlisted unpacked executable rejected");File.Delete(evil);
        var identity=UpdateJson.Read<UpdateManifest>(originalManifest);
        var entries=new List<UpdateManifestFile>(identity.Files);
        entries.Add(new UpdateManifestFile {Path="package-manifest.json.sig",Length=signed.Length,Sha256=Hash(signed)});
        identity.Files=entries.ToArray();byte[] selfListed=Encoding.UTF8.GetBytes(UpdateJson.Text(identity));
        File.WriteAllBytes(manifest,selfListed);File.WriteAllBytes(signature,key.SignData(selfListed,CryptoConfig.MapNameToOID("SHA256")));
        Throws<InvalidDataException>(verify,"authentic manifest cannot self-list its standalone signature");
        File.WriteAllBytes(manifest,originalManifest);File.WriteAllBytes(signature,signed);
        Throws<InvalidDataException>(delegate{UpdatePackageVerifier.VerifyUnpackedDirectory(directory,"1.3.7",null,CancellationToken.None,publicKey);},"unpacked version mismatch rejected");
        Throws<OperationCanceledException>(delegate{UpdatePackageVerifier.VerifyUnpackedDirectory(directory,"1.3.6",null,new CancellationToken(true),publicKey);},"unpacked verification honors cancellation");
        Check(UpdatePackageVerifier.RunCliVerifyUnpacked(new[]{"--verify-unpacked-package",directory,"1.3.6"})==1,"CLI always rejects ephemeral key with built-in trust");
        Check(UpdatePackageVerifier.RunCliVerifyUnpacked(new[]{"--verify-unpacked-package",directory,"1.3.6",external})==1,"CLI explicit signature still uses built-in trust");
        Check(UpdatePackageVerifier.RunCliVerifyUnpacked(new[]{"--verify-unpacked-package",directory,"bad-version"})==1,"CLI rejects invalid version");
        Check(UpdatePackageVerifier.RunCliVerifyUnpacked(new[]{"--verify-unpacked-package",directory,"1.3.6",external,publicKey})==1,"CLI rejects external public key argument");
        Check(UpdatePackageVerifier.RunCliVerifyUnpacked(null)==1&&UpdatePackageVerifier.RunCliVerifyUnpacked(new string[0])==1&&UpdatePackageVerifier.RunCliVerifyUnpacked(new[]{"wrong-command",directory,"1.3.6"})==1,"CLI rejects malformed command lines");
        verify();Check(true,"unpacked fixture restored after negative cases");
    }
    static void UpdateBackoffPolicy(string root){
        var now=new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc);string path;UpdateBackoffInfo wait;Http http;UpdateChecker checker;
        path=Path.Combine(root,"backoff-seconds.json");http=new Http();http.Reply("limited",403,null,-1,"120");checker=new UpdateChecker(http,path,"1.3.4",now.AddDays(-1));Check(checker.Check(true,true,now)==null,"120-second rate limit is quiet");wait=checker.Backoff(UpdateBackoffScope.Catalog,now);Check(wait.Source=="server"&&wait.UntilUtc==now.AddMinutes(2)&&wait.FailureCount==1,"valid Retry-After seconds set a two-minute catalog wait");Check(checker.DownloadsAllowed(now.AddMinutes(3)),"catalog wait does not block the asset channel");
        path=Path.Combine(root,"backoff-date.json");http=new Http();http.Reply("limited",403,null,-1,now.AddMinutes(7).ToString("R"));checker=new UpdateChecker(http,path,"1.3.4",now.AddDays(-1));checker.Check(true,true,now);wait=checker.Backoff(UpdateBackoffScope.Catalog,now);Check(wait.Source=="server"&&wait.UntilUtc==now.AddMinutes(7),"HTTP-date Retry-After is parsed as UTC");
        foreach(string invalid in new[]{"12:00:00","2099-01-01"}){path=Path.Combine(root,"backoff-non-http-date-"+invalid.Replace(':','-')+".json");checker=new UpdateChecker(new Http(),path,"1.3.4",now.AddDays(-1));checker.Defer(new UpdateHttpFailure(403,invalid),now,UpdateBackoffScope.Catalog);wait=checker.Backoff(UpdateBackoffScope.Catalog,now);Check(wait.Source=="fallback"&&wait.UntilUtc==now.AddMinutes(5),"non-HTTP-date Retry-After uses five-minute fallback: "+invalid);}
        path=Path.Combine(root,"backoff-reset.json");http=new Http();http.Reply("limited",429,null,-1,null,"0",((long)(now.AddMinutes(15)-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalSeconds).ToString());checker=new UpdateChecker(http,path,"1.3.4",now.AddDays(-1));checker.Check(true,true,now);wait=checker.Backoff(UpdateBackoffScope.Catalog,now);Check(wait.Source=="server"&&wait.UntilUtc==now.AddMinutes(15),"remaining zero plus reset epoch sets the catalog wait");
        path=Path.Combine(root,"backoff-combined.json");http=new Http();http.Reply("limited",403,null,-1,"120","0",((long)(now.AddMinutes(10)-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalSeconds).ToString());checker=new UpdateChecker(http,path,"1.3.4",now.AddDays(-1));checker.Check(true,true,now);wait=checker.Backoff(UpdateBackoffScope.Catalog,now);Check(wait.UntilUtc==now.AddMinutes(10),"multiple valid server deadlines use the latest");
        path=Path.Combine(root,"backoff-fallback.json");checker=new UpdateChecker(new Http(),path,"1.3.4",now.AddDays(-1));checker.Defer(new UpdateHttpFailure(403,"-1","bad","-1"),now,UpdateBackoffScope.Catalog);wait=checker.Backoff(UpdateBackoffScope.Catalog,now);Check(wait.Source=="fallback"&&wait.UntilUtc==now.AddMinutes(5)&&wait.FailureCount==1,"invalid headers use a five-minute fallback");checker.Defer(new UpdateHttpFailure(403,"overflow"),now.AddMinutes(5),UpdateBackoffScope.Catalog);wait=checker.Backoff(UpdateBackoffScope.Catalog,now.AddMinutes(5));Check(wait.UntilUtc==now.AddMinutes(15)&&wait.FailureCount==2,"fallback grows exponentially after a consecutive failure");checker.Defer(new UpdateHttpFailure(403,"bad"),now.AddMinutes(15),UpdateBackoffScope.Catalog);checker.Defer(new UpdateHttpFailure(403,"bad"),now.AddMinutes(35),UpdateBackoffScope.Catalog);checker.Defer(new UpdateHttpFailure(403,"bad"),now.AddMinutes(75),UpdateBackoffScope.Catalog);wait=checker.Backoff(UpdateBackoffScope.Catalog,now.AddMinutes(75));Check(wait.UntilUtc==now.AddMinutes(135)&&wait.FailureCount==5,"fallback caps at one hour");checker.Complete(UpdateBackoffScope.Catalog);wait=checker.Backoff(UpdateBackoffScope.Catalog,now.AddMinutes(75));Check(wait.UntilUtc==DateTime.MinValue&&wait.FailureCount==0,"successful catalog completion clears its wait and count");
        path=Path.Combine(root,"backoff-legacy.json");var legacy=new UpdateState {NotBeforeUtc=now.AddDays(1),SkippedVersion="1.3.5",SeenVersion="1.3.4",NotifiedVersion="1.3.3",AvailableRelease=Release("1.3.6")};File.WriteAllText(path,UpdateJson.Text(legacy));checker=new UpdateChecker(new Http(),path,"1.3.4",now.AddDays(-1));wait=checker.Backoff(UpdateBackoffScope.Catalog,now);Check(wait.Source=="legacy"&&wait.UntilUtc==now.AddDays(1),"legacy unknown wait remains conservative and identifies its source");Check(!checker.DownloadsAllowed(now.AddHours(1)),"legacy wait still protects downloads");var restored=UpdateJson.ReadFile<UpdateState>(path,65536);Check(restored.SkippedVersion=="1.3.5"&&restored.SeenVersion=="1.3.4"&&restored.NotifiedVersion=="1.3.3"&&restored.AvailableRelease!=null,"legacy cache and four notification markers survive migration");
        path=Path.Combine(root,"backoff-asset.json");checker=new UpdateChecker(new Http(),path,"1.3.4",now.AddDays(-1));checker.Defer(new UpdateHttpFailure(429,"60"),now,UpdateBackoffScope.Asset);Check(checker.Backoff(UpdateBackoffScope.Asset,now).UntilUtc==now.AddMinutes(1)&&checker.Backoff(UpdateBackoffScope.Catalog,now).UntilUtc==DateTime.MinValue,"asset wait is recorded independently");checker.Complete(UpdateBackoffScope.Asset);Check(checker.Backoff(UpdateBackoffScope.Asset,now).UntilUtc==DateTime.MinValue,"successful asset completion clears only its wait");
        path=Path.Combine(root,"backoff-cached.json");legacy=new UpdateState {CatalogNotBeforeUtc=now.AddMinutes(10),CatalogBackoffSource="server",AvailableRelease=Release("1.3.6")};File.WriteAllText(path,UpdateJson.Text(legacy));http=new Http();checker=new UpdateChecker(http,path,"1.3.4",now.AddDays(-1));Check(checker.CachedRelease!=null&&checker.Check(false,true,now)==null&&http.Requests.Count==0&&checker.DownloadsAllowed(now),"catalog wait preserves a known signed cached release and permits its asset channel");
    }
    static void UpdateUiExpiry(string root){
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var now=new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc);int before=passed;
        foreach(string source in new[]{"server403","server429","fallback403","fallback429","legacy"})foreach(bool cached in new[]{false,true}){
            string name=source+" cached="+cached,path=Path.Combine(root,"ui-expiry-"+source+"-"+cached+".json");var http=new Http();
            var state=new UpdateState {AvailableRelease=cached?Release("1.3.6"):null};
            if(source=="legacy")state.NotBeforeUtc=now.AddMinutes(2);else http.Reply("limited",source.EndsWith("403",StringComparison.Ordinal)?403:429,null,-1,source.StartsWith("server",StringComparison.Ordinal)?"120":null);
            File.WriteAllText(path,UpdateJson.Text(state));var checker=new UpdateChecker(http,path,"1.3.4",now.AddDays(-1));checker.Check(false,true,now);
            var controller=(UpdateController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(UpdateController));
            typeof(UpdateController).GetField("checker",flags).SetValue(controller,checker);typeof(UpdateController).GetField("available",flags).SetValue(controller,checker.CachedRelease);typeof(UpdateController).GetField("availableCached",flags).SetValue(controller,true);
            var until=checker.Backoff(UpdateBackoffScope.Catalog,now).UntilUtc;
            string active=controller.StatusAt(now);
            Check(active.Contains(cached?"已缓存版本 1.3.6":"分钟")&&!active.Contains("可手动重试"),"active wait precedes cache: "+name);
            Check(source=="legacy"?active.Contains("来源未知")&&!active.Contains("服务端"):source=="fallback403"?active.StartsWith("访问被拒绝，无法确认限流",StringComparison.Ordinal):active.StartsWith("刚收到服务端限流",StringComparison.Ordinal),"active wait reports its actual source: "+name);
            foreach(var time in new[]{until.AddTicks(-1),until,until.AddMinutes(10)}){
                string code=checker.ErrorCode,text=controller.StatusAt(time);
                string computed=(string)typeof(UpdateController).GetMethod("CheckStatus",flags).Invoke(controller,new object[]{checker.CachedRelease,time});
                Check(text==computed,"Status and result calculation share the supplied clock: "+name);
                if(time<until)Check(text.Contains("不到1分钟")&&!text.Contains("可手动重试"),"one tick before deadline remains waiting: "+name);
                else{
                    Check(text.Contains("可手动重试")&&!text.Contains("刚收到")&&!text.Contains("不到1分钟")&&!text.Contains("剩余")&&!text.Contains("未发现新版本"),"UI expired server deadline permits manual retry at the exact boundary or later: "+name);
                    Check(text.Contains("已缓存版本 1.3.6")==cached,"expired wait preserves truthful cache information: "+name);
                }
                Check(checker.ErrorCode==code&&checker.Backoff(UpdateBackoffScope.Catalog,time).UntilUtc==until,"rendering preserves error history and deadline: "+name);
            }
            typeof(UpdateController).GetField("checking",flags).SetValue(controller,1);Check(controller.StatusAt(now)=="正在检查更新…","checking precedes active wait and cache: "+name);typeof(UpdateController).GetField("checking",flags).SetValue(controller,0);
            checker.Check(false,true,now.AddSeconds(1));Check(checker.ErrorCode=="update_waiting_catalog"&&controller.StatusAt(now.AddSeconds(1)).Contains("剩余")&&!controller.StatusAt(now.AddSeconds(1)).Contains("刚收到"),"repeated gated check is local waiting: "+name);
            Check(controller.StatusAt(until).Contains("可手动重试")&&controller.StatusAt(until.AddMinutes(10)).Contains("可手动重试"),"local waiting code also expires: "+name);
            Check(http.Requests.Count==(source=="legacy"?0:2),"status reads and local wait send no additional HTTP after api+web fallback probe: "+name);
        }
        Console.WriteLine("PASS UpdateUiExpiry: "+(passed-before)+" checks (future/exact/past, cache, server/fallback/legacy)");
    }
    static void UpdateUiStatusPolicy(string root){
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;var now=new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc);var http=new Http();http.Reply("limited",403,null,-1,"120");var checker=new UpdateChecker(http,Path.Combine(root,"ui-server.json"),"1.3.4",now.AddDays(-1));checker.Check(false,true,now);var controller=(UpdateController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(UpdateController));typeof(UpdateController).GetField("checker",flags).SetValue(controller,checker);string text=(string)typeof(UpdateController).GetMethod("CheckStatus",flags).Invoke(controller,new object[]{null,now});Check(text.StartsWith("刚收到服务端限流",StringComparison.Ordinal),"UI names an explicit server limit");
        var limitedChecker=checker;http=new Http();http.Reply("denied",403);checker=new UpdateChecker(http,Path.Combine(root,"ui-unknown.json"),"1.3.4",now.AddDays(-1));checker.Check(false,true,now);var unknown=(UpdateController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(UpdateController));typeof(UpdateController).GetField("checker",flags).SetValue(unknown,checker);text=(string)typeof(UpdateController).GetMethod("CheckStatus",flags).Invoke(unknown,new object[]{null,now});Check(text.StartsWith("访问被拒绝，无法确认限流",StringComparison.Ordinal),"UI keeps an unclassified 403 distinct from a server limit");
        typeof(UpdateController).GetField("checker",flags).SetValue(controller,limitedChecker);typeof(UpdateController).GetField("available",flags).SetValue(controller,Release("1.3.6"));typeof(UpdateController).GetField("availableCached",flags).SetValue(controller,true);Check(controller.StatusAt(now).StartsWith("刚收到服务端限流",StringComparison.Ordinal),"UI keeps catalog limit visible when a cached release exists at the same clock");Check(controller.StatusAt(now.AddMinutes(2)).Contains("可手动重试"),"cached server limit expires at the same clock");
        var checking=(UpdateController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(UpdateController));typeof(UpdateController).GetField("available",flags).SetValue(checking,Release("1.3.6"));typeof(UpdateController).GetField("availableCached",flags).SetValue(checking,true);typeof(UpdateController).GetField("checking",flags).SetValue(checking,1);Check(checking.Status=="正在检查更新…","UI keeps checking visible when a cached release exists");
        var cached=(UpdateController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(UpdateController));typeof(UpdateController).GetField("available",flags).SetValue(cached,Release("1.3.6"));typeof(UpdateController).GetField("availableCached",flags).SetValue(cached,true);Check(cached.Status=="已缓存版本 1.3.6","UI labels a cached release instead of claiming a fresh check");
    }
    static void ManualCatalogFailureCopy(string root){
        var settings=DeviceSettings.Current;
        DeviceSettings.UseTransientConfiguration(new AudioBindings {AutoCheckUpdates=false});
        try{
            var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            var now=new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc);
            foreach(var failure in new[]{WebExceptionStatus.NameResolutionFailure,WebExceptionStatus.Timeout}){
                var http=new Http {Failure=failure};
                var checker=new UpdateChecker(http,Path.Combine(root,"manual-"+failure+".json"),"1.3.4",now.AddDays(-1));
                checker.Check(false,false,now);
                var controller=(UpdateController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(UpdateController));
                var cached=Release("1.3.6");
                typeof(UpdateController).GetField("checker",flags).SetValue(controller,checker);
                typeof(UpdateController).GetField("available",flags).SetValue(controller,cached);
                typeof(UpdateController).GetField("availableCached",flags).SetValue(controller,true);
                string message=failure==WebExceptionStatus.Timeout?"检查更新超时，可手动重试":"连接 GitHub 失败，可手动重试";
                Check(controller.StatusAt(now)==message+"；已缓存版本 1.3.6","manual failure stays visible with a cached release: "+failure);
                typeof(UpdateController).GetField("available",flags).SetValue(controller,null);
                Check(controller.StatusAt(now)==message,"manual failure remains visible without a cached release: "+failure);
                typeof(UpdateController).GetField("available",flags).SetValue(controller,cached);
                typeof(UpdateController).GetField("automaticInFlight",flags).SetValue(controller,true);
                Check(controller.StatusAt(now)=="已缓存版本 1.3.6","automatic failure preserves cached status: "+failure);
            }
        }finally{DeviceSettings.UseTransientConfiguration(settings);}
    }
    static void UpdateFailureCopy(){
        const string connection="无法连接 GitHub 下载更新附件。请检查网络后重试。";
        const string timeout="下载更新附件超时。请检查网络后重试。";
        const string incomplete="更新附件下载不完整。请重新下载。";
        const string occupied="更新文件正被占用。请退出 MyFinder，关闭占用该文件的程序后重试。";
        const string denied="Windows 拒绝访问更新文件。请检查相关目录权限和安全软件的拦截记录后重试。";
        const string preflight="An installed payload file is in use or not writable. Close the application before updating. File: C:\\fake\\reader.exe. Windows error: 0x";
        var flags=System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic;
        var type=typeof(UpdateController);
        var attachment=(Func<Exception,string>)Delegate.CreateDelegate(typeof(Func<Exception,string>),type.GetMethod("AttachmentFailure",flags));
        var install=(Func<string,string>)Delegate.CreateDelegate(typeof(Func<string,string>),type.GetMethod("InstallFailure",flags));

        Check(attachment(new WebException("fixture network",WebExceptionStatus.NameResolutionFailure))==connection,"download DNS failure gets the confirmed connection message");
        Check(attachment(new IOException("fixture interrupted response",new WebException("fixture connection",WebExceptionStatus.ReceiveFailure)))==connection,"wrapped network interruption gets a connection message");
        Check(attachment(new WebException("fixture timeout",WebExceptionStatus.Timeout))==timeout,"transport timeout gets the confirmed download message");
        Check(attachment(new TimeoutException("Update download stalled."))==timeout,"stalled download gets the timeout message");
        Check(attachment(new IOException("fixture read",new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut)))==timeout,"wrapped socket timeout gets the download timeout message");
        Check(attachment(new InvalidDataException("Truncated update download."))==incomplete,"short download gets the confirmed incomplete message");
        Check(attachment(new InvalidDataException("Truncated archive entry."))=="Truncated archive entry.","ZIP entry failure retains its validation reason");
        Check(attachment(new InvalidDataException("Signed package SHA256 mismatch."))=="Signed package SHA256 mismatch.","signature and hash failures retain validation details");

        foreach(uint code in new uint[]{0x80070020,0x80070021}){
            Check(attachment(new IOException("fixture lock",unchecked((int)code)))==occupied,"sharing or lock violation gets the confirmed occupied message "+code);
            Check(install(preflight+code.ToString("X8")+". fixture lock")==occupied,"next start identifies the recorded sharing or lock code "+code);
        }
        Check(attachment(new UnauthorizedAccessException("fixture denied"))==denied,"access exception gets the confirmed permissions message");
        Check(attachment(new IOException("fixture write",unchecked((int)0x80070005)))==denied,"explicit Windows error code identifies an access denial");
        Check(install(preflight+"80070005. fixture denied")==denied,"next start identifies a recorded access denial");
        Check(install(preflight+"80070005. fixture denied Recovery restart failed: fixture restart")==denied+" Recovery restart failed: fixture restart",
              "next-start failure keeps the additional recovery error");
        string ambiguous=preflight+"80070050. fixture other error";
        Check(install(ambiguous)==ambiguous,"unknown installer error code retains its original reason");
        Check(install("fixture generic reason with Windows error: 0x80070005. only")=="fixture generic reason with Windows error: 0x80070005. only",
              "arbitrary persisted text is not treated as an installer preflight reason");
        Check(attachment(new IOException("fixture error at C:\\fake\\reader.exe"))=="fixture error at [path]","unknown exception uses the existing cleaned diagnostic");
    }
    static void Signed(Http http,RSACryptoServiceProvider key,byte[] zip,string version,string sumName=null,bool corruptSums=false,bool corruptZip=false,bool absentSignature=false){
        byte[] sums=Encoding.UTF8.GetBytes(Hash(zip)+"  "+(sumName??UpdateTrust.ZipName(version))+"\n");
        byte[] sig=key.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
        if(corruptSums)sums[0]=(byte)(sums[0]=='a'?'b':'a');if(corruptZip)zip=new byte[]{1,2,3};
        http.Bytes(sums);if(absentSignature)http.Reply("missing",404);else http.Bytes(sig);http.Bytes(zip);
    }
    static void CustomInstallPathValidationAndUi(string root){
        string current=Path.Combine(root,"current-app");
        string data=Path.Combine(root,"app-data");
        string emptyCustom=Path.Combine(root,"custom 中文 target");
        string freshCustom=Path.Combine(root,"fresh-new-dir");
        string foreignNonEmpty=Path.Combine(root,"foreign-dir");
        string markerDir=Path.Combine(root,"marked-dir");
        string fileCollision=Path.Combine(root,"not-a-dir.txt");
        Directory.CreateDirectory(current);Directory.CreateDirectory(data);Directory.CreateDirectory(emptyCustom);Directory.CreateDirectory(foreignNonEmpty);Directory.CreateDirectory(markerDir);
        File.WriteAllText(Path.Combine(foreignNonEmpty,"keep.txt"),"user");
        File.WriteAllText(fileCollision,"file");
        File.WriteAllText(Path.Combine(markerDir,".myfinder-device-battery-install.json"),"{\"AppId\":\"myfinder-device-battery\",\"Schema\":2,\"InstallDirectory\":\""+markerDir.Replace("\\","\\\\")+"\"}");

        string normalized,err;
        Check(UpdateInstallPaths.TryValidateTarget(emptyCustom,current,data,out normalized,out err,true)&&normalized.Equals(emptyCustom,StringComparison.OrdinalIgnoreCase),"empty local directory is valid");
        Check(UpdateInstallPaths.TryValidateTarget(freshCustom,current,data,out normalized,out err,true)&&normalized.Equals(freshCustom,StringComparison.OrdinalIgnoreCase),"new local directory under writable parent is valid");
        Check(UpdateInstallPaths.TryValidateTarget(markerDir,current,data,out normalized,out err,true),"directory with valid ownership marker is valid");
        Check(UpdateInstallPaths.TryValidateTarget(current,current,data,out normalized,out err,true),"current directory itself remains valid for in-place updates");
        Check(!UpdateInstallPaths.TryValidateTarget("relative\\path",current,data,out normalized,out err,true)&&!String.IsNullOrEmpty(err),"relative path rejected");
        Check(!UpdateInstallPaths.TryValidateTarget(@"\\server\share\app",current,data,out normalized,out err,true)&&!String.IsNullOrEmpty(err),"UNC path rejected");
        Check(!UpdateInstallPaths.TryValidateTarget(Path.GetPathRoot(root),current,data,out normalized,out err,true)&&!String.IsNullOrEmpty(err),"drive root rejected");
        Check(!UpdateInstallPaths.TryValidateTarget(Environment.GetFolderPath(Environment.SpecialFolder.Windows),current,data,out normalized,out err,true),"Windows system directory rejected");
        Check(!UpdateInstallPaths.TryValidateTarget(Path.Combine(data,"sub"),current,data,out normalized,out err,true),"directory nested inside data directory rejected");
        Check(!UpdateInstallPaths.TryValidateTarget(Path.Combine(current,"child"),current,data,out normalized,out err,true),"directory nested inside current install rejected");
        Check(!UpdateInstallPaths.TryValidateTarget(root,current,data,out normalized,out err,true),"parent directory containing current install rejected");
        Check(!UpdateInstallPaths.TryValidateTarget(foreignNonEmpty,current,data,out normalized,out err,true),"non-empty foreign directory rejected");
        Check(!UpdateInstallPaths.TryValidateTarget(fileCollision,current,data,out normalized,out err,true),"file path collision rejected");

        string nextPick=foreignNonEmpty;
        string notifiedDir=null;
        using(var dialog=new UpdateDialog(Release("1.4.2"),true,false,current,current,delegate{return nextPick;},delegate(string c){string n,e;return UpdateInstallPaths.TryValidateTarget(c,current,data,out n,out e,true)?null:e;})){
            dialog.InstallDirectoryChanged+=delegate(string d){notifiedDir=d;};
            var locCard=dialog.Controls.Find("InstallLocationCard",true).SingleOrDefault();
            var locPath=dialog.Controls.Find("InstallLocationPath",true).SingleOrDefault() as Label;
            var changeBtn=dialog.Controls.Find("ChangeInstallLocation",true).SingleOrDefault() as Button;
            var statusLbl=dialog.Controls.Find("UpdateStatus",true).SingleOrDefault() as Label;
            Check(locCard!=null&&locPath!=null&&changeBtn!=null&&statusLbl!=null,"stable update dialog renders install location controls");
            Check(dialog.SelectedInstallDirectory==current&&locPath.Text==current,"initial install location matches current directory");
            dialog.Opacity=0;dialog.ShowInTaskbar=false;dialog.Show();Application.DoEvents();
            changeBtn.PerformClick();Application.DoEvents();
            Check(dialog.SelectedInstallDirectory==current&&notifiedDir==null&&statusLbl.Text.Contains("空目录"),"invalid directory selection shows error and keeps prior location");
            nextPick=freshCustom;
            changeBtn.PerformClick();Application.DoEvents();
            Check(dialog.SelectedInstallDirectory==freshCustom&&notifiedDir==freshCustom&&locPath.Text==freshCustom&&statusLbl.Text.Contains("迁移"),"valid directory selection updates location and triggers callback");
            dialog.Downloading();Application.DoEvents();
            Check(!changeBtn.Enabled,"change location button disables during download");
            dialog.Handoff();Application.DoEvents();
            Check(!changeBtn.Enabled&&statusLbl.Text.Contains("迁移"),"handoff keeps button disabled and mentions migration");
            dialog.Finished("已取消更新。");Application.DoEvents();
            Check(changeBtn.Enabled,"change location button re-enables after cancellation");
            dialog.Close();
        }
        using(var portableDialog=new UpdateDialog(Release("1.4.2"),false,false,current,current,null,null)){
            Check(portableDialog.Controls.Find("InstallLocationCard",true).Length==0,"portable update dialog keeps zero-intrusion layout without install location card");
        }
        using(var portableInstallDialog=new UpdateDialog(Release("1.4.2"),false,false,null,freshCustom,delegate{return emptyCustom;},delegate(string c){string n,e;return UpdateInstallPaths.TryValidateTarget(c,current,data,out n,out e,true)?null:e;},true)){
            var pLocCard=portableInstallDialog.Controls.Find("InstallLocationCard",true).SingleOrDefault();
            var pInstallBtn=portableInstallDialog.Controls.Find("InstallUpdate",true).SingleOrDefault() as Button;
            var pStatusLbl=portableInstallDialog.Controls.Find("UpdateStatus",true).SingleOrDefault() as Label;
            var pChangeBtn=portableInstallDialog.Controls.Find("ChangeInstallLocation",true).SingleOrDefault() as Button;
            Check(pLocCard!=null&&pInstallBtn!=null&&pInstallBtn.Text=="下载并安装"&&pStatusLbl!=null&&pStatusLbl.Text.Contains("不强制开启自启"),"portable install dialog exposes fixed target card and download-and-install action");
            portableInstallDialog.Opacity=0;portableInstallDialog.ShowInTaskbar=false;portableInstallDialog.Show();Application.DoEvents();
            pChangeBtn.PerformClick();Application.DoEvents();
            Check(portableInstallDialog.SelectedInstallDirectory==emptyCustom,"portable install dialog allows changing target directory");
            portableInstallDialog.Handoff();Application.DoEvents();
            Check(pStatusLbl.Text.Contains("安装到所选目录"),"portable handoff message names target directory install");
            portableInstallDialog.Close();
        }

        string prefFile=Path.Combine(root,"pref-custom-path.json");
        var bindings=new AudioBindings {UpdateInstallDirectory=freshCustom};
        DeviceSettings.SaveBindings(prefFile,bindings);
        var loaded=DeviceSettings.LoadBindings(prefFile);
        Check(loaded.UpdateInstallDirectory==freshCustom,"UpdateInstallDirectory round-trips in audio-settings.json");
        File.WriteAllText(prefFile,"{\"SchemaVersion\":1,\"Theme\":\"dark\",\"UpdateInstallDirectory\":123}");
        var sanitized=DeviceSettings.LoadBindings(prefFile);
        Check(sanitized.Theme=="dark"&&sanitized.UpdateInstallDirectory==null,"malformed UpdateInstallDirectory type is dropped without discarding other settings");
    }
    static void ConditionalCatalogAndDynamicSpace(string root){
        var now=new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc);
        string statePath=Path.Combine(root,"etag-stable.json");
        var http=new Http();
        // Stable channel calls /releases/latest and parses a single JSON release object + ETag.
        http.Reply(UpdateJson.Text(Release("1.4.2")),200,null,-1,null,null,null,"W/\"stable-v142\"");
        var checker=new UpdateChecker(http,statePath,"1.4.0",now.AddDays(-1));
        var found=checker.Check(true,true,now);
        Check(found!=null&&found.Version=="1.4.2","stable channel parses single /releases/latest object");
        Check(http.Requests[0].AbsoluteUri==UpdateTrust.ApiUrl+"/latest","stable channel queries /releases/latest to avoid >100 page truncation");
        Check(http.SentETags[0]==null&&http.SentCompressed[0],"first catalog fetch requests compression without ETag");

        // Second check sends persisted If-None-Match and preserves cached release on 304 without quota burn.
        http.Reply("",304,null,0,null,null,null,"W/\"stable-v142\"");
        var cached=checker.Check(true,true,now.AddHours(6));
        Check(cached!=null&&cached.Version=="1.4.2"&&checker.ErrorCode==null,"304 Not Modified returns cached release cleanly");
        Check(http.SentETags[1]=="W/\"stable-v142\"","second check sends persisted If-None-Match");

        // Switching to beta channel switches endpoint (?per_page=30) and invalidates stable ETag.
        checker.IncludeBeta=delegate{return true;};
        http.Reply(UpdateJson.Text(new[]{Release("1.4.3-beta.1",true)}),200,null,-1,null,null,null,"\"beta-v143b1\"");
        var betaFound=checker.Check(false,true,now.AddHours(7));
        Check(betaFound!=null&&betaFound.Version=="1.4.3-beta.1","beta channel selects latest beta from compact list");
        Check(http.Requests[2].AbsoluteUri==UpdateTrust.ApiUrl+"?per_page=30","beta channel uses compact per_page=30 feed");
        Check(http.SentETags[2]==null,"switching channel does not send prior endpoint ETag");

        // Dynamic space check: 14.3 MB release on same drive requires ~656 MiB (far below legacy 2.66 GiB cap).
        var required=UpdateDownload.RequiredSpaceBytes(Path.Combine(root,"u"),Path.Combine(root,"t"),Path.Combine(root,"i"),14286978);
        long total=required.Values.Sum();
        Check(total>=500L*1024*1024&&total<=800L*1024*1024,"dynamic space reservation for 14.3 MB ZIP is realistic (~656 MiB, got "+total+")");

        // Helper script manifest integrity check catches tampering before PowerShell launch.
        string instRoot=Path.Combine(root,"helper-integrity");
        Directory.CreateDirectory(Path.Combine(instRoot,"scripts"));
        var rows=new List<string>();
        foreach(string name in new[]{"Apply-Update.ps1","Update.Common.ps1","Install.Common.ps1","Manifest.Common.ps1"}){
            byte[] content=Encoding.UTF8.GetBytes("# "+name);
            File.WriteAllBytes(Path.Combine(instRoot,"scripts",name),content);
            rows.Add("{\"path\":\"scripts/"+name+"\",\"length\":"+content.Length+",\"sha256\":\""+Hash(content)+"\"}");
        }
        File.WriteAllText(Path.Combine(instRoot,"package-manifest.json"),"{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\"1.4.1\",\"configSchema\":1,\"engineSchema\":2,\"files\":["+String.Join(",",rows)+"]}");
        UpdateProcess.VerifyInstalledHelperScripts(instRoot);
        Check(true,"intact installed helper scripts pass manifest integrity check");
        File.WriteAllText(Path.Combine(instRoot,"scripts","Apply-Update.ps1"),"# tampered");
        Reject(()=>UpdateProcess.VerifyInstalledHelperScripts(instRoot),"tampered installed helper script is refused before launch");
    }
    static void WebCatalogFallbackAfterApiRateLimit(string root){
        var now=new DateTime(2026,12,3,13,50,0,DateTimeKind.Utc);
        long reset42Min=(long)(now.AddMinutes(42)-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalSeconds;
        string atomXml="<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<feed xmlns=\"http://www.w3.org/2005/Atom\">\n"+
            "  <entry>\n"+
            "    <link rel=\"alternate\" type=\"text/html\" href=\""+UpdateTrust.Repository+"/releases/tag/v1.4.2-beta.9\"/>\n"+
            "    <title>v1.4.2-beta.9 测试版</title>\n"+
            "    <content type=\"html\">&lt;h2&gt;本版新增&lt;/h2&gt;&lt;ul&gt;&lt;li&gt;狼途 &lt;code&gt;1A2C:8FFF&lt;/code&gt;&lt;/li&gt;&lt;/ul&gt;</content>\n"+
            "  </entry>\n"+
            "  <entry>\n"+
            "    <link rel=\"alternate\" type=\"text/html\" href=\""+UpdateTrust.Repository+"/releases/tag/v1.4.1\"/>\n"+
            "    <title>v1.4.1</title>\n"+
            "  </entry>\n"+
            "</feed>";
        // 1) Beta channel: api.github.com 403 (42-min reset) immediately falls back to github.com/releases.atom with zero wait.
        string betaState=Path.Combine(root,"web-fallback-beta.json");
        var http=new Http();
        http.Reply("rate limited",403,null,-1,null,"0",reset42Min.ToString());
        http.Reply(atomXml,200,null,-1,null,null,null,"W/\"atom-v142b9\"");
        var checker=new UpdateChecker(http,betaState,"1.4.2-beta.6",now.AddHours(-1));
        var found=checker.Check(false,true,now);
        Check(found!=null&&found.Version=="1.4.2-beta.9"&&checker.ErrorCode==null,"beta api 403 immediately falls back to github.com releases.atom");
        Check(!checker.Backoff(UpdateBackoffScope.Catalog,now).Waiting(now),"successful web fallback avoids 42-minute local wait");
        Check(http.Requests.Count==2&&http.Requests[1].AbsoluteUri==UpdateTrust.Repository+"/releases.atom","fallback hits github.com releases.atom");
        Check(found.Body.Contains("本版新增")&&found.Body.Contains("1A2C:8FFF")&&!found.Body.Contains("&lt;"),"atom HTML notes are decoded and stripped to plain text");
        UpdateCatalog.ValidateAssets(found,"1.4.2-beta.9");

        // 2) Subsequent check during the 42-minute API cooldown skips api.github.com and uses releases.atom with persisted ETag.
        http.Reply("",304,null,0,null,null,null,"W/\"atom-v142b9\"");
        var cached=checker.Check(false,true,now.AddMinutes(5));
        Check(cached!=null&&cached.Version=="1.4.2-beta.9"&&http.Requests.Count==3&&http.Requests[2].AbsoluteUri==UpdateTrust.Repository+"/releases.atom","during API cooldown subsequent checks skip api.github.com");
        Check(http.SentETags[2]=="W/\"atom-v142b9\"","web fallback reuses persisted ETag for 304 checks");

        // 3) Once API cooldown expires, checks seamlessly resume api.github.com.
        http.Reply(UpdateJson.Text(new[]{Release("1.4.2-beta.10",true)}),200);
        var nextApi=checker.Check(false,true,now.AddMinutes(43));
        Check(nextApi!=null&&nextApi.Version=="1.4.2-beta.10"&&http.Requests[3].AbsoluteUri==UpdateTrust.ApiUrl+"?per_page=30","after API cooldown checks resume api.github.com");

        // 4) Stable channel: api.github.com/latest 403 falls back to github.com/releases/latest 302 redirect.
        string stableState=Path.Combine(root,"web-fallback-stable.json");
        http=new Http();
        http.Reply("rate limited",403,null,-1,"2520");
        http.Reply("",302,UpdateTrust.Repository+"/releases/tag/v1.4.2");
        checker=new UpdateChecker(http,stableState,"1.4.1",now.AddHours(-1));
        var stableFound=checker.Check(false,true,now);
        Check(stableFound!=null&&stableFound.Version=="1.4.2"&&!stableFound.Prerelease&&checker.ErrorCode==null,"stable api 403 falls back to github.com/releases/latest 302");
        Check(http.Requests[1].AbsoluteUri==UpdateTrust.Repository+"/releases/latest","stable fallback queries github.com/releases/latest");
        UpdateCatalog.ValidateAssets(stableFound,"1.4.2");

        // 5) Stable web fallback refuses foreign host or beta redirect target.
        http=new Http();
        http.Reply("rate limited",403,null,-1,"600");
        http.Reply("",302,"https://example.com/releases/tag/v9.9.9");
        checker=new UpdateChecker(http,Path.Combine(root,"web-fallback-foreign.json"),"1.4.1",now.AddHours(-1));
        Check(checker.Check(false,true,now)==null&&checker.ErrorCode=="update_http_403"&&checker.Backoff(UpdateBackoffScope.Catalog,now).Waiting(now),"foreign redirect target is refused and falls back to API backoff");

        // 6) Automatic background tick while waiting does not clobber active server 403 reason, and manual gated wait explains GitHub limit.
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var controller=(UpdateController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(UpdateController));
        typeof(UpdateController).GetField("checker",flags).SetValue(controller,checker);
        checker.Check(true,true,now.AddMinutes(1));
        Check(checker.ErrorCode=="update_http_403","background timer tick preserves server 403 error code while waiting");
        checker.Check(false,true,now.AddMinutes(2));
        Check(checker.ErrorCode=="update_waiting_catalog"&&controller.StatusAt(now.AddMinutes(2)).StartsWith("GitHub 限流等待中，剩余",StringComparison.Ordinal),"manual gated wait clearly names GitHub rate limit");
        Console.WriteLine("PASS WebCatalogFallbackAfterApiRateLimit");
    }
    static void CloudDriveFallbackUiAndLinks(){
        int before=passed;
        // 1) Strict GitHub-only allowlist (no automatic third-party HTTP mirror host loophole).
        Reject(()=>UpdateNetwork.ValidateUri(new Uri("https://dl.ugnas.cc/releases/download/v1.4.2/SHA256SUMS.txt"),false),"third-party mirror host is strictly rejected by UpdateNetwork");
        Reject(()=>UpdateNetwork.ValidateUri(new Uri("https://dl.ugnas.cc/releases/download/v1.4.2/SHA256SUMS.txt"),true),"third-party mirror redirect is strictly rejected by UpdateNetwork");

        // 2) Curated official cloud drive share links (Quark / Baidu / UC / Xunlei).
        Check(UpdateCloudMirrors.All.Length==4&&UpdateCloudMirrors.All[0].Id=="quark"&&UpdateCloudMirrors.All[1].Id=="baidu"&&UpdateCloudMirrors.All[2].Id=="uc"&&UpdateCloudMirrors.All[3].Id=="xunlei","default cloud mirror order prioritizes Quark -> Baidu -> UC -> Xunlei");
        var uc=UpdateCloudMirrors.Find("uc");
        var quark=UpdateCloudMirrors.Find("quark");
        var baidu=UpdateCloudMirrors.Find("baidu");
        var xunlei=UpdateCloudMirrors.Find("xunlei");
        Check(uc!=null&&uc.Url=="https://drive.uc.cn/s/bb1c3997ffb14?public=1"&&uc.MenuLabel=="UC 网盘","UC cloud drive link exact");
        Check(quark!=null&&quark.Url=="https://pan.quark.cn/s/830cd77d3acc"&&quark.MenuLabel=="夸克网盘","Quark cloud drive link exact");
        Check(baidu!=null&&baidu.Url=="https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787"&&baidu.ExtractCode=="w787"&&baidu.MenuLabel=="百度网盘（提取码 w787）","Baidu cloud drive link and extract code exact");
        Check(xunlei!=null&&xunlei.Url=="https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr"&&xunlei.ExtractCode=="uigr"&&xunlei.MenuLabel=="迅雷网盘（提取码 uigr）","Xunlei cloud drive link and extract code exact");

        // 3) GitHub check-failure and download-error classifiers.
        Check(UpdateCloudMirrors.IsGitHubCheckFailure("连接 GitHub 失败，可手动重试"),"network check failure offers cloud mirrors");
        Check(UpdateCloudMirrors.IsGitHubCheckFailure("检查更新超时，可手动重试"),"timeout check failure offers cloud mirrors");
        Check(UpdateCloudMirrors.IsGitHubCheckFailure("GitHub 限流等待中，剩余 10分钟"),"rate-limit wait offers cloud mirrors");
        Check(!UpdateCloudMirrors.IsGitHubCheckFailure("未发现新版本")&&!UpdateCloudMirrors.IsGitHubCheckFailure("尚未检查"),"healthy status does not offer cloud mirrors");
        Check(UpdateController.ShouldOfferCloudMirrorsForError(new UpdateHttpFailure(502,null)),"HTTP 502 offers cloud mirrors");
        Check(UpdateController.ShouldOfferCloudMirrorsForError(new TimeoutException("timeout")),"TimeoutException offers cloud mirrors");
        Check(UpdateController.ShouldOfferCloudMirrorsForError(new WebException("connect failed",WebExceptionStatus.ConnectFailure)),"WebException offers cloud mirrors");
        Check(UpdateController.ShouldOfferCloudMirrorsForError(new InvalidDataException("Truncated update download.")),"truncated download offers cloud mirrors");
        Check(!UpdateController.ShouldOfferCloudMirrorsForError(new OperationCanceledException()),"user cancel does not offer cloud mirrors");
        Check(!UpdateController.ShouldOfferCloudMirrorsForError(new UnauthorizedAccessException("denied")),"local permission error does not offer cloud mirrors");

        // 4) UpdateDialog hides cloud mirror button by default, reveals it on GitHub failure, and routes clicks to exact URLs without launching browser.
        var opened=new List<string>();
        var release=Release("1.4.2");
        using(var dialog=new UpdateDialog(release,true,false,null,null,null,null,false,delegate(string url){opened.Add(url);})){
            var mirrorBtn=dialog.Controls.Find("CloudMirrorDownload",true).SingleOrDefault();
            Check(mirrorBtn!=null&&!dialog.CloudMirrorsVisible,"cloud mirror button starts hidden before any GitHub failure");
            dialog.Finished("更新未完成：无法连接 GitHub 下载更新附件。可点击「网盘下载」获取安装包。",true);
            Check(dialog.CloudMirrorsVisible&&mirrorBtn.Enabled,"cloud mirror button becomes visible and enabled on GitHub failure");
            Check(dialog.OpenCloudMirror("uc")&&dialog.OpenCloudMirror("quark")&&dialog.OpenCloudMirror("baidu")&&dialog.OpenCloudMirror("xunlei"),"all four cloud mirrors open via injected link handler");
            Check(opened.Count==4&&opened[0]==uc.Url&&opened[1]==quark.Url&&opened[2]==baidu.Url&&opened[3]==xunlei.Url,"opened URLs match exact curated UC/Quark/Baidu/Xunlei links");
            var copied=new List<string>();
            using(var menu=UpdateCloudMirrorMenu.Create(delegate(string url){opened.Add(url);},null,delegate(string code){copied.Add(code);})){
                Check(menu.Items.Count==4,"cloud mirror dropdown contains all 4 items");
                menu.Items[1].PerformClick();
                Check(opened.Count==5&&opened[4]==baidu.Url&&copied.Count==1&&copied[0]=="w787","clicking Baidu menu item copies extract code and opens exact URL");
                menu.Items[3].PerformClick();
                Check(opened.Count==6&&opened[5]==xunlei.Url&&copied.Count==2&&copied[1]=="uigr","clicking Xunlei menu item copies extract code and opens exact URL");
            }
            dialog.Downloading();
            Check(!dialog.CloudMirrorsVisible,"retrying download hides cloud mirror button cleanly");
            dialog.Finished("已取消更新。",false);
            Check(!dialog.CloudMirrorsVisible,"cancelling download keeps cloud mirror button hidden");
        }
        Console.WriteLine("PASS CloudDriveFallbackUiAndLinks: "+(passed-before)+" checks");
    }
    static void FriendlyReleaseSummary(){
        int before=passed;
        string md=
            "## 本版新增支持的硬件\n\n"+
            "- **前行者 EWEADN X87 Pro（`0C45:FEFE`，#1514）**：支持 `MI_03` 33B 只读电量读取。\n"+
            "- **Akko Pulse01 8K（`3554:FB2A`）**：支持 17B CompX 累加和门控电量读取。\n"+
            "```powershell\n"+
            "Get-FileHash MyFinder.zip -Algorithm SHA256\n"+
            "```\n"+
            "- **SHA-256 校验与签名**：`SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig`\n"+
            "- `deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef  file.zip`\n"+
            "- **任务栏电量与桌面小组件扩展至 6 台（#1535）**：最大同屏设备数支持 1–6 台。\n"+
            "- **第四条补充**：不应超过 3 条上限。\n";
        string[] top3=UpdateDialog.ExtractFriendlySummary(md);
        Check(top3.Length==3,"extracts up to 3 friendly summary points");
        Check(top3[0]=="前行者 EWEADN X87 Pro（0C45:FEFE，#1514）：支持 MI_03 33B 只读电量读取。","strips markdown **/`/- while preserving #issue");
        Check(top3[1]=="Akko Pulse01 8K（3554:FB2A）：支持 17B CompX 累加和门控电量读取。","extracts second clean item");
        Check(top3[2]=="任务栏电量与桌面小组件扩展至 6 台（#1535）：最大同屏设备数支持 1–6 台。","skips fenced code blocks, SHA-256 and 64-hex hash lines");
        Check(UpdateDialog.ExtractFriendlySummary(md,2).Length==2,"respects maxLines parameter");
        Check(UpdateDialog.ExtractFriendlySummary(md,0).Length==0,"zero maxLines returns empty array");
        Check(UpdateDialog.ExtractFriendlySummary(null).Length==0,"null notes return empty array");
        Check(UpdateDialog.ExtractFriendlySummary("## 只有标题\n```bash\necho hi\n```\n---").Length==0,"headings/code/rules only produce empty summary");

        var release=Release("1.4.2");
        release.Body=md;
        using(var dialog=new UpdateDialog(release,true)){
            var summaryTitle=dialog.Controls.Find("UpdateSummaryTitle",true).SingleOrDefault() as Label;
            var summaryLbl=dialog.Controls.Find("UpdateSummary",true).SingleOrDefault() as Label;
            var notes=dialog.Controls.Find("ReleaseNotes",true).SingleOrDefault() as TextBoxBase;
            Check(summaryTitle!=null&&summaryTitle.Text=="本次更新重点"&&summaryLbl!=null&&summaryLbl.Text.Contains("前行者 EWEADN X87 Pro")&&!summaryLbl.Text.Contains("Get-FileHash"),"UpdateDialog renders friendly summary header and points");
            Check(notes!=null&&notes.Text.Contains("Get-FileHash"),"full release notes remain scrollable below");
        }
        Console.WriteLine("PASS FriendlyReleaseSummary: "+(passed-before)+" checks");
    }
    static void CloudManifestV2AndUpgradeDialog(string root){
        int before=passed;
        Check(UpdateTrust.MirrorManifestUrl=="https://fb.ugnas.cc/update/v2/latest.json","pinned mirror manifest URL");
        Check(UpdateTrust.MirrorManifestSigUrl=="https://fb.ugnas.cc/update/v2/latest.json.sig","pinned mirror manifest signature URL");
        UpdateNetwork.ValidateUri(new Uri(UpdateTrust.MirrorManifestUrl),false);
        UpdateNetwork.ValidateUri(new Uri(UpdateTrust.MirrorManifestSigUrl),false);
        Reject(()=>UpdateNetwork.ValidateUri(new Uri(UpdateTrust.MirrorManifestUrl),true),"redirect to mirror manifest endpoint rejected");

        var now=new DateTime(2026,12,10,12,0,0,DateTimeKind.Utc);
        var manifest=new UpdateManifestV2 {
            Schema=2,
            AppId=UpdateTrust.AppId,
            KeyId=UpdateTrust.PrimaryKeyId,
            Seq=5,
            PublishedAtUtc=now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ExpiresAtUtc=now.AddDays(90).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            MinSupportedVersion="1.4.2",
            Notice="请下载完整文件夹，勿单下单个批处理文件。",
            Mirrors=new[]{
                new UpdateMirrorEntry {Id="quark",Label="夸克网盘",Url="https://pan.quark.cn/s/830cd77d3acc"},
                new UpdateMirrorEntry {Id="baidu",Label="百度网盘",Url="https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787",ExtractCode="w787"},
                new UpdateMirrorEntry {Id="uc",Label="UC 网盘",Url="https://drive.uc.cn/s/bb1c3997ffb14?public=1"}
            },
            Channels=new UpdateMirrorChannels {
                Stable=new UpdateMirrorChannel {
                    Version="1.4.3",
                    Highlights=new[]{"支持新设备电量和 DPI 自定义"},
                    Notes="详细发布说明"
                },
                Beta=new UpdateMirrorChannel {
                    Version="1.4.4-beta.1",
                    Highlights=new[]{"三网盘直连分发试运行"},
                    Notes="测试版说明"
                }
            }
        };
        byte[] jsonBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(manifest));
        using(var rsa=new RSACryptoServiceProvider(2048))
        using(var wrongRsa=new RSACryptoServiceProvider(2048)){
            rsa.PersistKeyInCsp=false;wrongRsa.PersistKeyInCsp=false;
            string pubXml=rsa.ToXmlString(false);
            string wrongPubXml=wrongRsa.ToXmlString(false);
            byte[] sig=rsa.SignData(jsonBytes,CryptoConfig.MapNameToOID("SHA256"));

            var verified=UpdateManifestV2Validator.VerifyAndParse(jsonBytes,sig,5,pubXml,now.AddDays(1));
            Check(verified.Seq==5&&verified.Channels.Stable.Version=="1.4.3","valid signed manifest v2 parses cleanly");
            var releases=UpdateManifestV2Validator.ToReleases(verified);
            Check(releases.Length==2&&releases[0].CloudMirrorOnly&&releases[0].CloudMirrors.Length==3&&releases[0].Highlights.Length==1,"ToReleases projects both stable and beta cloud-only releases");

            byte[] tampered=(byte[])jsonBytes.Clone();tampered[jsonBytes.Length/2]^=0x01;
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(tampered,sig,0,pubXml,now),"tampered manifest bytes fail RSA verification");
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(jsonBytes,sig,0,wrongPubXml,now),"mismatched RSA public key rejected");
            byte[] withBom=new byte[jsonBytes.Length+3];withBom[0]=0xEF;withBom[1]=0xBB;withBom[2]=0xBF;Buffer.BlockCopy(jsonBytes,0,withBom,3,jsonBytes.Length);
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(withBom,rsa.SignData(withBom,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now),"UTF-8 BOM rejected");
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(jsonBytes,sig,6,pubXml,now),"manifest sequence rollback rejected");
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(jsonBytes,sig,0,pubXml,now.AddDays(91)),"expired manifest rejected");

            var badHost=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=6,
                PublishedAtUtc=manifest.PublishedAtUtc,ExpiresAtUtc=manifest.ExpiresAtUtc,
                Mirrors=new[]{new UpdateMirrorEntry {Id="evil",Label="Evil",Url="https://evil.example/pkg"}},
                Channels=manifest.Channels
            };
            byte[] badHostBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(badHost));
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(badHostBytes,rsa.SignData(badHostBytes,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now),"non-allowlisted mirror host rejected");

            var betaInStable=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=7,
                PublishedAtUtc=manifest.PublishedAtUtc,ExpiresAtUtc=manifest.ExpiresAtUtc,
                Mirrors=manifest.Mirrors,
                Channels=new UpdateMirrorChannels {Stable=new UpdateMirrorChannel {Version="1.4.4-beta.1"}}
            };
            byte[] betaInStableBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(betaInStable));
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(betaInStableBytes,rsa.SignData(betaInStableBytes,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now),"prerelease version inside stable channel rejected");

            // End-to-end UpdateChecker manifest v2 flow + ETag 304 + disk persistence + rollback block
            string statePath=Path.Combine(root,"manifest-v2-state.json");
            var http=new Http();
            // Simulate legacy server without latest.signed.json (404 fallback to dual objects)
            http.Reply("",404);
            http.Reply(Encoding.UTF8.GetString(jsonBytes),200,null,-1,null,null,null,"\"mv2-seq5\"");
            http.Bytes(sig);
            var checker=new UpdateChecker(http,statePath,"1.4.2",now.AddHours(-1)) {
                PreferCloudManifest=true,
                ManifestPublicKeyOverride=pubXml,
                UtcNowOverride=now.AddMinutes(1),
                ManifestMismatchRetryDelayMs=0,
                IncludeBeta=delegate{return false;}
            };
            var selected=checker.Check(false,true,now);
            Check(selected!=null&&selected.Version=="1.4.3"&&selected.CloudMirrorOnly&&http.Requests.Count==3,"cloud manifest 404 on signed bundle falls back to manifest + sig and selects stable 1.4.3");
            Check(http.Requests[0].AbsoluteUri==UpdateTrust.MirrorManifestSignedUrl&&http.Requests[1].AbsoluteUri==UpdateTrust.MirrorManifestUrl&&http.Requests[2].AbsoluteUri==UpdateTrust.MirrorManifestSigUrl,"requests signed bundle first then exact dual fallback endpoints");

            var reloaded=new UpdateChecker(http,statePath,"1.4.2",now.AddHours(-1)) {
                PreferCloudManifest=true,
                ManifestPublicKeyOverride=pubXml,
                UtcNowOverride=now.AddMinutes(2),
                ManifestMismatchRetryDelayMs=0,
                IncludeBeta=delegate{return false;}
            };
            Check(reloaded.CachedRelease!=null&&reloaded.CachedRelease.Version=="1.4.3"&&reloaded.ActiveMirrors.Length==3&&reloaded.ActiveMirrors[0].Id=="quark","reloaded checker restores cached cloud release and mirrors");
            http.Reply("",404);
            http.Reply("",304,null,-1,null,null,null,"\"mv2-seq5\"");
            var cachedHit=reloaded.Check(false,true,now.AddMinutes(5));
            Check(cachedHit!=null&&cachedHit.Version=="1.4.3"&&http.SentETags[4]=="\"mv2-seq5\"","manifest 304 reuses ETag and cached release without refetching signature");

            // W0: a 304 must not keep an EXPIRED cached manifest alive. The checker drops the ETag and
            // refetches in full; the refetched (still expired) manifest is then rejected by validation.
            var expiredChecker=new UpdateChecker(http,statePath,"1.4.2",now.AddHours(-1)) {
                PreferCloudManifest=true,ManifestPublicKeyOverride=pubXml,
                UtcNowOverride=now.AddDays(91),ManifestMismatchRetryDelayMs=0,IncludeBeta=delegate{return false;}
            };
            int expiredBase=http.Requests.Count;
            http.Reply("",404);
            http.Reply("",304,null,-1,null,null,null,"\"mv2-seq5\"");
            http.Reply("",404);
            http.Reply(Encoding.UTF8.GetString(jsonBytes),200,null,-1,null,null,null,"\"mv2-seq5\"");
            http.Bytes(sig);
            http.Reply(Encoding.UTF8.GetString(jsonBytes),200,null,-1,null,null,null,"\"mv2-seq5\"");
            http.Bytes(sig);
            var expiredHit=expiredChecker.Check(false,true,now.AddDays(91));
            Check(expiredHit==null&&expiredChecker.ErrorCode=="update_manifest_invalid","304 on an expired cached manifest is rejected instead of trusted indefinitely");
            Check(http.SentETags[expiredBase+1]=="\"mv2-seq5\""&&http.SentETags[expiredBase+3]==null,"expired 304 triggers an unconditional full refetch without If-None-Match");
            while(http.Responses.Count>0)http.Responses.Dequeue().Dispose();

            var downgradeManifest=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=4,
                PublishedAtUtc=manifest.PublishedAtUtc,ExpiresAtUtc=manifest.ExpiresAtUtc,
                Mirrors=manifest.Mirrors,
                Channels=manifest.Channels
            };
            byte[] downgradeBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(downgradeManifest));
            byte[] downgradeSig=rsa.SignData(downgradeBytes,CryptoConfig.MapNameToOID("SHA256"));
            http.Reply("",404);
            http.Bytes(downgradeBytes);
            http.Bytes(downgradeSig);
            // Dual-object fallback retries once on InvalidDataException; feed same downgrade pair for the retry.
            http.Bytes(downgradeBytes);
            http.Bytes(downgradeSig);
            reloaded.ForgetLastCheck();
            Check(reloaded.Check(false,true,now.AddMinutes(10))==null&&reloaded.ErrorCode=="update_manifest_invalid","manifest seq downgrade after persistence is blocked cleanly");

            // Wave 3 P1-5: single atomic latest.signed.json succeeds in 1 request
            string atomicState=Path.Combine(root,"manifest-v2-atomic.json");
            var atomicHttp=new Http();
            string bundleJson="{\"schema\":1,\"manifest_b64\":\""+Convert.ToBase64String(jsonBytes)+"\",\"sig_b64\":\""+Convert.ToBase64String(sig)+"\"}";
            atomicHttp.Reply(bundleJson,200,null,-1,null,null,null,"\"bundle-seq5\"");
            var atomicChecker=new UpdateChecker(atomicHttp,atomicState,"1.4.2",now.AddHours(-1)) {
                PreferCloudManifest=true,
                ManifestPublicKeyOverride=pubXml,
                UtcNowOverride=now.AddMinutes(1),
                IncludeBeta=delegate{return false;}
            };
            var atomicSel=atomicChecker.Check(false,true,now);
            Check(atomicSel!=null&&atomicSel.Version=="1.4.3"&&atomicHttp.Requests.Count==1&&atomicHttp.Requests[0].AbsoluteUri==UpdateTrust.MirrorManifestSignedUrl,"atomic latest.signed.json fetches and verifies in a single request");

            // Wave 3 P1-5: dual-object fallback recovers from one signature mismatch via delayed retry
            string retryState=Path.Combine(root,"manifest-v2-mismatch-retry.json");
            var retryHttp=new Http();
            retryHttp.Reply("",404);
            retryHttp.Bytes(jsonBytes);
            retryHttp.Bytes(new byte[sig.Length]); // mismatched sig first attempt
            retryHttp.Bytes(jsonBytes);
            retryHttp.Bytes(sig); // consistent pair on retry
            var retryChecker=new UpdateChecker(retryHttp,retryState,"1.4.2",now.AddHours(-1)) {
                PreferCloudManifest=true,
                ManifestPublicKeyOverride=pubXml,
                UtcNowOverride=now.AddMinutes(1),
                ManifestMismatchRetryDelayMs=0,
                IncludeBeta=delegate{return false;}
            };
            var retrySel=retryChecker.Check(false,true,now);
            Check(retrySel!=null&&retrySel.Version=="1.4.3"&&retryHttp.Requests.Count==5,"dual-object mismatch retries once and succeeds with consistent pair");

            // Cloud mirror UpdateDialog layout and mirror button clicks (with extract-code copy)
            var opened=new List<string>();
            var copied=new List<string>();
            using(var dialog=new UpdateDialog(selected,true,false,null,null,null,null,false,delegate(string u){opened.Add(u);},true,delegate(string c){copied.Add(c);})){
                Check(dialog.IsCloudMirrorMode&&dialog.CloudMirrorsVisible,"UpdateDialog enters cloudMirrorMode cleanly");
                Check(dialog.Controls.Find("InstallLocationCard",true).Length==0&&dialog.Controls.Find("InstallUpdate",true).Length==0,"cloud mirror dialog omits auto-install location and exe upgrade controls");
                var qBtn=dialog.Controls.Find("CloudMirrorButton_quark",true).SingleOrDefault() as Button;
                var bBtn=dialog.Controls.Find("CloudMirrorButton_baidu",true).SingleOrDefault() as Button;
                var uBtn=dialog.Controls.Find("CloudMirrorButton_uc",true).SingleOrDefault() as Button;
                Check(qBtn!=null&&bBtn!=null&&uBtn!=null&&dialog.AcceptButton==qBtn,"renders Quark(primary AcceptButton), Baidu, and UC buttons");
                dialog.Opacity=0;dialog.ShowInTaskbar=false;dialog.Show();Application.DoEvents();
                bBtn.PerformClick();
                Check(copied.Count==1&&copied[0]=="w787"&&opened.Count==1&&opened[0]=="https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787","clicking Baidu mirror button copies w787 and opens Baidu URL");
                qBtn.PerformClick();
                Check(opened.Count==2&&opened[1]=="https://pan.quark.cn/s/830cd77d3acc","clicking Quark mirror button opens Quark URL cleanly");
                uBtn.PerformClick();
                Check(opened.Count==3&&opened[2]=="https://drive.uc.cn/s/bb1c3997ffb14?public=1","clicking UC mirror button opens UC URL cleanly");
                dialog.Close();
            }

            // Backward-compatible extra_mirrors merges Xunlei after legacy 3 mirrors without breaking old clients.
            var extraManifest=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=15,
                PublishedAtUtc=manifest.PublishedAtUtc,ExpiresAtUtc=manifest.ExpiresAtUtc,
                Mirrors=manifest.Mirrors,
                ExtraMirrors=new[]{
                    new UpdateMirrorEntry {Id="xunlei",Label="迅雷网盘",Url="https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr",ExtractCode="uigr"}
                },
                Channels=manifest.Channels
            };
            byte[] extraBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(extraManifest));
            var verifiedExtra=UpdateManifestV2Validator.VerifyAndParse(extraBytes,rsa.SignData(extraBytes,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now);
            var globalMerged=UpdateManifestV2Validator.ToEffectiveGlobalMirrors(verifiedExtra);
            Check(globalMerged.Length==4&&globalMerged[0].Id=="quark"&&globalMerged[1].Id=="baidu"&&globalMerged[2].Id=="uc"&&globalMerged[3].Id=="xunlei"&&globalMerged[3].ExtractCode=="uigr","ToEffectiveGlobalMirrors merges legacy mirrors + extra_mirrors in Quark->Baidu->UC->Xunlei order");
            var extraReleases=UpdateManifestV2Validator.ToReleases(verifiedExtra);
            Check(extraReleases.Length==2&&extraReleases[0].CloudMirrors.Length==4&&extraReleases[0].CloudMirrors[3].Id=="xunlei"&&extraReleases[1].CloudMirrors.Length==4,"ToReleases merges extra_mirrors for both stable and beta channels");
            var extraOpened=new List<string>();
            var extraCopied=new List<string>();
            using(var dialog=new UpdateDialog(extraReleases[0],true,false,null,null,null,null,false,delegate(string u){extraOpened.Add(u);},true,delegate(string c){extraCopied.Add(c);})){
                var xBtn=dialog.Controls.Find("CloudMirrorButton_xunlei",true).SingleOrDefault() as Button;
                Check(xBtn!=null,"UpdateDialog renders CloudMirrorButton_xunlei from extra_mirrors");
                dialog.Opacity=0;dialog.ShowInTaskbar=false;dialog.Show();Application.DoEvents();
                xBtn.PerformClick();
                Check(extraCopied.Count==1&&extraCopied[0]=="uigr"&&extraOpened.Count==1&&extraOpened[0]=="https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr","clicking Xunlei mirror button copies uigr and opens exact URL");
                dialog.Close();
            }

            var badExtraHost=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=16,
                PublishedAtUtc=manifest.PublishedAtUtc,ExpiresAtUtc=manifest.ExpiresAtUtc,
                Mirrors=manifest.Mirrors,
                ExtraMirrors=new[]{new UpdateMirrorEntry {Id="evil",Label="Evil",Url="https://evil.example/pkg"}},
                Channels=manifest.Channels
            };
            byte[] badExtraHostBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(badExtraHost));
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(badExtraHostBytes,rsa.SignData(badExtraHostBytes,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now),"non-allowlisted host in extra_mirrors rejected");

            var badExtraFragment=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=17,
                PublishedAtUtc=manifest.PublishedAtUtc,ExpiresAtUtc=manifest.ExpiresAtUtc,
                Mirrors=manifest.Mirrors,
                ExtraMirrors=new[]{new UpdateMirrorEntry {Id="xunlei",Label="迅雷网盘",Url="https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr#",ExtractCode="uigr"}},
                Channels=manifest.Channels
            };
            byte[] badExtraFragBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(badExtraFragment));
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(badExtraFragBytes,rsa.SignData(badExtraFragBytes,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now),"URL with trailing # fragment in extra_mirrors rejected");

            var dupExtraId=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=18,
                PublishedAtUtc=manifest.PublishedAtUtc,ExpiresAtUtc=manifest.ExpiresAtUtc,
                Mirrors=manifest.Mirrors,
                ExtraMirrors=new[]{new UpdateMirrorEntry {Id="quark",Label="重复夸克",Url="https://pan.quark.cn/s/830cd77d3acc"}},
                Channels=manifest.Channels
            };
            byte[] dupExtraIdBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(dupExtraId));
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(dupExtraIdBytes,rsa.SignData(dupExtraIdBytes,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now),"duplicate mirror id across mirrors and extra_mirrors rejected");
        }
        Console.WriteLine("PASS CloudManifestV2AndUpgradeDialog: "+(passed-before)+" checks");
    }
    static string EncodeBase64Url(byte[] bytes){
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
    }
    static string SignTestSupporterToken(RSACryptoServiceProvider key,string json){
        byte[] payload=Encoding.UTF8.GetBytes(json);
        byte[] sig=key.SignData(payload,CryptoConfig.MapNameToOID("SHA256"));
        return SupporterBadgeVerifier.TokenPrefix+EncodeBase64Url(payload)+"."+EncodeBase64Url(sig);
    }
    static void SupporterBadgeOfflineVerification(){
        int before=passed;
        using(var key=new RSACryptoServiceProvider(2048))using(var other=new RSACryptoServiceProvider(2048)){
            key.PersistKeyInCsp=false;other.PersistKeyInCsp=false;
            string pub=key.ToXmlString(false),otherPub=other.ToXmlString(false);
            string token=SignTestSupporterToken(key,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"\u80d6\u5b50\u8d5e\u52a9\u53cb\",\"badge\":\"coffee\",\"tier\":\"founder\",\"issued\":\"2026-12-10\",\"key_id\":\"primary\"}");
            SupporterBadgeInfo info;string err;
            Check(SupporterBadgeVerifier.TryVerify(token,out info,out err,pub)&&info!=null&&err==null,"valid signed supporter token verifies offline");
            Check(info.Nickname=="\u80d6\u5b50\u8d5e\u52a9\u53cb"&&info.BadgeStyle=="coffee"&&info.TierCode=="founder"&&info.TierLabel=="\u6838\u5fc3\u8d5e\u52a9\u8005"&&info.IsFounder&&info.IssuedDate=="2026-12-10","parsed supporter token claims match");
            Check(info.Glyph=="\u2615"&&info.SidebarText=="\u2615 \u80d6\u5b50\u8d5e\u52a9\u53cb"&&info.RailText=="\u6838\u5fc3\u8d5e\u52a9\u8005 \u00b7 \u80d6\u5b50\u8d5e\u52a9\u53cb"&&info.BannerText.Contains("\u6838\u5fc3\u8d5e\u52a9\u8005"),"founder tier rail and banner copy match");

            string coffeeToken=SignTestSupporterToken(key,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"Bob\",\"badge\":\"coffee\",\"tier\":\"coffee\"}");
            Check(SupporterBadgeVerifier.TryVerify(coffeeToken,out info,out err,pub)&&!info.IsFounder&&info.TierLabel=="\u5496\u5561\u652f\u6301\u8005"&&info.RailText=="\u5496\u5561\u652f\u6301\u8005 \u00b7 Bob"&&info.BannerText.Contains("\u5496\u5561\u652f\u6301\u8005"),"coffee tier claims and copy match");
            string regularToken=SignTestSupporterToken(key,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"Alice\",\"badge\":\"star\",\"tier\":\"supporter\"}");
            Check(SupporterBadgeVerifier.TryVerify(regularToken,out info,out err,pub)&&!info.IsFounder&&info.TierLabel=="\u652f\u6301\u8005"&&info.RailText=="\u652f\u6301\u8005 \u00b7 Alice"&&info.BannerText.Contains("\u611f\u8c22\u652f\u6301\u9879\u76ee\u7ef4\u62a4"),"regular supporter tier claims and copy match");

            string wrapped="  "+token.Substring(0,15)+"\r\n  "+token.Substring(15)+" \t\n";
            Check(SupporterBadgeVerifier.TryVerify(wrapped,out info,out err,pub)&&info!=null&&info.Nickname=="\u80d6\u5b50\u8d5e\u52a9\u53cb","whitespace and linebreaks around/inside supporter token are normalized");

            char flip=token[token.Length-2]=='A'?'B':'A';
            string tamperedSig=token.Substring(0,token.Length-2)+flip+token[token.Length-1];
            Check(!SupporterBadgeVerifier.TryVerify(tamperedSig,out info,out err,pub)&&info==null&&!String.IsNullOrEmpty(err),"tampered supporter signature is rejected");
            Check(!SupporterBadgeVerifier.TryVerify(token,out info,out err,otherPub)&&info==null,"supporter token fails verification with wrong public key");
            Check(!SupporterBadgeVerifier.TryVerify("BAD-1.abc.def",out info,out err,pub),"invalid token prefix rejected");
            Check(!SupporterBadgeVerifier.TryVerify("",out info,out err,pub),"empty token rejected");

            string wrongApp=SignTestSupporterToken(key,"{\"v\":1,\"app\":\"wrong-app\",\"nick\":\"User\"}");
            Check(!SupporterBadgeVerifier.TryVerify(wrongApp,out info,out err,pub),"wrong app id rejected");
            string wrongVer=SignTestSupporterToken(key,"{\"v\":2,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"User\"}");
            Check(!SupporterBadgeVerifier.TryVerify(wrongVer,out info,out err,pub),"unsupported token version rejected");
            string emptyNick=SignTestSupporterToken(key,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"   \"}");
            Check(!SupporterBadgeVerifier.TryVerify(emptyNick,out info,out err,pub),"blank supporter nickname rejected");

            string cleanNick=SignTestSupporterToken(key,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"Alice\\u202e\\nBobWithAVeryLongSuffixBeyond24\",\"badge\":\"unknown\"}");
            Check(SupporterBadgeVerifier.TryVerify(cleanNick,out info,out err,pub)&&!info.Nickname.Contains("\n")&&!info.Nickname.Contains("\u202e")&&info.Nickname.Length<=24&&info.BadgeStyle=="star","bidi/control chars are sanitized, long nick capped, and unknown badge falls back to star");

            string savedPub=SupporterBadgeVerifier.PublicKeyOverride;
            try{
                SupporterBadgeVerifier.PublicKeyOverride=pub;
                Check(SupporterBadgeVerifier.ResolveActive(null)==null&&SupporterBadgeVerifier.ResolveActive(new AudioBindings())==null,"inactive settings resolve no active supporter badge");
                var active=SupporterBadgeVerifier.ResolveActive(new AudioBindings{SupporterToken=wrapped,SupporterBadgeStyle="heart"});
                Check(active!=null&&active.BadgeStyle=="heart"&&active.Glyph=="\u2665"&&active.Nickname=="\u80d6\u5b50\u8d5e\u52a9\u53cb","ResolveActive applies local style override over verified token");
                var broken=SupporterBadgeVerifier.ResolveActive(new AudioBindings{SupporterToken=tamperedSig,SupporterBadgeStyle="heart"});
                Check(broken==null,"ResolveActive ignores tampered stored token");
            }finally{SupporterBadgeVerifier.PublicKeyOverride=savedPub;}
        }
        Console.WriteLine("PASS SupporterBadgeOfflineVerification: "+(passed-before)+" checks");
    }

    static void CreateJunction(string linkPath,string targetPath){
        var info=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),@"WindowsPowerShell\v1.0\powershell.exe"));
        string cmd="New-Item -ItemType Junction -Path '"+linkPath.Replace("'","''")+"' -Target '"+targetPath.Replace("'","''")+"' -ErrorAction Stop | Out-Null";
        info.Arguments="-NoProfile -Command "+UpdateProcess.Quote(cmd);info.UseShellExecute=false;info.CreateNoWindow=true;info.WindowStyle=ProcessWindowStyle.Hidden;
        using(var process=Process.Start(info)){Check(process.WaitForExit(10000)&&process.ExitCode==0,"create update junction fixture");}
    }
    static void DanglingJunctionAndReadBytesProtection(string root){
        int before=passed;
        string area=Path.Combine(root,"dangling-guard-"+Guid.NewGuid().ToString("N"));
        string liveTarget=Path.Combine(area,"live-target");
        string liveLink=Path.Combine(area,"live-link");
        string danglingTarget=Path.Combine(area,"dangling-target");
        string danglingLink=Path.Combine(area,"dangling-link");
        Directory.CreateDirectory(liveTarget);
        Directory.CreateDirectory(danglingTarget);
        try {
            string secret=Path.Combine(liveTarget,"meta.json");
            File.WriteAllText(secret,"{\"ok\":true}");
            CreateJunction(liveLink,liveTarget);
            CreateJunction(danglingLink,danglingTarget);
            Directory.Delete(danglingTarget);

            Reject(()=>UpdatePaths.NoLinks(danglingLink),"UpdatePaths.NoLinks rejects a dangling junction directly");
            Reject(()=>UpdatePaths.NoLinks(Path.Combine(danglingLink,"nested","file.json")),"UpdatePaths.NoLinks rejects descendants under a dangling junction");
            Reject(()=>UpdatePaths.DeleteTree(danglingLink),"UpdatePaths.DeleteTree refuses a dangling junction");
            Reject(()=>UpdateJson.ReadBytes(Path.Combine(liveLink,"meta.json"),1024),"UpdateJson.ReadBytes refuses files accessed through a junction");
            Reject(()=>UpdateJson.ReadBytes(Path.Combine(danglingLink,"meta.json"),1024),"UpdateJson.ReadBytes rejects paths under a dangling junction");
            bool badLimit=false;
            try { UpdateJson.ReadBytes(secret,-1); } catch(ArgumentOutOfRangeException) { badLimit=true; }
            Check(badLimit,"UpdateJson.ReadBytes rejects negative byte limit");

            string normalized,error;
            bool ok=UpdateInstallPaths.TryValidateTarget(Path.Combine(danglingLink,"app"),Path.Combine(area,"current"),Path.Combine(area,"data"),out normalized,out error,false);
            Check(!ok&&error!=null&&error.Contains("符号链接"),"UpdateInstallPaths rejects install target beneath a dangling junction");
        } finally {
            foreach(string link in new[]{liveLink,danglingLink}) {
                try { if((File.GetAttributes(link)&FileAttributes.ReparsePoint)!=0)Directory.Delete(link,false); }
                catch(Exception ex) { SafeDiagnostic.Transition("update_validation","test_cleanup:"+ex.GetType().Name); }
            }
        }
        Console.WriteLine("PASS DanglingJunctionAndReadBytesProtection: "+(passed-before)+" checks");
    }
    static void ClientLifecycleAndRollbackGuards(string root){
        int before=passed;
        // 1. UpdateResponse.Dispose is strictly idempotent
        int closeCalls=0;
        var resp=new UpdateResponse(200,new MemoryStream(new byte[]{1,2}),2,null,null,delegate{closeCalls++;});
        resp.Dispose();resp.Dispose();
        Check(closeCalls==1,"UpdateResponse.Dispose invokes close callback once");

        // 2. UpdateNetwork guards null transport, negative limit, null response, and null 200 body
        var validUri=new Uri(UpdateTrust.ApiUrl+"/latest");
        Throws<ArgumentNullException>(()=>UpdateNetwork.Fetch(null,validUri,1024,CancellationToken.None,null),"UpdateNetwork.Fetch rejects null transport");
        Throws<ArgumentOutOfRangeException>(()=>UpdateNetwork.Fetch(new Http(),validUri,-1,CancellationToken.None,null),"UpdateNetwork.Fetch rejects negative limit");
        var nullRespHttp=new Http();nullRespHttp.Responses.Enqueue(null);
        Throws<InvalidDataException>(()=>UpdateNetwork.Fetch(nullRespHttp,validUri,1024,CancellationToken.None,null),"UpdateNetwork.Fetch rejects null response cleanly");
        var nullBodyHttp=new Http();nullBodyHttp.Responses.Enqueue(new UpdateResponse(200,null,0,null,null));
        Throws<InvalidDataException>(()=>UpdateNetwork.Fetch(nullBodyHttp,validUri,1024,CancellationToken.None,null),"UpdateNetwork.Fetch rejects HTTP 200 with null body as InvalidDataException");

        // 3. UpdateSchedule.CanCheck handles null state and recovers from wall-clock rollback
        DateTime now=new DateTime(2026,6,1,12,0,0,DateTimeKind.Utc);
        Check(!UpdateSchedule.CanCheck(null,now,now.AddMinutes(-5),true,true),"UpdateSchedule.CanCheck tolerates null state");
        var rolledBack=new UpdateState {LastCheckUtc=now.AddHours(3)};
        Check(UpdateSchedule.CanCheck(rolledBack,now,now.AddMinutes(-5),true,true),"UpdateSchedule.CanCheck recovers when LastCheckUtc is in the future after clock rollback");
        var smallJitter=new UpdateState {LastCheckUtc=now.AddSeconds(3)};
        Check(!UpdateSchedule.CanCheck(smallJitter,now,now.AddMinutes(-5),true,true),"UpdateSchedule.CanCheck honors 5s NTP jitter tolerance on LastCheckUtc instead of bypassing interval");
        Check(UpdateSchedule.CanCheck(new UpdateState(),now,now.AddMinutes(10),true,true),"UpdateSchedule.CanCheck recovers when clock rolls backward past started timestamp");
        Check(!UpdateSchedule.CanCheck(new UpdateState(),now,now.AddSeconds(3),true,true),"UpdateSchedule.CanCheck preserves startup delay within 5s NTP clock jitter");
        Check(!UpdateSchedule.CanCheck(new UpdateState(),DateTime.MaxValue,DateTime.MaxValue,true,true),"UpdateSchedule.CanCheck does not overflow near DateTime.MaxValue");

        // 3b. ActiveCloudNotice sanitizes Bidi overrides, controls, and lone surrogates while preserving legal format chars (ZWNJ/ZWJ)
        string dirtyNoticePath=Path.Combine(root,"dirty-notice-state.json");
        File.WriteAllText(dirtyNoticePath,UpdateJson.Text(new UpdateState {CloudNotice="公告\u202E\u0007\uD800می\u200Cشود安全提示\u2066"}));
        var noticeChecker=new UpdateChecker(new Http(),dirtyNoticePath,"1.3.4",now.AddDays(-1));
        Check(noticeChecker.ActiveCloudNotice=="公告می\u200Cشود安全提示","ActiveCloudNotice strips Bidi overrides, controls, and lone surrogates while keeping ZWNJ");

        // 3c. UpdateDownload rejects null/blank target directory and CleanStale handles DateTime.MinValue cleanly
        Throws<ArgumentNullException>(()=>new UpdateDownload(new Http(),new Installer(),"1.3.4","",Path.Combine(root,"u-dir")),"UpdateDownload rejects empty target install directory");
        UpdateDownload.CleanStale(Path.Combine(root,"missing-stale-dir"),DateTime.MinValue);

        // 4. CachedRelease validates CloudMirrors even when CloudMirrorOnly=false and Assets when CloudMirrorOnly&&SponsorDirectAvailable
        var tamperedMirrors=Release("1.3.9");
        tamperedMirrors.CloudMirrorOnly=false;
        tamperedMirrors.CloudMirrors=new[]{new CloudMirrorLink("evil","Evil","https://evil.example/dropper")};
        string tamperedMirrorPath=Path.Combine(root,"tampered-mirror-cache.json");
        File.WriteAllText(tamperedMirrorPath,UpdateJson.Text(new UpdateState {AvailableRelease=tamperedMirrors}));
        var tamperedMirrorChecker=new UpdateChecker(new Http(),tamperedMirrorPath,"1.3.4",now.AddDays(-1));
        Check(tamperedMirrorChecker.CachedRelease==null,"CachedRelease rejects tampered CloudMirrors even when CloudMirrorOnly=false");

        var tamperedSponsor=new UpdateRelease {
            Tag="v1.3.9",
            CloudMirrorOnly=true,
            SponsorDirectAvailable=true,
            CloudMirrors=UpdateCloudMirrors.All,
            Assets=new[]{new UpdateAsset {Name=UpdateTrust.ZipName("1.3.9"),Size=1024,Url="https://evil.example/fake.zip"}}
        };
        string tamperedSponsorPath=Path.Combine(root,"tampered-sponsor-cache.json");
        File.WriteAllText(tamperedSponsorPath,UpdateJson.Text(new UpdateState {AvailableRelease=tamperedSponsor}));
        var tamperedSponsorChecker=new UpdateChecker(new Http(),tamperedSponsorPath,"1.3.4",now.AddDays(-1));
        Check(tamperedSponsorChecker.CachedRelease==null,"CachedRelease rejects tampered sponsor Assets even when CloudMirrorOnly=true");

        // 5. TryServerDeadline and ApplyBackoff cap extreme server headers and carried-over future clocks at MaxBackoffHorizon (7 days)
        string capPath=Path.Combine(root,"backoff-cap-state.json");
        File.WriteAllText(capPath,UpdateJson.Text(new UpdateState {AssetNotBeforeUtc=now.AddYears(20),AssetBackoffSource="server"}));
        var capChecker=new UpdateChecker(new Http(),capPath,"1.3.4",now.AddDays(-1));
        capChecker.Defer(new UpdateHttpFailure(429,"999999999","0","4102444800"),now,UpdateBackoffScope.Asset);
        var capped=capChecker.Backoff(UpdateBackoffScope.Asset,now);
        Check(capped.UntilUtc==now.Add(UpdateChecker.MaxBackoffHorizon),"ApplyBackoff caps extreme Retry-After/X-RateLimit-Reset and stale future clocks at 7 days");

        foreach(bool legacy in new[]{false,true}){
            string historyPath=Path.Combine(root,"historic-wait-"+legacy+".json");
            var history=new UpdateState {SeenVersion="1.3.4",ApiNotBeforeUtc=now.AddYears(20)};
            if(legacy)history.NotBeforeUtc=now.AddYears(20);
            else history.CatalogNotBeforeUtc=history.AssetNotBeforeUtc=now.AddYears(20);
            File.WriteAllText(historyPath,UpdateJson.Text(history));
            var wire=new Http();
            var recovered=new UpdateChecker(wire,historyPath,"1.3.4",now);
            var until=now.Add(UpdateChecker.MaxBackoffHorizon);
            Check(recovered.Backoff(UpdateBackoffScope.Catalog,now).UntilUtc==until
                &&recovered.Backoff(UpdateBackoffScope.Asset,now).UntilUtc==until,"normalize both gates before first check: "+legacy);
            recovered.Check(false,true,until.AddSeconds(-1));
            Check(wire.Requests.Count==0&&!recovered.DownloadsAllowed(until.AddSeconds(-1)),"bounded wait still applies: "+legacy);
            var restarted=new UpdateChecker(wire,historyPath,"1.3.4",now.AddDays(1));
            var saved=UpdateJson.ReadFile<UpdateState>(historyPath,65536);
            Check(saved.SeenVersion=="1.3.4"&&saved.ApiNotBeforeUtc==now.AddHours(2)
                &&restarted.Backoff(UpdateBackoffScope.Catalog,now.AddDays(1)).UntilUtc==until,
                "restart cannot slide either deadline or erase unrelated state: "+legacy);
            wire.Reply("[]",200);
            restarted.Check(false,true,until);
            Check(wire.Requests.Count==1&&restarted.DownloadsAllowed(until),"both gates recover at fixed deadline: "+legacy);
        }

        // 6. UpdateDownload guards null release and empty CleanStale path
        var dl=new UpdateDownload(new Http(),new Installer(),"1.3.4",Path.Combine(root,"null-rel-install"),Path.Combine(root,"null-rel-updates"));
        Throws<ArgumentNullException>(()=>dl.Install(null,CancellationToken.None,null),"UpdateDownload.Install rejects null release");
        UpdateDownload.CleanStale(null,now);
        UpdateDownload.CleanStale("   ",now);
        Check(true,"UpdateDownload.CleanStale ignores null/blank directory safely");

        // 7. ReadBytes/HashFile use ReadWrite|Delete sharing; StageHelperDirectory & Start leave no orphan helper dirs; ManifestV2 maps invalid UTF-8 & rejects Bidi mirror URLs
        string sharedPath=Path.Combine(root,"shared-read-hash.json");
        byte[] sharedPayload=Encoding.UTF8.GetBytes("{\"ok\":true}");
        File.WriteAllBytes(sharedPath,sharedPayload);
        using(var heldWriter=new FileStream(sharedPath,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)){
            byte[] readBack=UpdateJson.ReadBytes(sharedPath,1024);
            Check(readBack.Length==sharedPayload.Length&&UpdatePackageVerifier.HashFile(sharedPath)==Hash(sharedPayload),"UpdateJson.ReadBytes and UpdatePackageVerifier.HashFile succeed under concurrent ReadWrite|Delete handle");
        }

        string stageInstall=Path.Combine(root,"stage-cleanup-install");
        string stageScripts=Path.Combine(stageInstall,"scripts");
        string stageWork=Path.Combine(root,"stage-cleanup-work");
        Directory.CreateDirectory(stageScripts);
        Directory.CreateDirectory(stageWork);
        string[] helperNames={"Apply-Update.ps1","Update.Common.ps1","Install.Common.ps1","Manifest.Common.ps1"};
        var badManifestEntries=new List<string>();
        foreach(string name in helperNames){
            string p=Path.Combine(stageScripts,name);
            byte[] content=Encoding.UTF8.GetBytes("# fixture "+name+"\n");
            File.WriteAllBytes(p,content);
            string expectedHash=name=="Apply-Update.ps1"?new string('0',64):Hash(content);
            badManifestEntries.Add("{\"path\":\"scripts/"+name+"\",\"length\":"+content.Length+",\"sha256\":\""+expectedHash+"\"}");
        }
        File.WriteAllText(Path.Combine(stageInstall,"package-manifest.json"),"{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\"1.3.4\",\"configSchema\":1,\"engineSchema\":2,\"files\":["+String.Join(",",badManifestEntries)+"]}");
        Throws<InvalidDataException>(()=>UpdateProcess.StageHelperDirectory(stageInstall,stageWork),"StageHelperDirectory rejects tampered helper script");
        Check(Directory.GetDirectories(stageWork,"helper-*").Length==0,"StageHelperDirectory cleans up orphan helper directory on verification failure");
        var badVerProc=new UpdateProcess(Path.Combine(stageInstall,"outputs","AtkMouseBattery.exe"),Path.Combine(root,"stage-cleanup-data"));
        Throws<InvalidDataException>(()=>badVerProc.Start(new PreparedUpdate {Version="not-a-version",WorkDirectory=stageWork}),"UpdateProcess.Start validates version before staging helper");
        Check(Directory.GetDirectories(stageWork,"helper-*").Length==0,"UpdateProcess.Start leaves no helper directory when version validation fails");

        using(var manifestKey=new RSACryptoServiceProvider(2048)){
            manifestKey.PersistKeyInCsp=false;
            string pubXml=manifestKey.ToXmlString(false);
            byte[] invalidUtf8=new byte[]{0x7B,0xFF,0xFE,0x7D};
            Throws<InvalidDataException>(()=>UpdateManifestV2Validator.VerifyAndParse(invalidUtf8,manifestKey.SignData(invalidUtf8,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now),"VerifyAndParse maps invalid UTF-8 to InvalidDataException");
            var bidiMan=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=1,
                PublishedAtUtc=now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                ExpiresAtUtc=now.AddDays(30).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                Mirrors=new[]{new UpdateMirrorEntry {Id="quark",Label="夸克网盘",Url="https://pan.quark.cn/s/abc\u202Edef"}},
                Channels=new UpdateMirrorChannels {Stable=new UpdateMirrorChannel {Version="1.4.0"}}
            };
            byte[] bidiBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(bidiMan));
            Throws<InvalidDataException>(()=>UpdateManifestV2Validator.VerifyAndParse(bidiBytes,manifestKey.SignData(bidiBytes,CryptoConfig.MapNameToOID("SHA256")),0,pubXml,now),"VerifyAndParse rejects mirror URLs containing Unicode Bidi overrides");
        }
        Console.WriteLine("PASS ClientLifecycleAndRollbackGuards: "+(passed-before)+" checks");
    }
    [STAThread] static int Main(string[] args){
        // Leave room under MAX_PATH for .part.meta.<guid>.tmp in nested worktrees.
        string root=Path.Combine(Path.GetFullPath(args[0]),"update-"+Guid.NewGuid().ToString("N").Substring(0,16));Directory.CreateDirectory(root);
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings());
            HelperEnvironment(root);FailureNotification(root);
            NetworkTimeouts();
            UpdateVersion a,b;Check(UpdateVersion.TryParse("1.3.5-beta.1",out a)&&UpdateVersion.TryParse("1.3.5",out b)&&a.CompareTo(b)<0,"beta before stable");
            Check(UpdateVersion.Parse("1.3.5").CompareTo(UpdateVersion.Parse("1.3.6-beta.1"))<0,"stable before next beta");
            Check(UpdateVersion.Parse("1.3.5-beta.9").CompareTo(UpdateVersion.Parse("1.3.5-beta.10"))<0,"numeric beta ordering");
            foreach(string bad in new[]{"",null,"1.3","1.3.5-beta","1.3.5-beta.x","01.3.5","1.3.5-rc.1","1.3.5+foo","1.3.5\n","999999999999.0.0"})Check(!UpdateVersion.TryParse(bad,out a),"invalid version "+bad);
            var stable=Release("1.3.5");var beta=Release("1.3.6-beta.1",true);var draft=Release("9.0.0");draft.Draft=true;
            Check(UpdateCatalog.Select(new[]{stable,beta,draft,new UpdateRelease {Tag="nonsense"}},"1.3.4",null)==stable,"stable channel and draft/invalid filtering");
            Check(UpdateCatalog.Select(new[]{stable,beta,draft},"1.3.5-beta.1",null)==beta,"beta channel selects greatest");
            Check(UpdateCatalog.Select(new[]{stable},"1.3.4","1.3.5")==null,"skip version");
            Check(UpdateCatalog.Select(new[]{beta},"1.3.5-beta.1","1.3.5")==beta,"higher version restores notification");
            Check(UpdateCatalog.Select(new[]{Release("1.3.3")},"1.3.4",null)==null,"no downgrade");
            var disguised=Release("1.3.5-beta.2",false);Check(UpdateCatalog.Select(new[]{disguised},"1.3.4",null)==null,"beta tag cannot enter stable channel");
            Check(UpdateCatalog.Select(new[]{Release("1.3.5",true)},"1.3.4",null)==null,"prerelease flag excludes even a stable tag");
            Check(UpdateCatalog.Select(new[]{stable},"1.3.5-beta.9",null)==stable,"beta upgrades to same stable version");
            Check(UpdateCatalog.Select(new[]{stable,beta},"1.3.4",null,true)==beta,"stable install that opts in to betas sees the greatest beta");
            Check(UpdateCatalog.Select(new[]{Release("1.3.5",true)},"1.3.4",null,true)!=null,"opted-in stable install accepts a prerelease");
            Check(UpdateCatalog.Select(new[]{stable,beta},"1.3.5-beta.1",null,false)==stable,"beta install that opts out follows stable releases only");
            Check(UpdateCatalog.Select(new[]{beta},"1.3.4",null,false)==null,"opted-out stable install never sees betas");
            Check(UpdateCatalog.Select(new[]{stable,beta},"1.3.4","1.3.6-beta.1",true)==stable,"skipping a beta still offers the lower stable release");
            Check(UpdateDialog.Notes("**测试版**：说明\n## 新增支持的硬件\n- 迈从 `3554:FA09`\n  - 子项")=="测试版：说明"+Environment.NewLine+"【新增支持的硬件】"+Environment.NewLine+"• 迈从 3554:FA09"+Environment.NewLine+"  • 子项","release-note Markdown marks render as plain readable text");
            Check(UpdateDialog.Notes("#123 和 C# 保持原样")=="#123 和 C# 保持原样","issue numbers are not mistaken for headings");
            var foreign=Release("1.3.5");foreign.Assets[0].Url="https://github.com/other/repo/releases/download/v1.3.5/"+UpdateTrust.ZipName("1.3.5");
            Reject(()=>UpdateCatalog.ValidateAssets(foreign,"1.3.5"),"foreign repository asset");
            var renamed=Release("1.3.5");renamed.Assets[0].Name="MyFinder-device-battery-v1.3.5-windows-x64.zip";Reject(()=>UpdateCatalog.ValidateAssets(renamed,"1.3.5"),"asset filename is case exact");
            var now=new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc);
            UpdateBackoffPolicy(root);
            WebCatalogFallbackAfterApiRateLimit(root);
            UpdateUiExpiry(root);UpdateUiStatusPolicy(root);
            ManualCatalogFailureCopy(root);
            UpdateFailureCopy();
            var state=new UpdateState();Check(!UpdateSchedule.CanCheck(state,now,now.AddMinutes(-5),true,false),"disabled sends no request");
            Check(!UpdateSchedule.CanCheck(state,now,now.AddSeconds(-119),true,true),"two minute startup delay");
            Check(UpdateSchedule.CanCheck(state,now,now.AddMinutes(-2),true,true),"startup delay expires");
            state.LastCheckUtc=now.AddHours(-5).AddMinutes(-59);Check(!UpdateSchedule.CanCheck(state,now,now.AddDays(-1),true,true),"no automatic check after 5 hours 59 minutes");
            state.LastCheckUtc=now.AddHours(-6);Check(UpdateSchedule.CanCheck(state,now,now.AddDays(-1),true,true),"automatic check allowed at 6 hours");
            state.LastCheckUtc=now;Check(UpdateSchedule.CanCheck(state,now,now,false,true),"manual check bypasses automatic interval and startup delay");
            Check(UpdateSchedule.CanCheck(state,now,now,true,false)==false&&UpdateSchedule.CanCheck(state,now,now,false,false),"manual works when disabled");
            var http=new Http();http.Reply("redirect",302,"http://github.com/x");Reject(()=>UpdateNetwork.Fetch(http,new Uri(UpdateTrust.ApiUrl),100,CancellationToken.None,null),"HTTP redirect refused");
            http=new Http();http.Reply("redirect",302,"https://example.com/x");Reject(()=>UpdateNetwork.Fetch(http,new Uri(UpdateTrust.ApiUrl),100,CancellationToken.None,null),"foreign redirect refused");
            http=new Http();http.Reply("redirect",302,"https://release-assets.githubusercontent.com/x");http.Reply("ok");Check(Encoding.UTF8.GetString(UpdateNetwork.Fetch(http,new Uri(UpdateTrust.ApiUrl),100,CancellationToken.None,null))=="ok","allowlisted GitHub redirect");
            http=new Http();http.Reply("x",200,null,UpdateTrust.MaxDownloadBytes+1);Reject(()=>UpdateNetwork.Fetch(http,new Uri(UpdateTrust.ApiUrl),UpdateTrust.MaxDownloadBytes,CancellationToken.None,null),"oversized content length");
            http=new Http();http.Reply("12345");Reject(()=>UpdateNetwork.Fetch(http,new Uri(UpdateTrust.ApiUrl),4,CancellationToken.None,null),"streamed size cap");
            foreach(string url in new[]{"http://github.com/x","https://github.com.evil.example/x","https://github.com:444/x","https://user@github.com/x","https://api.github.com/repos/other/repo"})Reject(()=>UpdateNetwork.Fetch(new Http(),new Uri(url),100,CancellationToken.None,null),"unsafe request URL "+url);
            http=new Http();for(int i=0;i<7;i++)http.Reply("",302,"https://github.com/loop");Reject(()=>UpdateNetwork.Fetch(http,new Uri(UpdateTrust.ApiUrl),100,CancellationToken.None,null),"redirect loops bounded");
            foreach(int status in new[]{403,429}){
                http=new Http();http.Reply("limited",status,null,-1,"172800");http.Reply("web-limited",status,null,-1,"172800");var checker=new UpdateChecker(http,Path.Combine(root,"state-"+status+".json"),"1.3.4",now.AddDays(-1));
                Check(checker.Check(true,true,now)==null,"rate limit quiet "+status);checker.Check(false,true,now.AddDays(1));Check(http.Requests.Count==2,"Retry-After respected by manual checks after api+web both limited "+status+" (requests="+http.Requests.Count+", error="+checker.ErrorCode+")");
                checker.Check(true,true,now.AddHours(6));Check(http.Requests.Count==2,"six hour interval does not bypass Retry-After "+status);
                Check(checker.DownloadsAllowed(now.AddDays(1))&&checker.DownloadsAllowed(now.AddDays(2)),"catalog Retry-After does not block signed downloads "+status);
            }
            CatalogConnectionRecovery(root,now);
            http=new Http {Timeout=true};var timeout=new UpdateChecker(http,Path.Combine(root,"timeout.json"),"1.3.4",now.AddDays(-1));Check(timeout.Check(true,true,now)==null,"timeout quiet");timeout.Check(true,true,now.AddMinutes(1));Check(http.Requests.Count==1,"failure throttled");
            http=new Http();var off=new UpdateChecker(http,Path.Combine(root,"off.json"),"1.3.4",now.AddDays(-1));Check(off.Check(true,false,now)==null&&http.Requests.Count==0,"disabled checker has zero HTTP");
            http.Reply(UpdateJson.Text(new[]{Release("1.3.6")}));Check(off.Check(false,false,now).Version=="1.3.6"&&http.Requests.Count==1&&http.Requests[0].AbsoluteUri.StartsWith(UpdateTrust.ApiUrl),"manual discovery requests only API, never assets");
            Check(off.MarkNotified("1.3.6")&&!off.MarkNotified("1.3.6"),"notification at most once");
            var reloaded=new UpdateChecker(http,Path.Combine(root,"off.json"),"1.3.4",now);Check(!reloaded.MarkNotified("1.3.6"),"notification deduplication survives restart");
            off.Skip("1.3.6");http.Reply(UpdateJson.Text(new[]{Release("1.3.6")}));Check(off.Check(false,false,now.AddHours(1))==null,"skip persisted in checker");
            var pref=new AudioBindings();Check(pref.AutoCheckUpdates&&pref.Clone().AutoCheckUpdates,"auto checks default enabled and cloned");
            string settings=Path.Combine(root,"old-settings.json");File.WriteAllText(settings,"{\"SchemaVersion\":1}");Check(DeviceSettings.LoadBindings(settings).AutoCheckUpdates,"old configuration defaults enabled");
            pref.AutoCheckUpdates=false;DeviceSettings.SaveBindings(settings,pref);Check(!DeviceSettings.LoadBindings(settings).AutoCheckUpdates,"disabled configuration persists");
            string betaSettings=Path.Combine(root,"beta-optout.json");
            File.WriteAllText(betaSettings,"{\"SchemaVersion\":1,\"IncludeBetaUpdates\":false,\"FontSize\":\"normal\"}",new UTF8Encoding(true));
            var betaOptOut=DeviceSettings.LoadBindings(betaSettings);
            Check(!betaOptOut.IncludeBetaUpdates&&!betaOptOut.Clone().IncludeBetaUpdates,"explicit IncludeBetaUpdates=false survives legacy v1.3.10 UTF-8 BOM load and clone");
            DeviceSettings.SaveBindings(betaSettings,betaOptOut);
            Check(!DeviceSettings.LoadBindings(betaSettings).IncludeBetaUpdates,"explicit IncludeBetaUpdates=false survives save and reload");
            File.WriteAllText(betaSettings,"{\"PanelLayout\":\"bar\",\"IncludeBetaUpdates\":false,\"SchemaVersion\":1}",new UTF8Encoding(false));
            Check(!DeviceSettings.LoadBindings(betaSettings).IncludeBetaUpdates,"out-of-order JSON preserves IncludeBetaUpdates=false");
            var savedSettings=DeviceSettings.Current;
            try{
                typeof(DeviceSettings).GetMethod("UseDefaults",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic).Invoke(null,null);
                var includeBetaMethod=typeof(UpdateController).GetMethod("IncludeBetaPreference",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic);
                Check(!(bool)includeBetaMethod.Invoke(null,null),"unreadable-settings fallback never opts into beta updates");
                Check(!DeviceSettings.SaveConfigurationIfLoaded(new AudioBindings {IncludeBetaUpdates=true})&&DeviceSettings.UsingDefaults,"atomic conditional save refuses to overwrite while using defaults");
                DeviceSettings.UseTransientConfiguration(new AudioBindings {IncludeBetaUpdates=false});
                Check(!(bool)includeBetaMethod.Invoke(null,null),"explicit opt-out disables beta preference");
                DeviceSettings.UseTransientConfiguration(new AudioBindings {IncludeBetaUpdates=true});
                Check((bool)includeBetaMethod.Invoke(null,null),"explicit opt-in enables beta preference");
            }finally{DeviceSettings.UseTransientConfiguration(savedSettings);}
            using(var key=new RSACryptoServiceProvider(2048))using(var other=new RSACryptoServiceProvider(2048)){
                key.PersistKeyInCsp=false;other.PersistKeyInCsp=false;
                UnpackedPackages(root,key,other);
                byte[] zip=Zip("1.3.6"),sums=Encoding.UTF8.GetBytes(Hash(zip)+"  "+UpdateTrust.ZipName("1.3.6")+"\r\n"),sig=key.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
                UpdatePackageVerifier.VerifySignature(sums,sig,key.ToXmlString(false));Check(true,"valid signature over raw bytes");
                Reject(()=>UpdatePackageVerifier.VerifySignature(sums,new byte[0],key.ToXmlString(false)),"missing signature");
                Reject(()=>UpdatePackageVerifier.VerifySignature(sums,sig,other.ToXmlString(false)),"wrong signing key");
                Reject(()=>UpdatePackageVerifier.VerifySignature(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(sums).Replace("\r\n","\n")),sig,key.ToXmlString(false)),"raw byte tampering refused");
                // WP-04: offline RSA-3072 backup key fallback (synthetic ephemeral keys only; signature format unchanged).
                using(var backup=new RSACryptoServiceProvider(3072)){
                    backup.PersistKeyInCsp=false;
                    byte[] backupSig=backup.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
                    string primaryXml=key.ToXmlString(false),backupXml=backup.ToXmlString(false),otherXml=other.ToXmlString(false);
                    UpdatePackageVerifier.VerifySignature(sums,sig,primaryXml,backupXml);Check(true,"primary signature still verifies when a backup key is configured");
                    UpdatePackageVerifier.VerifySignature(sums,backupSig,primaryXml,backupXml);Check(true,"backup-key signature verifies through fallback when the primary key fails");
                    Reject(()=>UpdatePackageVerifier.VerifySignature(sums,backupSig,primaryXml,null),"backup-key signature rejected when no backup key is configured");
                    Reject(()=>UpdatePackageVerifier.VerifySignature(sums,backupSig,primaryXml,""),"empty backup key never enables fallback");
                    Reject(()=>UpdatePackageVerifier.VerifySignature(sums,backupSig,primaryXml),"3-arg verifier with a custom primary key never inherits the built-in backup key");
                    Reject(()=>UpdatePackageVerifier.VerifySignature(sums,backupSig,primaryXml,otherXml),"wrong backup key rejected");
                    Reject(()=>UpdatePackageVerifier.VerifySignature(sums,backupSig,primaryXml,"<RSAKeyValue>broken</RSAKeyValue>"),"malformed backup key fails closed");
                    Reject(()=>UpdatePackageVerifier.VerifySignature(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(sums).Replace("\r\n","\n")),backupSig,primaryXml,backupXml),"tampered bytes rejected under backup key");
                    Throws<InvalidDataException>(()=>UpdatePackageVerifier.VerifySignature(sums,backupSig,null,backupXml),"backup key cannot stand in for a missing primary key");
                    Check(UpdateTrust.ResolveBackupFor(primaryXml)==null,"custom/test primary keys never resolve the built-in backup key");
                    Check(UpdateTrust.HasBackupKey==!String.IsNullOrWhiteSpace(UpdateTrust.BackupPublicKeyXml),"backup key readiness flag mirrors BackupPublicKeyXml");
                    Check(UpdateTrust.ResolveBackupFor(UpdateTrust.PublicKeyXml)==(UpdateTrust.HasBackupKey?UpdateTrust.BackupPublicKeyXml:null),"production primary key falls back to the built-in backup key only when configured");
                    Check(UpdateTrust.ResolvePublicKey("backup")==(UpdateTrust.HasBackupKey?UpdateTrust.BackupPublicKeyXml:null)&&UpdateTrust.ResolvePublicKey("primary")==UpdateTrust.PublicKeyXml,"manifest v2 key ids resolve primary/backup as before");
                    string backupDir=Path.Combine(root,"backup-key-zip");Directory.CreateDirectory(backupDir);
                    string backupZip=Path.Combine(backupDir,UpdateTrust.ZipName("1.3.6"));File.WriteAllBytes(backupZip,zip);
                    string backupExtract=Path.Combine(root,"backup-key-extracted");
                    UpdatePackageVerifier.VerifyAndExtract(backupZip,sums,backupSig,primaryXml,backupExtract,"1.3.6",CancellationToken.None,backupXml);
                    Check(File.Exists(Path.Combine(backupExtract,"release.json")),"VerifyAndExtract accepts backup-key signed checksums through fallback");
                    Reject(()=>UpdatePackageVerifier.VerifyAndExtract(backupZip,sums,backupSig,primaryXml,Path.Combine(root,"backup-key-noext"),"1.3.6",CancellationToken.None),"VerifyAndExtract without a backup key rejects backup-signed checksums");
                }
                string extracted=Path.Combine(root,"extracted");string file=Path.Combine(root,"package.zip");File.WriteAllBytes(file,zip);
                UpdatePackageVerifier.ExtractAndValidate(file,extracted,"1.3.6",CancellationToken.None);Check(File.Exists(Path.Combine(extracted,"release.json")),"safe package validates");
                foreach(string path in new[]{"../outside.txt","/absolute.txt","C:/drive.txt","engine/a:stream","engine/../outside","engine\\..\\outside","engine\\server.py","engine/NUL.txt","engine/alias.","engine/link"}){
                    File.WriteAllBytes(file,Zip("1.3.6","myfinder-device-battery",path,false,path=="engine/link"?unchecked((int)0xA1FF0000):0));
                    Reject(()=>UpdatePackageVerifier.ExtractAndValidate(file,Path.Combine(root,Guid.NewGuid().ToString("N")),"1.3.6",CancellationToken.None),"unsafe ZIP "+path);
                }
                foreach(byte[] badZip in new[]{Zip("1.3.5"),Zip("1.3.6","another-app"),Zip("1.3.6",badHash:true)}){
                    File.WriteAllBytes(file,badZip);Reject(()=>UpdatePackageVerifier.ExtractAndValidate(file,Path.Combine(root,Guid.NewGuid().ToString("N")),"1.3.6",CancellationToken.None),"package metadata/hash mismatch");
                }
                {var optedOut=new Installer();var channelPipe=new UpdateDownload(new Http(),optedOut,"1.3.4",Path.Combine(root,"channel-install"),Path.Combine(root,"channel")) {AllowBeta=false};
                Reject(()=>channelPipe.InstallForTests(Release("1.3.6-beta.1",true),CancellationToken.None,null,key.ToXmlString(false)),"opted-out stable install refuses a beta package");Check(optedOut.Starts==0,"no helper for a refused beta");}
                var release=Release("1.3.6");string installRoot=Path.Combine(root,"中文 稳定安装");
                for(int failure=0;failure<5;failure++){
                    http=new Http();Signed(http,key,zip,"1.3.6",failure==4?"wrong.zip":null,failure==0,failure==1,failure==3);
                    var installer=new Installer();var pipeline=new UpdateDownload(http,installer,"1.3.4",installRoot,Path.Combine(root,"updates-"+failure));
                    int f=failure;Reject(()=>pipeline.InstallForTests(release,CancellationToken.None,null,f==2?other.ToXmlString(false):key.ToXmlString(false)),"reject bad candidate before helper "+failure);Check(installer.Starts==0,"no helper for rejected candidate "+failure);
                    Check(!Directory.Exists(pipeline.UpdatesDirectory)||Directory.GetDirectories(pipeline.UpdatesDirectory).Length==0,"rejected download cleaned "+failure);
                }
                http=new Http();var portable=new Installer {Stable=false};var portablePipe=new UpdateDownload(http,portable,"1.3.4",installRoot,Path.Combine(root,"portable"));
                Reject(()=>portablePipe.InstallForTests(release,CancellationToken.None,null,key.ToXmlString(false)),"portable does not install");Check(portable.Starts==0&&http.Requests.Count==0,"portable has no download/helper");
                http=new Http();Signed(http,key,zip,"1.3.6");var portableAllowed=new Installer {Stable=false};var portableTargetRoot=Path.Combine(root,"中文 便携转固定");
                var portableAllowedPipe=new UpdateDownload(http,portableAllowed,"1.3.4",portableTargetRoot,Path.Combine(root,"portable-allowed")) {AllowPortableInstall=true};
                portableAllowedPipe.InstallForTests(release,CancellationToken.None,null,key.ToXmlString(false));
                Check(portableAllowed.Starts==1&&portableAllowed.LastPortableInstall&&portableAllowed.Root==portableTargetRoot&&Directory.Exists(portableAllowed.Package),"portable copy with AllowPortableInstall verifies signed update and hands off to separate target");
                var portableProcess=new UpdateProcess(Path.Combine(installRoot,"outputs","AtkMouseBattery.exe"),Path.Combine(root,"portable-proc-data"));
                Reject(()=>portableProcess.Start(new PreparedUpdate {WorkDirectory=Path.Combine(root,"w"),PackageDirectory=Path.Combine(root,"p"),InstallDirectory=installRoot,Version="1.3.6",PortableInstall=true}),"UpdateProcess refuses portable in-place target equal to current portable root");
                http=new Http();Signed(http,key,zip,"1.3.6");var good=new Installer();var goodPipe=new UpdateDownload(http,good,"1.3.4",installRoot,Path.Combine(root,"good"));
                goodPipe.InstallForTests(release,CancellationToken.None,null,key.ToXmlString(false));Check(good.Starts==1&&good.Root==installRoot&&Directory.Exists(good.Package),"verified stable update passes exact Unicode directory");
                http=new Http();Signed(http,key,zip,"1.3.6");var production=new Installer();var productionPipe=new UpdateDownload(http,production,"1.3.4",installRoot,Path.Combine(root,"production-key"));
                Reject(()=>productionPipe.Install(release,CancellationToken.None,null),"production entry always uses built-in key");Check(production.Starts==0,"test key cannot launch production helper");
                foreach(byte[] badZip in new[]{Zip("1.3.5"),Zip("1.3.6","another-app"),Zip("1.3.6",badHash:true),Zip("1.3.6",extra:"../escape")}){
                    http=new Http();Signed(http,key,badZip,"1.3.6");var rejected=new Installer();var badPipe=new UpdateDownload(http,rejected,"1.3.4",installRoot,Path.Combine(root,Guid.NewGuid().ToString("N")));
                    Reject(()=>badPipe.InstallForTests(release,CancellationToken.None,null,key.ToXmlString(false)),"signed but unsafe package refused");Check(rejected.Starts==0,"no helper for unsafe signed package");
                }
                http=new Http();Signed(http,key,zip,"1.3.6");var lateCancel=new Installer();var latePipe=new UpdateDownload(http,lateCancel,"1.3.4",installRoot,Path.Combine(root,"late-cancel"));
                using(var token=new CancellationTokenSource()){Reject(()=>latePipe.InstallForTests(release,token.Token,null,key.ToXmlString(false),token.Cancel),"cancel at handoff boundary");}Check(lateCancel.Starts==0,"handoff cancellation never starts helper");
                http=new Http();Signed(http,key,zip,"1.3.6");var streamingCancel=new Installer();var streamPipe=new UpdateDownload(http,streamingCancel,"1.3.4",installRoot,Path.Combine(root,"stream-cancel"));
                using(var token=new CancellationTokenSource()){Reject(()=>streamPipe.InstallForTests(release,token.Token,delegate(long count,long total){token.Cancel();},key.ToXmlString(false)),"cancel during ZIP stream");}Check(streamingCancel.Starts==0,"stream cancellation never starts helper");
                http=new Http();Signed(http,key,zip,"1.3.6");var cancelled=new Installer();var cancelPipe=new UpdateDownload(http,cancelled,"1.3.4",installRoot,Path.Combine(root,"cancelled"));using(var token=new CancellationTokenSource()){token.Cancel();Reject(()=>cancelPipe.InstallForTests(release,token.Token,null,key.ToXmlString(false)),"download cancellation");}Check(cancelled.Starts==0,"cancel never starts helper");
            }
            var start=UpdateProcess.HelperStartInfo(Path.Combine(root,"中文 helper","Apply-Update.ps1"),new[]{"-InstallDirectory",Path.Combine(root,"中文 稳定目录"),"-ParentId","123"});
            Check(Path.IsPathRooted(start.FileName)&&start.FileName.EndsWith("\\WindowsPowerShell\\v1.0\\powershell.exe",StringComparison.OrdinalIgnoreCase)&&!start.UseShellExecute&&start.CreateNoWindow&&start.WindowStyle==ProcessWindowStyle.Hidden,"absolute hidden system PowerShell");
            Check(start.Arguments.Contains("-NoProfile -ExecutionPolicy Bypass -File ")&&start.Arguments.Contains("\""+Path.Combine(root,"中文 稳定目录")+"\""),"Unicode and spaces are quoted");
            string portableRoot=Path.Combine(root,"portable 实际绿色目录"),portableData=Path.Combine(root,"portable fake data");
            Directory.CreateDirectory(Path.Combine(portableRoot,"outputs"));Directory.CreateDirectory(Path.Combine(portableRoot,"scripts"));Directory.CreateDirectory(portableData);
            string portableExe=Path.Combine(portableRoot,"outputs","AtkMouseBattery.exe");File.WriteAllText(portableExe,"fixture");
            string marker="{\"AppId\":\"myfinder-device-battery\",\"Schema\":1,\"iNsTaLlDiReCtOrY\":\""+portableRoot.Replace("\\","\\\\")+"\"}";
            File.WriteAllText(Path.Combine(portableRoot,".myfinder-device-battery-install.json"),marker);
            File.WriteAllText(Path.Combine(portableRoot,"scripts","Apply-Update.ps1"),"param([switch]$Probe,[string]$ExecutablePath,[string]$DataDirectory)\r\n[IO.File]::WriteAllText([IO.Path]::Combine($DataDirectory,'probe-started'),'started')\r\n[Console]::Write('portable')");
            File.WriteAllText(Path.Combine(portableData,"install.json"),"{\"InstallDirectory\":\""+Path.Combine(root,"other stable installation").Replace("\\","\\\\")+"\"}");
            Check(!new UpdateProcess(portableExe,portableData).IsStable(CancellationToken.None)&&!File.Exists(Path.Combine(portableData,"probe-started")),"portable receipt mismatch starts no PowerShell helper, including probe");
            // A positive decision always runs the real installer rules, including its case-insensitive
            // JSON property handling. Only fixture folders and a non-executable placeholder are used.
            string sourceRoot=args.Length>1?args[1]:Environment.CurrentDirectory;
            foreach(string name in new[]{"Apply-Update.ps1","Update.Common.ps1","Install.Common.ps1","Manifest.Common.ps1"})File.Copy(Path.Combine(sourceRoot,"scripts",name),Path.Combine(portableRoot,"scripts",name),true);
            string receiptV2=marker.Replace("\"Schema\":1","\"Schema\":2");receiptV2=receiptV2.Substring(0,receiptV2.Length-1)+",\"Files\":[{\"path\":\"outputs/AtkMouseBattery.exe\",\"sha256\":\""+new string('0',64)+"\"}]}";
            File.WriteAllText(Path.Combine(portableData,"install.json"),receiptV2,new UTF8Encoding(true));
            Check(new UpdateProcess(portableExe,portableData).IsStable(CancellationToken.None),"stable decision reuses real installer with BOM and case-insensitive receipt");
            PlainReleaseNotes();
            FriendlyReleaseSummary();
            CloudDriveFallbackUiAndLinks();
            CloudManifestV2AndUpgradeDialog(root);
            SupporterBadgeOfflineVerification();
            SponsorDirectUpdateAndConfettiEgg(root);
            TransientDownloadRetry(root);
            SponsorChunkedAndProgressAwareRetryTests(root);
            OrbitP0WatchdogHedgingAndMagicTests(root);
            OrbitP1MultiOriginProbingAndFailoverTests(root);
        TargetDirectoryAntiDowngradeTests(root);
            CustomInstallPathValidationAndUi(root);
            ConditionalCatalogAndDynamicSpace(root);
            DanglingJunctionAndReadBytesProtection(root);
            ClientLifecycleAndRollbackGuards(root);
            UpdateProcessHardeningGuards(root);
            LocalZipOfflineVerificationAndDialogTests(root);
            UpdateHealthAndPortableGuideTests(root);
            RolloutAndEmergencyControls(root);
            using(var dialog=new UpdateDialog(Release("1.3.6"),true)){
                var notes=dialog.Controls.Find("ReleaseNotes",true).Single() as TextBoxBase;Check(notes!=null&&notes.ReadOnly&&notes.Multiline&&notes.Text.Contains("<script>bad()</script>"),"malicious release notes shown as literal text by a native edit control");
                dialog.Opacity=0;dialog.ShowInTaskbar=false;dialog.Show();Application.DoEvents();
                using(var image=new System.Drawing.Bitmap(dialog.Width,dialog.Height)){dialog.DrawToBitmap(image,new System.Drawing.Rectangle(0,0,image.Width,image.Height));image.Save(Path.Combine(Path.GetFullPath(args[0]),"update-dialog.png"));}
                dialog.Close();
            }
            Check(UpdateText.Notes(new string('x',20000)).Length<=UpdateText.MaxNotesLength,"bounded release notes");
            Console.WriteLine("PASS "+passed+" offline updater checks; no network, hardware or user configuration");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }
    static void RolloutAndEmergencyControls(string root){
        int before=passed;
        var now=new DateTime(2026,12,30,10,0,0,DateTimeKind.Utc);
        using(var rsa=new RSACryptoServiceProvider(2048)){
            rsa.PersistKeyInCsp=false;
            string pub=rsa.ToXmlString(false);
            Func<UpdateManifestV2,UpdateManifestV2> signAndParse=delegate(UpdateManifestV2 m){
                byte[] bytes=Encoding.UTF8.GetBytes(UpdateJson.Text(m));
                byte[] sig=rsa.SignData(bytes,CryptoConfig.MapNameToOID("SHA256"));
                return UpdateManifestV2Validator.VerifyAndParse(bytes,sig,0,pub,now);
            };
            Func<int?,string,string[],UpdateManifestV2> makeManifest=delegate(int? rolloutPct,string minSafe,string[] revoked){
                return new UpdateManifestV2 {
                    Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=10,
                    PublishedAtUtc=now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                    ExpiresAtUtc=now.AddDays(30).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                    MinSafeVersion=minSafe,
                    Revoked=revoked,
                    Mirrors=new[]{new UpdateMirrorEntry {Id="quark",Label="夸克网盘",Url="https://pan.quark.cn/s/830cd77d3acc"}},
                    Channels=new UpdateMirrorChannels {
                        Stable=new UpdateMirrorChannel {
                            Version="2.5.0",
                            RolloutPercent=rolloutPct,
                            Highlights=new[]{"Rollout test"}
                        }
                    }
                };
            };

            // 1) Manifest validation bounds for rollout_percent, min_safe_version, revoked[]
            var valid=signAndParse(makeManifest(5,"2.4.4",new[]{"2.4.2","2.4.3"}));
            Check(valid.Channels.Stable.RolloutPercent==5&&valid.MinSafeVersion=="2.4.4"&&valid.Revoked.Length==2,"manifest parses rollout_percent, min_safe_version, revoked");
            var proj=UpdateManifestV2Validator.ToReleases(valid);
            Check(proj.Length==1&&proj[0].RolloutPercent==5,"ToReleases propagates rollout_percent");
            var legacy=signAndParse(makeManifest(null,null,null));
            Check(legacy.Channels.Stable.RolloutPercent==null&&legacy.MinSafeVersion==null&&legacy.Revoked==null,"legacy manifest without rollout fields parses identically");
            Reject(()=>signAndParse(makeManifest(-1,null,null)),"negative rollout_percent rejected");
            Reject(()=>signAndParse(makeManifest(101,null,null)),"rollout_percent > 100 rejected");
            Reject(()=>signAndParse(makeManifest(100,"bad-ver",null)),"invalid min_safe_version rejected");
            Reject(()=>signAndParse(makeManifest(100,null,new[]{"2.4.2","2.4.2"})),"duplicate revoked version rejected");
            Reject(()=>signAndParse(makeManifest(100,null,new[]{"invalid"})),"invalid revoked version rejected");
            var tooMany=new string[UpdateManifestV2Validator.MaxRevokedVersions+1];
            for(int i=0;i<tooMany.Length;i++)tooMany[i]="1.0."+i;
            Reject(()=>signAndParse(makeManifest(100,null,tooMany)),"exceeding MaxRevokedVersions rejected");

            // 2) Deterministic bucket distribution across 1000 salts (5% and 25%) and cross-version reshuffling
            int hits5=0,hits25=0,diffCount=0;
            for(int i=0;i<1000;i++){
                string salt=i.ToString("x16");
                int b1=UpdateRolloutPolicy.ComputeBucket(salt,"2.5.0");
                int b2=UpdateRolloutPolicy.ComputeBucket(salt,"2.5.0");
                int bNext=UpdateRolloutPolicy.ComputeBucket(salt,"2.5.1");
                Check(b1>=0&&b1<100&&b1==b2,"rollout bucket is deterministic and bounded 0..99");
                if(b1<5)hits5++;
                if(b1<25)hits25++;
                if(b1!=bNext)diffCount++;
            }
            Check(hits5>=20&&hits5<=90,"5% canary bucket hits reasonable range ("+hits5+"/1000)");
            Check(hits25>=190&&hits25<=310,"25% canary bucket hits reasonable range ("+hits25+"/1000)");
            Check(diffCount>900,"different target versions reshuffle bucket assignment");

            // Pick one salt in bucket [5, 25) to drive exact 5% -> 25% -> 100% evolution
            string saltMid=null;
            for(int i=1;i<10000;i++){
                string cand=i.ToString("x16");
                int b=UpdateRolloutPolicy.ComputeBucket(cand,"2.5.0");
                if(b>=5&&b<25){saltMid=cand;break;}
            }
            Check(saltMid!=null,"found test salt in [5, 25) bucket");

            // 3) End-to-end UpdateChecker 5% (held) -> 25% (eligible) -> 100% (eligible) + 0% hard brake
            string statePath=Path.Combine(root,"rollout-state.json");
            var fx=new MultiOriginFixture(new byte[0],rsa,"2.5.0");
            Action<long,int?,string,string[]> setFeed=delegate(long seq,int? pct,string minSafe,string[] revoked){
                var m=makeManifest(pct,minSafe,revoked);
                m.Seq=seq;
                byte[] mb=Encoding.UTF8.GetBytes(UpdateJson.Text(m));
                byte[] ms=rsa.SignData(mb,CryptoConfig.MapNameToOID("SHA256"));
                string env="{\"schema\":1,\"manifest_b64\":\""+Convert.ToBase64String(mb)+"\",\"sig_b64\":\""+Convert.ToBase64String(ms)+"\"}";
                fx.CustomUrls[UpdateTrust.MirrorManifestSignedUrl]=Encoding.UTF8.GetBytes(env);
                fx.CustomUrls[UpdateTrust.MirrorManifestSignedPagesUrl]=Encoding.UTF8.GetBytes(env);
            };
            var checker=new UpdateChecker(fx,statePath,"2.4.4",now){
                PreferCloudManifest=true,ManifestPublicKeyOverride=pub,UtcNowOverride=now.AddMinutes(5),RolloutSaltOverride=saltMid
            };
            setFeed(11,5,null,null);
            Check(checker.Check(false,true,now.AddMinutes(5))==null&&checker.LastRolloutHeldVersion=="2.5.0"&&checker.LastRolloutHeldPercent==5,"5% canary holds back bucket [5,25)");
            setFeed(12,25,null,null);
            var got25=checker.Check(false,true,now.AddMinutes(10));
            Check(got25!=null&&got25.Version=="2.5.0"&&!got25.Urgent,"25% canary admits bucket [5,25)");
            setFeed(13,0,"2.4.5",new[]{"2.4.4"});
            var braked=checker.Check(false,true,now.AddMinutes(15));
            Check(braked==null&&checker.LastRolloutHeldVersion=="2.5.0"&&checker.LastRolloutHeldPercent==0,"0% rollout hard brake blocks even urgent upgrades");

            // 4) Revoked target is blocked from offer, cached release, and UpdateDownload
            string revState=Path.Combine(root,"revoked-state.json");
            var revChecker=new UpdateChecker(fx,revState,"2.4.4",now){
                PreferCloudManifest=true,ManifestPublicKeyOverride=pub,UtcNowOverride=now.AddMinutes(5),RolloutSaltOverride=saltMid
            };
            setFeed(20,100,null,new[]{"2.5.0"});
            Check(revChecker.Check(false,true,now.AddMinutes(5))==null&&revChecker.CachedRelease==null,"revoked target version is never offered");
            var dlPipe=new UpdateDownload(fx,new Installer(),"2.4.4",Path.Combine(root,"rev-dl-target"),Path.Combine(root,"rev-dl-updates")){
                RevokedVersions=new[]{"2.5.0"}
            };
            Throws<InvalidDataException>(()=>dlPipe.InstallForTests(Release("2.5.0"),CancellationToken.None,null,pub),"UpdateDownload refuses revoked target version");

            // 5) Urgent upgrades (current revoked or < min_safe_version) bypass 5% holdback & SkippedVersion, and hide Skip button in UpdateDialog
            string urgState=Path.Combine(root,"urgent-state.json");
            var urgChecker=new UpdateChecker(fx,urgState,"2.4.2",now){
                PreferCloudManifest=true,ManifestPublicKeyOverride=pub,UtcNowOverride=now.AddMinutes(5),RolloutSaltOverride=saltMid
            };
            urgChecker.Skip("2.5.0");
            setFeed(30,5,null,new[]{"2.4.2"});
            var urgRevoked=urgChecker.Check(false,true,now.AddMinutes(5));
            Check(urgRevoked!=null&&urgRevoked.Version=="2.5.0"&&urgRevoked.Urgent&&urgRevoked.UrgentReason=="revoked","revoked installed version bypasses canary holdback and skip");
            setFeed(31,5,"2.4.4",null);
            var urgMinSafe=urgChecker.Check(false,true,now.AddMinutes(10));
            Check(urgMinSafe!=null&&urgMinSafe.Version=="2.5.0"&&urgMinSafe.Urgent&&urgMinSafe.UrgentReason=="min_safe_version","below min_safe_version bypasses canary holdback and skip");

            using(var urgDialog=new UpdateDialog(urgMinSafe,true)){
                var skipBtn=urgDialog.Controls.Find("SkipUpdate",true).Single();
                var titleLbl=urgDialog.Controls.Find("UpdateTitle",true).Single();
                var statusLbl=urgDialog.Controls.Find("UpdateStatus",true).Single();
                Check(urgDialog.IsUrgentRelease&&!skipBtn.Visible&&!skipBtn.Enabled,"urgent UpdateDialog hides and disables SkipUpdate button");
                Check(titleLbl.Text==Localization.T("update.urgent_found")&&statusLbl.Text.Contains(Localization.T("update.urgent_min_safe_hint")),"urgent UpdateDialog displays security update title and hint");
                urgDialog.Finished("retryable error");
                Check(!skipBtn.Enabled,"Finished never re-enables SkipUpdate for urgent release");
            }
        }
        Console.WriteLine("PASS RolloutAndEmergencyControls: "+(passed-before)+" checks");
    }
    static void UpdateProcessHardeningGuards(string root){
        Reject(()=>new UpdateProcess("",root),"UpdateProcess rejects empty executable path");
        Reject(()=>new UpdateProcess(Path.Combine(root,"outputs","AtkMouseBattery.exe"),""),"UpdateProcess rejects empty data directory");
        var rootDriveProc=new UpdateProcess(@"C:\AtkMouseBattery.exe",root);
        Check(rootDriveProc.InstallDirectory==null&&!rootDriveProc.IsStable(CancellationToken.None),"drive-root executable safely reports null InstallDirectory and IsStable=false");
        Reject(()=>rootDriveProc.Start(null),"UpdateProcess.Start rejects null PreparedUpdate");

        string dupData=Path.Combine(root,"dup-receipt-data");
        string dupTarget=Path.Combine(root,"dup-target");
        Directory.CreateDirectory(dupData);
        File.WriteAllText(Path.Combine(dupData,"install.json"),"{\"InstallDirectory\":\""+dupTarget.Replace("\\","\\\\")+"\",\"installdirectory\":\""+dupTarget.Replace("\\","\\\\")+"\"}");
        var dupProc=new UpdateProcess(Path.Combine(root,"portable-copy","outputs","AtkMouseBattery.exe"),dupData);
        string fallbackTarget=dupProc.DefaultPortableInstallTarget();
        Check(!UpdateInstallPaths.IsSameDirectory(fallbackTarget,dupTarget),"DefaultPortableInstallTarget ignores receipts with duplicate case-insensitive InstallDirectory keys");

        // IsStable verifies all sibling helper scripts and installed package-manifest integrity before launching PowerShell
        string probeRoot=Path.Combine(root,"probe-integrity");
        string probeScripts=Path.Combine(probeRoot,"scripts");
        string probeData=Path.Combine(root,"probe-integrity-data");
        Directory.CreateDirectory(Path.Combine(probeRoot,"outputs"));
        Directory.CreateDirectory(probeScripts);
        Directory.CreateDirectory(probeData);
        string probeExe=Path.Combine(probeRoot,"outputs","AtkMouseBattery.exe");
        File.WriteAllText(probeExe,"fixture");
        string probeMarker="{\"AppId\":\"myfinder-device-battery\",\"Schema\":1,\"InstallDirectory\":\""+probeRoot.Replace("\\","\\\\")+"\"}";
        File.WriteAllText(Path.Combine(probeRoot,".myfinder-device-battery-install.json"),probeMarker);
        File.WriteAllText(Path.Combine(probeData,"install.json"),probeMarker);
        File.WriteAllText(Path.Combine(probeScripts,"Apply-Update.ps1"),"# stub");
        int launchAttempts=0;
        var probeProc=new UpdateProcess(probeExe,probeData);
        probeProc.ProcessStarter=delegate{launchAttempts++;return null;};
        Check(!probeProc.IsStable(CancellationToken.None)&&launchAttempts==0,"IsStable refuses missing sibling helper scripts without launching PowerShell");

        string[] helperNames=new[]{"Apply-Update.ps1","Update.Common.ps1","Install.Common.ps1","Manifest.Common.ps1"};
        var manifestEntries=new List<string>();
        foreach(string name in helperNames){
            string content="# fixture "+name;
            string p=Path.Combine(probeScripts,name);
            File.WriteAllText(p,content,new UTF8Encoding(false));
            byte[] bytes=File.ReadAllBytes(p);
            manifestEntries.Add("{\"path\":\"scripts/"+name+"\",\"length\":"+bytes.Length+",\"sha256\":\""+Hash(bytes)+"\"}");
        }
        string manifestPath=Path.Combine(probeRoot,"package-manifest.json");
        File.WriteAllText(manifestPath,"{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\"1.4.4\",\"configSchema\":1,\"engineSchema\":2,\"files\":["+String.Join(",",manifestEntries.ToArray())+"]}",new UTF8Encoding(false));

        // Tampering with Update.Common.ps1 must fail IsStable BEFORE launching PowerShell
        string commonPath=Path.Combine(probeScripts,"Update.Common.ps1");
        string origCommon=File.ReadAllText(commonPath,new UTF8Encoding(false));
        File.WriteAllText(commonPath,"# tampered",new UTF8Encoding(false));
        Check(!probeProc.IsStable(CancellationToken.None)&&launchAttempts==0,"IsStable rejects tampered helper script against package-manifest.json without launching PowerShell");
        File.WriteAllText(commonPath,origCommon,new UTF8Encoding(false));

        // Process.Start failures (Win32Exception / IOException) return false cleanly instead of throwing
        probeProc.ProcessStarter=delegate{launchAttempts++;throw new System.ComponentModel.Win32Exception(2,"powershell missing");};
        Check(!probeProc.IsStable(CancellationToken.None)&&launchAttempts==1,"IsStable catches Win32Exception from Process.Start and returns false");
        probeProc.ProcessStarter=delegate{launchAttempts++;throw new IOException("io failure");};
        Check(!probeProc.IsStable(CancellationToken.None)&&launchAttempts==2,"IsStable catches IOException from Process.Start and returns false");

        // StageHelperDirectory creates distinct protected staging directories so retries in the same WorkDirectory never throw IOException
        string stageWork=Path.Combine(root,"stage-retry-work");
        Directory.CreateDirectory(stageWork);
        string helper1=UpdateProcess.StageHelperDirectory(probeRoot,stageWork);
        string helper2=UpdateProcess.StageHelperDirectory(probeRoot,stageWork);
        Check(!String.Equals(helper1,helper2,StringComparison.OrdinalIgnoreCase)&&File.Exists(Path.Combine(helper1,"Apply-Update.ps1"))&&File.Exists(Path.Combine(helper2,"Apply-Update.ps1")),"StageHelperDirectory uses fresh unique protected folders so update retries never collide");
    }
    static void SponsorDirectUpdateAndConfettiEgg(string root){
        int before=passed;
        Check(UpdateNetwork.IsAllowedSponsorEndpoint(new Uri("https://fb.ugnas.cc/update/v2/sponsor/1.4.4-beta.1/SHA256SUMS.txt"),false),"allows exact sponsor SHA256SUMS endpoint");
        Check(UpdateNetwork.IsAllowedSponsorEndpoint(new Uri("https://fb.ugnas.cc/update/v2/sponsor/1.4.4-beta.1/"+UpdateTrust.ZipName("1.4.4-beta.1")),false),"allows exact sponsor zip endpoint");
        Check(!UpdateNetwork.IsAllowedSponsorEndpoint(new Uri("https://fb.ugnas.cc/update/v2/sponsor/1.4.4-beta.1/SHA256SUMS.txt"),true),"rejects redirect to sponsor endpoint");
        Check(!UpdateNetwork.IsAllowedSponsorEndpoint(new Uri("https://fb.ugnas.cc/update/v2/sponsor/1.4.4-beta.1/other.zip"),false),"rejects wrong filename under sponsor endpoint");
        Check(!UpdateNetwork.IsAllowedSponsorEndpoint(new Uri("https://fb.ugnas.cc/update/v2/sponsor/1.4.4-beta.1/%2e%2e/SHA256SUMS.txt"),false),"rejects percent-encoded traversal under sponsor endpoint");

        var now=new DateTime(2026,12,13,4,0,0,DateTimeKind.Utc);
        using(var rsa=new RSACryptoServiceProvider(2048)){
            rsa.PersistKeyInCsp=false;
            string pub=rsa.ToXmlString(false);
            string supporterTok=SignTestSupporterToken(rsa,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"\u5c0f\u8d5e\u52a9\u8005\",\"badge\":\"star\",\"tier\":\"supporter\"}");
            string coffeeTok=SignTestSupporterToken(rsa,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"\u5496\u5561\u8001\u53cb\",\"badge\":\"coffee\",\"tier\":\"coffee\"}");
            string founderTok=SignTestSupporterToken(rsa,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"\u6838\u5fc3\u8d5e\u52a9\u53cb\",\"badge\":\"star\",\"tier\":\"founder\"}");

            SupporterBadgeInfo lowInfo,coffeeInfo,founderInfo;string unusedErr;
            Check(SupporterBadgeVerifier.TryVerify(supporterTok,out lowInfo,out unusedErr,pub)&&!lowInfo.CanDirectUpdate&&!lowInfo.IsCoffeeOrHigher,"supporter tier (<9.9) stays ineligible for sponsor direct update");
            Check(SupporterBadgeVerifier.TryVerify(coffeeTok,out coffeeInfo,out unusedErr,pub)&&coffeeInfo.CanDirectUpdate&&coffeeInfo.IsCoffeeOrHigher&&!coffeeInfo.IsFounder,"coffee tier (>=9.9) enables sponsor direct update");
            Check(SupporterBadgeVerifier.TryVerify(founderTok,out founderInfo,out unusedErr,pub)&&founderInfo.CanDirectUpdate&&founderInfo.IsCoffeeOrHigher&&founderInfo.IsFounder,"founder tier enables sponsor direct update with founder honor");

            byte[] zip=Zip("1.4.4-beta.1");
            byte[] sums=Encoding.UTF8.GetBytes(Hash(zip)+"  "+UpdateTrust.ZipName("1.4.4-beta.1")+"\r\n");
            byte[] sumSig=rsa.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));

            var manifest=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=12,
                PublishedAtUtc=now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                ExpiresAtUtc=now.AddDays(90).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                Mirrors=new[]{
                    new UpdateMirrorEntry {Id="quark",Label="夸克网盘",Url="https://pan.quark.cn/s/830cd77d3acc"},
                    new UpdateMirrorEntry {Id="baidu",Label="百度网盘",Url="https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787",ExtractCode="w787"},
                    new UpdateMirrorEntry {Id="uc",Label="UC 网盘",Url="https://drive.uc.cn/s/bb1c3997ffb14?public=1"}
                },
                Channels=new UpdateMirrorChannels {
                    Stable=new UpdateMirrorChannel {Version="1.4.3",Highlights=new[]{"正式版"}},
                    Beta=new UpdateMirrorChannel {
                        Version="1.4.4-beta.1",
                        Highlights=new[]{"咖啡以上支持者直连更新与礼花彩蛋"},
                        Notes="直连更新说明",
                        SponsorPackage=new UpdateSponsorPackage {ZipSize=zip.Length,SumsSize=sums.Length,SigSize=sumSig.Length}
                    }
                }
            };
            byte[] manBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(manifest));
            var verifiedMan=UpdateManifestV2Validator.VerifyAndParse(manBytes,rsa.SignData(manBytes,CryptoConfig.MapNameToOID("SHA256")),0,pub,now);
            var projected=UpdateManifestV2Validator.ToReleases(verifiedMan);
            Check(projected.Length==2&&!projected[0].SponsorDirectAvailable&&projected[1].SponsorDirectAvailable&&projected[1].CloudMirrorOnly,"ToReleases enables SponsorDirectAvailable only on channels carrying sponsor_package");
            var sponsorBeta=projected[1];
            var validatedAssets=UpdateCatalog.ValidateAssets(sponsorBeta,"1.4.4-beta.1");
            Check(validatedAssets.Count==3&&validatedAssets["SHA256SUMS.txt"].Url==UpdateTrust.SponsorAssetUrl("1.4.4-beta.1","SHA256SUMS.txt"),"ValidateAssets validates 3 sponsor asset URLs under fb.ugnas.cc");

            var mixedRelease=new UpdateRelease {
                Tag=sponsorBeta.Tag,Prerelease=true,SponsorDirectAvailable=true,
                Assets=new[]{
                    new UpdateAsset {Name=UpdateTrust.ZipName("1.4.4-beta.1"),Size=zip.Length,Url=UpdateTrust.SponsorAssetUrl("1.4.4-beta.1",UpdateTrust.ZipName("1.4.4-beta.1"))},
                    Asset("1.4.4-beta.1","SHA256SUMS.txt"),
                    new UpdateAsset {Name="SHA256SUMS.txt.sig",Size=sumSig.Length,Url=UpdateTrust.SponsorAssetUrl("1.4.4-beta.1","SHA256SUMS.txt.sig")}
                }
            };
            Reject(()=>UpdateCatalog.ValidateAssets(mixedRelease,"1.4.4-beta.1"),"ValidateAssets refuses mixing GitHub and sponsor URLs");

            var badSizeMan=new UpdateManifestV2 {
                Schema=2,AppId=UpdateTrust.AppId,KeyId=UpdateTrust.PrimaryKeyId,Seq=13,
                PublishedAtUtc=manifest.PublishedAtUtc,ExpiresAtUtc=manifest.ExpiresAtUtc,Mirrors=manifest.Mirrors,
                Channels=new UpdateMirrorChannels {
                    Stable=new UpdateMirrorChannel {Version="1.4.4",SponsorPackage=new UpdateSponsorPackage {ZipSize=0,SumsSize=10,SigSize=10}}
                }
            };
            byte[] badSizeBytes=Encoding.UTF8.GetBytes(UpdateJson.Text(badSizeMan));
            Reject(()=>UpdateManifestV2Validator.VerifyAndParse(badSizeBytes,rsa.SignData(badSizeBytes,CryptoConfig.MapNameToOID("SHA256")),0,pub,now),"rejects zero-size sponsor_package");

            // End-to-end UpdateDownload sponsor direct install & token isolation checks
            string installDir=Path.Combine(root,"sponsor-install");
            Directory.CreateDirectory(installDir);
            var installer=new Installer();
            var noTokenPipe=new UpdateDownload(new Http(),installer,"1.4.3",installDir,Path.Combine(root,"sponsor-notok")) {AllowBeta=true};
            Reject(()=>noTokenPipe.InstallForTests(sponsorBeta,CancellationToken.None,null,pub),"sponsor direct package fails closed when SupporterToken is missing");

            var authHttp=new Http();
            authHttp.Bytes(sums);authHttp.Bytes(sumSig);authHttp.Bytes(zip);
            var sponsorPipe=new UpdateDownload(authHttp,installer,"1.4.3",installDir,Path.Combine(root,"sponsor-dl")) {AllowBeta=true,SupporterToken=coffeeTok};
            sponsorPipe.InstallForTests(sponsorBeta,CancellationToken.None,null,pub);
            Check(installer.Starts==1&&authHttp.Requests.Count==3,"sponsor download completes full signature/hash verification and starts installer");
            Check(authHttp.Requests.All(u=>u.AbsoluteUri.StartsWith(UpdateTrust.SponsorDownloadPrefix))&&authHttp.SentSupporterTokens.All(t=>t==coffeeTok),"X-MyFinder-Supporter token sent on all 3 sponsor asset requests");

            // Token must NEVER be sent to manifest endpoints even if passed explicitly.
            var leakGuardHttp=new Http();
            leakGuardHttp.Reply("{}",200);
            UpdateNetwork.Fetch(leakGuardHttp,new Uri(UpdateTrust.MirrorManifestUrl),1024,CancellationToken.None,null,null,founderTok);
            Check(leakGuardHttp.SentSupporterTokens.Count==1&&leakGuardHttp.SentSupporterTokens[0]==null,"supporter token is never sent to public manifest URL");

            // Supporter 401/403 status error copy stays sanitized and friendly, and device header/activation URLs match contract.
            var dlFailureMethod=typeof(UpdateController).GetMethod("SponsorDownloadFailure",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic);
            string msg401=(string)dlFailureMethod.Invoke(null,new object[]{new UpdateHttpFailure(401,null),new UpdateBackoffInfo(DateTime.MinValue,"none",0),now});
            Check(msg401.Contains("诊断与反馈")&&!msg401.Contains("关于与支持"),"sponsor 401 copy names the real navigation page");
            string msg403=(string)dlFailureMethod.Invoke(null,new object[]{new UpdateHttpFailure(403,null),new UpdateBackoffInfo(DateTime.MinValue,"none",0),now});
            Check(msg401.Contains("感谢码")&&msg403.Contains("咖啡支持者")&&msg403.Contains("设备绑定"),"sponsor HTTP 401/403 copy guides user without leaking token and mentions device binding");
            Check(UpdateTrust.SupporterDeviceHeader=="X-MyFinder-Device"&&UpdateTrust.SupporterActivateUrl.StartsWith("https://fb.ugnas.cc/supporter/v1/")&&UpdateTrust.SupporterDeactivateUrl.StartsWith("https://fb.ugnas.cc/supporter/v1/"),"supporter activation URLs and device header match relay contract");
            string localDevId=SupporterDeviceIdentity.CurrentDeviceId;
            Check(!String.IsNullOrEmpty(localDevId)&&System.Text.RegularExpressions.Regex.IsMatch(localDevId,@"\A[0-9a-f]{64}\z"),"SupporterDeviceIdentity returns 64-char SHA-256 hex digest");

            // Tiered UpdateDialog & Confetti Easter Egg tests
            SupporterConfettiOverlay.ResetTestTelemetry();
            SupporterConfettiOverlay.SuppressAnimationForTests=true;
            try {
                using(var lowDlg=new UpdateDialog(sponsorBeta,true,false,installDir,installDir,null,null,false,null,false,null,lowInfo)){
                    Check(lowDlg.IsCloudMirrorMode&&!lowDlg.IsSponsorDirectMode,"low supporter (<9.9) stays in cloud mirror mode");
                }

                using(var coffeeDlg=new UpdateDialog(sponsorBeta,true,false,installDir,installDir,null,null,false,null,false,null,coffeeInfo)){
                    Check(coffeeDlg.IsSponsorDirectMode&&!coffeeDlg.IsCloudMirrorMode&&coffeeDlg.CloudMirrorsVisible,"coffee tier unlocks sponsor direct update mode with cloud mirror fallback visible");
                    var banner=coffeeDlg.Controls.Find("SponsorDirectBanner",true).SingleOrDefault() as Label;
                    var installBtn=coffeeDlg.Controls.Find("InstallUpdate",true).SingleOrDefault() as Button;
                    var statusLbl=coffeeDlg.Controls.Find("UpdateStatus",true).SingleOrDefault() as Label;
                    Check(banner!=null&&banner.Text.Contains("咖啡支持者")&&installBtn!=null&&installBtn.Text.Contains("一键直连更新"),"coffee dialog displays coffee banner and direct button");
                    int requested=0;
                    coffeeDlg.InstallRequested+=delegate{requested++;coffeeDlg.Downloading();};
                    coffeeDlg.Opacity=0;coffeeDlg.ShowInTaskbar=false;coffeeDlg.Show();Application.DoEvents();
                    installBtn.PerformClick();Application.DoEvents();
                    Check(requested==1&&SupporterConfettiOverlay.LaunchCount==1&&SupporterConfettiOverlay.LastLaunchedStyle==SupporterConfettiStyle.Coffee,"clicking coffee update triggers Coffee confetti and starts install");
                    Check(statusLbl.Text.Contains("感谢咖啡支持者"),"coffee downloading status displays warm coffee thanks");
                    coffeeDlg.Finished("已取消更新。");
                    Check(coffeeDlg.CloudMirrorsVisible,"cancelling sponsor download restores cloud mirror fallback visibility");
                    // Retry click on same dialog must not replay confetti a second time
                    installBtn.PerformClick();Application.DoEvents();
                    Check(requested==2&&SupporterConfettiOverlay.LaunchCount==1,"retry click on same dialog skips duplicate confetti replay");
                    coffeeDlg.Close();
                }

                using(var founderDlg=new UpdateDialog(sponsorBeta,true,false,installDir,installDir,null,null,false,null,false,null,founderInfo)){
                    Check(founderDlg.IsSponsorDirectMode&&!founderDlg.IsCloudMirrorMode,"founder tier unlocks sponsor direct update mode");
                    var banner=founderDlg.Controls.Find("SponsorDirectBanner",true).SingleOrDefault() as Label;
                    var installBtn=founderDlg.Controls.Find("InstallUpdate",true).SingleOrDefault() as Button;
                    var statusLbl=founderDlg.Controls.Find("UpdateStatus",true).SingleOrDefault() as Label;
                    Check(banner!=null&&banner.Text.Contains("核心赞助者")&&installBtn!=null&&installBtn.Text.Contains("尊享一键更新"),"founder dialog displays gold honor banner and founder action button");
                    founderDlg.InstallRequested+=delegate{founderDlg.Downloading();};
                    founderDlg.Opacity=0;founderDlg.ShowInTaskbar=false;founderDlg.Show();Application.DoEvents();
                    installBtn.PerformClick();Application.DoEvents();
                    Check(SupporterConfettiOverlay.LaunchCount==2&&SupporterConfettiOverlay.LastLaunchedStyle==SupporterConfettiStyle.Founder,"clicking founder update triggers dual-wave Founder confetti");
                    Check(statusLbl.Text.Contains("核心赞助者"),"founder downloading status highlights core sponsor honor");
                    founderDlg.Close();
                }

                // Real live non-suppressed ConfettiOverlay smoke test + ReducedMotion guard
                SupporterConfettiOverlay.SuppressAnimationForTests=false;
                bool? oldHc=VisualDesign.HighContrastOverride;
                VisualDesign.HighContrastOverride=false;
                try {
                    using(var smokeDlg=new UpdateDialog(sponsorBeta,true,false,installDir,installDir,null,null,false,null,false,null,founderInfo)){
                        var installBtn=smokeDlg.Controls.Find("InstallUpdate",true).Single() as Button;
                        smokeDlg.Opacity=0;smokeDlg.ShowInTaskbar=false;smokeDlg.Show();Application.DoEvents();
                        bool launched=SupporterConfettiOverlay.LaunchFromControl(smokeDlg,installBtn,SupporterConfettiStyle.Founder);
                        Check(launched==SystemInformation.IsMenuAnimationEnabled,"live SupporterConfettiOverlay matches OS animation setting and commits UpdateLayeredWindow cleanly");
                        DeviceSettings.UseTransientConfiguration(new AudioBindings {ReducedMotion=true});
                        Check(!SupporterConfettiOverlay.LaunchFromControl(smokeDlg,installBtn,SupporterConfettiStyle.Founder),"SupporterConfettiOverlay honors ReducedMotion=true");
                        DeviceSettings.UseTransientConfiguration(new AudioBindings());
                        Application.DoEvents();
                        smokeDlg.Close();
                        Application.DoEvents();
                    }
                } finally {
                    VisualDesign.HighContrastOverride=oldHc;
                }
            } finally {
                SupporterConfettiOverlay.SuppressAnimationForTests=false;
                SupporterConfettiOverlay.ResetTestTelemetry();
                DeviceSettings.UseTransientConfiguration(new AudioBindings());
            }
        }
        Console.WriteLine("PASS SponsorDirectUpdateAndConfettiEgg: "+(passed-before)+" checks");
    }
    sealed class FlakyHttp:IUpdateTransport {
        readonly Http inner;
        internal int Calls;
        internal int FailFirstCount;
        internal Exception FailWith;
        internal FlakyHttp(Http inner){this.inner=inner;}
        public UpdateResponse Get(Uri uri,CancellationToken token){
            Calls++;
            if(Calls<=FailFirstCount)throw FailWith??new TimeoutException("simulated transient timeout");
            return inner.Get(uri,token);
        }
    }
    static void TransientDownloadRetry(string root){
        int before=passed;
        using(var key=new RSACryptoServiceProvider(2048)){
            string installDir=Path.Combine(root,"retry-install");Directory.CreateDirectory(installDir);
            byte[] zip=Zip("1.3.6");
            var release=Release("1.3.6");
            // 1) First request times out, second succeeds via automatic retry.
            var inner=new Http();Signed(inner,key,zip,"1.3.6");
            var flaky=new FlakyHttp(inner){FailFirstCount=1,FailWith=new TimeoutException("timeout once")};
            var installer=new Installer();
            var pipe=new UpdateDownload(flaky,installer,"1.3.4",installDir,Path.Combine(root,"retry-ok")){TransientRetryCount=2,TransientRetryDelayMs=0};
            pipe.InstallForTests(release,CancellationToken.None,null,key.ToXmlString(false));
            Check(flaky.Calls==4&&installer.Starts==1,"#3466: transient timeout auto-retries and completes install");

            // 2) Deterministic HTTP 401 does not retry.
            var authHttp=new Http();authHttp.Reply("{\"error\":\"unauthorized\"}",401);
            var noRetryInstaller=new Installer();
            var authPipe=new UpdateDownload(authHttp,noRetryInstaller,"1.3.4",installDir,Path.Combine(root,"retry-401")){TransientRetryCount=2,TransientRetryDelayMs=0};
            Throws<UpdateHttpFailure>(()=>authPipe.InstallForTests(release,CancellationToken.None,null,key.ToXmlString(false)),"#3466: HTTP 401 fails immediately without retry");
            Check(authHttp.Requests.Count==1&&noRetryInstaller.Starts==0,"#3466: HTTP 401 issues exactly 1 request");

            // 3) Exhausting retries throws TimeoutException after 1 + TransientRetryCount attempts.
            var alwaysTimeout=new FlakyHttp(new Http()){FailFirstCount=10,FailWith=new TimeoutException("persistent timeout")};
            var failInstaller=new Installer();
            var failPipe=new UpdateDownload(alwaysTimeout,failInstaller,"1.3.4",installDir,Path.Combine(root,"retry-exhaust")){TransientRetryCount=2,TransientRetryDelayMs=0};
            Throws<TimeoutException>(()=>failPipe.InstallForTests(release,CancellationToken.None,null,key.ToXmlString(false)),"#3466: repeated timeouts throw after retry budget exhausted");
            Check(alwaysTimeout.Calls==3&&failInstaller.Starts==0,"#3466: repeated timeouts perform 1 initial + 2 retries");

            // 4) Resumable HTTP 206 stitched after mid-stream IOException with If-Range + disableKeepAlive.
            byte[] zip202=Zip("2.0.2");
            var resumeTransport=new ResumableFixture(zip202,key,"2.0.2","\"etag-202\"");
            var resumeInstaller=new Installer();
            string resumeRoot=Path.Combine(root,"retry-resume-206");
            var resumePipe=new UpdateDownload(resumeTransport,resumeInstaller,"2.0.0",installDir,resumeRoot){TransientRetryCount=3,TransientRetryDelayMs=0};
            var resumeNotices=new List<string>();
            resumePipe.StatusNotice=delegate(string s){resumeNotices.Add(s);};
            var resumeRel=Release("2.0.2");
            resumeTransport.FailZipAtByte=(zip202.Length*2)/5;
            resumePipe.InstallForTests(resumeRel,CancellationToken.None,null,key.ToXmlString(false));
            Check(resumeInstaller.Starts==1,"resumable 206 completes verification and starts installer");
            Check(resumeTransport.RangeOffsets.Count==1&&resumeTransport.RangeOffsets[0]==(zip202.Length*2)/5,"resumable 206 requests exact byte offset");
            Check(resumeTransport.RangeIfRanges[0]=="\"etag-202\""&&resumeTransport.RangeDisableKeepAlive[0],"resumable 206 sends If-Range and disables keep-alive on retry");
            Check(resumeNotices.Count>=1&&resumeNotices[0].Contains("断点续传"),"resumable 206 reports resume notice");
            Check(!UpdateDownload.HasPartialDownload(resumeRoot,"2.0.2"),"resumable 206 cleans up .part after handoff");

            // 5) Server ignores Range and replies 200 -> cleanly overwrites from byte 0.
            byte[] zip203=Zip("2.0.3");
            var fullFallback=new ResumableFixture(zip203,key,"2.0.3","\"etag-203\""){IgnoreRange=true,FailZipAtByte=Math.Max(1,zip203.Length/3)};
            var fallbackInstaller=new Installer();
            var fallbackPipe=new UpdateDownload(fullFallback,fallbackInstaller,"2.0.0",installDir,Path.Combine(root,"retry-resume-200")){TransientRetryCount=3,TransientRetryDelayMs=0};
            fallbackPipe.InstallForTests(Release("2.0.3"),CancellationToken.None,null,key.ToXmlString(false));
            Check(fallbackInstaller.Starts==1,"resumable 200 fallback completes cleanly");

            // 6) HTTP 416 resets stale .part and restarts from 0.
            byte[] zip204=Zip("2.0.4");
            var reset416=new ResumableFixture(zip204,key,"2.0.4","\"etag-204\""){Return416OnFirstRange=true,FailZipAtByte=Math.Max(1,zip204.Length/3)};
            var resetInstaller=new Installer();
            var resetPipe=new UpdateDownload(reset416,resetInstaller,"2.0.0",installDir,Path.Combine(root,"retry-resume-416")){TransientRetryCount=3,TransientRetryDelayMs=0};
            resetPipe.InstallForTests(Release("2.0.4"),CancellationToken.None,null,key.ToXmlString(false));
            Check(resetInstaller.Starts==1&&reset416.Saw416,"HTTP 416 resets .part and succeeds on restart");

            // 7) HTTP 502 / 524 transient gateway errors auto-retry and succeed.
            Check(UpdateDownload.IsTransientDownloadError(new UpdateHttpFailure(502,null)),"HTTP 502 is transient");
            Check(UpdateDownload.IsTransientDownloadError(new UpdateHttpFailure(524,null)),"HTTP 524 is transient");
            Check(UpdateDownload.IsTransientDownloadError(new IOException("transport dropped")),"transport IOException is transient");
            Check(!UpdateDownload.IsTransientDownloadError(new UpdateHttpFailure(401,null)),"HTTP 401 is not transient");
            byte[] zip205=Zip("2.0.5");
            var gwInner=new Http();Signed(gwInner,key,zip205,"2.0.5");
            var gwFlaky=new FlakyHttp(gwInner){FailFirstCount=2,FailWith=new UpdateHttpFailure(502,null)};
            var gwInstaller=new Installer();
            var gwPipe=new UpdateDownload(gwFlaky,gwInstaller,"2.0.0",installDir,Path.Combine(root,"retry-502")){TransientRetryCount=3,TransientRetryDelayMs=0};
            gwPipe.InstallForTests(Release("2.0.5"),CancellationToken.None,null,key.ToXmlString(false));
            Check(gwInstaller.Starts==1&&gwFlaky.Calls==5,"HTTP 502 auto-retries twice and completes install");

            // 8) Cross-call persisted .part reuse + CleanStale expiration.
            byte[] zip206=Zip("2.0.6");
            string persistRoot=Path.Combine(root,"retry-persist-part");
            var persistFirst=new ResumableFixture(zip206,key,"2.0.6","\"etag-206\""){FailZipAtByte=Math.Max(1,zip206.Length/2),FailOnEveryRange=true};
            var persistPipe1=new UpdateDownload(persistFirst,new Installer(),"2.0.0",installDir,persistRoot){TransientRetryCount=0,TransientRetryDelayMs=0};
            Throws<IOException>(()=>persistPipe1.InstallForTests(Release("2.0.6"),CancellationToken.None,null,key.ToXmlString(false)),"first attempt leaves .part behind after IOException");
            Check(UpdateDownload.HasPartialDownload(persistRoot,"2.0.6"),"persisted .part remains after failed Install call");
            var persistSecond=new ResumableFixture(zip206,key,"2.0.6","\"etag-206\"");
            var persistInst=new Installer();
            var persistPipe2=new UpdateDownload(persistSecond,persistInst,"2.0.0",installDir,persistRoot){TransientRetryCount=1,TransientRetryDelayMs=0};
            persistPipe2.InstallForTests(Release("2.0.6"),CancellationToken.None,null,key.ToXmlString(false));
            Check(persistInst.Starts==1&&persistSecond.RangeOffsets.Count==1&&persistSecond.RangeOffsets[0]==Math.Max(1,zip206.Length/2),"second Install call resumes from persisted .part offset");

            string staleVer=Path.Combine(persistRoot,"2.0.7");Directory.CreateDirectory(staleVer);
            string stalePart=Path.Combine(staleVer,UpdateTrust.ZipName("2.0.7")+".part");
            string staleMeta=stalePart+".meta";
            File.WriteAllBytes(stalePart,new byte[]{1,2,3});
            File.WriteAllText(staleMeta,"deadbeef|\"e\"");
            File.SetLastWriteTimeUtc(stalePart,DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(staleMeta,DateTime.UtcNow.AddDays(-2));
            UpdateDownload.CleanStale(persistRoot,DateTime.UtcNow);
            Check(!File.Exists(stalePart)&&!File.Exists(staleMeta),"CleanStale removes expired .part and .part.meta");
        }
        Console.WriteLine("PASS TransientDownloadRetry: "+(passed-before)+" checks");
    }
    sealed class ThrowingReadStream:Stream {
        readonly byte[] data;
        readonly int failAfter;
        int pos;
        internal ThrowingReadStream(byte[] data,int failAfter){this.data=data;this.failAfter=failAfter;}
        public override bool CanRead {get{return true;}}
        public override bool CanSeek {get{return false;}}
        public override bool CanWrite {get{return false;}}
        public override long Length {get{return data.Length;}}
        public override long Position {get{return pos;} set{throw new NotSupportedException();}}
        public override void Flush(){}
        public override int Read(byte[] buffer,int offset,int count){
            if(pos>=failAfter)throw new IOException("simulated transport drop");
            int take=Math.Min(count,failAfter-pos);
            Buffer.BlockCopy(data,pos,buffer,offset,take);
            pos+=take;
            return take;
        }
        public override long Seek(long offset,SeekOrigin origin){throw new NotSupportedException();}
        public override void SetLength(long value){throw new NotSupportedException();}
        public override void Write(byte[] buffer,int offset,int count){throw new NotSupportedException();}
    }
    sealed class ResumableFixture:IResumableUpdateTransport {
        readonly byte[] zip,sums,sig;
        readonly string zipName,etag;
        internal int FailZipAtByte;
        internal bool IgnoreRange,Return416OnFirstRange,FailOnEveryRange,Saw416;
        internal readonly List<long> RangeOffsets=new List<long>();
        internal readonly List<string> RangeIfRanges=new List<string>();
        internal readonly List<bool> RangeDisableKeepAlive=new List<bool>();
        internal ResumableFixture(byte[] zip,RSACryptoServiceProvider key,string version,string etag){
            this.zip=zip;this.etag=etag;this.zipName=UpdateTrust.ZipName(version);
            string hash;using(var sha=SHA256.Create())hash=BitConverter.ToString(sha.ComputeHash(zip)).Replace("-","").ToLowerInvariant();
            sums=Encoding.UTF8.GetBytes(hash+"  "+zipName+"\r\n");
            sig=key.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
        }
        public UpdateResponse Get(Uri uri,CancellationToken token){return GetRange(uri,0,null,null,false,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,CancellationToken token){return GetRange(uri,0,null,null,false,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,string supporterToken,CancellationToken token){return GetRange(uri,0,null,supporterToken,false,token);}
        public UpdateResponse GetRange(Uri uri,long rangeFrom,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){
            string path=uri.AbsolutePath;
            if(path.EndsWith("/SHA256SUMS.txt",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sums),sums.Length,null,null);
            if(path.EndsWith("/SHA256SUMS.txt.sig",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sig),sig.Length,null,null);
            if(rangeFrom>0){
                RangeOffsets.Add(rangeFrom);
                RangeIfRanges.Add(ifRange);
                RangeDisableKeepAlive.Add(disableKeepAlive);
                if(Return416OnFirstRange&&!Saw416){
                    Saw416=true;
                    return new UpdateResponse(416,new MemoryStream(new byte[0]),0,null,null,null,null,etag,"bytes */"+zip.Length);
                }
                if(!IgnoreRange){
                    int offset=(int)rangeFrom;
                    int len=zip.Length-offset;
                    byte[] slice=new byte[len];
                    Buffer.BlockCopy(zip,offset,slice,0,len);
                    Stream body=FailOnEveryRange?(Stream)new ThrowingReadStream(slice,0):new MemoryStream(slice);
                    return new UpdateResponse(206,body,len,null,null,null,null,etag,"bytes "+offset+"-"+(zip.Length-1)+"/"+zip.Length);
                }
            }
            if(FailZipAtByte>0&&rangeFrom==0){
                int cut=FailZipAtByte;
                FailZipAtByte=0;
                return new UpdateResponse(200,new ThrowingReadStream(zip,cut),zip.Length,null,null,null,null,etag,null);
            }
            return new UpdateResponse(200,new MemoryStream(zip),zip.Length,null,null,null,null,etag,null);
        }
    }
    static byte[] LargeZip(string version,int padBytes){
        var files=new Dictionary<string,byte[]>();
        files["release.json"]=Encoding.UTF8.GetBytes("{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\""+version+"\",\"assemblyVersion\":\""+version.Split('-')[0]+".0\",\"configSchema\":1,\"engineSchema\":2}");
        foreach(string path in UpdatePackageVerifier.RequiredFiles)if(!files.ContainsKey(path))files[path]=Encoding.UTF8.GetBytes("fixture "+path);
        byte[] pad=new byte[padBytes];
        var rng=new Random(20261223);
        rng.NextBytes(pad);
        files["assets/chunk-pad.bin"]=pad;
        var rows=files.Select(p=>"{\"path\":\""+p.Key+"\",\"length\":"+p.Value.Length+",\"sha256\":\""+Hash(p.Value)+"\"}");
        files["package-manifest.json"]=Encoding.UTF8.GetBytes("{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\""+version+"\",\"configSchema\":1,\"engineSchema\":2,\"files\":["+String.Join(",",rows)+"]}");
        using(var output=new MemoryStream()){
            using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true)){
                foreach(var file in files){
                    var level=file.Key=="assets/chunk-pad.bin"?CompressionLevel.NoCompression:CompressionLevel.Fastest;
                    using(var stream=zip.CreateEntry(file.Key,level).Open())stream.Write(file.Value,0,file.Value.Length);
                }
            }
            return output.ToArray();
        }
    }
    sealed class ChunkedSponsorFixture:IChunkedUpdateTransport {
        readonly byte[] zip,sums,sig;
        readonly string etag;
        int activeCalls;
        internal int MaxActiveCalls;
        internal int BoundedCalls;
        internal int FullRangeCalls;
        internal bool FailChunk1Once;
        internal bool TimeoutChunk2Once;
        internal bool Return429OnChunk1;
        internal string Return429RetryAfter="5";
        internal string Chunk1EtagOverride;
        internal int ProgressStepBytes;
        internal int FailFirstRangeCount;
        internal int RangeDrops;
        internal readonly List<string> RequestedRanges=new List<string>();
        readonly object gate=new object();
        internal ChunkedSponsorFixture(byte[] zip,RSACryptoServiceProvider key,string version,string etag){
            this.zip=zip;this.etag=etag;
            string zipName=UpdateTrust.ZipName(version);
            sums=Encoding.UTF8.GetBytes(Hash(zip)+"  "+zipName+"\r\n");
            sig=key.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
        }
        public UpdateResponse Get(Uri uri,CancellationToken token){return Get(uri,null,false,null,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,CancellationToken token){return Get(uri,ifNoneMatch,acceptCompressed,null,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,string supporterToken,CancellationToken token){
            string path=uri.AbsolutePath;
            if(path.EndsWith("/SHA256SUMS.txt",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sums),sums.Length,null,null);
            if(path.EndsWith("/SHA256SUMS.txt.sig",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sig),sig.Length,null,null);
            return ServeFullStream(0,token);
        }
        public UpdateResponse GetRange(Uri uri,long rangeFrom,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){
            string path=uri.AbsolutePath;
            if(path.EndsWith("/SHA256SUMS.txt",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sums),sums.Length,null,null);
            if(path.EndsWith("/SHA256SUMS.txt.sig",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sig),sig.Length,null,null);
            lock(gate)FullRangeCalls++;
            return ServeFullStream(rangeFrom,token);
        }
        UpdateResponse ServeFullStream(long offset,CancellationToken token){
            int start=(int)Math.Max(0,Math.Min(zip.Length,offset));
            int len=zip.Length-start;
            byte[] slice=new byte[len];
            Buffer.BlockCopy(zip,start,slice,0,len);
            Stream body=new MemoryStream(slice);
            lock(gate){
                if(RangeDrops<FailFirstRangeCount){
                    RangeDrops++;
                    int cut=Math.Min(len,Math.Max(0,ProgressStepBytes));
                    body=new ThrowingReadStream(slice,cut);
                }
            }
            if(start>0){
                return new UpdateResponse(206,body,len,null,null,null,null,etag,"bytes "+start+"-"+(zip.Length-1)+"/"+zip.Length);
            }
            return new UpdateResponse(200,body,zip.Length,null,null,null,null,etag,null);
        }
        public UpdateResponse GetBoundedRange(Uri uri,long rangeStart,long rangeEnd,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){
            int cur=Interlocked.Increment(ref activeCalls);
            try{
                lock(gate){
                    if(cur>MaxActiveCalls)MaxActiveCalls=cur;
                    BoundedCalls++;
                    RequestedRanges.Add(rangeStart+"-"+rangeEnd);
                    if(Return429OnChunk1&&rangeStart==UpdateNetwork.SponsorChunkSize){
                        Return429OnChunk1=false;
                        return new UpdateResponse(429,new MemoryStream(new byte[0]),0,null,Return429RetryAfter);
                    }
                    if(!String.IsNullOrEmpty(Chunk1EtagOverride)&&rangeStart==UpdateNetwork.SponsorChunkSize){
                        string alt=Chunk1EtagOverride;
                        Chunk1EtagOverride=null;
                        int cs0=(int)rangeStart;
                        int ce0=(int)Math.Min(zip.Length-1,rangeEnd);
                        int cl0=ce0-cs0+1;
                        byte[] sb0=new byte[cl0];
                        Buffer.BlockCopy(zip,cs0,sb0,0,cl0);
                        return new UpdateResponse(206,new MemoryStream(sb0),cl0,null,null,null,null,alt,"bytes "+cs0+"-"+ce0+"/"+zip.Length);
                    }
                    if(FailChunk1Once&&rangeStart==UpdateNetwork.SponsorChunkSize){
                        FailChunk1Once=false;
                        throw new IOException("simulated chunk 1 disconnect");
                    }
                    if(TimeoutChunk2Once&&rangeStart==UpdateNetwork.SponsorChunkSize*2){
                        TimeoutChunk2Once=false;
                        throw new TimeoutException("simulated chunk 2 timeout");
                    }
                }
                if(rangeStart>=UpdateNetwork.SponsorChunkSize)Thread.Sleep(45);
                int s=(int)rangeStart;
                int e=(int)Math.Min(zip.Length-1,rangeEnd);
                int len=e-s+1;
                byte[] slice=new byte[len];
                Buffer.BlockCopy(zip,s,slice,0,len);
                return new UpdateResponse(206,new MemoryStream(slice),len,null,null,null,null,etag,"bytes "+s+"-"+e+"/"+zip.Length);
            }finally{
                Interlocked.Decrement(ref activeCalls);
            }
        }
    }
    static void SponsorChunkedAndProgressAwareRetryTests(string root){
        int before=passed;
        using(var rsa=new RSACryptoServiceProvider(2048)){
            rsa.PersistKeyInCsp=false;
            string pub=rsa.ToXmlString(false);
            string installDir=Path.Combine(root,"chunked-install");
            Directory.CreateDirectory(installDir);
            string coffeeTok=SignTestSupporterToken(rsa,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"分片测试\",\"badge\":\"coffee\",\"tier\":\"coffee\"}");
            byte[] zip65=LargeZip("2.0.3",6500000);
            Check(zip65.Length>UpdateNetwork.SponsorChunkSize*3,"large fixture spans 4 fixed 2MB chunks (size="+zip65.Length+")");
            string zipName=UpdateTrust.ZipName("2.0.3");
            byte[] sums=Encoding.UTF8.GetBytes(Hash(zip65)+"  "+zipName+"\r\n");
            byte[] sumSig=rsa.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
            string hashTag=Hash(zip65).Substring(0,16);
            var sponsorRel=new UpdateRelease {
                Tag="v2.0.3",Prerelease=false,CloudMirrorOnly=true,SponsorDirectAvailable=true,
                CloudMirrors=UpdateCloudMirrors.All,
                Assets=new[]{
                    new UpdateAsset {Name=zipName,Size=zip65.Length,Url=UpdateTrust.SponsorAssetUrl("2.0.3",zipName)},
                    new UpdateAsset {Name="SHA256SUMS.txt",Size=sums.Length,Url=UpdateTrust.SponsorAssetUrl("2.0.3","SHA256SUMS.txt")},
                    new UpdateAsset {Name="SHA256SUMS.txt.sig",Size=sumSig.Length,Url=UpdateTrust.SponsorAssetUrl("2.0.3","SHA256SUMS.txt.sig")}
                }
            };

            // 1) 3-way parallel 2MB chunked transfer with transient chunk 1 IO drop & chunk 2 timeout
            string dir1=Path.Combine(root,"chunked-ok");
            var fx1=new ChunkedSponsorFixture(zip65,rsa,"2.0.3","\"etag-c1\""){FailChunk1Once=true,TimeoutChunk2Once=true};
            var inst1=new Installer();
            var pipe1=new UpdateDownload(fx1,inst1,"2.0.2",installDir,dir1){SupporterToken=coffeeTok,TransientRetryCount=2,TransientRetryDelayMs=0};
            pipe1.InstallForTests(sponsorRel,CancellationToken.None,null,pub);
            Check(inst1.Starts==1&&fx1.MaxActiveCalls>1,"chunked sponsor runs concurrently (maxActive="+fx1.MaxActiveCalls+") and completes verified install");
            string part1=Path.Combine(dir1,"2.0.3",zipName+".part");
            Check(!File.Exists(part1)&&!File.Exists(part1+".chunks"),"chunked sponsor cleans up .part and .chunks after handoff");

            // 2) Cross-call resume skipping pre-completed chunk 0 and chunk 2
            string dir2=Path.Combine(root,"chunked-resume");
            string verDir2=Path.Combine(dir2,"2.0.3");
            Directory.CreateDirectory(verDir2);
            string part2=Path.Combine(verDir2,zipName+".part");
            long cs=UpdateNetwork.SponsorChunkSize;
            byte[] partial2=new byte[zip65.Length];
            Buffer.BlockCopy(zip65,0,partial2,0,(int)cs);
            int c2Start=(int)(cs*2);
            int c2Len=(int)Math.Min(cs,zip65.Length-c2Start);
            Buffer.BlockCopy(zip65,c2Start,partial2,c2Start,c2Len);
            File.WriteAllBytes(part2,partial2);
            UpdateNetwork.SaveChunkState(UpdateNetwork.ChunksMetaPath(part2),hashTag,"\"etag-c2\"",zip65.Length,cs,new HashSet<int>(new[]{0,2}));
            var fx2=new ChunkedSponsorFixture(zip65,rsa,"2.0.3","\"etag-c2\"");
            var inst2=new Installer();
            var pipe2=new UpdateDownload(fx2,inst2,"2.0.2",installDir,dir2){SupporterToken=coffeeTok,TransientRetryCount=2,TransientRetryDelayMs=0};
            pipe2.InstallForTests(sponsorRel,CancellationToken.None,null,pub);
            Check(inst2.Starts==1&&fx2.BoundedCalls==2,"chunked resume skips completed chunks 0 and 2 (boundedCalls="+fx2.BoundedCalls+")");
            Check(!fx2.RequestedRanges.Any(r=>r.StartsWith("0-",StringComparison.Ordinal))&&!fx2.RequestedRanges.Any(r=>r.StartsWith(c2Start+"-",StringComparison.Ordinal)),
                "chunked resume never re-downloads chunks 0 or 2");

            // 3) HTTP 429 cleanly truncates .part to contiguous prefix, clears .chunks, and finishes single-stream
            string dir3=Path.Combine(root,"chunked-429-fallback");
            var fx3=new ChunkedSponsorFixture(zip65,rsa,"2.0.3","\"etag-c3\""){Return429OnChunk1=true};
            var inst3=new Installer();
            var pipe3=new UpdateDownload(fx3,inst3,"2.0.2",installDir,dir3){SupporterToken=coffeeTok,TransientRetryCount=3,TransientRetryDelayMs=0};
            pipe3.InstallForTests(sponsorRel,CancellationToken.None,null,pub);
            Check(inst3.Starts==1&&fx3.FullRangeCalls>=1,"HTTP 429 gracefully falls back to single-stream Range resume and completes install");

            // 3b) Hard-quota HTTP 429 (Retry-After: 120) preserves UpdateHttpFailure without falling back to single-stream
            string dir3b=Path.Combine(root,"chunked-429-hard");
            var fx3b=new ChunkedSponsorFixture(zip65,rsa,"2.0.3","\"etag-c3b\""){Return429OnChunk1=true,Return429RetryAfter="120"};
            var inst3b=new Installer();
            var pipe3b=new UpdateDownload(fx3b,inst3b,"2.0.2",installDir,dir3b){SupporterToken=coffeeTok,TransientRetryCount=3,TransientRetryDelayMs=0};
            UpdateHttpFailure hard429=null;
            try{pipe3b.InstallForTests(sponsorRel,CancellationToken.None,null,pub);}catch(UpdateHttpFailure ex){hard429=ex;}
            Check(hard429!=null&&hard429.Status==429&&hard429.RetryAfter=="120"&&fx3b.FullRangeCalls==0&&inst3b.Starts==0,"hard-quota HTTP 429 throws UpdateHttpFailure preserving Retry-After with zero single-stream retry");

            // 3c) Changed ETag on chunk 1 resets .part and falls back to full single-stream transfer
            string dir3c=Path.Combine(root,"chunked-etag-mismatch");
            var fx3c=new ChunkedSponsorFixture(zip65,rsa,"2.0.3","\"etag-c3c\""){Chunk1EtagOverride="\"etag-changed\""};
            var inst3c=new Installer();
            var pipe3c=new UpdateDownload(fx3c,inst3c,"2.0.2",installDir,dir3c){SupporterToken=coffeeTok,TransientRetryCount=2,TransientRetryDelayMs=0};
            pipe3c.InstallForTests(sponsorRel,CancellationToken.None,null,pub);
            Check(inst3c.Starts==1&&fx3c.Chunk1EtagOverride==null&&!File.Exists(Path.Combine(dir3c,"2.0.3",zipName+".part.chunks")),
                "chunk ETag mismatch resets partial file and completes via single-stream download");

            // 4) Single-stream progress-aware retry succeeds across 8 drops when each drop advances >= 128 KB
            byte[] smallZip=LargeZip("2.0.4",2200000);
            var progFx=new ChunkedSponsorFixture(smallZip,rsa,"2.0.4","\"etag-p1\""){ProgressStepBytes=200*1024,FailFirstRangeCount=8};
            var progInst=new Installer();
            var progRel=Release("2.0.4");
            string progDir=Path.Combine(root,"progress-aware-ok");
            var progPipe=new UpdateDownload(progFx,progInst,"2.0.2",installDir,progDir){TransientRetryCount=5,TransientRetryDelayMs=0};
            progPipe.InstallForTests(progRel,CancellationToken.None,null,pub);
            Check(progInst.Starts==1&&progFx.RangeDrops==8,"progress-aware retry survives 8 mid-stream drops (> stall limit 5) when advancing 200KB per attempt");

            // 5) Zero-progress stalls still fail promptly after TransientRetryCount + 1 attempts
            var stallFx=new ChunkedSponsorFixture(smallZip,rsa,"2.0.4","\"etag-s1\""){ProgressStepBytes=0,FailFirstRangeCount=20};
            var stallInst=new Installer();
            var stallPipe=new UpdateDownload(stallFx,stallInst,"2.0.2",installDir,Path.Combine(root,"progress-stall-fail")){TransientRetryCount=3,TransientRetryDelayMs=0};
            Throws<IOException>(()=>stallPipe.InstallForTests(progRel,CancellationToken.None,null,pub),"zero-progress stalls exhaust retry budget promptly");
            Check(stallInst.Starts==0&&stallFx.RangeDrops==4,"zero-progress stalls perform exactly 1 initial + 3 retries");

            // 6) TruncatePartToContiguousPrefix orders .part truncate + .meta write BEFORE deleting .chunks
            string tDir=Path.Combine(root,"truncate-order-tests");
            Directory.CreateDirectory(tDir);
            string tPart=Path.Combine(tDir,"pkg.zip.part");
            string tMeta=tPart+".meta";
            string tChunks=UpdateNetwork.ChunksMetaPath(tPart);
            byte[] tData=new byte[3000];
            for(int i=0;i<tData.Length;i++)tData[i]=(byte)(i&0xff);
            File.WriteAllBytes(tPart,tData);
            File.WriteAllText(tChunks,"{\"schema\":1}");
            UpdateNetwork.TruncatePartToContiguousPrefix(tPart,tMeta,tChunks,"h-tag","\"et-1\"",3000,1000,new HashSet<int>(new[]{0,2}));
            Check(File.Exists(tPart)&&new FileInfo(tPart).Length==1000&&File.Exists(tMeta)&&!File.Exists(tChunks),
                "truncate fallback trims .part to contiguous prefix, writes .meta, and removes .chunks");

            // prefix == 0 clears all three files
            File.WriteAllBytes(tPart,tData);
            File.WriteAllText(tMeta,"meta");
            File.WriteAllText(tChunks,"chunks");
            UpdateNetwork.TruncatePartToContiguousPrefix(tPart,tMeta,tChunks,"h-tag","\"et-1\"",3000,1000,new HashSet<int>(new[]{1}));
            Check(!File.Exists(tPart)&&!File.Exists(tMeta)&&!File.Exists(tChunks),
                "truncate fallback with zero contiguous prefix cleans .part, .meta, and .chunks");

            // locked .part failure cleans .meta and .chunks without leaving stale resumable holes
            File.WriteAllBytes(tPart,tData);
            File.WriteAllText(tMeta,"stale-meta");
            File.WriteAllText(tChunks,"stale-chunks");
            using(var lockFs=new FileStream(tPart,FileMode.Open,FileAccess.Read,FileShare.Read)){
                UpdateNetwork.TruncatePartToContiguousPrefix(tPart,tMeta,tChunks,"h-tag","\"et-1\"",3000,1000,new HashSet<int>(new[]{0}));
            }
            Check(!File.Exists(tMeta)&&!File.Exists(tChunks),
                "truncate fallback removes .meta and .chunks when .part is locked so holey file is never resumed");
        }
        Console.WriteLine("PASS SponsorChunkedAndProgressAwareRetryTests: "+(passed-before)+" checks");
    }
    static byte[] ReadZipManifestBytes(byte[] zipBytes){
        using(var ms=new MemoryStream(zipBytes))
        using(var za=new ZipArchive(ms,ZipArchiveMode.Read)){
            var entry=za.GetEntry("package-manifest.json");
            using(var s=entry.Open())using(var outMs=new MemoryStream()){s.CopyTo(outMs);return outMs.ToArray();}
        }
    }
    static byte[] ZipWithEmbeddedManifestSig(byte[] baseZip,RSACryptoServiceProvider signer){
        byte[] manifestBytes=ReadZipManifestBytes(baseZip);
        byte[] sig=signer.SignData(manifestBytes,CryptoConfig.MapNameToOID("SHA256"));
        using(var ms=new MemoryStream()){
            ms.Write(baseZip,0,baseZip.Length);
            ms.Position=0;
            using(var za=new ZipArchive(ms,ZipArchiveMode.Update,true)){
                var sigEntry=za.CreateEntry("package-manifest.json.sig");
                using(var s=sigEntry.Open())s.Write(sig,0,sig.Length);
            }
            return ms.ToArray();
        }
    }
    static void LocalZipOfflineVerificationAndDialogTests(string root){
        int before=passed;
        using(var primary=new RSACryptoServiceProvider(2048))
        using(var backup=new RSACryptoServiceProvider(2048))
        using(var rogue=new RSACryptoServiceProvider(2048)){
            primary.PersistKeyInCsp=false;backup.PersistKeyInCsp=false;rogue.PersistKeyInCsp=false;
            string pubPrimary=primary.ToXmlString(false);
            string pubBackup=backup.ToXmlString(false);
            string localDir=Path.Combine(root,"local-zip-tests");
            Directory.CreateDirectory(localDir);
            string installDir=Path.Combine(localDir,"installed");
            Directory.CreateDirectory(installDir);

            // 1) Companion SHA256SUMS.txt + SHA256SUMS.txt.sig signed with primary key
            string sumDir=Path.Combine(localDir,"case-sums-primary");
            Directory.CreateDirectory(sumDir);
            byte[] zipBytes=Zip("2.1.0");
            string zipName=UpdateTrust.ZipName("2.1.0");
            string zipPath=Path.Combine(sumDir,zipName);
            File.WriteAllBytes(zipPath,zipBytes);
            string zipHash=UpdatePackageVerifier.HashFile(zipPath);
            byte[] sumsBytes=Encoding.UTF8.GetBytes(zipHash+"  "+zipName+"\n");
            byte[] sumsSig=primary.SignData(sumsBytes,CryptoConfig.MapNameToOID("SHA256"));
            File.WriteAllBytes(Path.Combine(sumDir,"SHA256SUMS.txt"),sumsBytes);
            File.WriteAllBytes(Path.Combine(sumDir,"SHA256SUMS.txt.sig"),sumsSig);
            var inst1=new Installer();
            var pipe1=new UpdateDownload(new Http(),inst1,"2.0.9",installDir,Path.Combine(localDir,"u1"));
            string installedVer=pipe1.InstallLocalZipForTests(zipPath,CancellationToken.None,null,pubPrimary,pubBackup);
            Check(installedVer=="2.1.0"&&inst1.Starts==1&&Directory.Exists(inst1.Package),"local ZIP verified via companion SHA256SUMS.txt + primary key");

            // 2) Companion SHA256SUMS.txt + .sig signed with Wave 1 backup key fallback
            string backupSumDir=Path.Combine(localDir,"case-sums-backup");
            Directory.CreateDirectory(backupSumDir);
            string backupZipPath=Path.Combine(backupSumDir,zipName);
            File.WriteAllBytes(backupZipPath,zipBytes);
            File.WriteAllBytes(Path.Combine(backupSumDir,"SHA256SUMS.txt"),sumsBytes);
            File.WriteAllBytes(Path.Combine(backupSumDir,"SHA256SUMS.txt.sig"),backup.SignData(sumsBytes,CryptoConfig.MapNameToOID("SHA256")));
            var inst2=new Installer();
            var pipe2=new UpdateDownload(new Http(),inst2,"2.0.9",installDir,Path.Combine(localDir,"u2"));
            string installedVerBackup=pipe2.InstallLocalZipForTests(backupZipPath,CancellationToken.None,null,pubPrimary,pubBackup);
            Check(installedVerBackup=="2.1.0"&&inst2.Starts==1,"local ZIP verified via BackupPublicKeyXml fallback");

            // 3) Embedded package-manifest.json.sig inside ZIP (single-file drop from cloud drive)
            string embedDir=Path.Combine(localDir,"case-embedded-sig");
            Directory.CreateDirectory(embedDir);
            string embedZipPath=Path.Combine(embedDir,"downloaded-copy.zip");
            File.WriteAllBytes(embedZipPath,ZipWithEmbeddedManifestSig(zipBytes,backup));
            var inst3=new Installer();
            var pipe3=new UpdateDownload(new Http(),inst3,"2.0.9",installDir,Path.Combine(localDir,"u3"));
            string installedEmbedVer=pipe3.InstallLocalZipForTests(embedZipPath,CancellationToken.None,null,pubPrimary,pubBackup);
            Check(installedEmbedVer=="2.1.0"&&inst3.Starts==1,"single-file local ZIP verified via embedded package-manifest.json.sig + backup key");

            // 4) Companion package-manifest.json.sig beside ZIP
            string siblingDir=Path.Combine(localDir,"case-sibling-manifest");
            Directory.CreateDirectory(siblingDir);
            string siblingZipPath=Path.Combine(siblingDir,zipName);
            File.WriteAllBytes(siblingZipPath,zipBytes);
            byte[] manifestBytes=ReadZipManifestBytes(zipBytes);
            File.WriteAllBytes(Path.Combine(siblingDir,"package-manifest.json.sig"),primary.SignData(manifestBytes,CryptoConfig.MapNameToOID("SHA256")));
            var inst4=new Installer();
            var pipe4=new UpdateDownload(new Http(),inst4,"2.0.9",installDir,Path.Combine(localDir,"u4"));
            Check(pipe4.InstallLocalZipForTests(siblingZipPath,CancellationToken.None,null,pubPrimary,pubBackup)=="2.1.0"&&inst4.Starts==1,"local ZIP verified via sibling package-manifest.json.sig");

            // 5) Rejections: unsigned ZIP, rogue key, tampered ZIP hash, downgrade/same-version, non-zip extension
            string unsignedDir=Path.Combine(localDir,"case-unsigned");
            Directory.CreateDirectory(unsignedDir);
            string unsignedZip=Path.Combine(unsignedDir,zipName);
            File.WriteAllBytes(unsignedZip,zipBytes);
            Reject(()=>pipe1.InstallLocalZipForTests(unsignedZip,CancellationToken.None,null,pubPrimary,pubBackup),"unsigned local ZIP is rejected");

            string rogueDir=Path.Combine(localDir,"case-rogue");
            Directory.CreateDirectory(rogueDir);
            string rogueZip=Path.Combine(rogueDir,zipName);
            File.WriteAllBytes(rogueZip,ZipWithEmbeddedManifestSig(zipBytes,rogue));
            Reject(()=>pipe1.InstallLocalZipForTests(rogueZip,CancellationToken.None,null,pubPrimary,pubBackup),"rogue-signed local ZIP is rejected");

            string downgradePipeDir=Path.Combine(localDir,"u-downgrade");
            var downgradePipe=new UpdateDownload(new Http(),new Installer(),"2.1.0",installDir,downgradePipeDir);
            Reject(()=>downgradePipe.InstallLocalZipForTests(embedZipPath,CancellationToken.None,null,pubPrimary,pubBackup),"same-version or downgrade local ZIP is refused");
            Reject(()=>pipe1.InstallLocalZipForTests(Path.Combine(sumDir,"SHA256SUMS.txt"),CancellationToken.None,null,pubPrimary,pubBackup),"non-.zip local file is refused");

            // 6) UpdateDialog UI checks: preserve-assets reassurance, local zip drop/select hook, Coffee upgrade hook for free/low tier
            var cloudRel=new UpdateRelease {Tag="v2.1.0",Body="Update notes",CloudMirrorOnly=true,SponsorDirectAvailable=true};
            using(var dlg=new UpdateDialog(cloudRel,true,false,null,null,null,null,false,null,true)){
                var preserveLbl=dlg.Controls.Find("UpdatePreserveAssetsLabel",true).SingleOrDefault() as Label;
                var pickBtn=dlg.Controls.Find("PickLocalZipButton",true).SingleOrDefault() as Button;
                var hookBtn=dlg.Controls.Find("CoffeeUpgradeHookButton",true).SingleOrDefault() as Button;
                Check(preserveLbl!=null&&preserveLbl.Text.Contains("自动保留全部自定义设备真机图")&&preserveLbl.Text.Contains("支持者勋章"),"UpdateDialog shows preserve-assets reassurance copy");
                Check(pickBtn!=null&&dlg.AllowDrop,"UpdateDialog enables drag-and-drop and local .zip picker button");
                Check(dlg.HasCoffeeUpgradeHook&&hookBtn!=null&&hookBtn.Text.Contains("咖啡支持者"),"free/cloud mode displays Coffee supporter direct-update upgrade hook");
                int supportClicks=0;string droppedPath=null;
                dlg.SupportRequested+=delegate{supportClicks++;};
                dlg.LocalZipRequested+=delegate(string p){droppedPath=p;};
                dlg.Opacity=0;dlg.ShowInTaskbar=false;dlg.Show();Application.DoEvents();
                hookBtn.PerformClick();Application.DoEvents();
                Check(supportClicks==1,"clicking Coffee upgrade hook opens support page callback");
                dlg.SubmitLocalZipPath(@"D:\fake\not-a-zip.exe");
                Check(droppedPath==null,"non-.zip drop is rejected before triggering verification");
                dlg.SubmitLocalZipPath(embedZipPath);
                Check(droppedPath==embedZipPath,"valid .zip path fires LocalZipRequested");
                dlg.Close();
            }
            foreach(string tier in new[]{"supporter","coffee","founder"}){
                bool owns=tier!="supporter";
                using(var dlg=new UpdateDialog(cloudRel,true,false,null,null,null,null,false,null,true,null,new SupporterBadgeInfo("Tester","star",tier,"",""))){
                    Check(dlg.HasCoffeeUpgradeHook==!owns&&(dlg.Controls.Find("CoffeeUpgradeHookButton",true).Length==0)==owns,tier+" sees the direct-update upgrade hook only when direct updates are not owned yet");
                    var status=(Label)dlg.Controls.Find("UpdateStatus",true).Single();
                    dlg.Opacity=0;dlg.ShowInTaskbar=false;dlg.Show();Application.DoEvents();
                    Check(status.Text.Contains("MyFinder Device Battery.exe")&&!status.Text.Contains("启动.bat")&&!status.AutoEllipsis,"cloud mirror status names the current launcher and never truncates");
                    var flags=TextFormatFlags.WordBreak|TextFormatFlags.TextBoxControl|TextFormatFlags.NoPrefix;
                    int needed=TextRenderer.MeasureText(status.Text,status.Font,new System.Drawing.Size(status.ClientSize.Width,Int32.MaxValue),flags).Height;
                    Check(needed>status.Font.Height*3/2&&status.ClientSize.Height>=needed-2,"wrapped status text fits its card (needs "+needed+", has "+status.ClientSize.Height+")");
                    int wrapped=status.Height;
                    dlg.StatusNotice("短提示");Application.DoEvents();
                    Check(status.Height<wrapped,"status card shrinks back for a one-line message");
                    dlg.Close();
                }
            }
        }
        Console.WriteLine("PASS LocalZipOfflineVerificationAndDialogTests: "+(passed-before)+" checks");
    }
    static void UpdateHealthAndPortableGuideTests(string root){
        int before=passed;
        string dataDir=Path.Combine(root,"health-guide-data");
        Directory.CreateDirectory(dataDir);
        string exePath=Path.Combine(root,"portable-app","outputs","AtkMouseBattery.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exePath));
        Directory.CreateDirectory(Path.Combine(root,"portable-app","scripts"));
        File.WriteAllText(exePath,"stub");
        File.WriteAllText(Path.Combine(root,"portable-app","scripts","Install-Startup.ps1"),"# stub");
        File.WriteAllText(Path.Combine(root,"portable-app","package-manifest.json"),"{}");

        // 1) UpdateHealthHandshake: 0 online devices still validates when uiLoopAlive && engineReady
        Check(UpdateHealthHandshake.WriteConfirmed(dataDir,4242,exePath,"2.1.0",true,true,0,"tok-abc"),"UpdateHealthHandshake writes confirmation with 0 online devices");
        var rec=UpdateHealthHandshake.TryRead(dataDir);
        Check(UpdateHealthHandshake.IsValid(rec,exePath,"2.1.0",4242,"tok-abc"),"UpdateHealthHandshake validates matching PID, version, path, token and 0 devices");
        Check(!String.IsNullOrWhiteSpace(rec.ProcessStartTimeUtc),"UpdateHealthHandshake includes processStartTimeUtc by default");
        Check(UpdateHealthHandshake.WriteConfirmed(dataDir,4242,exePath,"2.1.0",true,true,0,"tok-legacy",false),"UpdateHealthHandshake writes legacy updater confirmation without processStartTimeUtc");
        var recLegacy=UpdateHealthHandshake.TryRead(dataDir);
        Check(recLegacy.ProcessStartTimeUtc==null&&UpdateHealthHandshake.IsValid(recLegacy,exePath,"2.1.0",4242,"tok-legacy"),"UpdateHealthHandshake omits processStartTimeUtc for legacy updaters while keeping token/pid/version checks");
        Check(!UpdateHealthHandshake.IsValid(rec,exePath,"2.0.9",4242,"tok-abc"),"UpdateHealthHandshake rejects mismatched version");
        Check(!UpdateHealthHandshake.IsValid(rec,exePath,"2.1.0",9999,"tok-abc"),"UpdateHealthHandshake rejects mismatched PID");
        Check(!UpdateHealthHandshake.IsValid(rec,exePath,"2.1.0",4242,"tok-other"),"UpdateHealthHandshake rejects mismatched bootToken");
        Check(!UpdateHealthHandshake.WriteConfirmed(dataDir,4242,exePath,"2.1.0",true,false,1,"tok-abc"),"UpdateHealthHandshake refuses writing when engineReady is false");

        // 2) PortableInstallGuide: records first live battery reading once, does not trigger in temp or installed dirs
        Check(!PortableInstallGuide.IsPromptReady(exePath,dataDir),"portable pin prompt is hidden before first live battery reading");
        Check(PortableInstallGuide.RecordFirstLiveReadingIfEligible(exePath,dataDir,DateTime.UtcNow),"records first live reading in ordinary portable directory");
        Check(!PortableInstallGuide.RecordFirstLiveReadingIfEligible(exePath,dataDir,DateTime.UtcNow),"first live reading record is idempotent");
        Check(PortableInstallGuide.IsPromptReady(exePath,dataDir),"portable pin prompt becomes ready after first live battery reading");
        PortableInstallGuide.MarkDismissed(dataDir);
        Check(!PortableInstallGuide.IsPromptReady(exePath,dataDir),"dismissing portable pin prompt suppresses further prompting");

        string transientExe=Path.Combine(Path.GetTempPath(),"7zO123456","outputs","AtkMouseBattery.exe");
        Check(!PortableInstallGuide.IsEligiblePortableDirectory(transientExe,dataDir),"transient archive preview directory is never eligible for portable pin prompt");
        Console.WriteLine("PASS UpdateHealthAndPortableGuideTests: "+(passed-before)+" checks");
    }
    sealed class BlockingWatchdogStream:Stream {
        readonly byte[] data;
        readonly int chunkBytes;
        readonly int delayMs;
        readonly int stallAtByte;
        readonly CancellationToken token;
        int pos;
        internal BlockingWatchdogStream(byte[] data,int chunkBytes,int delayMs,int stallAtByte,CancellationToken token){
            this.data=data;this.chunkBytes=Math.Max(1,chunkBytes);this.delayMs=delayMs;this.stallAtByte=stallAtByte;this.token=token;
        }
        public override bool CanRead{get{return true;}}
        public override bool CanSeek{get{return false;}}
        public override bool CanWrite{get{return false;}}
        public override long Length{get{return data.Length;}}
        public override long Position{get{return pos;}set{throw new NotSupportedException();}}
        public override void Flush(){}
        public override long Seek(long o,SeekOrigin s){throw new NotSupportedException();}
        public override void SetLength(long v){throw new NotSupportedException();}
        public override void Write(byte[] b,int o,int c){throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count){
            token.ThrowIfCancellationRequested();
            if(pos>=data.Length)return 0;
            if(stallAtByte>=0&&pos>=stallAtByte){
                if(token.WaitHandle.WaitOne(5000))throw new WebException("simulated abort",WebExceptionStatus.RequestCanceled);
                return 0;
            }
            if(delayMs>0&&token.WaitHandle.WaitOne(delayMs))throw new WebException("simulated abort",WebExceptionStatus.RequestCanceled);
            int take=Math.Min(Math.Min(count,chunkBytes),data.Length-pos);
            Buffer.BlockCopy(data,pos,buffer,offset,take);
            pos+=take;
            return take;
        }
    }
    sealed class OrbitFixture:IChunkedUpdateTransport {
        readonly byte[] zip,sums,sig;
        readonly string etag;
        readonly object gate=new object();
        internal int StallChunk1Count;
        internal int LowSpeedFirstRangeCount;
        internal int DelayFirstAttemptChunk2Ms;
        internal int Chunk2Calls;
        internal bool Chunk2HedgedUsedDisableKeepAlive;
        internal bool SecondAttemptCancelled;
        internal bool Return429OnHedgeProbe;
        internal int SingleChunk2Calls;
        internal bool HtmlFake206OnChunk0;
        internal bool HtmlFake200SingleStream;
        internal bool OneByteReads;
        internal int MaxChunkStreamReads;
        internal int ActiveCalls;
        internal int MaxActiveCalls;
        internal int RangeCalls;
        internal int BoundedCalls;
        internal OrbitFixture(byte[] zip,RSACryptoServiceProvider key,string version,string etag){
            this.zip=zip;this.etag=etag;
            string zipName=UpdateTrust.ZipName(version);
            sums=Encoding.UTF8.GetBytes(Hash(zip)+"  "+zipName+"\r\n");
            sig=key.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
        }
        public UpdateResponse Get(Uri uri,CancellationToken token){return Get(uri,null,false,null,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,CancellationToken token){return Get(uri,ifNoneMatch,acceptCompressed,null,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,string supporterToken,CancellationToken token){
            string path=uri.AbsolutePath;
            if(path.EndsWith("/SHA256SUMS.txt",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sums),sums.Length,null,null);
            if(path.EndsWith("/SHA256SUMS.txt.sig",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sig),sig.Length,null,null);
            return ServeSingle(0,token);
        }
        public UpdateResponse GetRange(Uri uri,long rangeFrom,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){
            string path=uri.AbsolutePath;
            if(path.EndsWith("/SHA256SUMS.txt",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sums),sums.Length,null,null);
            if(path.EndsWith("/SHA256SUMS.txt.sig",StringComparison.Ordinal))return new UpdateResponse(200,new MemoryStream(sig),sig.Length,null,null);
            return ServeSingle(rangeFrom,token);
        }
        UpdateResponse ServeSingle(long offset,CancellationToken token){
            int call;
            lock(gate){RangeCalls++;call=RangeCalls;}
            if(HtmlFake200SingleStream){
                byte[] html=Encoding.UTF8.GetBytes("<html>blocked</html>");
                Stream hs=OneByteReads?(Stream)new BlockingWatchdogStream(html,1,0,-1,token):new MemoryStream(html);
                return new UpdateResponse(200,hs,html.Length,null,null,null,null,etag,null);
            }
            if(LowSpeedFirstRangeCount>0&&call<=LowSpeedFirstRangeCount){
                // Dribbles tiny 1-byte chunks slowly so watchdog triggers SUSTAINED_LOW_SPEED without RequestCanceled hitting transient filter
                Stream low=new BlockingWatchdogStream(zip,1,80,-1,token);
                return new UpdateResponse(200,low,zip.Length,null,null,null,null,etag,null);
            }
            int s=(int)Math.Max(0,Math.Min(zip.Length,offset));
            int len=zip.Length-s;
            byte[] slice=new byte[len];
            Buffer.BlockCopy(zip,s,slice,0,len);
            Stream body=new MemoryStream(slice);
            if(s>0)return new UpdateResponse(206,body,len,null,null,null,null,etag,"bytes "+s+"-"+(zip.Length-1)+"/"+zip.Length);
            return new UpdateResponse(200,body,zip.Length,null,null,null,null,etag,null);
        }
        public UpdateResponse GetBoundedRange(Uri uri,long rangeStart,long rangeEnd,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){
            int cur=Interlocked.Increment(ref ActiveCalls);
            try{
                int s=(int)rangeStart;
                int e=(int)Math.Min(zip.Length-1,rangeEnd);
                int len=e-s+1;
                byte[] slice=new byte[len];
                Buffer.BlockCopy(zip,s,slice,0,len);
                bool stall=false;
                int delaySlowChunk=0;
                bool trackSlowCancel=false;
                bool fakeHtml=false;
                bool ret429=false;
                lock(gate){
                    if(cur>MaxActiveCalls)MaxActiveCalls=cur;
                    BoundedCalls++;
                    if(HtmlFake206OnChunk0&&rangeStart==0){fakeHtml=true;}
                    if(StallChunk1Count>0&&rangeStart==UpdateNetwork.SponsorChunkSize){
                        StallChunk1Count--;stall=true;
                    }
                    if(DelayFirstAttemptChunk2Ms>0&&rangeStart==UpdateNetwork.SponsorChunkSize*2){
                        Chunk2Calls++;
                        if(Chunk2Calls==1){delaySlowChunk=DelayFirstAttemptChunk2Ms;trackSlowCancel=true;}
                        else if(disableKeepAlive){Chunk2HedgedUsedDisableKeepAlive=true;}
                    }
                    if(Return429OnHedgeProbe&&rangeStart==UpdateNetwork.SponsorChunkSize*2){
                        SingleChunk2Calls++;
                        if(SingleChunk2Calls==1){ret429=true;Return429OnHedgeProbe=false;}
                    }
                }
                if(ret429)return new UpdateResponse(429,new MemoryStream(new byte[0]),0,null,"1");
                if(fakeHtml){
                    byte[] html=Encoding.UTF8.GetBytes("<html>fake 206</html>");
                    Stream hs=OneByteReads?(Stream)new BlockingWatchdogStream(html,1,0,-1,token):new MemoryStream(html);
                    return new UpdateResponse(206,hs,html.Length,null,null,null,null,etag,"bytes 0-"+(html.Length-1)+"/"+zip.Length);
                }
                if(stall){
                    return new UpdateResponse(206,new BlockingWatchdogStream(slice,32768,0,0,token),len,null,null,null,null,etag,"bytes "+s+"-"+e+"/"+zip.Length);
                }
                if(trackSlowCancel){
                    var slow=new BlockingWatchdogStream(slice,32768,delaySlowChunk,-1,token);
                    token.Register(delegate{SecondAttemptCancelled=true;});
                    return new UpdateResponse(206,slow,len,null,null,null,null,etag,"bytes "+s+"-"+e+"/"+zip.Length);
                }
                // Stream in 128KB slices with tiny sleep so 150ms telemetry emits intra-chunk progress
                Stream st=MaxChunkStreamReads>0?(Stream)new BlockingWatchdogStream(slice,MaxChunkStreamReads,15,-1,token):new MemoryStream(slice);
                return new UpdateResponse(206,st,len,null,null,null,null,etag,"bytes "+s+"-"+e+"/"+zip.Length);
            }finally{
                Interlocked.Decrement(ref ActiveCalls);
            }
        }
    }
    static void OrbitP0WatchdogHedgingAndMagicTests(string root){
        int before=passed;
        using(var rsa=new RSACryptoServiceProvider(2048)){
            rsa.PersistKeyInCsp=false;
            string pub=rsa.ToXmlString(false);
            string installDir=Path.Combine(root,"orbit-install");
            Directory.CreateDirectory(installDir);
            string coffeeTok=SignTestSupporterToken(rsa,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"Orbit测试\",\"badge\":\"coffee\",\"tier\":\"coffee\"}");
            byte[] zip65=LargeZip("2.1.1",6500000);
            string zipName=UpdateTrust.ZipName("2.1.1");
            byte[] sums=Encoding.UTF8.GetBytes(Hash(zip65)+"  "+zipName+"\r\n");
            byte[] sumSig=rsa.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
            var sponsorRel=new UpdateRelease {
                Tag="v2.1.1",Prerelease=false,CloudMirrorOnly=true,SponsorDirectAvailable=true,
                CloudMirrors=UpdateCloudMirrors.All,
                Assets=new[]{
                    new UpdateAsset {Name=zipName,Size=zip65.Length,Url=UpdateTrust.SponsorAssetUrl("2.1.1",zipName)},
                    new UpdateAsset {Name="SHA256SUMS.txt",Size=sums.Length,Url=UpdateTrust.SponsorAssetUrl("2.1.1","SHA256SUMS.txt")},
                    new UpdateAsset {Name="SHA256SUMS.txt.sig",Size=sumSig.Length,Url=UpdateTrust.SponsorAssetUrl("2.1.1","SHA256SUMS.txt.sig")}
                }
            };

            // 1) NO_DATA_TIMEOUT watchdog aborts stalled chunk 1 even when transport throws WebException(RequestCanceled), then retries cleanly
            var stallPolicy=new UpdateWatchdogPolicy {PollIntervalMs=30,NoDataTimeoutMs=180,LowSpeedGraceMs=60000,TailHedgeDelayMs=60000,HedgePollIntervalMs=40,ProgressSampleIntervalMs=40};
            var fxStall=new OrbitFixture(zip65,rsa,"2.1.1","\"etag-o1\""){StallChunk1Count=1};
            var instStall=new Installer();
            var pipeStall=new UpdateDownload(fxStall,instStall,"2.1.0",installDir,Path.Combine(root,"orbit-stall")){SupporterToken=coffeeTok,TransientRetryCount=2,TransientRetryDelayMs=0,WatchdogPolicy=stallPolicy};
            var swStall=Stopwatch.StartNew();
            pipeStall.InstallForTests(sponsorRel,CancellationToken.None,null,pub);
            swStall.Stop();
            Check(instStall.Starts==1&&swStall.ElapsedMilliseconds<4000,"NO_DATA_TIMEOUT watchdog breaks hung chunk quickly ("+swStall.ElapsedMilliseconds+"ms) and completes retry");

            // 2) SUSTAINED_LOW_SPEED watchdog breaks dribbling single-stream zombie connection and resumes to completion
            byte[] smallZip=LargeZip("2.1.2",64000);
            var lowPolicy=new UpdateWatchdogPolicy {PollIntervalMs=30,NoDataTimeoutMs=5000,LowSpeedGraceMs=180,MinAverageBytesPerSec=25600L,ProgressSampleIntervalMs=40};
            var fxLow=new OrbitFixture(smallZip,rsa,"2.1.2","\"etag-o2\""){LowSpeedFirstRangeCount=1};
            var instLow=new Installer();
            var pipeLow=new UpdateDownload(fxLow,instLow,"2.1.0",installDir,Path.Combine(root,"orbit-low")){TransientRetryCount=2,TransientRetryDelayMs=0,WatchdogPolicy=lowPolicy};
            pipeLow.InstallForTests(Release("2.1.2"),CancellationToken.None,null,pub);
            Check(instLow.Starts==1&&fxLow.RangeCalls>=2,"SUSTAINED_LOW_SPEED watchdog aborts dribbling connection and finishes on fresh retry");

            // 3) Tail-chunk hedging races slow chunk 2 with disableKeepAlive=true, cancels loser, keeps SHA-256 intact, and emits strictly monotonic telemetry
            var hedgePolicy=new UpdateWatchdogPolicy {PollIntervalMs=40,NoDataTimeoutMs=10000,LowSpeedGraceMs=60000,TailHedgeDelayMs=160,HedgePollIntervalMs=40,ProgressSampleIntervalMs=40,SpeedWindowMs=1000,SpeedMinSpanMs=50};
            var fxHedge=new OrbitFixture(zip65,rsa,"2.1.1","\"etag-o3\""){DelayFirstAttemptChunk2Ms=400,MaxChunkStreamReads=256*1024};
            var instHedge=new Installer();
            var telSamples=new List<UpdateTransferTelemetry>();
            object telGate=new object();
            var pipeHedge=new UpdateDownload(fxHedge,instHedge,"2.1.0",installDir,Path.Combine(root,"orbit-hedge")){
                SupporterToken=coffeeTok,TransientRetryCount=2,TransientRetryDelayMs=0,WatchdogPolicy=hedgePolicy,
                TelemetryProgress=delegate(UpdateTransferTelemetry t){lock(telGate)telSamples.Add(t);}
            };
            pipeHedge.InstallForTests(sponsorRel,CancellationToken.None,null,pub);
            bool monotonic=true;long prevBytes=-1;bool sawIntraChunk=false;bool sawSpeed=false;
            lock(telGate){
                for(int i=0;i<telSamples.Count;i++){
                    var s=telSamples[i];
                    if(s.Bytes<prevBytes||s.Bytes>zip65.Length)monotonic=false;
                    prevBytes=s.Bytes;
                    if(s.Bytes>0&&s.Bytes<zip65.Length&&s.Bytes%UpdateNetwork.SponsorChunkSize!=0)sawIntraChunk=true;
                    if(s.BytesPerSecond>0)sawSpeed=true;
                }
            }
            Check(instHedge.Starts==1&&fxHedge.Chunk2Calls>=2&&fxHedge.Chunk2HedgedUsedDisableKeepAlive&&fxHedge.SecondAttemptCancelled,
                "tail-chunk hedge starts second disableKeepAlive attempt and cancels slow loser (calls="+fxHedge.Chunk2Calls+", cancelled="+fxHedge.SecondAttemptCancelled+")");
            Check(monotonic&&sawIntraChunk&&sawSpeed&&telSamples.Count>=4,
                "chunked streaming telemetry stays monotonic, updates intra-chunk, and reports smoothed speed (samples="+telSamples.Count+", intra="+sawIntraChunk+", speed="+sawSpeed+")");

            // 4) Short HTTP 429 disables hedging and falls back cleanly without spawning speculative duplicate attempts
            var fx429=new OrbitFixture(zip65,rsa,"2.1.1","\"etag-o4\""){Return429OnHedgeProbe=true};
            var inst429=new Installer();
            var pipe429=new UpdateDownload(fx429,inst429,"2.1.0",installDir,Path.Combine(root,"orbit-429")){SupporterToken=coffeeTok,TransientRetryCount=2,TransientRetryDelayMs=0,WatchdogPolicy=hedgePolicy};
            pipe429.InstallForTests(sponsorRel,CancellationToken.None,null,pub);
            Check(inst429.Starts==1&&fx429.SingleChunk2Calls==1&&fx429.RangeCalls>=1,"HTTP 429 immediately disables hedging and falls back to single-stream resume");

            // 5) Fake HTML 206 (chunk 0) and fake HTML 200 (single-stream), including 1-byte reads, fail immediately on PK magic with zero dirty .part left behind
            string htmlDir1=Path.Combine(root,"orbit-html-chunk0");
            var fxHtml1=new OrbitFixture(zip65,rsa,"2.1.1","\"etag-h1\""){HtmlFake206OnChunk0=true,OneByteReads=true};
            var instHtml1=new Installer();
            var pipeHtml1=new UpdateDownload(fxHtml1,instHtml1,"2.1.0",installDir,htmlDir1){SupporterToken=coffeeTok,TransientRetryCount=3,TransientRetryDelayMs=0,WatchdogPolicy=stallPolicy};
            Throws<InvalidDataException>(()=>pipeHtml1.InstallForTests(sponsorRel,CancellationToken.None,null,pub),"chunk 0 fake HTML 206 (1-byte reads) rejected immediately by PK magic");
            Check(instHtml1.Starts==0&&!File.Exists(Path.Combine(htmlDir1,"2.1.1",zipName+".part")),"chunk 0 PK failure writes no dirty .part file");

            string htmlDir2=Path.Combine(root,"orbit-html-single");
            var fxHtml2=new OrbitFixture(smallZip,rsa,"2.1.2","\"etag-h2\""){HtmlFake200SingleStream=true,OneByteReads=true};
            var instHtml2=new Installer();
            var pipeHtml2=new UpdateDownload(fxHtml2,instHtml2,"2.1.0",installDir,htmlDir2){TransientRetryCount=3,TransientRetryDelayMs=0,WatchdogPolicy=stallPolicy};
            Throws<InvalidDataException>(()=>pipeHtml2.InstallForTests(Release("2.1.2"),CancellationToken.None,null,pub),"single-stream fake HTML 200 (1-byte reads) rejected immediately by PK magic");
            Check(instHtml2.Starts==0&&fxHtml2.RangeCalls==1&&!File.Exists(Path.Combine(htmlDir2,"2.1.2",UpdateTrust.ZipName("2.1.2")+".part")),"single-stream PK failure fails fast without retry or dirty .part");

            // 6) UpdateDialog.Progress preserves 2-arg contract and formats speed + active stream count on 4-arg overload
            using(var dlg=new UpdateDialog(Release("2.1.1"),true)){
                var status=(Label)dlg.Controls.Find("UpdateStatus",true).Single();
                dlg.Downloading();
                dlg.Progress(3355443,13212057);
                Check(status.Text=="已下载 3.2 MB / 12.6 MB（25%）","2-arg Progress format remains exact");
                dlg.Progress(3355443,13212057,4404019L,3);
                Check(status.Text.Contains("3.2 MB / 12.6 MB（25%）")&&status.Text.Contains("3 路")&&status.Text.Contains("4.2 MB/s")&&!status.Text.Contains("通过"),"4-arg Progress shows concurrent streams and MB/s without claiming verification");
                dlg.Progress(13212057,13212057,4404019L,3);
                Check(status.Text=="已下载 12.6 MB / 12.6 MB（100%）"&&!status.Text.Contains("路"),"completed 4-arg Progress omits active stream suffix");
            }
            // 7) UpdateHttp connection limit floor >= 12
            UpdateHttp.ConfigureTls();
            Check(ServicePointManager.DefaultConnectionLimit>=12,"UpdateHttp.ConfigureTls raises DefaultConnectionLimit to >= 12");
        }
        Console.WriteLine("PASS OrbitP0WatchdogHedgingAndMagicTests: "+(passed-before)+" checks");
    }
    sealed class MultiOriginFixture:IChunkedUpdateTransport {
        readonly byte[] zip,sums,sig;
        readonly object gate=new object();
        internal readonly Dictionary<string,string> HostAuthSaw=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string,int> HostZipCalls=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string,string> HostEtags=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> FailTlsHosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> NotFoundHosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> TamperedSumsHosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> Html206Hosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> PoisonChunk2Hosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string,int> HostSumsDelayMs=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string,int> HostP2DelayMs=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        internal string DropChunk1OnceOnHost;
        internal string SlowChunk2FirstOnHost;
        internal int SlowChunk2DelayMs=350;
        internal bool SlowChunk2SawFirst;
        internal bool HedgeUsedDifferentHost;
        internal string Chunk2FirstHost;
        internal bool PoisonStillActive=true;
        internal bool PoisonOnce;
        internal int TotalVerifyPoisonHits;
        internal readonly Dictionary<string,byte[]> CustomUrls=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
        internal MultiOriginFixture(byte[] zip,RSACryptoServiceProvider key,string version){
            this.zip=zip;
            string zipName=UpdateTrust.ZipName(version);
            sums=Encoding.UTF8.GetBytes(Hash(zip)+"  "+zipName+"\r\n");
            sig=key.SignData(sums,CryptoConfig.MapNameToOID("SHA256"));
        }
        void RecordAuth(Uri uri,string tok){
            lock(gate){
                if(!String.IsNullOrEmpty(tok))HostAuthSaw[uri.IdnHost]=tok;
                else if(!HostAuthSaw.ContainsKey(uri.IdnHost))HostAuthSaw[uri.IdnHost]="";
            }
        }
        string EtagFor(string host){
            lock(gate){
                string et;
                if(HostEtags.TryGetValue(host,out et))return et;
                return "\"etag-"+host+"\"";
            }
        }
        public UpdateResponse Get(Uri uri,CancellationToken token){return Get(uri,null,false,null,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,CancellationToken token){return Get(uri,ifNoneMatch,acceptCompressed,null,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,string supporterToken,CancellationToken token){
            RecordAuth(uri,supporterToken);
            string host=uri.IdnHost;
            if(FailTlsHosts.Contains(host))throw new WebException("simulated TLS handshake failure",WebExceptionStatus.SecureChannelFailure);
            byte[] custom;
            lock(gate){if(CustomUrls.TryGetValue(uri.AbsoluteUri,out custom))return new UpdateResponse(200,new MemoryStream(custom),custom.Length,null,null);}
            if(NotFoundHosts.Contains(host))return new UpdateResponse(404,new MemoryStream(new byte[0]),0,null,null);
            int sumsDelay;
            lock(gate){HostSumsDelayMs.TryGetValue(host,out sumsDelay);}
            if(sumsDelay>0&&token.WaitHandle.WaitOne(sumsDelay))throw new OperationCanceledException(token);
            string abs=uri.AbsoluteUri;
            if(abs.EndsWith("/SHA256SUMS.txt",StringComparison.Ordinal)){
                byte[] payload=TamperedSumsHosts.Contains(host)?Encoding.UTF8.GetBytes("deadbeef  wrong.zip\r\n"):sums;
                return new UpdateResponse(200,new MemoryStream(payload),payload.Length,null,null);
            }
            if(abs.EndsWith("/SHA256SUMS.txt.sig",StringComparison.Ordinal)){
                return new UpdateResponse(200,new MemoryStream(sig),sig.Length,null,null);
            }
            return ServeFull(uri,0,token);
        }
        public UpdateResponse GetRange(Uri uri,long rangeFrom,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){
            RecordAuth(uri,supporterToken);
            if(FailTlsHosts.Contains(uri.IdnHost))throw new WebException("simulated TLS handshake failure",WebExceptionStatus.SecureChannelFailure);
            if(NotFoundHosts.Contains(uri.IdnHost))return new UpdateResponse(404,new MemoryStream(new byte[0]),0,null,null);
            return ServeFull(uri,rangeFrom,token);
        }
        UpdateResponse ServeFull(Uri uri,long offset,CancellationToken token){
            int s=(int)Math.Max(0,Math.Min(zip.Length,offset));
            int len=zip.Length-s;
            byte[] slice=new byte[len];
            Buffer.BlockCopy(zip,s,slice,0,len);
            if(s>0)return new UpdateResponse(206,new MemoryStream(slice),len,null,null,null,null,EtagFor(uri.IdnHost),"bytes "+s+"-"+(zip.Length-1)+"/"+zip.Length);
            return new UpdateResponse(200,new MemoryStream(slice),zip.Length,null,null,null,null,EtagFor(uri.IdnHost),null);
        }
        public UpdateResponse GetBoundedRange(Uri uri,long rangeStart,long rangeEnd,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){
            RecordAuth(uri,supporterToken);
            string host=uri.IdnHost;
            if(FailTlsHosts.Contains(host))throw new WebException("simulated TLS handshake failure",WebExceptionStatus.SecureChannelFailure);
            if(NotFoundHosts.Contains(host))return new UpdateResponse(404,new MemoryStream(new byte[0]),0,null,null);
            if(Html206Hosts.Contains(host)){
                byte[] html=Encoding.UTF8.GetBytes("<html>blocked proxy</html>");
                return new UpdateResponse(206,new MemoryStream(html),html.Length,null,null,null,null,EtagFor(host),"bytes 0-"+(html.Length-1)+"/"+zip.Length);
            }
            lock(gate){
                int cnt;HostZipCalls.TryGetValue(host,out cnt);HostZipCalls[host]=cnt+1;
                if(DropChunk1OnceOnHost==host&&rangeStart==UpdateNetwork.SponsorChunkSize){
                    DropChunk1OnceOnHost=null;
                    throw new IOException("simulated transient drop on "+host);
                }
            }
            string expectedHostEtag=EtagFor(host);
            if(ifRange!=null&&!String.Equals(ifRange,expectedHostEtag,StringComparison.Ordinal)){
                // Mimic real CDN mismatching ETag returning 200 instead of 206!
                return ServeFull(uri,0,token);
            }
            int p2Delay;
            lock(gate){HostP2DelayMs.TryGetValue(host,out p2Delay);}
            if(rangeStart==0&&rangeEnd<UpdateNetwork.SponsorChunkSize&&p2Delay>0){
                if(token.WaitHandle.WaitOne(p2Delay))throw new OperationCanceledException(token);
            }
            bool slowThis=false;
            lock(gate){
                if(rangeStart==UpdateNetwork.SponsorChunkSize*2){
                    if(!String.IsNullOrEmpty(SlowChunk2FirstOnHost)&&!SlowChunk2SawFirst&&(SlowChunk2FirstOnHost=="*"||host==SlowChunk2FirstOnHost)){
                        SlowChunk2SawFirst=true;Chunk2FirstHost=host;slowThis=true;
                    }else if(Chunk2FirstHost!=null&&!String.Equals(host,Chunk2FirstHost,StringComparison.Ordinal)){
                        HedgeUsedDifferentHost=true;
                    }
                }
            }
            int s=(int)rangeStart;
            int e=(int)Math.Min(zip.Length-1,rangeEnd);
            int len=e-s+1;
            byte[] slice=new byte[len];
            Buffer.BlockCopy(zip,s,slice,0,len);
            if(PoisonStillActive&&rangeEnd>=UpdateNetwork.SponsorChunkSize-1&&PoisonChunk2Hosts.Contains(host)){
                if(slice.Length>128){slice[128]^=0xFF;lock(gate){TotalVerifyPoisonHits++;if(PoisonOnce)PoisonStillActive=false;}}
            }
            Stream body=slowThis?(Stream)new BlockingWatchdogStream(slice,65536,SlowChunk2DelayMs,-1,token):new MemoryStream(slice);
            return new UpdateResponse(206,body,len,null,null,null,null,expectedHostEtag,"bytes "+s+"-"+e+"/"+zip.Length);
        }
    }
    static void OrbitP1MultiOriginProbingAndFailoverTests(string root){
        int before=passed;
        try{
            using(var rsa=new RSACryptoServiceProvider(2048)){
                rsa.PersistKeyInCsp=false;
                string pub=rsa.ToXmlString(false);
                string installDir=Path.Combine(root,"p1-install");
                Directory.CreateDirectory(installDir);
                string coffeeTok=SignTestSupporterToken(rsa,"{\"v\":1,\"app\":\""+UpdateTrust.AppId+"\",\"nick\":\"P1测试\",\"badge\":\"coffee\",\"tier\":\"coffee\"}");
                byte[] zip65=LargeZip("2.1.5",6500000);
                string zipName=UpdateTrust.ZipName("2.1.5");

                // 1) CheckManifestV2 automatically fails over from fb.ugnas.cc (TLS failure) to myfinder-fb.pages.dev and loads gh_proxies
                string manifestJson="{\"schema\":2,\"app_id\":\""+UpdateTrust.AppId+"\",\"key_id\":\"primary\",\"seq\":99,\"published_at_utc\":\"2026-12-25T00:00:00Z\",\"expires_at_utc\":\"2027-06-25T00:00:00Z\",\"gh_proxies\":[\"https://edgeone.gh-proxy.org/\",\"https://alt-mirror.example.com/\"],\"mirrors\":[{\"id\":\"quark\",\"label\":\"夸克网盘\",\"url\":\"https://pan.quark.cn/s/830cd77d3acc\"}],\"channels\":{\"stable\":{\"version\":\"2.1.5\",\"published_at_utc\":\"2026-12-25T00:00:00Z\",\"sponsor_package\":{\"zip_size\":"+zip65.Length+",\"sums_size\":114,\"sig_size\":256}}}}";
                byte[] mBytes=Encoding.UTF8.GetBytes(manifestJson);
                byte[] mSig=rsa.SignData(mBytes,CryptoConfig.MapNameToOID("SHA256"));
                string envelope="{\"schema\":1,\"manifest_b64\":\""+Convert.ToBase64String(mBytes)+"\",\"sig_b64\":\""+Convert.ToBase64String(mSig)+"\"}";
                var mFx=new MultiOriginFixture(zip65,rsa,"2.1.5");
                mFx.FailTlsHosts.Add("fb.ugnas.cc");
                mFx.CustomUrls[UpdateTrust.MirrorManifestSignedPagesUrl]=Encoding.UTF8.GetBytes(envelope);
                var checker=new UpdateChecker(mFx,Path.Combine(root,"p1-manifest-state.json"),"2.1.0",new DateTime(2026,12,25,1,0,0,DateTimeKind.Utc)){PreferCloudManifest=true,ManifestPublicKeyOverride=pub,UtcNowOverride=new DateTime(2026,12,25,1,5,0,DateTimeKind.Utc)};
                var rel=checker.Check(false,true,new DateTime(2026,12,25,1,5,0,DateTimeKind.Utc));
                Check(rel!=null&&rel.Version=="2.1.5"&&rel.GhProxies!=null&&rel.GhProxies.Length==2&&rel.GhProxies[1]=="https://alt-mirror.example.com/",
                    "CheckManifestV2 fails over from fb.ugnas.cc TLS error to myfinder-fb.pages.dev and loads gh_proxies");
                Reject(()=>UpdateNetwork.ValidateUri(new Uri("https://alt-mirror.example.com/"+UpdateTrust.Repository+"/releases/download/v2.1.5/"+zipName),false),
                    "manifest-signed gh_proxy URL is parsed for compatibility but never an allowed download URL");
                Check(!UpdateNetwork.IsAllowedSponsorEndpoint(new Uri("https://alt-mirror.example.com/"+UpdateTrust.Repository+"/releases/download/v2.1.5/"+zipName),false),
                    "gh_proxy URL is never treated as sponsor endpoint (zero credential leakage)");
                // Invalid gh_proxy entries rejected
                Throws<InvalidDataException>(()=>UpdateManifestV2Validator.ValidateGhProxies(new[]{"http://insecure.example.com/"}),"http gh_proxy rejected");
                Throws<InvalidDataException>(()=>UpdateManifestV2Validator.ValidateGhProxies(new[]{"https://fb.ugnas.cc/"}),"own sponsor host rejected as gh_proxy");
                Throws<InvalidDataException>(()=>UpdateManifestV2Validator.ValidateGhProxies(new[]{"https://127.0.0.1/"}),"IP gh_proxy rejected");
                Throws<InvalidDataException>(()=>UpdateManifestV2Validator.ValidateGhProxies(new[]{"https://proxy.example.com/sub/"}),"subpath gh_proxy rejected");

                // 2) SupporterHttpHelper fails over from fb.ugnas.cc to myfinder-fb.pages.dev on null/502
                var seenUrls=new List<string>();
                SupporterHttpHelper.RetryDelayMs=0;
                System.Net.WebExceptionStatus? st;string et;
                var supResp=SupporterHttpHelper.SendJsonPost(UpdateTrust.SupporterActivateUrl,"{}",2000,1024,"test",delegate(string u,string b){
                    seenUrls.Add(u);
                    if(u.StartsWith("https://fb.ugnas.cc/",StringComparison.OrdinalIgnoreCase))return new SupporterActivationHttpResponse(502,"bad gateway");
                    return new SupporterActivationHttpResponse(200,"{\"ok\":true}");
                },out st,out et);
                Check(supResp!=null&&supResp.StatusCode==200&&seenUrls.Count==2&&seenUrls[1].StartsWith("https://myfinder-fb.pages.dev/",StringComparison.OrdinalIgnoreCase),
                    "SupporterHttpHelper fails over from fb.ugnas.cc (502) to myfinder-fb.pages.dev (200)");

                // 3) Zero-GitHub-assets: the candidate pool is only our own 2 authenticated CF origins,
                //    even when the signed manifest still lists gh_proxies; no GitHub/gh-proxy origin exists.
                var pool=UpdateNetwork.BuildCandidateOrigins("2.1.5",zipName,true);
                Check(pool.Length==2&&pool[0].Id=="cf-main"&&pool[1].Id=="cf-pages","candidate pool is exactly cf-main + cf-pages");
                for(int i=0;i<pool.Length;i++){
                    Check(pool[i].SendSupporterAuth&&!pool[i].IsThirdPartyProxy&&UpdateNetwork.IsAllowedSponsorEndpoint(pool[i].AssetUri,false),"origin is an authenticated own CF sponsor endpoint: "+pool[i].Id);
                    Check(pool[i].AssetUri.IdnHost.IndexOf("github",StringComparison.OrdinalIgnoreCase)<0&&pool[i].AssetUri.IdnHost.IndexOf("gh-proxy",StringComparison.OrdinalIgnoreCase)<0,"origin host is not GitHub/gh-proxy: "+pool[i].AssetUri.IdnHost);
                }
                Check(UpdateNetwork.BuildCandidateOrigins("2.1.5",zipName,false).Length==0,"non-sponsor release gets no chunked-engine origins at all");
                Check(UpdateTrust.DefaultGhProxyPrefixes.Length==0,"no built-in public gh-proxy prefixes remain");
                Reject(()=>UpdateNetwork.ValidateUri(new Uri("https://gh-proxy.org/"+UpdateTrust.Repository+"/releases/download/v2.1.5/"+zipName),false),"gh-proxy asset URL is not an allowed update URL");

                // 4) Two-phase probing eliminates a TLS-failed origin and keeps the healthy CF Pages origin
                var pFx=new MultiOriginFixture(zip65,rsa,"2.1.5");
                pFx.FailTlsHosts.Add("fb.ugnas.cc");
                pFx.HostSumsDelayMs["myfinder-fb.pages.dev"]=1;
                pFx.HostP2DelayMs["myfinder-fb.pages.dev"]=20;
                var probePolicy=new UpdateWatchdogPolicy{ProbePhase1RouteTimeoutMs=1500,ProbePhase1TotalTimeoutMs=2500,ProbePhase2RouteTimeoutMs=1500,ProbePhase2TotalTimeoutMs=2500,ProbeMinElapsedMs=15};
                var probed=UpdateMultiOriginProber.Probe(pFx,pool,zipName,pub,coffeeTok,zip65.Length,probePolicy,CancellationToken.None);
                Check(probed!=null&&probed.RankedRoutes.Length==1&&probed.RankedRoutes[0].Id=="cf-pages","probe drops TLS-failed cf-main and keeps cf-pages (got "+(probed==null?0:probed.RankedRoutes.Length)+")");
                Check(!String.IsNullOrEmpty(pFx.HostAuthSaw["myfinder-fb.pages.dev"]),"own CF Pages origin received supporter token");
                foreach(string zHost in pFx.HostAuthSaw.Keys)Check(zHost=="fb.ugnas.cc"||zHost=="myfinder-fb.pages.dev","probe contacted only own CF hosts: "+zHost);

                // 5) Multi-origin chunked download across both CF origins handles distinct ETags, transient chunk drop and tail hedging
                var cFx=new MultiOriginFixture(zip65,rsa,"2.1.5");
                cFx.HostEtags["fb.ugnas.cc"]="\"etag-cf-main\"";
                cFx.HostEtags["myfinder-fb.pages.dev"]="\"etag-cf\"";
                cFx.DropChunk1OnceOnHost="myfinder-fb.pages.dev";
                cFx.SlowChunk2FirstOnHost="*";
                cFx.SlowChunk2DelayMs=1500;
                var multiRoutes=new[]{
                    new UpdateOriginRoute("cf-main",new Uri(UpdateTrust.SponsorAssetUrl("2.1.5",zipName)),new Uri(UpdateTrust.SponsorAssetUrl("2.1.5","SHA256SUMS.txt")),new Uri(UpdateTrust.SponsorAssetUrl("2.1.5","SHA256SUMS.txt.sig")),true,false){SupportsRange=true,TotalSize=zip65.Length,ETag="\"etag-cf-main\"",LatencyMs=12,MeasuredBytesPerSec=4000000},
                    new UpdateOriginRoute("cf-pages",new Uri(UpdateTrust.SponsorAssetPagesUrl("2.1.5",zipName)),new Uri(UpdateTrust.SponsorAssetPagesUrl("2.1.5","SHA256SUMS.txt")),new Uri(UpdateTrust.SponsorAssetPagesUrl("2.1.5","SHA256SUMS.txt.sig")),true,false){SupportsRange=true,TotalSize=zip65.Length,ETag="\"etag-cf\"",LatencyMs=10,MeasuredBytesPerSec=5000000}
                };
                string mDir=Path.Combine(root,"p1-multi-chunk");Directory.CreateDirectory(mDir);
                string mPart=Path.Combine(mDir,zipName+".part");
                // Two CF origins only: the hedge delay must outlast the (min 500 ms) drop cooldown so the hedge has a healthy peer.
                var hedgePol=new UpdateWatchdogPolicy{PollIntervalMs=40,NoDataTimeoutMs=5000,LowSpeedGraceMs=60000,TailHedgeDelayMs=700,HedgePollIntervalMs=30,RouteCooldownMs=60,ProgressSampleIntervalMs=40};
                bool mOk=UpdateNetwork.DownloadChunkedMultiOrigin(cFx,multiRoutes,mPart,mPart+".meta",Hash(zip65).Substring(0,16),UpdateTrust.MaxDownloadBytes,CancellationToken.None,null,coffeeTok,3,0,hedgePol,null);
                Check(mOk&&Hash(File.ReadAllBytes(mPart))==Hash(zip65),"multi-origin chunked download with distinct ETags produces exact SHA-256");
                Check(cFx.HedgeUsedDifferentHost,"tail-chunk hedge raced on a different healthy origin");
                Check(cFx.HostZipCalls.Count>=2,"multiple origins contributed chunks concurrently");

                // 6) A poisoned chunk from one CF origin triggers SHA-256 failure, wipes .part, and self-heals via a clean full retry
                var poisonFx=new MultiOriginFixture(zip65,rsa,"2.1.5");
                poisonFx.PoisonChunk2Hosts.Add("fb.ugnas.cc");
                poisonFx.PoisonOnce=true;
                poisonFx.HostSumsDelayMs["fb.ugnas.cc"]=1;poisonFx.HostP2DelayMs["fb.ugnas.cc"]=5;
                poisonFx.HostSumsDelayMs["myfinder-fb.pages.dev"]=20;poisonFx.HostP2DelayMs["myfinder-fb.pages.dev"]=50;
                var poisonInst=new Installer();
                var poisonPipe=new UpdateDownload(poisonFx,poisonInst,"2.1.0",installDir,Path.Combine(root,"p1-poison")){
                    SupporterToken=coffeeTok,TransientRetryCount=2,TransientRetryDelayMs=0,EnableMultiOrigin=true,WatchdogPolicy=probePolicy
                };
                var poisonRel=new UpdateRelease{
                    Tag="v2.1.5",Prerelease=false,CloudMirrorOnly=true,SponsorDirectAvailable=true,CloudMirrors=UpdateCloudMirrors.All,
                    Assets=new[]{
                        new UpdateAsset{Name=zipName,Size=zip65.Length,Url=UpdateTrust.SponsorAssetUrl("2.1.5",zipName)},
                        new UpdateAsset{Name="SHA256SUMS.txt",Size=114,Url=UpdateTrust.SponsorAssetUrl("2.1.5","SHA256SUMS.txt")},
                        new UpdateAsset{Name="SHA256SUMS.txt.sig",Size=256,Url=UpdateTrust.SponsorAssetUrl("2.1.5","SHA256SUMS.txt.sig")}
                    }
                };
                poisonPipe.InstallForTests(poisonRel,CancellationToken.None,null,pub);
                Check(poisonInst.Starts==1&&poisonFx.TotalVerifyPoisonHits>=1,"poisoned CF chunk is caught by SHA-256 and self-heals via clean retry (hits="+poisonFx.TotalVerifyPoisonHits+")");
            }
        }finally{
        }
        Console.WriteLine("PASS OrbitP1MultiOriginProbingAndFailoverTests: "+(passed-before)+" checks");
    }

    static void TargetDirectoryAntiDowngradeTests(string root){
        int before=passed;
        using(var rsa=new RSACryptoServiceProvider(2048)){
            rsa.PersistKeyInCsp=false;
            string pub=rsa.ToXmlString(false);
            string baseDir=Path.Combine(root,"target-anti-downgrade");
            Directory.CreateDirectory(baseDir);

            // Flat target directory holding 2.4.6
            string flatTarget=Path.Combine(baseDir,"flat-246");
            Directory.CreateDirectory(flatTarget);
            File.WriteAllText(Path.Combine(flatTarget,"release.json"),"{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\"2.4.6\"}");
            UpdateVersion parsed;
            Check(UpdateDownload.TryReadTargetDirectoryVersion(flatTarget,out parsed)&&parsed.ToString()=="2.4.6","reads flat release.json version");

            // Slot target directory holding 2.4.6
            string slotTarget=Path.Combine(baseDir,"slot-246");
            Directory.CreateDirectory(Path.Combine(slotTarget,"app-2.4.6"));
            File.WriteAllText(Path.Combine(slotTarget,"current.json"),"{\"schema\":1,\"activeSlot\":\"app-2.4.6\"}");
            File.WriteAllText(Path.Combine(slotTarget,"app-2.4.6","release.json"),"{\"schema\":1,\"appId\":\"myfinder-device-battery\",\"version\":\"2.4.6\"}");
            Check(UpdateDownload.TryReadTargetDirectoryVersion(slotTarget,out parsed)&&parsed.ToString()=="2.4.6","reads slot activeSlot release.json version");

            // Older portable host (2.2.0) trying to install 2.4.5 into flat 2.4.6 dir must refuse before network/helper
            var instFlat=new Installer();
            var pipeFlat=new UpdateDownload(new Http(),instFlat,"2.2.0",flatTarget,Path.Combine(baseDir,"u-flat")){AllowPortableInstall=true};
            InvalidDataException flatEx=null;
            try{pipeFlat.InstallForTests(Release("2.4.5"),CancellationToken.None,null,pub);}catch(InvalidDataException ex){flatEx=ex;}
            Check(flatEx!=null&&flatEx.Message.StartsWith("Target update downgrade refused:",StringComparison.Ordinal)&&instFlat.Starts==0,"refuses 2.4.5 over flat 2.4.6 target");

            // Older portable host (2.2.0) trying to install 2.4.5 into slot 2.4.6 dir must refuse
            var instSlot=new Installer();
            var pipeSlot=new UpdateDownload(new Http(),instSlot,"2.2.0",slotTarget,Path.Combine(baseDir,"u-slot")){AllowPortableInstall=true};
            InvalidDataException slotEx=null;
            try{pipeSlot.InstallForTests(Release("2.4.5"),CancellationToken.None,null,pub);}catch(InvalidDataException ex){slotEx=ex;}
            Check(slotEx!=null&&slotEx.Message.StartsWith("Target update downgrade refused:",StringComparison.Ordinal)&&instSlot.Starts==0,"refuses 2.4.5 over slot 2.4.6 target");

            // Local signed ZIP 2.4.5 targeting flat 2.4.6 dir must refuse
            string localDir=Path.Combine(baseDir,"local-zip");
            Directory.CreateDirectory(localDir);
            string zip245Path=Path.Combine(localDir,UpdateTrust.ZipName("2.4.5"));
            File.WriteAllBytes(zip245Path,ZipWithEmbeddedManifestSig(Zip("2.4.5"),rsa));
            var instLocal=new Installer();
            var pipeLocal=new UpdateDownload(new Http(),instLocal,"2.2.0",flatTarget,Path.Combine(baseDir,"u-local")){AllowPortableInstall=true};
            InvalidDataException localEx=null;
            try{pipeLocal.InstallLocalZipForTests(zip245Path,CancellationToken.None,null,pub);}catch(InvalidDataException ex){localEx=ex;}
            Check(localEx!=null&&localEx.Message.StartsWith("Target update downgrade refused:",StringComparison.Ordinal)&&instLocal.Starts==0,"refuses local signed 2.4.5 ZIP over 2.4.6 target");

            // Higher version 2.4.7 over 2.4.6 target still succeeds
            byte[] zip247=Zip("2.4.7");
            var http247=new Http();
            Signed(http247,rsa,zip247,"2.4.7");
            var inst247=new Installer();
            var pipe247=new UpdateDownload(http247,inst247,"2.2.0",flatTarget,Path.Combine(baseDir,"u-247")){AllowPortableInstall=true};
            pipe247.InstallForTests(Release("2.4.7"),CancellationToken.None,null,pub);
            Check(inst247.Starts==1,"allows upgrading 2.4.7 over 2.4.6 target");
        }
        Console.WriteLine("PASS TargetDirectoryAntiDowngradeTests: "+(passed-before)+" checks");
    }
}
