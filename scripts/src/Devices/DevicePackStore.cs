using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AtkBattery {
    internal static class DevicePackFiles {
        internal static void NoLinks(string path){
            for(string part=Path.GetFullPath(path);!String.IsNullOrEmpty(part);part=Path.GetDirectoryName(part)){
                FileAttributes attributes;
                try{attributes=File.GetAttributes(part);}catch(FileNotFoundException){continue;}catch(DirectoryNotFoundException){continue;}
                if((attributes&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(part))throw new InvalidDataException("pack_linked_path");
            }
        }
    }
    [DataContract] internal sealed class DevicePackRecord {
        [DataMember] public long Version;
        [DataMember] public string Sha256,Source,Reason;
        // Keep the existing source values readable by earlier clients.
        [DataMember(EmitDefaultValue=false)] public string MirrorSource;
        [DataMember] public int Disabled;
        // Quarantine entries only: start of the automatic release window (TTL). Older clients ignore it.
        [DataMember(EmitDefaultValue=false)] public DateTime QuarantinedUtc;
        [DataMember(EmitDefaultValue=false)] public long Loader;
        internal long EffectiveLoader {get{return Loader==0?1:Loader;}} // Existing state predates loader 2.
        internal string FileName {get{return (EffectiveLoader==2?"device-pack-v2-":"device-pack-v1-")+Version.ToString(CultureInfo.InvariantCulture)+".json";}}
    }
    [DataContract] internal sealed class DevicePackState {
        [DataMember] public int Schema=1;
        [DataMember] public long HighestAcceptedVersion;
        [DataMember] public List<DevicePackRecord> Versions=new List<DevicePackRecord>();
        [DataMember] public List<DevicePackRecord> Quarantine=new List<DevicePackRecord>();
        [DataMember] public DevicePackRecord Current,Previous;
        [DataMember] public DateTime LastCheckUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc),LastSuccessUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc),ActivatedUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
        [DataMember] public string LastSource,Result,LastRejection,LastFailure;
        [DataMember] public int Failures;
        // Transient-failure backoff: the exact digest that crashed/timed out is not retried before RetryAfterUtc.
        [DataMember(EmitDefaultValue=false)] public string RetrySha256;
        [DataMember(EmitDefaultValue=false)] public DateTime RetryAfterUtc;
    }
    // A signed pair remains write/delete locked until the engine's ready reply.
    // The worker then owns an immutable in-memory snapshot (including children).
    internal sealed class DevicePackLease:IDisposable {
        internal string Path;internal byte[] Raw,Signature;internal DevicePackRecord Record;internal DevicePackDocument Document;
        FileStream json,sig;
        internal static DevicePackLease Open(string path,IDictionary<string,string> keys){
            var lease=new DevicePackLease {Path=path};
            try{
                DevicePackFiles.NoLinks(path);DevicePackFiles.NoLinks(path+".sig");
                lease.json=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                lease.sig=new FileStream(path+".sig",FileMode.Open,FileAccess.Read,FileShare.Read);
                lease.Raw=Read(lease.json,DevicePackTrust.MaxPackBytes);lease.Signature=Read(lease.sig,DevicePackTrust.MaxMetadataBytes);
                DevicePackTrust.Verify(lease.Raw,lease.Signature,keys);lease.Document=DevicePackValidation.Validate(lease.Raw);return lease;
            }catch{lease.Dispose();throw;}
        }
        static byte[] Read(FileStream stream,int limit){return ReadBounded(stream,limit);}
        internal static byte[] ReadBounded(Stream stream,int limit){
            if(stream==null||limit<1)throw new InvalidDataException("pack_file_size");
            if(stream.CanSeek&&(stream.Length<1||stream.Length>limit))throw new InvalidDataException("pack_file_size");
            using(var memory=new MemoryStream()){
                byte[] buffer=new byte[8192];int count;long total=0;
                while((count=stream.Read(buffer,0,buffer.Length))!=0){
                    total+=count;
                    if(total>limit)throw new InvalidDataException("pack_file_size");
                    memory.Write(buffer,0,count);
                }
                if(total<1)throw new InvalidDataException("pack_file_size");
                return memory.ToArray();
            }
        }
        public void Dispose(){try{if(json!=null){json.Dispose();json=null;}}finally{if(sig!=null){sig.Dispose();sig=null;}}}
    }
    internal sealed class DevicePackManager {
        internal const string NotUsedDiagnostic="未使用型号数据包";
        static readonly HashSet<string> RejectionCodes=new HashSet<string>((
            "pack_const pack_datetime pack_digest_mismatch pack_download_size pack_duplicate_key pack_entry_limit pack_enum pack_families_loader pack_file_size pack_integer pack_integer_range "+
            "pack_json pack_json_escape pack_linked_path pack_local_identity pack_missing_field pack_non_printable pack_previous_invalid pack_profile_revision pack_quarantined "+
            "pack_ready_rejected pack_redirect pack_rollback_refused pack_schema_missing pack_schema_type pack_signature_format pack_signature_invalid pack_signature_size pack_size "+
            "pack_source pack_string_format pack_string_length pack_trial_failed pack_trial_path pack_unknown_field pack_unknown_key pack_url pack_version_digest_conflict pack_version_mismatch "+
            "pointer_fields pointer_format pointer_loader pointer_size pointer_value").Split(' '),StringComparer.Ordinal);
        static readonly HashSet<string> ResultCodes=new HashSet<string>((
            "pack_cancelled pack_check_failed pack_checking pack_crash_rollback pack_current_missing pack_download_truncated pack_enabled pack_engine_stop_failed pack_engine_unresponsive pack_network_failed pack_not_found "+
            "pack_retry_backoff pack_startup_failed pack_startup_rollback pack_state pack_state_active pack_state_duplicate pack_state_field pack_state_floor pack_state_full pack_state_invalid pack_state_missing "+
            "pack_state_quarantine pack_state_record pack_status_write_failed pack_storage_failed pack_timeout pack_trial_stop_failed pack_trial_timeout pack_unchanged").Split(' '),StringComparer.Ordinal);
        // Only these codes prove the signed pack content itself is unusable (schema, signature, protocol or the
        // engine's explicit load verdict). Network, timeout, process exit and local storage problems never quarantine.
        static readonly HashSet<string> PackFaultCodes=new HashSet<string>((
            "pack_const pack_datetime pack_duplicate_key pack_entry_limit pack_enum pack_families_loader pack_integer pack_integer_range pack_json pack_json_escape "+
            "pack_missing_field pack_non_printable pack_profile_revision pack_ready_rejected pack_schema_missing pack_schema_type pack_signature_format pack_signature_invalid "+
            "pack_signature_size pack_size pack_string_format pack_string_length pack_trial_failed pack_unknown_field pack_unknown_key pack_version_mismatch").Split(' '),StringComparer.Ordinal);
        internal static bool IsPackFault(string reason){return reason!=null&&PackFaultCodes.Contains(reason);}
        internal const int MaxFailures=3;
        internal static readonly TimeSpan QuarantineTtl=TimeSpan.FromDays(7),RetryBackoff=TimeSpan.FromHours(24);
        static bool BacksOff(string reason){return reason=="pack_crash_rollback"||reason=="pack_engine_unresponsive"||reason=="pack_trial_timeout";}
        readonly object gate=new object();readonly string root;readonly IUpdateTransport http;readonly IDictionary<string,string> keys;
        readonly Func<string,long,Func<string>,CancellationToken,bool> activate;readonly DateTime started;readonly int checkJitterMinutes;
        DevicePackState state=new DevicePackState();bool valid=true;static int checking;
        internal static DateTime NormalizeUtc(DateTime value){
            if(value==DateTime.MinValue)return DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
            if(value.Kind==DateTimeKind.Utc)return value;
            if(value.Kind==DateTimeKind.Unspecified)return DateTime.SpecifyKind(value,DateTimeKind.Utc);
            if(value<=DateTime.MinValue.AddDays(1)||value>=DateTime.MaxValue.AddDays(-1))return DateTime.SpecifyKind(value,DateTimeKind.Utc);
            return value.ToUniversalTime();
        }
        internal DevicePackManager(string directory,IUpdateTransport transport,Func<string,long,Func<string>,CancellationToken,bool> activation,DateTime start)
            :this(directory,transport,activation,start,DevicePackTrust.Keys(),new Random().Next(61)){}
        DevicePackManager(string directory,IUpdateTransport transport,Func<string,long,Func<string>,CancellationToken,bool> activation,DateTime start,IDictionary<string,string> trust,int jitterMinutes){
            root=Path.GetFullPath(directory);http=transport;activate=activation;started=NormalizeUtc(start);keys=trust;checkJitterMinutes=jitterMinutes;
            try{
                DevicePackFiles.NoLinks(root);foreach(string slot in new[]{"current","previous","staging"})DevicePackFiles.NoLinks(Path.Combine(root,slot));
                string path=Path.Combine(root,"state.json");DevicePackFiles.NoLinks(path);
                if(File.Exists(path)){
                    byte[] bytes=UpdateJson.ReadBytes(path,4*1024*1024);var data=PackJson.Object(PackJson.Parse(bytes));
                    foreach(string field in new[]{"Schema","HighestAcceptedVersion","Versions","Quarantine","Current","Previous","LastCheckUtc","LastSuccessUtc","ActivatedUtc","Failures"})if(!data.ContainsKey(field))throw new InvalidDataException("pack_state_field");
                    state=UpdateJson.Read<DevicePackState>(bytes);ValidateState();
                    // Older clients also stored transport failures as rejections.
                    if(!String.IsNullOrEmpty(state.LastRejection)&&!RejectionCodes.Contains(state.LastRejection)){
                        if(state.LastRejection=="pack_http_404"){if(state.Result=="pack_http_404")state.Result="pack_not_found";}
                        else state.LastFailure=SafeResult(state.LastRejection);
                        state.LastRejection=null;
                    }
                }else if(Directory.Exists(Path.Combine(root,"current"))&&Directory.GetFileSystemEntries(Path.Combine(root,"current")).Length!=0||Directory.Exists(Path.Combine(root,"previous"))&&Directory.GetFileSystemEntries(Path.Combine(root,"previous")).Length!=0)throw new InvalidDataException("pack_state_missing");
            }catch(Exception ex){SafeDiagnostic.Transition("device_pack","init_state:"+ex.GetType().Name);state=new DevicePackState {Result="pack_state_invalid"};valid=false;}
        }
#if DEVICE_PACK_TESTS
        internal static DevicePackManager ForTests(string directory,IUpdateTransport transport,Func<string,long,Func<string>,CancellationToken,bool> activation,DateTime start,IDictionary<string,string> trust,int jitterMinutes=0){return new DevicePackManager(directory,transport,activation,start,trust,jitterMinutes);}
        internal DevicePackState StateForTests {get{lock(gate)return UpdateJson.Read<DevicePackState>(Encoding.UTF8.GetBytes(UpdateJson.Text(state)));}}
#endif
        void ValidateRecord(DevicePackRecord record){
            if(record==null||record.Loader<0||record.Loader>2||record.Version<1||record.Version>9999999999L||!Regex.IsMatch(record.Sha256??"",@"\A[a-f0-9]{64}\z")||
                (record.Source!="mirror"&&record.Source!="github")||record.Disabled<0||record.Disabled>2000||
                record.MirrorSource!=null&&(record.Source!="mirror"||record.MirrorSource!="cloudflare"))throw new InvalidDataException("pack_state_record");
        }
        void ValidateState(){
            if(state==null||state.Schema!=1||state.HighestAcceptedVersion<0||state.HighestAcceptedVersion>9999999999L||state.Versions==null||state.Quarantine==null)throw new InvalidDataException("pack_state");
            // An out-of-range crash counter is recoverable: reset it instead of discarding the whole state (and its rollback
            // floor); a lost counter must not force an instant rollback either.
            if(state.Failures<0||state.Failures>MaxFailures){SafeDiagnostic.Transition("device_pack","failures_reset");state.Failures=0;}
            if(state.RetrySha256!=null&&!Regex.IsMatch(state.RetrySha256,@"\A[a-f0-9]{64}\z")){state.RetrySha256=null;state.RetryAfterUtc=default(DateTime);}
            var seen=new HashSet<long>();foreach(var record in state.Versions){ValidateRecord(record);if(!seen.Add(record.Version))throw new InvalidDataException("pack_state_duplicate");}
            if(state.HighestAcceptedVersion>0&&!seen.Contains(state.HighestAcceptedVersion))throw new InvalidDataException("pack_state_floor");
            foreach(var record in state.Quarantine){ValidateRecord(record);if(!Known(record))throw new InvalidDataException("pack_state_quarantine");}
            foreach(var record in new[]{state.Current,state.Previous})if(record!=null){ValidateRecord(record);if(!Known(record)||record.Version>state.HighestAcceptedVersion)throw new InvalidDataException("pack_state_active");}
        }
        bool Known(DevicePackRecord record){return state.Versions.Exists(delegate(DevicePackRecord value){return value.Version==record.Version&&value.Sha256==record.Sha256;});}
        // Quarantine matches the exact signed content (version + SHA-256). Same-version/different-digest and
        // downgrades stay refused by Candidate through the pinned Versions list and HighestAcceptedVersion.
        bool Quarantined(DevicePackRecord record){return record!=null&&state.Quarantine.Exists(delegate(DevicePackRecord value){return value.Version==record.Version&&String.Equals(value.Sha256,record.Sha256,StringComparison.Ordinal);});}
        bool ReleaseExpiredHolds(DateTime now){
            bool changed=false;
            if(state.RetrySha256!=null){
                DateTime until=NormalizeUtc(state.RetryAfterUtc);
                // Expired, or implausibly far ahead (clock moved back): retry is allowed again.
                if(now>=until||until-now>RetryBackoff+TimeSpan.FromDays(1)){state.RetrySha256=null;state.RetryAfterUtc=default(DateTime);changed=true;}
            }
            foreach(var record in state.Quarantine){
                DateTime stamp=NormalizeUtc(record.QuarantinedUtc);
                // A missing or future stamp (clock moved back) restarts the window instead of pinning the entry forever.
                if(stamp==DateTime.MinValue||(stamp-now).TotalDays>1){record.QuarantinedUtc=now;changed=true;}
            }
            int removed=state.Quarantine.RemoveAll(delegate(DevicePackRecord record){return now-NormalizeUtc(record.QuarantinedUtc)>=QuarantineTtl;});
            if(removed>0)SafeDiagnostic.Transition("device_pack","quarantine_expired:"+removed.ToString(CultureInfo.InvariantCulture));
            return changed||removed>0;
        }
        string Slot(string slot,DevicePackRecord record){string path=UpdatePaths.Resolve(root,slot+"/"+record.FileName);DevicePackFiles.NoLinks(path);return path;}
        void Save(){
            if(!valid)throw new InvalidDataException("pack_state_invalid");
            byte[] bytes=Encoding.UTF8.GetBytes(UpdateJson.Text(state));if(bytes.Length>4*1024*1024)throw new InvalidDataException("pack_state_full");Write(Path.Combine(root,"state.json"),bytes);
        }
        internal static void Write(string path,byte[] bytes){
            if(bytes==null)throw new ArgumentNullException("bytes");
            string fullPath=Path.GetFullPath(path);
            DevicePackFiles.NoLinks(fullPath);string directory=Path.GetDirectoryName(fullPath);
            if(String.IsNullOrEmpty(directory))throw new InvalidDataException("pack_storage_failed");
            Directory.CreateDirectory(directory);DevicePackFiles.NoLinks(directory);
            string temp=Path.Combine(directory,".pack-"+Guid.NewGuid().ToString("N")+".tmp");
            try{using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(bytes,0,bytes.Length);file.Flush(true);}
                DevicePackFiles.NoLinks(fullPath);AtomicText.ReplaceFile(temp,fullPath);
            }finally{try{DevicePackFiles.NoLinks(temp);if(File.Exists(temp))File.Delete(temp);}catch(Exception ex){SafeDiagnostic.Transition("device_pack","cleanup_temp:"+ex.GetType().Name);}}
        }
        void Pair(string slot,DevicePackRecord record,byte[] raw,byte[] sig){Write(Slot(slot,record),raw);Write(Slot(slot,record)+".sig",sig);}
        DevicePackLease Open(string slot,DevicePackRecord record){
            if(record==null||Quarantined(record))return null;
            var lease=DevicePackLease.Open(Slot(slot,record),keys);
            if(lease.Document.Loader!=record.EffectiveLoader||lease.Document.Version!=record.Version||DevicePackTrust.Hash(lease.Raw)!=record.Sha256){lease.Dispose();throw new InvalidDataException("pack_local_identity");}
            lease.Record=record;return lease;
        }
        void Quarantine(DevicePackRecord record,string reason,DateTime now){
            if(record!=null&&!Quarantined(record))state.Quarantine.Add(new DevicePackRecord {Loader=record.Loader,Version=record.Version,Sha256=record.Sha256,Source=record.Source,MirrorSource=record.MirrorSource,Disabled=record.Disabled,Reason=reason,QuarantinedUtc=NormalizeUtc(now)});
        }
        void Backoff(DevicePackRecord record,string reason,DateTime now){
            if(record==null||!BacksOff(reason))return;
            now=NormalizeUtc(now);
            state.RetrySha256=record.Sha256;state.RetryAfterUtc=now>DateTime.MaxValue-RetryBackoff?DateTime.SpecifyKind(DateTime.MaxValue,DateTimeKind.Utc):now+RetryBackoff;
        }
        void Rollback(string reason,bool quarantineCurrent,DateTime now){
            if(quarantineCurrent)Quarantine(state.Current,reason,now);else Backoff(state.Current,reason,now);DevicePackRecord next=null;bool keepPrevious=false;
            try{using(var previous=Open("previous",state.Previous)){if(previous!=null){Pair("current",previous.Record,previous.Raw,previous.Signature);next=previous.Record;}}}
            // Never quarantine Previous here: failing to restore it (local damage, file in use) says nothing about its
            // signed content, and quarantining it as well would discard both the new and the old pack. A transient
            // failure (sharing violation, access denied) keeps it so the next start restores it.
            catch(Exception ex){SafeDiagnostic.Transition("device_pack","rollback_prev:"+ex.GetType().Name);keepPrevious=!(ex is InvalidDataException||ex is FileNotFoundException||ex is DirectoryNotFoundException);}
            state.Current=next;state.Previous=keepPrevious?state.Previous:null;state.Failures=0;state.ActivatedUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);state.Result=reason;Save();
        }
        bool LostCurrentFiles(DevicePackRecord record){try{return !File.Exists(Slot("current",record));}catch(Exception){return false;}}
        // Earlier builds quarantined a signed version whose local files had vanished; release those entries once.
        void ReleaseLostStartupQuarantine(){
            if(state.Current!=null)return;
            int removed=state.Quarantine.RemoveAll(delegate(DevicePackRecord record){return record.Reason=="pack_startup_rollback"&&LostCurrentFiles(record);});
            if(removed>0){Save();SafeDiagnostic.Transition("device_pack","released_lost_quarantine");}
        }
        internal DevicePackLease OpenForStart(){lock(gate){
            if(!valid)return null;
            ReleaseLostStartupQuarantine();
            bool missing=false;Exception failure=null;
            try{var lease=Open("current",state.Current);if(lease!=null)return lease;if(state.Current==null&&state.Previous==null)return null;}
            // Lost local files (e.g. an emptied current folder) are not a rejected signed pack:
            // do not quarantine the version, or the same signed pack can never be fetched again.
            catch(FileNotFoundException){missing=true;}
            catch(DirectoryNotFoundException){missing=true;}
            catch(Exception ex){failure=ex;SafeDiagnostic.Transition("device_pack","state_io:"+ex.GetType().Name);}
            if(failure!=null&&!(failure is InvalidDataException)){
                // Transient (file in use, access denied): keep the state; use the previous pack for this start only.
                try{var fallback=Open("previous",state.Previous);if(fallback!=null)return fallback;}catch(Exception ex){SafeDiagnostic.Transition("device_pack","start_prev:"+ex.GetType().Name);}
                return null;
            }
            // Local files that no longer verify are storage damage, not a verdict on the signed content: roll back
            // without quarantine; the next check re-downloads the same signed version.
            try{Rollback(missing?"pack_current_missing":"pack_startup_rollback",false,DateTime.UtcNow);return Open("current",state.Current);}catch(Exception ex){SafeDiagnostic.Transition("device_pack","rollback_start:"+ex.GetType().Name);valid=false;state.Result="pack_storage_failed";return null;}
        }}
        internal DevicePackLease LockTrial(string path){lock(gate){
            if(!valid||String.IsNullOrWhiteSpace(path))throw new InvalidDataException("pack_trial_path");
            string fullPath;
            try{fullPath=Path.GetFullPath(path);}
            catch(ArgumentException ex){throw new InvalidDataException("pack_trial_path",ex);}
            catch(NotSupportedException ex){throw new InvalidDataException("pack_trial_path",ex);}
            catch(PathTooLongException ex){throw new InvalidDataException("pack_trial_path",ex);}
            if(!String.Equals(Path.GetDirectoryName(fullPath),Path.Combine(root,"staging"),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("pack_trial_path");
            return DevicePackLease.Open(fullPath,keys);
        }}
        // packFault: the engine answered ready and refused the pack (deterministic) -> quarantine. Otherwise (no
        // reply, exit, timeout) roll back for this run only; the same signed pack is retried at the next check.
        internal void StartupRejected(long version,bool packFault){lock(gate){if(valid&&state.Current!=null&&state.Current.Version==version)try{Rollback(packFault?"pack_ready_rejected":"pack_engine_unresponsive",packFault,DateTime.UtcNow);}catch(Exception ex){SafeDiagnostic.Transition("device_pack","startup_reject:"+ex.GetType().Name);valid=false;state.Result="pack_storage_failed";}}}
        internal bool EngineFailed(long version,DateTime now){lock(gate){
            now=NormalizeUtc(now);
            DateTime activated=NormalizeUtc(state.ActivatedUtc);
            if(!valid||state.Current==null||state.Current.Version!=version||activated==DateTime.MinValue||(activated-now).TotalSeconds>5||(now-activated).TotalMinutes>10)return false;
            // Early engine exits are counted (capped) and roll back, but never quarantine: an exit does not prove the pack is bad.
            try{state.Failures=Math.Min(MaxFailures,state.Failures+1);if(state.Failures>=MaxFailures){Rollback("pack_crash_rollback",false,now);return true;}Save();}catch(Exception ex){SafeDiagnostic.Transition("device_pack","engine_failed:"+ex.GetType().Name);valid=false;state.Result="pack_storage_failed";}return false;
        }}
        internal void SetLoaded(long version,int disabled){lock(gate){if(state.Current!=null&&state.Current.Version==version)state.Current.Disabled=Math.Max(0,Math.Min(2000,disabled));}}
        // Diagnostics follow the UI language without new Localization keys: a Chinese UI keeps the existing wording,
        // any other language gets English, so an exported report never mixes in hard-coded Chinese.
        static bool Chinese {get{return AtkBatteryTray.Localization.CurrentLanguage.StartsWith("zh",StringComparison.OrdinalIgnoreCase);}}
        static string L(string zh,string en){return Chinese?zh:en;}
        internal static string NotUsedText {get{return L(NotUsedDiagnostic,"Device pack not used");}}
        static string SourceName(string source){
            if(source=="cloudflare")return L("Cloudflare 镜像","Cloudflare mirror"); // hygiene:allow-cjk
            if(source=="mirror")return L("Deno 镜像","Deno mirror"); // hygiene:allow-cjk
            if(source=="github")return "GitHub";
            return null;
        }
        internal string Diagnostic {get{lock(gate){
            string version=state.Current==null?null:state.Current.Version.ToString(CultureInfo.InvariantCulture);
            var text=new StringBuilder(state.Current==null||!valid?NotUsedText:L("型号数据包：","Device pack: ")+version+L(" | 来源："," | Source: ")+SourceName(state.Current.MirrorSource??state.Current.Source)+L(" | 禁用条目："," | Disabled entries: ")+state.Current.Disabled.ToString(CultureInfo.InvariantCulture)); // hygiene:allow-cjk
            string lastSource=SourceName(state.LastSource);
            if(lastSource!=null)text.Append(L(" | 最近检查来源："," | Last check source: ")).Append(lastSource); // hygiene:allow-cjk
            text.Append(L(" | 上次成功检查："," | Last successful check: ")).Append(state.LastSuccessUtc==DateTime.MinValue?L("未成功","never"):NormalizeUtc(state.LastSuccessUtc).ToString("yyyy-MM-dd HH:mm:ss 'UTC'",CultureInfo.InvariantCulture)); // hygiene:allow-cjk
            text.Append(L(" | 隔离版本："," | Quarantined versions: ")); // hygiene:allow-cjk
            if(state.Quarantine.Count==0)text.Append(L("无","none")); // hygiene:allow-cjk
            else{
                int count=0;string total=state.Quarantine.Count.ToString(CultureInfo.InvariantCulture);
                foreach(var item in state.Quarantine){if(count++==6){text.Append(L(" 等"+total+"版"," ("+total+" total)"));break;}if(count>1)text.Append(",");text.Append(item.Version.ToString(CultureInfo.InvariantCulture));} // hygiene:allow-cjk
            }
            if(!String.IsNullOrEmpty(state.Result))text.Append(L(" | 结果："," | Result: ")).Append(state.Result=="pack_not_found"?L("远端暂无数据包","no pack published"):SafeResult(state.Result)); // hygiene:allow-cjk
            if(!String.IsNullOrEmpty(state.LastFailure))text.Append(L(" | 上次失败："," | Last failure: ")).Append(SafeResult(state.LastFailure)); // hygiene:allow-cjk
            if(!String.IsNullOrEmpty(state.LastRejection))text.Append(L(" | 上次拒绝："," | Last rejection: ")).Append(SafeResult(state.LastRejection));return text.ToString(); // hygiene:allow-cjk
        }}}
        static string SafeResult(string value){return value!=null&&(RejectionCodes.Contains(value)||ResultCodes.Contains(value)||Regex.IsMatch(value,@"\Apack_http_[1-5][0-9]{2}\z"))?value:"pack_check_failed";}
        static string FailureCode(Exception error){
            var network=error as WebException;if(network!=null)return network.Status==WebExceptionStatus.Timeout?"pack_timeout":"pack_network_failed";
            if(error is OperationCanceledException)return "pack_cancelled";
            // Timeouts (network, trial or an engine that never answered) are failures, never validation rejections.
            if(error is TimeoutException)return error.Message=="pack_trial_timeout"||error.Message=="pack_engine_unresponsive"?error.Message:"pack_timeout";
            return SafeResult(error.Message);
        }
        void RememberFailure(string reason){
            if(RejectionCodes.Contains(reason))state.LastRejection=reason;
            else if(reason!="pack_not_found"&&reason!="pack_cancelled"&&reason!="pack_retry_backoff")state.LastFailure=reason;
        }
        bool Candidate(DevicePackPointer pointer,DateTime now){
            var known=state.Versions.Find(delegate(DevicePackRecord item){return item.Version==pointer.Version;});
            if(known!=null&&known.Sha256!=pointer.Hash)throw new InvalidDataException("pack_version_digest_conflict");
            if(pointer.Version<state.HighestAcceptedVersion)throw new InvalidDataException("pack_rollback_refused");
            if(known!=null&&Quarantined(known))throw new InvalidDataException("pack_quarantined");
            // Unchanged only when this exact signed pack is the usable current one. After a non-quarantining rollback
            // (crash, unresponsive engine, damaged local files) the same signed version is fetched and tried again.
            if(state.Current!=null&&state.Current.Version==pointer.Version&&state.Current.Sha256==pointer.Hash){try{using(var usable=Open("current",state.Current)){if(usable!=null)return false;}}catch(Exception ex){SafeDiagnostic.Transition("device_pack","verify_current:"+ex.GetType().Name);}}
            if(state.RetrySha256==pointer.Hash&&now<NormalizeUtc(state.RetryAfterUtc))throw new InvalidDataException("pack_retry_backoff");
            return true;
        }
        bool AutomaticCheckDue(DateTime now){
            now=NormalizeUtc(now);
            DateTime lastCheck=NormalizeUtc(state.LastCheckUtc);
            DateTime lastSuccess=NormalizeUtc(state.LastSuccessUtc);
            if(lastCheck==DateTime.MinValue&&lastSuccess==DateTime.MinValue)
                return (started-now).TotalSeconds>5||(now-started).TotalSeconds>=20;
            bool checkDue=(lastCheck-now).TotalSeconds>5||(now-lastCheck).TotalHours>=12;
            bool successDue=lastSuccess==DateTime.MinValue||(lastSuccess-now).TotalSeconds>5||(now-lastSuccess).TotalMinutes>=720+checkJitterMinutes;
            return checkDue&&successDue;
        }
        internal void Check(bool automatic,DateTime now,CancellationToken token){
            now=NormalizeUtc(now);
            if(Interlocked.CompareExchange(ref checking,1,0)!=0)return;
            DevicePackRecord candidate=null;bool promoted=false;string stage=null;
            try{
                lock(gate){if(!valid)return;if(ReleaseExpiredHolds(now))Save();if(automatic&&!AutomaticCheckDue(now))return;
                    state.LastCheckUtc=now;state.Result="pack_checking";Save();}
                byte[] raw=null,sig=null;string lastError="pack_check_failed";
                foreach(string source in DevicePackTrust.Sources){
                    token.ThrowIfCancellationRequested();
                    bool pointerFetched=false;
                    try{
                        bool cloudflare=DevicePackTrust.IsCloudflare(source),github=source==DevicePackTrust.GitHub;
                        lock(gate)state.LastSource=cloudflare?"cloudflare":github?"github":"mirror";
                        using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(token)){
                            if(!github)deadline.CancelAfter(5000);
                            var sourceToken=deadline.Token;
                            var pointer=DevicePackPointer.Parse(DevicePackNetwork.Fetch(http,source,DevicePackTrust.PointerName,4096,sourceToken));
                            pointerFetched=true;
                            sourceToken.ThrowIfCancellationRequested();
                            lock(gate){if(!Candidate(pointer,now)){state.LastSuccessUtc=now;state.Result="pack_unchanged";Save();return;}}
                            raw=DevicePackNetwork.Fetch(http,source,pointer.FileName,DevicePackTrust.MaxPackBytes,sourceToken);
                            sig=DevicePackNetwork.Fetch(http,source,pointer.FileName+".sig",4096,sourceToken);
                            if(raw.Length!=pointer.Size||DevicePackTrust.Hash(raw)!=pointer.Hash)throw new InvalidDataException("pack_digest_mismatch");
                            DevicePackTrust.Verify(raw,sig,keys);
                            var document=DevicePackValidation.Validate(raw);
                            if(document.Loader!=pointer.Loader||document.Version!=pointer.Version)throw new InvalidDataException("pack_version_mismatch");
                            sourceToken.ThrowIfCancellationRequested();
                            candidate=new DevicePackRecord {Loader=document.Loader,Version=document.Version,Sha256=pointer.Hash,Source=github?"github":"mirror",MirrorSource=cloudflare?"cloudflare":null,Disabled=document.Disabled};
                        }
                        break;
                    }catch(OperationCanceledException){token.ThrowIfCancellationRequested();lastError="pack_timeout";lock(gate)RememberFailure(lastError);}
                    catch(Exception error){lastError=FailureCode(error);if(!pointerFetched&&lastError=="pack_http_404")lastError="pack_not_found";lock(gate)RememberFailure(lastError);if(lastError=="pack_retry_backoff")break;}
                }
                if(candidate==null){lock(gate){state.Result=lastError;Save();}return;}
                lock(gate){
                    if(!Known(candidate))state.Versions.Add(candidate);Save(); // pin signed bytes even if the trial fails
                    stage=Slot("staging",candidate);Pair("staging",candidate,raw,sig);
                }
                Func<string> promote=delegate{lock(gate){
                    token.ThrowIfCancellationRequested();
                    // Verify from disk again and retain the staged handles during the copy.
                    var before=UpdateJson.Read<DevicePackState>(Encoding.UTF8.GetBytes(UpdateJson.Text(state)));
                    // The staged pair was verified before it was written; if it no longer verifies, local storage changed
                    // underneath us. Refuse it (never activate unverified bytes) but do not blame the signed content.
                    DevicePackLease stagedLease;
                    try{stagedLease=Open("staging",candidate);}catch(Exception ex){SafeDiagnostic.Transition("device_pack","promote_stage:"+ex.GetType().Name);throw new IOException("pack_storage_failed");}
                    try{using(var staged=stagedLease){
                        if(staged==null)throw new InvalidDataException("pack_quarantined");
                        DevicePackRecord previous=null;DevicePackLease old=null;
                        // An unreadable old current is simply not kept as Previous; it is not quarantined.
                        try{old=Open("current",state.Current);}catch(Exception ex){SafeDiagnostic.Transition("device_pack","promote_prev:"+ex.GetType().Name);}
                        using(old){if(old!=null){Pair("previous",old.Record,old.Raw,old.Signature);previous=old.Record;}}
                        Pair("current",candidate,staged.Raw,staged.Signature);
                        state.Previous=previous;state.Current=candidate;state.HighestAcceptedVersion=Math.Max(state.HighestAcceptedVersion,candidate.Version);
                        state.ActivatedUtc=now;state.Failures=0;Save();promoted=true;return Slot("current",candidate);
                    }}catch{state=before;throw;}
                }};
                token.ThrowIfCancellationRequested();
                if(!activate(stage,candidate.Version,promote,token))throw new InvalidDataException("pack_trial_failed");
                lock(gate){state.LastSuccessUtc=now;state.Result="pack_enabled";try{Save();}catch(Exception ex){SafeDiagnostic.Transition("device_pack","status_write:"+ex.GetType().Name);state.Result="pack_status_write_failed";}}
            }catch(Exception error){lock(gate){
                string reason=FailureCode(error);
                // The formal engine already rolled back (and attributed) the pack; keep that result instead of a trial rejection.
                if(promoted&&reason=="pack_trial_failed"&&(state.Result=="pack_engine_unresponsive"||state.Result=="pack_ready_rejected"))reason=state.Result;
                RememberFailure(reason);
                // Only a deterministic verdict on the staged signed pack quarantines; timeouts, I/O, cancellation and
                // engine stop failures just back off. After promotion an engine refusal has already quarantined the pack
                // via StartupRejected, so anything still pending here (e.g. current briefly unreadable) only rolls back.
                try{if(candidate!=null){if(promoted&&state.Current!=null&&state.Current.Version==candidate.Version&&state.Current.Sha256==candidate.Sha256)Rollback(reason,false,now);else if(!promoted&&IsPackFault(reason))Quarantine(candidate,reason,now);else if(!promoted)Backoff(candidate,reason,now);}state.Result=reason;Save();}
                catch(Exception ex){SafeDiagnostic.Transition("device_pack","check_recover:"+ex.GetType().Name);valid=false;state.Result="pack_storage_failed";}
            }}finally{
                if(stage!=null)try{foreach(string path in new[]{stage,stage+".sig"}){DevicePackFiles.NoLinks(path);if(File.Exists(path))File.Delete(path);}}catch(Exception ex){SafeDiagnostic.Transition("device_pack","cleanup_stage:"+ex.GetType().Name);}
                lock(gate)if(valid)try{CleanSlot("current",state.Current);CleanSlot("previous",state.Previous);}catch(Exception ex){SafeDiagnostic.Transition("device_pack","cleanup_slots:"+ex.GetType().Name);}
                Interlocked.Exchange(ref checking,0);
            }
        }
        void CleanSlot(string slot,DevicePackRecord keep){
            string directory=Path.Combine(root,slot);DevicePackFiles.NoLinks(directory);if(!Directory.Exists(directory))return;
            foreach(string path in Directory.GetFiles(directory)){
                string name=Path.GetFileName(path);if(!Regex.IsMatch(name,@"\Adevice-pack-v[12]-[0-9]{1,10}\.json(?:\.sig)?\z"))continue;
                if(keep!=null&&(name==keep.FileName||name==keep.FileName+".sig"))continue;
                DevicePackFiles.NoLinks(path);File.Delete(path);
            }
        }
    }
}
