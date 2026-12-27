using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

internal static class DevicePackTests {
    static int checks;static readonly DateTime Now=new DateTime(2026,11,4,10,0,0,DateTimeKind.Utc);
    static void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);checks++;}
    static void Reject(Action action,string name){bool rejected=false;try{action();}catch(Exception){rejected=true;}Check(rejected,name);}
    static byte[] Bytes(string text){return Encoding.UTF8.GetBytes(text);}
    static string Pack(long version,string key="test"){return "{\"format\":\"myfinder-device-pack\",\"loader\":1,\"packVersion\":"+version+",\"keyId\":\""+key+"\",\"createdAt\":\"2026-11-04T10:00:00Z\",\"entries\":[],\"disabled\":[]}";}
    static byte[] Sign(byte[] raw,RSACryptoServiceProvider key){return Bytes(Convert.ToBase64String(key.SignData(DevicePackTrust.SignedBytes(raw),CryptoConfig.MapNameToOID("SHA256")))+"\n");}
    static string Pointer(long version,byte[] raw,string hash=null){return "{\"format\":\"myfinder-device-pack-pointer\",\"loader\":1,\"packVersion\":"+version+",\"file\":\"device-pack-v1-"+version+".json\",\"sha256\":\""+(hash??DevicePackTrust.Hash(raw))+"\",\"size\":"+raw.Length+"}";}
    sealed class Http:IUpdateTransport {
        internal readonly Dictionary<string,Queue<Func<CancellationToken,UpdateResponse>>> Replies=new Dictionary<string,Queue<Func<CancellationToken,UpdateResponse>>>();
        internal readonly List<Uri> Requests=new List<Uri>();
        internal void Add(string url,byte[] body,int status=200,string location=null,long length=-2){Add(url,delegate(CancellationToken token){return new UpdateResponse(status,new MemoryStream(body),length==-2?body.Length:length,location,null);});}
        internal void Add(string url,Func<CancellationToken,UpdateResponse> reply){Queue<Func<CancellationToken,UpdateResponse>> queue;if(!Replies.TryGetValue(url,out queue)){queue=new Queue<Func<CancellationToken,UpdateResponse>>();Replies.Add(url,queue);}queue.Enqueue(reply);}
        public UpdateResponse Get(Uri uri,CancellationToken token){Requests.Add(uri);Queue<Func<CancellationToken,UpdateResponse>> queue;if(!Replies.TryGetValue(uri.AbsoluteUri,out queue)||queue.Count==0)throw new IOException("fixture_no_response");return queue.Dequeue()(token);}
    }
    sealed class Activation {
        internal int Trials,Commits;internal bool Fail,Timeout;internal Action BeforeCommit;
        internal bool Run(string path,long version,Func<string> commit,CancellationToken token){Trials++;Check(File.Exists(path)&&File.Exists(path+".sig"),"trial sees staged signed pair");if(Timeout)throw new TimeoutException("pack_trial_timeout");if(Fail)return false;if(BeforeCommit!=null)BeforeCommit();string current=commit();Commits++;Check(current.Contains(Path.DirectorySeparatorChar+"current"+Path.DirectorySeparatorChar)&&File.Exists(current+".sig"),"commit publishes signed current pair");return true;}
    }
    static void Feed(Http http,RSACryptoServiceProvider key,long version,string source=DevicePackTrust.CloudflareMirror,byte[] raw=null,byte[] sig=null,string hash=null){
        raw=raw??Bytes(Pack(version));string name="device-pack-v1-"+version+".json";
        http.Add(source+DevicePackTrust.PointerName,Bytes(Pointer(version,raw,hash)));http.Add(source+name,raw);http.Add(source+name+".sig",sig??Sign(raw,key));
    }
    static DevicePackManager Manager(string root,Http http,Activation activation,IDictionary<string,string> keys){return DevicePackManager.ForTests(root,http,activation.Run,Now,keys);}
    static void BothPointers(Http http,long version,byte[] raw){foreach(string source in DevicePackTrust.Sources)http.Add(source+DevicePackTrust.PointerName,Bytes(Pointer(version,raw)));}
    [DataContract] sealed class Corpus {[DataMember(Name="cases")] public Case[] Cases {get;set;}}
    [DataContract] sealed class Case {[DataMember(Name="name")] public string Name {get;set;}[DataMember(Name="json")] public string Json {get;set;}[DataMember(Name="loaded")] public bool Loaded {get;set;}}
    static void Contract(string source){
        var corpus=UpdateJson.Read<Corpus>(File.ReadAllBytes(Path.Combine(source,"tests","fixtures","device-pack-contract.json")));
        foreach(var item in corpus.Cases){bool valid;try{DevicePackValidation.Validate(Bytes(item.Json));valid=true;}catch(Exception){valid=false;}Check(valid==item.Loaded,"shared schema "+item.Name);}
        using(var schema=Assembly.GetExecutingAssembly().GetManifestResourceStream("DevicePackSchema"))using(var memory=new MemoryStream()){schema.CopyTo(memory);Check(DevicePackTrust.Hash(memory.ToArray())==DevicePackTrust.Hash(File.ReadAllBytes(Path.Combine(source,"engine","device_pack_schema.json"))),"embedded schema is the engine schema");}
        Reject(()=>DevicePackValidation.Validate(new byte[]{0xC0,0xAF}),"invalid UTF-8");Reject(()=>DevicePackValidation.Validate(new byte[262145]),"oversize pack");
        var data=Bytes(Pack(1));string pointer=Pointer(1,data);
        foreach(string bad in new[]{pointer.Replace("\"loader\":1","\"loader\":2"),pointer.Replace("\"loader\":1","\"loader\":1,\"loader\":1"),pointer.Replace("\"size\":"+data.Length,"\"size\":262145"),pointer.Replace("device-pack-v1-1.json","../escape.json"),pointer.Replace("\"format\":","\"other\":0,\"format\":"),pointer.Replace("\"loader\":1","\"loader\":1.0")})Reject(()=>DevicePackPointer.Parse(Bytes(bad)),"strict pointer fields and types");
        Check(UpdateCatalog.Select(new[]{new UpdateRelease {Tag="device-pack"}},"1.3.6",null)==null,"program updates ignore device-pack tag");
        Check(UpdateCatalog.Select(new[]{new UpdateRelease {Tag="device-pack"},new UpdateRelease {Tag="v1.3.7"}},"1.3.6",null).Version=="1.3.7","device-pack release cannot mask real program update");
        Reject(()=>UpdateNetwork.ValidateUri(new Uri(DevicePackTrust.Mirror+DevicePackTrust.PointerName),false),"program update allowlist unchanged");
    }
    static void Network(){
        string name=DevicePackTrust.PointerName;var http=new Http();
        http.Add(DevicePackTrust.GitHub+name,new byte[0],302,"https://release-assets.githubusercontent.com/asset?token=fixture");http.Add("https://release-assets.githubusercontent.com/asset?token=fixture",Bytes("ok"));
        Check(Encoding.UTF8.GetString(DevicePackNetwork.Fetch(http,DevicePackTrust.GitHub,name,4,CancellationToken.None))=="ok","GitHub allowlisted download redirect");
        foreach(string uri in new[]{"http://github.com/x","https://evil.example/x","https://github.com.evil.example/x","https://user@github.com/x","https://github.com:444/x","https://github.com/other/repo/file",DevicePackTrust.Mirror+name}){
            http=new Http();http.Add(DevicePackTrust.GitHub+name,new byte[0],302,uri);Reject(()=>DevicePackNetwork.Fetch(http,DevicePackTrust.GitHub,name,4096,CancellationToken.None),"refused redirect "+uri);Check(http.Requests.Count==1,"forbidden host never requested");
        }
        http=new Http();http.Add(DevicePackTrust.Mirror+name,new byte[0],302,DevicePackTrust.GitHub+name);Reject(()=>DevicePackNetwork.Fetch(http,DevicePackTrust.Mirror,name,4096,CancellationToken.None),"mirror redirect cannot change source");
        http=new Http();http.Add(DevicePackTrust.Mirror+name,new byte[0],200,null,4097);Reject(()=>DevicePackNetwork.Fetch(http,DevicePackTrust.Mirror,name,4096,CancellationToken.None),"oversize content-length");
        http=new Http();http.Add(DevicePackTrust.Mirror+name,new byte[4097],200,null,-1);Reject(()=>DevicePackNetwork.Fetch(http,DevicePackTrust.Mirror,name,4096,CancellationToken.None),"oversize streaming body");
        http=new Http();http.Add(DevicePackTrust.Mirror+name,Bytes("short"),200,null,10);Reject(()=>DevicePackNetwork.Fetch(http,DevicePackTrust.Mirror,name,4096,CancellationToken.None),"truncated body");
        http=new Http();for(int i=0;i<6;i++)http.Add(DevicePackTrust.GitHub+name,new byte[0],302,DevicePackTrust.GitHub+name);Reject(()=>DevicePackNetwork.Fetch(http,DevicePackTrust.GitHub,name,4096,CancellationToken.None),"redirect loop cap");
        http=new Http();http.Add(DevicePackTrust.Mirror+name,delegate(CancellationToken token){token.WaitHandle.WaitOne(18000);token.ThrowIfCancellationRequested();throw new Exception("no timeout");});
        var watch=Stopwatch.StartNew();Reject(()=>DevicePackNetwork.Fetch(http,DevicePackTrust.Mirror,name,4096,CancellationToken.None),"request times out");Check(watch.Elapsed.TotalSeconds>=14&&watch.Elapsed.TotalSeconds<18,"15 second total request deadline reaches transport");
    }
    static void Diagnostics(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        foreach(int status in new[]{404,403,429,500}){
            var http=new Http();var activation=new Activation();string directory=Path.Combine(root,"diagnostic-http-"+status);var manager=Manager(directory,http,activation,keys);
            foreach(string source in DevicePackTrust.Sources)http.Add(source+DevicePackTrust.PointerName,Bytes("private server response"),status);
            manager.Check(false,Now,CancellationToken.None);var state=manager.StateForTests;
            Check(http.Requests.Count==DevicePackTrust.Sources.Length&&activation.Trials==0&&state.LastRejection==null&&!manager.Diagnostic.Contains("上次拒绝"),"HTTP "+status+" is not a validation rejection");
            if(status==404)Check(state.Result=="pack_not_found"&&state.LastFailure==null&&state.LastSuccessUtc==DateTime.MinValue&&manager.Diagnostic.Contains("结果：远端暂无数据包")&&!manager.Diagnostic.Contains("pack_http_404")&&!manager.Diagnostic.Contains("上次失败"),"missing pointer is an unpublished pack, without claiming a successful check");
            else Check(state.LastFailure=="pack_http_"+status&&manager.Diagnostic.Contains("上次失败：pack_http_"+status),"other HTTP failures retain their safe code and failure label");
            var reload=Manager(directory,new Http(),new Activation(),keys);Check(reload.Diagnostic==manager.Diagnostic,"diagnostic classification survives restart for "+status);
            var report=new FeedbackReport("fixture","fixture-windows",new WirelessDevice[0],new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[0],manager.Diagnostic);
            Check(report.FullText.Contains(manager.Diagnostic)&&!report.FullText.Contains("private server response"),"feedback preserves the same safe diagnostic wording");
        }
        {
            var http=new Http();var manager=Manager(Path.Combine(root,"diagnostic-asset-404"),http,new Activation(),keys);
            foreach(string source in DevicePackTrust.Sources){
                http.Add(source+DevicePackTrust.PointerName,Bytes(Pointer(1,Bytes(Pack(1)))));http.Add(source+"device-pack-v1-1.json",new byte[0],404);
            }
            manager.Check(false,Now,CancellationToken.None);
            Check(manager.StateForTests.LastRejection==null&&manager.StateForTests.LastFailure=="pack_http_404"&&manager.Diagnostic.Contains("上次失败：pack_http_404")&&!manager.Diagnostic.Contains("远端暂无数据包"),"missing published asset remains an HTTP failure, distinct from an absent pointer");
        }
        foreach(string raw in new[]{"private_exception_text",@"C:\private\pack.json","https://private.invalid/secret"}){
            var http=new Http();var manager=Manager(Path.Combine(root,"diagnostic-private-"+Guid.NewGuid().ToString("N")),http,new Activation(),keys);
            foreach(string source in DevicePackTrust.Sources)http.Add(source+DevicePackTrust.PointerName,delegate{throw new IOException(raw);});
            manager.Check(false,Now,CancellationToken.None);
            Check(manager.StateForTests.LastFailure=="pack_check_failed"&&!manager.Diagnostic.Contains(raw),"exception text is reduced to a fixed safe code");
        }
        foreach(string legacy in new[]{"pack_http_404","pack_http_500","pack_signature_invalid"}){
            string directory=Path.Combine(root,"diagnostic-legacy-"+legacy);DevicePackManager.Write(Path.Combine(directory,"state.json"),Bytes(UpdateJson.Text(new DevicePackState {Result=legacy,LastRejection=legacy})));
            var manager=Manager(directory,new Http(),new Activation(),keys);
            if(legacy=="pack_signature_invalid")Check(manager.StateForTests.LastRejection==legacy&&manager.Diagnostic.Contains("上次拒绝："+legacy),"legacy validation rejection is retained");
            else Check(manager.StateForTests.LastRejection==null&&!manager.Diagnostic.Contains("上次拒绝")&&manager.Diagnostic.Contains(legacy=="pack_http_404"?"远端暂无数据包":"上次失败：pack_http_500"),"legacy HTTP rejection is reclassified without a download");
        }
        {
            var http=new Http();var manager=Manager(Path.Combine(root,"diagnostic-signature"),http,new Activation(),keys);
            using(var wrong=new RSACryptoServiceProvider(2048)){
                wrong.PersistKeyInCsp=false;foreach(string source in DevicePackTrust.Sources)Feed(http,key,1,source,sig:Sign(Bytes(Pack(1)),wrong));
                manager.Check(false,Now,CancellationToken.None);
            }
            Check(manager.StateForTests.LastRejection=="pack_signature_invalid"&&manager.Diagnostic.Contains("上次拒绝：pack_signature_invalid"),"invalid signature still records a real rejection");
            foreach(string source in DevicePackTrust.Sources)http.Add(source+DevicePackTrust.PointerName,new byte[0],404);
            manager.Check(false,Now.AddMinutes(1),CancellationToken.None);
            Check(manager.StateForTests.LastRejection=="pack_signature_invalid"&&manager.Diagnostic.Contains("远端暂无数据包"),"later missing pointer does not erase a historical validation rejection");
        }
        var defaultReport=new FeedbackReport("fixture","fixture-windows",new WirelessDevice[0],new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[0]);
        Check(defaultReport.FullText.Contains("\r\n"+DevicePackManager.NotUsedDiagnostic+"\r\n"),"default feedback uses the shared no-pack wording");
    }
    static void SecurityAndLifecycle(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        var v2Http=new Http();var v2Activation=new Activation();string v2Root=Path.Combine(root,"loader2");
        var v2Manager=Manager(v2Root,v2Http,v2Activation,keys);
        Feed(v2Http,key,1);v2Manager.Check(false,Now,CancellationToken.None);
        byte[] v2=Bytes(Pack(2).Replace("\"loader\":1","\"loader\":2").Replace("\"entries\":[]","\"entries\":[],\"families\":[{\"familyRef\":\"xiberia\",\"familyRevision\":\"0123456789ab\",\"devices\":[]}]"));
        string v2Pointer=Pointer(2,v2).Replace("\"loader\":1","\"loader\":2").Replace("device-pack-v1-","device-pack-v2-");
        v2Http.Add(DevicePackTrust.CloudflareMirror+DevicePackTrust.PointerName,Bytes(v2Pointer));
        v2Http.Add(DevicePackTrust.CloudflareMirror+"device-pack-v2-2.json",v2);
        v2Http.Add(DevicePackTrust.CloudflareMirror+"device-pack-v2-2.json.sig",Sign(v2,key));
        v2Manager.Check(false,Now.AddMinutes(1),CancellationToken.None);
        v2Manager=Manager(v2Root,v2Http,v2Activation,keys);
        using(var lease=v2Manager.OpenForStart())Check(lease.Document.Loader==2&&lease.Path.EndsWith("device-pack-v2-2.json"),"signed loader 2 survives restart");
        v2Manager.StartupRejected(2,true);
        using(var lease=v2Manager.OpenForStart())Check(lease.Document.Loader==1&&lease.Document.Version==1,"loader 2 rolls back to loader 1");
        var http=new Http();var activation=new Activation();string directory=Path.Combine(root,"normal");var manager=Manager(directory,http,activation,keys);
        manager.Check(true,Now.AddSeconds(19),CancellationToken.None);Check(http.Requests.Count==0,"startup check waits 20 seconds");
        Feed(http,key,1);manager.Check(true,Now.AddSeconds(20),CancellationToken.None);var state=manager.StateForTests;
        Check(state.Current.Version==1&&state.HighestAcceptedVersion==1&&state.LastSuccessUtc==Now.AddSeconds(20)&&activation.Commits==1,"normal first upgrade");
        using(var lease=manager.OpenForStart()){Check(lease.Document.Version==1,"startup revalidates accepted pack");Reject(()=>File.WriteAllText(lease.Path,"changed"),"verified pack locked through ready handshake");}
        manager.Check(true,Now.AddHours(11),CancellationToken.None);Check(http.Requests.Count==3,"12 hour throttle");
        Feed(http,key,2);manager.Check(true,Now.AddHours(12).AddSeconds(21),CancellationToken.None);state=manager.StateForTests;
        Check(state.HighestAcceptedVersion==2&&state.Previous.Version==1&&state.Current.Version==2,"upgrade retains previous");
        int before=http.Requests.Count;http.Add(DevicePackTrust.CloudflareMirror+DevicePackTrust.PointerName,Bytes(Pointer(2,Bytes(Pack(2)))));manager.Check(false,Now.AddHours(13),CancellationToken.None);
        Check(http.Requests.Count==before+1&&activation.Trials==2&&manager.StateForTests.Result=="pack_unchanged","equal version skips assets");
        BothPointers(http,1,Bytes(Pack(1)));manager.Check(false,Now.AddHours(14),CancellationToken.None);Check(manager.StateForTests.Result=="pack_rollback_refused"&&activation.Trials==2,"old pointer rejected");
        BothPointers(http,2,Bytes(Pack(2)+" "));manager.Check(false,Now.AddHours(15),CancellationToken.None);Check(manager.StateForTests.Result=="pack_version_digest_conflict","same version different content is diagnosed");
        DateTime enabled=state.ActivatedUtc;
        Check(!manager.EngineFailed(2,enabled.AddMinutes(1))&&!manager.EngineFailed(2,enabled.AddMinutes(2))&&manager.EngineFailed(2,enabled.AddMinutes(3)),"three early crashes roll back");state=manager.StateForTests;
        Check(state.Current.Version==1&&state.HighestAcceptedVersion==2&&state.Quarantine.Count==0&&state.Failures==0&&state.RetrySha256==DevicePackTrust.Hash(Bytes(Pack(2))),"crash rollback keeps high-water mark, backs off, never quarantines");
        BothPointers(http,2,Bytes(Pack(2)));manager.Check(false,Now.AddHours(16),CancellationToken.None);Check(manager.StateForTests.Result=="pack_retry_backoff"&&activation.Trials==2&&http.Requests.Last().AbsoluteUri.EndsWith(DevicePackTrust.PointerName),"backoff prevents an immediate repeat trial without downloading");
        var reload=Manager(directory,new Http(),new Activation(),keys);using(var lease=reload.OpenForStart())Check(lease.Document.Version==1&&reload.StateForTests.HighestAcceptedVersion==2,"rollback survives restart");
        Check(manager.Diagnostic.Contains("镜像")&&manager.Diagnostic.Contains("隔离版本：无")&&manager.Diagnostic.Contains("上次成功检查"),"diagnostic includes pack provenance and quarantine");

        foreach(string failure in new[]{"signature","digest","key","field","duplicate","size","sig_size","revision"}){
            http=new Http();activation=new Activation();manager=Manager(Path.Combine(root,"bad-"+failure),http,activation,keys);byte[] raw=Bytes(Pack(1)),sig=null;string hash=null;
            if(failure=="key")raw=Bytes(Pack(1,"unknown"));if(failure=="field")raw=Bytes(Pack(1).Replace("\"entries\":[]","\"entries\":[],\"extra\":1"));if(failure=="duplicate")raw=Bytes(Pack(1).Replace("\"loader\":1","\"loader\":1,\"loader\":1"));
            if(failure=="size")raw=new byte[262145];if(failure=="sig_size")sig=new byte[4097];if(failure=="digest")hash=new string('0',64);
            if(failure=="revision")raw=Bytes(Pack(1).Replace("\"entries\":[]","\"entries\":[{\"provider\":\"razer\",\"profile\":\"hyperspeed-mouse-1f\",\"profileRev\":2,\"match\":{\"vendorId\":\"1532\",\"productId\":\"FE01\"},\"name\":\"Mouse\",\"kind\":\"mouse\"}]"));
            using(var wrong=new RSACryptoServiceProvider(2048)){wrong.PersistKeyInCsp=false;if(failure=="signature")sig=Sign(raw,wrong);
                foreach(string source in DevicePackTrust.Sources)Feed(http,key,1,source,raw,sig??(raw.Length>262144?new byte[1]:Sign(raw,key)),hash);
                manager.Check(false,Now,CancellationToken.None);
            }
            Check(activation.Trials==0&&manager.StateForTests.HighestAcceptedVersion==0&&manager.StateForTests.Current==null,"reject before engine: "+failure);
        }
        foreach(bool timeout in new[]{false,true}){
            http=new Http();activation=new Activation {Fail=!timeout,Timeout=timeout};manager=Manager(Path.Combine(root,timeout?"trial-timeout":"trial-false"),http,activation,keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);state=manager.StateForTests;
            Check(state.Current==null&&state.Quarantine.Count==(timeout?0:1)&&state.HighestAcceptedVersion==0&&activation.Commits==0,"failed trial never commits; only a refusal quarantines "+timeout);
            if(timeout)Check(state.LastRejection==null&&state.LastFailure=="pack_trial_timeout"&&state.RetrySha256==DevicePackTrust.Hash(Bytes(Pack(1)))&&!manager.Diagnostic.Contains("上次拒绝"),"trial timeout is a backed-off failure, not a rejection");
            else Check(state.LastRejection=="pack_trial_failed"&&manager.Diagnostic.Contains("上次拒绝"),"trial refusal remains a rejection");
            Check(Directory.GetFiles(Path.Combine(root,timeout?"trial-timeout":"trial-false","staging")).Length==0,"failed staging discarded");
        }
        http=new Http();activation=new Activation();manager=Manager(Path.Combine(root,"fallback"),http,activation,keys);Feed(http,key,1,DevicePackTrust.GitHub);manager.Check(false,Now,CancellationToken.None);
        string pointerName=DevicePackTrust.PointerName;
        Check(manager.StateForTests.Current.Source=="github"&&http.Requests.Take(DevicePackTrust.Sources.Length).Select(uri=>uri.AbsoluteUri).SequenceEqual(
            DevicePackTrust.Sources.Select(s=>s+pointerName)),"all mirror failures fall back to GitHub in exact order");
        http=new Http();activation=new Activation();directory=Path.Combine(root,"repair");manager=Manager(directory,http,activation,keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);
        File.Delete(Path.Combine(directory,"current","device-pack-v1-1.json"));Feed(http,key,1);manager.Check(false,Now.AddMinutes(1),CancellationToken.None);Check(activation.Commits==2&&manager.StateForTests.Current.Version==1,"equal version repairs missing current file");
        File.WriteAllText(Path.Combine(directory,"state.json"),"broken");manager=Manager(directory,new Http(),new Activation(),keys);Check(manager.OpenForStart()==null&&manager.Diagnostic.Contains("pack_state_invalid"),"corrupt state fails closed instead of resetting rollback floor");
        http=new Http();activation=new Activation();directory=Path.Combine(root,"startup");manager=Manager(directory,http,activation,keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);Feed(http,key,2);manager.Check(false,Now.AddMinutes(1),CancellationToken.None);
        File.WriteAllText(Path.Combine(directory,"current","device-pack-v1-2.json.sig"),"bad");using(var lease=manager.OpenForStart())Check(lease.Document.Version==1,"startup bad signature falls back to previous");Check(manager.StateForTests.HighestAcceptedVersion==2,"startup fallback retains highest version");
        http=new Http();activation=new Activation();directory=Path.Combine(root,"both-broken");manager=Manager(directory,http,activation,keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);Feed(http,key,2);manager.Check(false,Now.AddMinutes(1),CancellationToken.None);
        File.WriteAllText(Path.Combine(directory,"current","device-pack-v1-2.json"),"bad");File.WriteAllText(Path.Combine(directory,"previous","device-pack-v1-1.json"),"bad");Check(manager.OpenForStart()==null&&manager.StateForTests.Current==null&&manager.StateForTests.HighestAcceptedVersion==2&&manager.StateForTests.Quarantine.Count==0,"both damaged falls back to builtin without quarantining either signed pack");
        http=new Http();activation=new Activation();manager=Manager(Path.Combine(root,"late-crash"),http,activation,keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);Check(!manager.EngineFailed(1,Now.AddMinutes(11))&&manager.StateForTests.Failures==0,"late crash does not roll back stable pack");
        http=new Http();activation=new Activation();directory=Path.Combine(root,"promotion-io");manager=Manager(directory,http,activation,keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(directory,"previous","device-pack-v1-1.json"));Feed(http,key,2);manager.Check(false,Now.AddMinutes(1),CancellationToken.None);
        Check(manager.StateForTests.Current.Version==1&&manager.StateForTests.HighestAcceptedVersion==1&&manager.StateForTests.Quarantine.Count==0,"failed previous write preserves active state and floor without quarantining the new pack");
        using(var lease=manager.OpenForStart())Check(lease.Document.Version==1,"old pack still usable after promotion IO failure");
        http=new Http();activation=new Activation();directory=Path.Combine(root,"stage-tamper");manager=Manager(directory,http,activation,keys);
        activation.BeforeCommit=delegate{File.WriteAllText(Path.Combine(directory,"staging","device-pack-v1-1.json"),Pack(1)+" ");};Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);
        Check(manager.StateForTests.Current==null&&manager.StateForTests.Quarantine.Count==0&&manager.StateForTests.Result=="pack_storage_failed","promotion rechecks staged signature; local tamper is a storage failure");
        http=new Http();activation=new Activation();directory=Path.Combine(root,"fallback-rejection");manager=Manager(directory,http,activation,keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);
        http.Add(DevicePackTrust.CloudflareMirror+DevicePackTrust.PointerName,Bytes(Pointer(1,Bytes(Pack(1)+" "))));http.Add(DevicePackTrust.GitHub+DevicePackTrust.PointerName,Bytes(Pointer(1,Bytes(Pack(1)))));manager.Check(false,Now.AddMinutes(1),CancellationToken.None);
        Check(manager.StateForTests.Result=="pack_unchanged"&&manager.Diagnostic.Contains("pack_version_digest_conflict"),"mirror digest conflict stays in diagnostics after GitHub success");
    }
    static void MissingCurrentFiles(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        // Regression: an emptied current folder (state points at v1, files gone) used to quarantine v1 forever.
        var http=new Http();var activation=new Activation();string directory=Path.Combine(root,"missing-current");
        var manager=Manager(directory,http,activation,keys);Feed(http,key,1);manager.Check(true,Now.AddSeconds(20),CancellationToken.None);
        Check(manager.StateForTests.Current.Version==1&&activation.Commits==1,"missing-current setup installs v1");
        File.Delete(Path.Combine(directory,"current","device-pack-v1-1.json"));File.Delete(Path.Combine(directory,"current","device-pack-v1-1.json.sig"));
        var reload=Manager(directory,new Http(),new Activation(),keys);
        Check(reload.OpenForStart()==null,"missing current files fall back to builtin at startup");
        var afterStart=reload.StateForTests;
        Check(afterStart.Current==null&&afterStart.HighestAcceptedVersion==1&&!afterStart.Quarantine.Any(x=>x.Version==1)&&afterStart.Result=="pack_current_missing","missing current is not quarantined and keeps the rollback floor");
        var retry=new Http();Feed(retry,key,1);var retryActivation=new Activation();var recovered=Manager(directory,retry,retryActivation,keys);
        recovered.Check(true,Now.AddHours(13),CancellationToken.None);
        Check(recovered.StateForTests.Current!=null&&recovered.StateForTests.Current.Version==1&&retryActivation.Commits==1&&recovered.StateForTests.Result!="pack_quarantined","same signed v1 is fetched again after missing local files");
        using(var lease=recovered.OpenForStart())Check(lease!=null&&lease.Document.Version==1,"recovered v1 opens at startup");
    }

    static void LegacyLostQuarantine(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        // Old builds quarantined v1 after its local files vanished; the state on such machines must recover.
        var http=new Http();var activation=new Activation();string directory=Path.Combine(root,"legacy-lost-quarantine");
        var manager=Manager(directory,http,activation,keys);Feed(http,key,1);manager.Check(true,Now.AddSeconds(20),CancellationToken.None);
        var st=manager.StateForTests;var record=st.Versions.Find(x=>x.Version==1);
        File.Delete(Path.Combine(directory,"current","device-pack-v1-1.json"));File.Delete(Path.Combine(directory,"current","device-pack-v1-1.json.sig"));
        st.Current=null;st.Previous=null;st.Quarantine.Add(new DevicePackRecord {Version=1,Sha256=record.Sha256,Source=record.Source,MirrorSource=record.MirrorSource,Reason="pack_startup_rollback"});st.Result="pack_quarantined";
        File.WriteAllText(Path.Combine(directory,"state.json"),UpdateJson.Text(st));
        var reload=Manager(directory,new Http(),new Activation(),keys);Check(reload.OpenForStart()==null&&!reload.StateForTests.Quarantine.Any(x=>x.Version==1),"legacy lost-file quarantine is released");
        var retry=new Http();Feed(retry,key,1);var retryActivation=new Activation();var recovered=Manager(directory,retry,retryActivation,keys);
        recovered.Check(true,Now.AddHours(13),CancellationToken.None);
        Check(recovered.StateForTests.Current!=null&&recovered.StateForTests.Current.Version==1&&retryActivation.Commits==1,"legacy machine reinstalls v1 from the same signed pack");
    }

    static void SingleFlight(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        var http=new Http();var activation=new Activation();var first=Manager(Path.Combine(root,"single"),http,activation,keys);var secondHttp=new Http();var second=Manager(Path.Combine(root,"second"),secondHttp,new Activation(),keys);
        using(var entered=new ManualResetEvent(false))using(var release=new ManualResetEvent(false)){
            http.Add(DevicePackTrust.CloudflareMirror+DevicePackTrust.PointerName,delegate(CancellationToken token){entered.Set();if(!release.WaitOne(5000))throw new TimeoutException();return new UpdateResponse(200,new MemoryStream(Bytes(Pointer(1,Bytes(Pack(1))))),-1,null,null);});
            http.Add(DevicePackTrust.CloudflareMirror+"device-pack-v1-1.json",Bytes(Pack(1)));http.Add(DevicePackTrust.CloudflareMirror+"device-pack-v1-1.json.sig",Sign(Bytes(Pack(1)),key));
            var running=Task.Factory.StartNew(()=>first.Check(false,Now,CancellationToken.None));try{Check(entered.WaitOne(5000),"first check entered");second.Check(false,Now,CancellationToken.None);Check(secondHttp.Requests.Count==0,"global check single flight");}finally{release.Set();}Check(running.Wait(5000),"single flight releases");
        }
    }
    static string MakeWorker(string root,string name){string directory=Path.Combine(root,name);Directory.CreateDirectory(Path.Combine(directory,"runtime"));File.Copy(Assembly.GetExecutingAssembly().Location,Path.Combine(directory,"runtime","python.exe"));File.WriteAllText(Path.Combine(directory,"server.py"),"# Offline fake; never imports or probes hardware.");return directory;}
    static int FakeWorker(string[] args){
        string root=Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string pack=null;for(int i=0;i<args.Length-1;i++)if(args[i]=="--device-pack")pack=args[i+1];
        File.AppendAllText(Path.Combine(root,"starts.txt"),(pack??"builtin")+"\n");
        string mode=File.Exists(Path.Combine(root,"mode"))?File.ReadAllText(Path.Combine(root,"mode")):"";
        long version=pack==null?0:PackJson.Integer(PackJson.Object(PackJson.Parse(File.ReadAllBytes(pack)))["packVersion"]);
        // Match server.py's UTF-8 input with an optional initial BOM, independently
        // of the console code page. The signed pack parser remains strict.
        using(var input=new StreamReader(Console.OpenStandardInput(),Encoding.UTF8))using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)){AutoFlush=true}){
        string line;while((line=input.ReadLine())!=null){var request=PackJson.Object(PackJson.Parse(Bytes(line)));string command=(string)request["command"];
            if(version==2&&command=="ready"&&mode.StartsWith("startup-")){
                File.WriteAllText(Path.Combine(root,"waiting"),mode);
                if(mode=="startup-eof")return 0;
                if(mode!="startup-refuse"){Thread.Sleep(30000);return 0;}
            }
            if((mode=="hang"&&command=="ready")||(mode=="hang-poll"&&command=="poll")){Thread.Sleep(30000);return 0;}if(mode=="crash"&&command=="poll")return 0;
            if(mode=="poll-error"&&command=="poll"){output.WriteLine("{\"schema\":2,\"requestId\":"+PackJson.Integer(request["requestId"])+",\"generation\":"+PackJson.Integer(request["generation"])+",\"complete\":true,\"error\":\"Battery query did not complete\",\"devices\":[]}");continue;}
            // "empty" = nothing accepted because a row was rejected; "revoked" = a valid empty pack (0 rows, 0 rejected).
            string verdict=mode=="partial"||mode=="empty"
                ?",\"accepted\":"+(mode=="partial"?"1":"0")+",\"rejected\":[\"entries[0]: unsupported_provider\"],\"disabled\":[]"
                :mode=="disabled"?",\"accepted\":1,\"rejected\":[],\"disabled\":[{}]"
                :mode=="revoked"?",\"accepted\":0,\"rejected\":[],\"disabled\":[]":",\"disabled\":[]";
            bool loaded=pack!=null&&!(version==2&&mode=="startup-refuse")&&mode!="false"&&!(mode=="formal-false"&&version==4&&pack.Contains(Path.DirectorySeparatorChar+"current"+Path.DirectorySeparatorChar));
            output.WriteLine("{\"schema\":2,\"requestId\":"+PackJson.Integer(request["requestId"])+",\"generation\":"+PackJson.Integer(request["generation"])+",\"complete\":true,\"ready\":true,\"devices\":[],\"devicePack\":{\"loaded\":"+(loaded?"true":"false")+",\"version\":"+(pack==null?"null":version.ToString())+verdict+"}}");
        }}return 0;
    }
    static void WorkerInputEncodings(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        var previous=Console.InputEncoding;
        try{
            foreach(bool bom in new[]{false,true}){
                // Framework Process.Start inherits this encoding for the child's stdin.
                // Both forms must match the real server's utf-8-sig input contract.
                Console.InputEncoding=new UTF8Encoding(bom);
                string engine=MakeWorker(root,"encoding-"+bom);var http=new Http();
                using(var worker=new GenericBatteryWorker(engine,false,2000)){
                    var manager=DevicePackManager.ForTests(Path.Combine(root,"encoding-packs-"+bom),http,worker.ActivatePack,DateTime.UtcNow,keys);worker.UseDevicePacks(manager);
                    var before=worker.Poll();Check(before.Error==null&&before.Complete&&!before.DevicePack.Loaded,"builtin worker accepts UTF-8 input, BOM="+bom);
                    File.WriteAllText(Path.Combine(engine,"mode"),"false");Feed(http,key,1);manager.Check(false,DateTime.UtcNow,CancellationToken.None);
                    Check(manager.StateForTests.Current==null&&manager.StateForTests.HighestAcceptedVersion==0&&manager.StateForTests.Quarantine.Any(x=>x.Version==1),"rejected trial never publishes a pack, BOM="+bom);
                    var after=worker.Poll();Check(after.Error==null&&after.Complete&&!after.DevicePack.Loaded&&after.Generation==before.Generation,"rejected trial keeps the same builtin engine responsive, BOM="+bom);
                    var starts=File.ReadAllLines(Path.Combine(engine,"starts.txt"));Check(starts.Length==2&&starts[0]=="builtin"&&starts[1].Contains(Path.DirectorySeparatorChar+"staging"+Path.DirectorySeparatorChar),"rejected trial neither stops nor replaces builtin engine, BOM="+bom);
                }
            }
        }finally{Console.InputEncoding=previous;}
    }
    static void Workers(string root,string source,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        string engine=MakeWorker(root,"engine");var http=new Http();string directory=Path.Combine(root,"worker-packs");
        using(var worker=new GenericBatteryWorker(engine,false,2000)){
            var manager=DevicePackManager.ForTests(directory,http,worker.ActivatePack,DateTime.UtcNow,keys);worker.UseDevicePacks(manager);
            Check(worker.Poll().Error==null,"original builtin engine alive");
            Feed(http,key,1);manager.Check(false,DateTime.UtcNow,CancellationToken.None);Check(manager.StateForTests.Current.Version==1&&worker.Poll().DevicePack.Version==1,"real process trial then formal engine replacement");
            var starts=File.ReadAllLines(Path.Combine(engine,"starts.txt"));Check(starts.Length==3&&starts[1].Contains("staging")&&starts[2].Contains("current"),"trial and formal process use expected paths");
            File.WriteAllText(Path.Combine(engine,"mode"),"poll-error");worker.Reset();
            for(int i=0;i<4;i++)Check(worker.Poll().Error!=null,"device-level poll error "+i);
            Check(manager.StateForTests.Current.Version==1&&manager.StateForTests.Failures==0&&manager.StateForTests.Quarantine.Count==0,"device-level read errors from a live engine are not pack failures");
            File.WriteAllText(Path.Combine(engine,"mode"),"");worker.Reset();Check(worker.Poll().DevicePack.Version==1,"engine recovers with the same pack after device-level errors");
            Feed(http,key,2);manager.Check(false,DateTime.UtcNow,CancellationToken.None);File.WriteAllText(Path.Combine(engine,"mode"),"crash");worker.Reset();
            for(int i=0;i<3;i++)Check(worker.Poll().Error!=null,"count real exited worker "+i);
            Check(manager.StateForTests.Current.Version==1&&manager.StateForTests.HighestAcceptedVersion==2&&manager.StateForTests.Quarantine.Count==0,"real worker crash triggers rollback without quarantine");
            File.WriteAllText(Path.Combine(engine,"mode"),"");Check(worker.Poll().DevicePack.Version==1,"worker restarts using previous pack");
            var beforeTrial=worker.Poll();int beforeTrialStarts=File.ReadAllLines(Path.Combine(engine,"starts.txt")).Length;
            File.WriteAllText(Path.Combine(engine,"mode"),"false");Feed(http,key,3);manager.Check(false,DateTime.UtcNow,CancellationToken.None);
            var afterTrial=worker.Poll();Check(manager.StateForTests.Current.Version==1&&manager.StateForTests.Quarantine.Any(x=>x.Version==3)&&afterTrial.Error==null&&afterTrial.DevicePack.Version==1&&afterTrial.Generation==beforeTrial.Generation&&File.ReadAllLines(Path.Combine(engine,"starts.txt")).Length==beforeTrialStarts+1,"loaded=false trial keeps existing engine without restart");
            File.WriteAllText(Path.Combine(engine,"mode"),"formal-false");Feed(http,key,4);manager.Check(false,DateTime.UtcNow,CancellationToken.None);
            Check(manager.StateForTests.Quarantine.Any(x=>x.Version==4)&&!manager.StateForTests.Quarantine.Any(x=>x.Version==1),"formal startup failure does not quarantine healthy previous");
        }
        foreach(string scenario in new[]{"timeout","eof","reset","refuse"}){
            string fixture=MakeWorker(root,"startup-"+scenario);
            var upgraded=Upgraded(Path.Combine(root,"packs-"+scenario),key,keys);
            File.WriteAllText(Path.Combine(fixture,"mode"),"startup-"+scenario);
            using(var worker=new GenericBatteryWorker(fixture,false,scenario=="reset"?5000:1200)){
                worker.UseDevicePacks(upgraded);
                var task=Task.Factory.StartNew(()=>worker.Poll());
                if(scenario=="reset"){
                    Check(SpinWait.SpinUntil(()=>File.Exists(Path.Combine(fixture,"waiting")),3000),"reset while formal handshake is pending");
                    worker.Reset();
                }
                Check(task.Wait(7000),"formal startup completes within deadline "+scenario);
                var state=upgraded.StateForTests;
                if(scenario=="reset"){
                    Check(task.Result.Error!=null&&state.Current.Version==2&&state.Quarantine.Count==0,"external reset preserves current pack");
                }else{
                    Check(task.Result.Error==null&&task.Result.DevicePack.Version==1&&state.Current.Version==1,"real handshake fallback "+scenario);
                    Check(scenario=="refuse"?state.Quarantine.Any(x=>x.Version==2):state.Quarantine.Count==0&&state.RetrySha256!=null,"formal startup classification "+scenario);
                }
            }
        }
        engine=MakeWorker(root,"broken-engine");http=new Http();directory=Path.Combine(root,"broken-worker-packs");
        using(var worker=new GenericBatteryWorker(engine,false,2000)){
            var manager=DevicePackManager.ForTests(directory,http,worker.ActivatePack,DateTime.UtcNow,keys);worker.UseDevicePacks(manager);Feed(http,key,1);manager.Check(false,DateTime.UtcNow,CancellationToken.None);Feed(http,key,2);manager.Check(false,DateTime.UtcNow,CancellationToken.None);
            File.WriteAllText(Path.Combine(directory,"current","device-pack-v1-2.json.sig"),"bad");File.WriteAllText(Path.Combine(directory,"previous","device-pack-v1-1.json.sig"),"bad");worker.Reset();
            Check(worker.Poll().Error==null&&File.ReadAllLines(Path.Combine(engine,"starts.txt")).Last()=="builtin","damaged previous starts without --device-pack");
        }
        engine=MakeWorker(root,"unresponsive-engine");http=new Http();directory=Path.Combine(root,"unresponsive-packs");
        using(var worker=new GenericBatteryWorker(engine,false,150)){
            var manager=DevicePackManager.ForTests(directory,http,worker.ActivatePack,DateTime.UtcNow,keys);worker.UseDevicePacks(manager);Feed(http,key,1);manager.Check(false,DateTime.UtcNow,CancellationToken.None);
            File.WriteAllText(Path.Combine(engine,"mode"),"hang-poll");worker.Reset();
            for(int i=0;i<3;i++)Check(worker.Poll().Error!=null,"timed-out poll "+i);
            Check(manager.StateForTests.Current.Version==1&&manager.StateForTests.Failures==0&&manager.StateForTests.Quarantine.Count==0,"poll timeouts (sleeping or busy devices) are never counted as pack failures");
        }
        engine=MakeWorker(root,"timeout-engine");File.WriteAllText(Path.Combine(engine,"mode"),"hang");string pack=Path.Combine(root,"probe.json");File.WriteAllText(pack,Pack(1),new UTF8Encoding(false));
        using(var worker=new GenericBatteryWorker(engine,false,2000,null,pack,1)){var watch=Stopwatch.StartNew();Reject(()=>worker.Ready(1,150,CancellationToken.None),"ready timeout stops trial");Check(watch.ElapsedMilliseconds<4000,"ready probe budget bounded");}
        http=new Http();directory=Path.Combine(root,"timed-trial");
        using(var worker=new GenericBatteryWorker(engine,false,2000)){
            var manager=DevicePackManager.ForTests(directory,http,worker.ActivatePack,DateTime.UtcNow,keys);worker.UseDevicePacks(manager);Feed(http,key,1);
            var beforeTrial=worker.Poll();Check(beforeTrial.Error==null&&!beforeTrial.DevicePack.Loaded,"builtin engine alive before timed-out trial");int beforeTrialStarts=File.ReadAllLines(Path.Combine(engine,"starts.txt")).Length;
            var watch=Stopwatch.StartNew();manager.Check(false,DateTime.UtcNow,CancellationToken.None);Check(watch.Elapsed.TotalSeconds>=19&&watch.Elapsed.TotalSeconds<24&&manager.StateForTests.Current==null&&manager.StateForTests.Quarantine.Count==0&&manager.StateForTests.LastFailure=="pack_trial_timeout","production trial stops at 20 seconds and backs off without quarantine");
            var afterTrial=worker.Poll();Check(afterTrial.Error==null&&!afterTrial.DevicePack.Loaded&&afterTrial.Generation==beforeTrial.Generation&&File.ReadAllLines(Path.Combine(engine,"starts.txt")).Length==beforeTrialStarts+1,"timed-out trial keeps the same builtin engine responsive without restart");
        }
        if(File.Exists(Path.Combine(source,"engine","runtime","python.exe"))){
            string realPack=Path.Combine(root,"real-ready.json");File.WriteAllText(realPack,Pack(1).Replace("\"disabled\":[]","\"disabled\":[{\"provider\":\"razer\",\"vendorId\":\"1532\",\"productId\":\"FE01\",\"reason\":\"fixture\"}]"),new UTF8Encoding(false));
            using(var worker=new GenericBatteryWorker(Path.Combine(source,"engine"),true,2000,null,realPack,1)){var ready=worker.Ready(1,20000,CancellationToken.None);Check(ready.DevicePack.Disabled.Length==1,"real Python ready contract parsed by C# without polling hardware");}
        }else Console.WriteLine("UNAVAILABLE real Python ready: portable runtime absent; fake process lifecycle tested");
    }
    static void ReadyVerdicts(string root){
        string engine=MakeWorker(root,"ready-verdict-engine"),pack=Path.Combine(root,"verdict.json");
        File.WriteAllText(pack,Pack(1),new UTF8Encoding(false));
        foreach(string verdict in new[]{"partial","empty","disabled","revoked"}){
            File.WriteAllText(Path.Combine(engine,"mode"),verdict);
            using(var worker=new GenericBatteryWorker(engine,false,2000,null,pack,1)){
                bool refused=false;
                try{worker.Ready(1,2000,CancellationToken.None);}
                catch(InvalidDataException ex){if(ex.Message!="pack_ready_rejected")throw;refused=true;}
                // Any non-empty Rejected row refuses the pack; a clean empty (revocation) pack is accepted.
                Check(refused==(verdict=="partial"||verdict=="empty"),"ready verdict for "+verdict+" pack");
            }
        }
    }
    static void LinkedPaths(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        string directory=Path.Combine(root,"linked"),target=Path.Combine(root,"link-target");Directory.CreateDirectory(directory);Directory.CreateDirectory(target);File.WriteAllText(Path.Combine(target,"sentinel"),"preserve");
        var info=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),@"WindowsPowerShell\v1.0\powershell.exe"));
        string command="New-Item -ItemType Junction -Path '"+Path.Combine(directory,"current").Replace("'","''")+"' -Target '"+target.Replace("'","''")+"' -ErrorAction Stop | Out-Null";
        info.Arguments="-NoProfile -Command "+UpdateProcess.Quote(command);info.UseShellExecute=false;info.CreateNoWindow=true;info.WindowStyle=ProcessWindowStyle.Hidden;
        using(var process=Process.Start(info)){Check(process.WaitForExit(10000)&&process.ExitCode==0,"create isolated reparse fixture");}
        Reject(()=>DevicePackManager.Write(Path.Combine(directory,"current","escape"),Bytes("bad")),"write refuses linked parent");
        var http=new Http();var manager=Manager(directory,http,new Activation(),keys);manager.Check(false,Now,CancellationToken.None);
        Check(manager.OpenForStart()==null&&http.Requests.Count==0&&Directory.GetFiles(target).Length==1&&File.ReadAllText(Path.Combine(target,"sentinel"))=="preserve","linked store fails closed without touching target");
        // The fixture is retained in tmp. Do not recursively delete a junction.
    }
    static void Signer(string root,string source,RSACryptoServiceProvider key){
        string pack=Path.Combine(root,"sign.json"),privateKey=Path.Combine(root,"temporary-test-key.xml");File.WriteAllText(pack,Pack(1,"pack-2026a"),new UTF8Encoding(false));File.WriteAllText(privateKey,key.ToXmlString(true));string digest=UpdatePackageVerifier.HashFile(privateKey);File.WriteAllText(pack+".sig","stale signature");
        var info=UpdateProcess.HelperStartInfo(Path.Combine(source,"scripts","Sign-DevicePack.ps1"),new[]{"-PackPath",pack,"-PrivateKeyPath",privateKey});info.RedirectStandardOutput=true;info.RedirectStandardError=true;
        using(var process=Process.Start(info)){string output=process.StandardOutput.ReadToEnd()+process.StandardError.ReadToEnd();Check(process.WaitForExit(20000)&&process.ExitCode!=0&&!File.Exists(pack+".sig")&&output.Contains("built-in public-key verification failed"),"manual signer rejects temporary private key against built-in public key and removes sig");Check(!output.Contains("<D>")&&!output.Contains("<RSAKeyValue>"),"signer does not print private key");}
        Check(UpdatePackageVerifier.HashFile(privateKey)==digest,"signer preserves private key input");File.Delete(privateKey);
    }
    static void DiagnosticLayout(){
        NativeDisplay.EnableDpiAwareness();DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,ReducedMotion=true});
        var previousDpi=DialogDpi.DeviceDpiReader;var previousArea=ThemedDialog.WorkingAreaProvider;
        using(var watchdog=new System.Threading.Timer(delegate{Console.Error.WriteLine("FAIL: pack diagnostics triggered a layout loop");Environment.Exit(124);},null,15000,Timeout.Infinite))try{
            ThemedDialog.WorkingAreaProvider=delegate{return new Rectangle(0,0,3200,2400);};
            foreach(float scale in new[]{1f,2f})foreach(string pack in new[]{"未使用型号数据包","型号数据包：2026110401 | 来源：镜像 | 上次成功检查：2026-11-04 10:00:00 UTC | 禁用条目：2 | 隔离版本：2026110301"}){
                DialogDpi.DeviceDpiReader=delegate{return (int)(96*scale);};
                var report=new FeedbackReport("fixture","fixture-windows",new WirelessDevice[0],new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[0],pack);
                using(var feedback=new FeedbackForm(report,false,false,delegate{},delegate{},FeedbackRelay.Url))using(var dialog=feedback.CreateDiagnosticsDialog()){
                    dialog.Scale(new SizeF(scale,scale));dialog.Font=new Font("Microsoft YaHei UI",VisualDesign.BodyFontSize*scale,FontStyle.Regular,GraphicsUnit.Pixel);dialog.Opacity=0;dialog.ShowInTaskbar=false;dialog.Show();Application.DoEvents();
                    var text=(TextBox)dialog.Controls.Find("DiagnosticText",true)[0];int handles=0;text.HandleCreated+=delegate{handles++;};
                    foreach(var size in new[]{new Size(512,384),new Size(400,300),new Size(400,240),new Size(512,384)}){
                        var limit=new Size((int)(size.Width*scale),(int)(size.Height*scale));dialog.MaximumSize=new Size(limit.Width+dialog.Width-dialog.ClientSize.Width,limit.Height+dialog.Height-dialog.ClientSize.Height);dialog.ClientSize=limit;Application.DoEvents();
                        var close=(Control)dialog.AcceptButton;Check(close.Visible&&dialog.RectangleToScreen(dialog.ClientRectangle).Contains(close.RectangleToScreen(close.ClientRectangle)),"pack diagnostic close button remains reachable");
                    }
                    Check(handles<32&&text.Text.Contains(pack),"pack text remains visible without repeated scrollbar handle recreation");
                }
            }
        }finally{DialogDpi.DeviceDpiReader=previousDpi;ThemedDialog.WorkingAreaProvider=previousArea;}
    }
    static void ScheduledChecksAcrossRestarts(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        string directory=Path.Combine(root,"persisted-check-interval");
        var initial=new Http();
        var creation=new Activation();
        var manager=DevicePackManager.ForTests(directory,initial,creation.Run,Now,keys,15);
        DateTime first=Now.AddSeconds(20);
        Feed(initial,key,1);
        manager.Check(true,first,CancellationToken.None);
        Check(creation.Commits==1&&manager.StateForTests.LastSuccessUtc==first,"fresh installation keeps the 20 second check");

        var transport=new Http();
        var activation=new Activation();
        var restarted=DevicePackManager.ForTests(directory,transport,activation.Run,Now.AddHours(1),keys,15);
        restarted.Check(true,Now.AddHours(1).AddSeconds(20),CancellationToken.None);
        restarted.Check(true,first.AddHours(12).AddMinutes(14),CancellationToken.None);
        Check(transport.Requests.Count==0,"restart respects persisted last success and the scheduling jitter");

        Feed(transport,key,2);
        DateTime due=first.AddHours(12).AddMinutes(15);
        restarted.Check(true,due,CancellationToken.None);
        Check(transport.Requests.Count==3&&restarted.StateForTests.LastSuccessUtc==due,"automatic check runs at the scheduled time");

        Feed(transport,key,3);
        restarted.Check(false,due.AddSeconds(1),CancellationToken.None);
        Check(activation.Commits==2&&transport.Requests.Count==6,"manual check remains independent of the automatic schedule");
    }
    static void MirrorFailover(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        const string name=DevicePackTrust.PointerName;
        string cloud=DevicePackTrust.CloudflareMirror,pages=DevicePackTrust.PagesMirror,github=DevicePackTrust.GitHub;
        var http=new Http();
        var manager=Manager(Path.Combine(root,"cloudflare-source"),http,new Activation(),keys);
        Feed(http,key,1);
        manager.Check(false,Now,CancellationToken.None);
        Check(http.Requests.Count==3&&http.Requests.All(uri=>uri.AbsoluteUri.StartsWith(cloud,StringComparison.Ordinal))&&
            manager.StateForTests.Current.Source=="mirror"&&manager.StateForTests.Current.MirrorSource=="cloudflare"&&
            manager.Diagnostic.Contains("来源：Cloudflare"),"Cloudflare serves the complete signed pair and records its origin");
        {
            http=new Http();
            http.Add(cloud+name,delegate{throw new IOException("nxdomain");});
            Feed(http,key,1,pages);
            var pagesManager=Manager(Path.Combine(root,"pages-failover"),http,new Activation(),keys);
            pagesManager.Check(false,Now,CancellationToken.None);
            Check(http.Requests.Count==4&&http.Requests[0].AbsoluteUri==cloud+name&&http.Requests[1].AbsoluteUri==pages+name&&
                pagesManager.StateForTests.Current.MirrorSource=="cloudflare"&&pagesManager.Diagnostic.Contains("来源：Cloudflare"),
                "Pages mirror seamlessly takes over as Cloudflare origin when primary custom domain is unavailable");
        }
        foreach(string failure in new[]{"429","503","connect","deadline","signature"}){
            string path=Path.Combine(root,"cloudflare-fails-"+failure);
            http=new Http();
            var activation=new Activation();
            manager=Manager(path,http,activation,keys);
            var deadlineSeen=false;
            if(failure=="deadline"){
                http.Add(cloud+name,delegate(CancellationToken token){
                    deadlineSeen=token.WaitHandle.WaitOne(10000);
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException();
                });
            }else if(failure=="connect"){
                http.Add(cloud+name,delegate{throw new IOException("offline fixture");});
            }else if(failure=="signature"){
                Feed(http,key,1,cloud,sig:Sign(Bytes(Pack(2)),key));
            }else{
                http.Add(cloud+name,new byte[0],Int32.Parse(failure));
            }
            http.Add(pages+name,delegate{throw new IOException("offline fixture");});
            Feed(http,key,1,github);
            var watch=Stopwatch.StartNew();
            manager.Check(false,Now,CancellationToken.None);
            int githubIndex=(failure=="signature"?3:1)+1;
            Check(http.Requests.Count==githubIndex+3&&http.Requests[0].AbsoluteUri==cloud+name&&
                http.Requests[githubIndex].AbsoluteUri==github+name&&activation.Commits==1&&
                manager.Diagnostic.Contains("来源：GitHub"),"Cloudflare "+failure+" tries Pages then GitHub without Deno");
            if(failure=="deadline")Check(deadlineSeen&&watch.Elapsed.TotalSeconds>=4&&watch.Elapsed.TotalSeconds<10,"Cloudflare attempt has a five-second deadline");
            if(failure=="signature")Check(manager.StateForTests.LastRejection=="pack_signature_invalid"&&
                manager.StateForTests.Current.MirrorSource==null,"invalid Cloudflare signature cannot activate");
            var reload=Manager(path,new Http(),new Activation(),keys);
            using(var lease=reload.OpenForStart())Check(lease!=null&&lease.Document.Version==1&&reload.Diagnostic.Contains("来源：GitHub"),"reloaded GitHub state preserves origin");
        }
        foreach(string location in new[]{pages+name,cloud+"unrelated.json",cloud+name+"?redirect=1"}){
            http=new Http();
            http.Add(cloud+name,new byte[0],302,location);
            Reject(()=>DevicePackNetwork.Fetch(http,cloud,name,4096,CancellationToken.None),"Cloudflare mirror refuses redirect outside its exact asset");
            Check(http.Requests.Count==1,"Cloudflare redirect was never requested");
        }
    }
    sealed class NonSeekableStream:Stream {
        readonly byte[] data;int offset;
        internal NonSeekableStream(byte[] bytes){data=bytes;}
        public override bool CanRead {get{return true;}}
        public override bool CanSeek {get{return false;}}
        public override bool CanWrite {get{return false;}}
        public override long Length {get{throw new NotSupportedException();}}
        public override long Position {get{throw new NotSupportedException();}set{throw new NotSupportedException();}}
        public override void Flush(){}
        public override int Read(byte[] buffer,int index,int count){int take=Math.Min(count,data.Length-offset);if(take<=0)return 0;Buffer.BlockCopy(data,offset,buffer,index,take);offset+=take;return take;}
        public override long Seek(long o,SeekOrigin origin){throw new NotSupportedException();}
        public override void SetLength(long value){throw new NotSupportedException();}
        public override void Write(byte[] buffer,int index,int count){throw new NotSupportedException();}
    }
    static void BoundedLeaseReadAndCleanupSafety(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        Reject(()=>DevicePackLease.ReadBounded(null,16),"null stream rejected");
        Reject(()=>DevicePackLease.ReadBounded(new MemoryStream(new byte[]{1}),0),"non-positive limit rejected");
        Reject(()=>DevicePackLease.ReadBounded(new MemoryStream(new byte[0]),16),"empty seekable stream rejected");
        Reject(()=>DevicePackLease.ReadBounded(new MemoryStream(new byte[17]),16),"oversized seekable stream rejected");
        Reject(()=>DevicePackLease.ReadBounded(new NonSeekableStream(new byte[0]),16),"empty non-seekable stream rejected");
        Reject(()=>DevicePackLease.ReadBounded(new NonSeekableStream(new byte[17]),16),"oversized non-seekable stream rejected inside bounded read loop");
        byte[] exact=DevicePackLease.ReadBounded(new NonSeekableStream(new byte[]{1,2,3,4}),4);
        Check(exact.Length==4&&exact[3]==4,"exact-limit non-seekable stream succeeds");

        string dir=Path.Combine(root,"lease-dispose");Directory.CreateDirectory(dir);
        string packPath=Path.Combine(dir,"device-pack-v1-1.json");
        byte[] raw=Bytes(Pack(1)),sig=Sign(raw,key);
        DevicePackManager.Write(packPath,raw);
        DevicePackManager.Write(packPath+".sig",sig);
        var lease=DevicePackLease.Open(packPath,keys);
        lease.Dispose();
        lease.Dispose();
        using(var probe=new FileStream(packPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){}
        Check(true,"DevicePackLease.Dispose is idempotent and releases file locks");

        bool nullRejected=false;
        try{DevicePackManager.Write(Path.Combine(dir,"null.bin"),null);}catch(ArgumentNullException){nullRejected=true;}
        Check(nullRejected,"DevicePackManager.Write rejects null payload");

        string blockingDir=Path.Combine(dir,"target-dir");Directory.CreateDirectory(blockingDir);
        bool dirWriteFailed=false;
        try{DevicePackManager.Write(blockingDir,new byte[]{1,2,3});}catch(Exception){dirWriteFailed=true;}
        Check(dirWriteFailed&&Directory.GetFiles(dir,".pack-*.tmp").Length==0,"failed Write against directory target cleans up temporary file");

        // DevicePackNetwork input validation & null response/body guards
        bool nullTransport=false;try{DevicePackNetwork.Fetch(null,DevicePackTrust.GitHub,DevicePackTrust.PointerName,1024,CancellationToken.None);}catch(ArgumentNullException){nullTransport=true;}
        Check(nullTransport,"DevicePackNetwork.Fetch rejects null transport");
        bool badLimit=false;try{DevicePackNetwork.Fetch(new Http(),DevicePackTrust.GitHub,DevicePackTrust.PointerName,0,CancellationToken.None);}catch(ArgumentOutOfRangeException){badLimit=true;}
        Check(badLimit,"DevicePackNetwork.Fetch rejects non-positive limit");
        bool badSource=false;try{DevicePackNetwork.Fetch(new Http(),"not-a-uri",DevicePackTrust.PointerName,1024,CancellationToken.None);}catch(InvalidDataException ex){badSource=ex.Message=="pack_source";}
        Check(badSource,"DevicePackNetwork.Fetch rejects disallowed source before Uri parsing");
        bool badFile=false;try{DevicePackNetwork.Fetch(new Http(),DevicePackTrust.GitHub,"bad\nfile.json",1024,CancellationToken.None);}catch(InvalidDataException ex){badFile=ex.Message=="pack_url";}
        Check(badFile,"DevicePackNetwork.Fetch rejects control chars in filename");
        var nullBodyHttp=new Http();
        nullBodyHttp.Add(DevicePackTrust.GitHub+DevicePackTrust.PointerName,delegate{return new UpdateResponse(200,null,0,null,null);});
        bool nullBodyRejected=false;try{DevicePackNetwork.Fetch(nullBodyHttp,DevicePackTrust.GitHub,DevicePackTrust.PointerName,1024,CancellationToken.None);}catch(InvalidDataException ex){nullBodyRejected=ex.Message=="pack_download_truncated";}
        Check(nullBodyRejected,"DevicePackNetwork.Fetch rejects HTTP 200 with null body as InvalidDataException");

        // DevicePackController null-manager guard and idempotent disposal
        bool nullManager=false;try{using(new DevicePackController(null)){}}catch(ArgumentNullException){nullManager=true;}
        Check(nullManager,"DevicePackController rejects null manager");
        var ctrlManager=Manager(Path.Combine(root,"ctrl-dispose"),new Http(),new Activation(),keys);
        var ctrl=new DevicePackController(ctrlManager);
        ctrl.Dispose();
        ctrl.Dispose();
        ctrl.Check(false);
        Check(true,"DevicePackController.Dispose is idempotent and ignores subsequent Check calls");

        // DevicePackValidation / PackJson / DevicePackTrust null, lone-surrogate, and invalid UTF-8 guards
        Reject(()=>DevicePackValidation.Validate(null),"DevicePackValidation.Validate rejects null bytes as InvalidDataException");
        Reject(()=>DevicePackPointer.Parse(null),"DevicePackPointer.Parse rejects null bytes as InvalidDataException");
        Reject(()=>PackJson.Parse(null),"PackJson.Parse rejects null bytes as InvalidDataException");
        Reject(()=>PackJson.Parse(new byte[]{0xFF,0xFE}),"PackJson.Parse maps invalid UTF-8 to InvalidDataException");
        Reject(()=>PackJson.Parse(Bytes("\"\\uD800\"")),"PackJson.ReadString rejects lone high surrogate");
        Reject(()=>PackJson.Parse(Bytes("\"\\uDC00\"")),"PackJson.ReadString rejects lone low surrogate");
        Reject(()=>PackJson.Parse(Bytes("\"\\uD800x\"")),"PackJson.ReadString rejects high surrogate followed by non-surrogate");
        Check((string)PackJson.Parse(Bytes("\"\\uD83D\\uDE00\""))=="\uD83D\uDE00","PackJson.ReadString accepts valid UTF-16 surrogate pair");
        Reject(()=>DevicePackTrust.Verify(raw,sig,null),"DevicePackTrust.Verify rejects null keys dictionary as InvalidDataException");
        Reject(()=>DevicePackTrust.Verify(raw,new byte[]{0xFF,0xFE},keys),"DevicePackTrust.Verify maps non-UTF-8 signature to InvalidDataException");
        bool hashNullRejected=false;try{DevicePackTrust.Hash(null);}catch(ArgumentNullException){hashNullRejected=true;}
        Check(hashNullRejected,"DevicePackTrust.Hash rejects null input");

        // LockTrial malformed path normalization to pack_trial_path
        var trialMgr=Manager(Path.Combine(root,"lock-trial-bad-paths"),new Http(),new Activation(),keys);
        foreach(string badTrial in new string[]{null,"","   ","bad|name?.json","C:\\a:b\\c.json"}){
            bool trialPathRejected=false;
            try{trialMgr.LockTrial(badTrial);}catch(InvalidDataException ex){trialPathRejected=ex.Message=="pack_trial_path";}
            Check(trialPathRejected,"LockTrial maps malformed path to InvalidDataException(pack_trial_path)");
        }

        // EngineFailed DateTime.MaxValue overflow guard & -5s NTP rollback tolerance
        {
            var maxHttp=new Http();var maxAct=new Activation();
            DateTime nearMax=DateTime.SpecifyKind(DateTime.MaxValue.AddMinutes(-2),DateTimeKind.Utc);
            var maxMgr=DevicePackManager.ForTests(Path.Combine(root,"engine-failed-maxdate"),maxHttp,maxAct.Run,nearMax,keys);
            Feed(maxHttp,key,1);
            maxMgr.Check(false,nearMax,CancellationToken.None);
            Check(!maxMgr.EngineFailed(1,DateTime.SpecifyKind(DateTime.MaxValue.AddMinutes(-1),DateTimeKind.Utc))&&maxMgr.StateForTests.Failures==1,"EngineFailed near DateTime.MaxValue does not overflow");
            Check(!maxMgr.EngineFailed(1,nearMax.AddSeconds(-3))&&maxMgr.StateForTests.Failures==2,"EngineFailed tolerates minor <=5s backward NTP skew");
            Check(!maxMgr.EngineFailed(1,nearMax.AddSeconds(-6))&&maxMgr.StateForTests.Failures==2,"EngineFailed ignores rollback beyond 5s tolerance");
        }

        // AutomaticCheckDue -5s NTP rollback tolerance (startup and post-check)
        {
            var skewHttp=new Http();var skewAct=new Activation();
            var skewMgr=DevicePackManager.ForTests(Path.Combine(root,"auto-check-ntp-skew"),skewHttp,skewAct.Run,Now,keys,0);
            skewMgr.Check(true,Now.AddSeconds(-3),CancellationToken.None);
            Check(skewHttp.Requests.Count==0,"AutomaticCheckDue ignores minor <=5s startup clock rollback");
            Feed(skewHttp,key,1);
            skewMgr.Check(true,Now.AddSeconds(-6),CancellationToken.None);
            Check(skewHttp.Requests.Count==3&&skewMgr.StateForTests.Current.Version==1,"AutomaticCheckDue allows check on >5s startup clock rollback");
            int reqsAfterFirst=skewHttp.Requests.Count;
            skewMgr.Check(true,Now.AddSeconds(-9),CancellationToken.None);
            Check(skewHttp.Requests.Count==reqsAfterFirst,"AutomaticCheckDue ignores minor <=5s post-check clock rollback");
            skewMgr.Check(true,Now.AddSeconds(-12),CancellationToken.None);
            Check(skewHttp.Requests.Count>reqsAfterFirst,"AutomaticCheckDue triggers check on >5s post-check clock rollback");
        }

        // RejectionCodes includes pack_families_loader from DevicePackValidation
        {
            var famHttp=new Http();var famAct=new Activation();
            var famMgr=Manager(Path.Combine(root,"families-loader-rejection"),famHttp,famAct,keys);
            byte[] famRaw=Bytes(Pack(1).Replace("\"disabled\":[]","\"disabled\":[],\"families\":[]"));
            foreach(string source in DevicePackTrust.Sources)Feed(famHttp,key,1,source,famRaw,Sign(famRaw,key));
            famMgr.Check(false,Now,CancellationToken.None);
            Check(famMgr.StateForTests.LastRejection=="pack_families_loader"&&famMgr.Diagnostic.Contains("上次拒绝：pack_families_loader"),"pack_families_loader is classified as a validation rejection");
        }

        // Shutdown cancellation during trial activation must not permanently quarantine a verified pack
        {
            var cancelHttp=new Http();
            bool cancelOnce=true;
            var cancelMgr=DevicePackManager.ForTests(Path.Combine(root,"cancel-no-quarantine"),cancelHttp,delegate(string stage,long ver,Func<string> promote,CancellationToken token){
                if(cancelOnce){cancelOnce=false;throw new OperationCanceledException("simulated app shutdown");}
                promote();return true;
            },Now,keys);
            Feed(cancelHttp,key,1);
            cancelMgr.Check(false,Now,CancellationToken.None);
            Check(cancelMgr.StateForTests.Result=="pack_cancelled"&&cancelMgr.StateForTests.Quarantine.Count==0&&cancelMgr.StateForTests.Current==null,"cancelling trial activation records pack_cancelled without quarantining the verified version");
            Feed(cancelHttp,key,1);
            cancelMgr.Check(false,Now.AddMinutes(1),CancellationToken.None);
            Check(cancelMgr.StateForTests.Result=="pack_enabled"&&cancelMgr.StateForTests.Current!=null&&cancelMgr.StateForTests.Current.Version==1,"verified pack can still activate cleanly on retry after prior cancellation");
        }
    }
    static bool HasCjk(string text){foreach(char c in text)if(c>='\u3000'&&c<='\u9fff'||c>='\uff00'&&c<='\uffef')return true;return false;}
    static DevicePackManager Upgraded(string directory,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        var http=new Http();var manager=Manager(directory,http,new Activation(),keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);Feed(http,key,2);manager.Check(false,Now.AddMinutes(1),CancellationToken.None);
        Check(manager.StateForTests.Current.Version==2&&manager.StateForTests.Previous.Version==1,"hardening fixture has current v2 and previous v1");return manager;
    }
    static void Hardening(string root,RSACryptoServiceProvider key,IDictionary<string,string> keys){
        // (6) Pointer isolation: this client reads only the v2 pointer; the frozen v1 pointer is never requested.
        Check(DevicePackTrust.PointerName=="device-pack-v2-latest.json"&&DevicePackTrust.LegacyPointerName=="device-pack-v1-latest.json","client pointer is device-pack-v2-latest.json");
        {
            var http=new Http();var manager=Manager(Path.Combine(root,"h-pointer"),http,new Activation(),keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);
            Check(http.Requests[0].AbsoluteUri==DevicePackTrust.CloudflareMirror+"device-pack-v2-latest.json"&&!http.Requests.Any(u=>u.AbsoluteUri.Contains("device-pack-v1-latest.json"))&&manager.StateForTests.Current.Version==1,"check fetches v2 pointer only");
        }
        // (1) Transient failures never quarantine.
        {
            var http=new Http();var activation=new Activation();var manager=Manager(Path.Combine(root,"h-transient-io"),http,activation,keys);
            foreach(string source in DevicePackTrust.Sources){http.Add(source+DevicePackTrust.PointerName,Bytes(Pointer(1,Bytes(Pack(1)))));http.Add(source+"device-pack-v1-1.json",delegate{throw new IOException("reset");});}
            manager.Check(false,Now,CancellationToken.None);
            Check(manager.StateForTests.Quarantine.Count==0&&manager.StateForTests.RetrySha256==null&&manager.StateForTests.LastRejection==null&&activation.Trials==0,"asset I/O failure neither quarantines nor backs off");
            Feed(http,key,1);manager.Check(false,Now.AddMinutes(1),CancellationToken.None);Check(manager.StateForTests.Current.Version==1,"pack activates on the next check after transient I/O");
        }
        {
            var http=new Http();var manager=DevicePackManager.ForTests(Path.Combine(root,"h-io-trial"),http,delegate(string s,long v,Func<string> c,CancellationToken t){throw new IOException("pack_engine_stop_failed");},Now,keys);
            Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);
            Check(manager.StateForTests.Quarantine.Count==0&&manager.StateForTests.LastFailure=="pack_engine_stop_failed"&&manager.StateForTests.LastRejection==null,"engine stop/IO failure during trial is not a pack verdict");
        }
        {
            string directory=Path.Combine(root,"h-locked-current");var manager=Upgraded(directory,key,keys);
            using(new FileStream(Path.Combine(directory,"current","device-pack-v1-2.json"),FileMode.Open,FileAccess.Read,FileShare.None)){
                using(var lease=manager.OpenForStart())Check(lease!=null&&lease.Document.Version==1,"locked current starts the previous pack for this run");
                var st=manager.StateForTests;Check(st.Current.Version==2&&st.Previous.Version==1&&st.Quarantine.Count==0,"locked current keeps state and quarantines nothing");
            }
            using(var lease=manager.OpenForStart())Check(lease!=null&&lease.Document.Version==2,"current is used again once the lock is gone");
        }
        {
            string directory=Path.Combine(root,"h-unresponsive");var manager=Upgraded(directory,key,keys);
            manager.StartupRejected(2,false);var st=manager.StateForTests;
            Check(st.Current.Version==1&&st.Quarantine.Count==0&&st.Result=="pack_engine_unresponsive"&&st.RetrySha256==DevicePackTrust.Hash(Bytes(Pack(2)))&&st.HighestAcceptedVersion==2,"unresponsive engine rolls back with backoff, no quarantine");
            var http=new Http();var activation=new Activation();var retry=Manager(directory,http,activation,keys);BothPointers(http,2,Bytes(Pack(2)));
            DateTime real=DateTime.UtcNow;retry.Check(false,real.AddHours(2),CancellationToken.None);Check(retry.StateForTests.Result=="pack_retry_backoff"&&activation.Trials==0&&http.Requests.Count==1&&retry.StateForTests.LastFailure==null,"backoff blocks an immediate retry with one pointer request");
            Feed(http,key,2);retry.Check(false,real.AddHours(25),CancellationToken.None);st=retry.StateForTests;
            Check(st.Current.Version==2&&st.RetrySha256==null&&activation.Commits==1,"same signed pack is retried after the backoff");
        }
        // (2) A failed rollback never quarantines Previous (no new+old double kill).
        {
            string directory=Path.Combine(root,"h-rollback-damaged");var manager=Upgraded(directory,key,keys);
            File.WriteAllText(Path.Combine(directory,"previous","device-pack-v1-1.json"),"damaged");
            manager.StartupRejected(2,true);var st=manager.StateForTests;
            Check(st.Quarantine.Count==1&&st.Quarantine[0].Version==2&&!st.Quarantine.Any(x=>x.Version==1)&&st.Current==null,"engine refusal quarantines v2 only; damaged previous is not quarantined");
            var http=new Http();var activation=new Activation();var retry=Manager(directory,http,activation,keys);BothPointers(http,1,Bytes(Pack(1)));retry.Check(false,Now.AddHours(1),CancellationToken.None);
            Check(retry.StateForTests.Result=="pack_rollback_refused","downgrade below the floor stays refused after rollback");
        }
        {
            string directory=Path.Combine(root,"h-rollback-locked");var manager=Upgraded(directory,key,keys);
            using(new FileStream(Path.Combine(directory,"previous","device-pack-v1-1.json"),FileMode.Open,FileAccess.Read,FileShare.None))manager.StartupRejected(2,true);
            var st=manager.StateForTests;Check(st.Current==null&&st.Previous!=null&&st.Previous.Version==1&&!st.Quarantine.Any(x=>x.Version==1),"locked previous is kept, not quarantined");
            using(var lease=manager.OpenForStart())Check(lease!=null&&lease.Document.Version==1&&manager.StateForTests.Current.Version==1,"kept previous is restored at the next start");
        }
        // (3) Failures is capped and abnormal stored values recover without discarding the state.
        foreach(int stored in new[]{999,-7,4}){
            string directory=Path.Combine(root,"h-failures-"+stored.ToString().Replace("-","m"));var manager=Upgraded(directory,key,keys);
            var st=manager.StateForTests;st.Failures=stored;DevicePackManager.Write(Path.Combine(directory,"state.json"),Bytes(UpdateJson.Text(st)));
            var reload=Manager(directory,new Http(),new Activation(),keys);
            Check(reload.StateForTests.Failures==0&&reload.StateForTests.HighestAcceptedVersion==2&&!reload.Diagnostic.Contains("pack_state_invalid"),"abnormal Failures="+stored+" is reset instead of invalidating state");
            using(var lease=reload.OpenForStart())Check(lease!=null&&lease.Document.Version==2,"state with abnormal Failures still starts current pack");
        }
        {
            string directory=Path.Combine(root,"h-failures-cap");var manager=Upgraded(directory,key,keys);DateTime enabled=manager.StateForTests.ActivatedUtc;
            Check(!manager.EngineFailed(2,enabled.AddMinutes(1))&&!manager.EngineFailed(2,enabled.AddMinutes(2))&&manager.StateForTests.Failures==2,"failures count up to the cap");
            Check(manager.EngineFailed(2,enabled.AddMinutes(3))&&manager.StateForTests.Failures==0&&manager.StateForTests.Quarantine.Count==0,"cap triggers rollback and resets the counter");
            var saved=UpdateJson.Read<DevicePackState>(File.ReadAllBytes(Path.Combine(directory,"state.json")));Check(saved.Failures>=0&&saved.Failures<=DevicePackManager.MaxFailures,"persisted Failures stays within the cap");
        }
        // (4) Quarantine by SHA-256 with TTL; same-version different digest and downgrade stay refused.
        {
            string directory=Path.Combine(root,"h-ttl");var http=new Http();var activation=new Activation {Fail=true};var manager=Manager(directory,http,activation,keys);
            Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);var st=manager.StateForTests;
            Check(st.Quarantine.Count==1&&st.Quarantine[0].Sha256==DevicePackTrust.Hash(Bytes(Pack(1)))&&st.Quarantine[0].QuarantinedUtc==Now,"refused pack is quarantined by digest with a timestamp");
            BothPointers(http,1,Bytes(Pack(1)+" "));manager.Check(false,Now.AddHours(1),CancellationToken.None);Check(manager.StateForTests.Result=="pack_version_digest_conflict"&&activation.Trials==1,"same version with a different digest stays refused");
            BothPointers(http,1,Bytes(Pack(1)));manager.Check(false,Now.AddDays(6),CancellationToken.None);Check(manager.StateForTests.Result=="pack_quarantined"&&activation.Trials==1,"exact digest stays quarantined inside the TTL");
            activation.Fail=false;Feed(http,key,1);manager.Check(false,Now.Add(DevicePackManager.QuarantineTtl).AddMinutes(1),CancellationToken.None);st=manager.StateForTests;
            Check(st.Quarantine.Count==0&&activation.Trials==2&&st.Current!=null&&st.Current.Version==1,"quarantine expires after the TTL and the pack is re-verified and loaded");
            var http2=new Http();var act2=new Activation {Fail=true};var other=Manager(Path.Combine(root,"h-ttl-other"),http2,act2,keys);Feed(http2,key,2);other.Check(false,Now,CancellationToken.None);
            act2.Fail=false;Feed(http2,key,3);other.Check(false,Now.AddMinutes(1),CancellationToken.None);Check(other.StateForTests.Current.Version==3&&other.StateForTests.Quarantine.Count==1&&other.StateForTests.Quarantine[0].Version==2,"quarantining v2 does not block a different signed v3");
        }
        foreach(bool future in new[]{false,true}){
            string directory=Path.Combine(root,"h-ttl-legacy-"+future);var http=new Http();var activation=new Activation {Fail=true};var manager=Manager(directory,http,activation,keys);
            Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);var st=manager.StateForTests;st.Quarantine[0].QuarantinedUtc=future?Now.AddYears(5):DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
            DevicePackManager.Write(Path.Combine(directory,"state.json"),Bytes(UpdateJson.Text(st)));
            var reload=Manager(directory,http,activation,keys);BothPointers(http,1,Bytes(Pack(1)));reload.Check(false,Now.AddDays(1),CancellationToken.None);
            Check(reload.StateForTests.Result=="pack_quarantined"&&reload.StateForTests.Quarantine[0].QuarantinedUtc==Now.AddDays(1),(future?"future":"missing")+" quarantine stamp restarts the TTL instead of pinning or releasing at once");
            activation.Fail=false;Feed(http,key,1);reload.Check(false,Now.AddDays(1).Add(DevicePackManager.QuarantineTtl),CancellationToken.None);
            Check(reload.StateForTests.Quarantine.Count==0&&reload.StateForTests.Current.Version==1,(future?"future":"missing")+" stamp entry is still released after the TTL");
        }
        // (5) Diagnostics follow the UI language with no hard-coded Chinese in English mode.
        {
            string directory=Path.Combine(root,"h-language");var http=new Http();var manager=Manager(directory,http,new Activation(),keys);Feed(http,key,1);manager.Check(false,Now,CancellationToken.None);
            var st=manager.StateForTests;for(int i=0;i<8;i++)st.Quarantine.Add(new DevicePackRecord {Version=100+i,Sha256=new string("23456789"[i],64),Source="github",Reason="pack_trial_failed",QuarantinedUtc=Now});
            foreach(int i in Enumerable.Range(0,8))st.Versions.Add(new DevicePackRecord {Version=100+i,Sha256=new string("23456789"[i],64),Source="github"});st.HighestAcceptedVersion=107;
            st.LastFailure="pack_timeout";st.LastRejection="pack_signature_invalid";DevicePackManager.Write(Path.Combine(directory,"state.json"),Bytes(UpdateJson.Text(st)));
            var full=Manager(directory,new Http(),new Activation(),keys);var empty=Manager(Path.Combine(root,"h-language-empty"),new Http(),new Activation(),keys);
            string previous=AtkBatteryTray.Localization.CurrentLanguage;
            try{
                AtkBatteryTray.Localization.SetLanguage("en-US");
                string en=full.Diagnostic;
                Check(!HasCjk(en)&&en.Contains("Device pack: 1")&&en.Contains("Cloudflare mirror")&&en.Contains("Quarantined versions: 100,101,102,103,104,105 (8 total)")&&en.Contains("Last failure: pack_timeout")&&en.Contains("Last rejection: pack_signature_invalid"),"English diagnostic has no hard-coded Chinese: "+en);
                Check(!HasCjk(empty.Diagnostic)&&empty.Diagnostic.StartsWith("Device pack not used")&&empty.Diagnostic.Contains("Quarantined versions: none")&&empty.Diagnostic.Contains("never"),"English no-pack diagnostic is English");
                AtkBatteryTray.Localization.SetLanguage("zh-CN");
                string zh=full.Diagnostic;
                Check(zh.Contains("型号数据包：1")&&zh.Contains("隔离版本：100,101,102,103,104,105 等8版")&&!zh.Contains("Quarantined")&&!zh.Contains("Last failure"),"Chinese diagnostic keeps the Chinese wording only");
                Check(empty.Diagnostic.StartsWith(DevicePackManager.NotUsedDiagnostic),"Chinese no-pack diagnostic unchanged");
            }finally{AtkBatteryTray.Localization.SetLanguage(previous);}
        }
    }
    [STAThread] static int Main(string[] args){
        if(args.Length>0&&args[0]=="-I")return FakeWorker(args);
        if(args.Length==1&&args[0]=="--layout-only"){try{DiagnosticLayout();Console.WriteLine("PASS "+checks+" pack diagnostic layout checks");return 0;}catch(Exception error){Console.Error.WriteLine(error);return 1;}}
        string root=Path.Combine(Path.GetFullPath(args[0]),"device-pack-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        if(args.Length==3&&args[2]=="--hardening-only"){
            // Fast loop for the WP-01 hardening cases; the full suite (no switch) still runs everything.
            try{using(var key=new RSACryptoServiceProvider(2048)){key.PersistKeyInCsp=false;Hardening(root,key,new Dictionary<string,string>{{"test",key.ToXmlString(false)}});}
                Console.WriteLine("PASS "+checks+" device-pack hardening checks");return 0;}catch(Exception error){Console.Error.WriteLine(error);Console.Error.WriteLine("Fixture retained: "+root);return 1;}
        }
        try{
            ReadyVerdicts(root);
            if(args.Length==3&&args[2]=="--ready-only"){Console.WriteLine("PASS "+checks+" device-pack ready checks");return 0;}
            Contract(args[1]);Network();
            using(var key=new RSACryptoServiceProvider(2048)){
                key.PersistKeyInCsp=false;var keys=new Dictionary<string,string>{{"test",key.ToXmlString(false)}};
                byte[] raw=Bytes(Pack(1)),sig=Sign(raw,key);DevicePackTrust.Verify(raw,sig,keys);Check(true,"temporary key verifies exact prefixed bytes");
                Reject(()=>DevicePackTrust.Verify(Bytes(Pack(1)+"\n"),sig,keys),"raw byte normalization forbidden");
                Reject(()=>DevicePackTrust.Verify(raw,Bytes(Convert.ToBase64String(key.SignData(raw,CryptoConfig.MapNameToOID("SHA256")))),keys),"unprefixed signature rejected");
                Reject(()=>DevicePackTrust.Verify(raw,Bytes(" "+Encoding.UTF8.GetString(sig)),keys),"signature is exactly one base64 line");
                Reject(()=>DevicePackSigning.Verify(raw,sig),"production keyring cannot use injected test key");
                ScheduledChecksAcrossRestarts(root,key,keys);
                MirrorFailover(root,key,keys);
                BoundedLeaseReadAndCleanupSafety(root,key,keys);
                Diagnostics(root,key,keys);SecurityAndLifecycle(root,key,keys);Hardening(root,key,keys);MissingCurrentFiles(root,key,keys);LegacyLostQuarantine(root,key,keys);SingleFlight(root,key,keys);WorkerInputEncodings(root,key,keys);Workers(root,args[1],key,keys);LinkedPaths(root,key,keys);Signer(root,args[1],key);
            }
            var card=new WirelessDevice {Name="Pack mouse",Kind="mouse",Provider="razer",ModelSource="pack"};var report=new FeedbackReport("1.3.6","Windows",new[]{card},new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[0],"型号数据包：1 | 来源：镜像");
            Check(report.FullText.Contains("型号数据包：1")&&report.FullText.Contains("来自数据包，待验证"),"feedback includes pack and card provenance");
            DiagnosticLayout();
            Console.WriteLine("PASS "+checks+" device-pack checks; fake HTTP, ephemeral keys, isolated fake engines; no hardware or production private key");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);Console.Error.WriteLine("Fixture retained: "+root);return 1;}
    }
}
