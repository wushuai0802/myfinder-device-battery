using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AtkBattery {
    internal interface IUpdateTransport {UpdateResponse Get(Uri uri,CancellationToken token);}
    internal interface IConditionalUpdateTransport:IUpdateTransport {UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,CancellationToken token);}
    internal interface IAuthorizedUpdateTransport:IConditionalUpdateTransport {UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,string supporterToken,CancellationToken token);}
    internal interface IResumableUpdateTransport:IAuthorizedUpdateTransport {UpdateResponse GetRange(Uri uri,long rangeFrom,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token);}
    internal interface IChunkedUpdateTransport:IResumableUpdateTransport {UpdateResponse GetBoundedRange(Uri uri,long rangeStart,long rangeEnd,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token);}
    internal enum UpdateBackoffScope {Catalog,Asset}
    internal sealed class UpdateBackoffInfo {
        internal readonly DateTime UntilUtc;internal readonly string Source;internal readonly int FailureCount;
        internal UpdateBackoffInfo(DateTime until,string source,int failures){UntilUtc=until;Source=source;FailureCount=failures;}
        internal bool Waiting(DateTime now){return UntilUtc>now;}
    }
    internal sealed class UpdateResponse:IDisposable {
        internal readonly int Status;internal readonly Stream Body;internal readonly long Length;internal readonly string Location,RetryAfter,RateLimitRemaining,RateLimitReset,ETag,ContentRange;
        readonly Action close;int disposed;
        internal UpdateResponse(int status,Stream body,long length,string location,string retryAfter,Action dispose=null):this(status,body,length,location,retryAfter,null,null,null,null,dispose){}
        internal UpdateResponse(int status,Stream body,long length,string location,string retryAfter,string remaining,string reset,Action dispose=null):this(status,body,length,location,retryAfter,remaining,reset,null,null,dispose){}
        internal UpdateResponse(int status,Stream body,long length,string location,string retryAfter,string remaining,string reset,string etag,Action dispose=null):this(status,body,length,location,retryAfter,remaining,reset,etag,null,dispose){}
        internal UpdateResponse(int status,Stream body,long length,string location,string retryAfter,string remaining,string reset,string etag,string contentRange,Action dispose=null){Status=status;Body=body;Length=length;Location=location;RetryAfter=retryAfter;RateLimitRemaining=remaining;RateLimitReset=reset;ETag=etag;ContentRange=contentRange;close=dispose;}
        public void Dispose(){if(Interlocked.Exchange(ref disposed,1)!=0)return;try{if(Body!=null)Body.Dispose();}finally{if(close!=null)close();}}
    }
    internal sealed class UpdateWatchdogPolicy {
        internal static readonly UpdateWatchdogPolicy Default=new UpdateWatchdogPolicy();
        internal int PollIntervalMs=1000;
        internal int NoDataTimeoutMs=10000;
        internal int LowSpeedGraceMs=15000;
        internal long MinAverageBytesPerSec=25600L;
        internal int TailHedgeDelayMs=8000;
        internal int HedgePollIntervalMs=200;
        internal int ProgressSampleIntervalMs=150;
        internal int SpeedWindowMs=2500;
        internal int SpeedMinSpanMs=200;
        internal int MaxAttemptsPerChunk=2;
        internal int RouteCooldownMs=4000;
        internal int ProbePhase1RouteTimeoutMs=5500;
        internal int ProbePhase1TotalTimeoutMs=7000;
        internal int ProbePhase2RouteTimeoutMs=4000;
        internal int ProbePhase2TotalTimeoutMs=5000;
        internal int ProbePhase2MaxRoutes=5;
        internal long ProbeRangeBytes=262144L;
        internal long ProbeMinMeasuredBytes=32768L;
        internal int ProbeMinElapsedMs=15;
    }
    internal struct UpdateTransferTelemetry {
        internal readonly long Bytes,Total,BytesPerSecond;
        internal readonly int ActiveStreams;
        internal UpdateTransferTelemetry(long bytes,long total,long bytesPerSecond,int activeStreams){
            Bytes=bytes;Total=total;BytesPerSecond=bytesPerSecond;ActiveStreams=activeStreams;
        }
    }
    internal sealed class UpdateSpeedWindow {
        readonly object gate=new object();
        readonly Queue<KeyValuePair<long,long>> samples=new Queue<KeyValuePair<long,long>>();
        readonly int windowMs,minSpanMs;
        internal UpdateSpeedWindow(int windowMs=2500,int minSpanMs=200){
            this.windowMs=Math.Max(200,windowMs);
            this.minSpanMs=Math.Max(50,minSpanMs);
        }
        internal long Sample(long elapsedMs,long bytes){
            lock(gate){
                if(samples.Count>0){
                    var last=new KeyValuePair<long,long>(-1,-1);
                    foreach(var s in samples)last=s;
                    if(bytes<last.Value)bytes=last.Value;
                }
                samples.Enqueue(new KeyValuePair<long,long>(elapsedMs,bytes));
                while(samples.Count>1&&elapsedMs-samples.Peek().Key>windowMs)samples.Dequeue();
                var oldest=samples.Peek();
                long span=elapsedMs-oldest.Key;
                long delta=bytes-oldest.Value;
                if(span<minSpanMs||delta<0)return 0L;
                return delta*1000L/span;
            }
        }
    }
    internal struct ZipHeaderVerifier {
        int seen;
        byte b0,b1;
        internal bool IsVerified {get{return seen>=2;}}
        internal bool CheckAndBuffer(byte[] buffer,int offset,int count,out byte[] readyBytes,out int readyOffset,out int readyCount){
            readyBytes=buffer;readyOffset=offset;readyCount=count;
            if(seen>=2||buffer==null||count<=0)return true;
            int idx=0;
            while(idx<count&&seen<2){
                byte v=buffer[offset+idx];
                idx++;
                if(seen==0){b0=v;seen=1;}
                else{
                    b1=v;seen=2;
                    if(b0!=0x50||b1!=0x4B)throw new InvalidDataException("Invalid ZIP package header (missing PK signature).");
                }
            }
            if(seen<2)return false;
            if(idx==count){
                readyBytes=new[]{b0,b1};readyOffset=0;readyCount=2;return true;
            }
            int remaining=count-idx;
            var merged=new byte[2+remaining];
            merged[0]=b0;merged[1]=b1;
            Buffer.BlockCopy(buffer,offset+idx,merged,2,remaining);
            readyBytes=merged;readyOffset=0;readyCount=merged.Length;
            return true;
        }
        internal void Check(byte[] buffer,int offset,int count){
            if(seen>=2||buffer==null||count<=0)return;
            for(int i=0;i<count&&seen<2;i++){
                byte v=buffer[offset+i];
                if(seen==0){b0=v;seen=1;}
                else{
                    b1=v;seen=2;
                    if(b0!=0x50||b1!=0x4B)throw new InvalidDataException("Invalid ZIP package header (missing PK signature).");
                }
            }
        }
    }
    internal sealed class UpdateAttemptWatchdog:IDisposable {
        readonly CancellationToken parentToken;
        readonly CancellationTokenSource attemptCts;
        readonly UpdateWatchdogPolicy policy;
        readonly Stopwatch watch=Stopwatch.StartNew();
        readonly Timer timer;
        long lastByteMs;
        long bytesRead;
        int aborted;
        int abortedByHedge;
        int disposed;
        volatile string abortReason;
        internal CancellationToken Token {get{return attemptCts.Token;}}
        internal string AbortReason {get{return abortReason;}}
        internal bool WasAbortedByHedge {get{return Volatile.Read(ref abortedByHedge)!=0;}}
        internal long ElapsedMs {get{return watch.ElapsedMilliseconds;}}
        internal UpdateAttemptWatchdog(CancellationToken parentToken,UpdateWatchdogPolicy policy){
            this.parentToken=parentToken;
            this.policy=policy??UpdateWatchdogPolicy.Default;
            attemptCts=CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            int poll=Math.Max(20,this.policy.PollIntervalMs);
            timer=new Timer(OnTick,null,poll,poll);
        }
        internal void RecordProgress(long totalAttemptBytes){
            Interlocked.Exchange(ref lastByteMs,watch.ElapsedMilliseconds);
            if(totalAttemptBytes>Interlocked.Read(ref bytesRead)){
                Interlocked.Exchange(ref bytesRead,totalAttemptBytes);
            }
        }
        internal void AbortAsHedgedLoser(){
            Interlocked.Exchange(ref abortedByHedge,1);
            if(Interlocked.CompareExchange(ref aborted,1,0)==0){
                CancelQuietly();
            }
        }
        void OnTick(object state){
            if(Volatile.Read(ref disposed)!=0||Volatile.Read(ref aborted)!=0||attemptCts.IsCancellationRequested)return;
            long nowMs=watch.ElapsedMilliseconds;
            long idleMs=nowMs-Interlocked.Read(ref lastByteMs);
            if(policy.NoDataTimeoutMs>0&&idleMs>=policy.NoDataTimeoutMs){
                TriggerAbort("NO_DATA_TIMEOUT");
                return;
            }
            long read=Interlocked.Read(ref bytesRead);
            if(policy.LowSpeedGraceMs>0&&policy.MinAverageBytesPerSec>0&&nowMs>=policy.LowSpeedGraceMs){
                if(read*1000L<policy.MinAverageBytesPerSec*nowMs){
                    TriggerAbort("SUSTAINED_LOW_SPEED");
                }
            }
        }
        void TriggerAbort(string reason){
            if(Interlocked.CompareExchange(ref aborted,1,0)!=0)return;
            abortReason=reason;
            CancelQuietly();
        }
        void CancelQuietly(){
            try{attemptCts.Cancel();}catch(ObjectDisposedException){SafeDiagnostic.Transition("updates","watchdog_cancel_disposed");}
        }
        internal Exception MapExceptionIfWatchdog(Exception error){
            if(parentToken.IsCancellationRequested)return new OperationCanceledException(parentToken);
            string reason=abortReason;
            if(!String.IsNullOrEmpty(reason)){
                return new TimeoutException("Update download watchdog aborted ("+reason+").",error);
            }
            return null;
        }
        public void Dispose(){
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            try{timer.Dispose();}catch(ObjectDisposedException){SafeDiagnostic.Transition("updates","watchdog_timer_disposed");}
            try{attemptCts.Dispose();}catch(ObjectDisposedException){SafeDiagnostic.Transition("updates","watchdog_cts_disposed");}
        }
    }
    internal sealed class UpdateHttp:IChunkedUpdateTransport {
        internal const int DownloadConnectTimeoutMs=10000;
        internal const int DownloadReadWriteTimeoutMs=15000;
        readonly string userAgent;readonly int timeout;
        internal UpdateHttp(string version,int timeoutMilliseconds=45000){userAgent="MyFinderDeviceBattery/"+UpdateVersion.Parse(version);timeout=timeoutMilliseconds>0?timeoutMilliseconds:45000;}
        internal static bool IsSafeETag(string value){
            if(String.IsNullOrWhiteSpace(value))return false;
            string trimmed=value.Trim();
            if(trimmed.Length==0||trimmed.Length>256)return false;
            for(int i=0;i<trimmed.Length;i++){char c=trimmed[i];if(c<0x21||c>0x7E)return false;}
            return true;
        }
        internal static void ConfigureTls(){
            try{ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12|(SecurityProtocolType)12288;}
            catch(NotSupportedException){ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;}
            catch(ArgumentException){ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;}
            // Both app updates and device packs verify offline RSA-3072 signatures before activation;
            // disabling blocking CRL fetches prevents 15s overseas OCSP/CRL stalls in Mainland China
            // and avoids process-wide ServicePointManager races with FeedbackHttp.
            ServicePointManager.CheckCertificateRevocationList=false;
            ServicePointManager.Expect100Continue=false;
            if(ServicePointManager.DefaultConnectionLimit<12)ServicePointManager.DefaultConnectionLimit=12;
        }
        public UpdateResponse Get(Uri uri,CancellationToken token){return Send(uri,null,false,null,0,-1,null,false,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,CancellationToken token){return Send(uri,ifNoneMatch,acceptCompressed,null,0,-1,null,false,token);}
        public UpdateResponse Get(Uri uri,string ifNoneMatch,bool acceptCompressed,string supporterToken,CancellationToken token){return Send(uri,ifNoneMatch,acceptCompressed,supporterToken,0,-1,null,false,token);}
        public UpdateResponse GetRange(Uri uri,long rangeFrom,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){return Send(uri,null,false,supporterToken,rangeFrom,-1,ifRange,disableKeepAlive,token);}
        public UpdateResponse GetBoundedRange(Uri uri,long rangeStart,long rangeEnd,string ifRange,string supporterToken,bool disableKeepAlive,CancellationToken token){return Send(uri,null,false,supporterToken,rangeStart,rangeEnd,ifRange,disableKeepAlive,token);}
        UpdateResponse Send(Uri uri,string ifNoneMatch,bool acceptCompressed,string supporterToken,long rangeFrom,long rangeEnd,string ifRange,bool disableKeepAlive,CancellationToken token){
            if(uri==null||!uri.IsAbsoluteUri||!String.Equals(uri.Scheme,Uri.UriSchemeHttps,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Update HTTP transport requires an HTTPS URI.");
            ConfigureTls();
            var request=(HttpWebRequest)WebRequest.Create(uri);request.Method="GET";request.UserAgent=userAgent;
            bool isDownload=rangeFrom>0||rangeEnd>=0||disableKeepAlive;
            request.AllowAutoRedirect=false;
            request.Timeout=isDownload?Math.Min(timeout,DownloadConnectTimeoutMs):timeout;
            request.ReadWriteTimeout=isDownload?Math.Min(timeout,DownloadReadWriteTimeoutMs):timeout;
            request.UseDefaultCredentials=false;request.Credentials=null;
            request.KeepAlive=!disableKeepAlive;
            request.AutomaticDecompression=acceptCompressed?(DecompressionMethods.GZip|DecompressionMethods.Deflate):DecompressionMethods.None;
            if(IsSafeETag(ifNoneMatch))request.Headers[HttpRequestHeader.IfNoneMatch]=ifNoneMatch.Trim();
            if(rangeEnd>=rangeFrom&&rangeEnd>=0&&rangeFrom>=0){
                request.AddRange(rangeFrom,rangeEnd);
                if(IsSafeETag(ifRange))request.Headers[HttpRequestHeader.IfRange]=ifRange.Trim();
            }else if(rangeFrom>0){
                request.AddRange(rangeFrom);
                if(IsSafeETag(ifRange))request.Headers[HttpRequestHeader.IfRange]=ifRange.Trim();
            }
            if(!String.IsNullOrWhiteSpace(supporterToken)&&UpdateNetwork.IsAllowedSponsorEndpoint(uri,false)){
                string cleanToken=SupporterBadgeVerifier.NormalizeTokenInput(supporterToken);
                if(!String.IsNullOrEmpty(cleanToken)){
                    request.Headers[UpdateTrust.SupporterTokenHeader]=cleanToken;
                    string devId=SupporterDeviceIdentity.CurrentDeviceId;
                    if(!String.IsNullOrEmpty(devId))request.Headers[UpdateTrust.SupporterDeviceHeader]=devId;
                }
            }
            var registration=token.Register(request.Abort);
            try {
                token.ThrowIfCancellationRequested();HttpWebResponse response;
                try{response=(HttpWebResponse)request.GetResponse();}catch(WebException error){response=error.Response as HttpWebResponse;if(response==null)throw;}
                try{
                    return new UpdateResponse((int)response.StatusCode,response.GetResponseStream(),response.ContentLength,response.Headers["Location"],response.Headers["Retry-After"],response.Headers["X-RateLimit-Remaining"],response.Headers["X-RateLimit-Reset"],response.Headers["ETag"],response.Headers["Content-Range"],delegate{response.Dispose();registration.Dispose();});
                }catch{response.Dispose();throw;}
            }catch{registration.Dispose();throw;}
        }
    }
    internal sealed class UpdateHttpFailure:IOException {
        internal readonly int Status;internal readonly string RetryAfter,RateLimitRemaining,RateLimitReset;
        internal UpdateHttpFailure(int status,string retry):this(status,retry,null,null){}
        internal UpdateHttpFailure(int status,string retry,string remaining,string reset):base("Update HTTP request failed."){Status=status;RetryAfter=retry;RateLimitRemaining=remaining;RateLimitReset=reset;}
    }
    internal static class UpdateCloudMirrors {
        internal static readonly CloudMirrorLink[] All=new[]{
            new CloudMirrorLink("quark","夸克网盘","https://pan.quark.cn/s/830cd77d3acc"),
            new CloudMirrorLink("baidu","百度网盘","https://pan.baidu.com/s/1q1AgkUwLMsf8ohr4Asol8Q?pwd=w787","w787"),
            new CloudMirrorLink("uc","UC 网盘","https://drive.uc.cn/s/bb1c3997ffb14?public=1"),
            new CloudMirrorLink("xunlei","迅雷网盘","https://pan.xunlei.com/s/VP9CvwNUiYxJtPMf2IFQ0f5YA1?pwd=uigr","uigr")
        };
        internal static CloudMirrorLink Find(string id){
            if(String.IsNullOrWhiteSpace(id))return null;
            for(int i=0;i<All.Length;i++)if(String.Equals(All[i].Id,id,StringComparison.OrdinalIgnoreCase))return All[i];
            return null;
        }
        internal static CloudMirrorLink[] Resolve(CloudMirrorLink[] dynamicMirrors){
            if(dynamicMirrors!=null&&dynamicMirrors.Length>0)return dynamicMirrors;
            return All;
        }
        internal static bool IsGitHubCheckFailure(string statusText){
            if(String.IsNullOrEmpty(statusText))return false;
            return statusText.Contains("连接 GitHub 失败")
                ||statusText.Contains("检查更新超时")
                ||statusText.Contains("限流")
                ||statusText.Contains("访问被拒绝")
                ||statusText.Contains("检查未完成")
                ||statusText.Contains("更新清单")
                ||statusText.Contains("连接更新服务失败");
        }
    }
    internal sealed class UpdateOriginRoute {
        internal readonly string Id;
        internal readonly Uri AssetUri;
        internal readonly Uri SumsUri;
        internal readonly Uri SigUri;
        internal readonly bool SendSupporterAuth;
        internal readonly bool IsThirdPartyProxy;
        internal string ETag;
        internal long TotalSize;
        internal bool SupportsRange;
        internal bool Disabled;
        internal long LatencyMs;
        internal long MeasuredBytesPerSec;
        internal long CooldownUntilMs;
        internal UpdateOriginRoute(string id,Uri assetUri,Uri sumsUri,Uri sigUri,bool sendSupporterAuth,bool isThirdPartyProxy){
            Id=id;AssetUri=assetUri;SumsUri=sumsUri;SigUri=sigUri;
            SendSupporterAuth=sendSupporterAuth;IsThirdPartyProxy=isThirdPartyProxy;
        }
    }
    internal static class UpdateNetwork {
        static readonly HashSet<string> DownloadHosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase){"github.com","objects.githubusercontent.com","release-assets.githubusercontent.com"};
        // Zero-GitHub-assets policy: the WP-14 probe/chunk engine only ever talks to our own
        // authenticated Cloudflare origins (cf-main = Worker + R2, cf-pages = Pages -> same Worker).
        // GitHub Releases and public gh-proxy mirrors are never candidates, even if a signed
        // manifest still lists gh_proxies for older clients.
        internal static UpdateOriginRoute[] BuildCandidateOrigins(string version,string zipName,bool includeSponsorOrigins){
            var routes=new List<UpdateOriginRoute>();
            if(!includeSponsorOrigins)return routes.ToArray();
            routes.Add(new UpdateOriginRoute(
                "cf-main",
                new Uri(UpdateTrust.SponsorAssetUrl(version,zipName)),
                new Uri(UpdateTrust.SponsorAssetUrl(version,"SHA256SUMS.txt")),
                new Uri(UpdateTrust.SponsorAssetUrl(version,"SHA256SUMS.txt.sig")),
                true,false));
            routes.Add(new UpdateOriginRoute(
                "cf-pages",
                new Uri(UpdateTrust.SponsorAssetPagesUrl(version,zipName)),
                new Uri(UpdateTrust.SponsorAssetPagesUrl(version,"SHA256SUMS.txt")),
                new Uri(UpdateTrust.SponsorAssetPagesUrl(version,"SHA256SUMS.txt.sig")),
                true,false));
            return routes.ToArray();
        }
        static bool IsAllowedManifestEndpoint(Uri uri,bool redirect){
            if(redirect||uri==null)return false;
            return String.Equals(uri.AbsoluteUri,UpdateTrust.MirrorManifestUrl,StringComparison.Ordinal)
                ||String.Equals(uri.AbsoluteUri,UpdateTrust.MirrorManifestSigUrl,StringComparison.Ordinal)
                ||String.Equals(uri.AbsoluteUri,UpdateTrust.MirrorManifestSignedUrl,StringComparison.Ordinal)
                ||String.Equals(uri.AbsoluteUri,UpdateTrust.MirrorManifestPagesUrl,StringComparison.Ordinal)
                ||String.Equals(uri.AbsoluteUri,UpdateTrust.MirrorManifestSigPagesUrl,StringComparison.Ordinal)
                ||String.Equals(uri.AbsoluteUri,UpdateTrust.MirrorManifestSignedPagesUrl,StringComparison.Ordinal);
        }
        internal static bool IsAllowedSponsorEndpoint(Uri uri,bool redirect){
            if(redirect||uri==null||!uri.IsAbsoluteUri||uri.Scheme!=Uri.UriSchemeHttps||uri.Port!=443||uri.UserInfo.Length!=0||uri.Fragment.Length!=0)return false;
            string absolute=uri.AbsoluteUri;
            string matchedPrefix=null;
            for(int i=0;i<UpdateTrust.AllowedSponsorPrefixes.Length;i++){
                if(absolute.StartsWith(UpdateTrust.AllowedSponsorPrefixes[i],StringComparison.Ordinal)){matchedPrefix=UpdateTrust.AllowedSponsorPrefixes[i];break;}
            }
            if(matchedPrefix==null)return false;
            if(absolute.IndexOf("..",StringComparison.Ordinal)>=0||absolute.IndexOf('\\')>=0||absolute.IndexOf('%')>=0)return false;
            string rest=absolute.Substring(matchedPrefix.Length);
            int slash=rest.IndexOf('/');
            if(slash<=0||slash==rest.Length-1||rest.IndexOf('/',slash+1)>=0)return false;
            string version=rest.Substring(0,slash);
            string fileName=rest.Substring(slash+1);
            UpdateVersion parsed;
            if(!UpdateVersion.TryParse(version,out parsed)||!String.Equals(parsed.ToString(),version,StringComparison.Ordinal))return false;
            return String.Equals(fileName,UpdateTrust.ZipName(version),StringComparison.Ordinal)
                ||String.Equals(fileName,"SHA256SUMS.txt",StringComparison.Ordinal)
                ||String.Equals(fileName,"SHA256SUMS.txt.sig",StringComparison.Ordinal);
        }
        internal static void ValidateUri(Uri uri,bool redirect){
            if(uri==null||!uri.IsAbsoluteUri||uri.Scheme!=Uri.UriSchemeHttps||uri.Port!=443||uri.UserInfo.Length!=0||uri.Fragment.Length!=0||!(DownloadHosts.Contains(uri.IdnHost)||(!redirect&&uri.AbsoluteUri.StartsWith(UpdateTrust.ApiUrl,StringComparison.Ordinal)&&uri.Host=="api.github.com")||IsAllowedManifestEndpoint(uri,redirect)||IsAllowedSponsorEndpoint(uri,redirect)))throw new InvalidDataException("Update URL or redirect is not allowed.");
        }
        internal static byte[] Fetch(IUpdateTransport transport,Uri uri,long limit,CancellationToken token,Action<long,long> progress,Func<TimeSpan> clock=null,string supporterToken=null){bool unusedNotModified;string unusedEtag;using(var output=new MemoryStream()){Transfer(transport,uri,output,limit,token,progress,false,clock,null,false,supporterToken,out unusedNotModified,out unusedEtag);return output.ToArray();}}
        internal static byte[] FetchConditional(IUpdateTransport transport,Uri uri,long limit,string ifNoneMatch,CancellationToken token,out bool notModified,out string etag,Func<TimeSpan> clock=null){using(var output=new MemoryStream()){Transfer(transport,uri,output,limit,token,null,false,clock,ifNoneMatch,true,null,out notModified,out etag);return notModified?null:output.ToArray();}}
        internal static void Download(IUpdateTransport transport,Uri uri,Stream output,long limit,CancellationToken token,Action<long,long> progress,Func<TimeSpan> clock=null,string supporterToken=null){
            bool unusedNotModified;string unusedEtag;
            Transfer(transport,uri,output,limit,token,progress,true,clock,null,false,supporterToken,out unusedNotModified,out unusedEtag);
        }
        internal static bool TryParseContentRange(string header,out long start,out long end,out long total){
            start=0;end=0;total=0;
            if(String.IsNullOrWhiteSpace(header))return false;
            var m=Regex.Match(header.Trim(),@"\Abytes\s+(\d+)-(\d+)/(\d+)\z",RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1));
            if(!m.Success)return false;
            if(!Int64.TryParse(m.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out start))return false;
            if(!Int64.TryParse(m.Groups[2].Value,NumberStyles.None,CultureInfo.InvariantCulture,out end))return false;
            if(!Int64.TryParse(m.Groups[3].Value,NumberStyles.None,CultureInfo.InvariantCulture,out total))return false;
            return start>=0&&end>=start&&total>end;
        }
        static string ReadPartMetaEtag(string metaPath,string expectedHashTag){
            if(String.IsNullOrEmpty(metaPath)||!File.Exists(metaPath))return null;
            try{
                string raw=File.ReadAllText(metaPath,Encoding.UTF8).Trim();
                int sep=raw.IndexOf('|');
                if(sep<=0)return null;
                string tag=raw.Substring(0,sep);
                if(!String.Equals(tag,expectedHashTag??"",StringComparison.OrdinalIgnoreCase))return null;
                string etag=raw.Substring(sep+1).Trim();
                return UpdateHttp.IsSafeETag(etag)?etag:null;
            }catch(IOException){return null;}
            catch(UnauthorizedAccessException){return null;}
        }
        static bool MetaMatchesHash(string metaPath,string expectedHashTag){
            if(String.IsNullOrEmpty(metaPath)||!File.Exists(metaPath))return false;
            try{
                string raw=File.ReadAllText(metaPath,Encoding.UTF8).Trim();
                int sep=raw.IndexOf('|');
                string tag=sep>=0?raw.Substring(0,sep):raw;
                return String.Equals(tag,expectedHashTag??"",StringComparison.OrdinalIgnoreCase);
            }catch(IOException){return false;}
            catch(UnauthorizedAccessException){return false;}
        }
        static void WritePartMeta(string metaPath,string expectedHashTag,string etag){
            if(String.IsNullOrEmpty(metaPath))return;
            string safeEtag=UpdateHttp.IsSafeETag(etag)?etag.Trim():"";
            try{AtomicText.Write(metaPath,(expectedHashTag??"")+"|"+safeEtag);}
            catch(IOException ex){SafeDiagnostic.Transition("updates","part_meta_write:"+ex.GetType().Name);}
            catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("updates","part_meta_write:"+ex.GetType().Name);}
        }
        internal const long SponsorChunkSize=2L*1024*1024;
        internal const long SponsorMinChunkedSize=3L*1024*1024;
        internal const int SponsorMaxConcurrency=3;
        internal const int SponsorPerChunkMaxRetries=4;

        internal static string ChunksMetaPath(string partFilePath){
            return String.IsNullOrEmpty(partFilePath)?null:(partFilePath+".chunks");
        }
        internal static void DeletePartFiles(string partFilePath,string metaPath){
            try{if(!String.IsNullOrEmpty(partFilePath)&&File.Exists(partFilePath))File.Delete(partFilePath);}catch(IOException ex){SafeDiagnostic.Transition("updates","part_delete:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("updates","part_delete:"+ex.GetType().Name);}
            try{if(!String.IsNullOrEmpty(metaPath)&&File.Exists(metaPath))File.Delete(metaPath);}catch(IOException ex){SafeDiagnostic.Transition("updates","part_meta_delete:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("updates","part_meta_delete:"+ex.GetType().Name);}
            string cp=ChunksMetaPath(partFilePath);
            try{if(!String.IsNullOrEmpty(cp)&&File.Exists(cp))File.Delete(cp);}catch(IOException ex){SafeDiagnostic.Transition("updates","part_chunks_delete:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("updates","part_chunks_delete:"+ex.GetType().Name);}
        }
        internal static bool TryLoadChunkState(string chunksPath,string expectedHashTag,out string etag,out long totalSize,out long chunkSize,out HashSet<int> doneIndices){
            etag=null;totalSize=0;chunkSize=0;doneIndices=new HashSet<int>();
            if(String.IsNullOrEmpty(chunksPath)||!File.Exists(chunksPath))return false;
            try{
                string raw=File.ReadAllText(chunksPath,Encoding.UTF8).Trim();
                string[] parts=raw.Split('|');
                if(parts.Length<5)return false;
                if(!String.Equals(parts[0],expectedHashTag??"",StringComparison.OrdinalIgnoreCase))return false;
                long ts,cs;
                if(!Int64.TryParse(parts[2],NumberStyles.Integer,CultureInfo.InvariantCulture,out ts)||ts<=0)return false;
                if(!Int64.TryParse(parts[3],NumberStyles.Integer,CultureInfo.InvariantCulture,out cs)||cs<=0)return false;
                int totalChunks=(int)((ts+cs-1)/cs);
                if(totalChunks<=0||totalChunks>1024)return false;
                etag=UpdateHttp.IsSafeETag(parts[1])?parts[1].Trim():null;
                totalSize=ts;chunkSize=cs;
                if(!String.IsNullOrEmpty(parts[4])){
                    string[] idxs=parts[4].Split(new[]{','},StringSplitOptions.RemoveEmptyEntries);
                    for(int i=0;i<idxs.Length;i++){
                        int ci;
                        if(Int32.TryParse(idxs[i],NumberStyles.Integer,CultureInfo.InvariantCulture,out ci)&&ci>=0&&ci<totalChunks)doneIndices.Add(ci);
                    }
                }
                return true;
            }catch(Exception ex){
                SafeDiagnostic.Transition("updates","chunks_read:"+ex.GetType().Name);
                return false;
            }
        }
        internal static void SaveChunkState(string chunksPath,string expectedHashTag,string etag,long totalSize,long chunkSize,HashSet<int> doneIndices){
            if(String.IsNullOrEmpty(chunksPath))return;
            string safeEtag=UpdateHttp.IsSafeETag(etag)?etag.Trim():"";
            var sorted=new List<int>(doneIndices);
            sorted.Sort();
            var sb=new StringBuilder();
            for(int i=0;i<sorted.Count;i++){
                if(i>0)sb.Append(',');
                sb.Append(sorted[i].ToString(CultureInfo.InvariantCulture));
            }
            string line=(expectedHashTag??"")+"|"+safeEtag+"|"+totalSize.ToString(CultureInfo.InvariantCulture)+"|"+chunkSize.ToString(CultureInfo.InvariantCulture)+"|"+sb.ToString();
            try{AtomicText.Write(chunksPath,line);}
            catch(IOException ex){SafeDiagnostic.Transition("updates","chunks_write:"+ex.GetType().Name);}
            catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("updates","chunks_write:"+ex.GetType().Name);}
        }
        internal static long ContiguousChunkPrefixBytes(string partFilePath,string expectedHashTag){
            string chunksPath=ChunksMetaPath(partFilePath);
            string etag;long ts,cs;HashSet<int> done;
            if(!TryLoadChunkState(chunksPath,expectedHashTag,out etag,out ts,out cs,out done)||ts<=0||cs<=0)return 0;
            int totalChunks=(int)((ts+cs-1)/cs);
            long prefix=0;
            for(int i=0;i<totalChunks;i++){
                if(!done.Contains(i))break;
                long cEnd=Math.Min(ts,(i+1)*cs);
                prefix=cEnd;
            }
            return prefix;
        }
        internal static long CompletedChunkBytes(string partFilePath,string expectedHashTag){
            string chunksPath=ChunksMetaPath(partFilePath);
            string etag;long ts,cs;HashSet<int> done;
            if(!TryLoadChunkState(chunksPath,expectedHashTag,out etag,out ts,out cs,out done)||ts<=0||cs<=0)return 0;
            long total=0;
            foreach(int i in done){
                long s=i*cs;
                long e=Math.Min(ts,s+cs);
                if(e>s)total+=(e-s);
            }
            return total;
        }
        static void TryDeleteChunksFile(string chunksPath){
            try{if(!String.IsNullOrEmpty(chunksPath)&&File.Exists(chunksPath))File.Delete(chunksPath);}
            catch(IOException ex){SafeDiagnostic.Transition("updates","chunks_del_fb:"+ex.GetType().Name);}
            catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("updates","chunks_del_fb:"+ex.GetType().Name);}
        }
        internal static void TruncatePartToContiguousPrefix(string partFilePath,string metaPath,string chunksPath,string expectedHashTag,string etag,long totalSize,long chunkSize,HashSet<int> done){
            long prefix=0;
            int totalChunks=totalSize>0&&chunkSize>0?(int)((totalSize+chunkSize-1)/chunkSize):0;
            for(int i=0;i<totalChunks;i++){
                if(!done.Contains(i))break;
                prefix=Math.Min(totalSize,(i+1)*chunkSize);
            }
            if(prefix<=0||!File.Exists(partFilePath)){
                DeletePartFiles(partFilePath,metaPath);
                TryDeleteChunksFile(chunksPath);
                return;
            }
            try{
                using(var fs=new FileStream(partFilePath,FileMode.Open,FileAccess.Write,FileShare.None)){
                    fs.SetLength(prefix);
                    fs.Flush(true);
                }
                WritePartMeta(metaPath,expectedHashTag,etag);
                TryDeleteChunksFile(chunksPath);
            }catch(IOException ex){
                SafeDiagnostic.Transition("updates","part_trunc_fb:"+ex.GetType().Name);
                DeletePartFiles(partFilePath,metaPath);
                TryDeleteChunksFile(chunksPath);
            }catch(UnauthorizedAccessException ex){
                SafeDiagnostic.Transition("updates","part_trunc_fb:"+ex.GetType().Name);
                DeletePartFiles(partFilePath,metaPath);
                TryDeleteChunksFile(chunksPath);
            }
        }
        // Returns true if transfer completed; returns false if caller should cleanly fall back to single-stream DownloadResumable.
        static bool IsSameETag(string expected,string actual){
            if(String.IsNullOrWhiteSpace(expected)||String.IsNullOrWhiteSpace(actual))return true;
            string a=expected.Trim();
            string b=actual.Trim();
            if(a.StartsWith("W/",StringComparison.OrdinalIgnoreCase))a=a.Substring(2).Trim();
            if(b.StartsWith("W/",StringComparison.OrdinalIgnoreCase))b=b.Substring(2).Trim();
            return String.Equals(a,b,StringComparison.Ordinal);
        }
        static bool TryParseRetryAfterSeconds(string retryAfter,DateTime utcNow,out long seconds){
            seconds=0;
            if(String.IsNullOrWhiteSpace(retryAfter))return false;
            string trimmed=retryAfter.Trim();
            long rawSec;
            if(Int64.TryParse(trimmed,NumberStyles.None,CultureInfo.InvariantCulture,out rawSec)&&rawSec>=0){
                seconds=rawSec;
                return true;
            }
            DateTime date;
            if(DateTime.TryParseExact(trimmed,"R",CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out date)){
                DateTime target=date.Kind==DateTimeKind.Utc?date:date.ToUniversalTime();
                long diff=(long)Math.Ceiling((target-utcNow).TotalSeconds);
                if(diff>0){seconds=diff;return true;}
            }
            return false;
        }
        static bool IsHardQuota429(UpdateResponse resp,out long retryAfterSeconds){
            retryAfterSeconds=0;
            bool hasRetry=TryParseRetryAfterSeconds(resp!=null?resp.RetryAfter:null,DateTime.UtcNow,out retryAfterSeconds);
            if(hasRetry&&retryAfterSeconds>10)return true;
            if(resp!=null&&String.Equals((resp.RateLimitRemaining??"").Trim(),"0",StringComparison.Ordinal))return true;
            return false;
        }
        sealed class ChunkAttempt {
            internal readonly int ChunkIndex;
            internal readonly bool IsHedge;
            internal readonly long StartMs;
            internal readonly UpdateAttemptWatchdog Watchdog;
            internal long BytesRead;
            internal bool Active=true;
            internal ChunkAttempt(int chunkIndex,bool isHedge,long startMs,UpdateAttemptWatchdog watchdog){
                ChunkIndex=chunkIndex;IsHedge=isHedge;StartMs=startMs;Watchdog=watchdog;
            }
        }
        internal static bool DownloadChunkedSponsor(
            IChunkedUpdateTransport transport,
            Uri uri,
            string partFilePath,
            string metaPath,
            string expectedHashTag,
            long limit,
            CancellationToken token,
            Action<long,long> progress,
            string supporterToken,
            int chunkRetryCount,
            int retryDelayMs,
            UpdateWatchdogPolicy watchdogPolicy=null,
            Action<UpdateTransferTelemetry> telemetryProgress=null){
            if(transport==null)throw new ArgumentNullException("transport");
            if(String.IsNullOrEmpty(partFilePath))throw new ArgumentNullException("partFilePath");
            if(limit<0)throw new ArgumentOutOfRangeException("limit");
            var policy=watchdogPolicy??UpdateWatchdogPolicy.Default;
            var speedWindow=new UpdateSpeedWindow(policy.SpeedWindowMs,policy.SpeedMinSpanMs);
            var transferWatch=Stopwatch.StartNew();
            long maxReported=0;
            Action<long,long,int> emitProgress=delegate(long bytes,long total,int activeStreams){
                if(bytes<maxReported)bytes=maxReported;
                if(total>0&&bytes>total)bytes=total;
                maxReported=bytes;
                long bps=speedWindow.Sample(transferWatch.ElapsedMilliseconds,bytes);
                if(telemetryProgress!=null)telemetryProgress(new UpdateTransferTelemetry(bytes,total,bps,Math.Max(1,activeStreams)));
                if(progress!=null)progress(bytes,total);
            };
            string chunksPath=ChunksMetaPath(partFilePath);
            string etag=null;long totalSize=0;long chunkSize=SponsorChunkSize;
            var done=new HashSet<int>();
            bool hasState=TryLoadChunkState(chunksPath,expectedHashTag,out etag,out totalSize,out chunkSize,out done);
            if(hasState){
                try{
                    if(!File.Exists(partFilePath)||new FileInfo(partFilePath).Length!=totalSize||totalSize>limit||totalSize<SponsorMinChunkedSize){
                        hasState=false;
                    }
                }catch(IOException){hasState=false;}
            }
            if(!hasState){
                done.Clear();etag=null;totalSize=0;chunkSize=SponsorChunkSize;
                long probeEnd=Math.Min(limit-1,chunkSize-1);
                if(probeEnd<0)return false;
                Uri currentUri=uri;
                using(var probeWatchdog=new UpdateAttemptWatchdog(token,policy)){
                    try{
                        for(int redirects=0;;redirects++){
                            probeWatchdog.Token.ThrowIfCancellationRequested();ValidateUri(currentUri,redirects!=0);
                            bool sendAuth=redirects==0&&!String.IsNullOrWhiteSpace(supporterToken)&&IsAllowedSponsorEndpoint(currentUri,false);
                            using(var resp=transport.GetBoundedRange(currentUri,0,probeEnd,null,sendAuth?supporterToken:null,false,probeWatchdog.Token)){
                                probeWatchdog.Token.ThrowIfCancellationRequested();
                                if(resp==null)throw new InvalidDataException("Empty update response.");
                                if(resp.Status==301||resp.Status==302||resp.Status==303||resp.Status==307||resp.Status==308){
                                    Uri next;if(redirects>=5||String.IsNullOrEmpty(resp.Location)||!Uri.TryCreate(currentUri,resp.Location,out next))throw new InvalidDataException("Invalid update redirect.");ValidateUri(next,true);currentUri=next;continue;
                                }
                                if(resp.Status==429){
                                    long raSec;
                                    if(IsHardQuota429(resp,out raSec)){
                                        throw new UpdateHttpFailure(resp.Status,resp.RetryAfter,resp.RateLimitRemaining,resp.RateLimitReset);
                                    }
                                    if(retryDelayMs>0&&raSec>0){
                                        token.WaitHandle.WaitOne((int)Math.Min(raSec*1000L,10000L));
                                        token.ThrowIfCancellationRequested();
                                    }
                                    return false;
                                }
                                if(resp.Status==416){DeletePartFiles(partFilePath,metaPath);return false;}
                                if(resp.Status==200){
                                    // Server does not support Range; stream the full body right here instead of refetching.
                                    if(resp.Length>limit)throw new InvalidDataException("Update download exceeds its limit.");
                                    if(resp.Body==null)throw new InvalidDataException("Empty update response body.");
                                    var headerCheck=new ZipHeaderVerifier();
                                    byte[] fullBuf=new byte[65536];long fullCount=0;long lastEmit=0;
                                    bool partCreated=false;
                                    try{
                                        FileStream output=null;
                                        try{
                                            while(true){
                                                probeWatchdog.Token.ThrowIfCancellationRequested();
                                                int read=resp.Body.Read(fullBuf,0,fullBuf.Length);
                                                probeWatchdog.Token.ThrowIfCancellationRequested();if(read==0)break;
                                                byte[] wBuf;int wOff,wCnt;
                                                if(!headerCheck.CheckAndBuffer(fullBuf,0,read,out wBuf,out wOff,out wCnt))continue;
                                                if(output==null){
                                                    WritePartMeta(metaPath,expectedHashTag,resp.ETag);
                                                    try{if(File.Exists(chunksPath))File.Delete(chunksPath);}catch(IOException ex){SafeDiagnostic.Transition("updates","chunks_del_200:"+ex.GetType().Name);}
                                                    output=new FileStream(partFilePath,FileMode.Create,FileAccess.Write,FileShare.None);
                                                    partCreated=true;
                                                }
                                                fullCount+=wCnt;
                                                if(fullCount>limit)throw new InvalidDataException("Update download exceeds its limit.");
                                                probeWatchdog.RecordProgress(fullCount);
                                                output.Write(wBuf,wOff,wCnt);
                                                long nowMs=transferWatch.ElapsedMilliseconds;
                                                if(nowMs-lastEmit>=policy.ProgressSampleIntervalMs||(resp.Length>0&&fullCount==resp.Length)){
                                                    lastEmit=nowMs;emitProgress(fullCount,resp.Length,1);
                                                }
                                            }
                                            if(output!=null)output.Flush();
                                        }finally{if(output!=null)output.Dispose();}
                                    }catch(InvalidDataException){
                                        if(!partCreated)DeletePartFiles(partFilePath,metaPath);
                                        throw;
                                    }
                                    if(resp.Length>=0&&resp.Length!=fullCount)throw new InvalidDataException("Truncated update download.");
                                    if(fullCount==0)throw new InvalidDataException("Empty update response body.");
                                    return true;
                                }
                                if(resp.Status!=206)throw new UpdateHttpFailure(resp.Status,resp.RetryAfter,resp.RateLimitRemaining,resp.RateLimitReset);
                                long rs,re,rt;
                                if(!TryParseContentRange(resp.ContentRange,out rs,out re,out rt)||rs!=0||rt>limit||re<rs)return false;
                                if(resp.Body==null)throw new InvalidDataException("Empty update response body.");
                                etag=UpdateHttp.IsSafeETag(resp.ETag)?resp.ETag.Trim():null;
                                totalSize=rt;
                                long gotLen=re-rs+1;
                                var zipHeader=new ZipHeaderVerifier();
                                if(totalSize<SponsorMinChunkedSize||re+1>=totalSize){
                                    byte[] firstBuf=new byte[65536];long fc=0;long lastEmit=0;
                                    FileStream output=null;
                                    try{
                                        while(true){
                                            probeWatchdog.Token.ThrowIfCancellationRequested();
                                            int read=resp.Body.Read(firstBuf,0,firstBuf.Length);
                                            probeWatchdog.Token.ThrowIfCancellationRequested();if(read==0)break;
                                            byte[] wBuf;int wOff,wCnt;
                                            if(!zipHeader.CheckAndBuffer(firstBuf,0,read,out wBuf,out wOff,out wCnt))continue;
                                            if(output==null)output=new FileStream(partFilePath,FileMode.Create,FileAccess.Write,FileShare.None);
                                            fc+=wCnt;if(fc>limit)throw new InvalidDataException("Update download exceeds its limit.");
                                            probeWatchdog.RecordProgress(fc);
                                            output.Write(wBuf,wOff,wCnt);
                                            long nowMs=transferWatch.ElapsedMilliseconds;
                                            if(nowMs-lastEmit>=policy.ProgressSampleIntervalMs||fc==gotLen){
                                                lastEmit=nowMs;emitProgress(fc,totalSize,1);
                                            }
                                        }
                                        if(output!=null)output.Flush();
                                    }finally{if(output!=null)output.Dispose();}
                                    if(fc!=gotLen)throw new InvalidDataException("Truncated update download.");
                                    WritePartMeta(metaPath,expectedHashTag,etag);
                                    if(re+1>=totalSize)return true;
                                    return false;
                                }
                                // Read chunk 0 completely (validating PK magic before creating .part), pre-allocate, persist .chunks.
                                byte[] chunk0=new byte[gotLen];
                                int pos=0;long lastChunk0Emit=0;
                                while(pos<chunk0.Length){
                                    probeWatchdog.Token.ThrowIfCancellationRequested();
                                    int read=resp.Body.Read(chunk0,pos,chunk0.Length-pos);
                                    probeWatchdog.Token.ThrowIfCancellationRequested();
                                    if(read==0)throw new InvalidDataException("Truncated update download.");
                                    zipHeader.Check(chunk0,pos,read);
                                    pos+=read;
                                    probeWatchdog.RecordProgress(pos);
                                    long nowMs=transferWatch.ElapsedMilliseconds;
                                    if(nowMs-lastChunk0Emit>=policy.ProgressSampleIntervalMs||pos==chunk0.Length){
                                        lastChunk0Emit=nowMs;emitProgress(pos,totalSize,1);
                                    }
                                }
                                if(re+1!=chunkSize){
                                    chunkSize=Math.Max(262144L,re+1);
                                }
                                using(var output=new FileStream(partFilePath,FileMode.Create,FileAccess.Write,FileShare.None)){
                                    output.SetLength(totalSize);
                                    output.Seek(0,SeekOrigin.Begin);
                                    output.Write(chunk0,0,chunk0.Length);
                                    output.Flush();
                                }
                                WritePartMeta(metaPath,expectedHashTag,etag);
                                if(re+1==chunkSize)done.Add(0);
                                SaveChunkState(chunksPath,expectedHashTag,etag,totalSize,chunkSize,done);
                                emitProgress(chunk0.Length,totalSize,1);
                                break;
                            }
                        }
                    }catch(Exception ex){
                        var mapped=probeWatchdog.MapExceptionIfWatchdog(ex);
                        if(mapped!=null)throw mapped;
                        throw;
                    }
                }
            }

            int totalChunks=(int)((totalSize+chunkSize-1)/chunkSize);
            var pending=new Queue<int>();
            long completedBytes=0;
            for(int i=0;i<totalChunks;i++){
                long s=i*chunkSize;
                long e=Math.Min(totalSize-1,s+chunkSize-1);
                if(done.Contains(i))completedBytes+=(e-s+1);
                else pending.Enqueue(i);
            }
            maxReported=completedBytes;
            if(completedBytes>0&&(progress!=null||telemetryProgress!=null))emitProgress(completedBytes,totalSize,1);
            if(pending.Count==0){
                try{if(File.Exists(chunksPath))File.Delete(chunksPath);}catch(IOException ex){SafeDiagnostic.Transition("updates","chunks_del_done:"+ex.GetType().Name);}
                return true;
            }

            object queueGate=new object();
            object fileGate=new object();
            var committedDone=new HashSet<int>(done);
            var inFlight=new Dictionary<int,List<ChunkAttempt>>();
            var committing=new HashSet<int>();
            var chunkRetryCounts=new Dictionary<int,int>();
            bool fallbackToSingle=false;
            bool resetPartOnFallback=false;
            bool hedgeDisabled=false;
            long shortRetryAfterSeconds=0;
            Exception fatalEx=null;
            int maxChunkRetries=Math.Max(0,chunkRetryCount);
            int maxAttemptsPerChunk=Math.Max(1,policy.MaxAttemptsPerChunk);

            Action sampleAggregated=delegate(){
                long totalNow;
                int activeStreams=0;
                lock(queueGate){
                    if(fallbackToSingle||fatalEx!=null)return;
                    long inflightMax=0;
                    foreach(var kv in inFlight){
                        if(done.Contains(kv.Key))continue;
                        long best=0;
                        var attempts=kv.Value;
                        for(int i=0;i<attempts.Count;i++){
                            var a=attempts[i];
                            if(a.Active)activeStreams++;
                            long br=Interlocked.Read(ref a.BytesRead);
                            if(br>best)best=br;
                        }
                        inflightMax+=best;
                    }
                    totalNow=Math.Min(totalSize,Math.Max(maxReported,completedBytes+inflightMax));
                    maxReported=totalNow;
                }
                if(progress!=null||telemetryProgress!=null){
                    emitProgress(totalNow,totalSize,activeStreams);
                }
            };

            using(var linkedCts=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(var progressTimer=(progress!=null||telemetryProgress!=null)&&policy.ProgressSampleIntervalMs>0?new Timer(delegate{sampleAggregated();},null,policy.ProgressSampleIntervalMs,policy.ProgressSampleIntervalMs):null){
                int workerCount=Math.Min(SponsorMaxConcurrency,Math.Max(2,pending.Count));
                var workers=new Thread[workerCount];
                for(int w=0;w<workerCount;w++){
                    workers[w]=new Thread(delegate(){
                        while(true){
                            int idx=-1;
                            bool isHedge=false;
                            bool shouldWait=false;
                            ChunkAttempt attempt=null;
                            UpdateAttemptWatchdog watchdog=null;
                            long nowMs=transferWatch.ElapsedMilliseconds;
                            lock(queueGate){
                                if(fallbackToSingle||fatalEx!=null||linkedCts.IsCancellationRequested||done.Count>=totalChunks)return;
                                if(pending.Count>0){
                                    idx=pending.Dequeue();
                                    isHedge=false;
                                }else if(!hedgeDisabled&&policy.TailHedgeDelayMs>=0&&maxAttemptsPerChunk>1){
                                    long oldestStart=Int64.MaxValue;
                                    foreach(var kv in inFlight){
                                        int cIdx=kv.Key;
                                        if(done.Contains(cIdx)||committing.Contains(cIdx))continue;
                                        var list=kv.Value;
                                        if(list.Count==0||list.Count>=maxAttemptsPerChunk)continue;
                                        long firstStart=list[0].StartMs;
                                        if(nowMs-firstStart>=policy.TailHedgeDelayMs&&firstStart<oldestStart){
                                            oldestStart=firstStart;
                                            idx=cIdx;
                                        }
                                    }
                                    if(idx>=0)isHedge=true;
                                    else shouldWait=true;
                                }else if(inFlight.Count>0||committing.Count>0){
                                    shouldWait=true;
                                }else{
                                    return;
                                }
                                if(idx>=0){
                                    watchdog=new UpdateAttemptWatchdog(linkedCts.Token,policy);
                                    attempt=new ChunkAttempt(idx,isHedge,nowMs,watchdog);
                                    List<ChunkAttempt> list;
                                    if(!inFlight.TryGetValue(idx,out list)){list=new List<ChunkAttempt>();inFlight[idx]=list;}
                                    list.Add(attempt);
                                    if(isHedge)SafeDiagnostic.Transition("updates","chunk_"+idx+"_hedge_start");
                                }
                            }
                            if(shouldWait){
                                int waitMs=Math.Max(20,policy.HedgePollIntervalMs);
                                if(linkedCts.Token.WaitHandle.WaitOne(waitMs))return;
                                continue;
                            }

                            long cStart=idx*chunkSize;
                            long cEnd=Math.Min(totalSize-1,cStart+chunkSize-1);
                            long expectedLen=cEnd-cStart+1;
                            bool attemptOwnsCommit=false;
                            try{
                                byte[] buf=null;
                                Uri cur=uri;
                                for(int redirects=0;;redirects++){
                                    watchdog.Token.ThrowIfCancellationRequested();ValidateUri(cur,redirects!=0);
                                    int priorRetries=0;
                                    lock(queueGate){chunkRetryCounts.TryGetValue(idx,out priorRetries);}
                                    bool sendAuth=redirects==0&&!String.IsNullOrWhiteSpace(supporterToken)&&IsAllowedSponsorEndpoint(cur,false);
                                    using(var resp=transport.GetBoundedRange(cur,cStart,cEnd,etag,sendAuth?supporterToken:null,isHedge||priorRetries>0,watchdog.Token)){
                                        watchdog.Token.ThrowIfCancellationRequested();
                                        if(resp==null)throw new InvalidDataException("Empty update response.");
                                        if(resp.Status==301||resp.Status==302||resp.Status==303||resp.Status==307||resp.Status==308){
                                            Uri next;if(redirects>=5||String.IsNullOrEmpty(resp.Location)||!Uri.TryCreate(cur,resp.Location,out next))throw new InvalidDataException("Invalid update redirect.");ValidateUri(next,true);cur=next;continue;
                                        }
                                        if(resp.Status==429){
                                            long raSec;
                                            if(IsHardQuota429(resp,out raSec)){
                                                lock(queueGate){hedgeDisabled=true;if(fatalEx==null)fatalEx=new UpdateHttpFailure(resp.Status,resp.RetryAfter,resp.RateLimitRemaining,resp.RateLimitReset);}
                                            }else{
                                                lock(queueGate){hedgeDisabled=true;fallbackToSingle=true;if(raSec>shortRetryAfterSeconds)shortRetryAfterSeconds=raSec;}
                                            }
                                            linkedCts.Cancel();
                                            return;
                                        }
                                        if(resp.Status==200||resp.Status==416){
                                            lock(queueGate){fallbackToSingle=true;resetPartOnFallback=true;}
                                            linkedCts.Cancel();
                                            return;
                                        }
                                        if(resp.Status!=206)throw new UpdateHttpFailure(resp.Status,resp.RetryAfter,resp.RateLimitRemaining,resp.RateLimitReset);
                                        if(etag!=null&&UpdateHttp.IsSafeETag(resp.ETag)&&!IsSameETag(etag,resp.ETag)){
                                            lock(queueGate){fallbackToSingle=true;resetPartOnFallback=true;}
                                            linkedCts.Cancel();
                                            return;
                                        }
                                        long rs,re,rt;
                                        if(!TryParseContentRange(resp.ContentRange,out rs,out re,out rt)||rs!=cStart||re!=cEnd||rt!=totalSize){
                                            lock(queueGate){fallbackToSingle=true;resetPartOnFallback=true;}
                                            linkedCts.Cancel();
                                            return;
                                        }
                                        if(resp.Body==null)throw new InvalidDataException("Empty update response body.");
                                        var zipHeader=new ZipHeaderVerifier();
                                        buf=new byte[expectedLen];
                                        int pos=0;
                                        while(pos<buf.Length){
                                            watchdog.Token.ThrowIfCancellationRequested();
                                            int read=resp.Body.Read(buf,pos,buf.Length-pos);
                                            watchdog.Token.ThrowIfCancellationRequested();
                                            if(read==0)throw new InvalidDataException("Truncated update download.");
                                            if(idx==0)zipHeader.Check(buf,pos,read);
                                            pos+=read;
                                            Interlocked.Exchange(ref attempt.BytesRead,pos);
                                            watchdog.RecordProgress(pos);
                                        }
                                        break;
                                    }
                                }

                                List<ChunkAttempt> losers=null;
                                lock(queueGate){
                                    if(done.Contains(idx)||committing.Contains(idx)||fallbackToSingle||fatalEx!=null||linkedCts.IsCancellationRequested){
                                        return;
                                    }
                                    committing.Add(idx);
                                    attemptOwnsCommit=true;
                                    List<ChunkAttempt> activeList;
                                    if(inFlight.TryGetValue(idx,out activeList)){
                                        for(int i=0;i<activeList.Count;i++){
                                            if(!ReferenceEquals(activeList[i],attempt)){
                                                if(losers==null)losers=new List<ChunkAttempt>();
                                                losers.Add(activeList[i]);
                                            }
                                        }
                                    }
                                }
                                if(losers!=null){
                                    for(int i=0;i<losers.Count;i++){
                                        losers[i].Watchdog.AbortAsHedgedLoser();
                                    }
                                }
                                lock(fileGate){
                                    linkedCts.Token.ThrowIfCancellationRequested();
                                    using(var output=new FileStream(partFilePath,FileMode.Open,FileAccess.Write,FileShare.None)){
                                        output.Seek(cStart,SeekOrigin.Begin);
                                        output.Write(buf,0,buf.Length);
                                        output.Flush();
                                    }
                                    committedDone.Add(idx);
                                    SaveChunkState(chunksPath,expectedHashTag,etag,totalSize,chunkSize,committedDone);
                                }
                                long doneNow;
                                lock(queueGate){
                                    committing.Remove(idx);
                                    attemptOwnsCommit=false;
                                    done.Add(idx);
                                    inFlight.Remove(idx);
                                    completedBytes+=buf.Length;
                                    if(completedBytes>maxReported)maxReported=completedBytes;
                                    doneNow=maxReported;
                                }
                                if(progress!=null||telemetryProgress!=null)sampleAggregated();
                            }catch(Exception ex){
                                if(watchdog.WasAbortedByHedge)return;
                                if(token.IsCancellationRequested){
                                    lock(queueGate){if(fatalEx==null)fatalEx=new OperationCanceledException(token);}
                                    return;
                                }
                                if(linkedCts.IsCancellationRequested)return;
                                Exception effective=watchdog.MapExceptionIfWatchdog(ex)??ex;
                                bool shouldRequeue=false;
                                int retryNum=0;
                                lock(queueGate){
                                    if(attemptOwnsCommit){committing.Remove(idx);attemptOwnsCommit=false;}
                                    attempt.Active=false;
                                    List<ChunkAttempt> list;
                                    bool otherStillActive=false;
                                    if(inFlight.TryGetValue(idx,out list)){
                                        list.Remove(attempt);
                                        otherStillActive=list.Count>0;
                                        if(list.Count==0)inFlight.Remove(idx);
                                    }
                                    if(done.Contains(idx)||committing.Contains(idx))return;
                                    if(otherStillActive){
                                        // Another racing attempt for this chunk is still alive; let it finish without burning retry budget.
                                        return;
                                    }
                                    int usedRetries;
                                    chunkRetryCounts.TryGetValue(idx,out usedRetries);
                                    if(usedRetries>=maxChunkRetries||!UpdateDownload.IsTransientDownloadError(effective)){
                                        if(fatalEx==null)fatalEx=effective;
                                        linkedCts.Cancel();
                                        return;
                                    }
                                    retryNum=usedRetries+1;
                                    chunkRetryCounts[idx]=retryNum;
                                    pending.Enqueue(idx);
                                    shouldRequeue=true;
                                }
                                if(shouldRequeue){
                                    SafeDiagnostic.Transition("updates","chunk_"+idx+"_retry_"+retryNum+":"+effective.GetType().Name);
                                    int delay=Math.Min(4800,Math.Max(0,retryDelayMs)*retryNum);
                                    if(delay>0&&linkedCts.Token.WaitHandle.WaitOne(delay))return;
                                }
                            }finally{
                                lock(queueGate){
                                    if(attemptOwnsCommit)committing.Remove(idx);
                                    attempt.Active=false;
                                    List<ChunkAttempt> list;
                                    if(inFlight.TryGetValue(idx,out list)){
                                        list.Remove(attempt);
                                        if(list.Count==0)inFlight.Remove(idx);
                                    }
                                }
                                watchdog.Dispose();
                            }
                        }
                    });
                    workers[w].IsBackground=true;
                    workers[w].Start();
                }
                for(int w=0;w<workerCount;w++)workers[w].Join();
            }

            token.ThrowIfCancellationRequested();
            if(fatalEx is UpdateHttpFailure){
                TruncatePartToContiguousPrefix(partFilePath,metaPath,chunksPath,expectedHashTag,etag,totalSize,chunkSize,done);
                throw fatalEx;
            }
            if(fallbackToSingle){
                if(resetPartOnFallback){
                    DeletePartFiles(partFilePath,metaPath);
                    TryDeleteChunksFile(chunksPath);
                }else{
                    TruncatePartToContiguousPrefix(partFilePath,metaPath,chunksPath,expectedHashTag,etag,totalSize,chunkSize,done);
                }
                if(retryDelayMs>0&&shortRetryAfterSeconds>0){
                    token.WaitHandle.WaitOne((int)Math.Min(shortRetryAfterSeconds*1000L,10000L));
                    token.ThrowIfCancellationRequested();
                }
                return false;
            }
            if(fatalEx!=null)throw fatalEx;
            if(done.Count!=totalChunks)throw new InvalidDataException("Truncated update download.");
            try{if(File.Exists(chunksPath))File.Delete(chunksPath);}catch(IOException ex){SafeDiagnostic.Transition("updates","chunks_del_fin:"+ex.GetType().Name);}
            return true;
        }
        sealed class MultiChunkAttempt {
            internal readonly int ChunkIndex;
            internal readonly UpdateOriginRoute Route;
            internal readonly bool IsHedge;
            internal readonly long StartMs;
            internal readonly UpdateAttemptWatchdog Watchdog;
            internal long BytesRead;
            internal bool Active=true;
            internal MultiChunkAttempt(int chunkIndex,UpdateOriginRoute route,bool isHedge,long startMs,UpdateAttemptWatchdog watchdog){
                ChunkIndex=chunkIndex;Route=route;IsHedge=isHedge;StartMs=startMs;Watchdog=watchdog;
            }
        }
        internal static bool DownloadChunkedMultiOrigin(
            IChunkedUpdateTransport transport,
            IList<UpdateOriginRoute> allRoutes,
            string partFilePath,
            string metaPath,
            string expectedHashTag,
            long limit,
            CancellationToken token,
            Action<long,long> progress,
            string supporterToken,
            int chunkRetryCount,
            int retryDelayMs,
            UpdateWatchdogPolicy watchdogPolicy=null,
            Action<UpdateTransferTelemetry> telemetryProgress=null){
            if(transport==null)throw new ArgumentNullException("transport");
            if(allRoutes==null||allRoutes.Count==0)return false;
            var policy=watchdogPolicy??UpdateWatchdogPolicy.Default;
            var rangePool=new List<UpdateOriginRoute>();
            long consensusSize=0;
            for(int i=0;i<allRoutes.Count;i++){
                var r=allRoutes[i];
                if(r==null||r.Disabled||!r.SupportsRange||r.TotalSize<=0||r.TotalSize>limit)continue;
                if(consensusSize==0)consensusSize=r.TotalSize;
                if(r.TotalSize==consensusSize)rangePool.Add(r);
            }
            if(rangePool.Count==0||consensusSize<SponsorMinChunkedSize)return false;

            string chunksPath=ChunksMetaPath(partFilePath);
            string savedEtag=null;long totalSize=consensusSize;long chunkSize=SponsorChunkSize;
            var done=new HashSet<int>();
            bool hasState=TryLoadChunkState(chunksPath,expectedHashTag,out savedEtag,out totalSize,out chunkSize,out done);
            if(!hasState||totalSize!=consensusSize||!File.Exists(partFilePath)){
                done.Clear();totalSize=consensusSize;chunkSize=SponsorChunkSize;
                try{
                    using(var fs=new FileStream(partFilePath,FileMode.Create,FileAccess.Write,FileShare.None)){
                        fs.SetLength(totalSize);
                        fs.Flush();
                    }
                    WritePartMeta(metaPath,expectedHashTag,rangePool[0].ETag);
                    SaveChunkState(chunksPath,expectedHashTag,rangePool[0].ETag,totalSize,chunkSize,done);
                }catch(IOException){return false;}
            }else{
                try{if(new FileInfo(partFilePath).Length!=totalSize)return false;}catch(IOException){return false;}
            }

            int totalChunks=(int)((totalSize+chunkSize-1)/chunkSize);
            var pending=new Queue<int>();
            long completedBytes=0;
            for(int i=0;i<totalChunks;i++){
                long s=i*chunkSize;
                long e=Math.Min(totalSize-1,s+chunkSize-1);
                if(done.Contains(i))completedBytes+=(e-s+1);
                else pending.Enqueue(i);
            }
            if(pending.Count==0){
                try{if(File.Exists(chunksPath))File.Delete(chunksPath);}catch(IOException ex){SafeDiagnostic.Transition("updates","chunks_del_m_done:"+ex.GetType().Name);}
                return true;
            }

            var speedWindow=new UpdateSpeedWindow(policy.SpeedWindowMs,policy.SpeedMinSpanMs);
            var transferWatch=Stopwatch.StartNew();
            long maxReported=completedBytes;
            Action<long,long,int> emitProgress=delegate(long bytes,long total,int activeStreams){
                if(bytes<maxReported)bytes=maxReported;
                if(total>0&&bytes>total)bytes=total;
                maxReported=bytes;
                long bps=speedWindow.Sample(transferWatch.ElapsedMilliseconds,bytes);
                if(telemetryProgress!=null)telemetryProgress(new UpdateTransferTelemetry(bytes,total,bps,Math.Max(1,activeStreams)));
                if(progress!=null)progress(bytes,total);
            };
            if(completedBytes>0&&(progress!=null||telemetryProgress!=null))emitProgress(completedBytes,totalSize,1);

            object queueGate=new object();
            object fileGate=new object();
            var committedDone=new HashSet<int>(done);
            var inFlight=new Dictionary<int,List<MultiChunkAttempt>>();
            var committing=new HashSet<int>();
            var chunkRetryCounts=new Dictionary<int,int>();
            int rrCursor=0;
            bool fallbackToSingle=false;
            bool hedgeDisabled=false;
            Exception fatalEx=null;
            int maxChunkRetries=Math.Max(0,chunkRetryCount);
            int maxAttemptsPerChunk=Math.Max(1,policy.MaxAttemptsPerChunk);

            Func<string,long,UpdateOriginRoute> pickRoute=delegate(string avoidRouteId,long nowMs){
                int n=rangePool.Count;
                int start=rrCursor;
                UpdateOriginRoute fallbackAvoid=null;
                UpdateOriginRoute soonestCooldown=null;
                int enabledCount=0;
                for(int k=0;k<n;k++){
                    int ri=(start+k)%n;
                    var cand=rangePool[ri];
                    if(cand.Disabled)continue;
                    enabledCount++;
                    if(cand.CooldownUntilMs>nowMs){
                        if(soonestCooldown==null||cand.CooldownUntilMs<soonestCooldown.CooldownUntilMs)soonestCooldown=cand;
                        continue;
                    }
                    if(avoidRouteId!=null&&String.Equals(cand.Id,avoidRouteId,StringComparison.Ordinal)){
                        if(fallbackAvoid==null)fallbackAvoid=cand;
                        continue;
                    }
                    rrCursor=(ri+1)%n;
                    return cand;
                }
                if(fallbackAvoid!=null)return fallbackAvoid;
                if(enabledCount==0)return null;
                return soonestCooldown;
            };

            Action sampleAggregated=delegate(){
                long totalNow;int activeStreams=0;
                lock(queueGate){
                    if(fallbackToSingle||fatalEx!=null)return;
                    long inflightMax=0;
                    foreach(var kv in inFlight){
                        if(done.Contains(kv.Key))continue;
                        long best=0;var attempts=kv.Value;
                        for(int i=0;i<attempts.Count;i++){
                            var a=attempts[i];
                            if(a.Active)activeStreams++;
                            long br=Interlocked.Read(ref a.BytesRead);
                            if(br>best)best=br;
                        }
                        inflightMax+=best;
                    }
                    totalNow=Math.Min(totalSize,Math.Max(maxReported,completedBytes+inflightMax));
                    maxReported=totalNow;
                }
                if(progress!=null||telemetryProgress!=null)emitProgress(totalNow,totalSize,activeStreams);
            };

            using(var linkedCts=CancellationTokenSource.CreateLinkedTokenSource(token))
            using(var progressTimer=(progress!=null||telemetryProgress!=null)&&policy.ProgressSampleIntervalMs>0?new Timer(delegate{sampleAggregated();},null,policy.ProgressSampleIntervalMs,policy.ProgressSampleIntervalMs):null){
                int workerCount=Math.Min(SponsorMaxConcurrency,Math.Max(2,pending.Count));
                var workers=new Thread[workerCount];
                for(int w=0;w<workerCount;w++){
                    workers[w]=new Thread(delegate(){
                        while(true){
                            int idx=-1;
                            bool isHedge=false;
                            bool shouldWait=false;
                            UpdateOriginRoute chosenRoute=null;
                            MultiChunkAttempt attempt=null;
                            UpdateAttemptWatchdog watchdog=null;
                            long nowMs=transferWatch.ElapsedMilliseconds;
                            lock(queueGate){
                                if(fallbackToSingle||fatalEx!=null||linkedCts.IsCancellationRequested||done.Count>=totalChunks)return;
                                if(pending.Count>0){
                                    chosenRoute=pickRoute(null,nowMs);
                                    if(chosenRoute==null){fallbackToSingle=true;linkedCts.Cancel();return;}
                                    idx=pending.Dequeue();
                                    isHedge=false;
                                }else if(!hedgeDisabled&&policy.TailHedgeDelayMs>=0&&maxAttemptsPerChunk>1){
                                    long oldestStart=Int64.MaxValue;
                                    string firstRouteId=null;
                                    foreach(var kv in inFlight){
                                        int cIdx=kv.Key;
                                        if(done.Contains(cIdx)||committing.Contains(cIdx))continue;
                                        var list=kv.Value;
                                        if(list.Count==0||list.Count>=maxAttemptsPerChunk)continue;
                                        long firstStart=list[0].StartMs;
                                        if(nowMs-firstStart>=policy.TailHedgeDelayMs&&firstStart<oldestStart){
                                            oldestStart=firstStart;
                                            idx=cIdx;
                                            firstRouteId=list[0].Route.Id;
                                        }
                                    }
                                    if(idx>=0){
                                        chosenRoute=pickRoute(firstRouteId,nowMs);
                                        if(chosenRoute==null){idx=-1;shouldWait=true;}
                                        else isHedge=true;
                                    }else shouldWait=true;
                                }else if(inFlight.Count>0||committing.Count>0){
                                    shouldWait=true;
                                }else{
                                    return;
                                }
                                if(idx>=0){
                                    watchdog=new UpdateAttemptWatchdog(linkedCts.Token,policy);
                                    attempt=new MultiChunkAttempt(idx,chosenRoute,isHedge,nowMs,watchdog);
                                    List<MultiChunkAttempt> list;
                                    if(!inFlight.TryGetValue(idx,out list)){list=new List<MultiChunkAttempt>();inFlight[idx]=list;}
                                    list.Add(attempt);
                                    if(isHedge)SafeDiagnostic.Transition("updates","mchunk_"+idx+"_hedge_"+chosenRoute.Id);
                                }
                            }
                            if(shouldWait){
                                int waitMs=Math.Max(20,policy.HedgePollIntervalMs);
                                if(linkedCts.Token.WaitHandle.WaitOne(waitMs))return;
                                continue;
                            }

                            long cStart=idx*chunkSize;
                            long cEnd=Math.Min(totalSize-1,cStart+chunkSize-1);
                            long expectedLen=cEnd-cStart+1;
                            bool attemptOwnsCommit=false;
                            bool routeDisableOnError=false;
                            try{
                                long coolWait=0;
                                lock(queueGate){if(chosenRoute.CooldownUntilMs>nowMs)coolWait=Math.Min(policy.RouteCooldownMs,chosenRoute.CooldownUntilMs-nowMs);}
                                if(coolWait>0&&linkedCts.Token.WaitHandle.WaitOne((int)coolWait))return;

                                byte[] buf=null;
                                Uri cur=chosenRoute.AssetUri;
                                for(int redirects=0;;redirects++){
                                    watchdog.Token.ThrowIfCancellationRequested();ValidateUri(cur,redirects!=0);
                                    bool sendAuth=redirects==0&&chosenRoute.SendSupporterAuth&&!String.IsNullOrWhiteSpace(supporterToken)&&IsAllowedSponsorEndpoint(cur,false);
                                    string routeEtag=chosenRoute.ETag;
                                    using(var resp=transport.GetBoundedRange(cur,cStart,cEnd,routeEtag,sendAuth?supporterToken:null,isHedge,watchdog.Token)){
                                        watchdog.Token.ThrowIfCancellationRequested();
                                        if(resp==null)throw new IOException("Empty update response.");
                                        if(resp.Status==301||resp.Status==302||resp.Status==303||resp.Status==307||resp.Status==308){
                                            Uri next;if(redirects>=5||String.IsNullOrEmpty(resp.Location)||!Uri.TryCreate(cur,resp.Location,out next))throw new InvalidDataException("Invalid update redirect.");ValidateUri(next,true);cur=next;continue;
                                        }
                                        if(resp.Status==429){
                                            lock(queueGate){
                                                hedgeDisabled=true;
                                                chosenRoute.CooldownUntilMs=transferWatch.ElapsedMilliseconds+Math.Max(1000,policy.RouteCooldownMs);
                                            }
                                            long raSec;
                                            if(IsHardQuota429(resp,out raSec)&&raSec>10){
                                                lock(queueGate){chosenRoute.Disabled=true;}
                                            }
                                            throw new UpdateHttpFailure(resp.Status,resp.RetryAfter,resp.RateLimitRemaining,resp.RateLimitReset);
                                        }
                                        if(resp.Status==200||resp.Status==403||resp.Status==404||resp.Status==416){
                                            routeDisableOnError=true;
                                            throw new UpdateHttpFailure(resp.Status,resp.RetryAfter,resp.RateLimitRemaining,resp.RateLimitReset);
                                        }
                                        if(resp.Status!=206)throw new UpdateHttpFailure(resp.Status,resp.RetryAfter,resp.RateLimitRemaining,resp.RateLimitReset);
                                        if(routeEtag!=null&&UpdateHttp.IsSafeETag(resp.ETag)&&!IsSameETag(routeEtag,resp.ETag)){
                                            routeDisableOnError=true;
                                            throw new InvalidDataException("Route ETag changed mid-transfer.");
                                        }
                                        long rs,re,rt;
                                        if(!TryParseContentRange(resp.ContentRange,out rs,out re,out rt)||rs!=cStart||re!=cEnd||rt!=totalSize){
                                            routeDisableOnError=true;
                                            throw new InvalidDataException("Route returned mismatched Content-Range.");
                                        }
                                        if(resp.Body==null)throw new IOException("Empty update response body.");
                                        var zipHeader=new ZipHeaderVerifier();
                                        buf=new byte[expectedLen];
                                        int pos=0;
                                        while(pos<buf.Length){
                                            watchdog.Token.ThrowIfCancellationRequested();
                                            int read=resp.Body.Read(buf,pos,buf.Length-pos);
                                            watchdog.Token.ThrowIfCancellationRequested();
                                            if(read==0)throw new IOException("Truncated chunk download.");
                                            if(idx==0)zipHeader.Check(buf,pos,read);
                                            pos+=read;
                                            Interlocked.Exchange(ref attempt.BytesRead,pos);
                                            watchdog.RecordProgress(pos);
                                        }
                                        break;
                                    }
                                }

                                List<MultiChunkAttempt> losers=null;
                                lock(queueGate){
                                    if(done.Contains(idx)||committing.Contains(idx)||fallbackToSingle||fatalEx!=null||linkedCts.IsCancellationRequested)return;
                                    committing.Add(idx);
                                    attemptOwnsCommit=true;
                                    List<MultiChunkAttempt> activeList;
                                    if(inFlight.TryGetValue(idx,out activeList)){
                                        for(int i=0;i<activeList.Count;i++){
                                            if(!ReferenceEquals(activeList[i],attempt)){
                                                if(losers==null)losers=new List<MultiChunkAttempt>();
                                                losers.Add(activeList[i]);
                                            }
                                        }
                                    }
                                }
                                if(losers!=null){
                                    for(int i=0;i<losers.Count;i++)losers[i].Watchdog.AbortAsHedgedLoser();
                                }
                                lock(fileGate){
                                    linkedCts.Token.ThrowIfCancellationRequested();
                                    using(var output=new FileStream(partFilePath,FileMode.Open,FileAccess.Write,FileShare.None)){
                                        output.Seek(cStart,SeekOrigin.Begin);
                                        output.Write(buf,0,buf.Length);
                                        output.Flush();
                                    }
                                    committedDone.Add(idx);
                                    SaveChunkState(chunksPath,expectedHashTag,rangePool[0].ETag,totalSize,chunkSize,committedDone);
                                }
                                lock(queueGate){
                                    committing.Remove(idx);
                                    attemptOwnsCommit=false;
                                    done.Add(idx);
                                    inFlight.Remove(idx);
                                    completedBytes+=buf.Length;
                                    if(completedBytes>maxReported)maxReported=completedBytes;
                                }
                                if(progress!=null||telemetryProgress!=null)sampleAggregated();
                            }catch(Exception ex){
                                if(watchdog.WasAbortedByHedge)return;
                                if(token.IsCancellationRequested){
                                    lock(queueGate){if(fatalEx==null)fatalEx=new OperationCanceledException(token);}
                                    return;
                                }
                                if(linkedCts.IsCancellationRequested)return;
                                Exception effective=watchdog.MapExceptionIfWatchdog(ex)??ex;
                                lock(queueGate){
                                    if(attemptOwnsCommit){committing.Remove(idx);attemptOwnsCommit=false;}
                                    attempt.Active=false;
                                    if(routeDisableOnError){
                                        chosenRoute.Disabled=true;
                                        SafeDiagnostic.Transition("updates","route_disabled:"+chosenRoute.Id);
                                    }else{
                                        chosenRoute.CooldownUntilMs=transferWatch.ElapsedMilliseconds+Math.Max(500,policy.RouteCooldownMs);
                                        SafeDiagnostic.Transition("updates","route_cooldown:"+chosenRoute.Id);
                                    }
                                    List<MultiChunkAttempt> list;
                                    bool otherStillActive=false;
                                    if(inFlight.TryGetValue(idx,out list)){
                                        list.Remove(attempt);
                                        otherStillActive=list.Count>0;
                                        if(list.Count==0)inFlight.Remove(idx);
                                    }
                                    if(done.Contains(idx)||committing.Contains(idx)||otherStillActive)return;

                                    bool anyRouteLeft=false;
                                    for(int ri=0;ri<rangePool.Count;ri++)if(!rangePool[ri].Disabled){anyRouteLeft=true;break;}
                                    int usedRetries;
                                    chunkRetryCounts.TryGetValue(idx,out usedRetries);
                                    int budget=Math.Max(maxChunkRetries,rangePool.Count*2);
                                    if(!anyRouteLeft||usedRetries>=budget){
                                        fallbackToSingle=true;
                                        linkedCts.Cancel();
                                        return;
                                    }
                                    // Invalid PK on chunk 0 from a proxy disables only that proxy; on trusted source we also fall back cleanly.
                                    chunkRetryCounts[idx]=usedRetries+1;
                                    pending.Enqueue(idx);
                                }
                                if(retryDelayMs>0&&!routeDisableOnError){
                                    if(linkedCts.Token.WaitHandle.WaitOne(Math.Min(400,retryDelayMs)))return;
                                }
                            }finally{
                                lock(queueGate){
                                    if(attemptOwnsCommit)committing.Remove(idx);
                                    attempt.Active=false;
                                    List<MultiChunkAttempt> list;
                                    if(inFlight.TryGetValue(idx,out list)){
                                        list.Remove(attempt);
                                        if(list.Count==0)inFlight.Remove(idx);
                                    }
                                }
                                watchdog.Dispose();
                            }
                        }
                    });
                    workers[w].IsBackground=true;
                    workers[w].Start();
                }
                for(int w=0;w<workerCount;w++)workers[w].Join();
            }

            token.ThrowIfCancellationRequested();
            if(fallbackToSingle||done.Count!=totalChunks){
                TruncatePartToContiguousPrefix(partFilePath,metaPath,chunksPath,expectedHashTag,rangePool[0].ETag,totalSize,chunkSize,done);
                return false;
            }
            if(fatalEx!=null)throw fatalEx;
            try{if(File.Exists(chunksPath))File.Delete(chunksPath);}catch(IOException ex){SafeDiagnostic.Transition("updates","chunks_del_m_fin:"+ex.GetType().Name);}
            return true;
        }
        internal static void DownloadResumable(IUpdateTransport transport,Uri uri,string partFilePath,string metaPath,string expectedHashTag,long limit,bool disableKeepAlive,CancellationToken token,Action<long,long> progress,Func<TimeSpan> clock=null,string supporterToken=null,UpdateWatchdogPolicy watchdogPolicy=null,Action<UpdateTransferTelemetry> telemetryProgress=null,bool requireZipMagic=false){
            if(transport==null)throw new ArgumentNullException("transport");
            if(String.IsNullOrEmpty(partFilePath))throw new ArgumentNullException("partFilePath");
            if(limit<0)throw new ArgumentOutOfRangeException("limit");
            var resumable=transport as IResumableUpdateTransport;
            var conditional=transport as IConditionalUpdateTransport;
            var authorized=transport as IAuthorizedUpdateTransport;
            var policy=watchdogPolicy??UpdateWatchdogPolicy.Default;
            var speedWindow=new UpdateSpeedWindow(policy.SpeedWindowMs,policy.SpeedMinSpanMs);
            bool useLiveWatchdog=clock==null&&watchdogPolicy!=null||clock==null;
            bool resetDone=false;
            while(true){
                token.ThrowIfCancellationRequested();
                long existingBytes=0;
                string savedEtag=null;
                if(File.Exists(partFilePath)){
                    if(!MetaMatchesHash(metaPath,expectedHashTag)){
                        DeletePartFiles(partFilePath,metaPath);
                    }else{
                        try{existingBytes=new FileInfo(partFilePath).Length;}catch(IOException){existingBytes=0;}
                        if(existingBytes<0||existingBytes>=limit){
                            DeletePartFiles(partFilePath,metaPath);
                            existingBytes=0;
                        }else if(existingBytes>0){
                            savedEtag=ReadPartMetaEtag(metaPath,expectedHashTag);
                        }
                    }
                }
                if(existingBytes>0&&resumable==null){
                    DeletePartFiles(partFilePath,metaPath);
                    existingBytes=0;
                }

                var stopwatch=Stopwatch.StartNew();Func<TimeSpan> activeClock=clock??delegate{return stopwatch.Elapsed;};
                var started=activeClock();var lastData=started;
                Action checkTimeout=delegate{var now=activeClock();CheckTimeout(now-started,now-lastData,true);};
                Uri currentUri=uri;
                bool restartFromZero=false;
                using(var watchdog=useLiveWatchdog?new UpdateAttemptWatchdog(token,policy):null){
                    CancellationToken reqToken=watchdog!=null?watchdog.Token:token;
                    try{
                        for(int redirects=0;;redirects++){
                            reqToken.ThrowIfCancellationRequested();ValidateUri(currentUri,redirects!=0);checkTimeout();
                            bool sendAuth=redirects==0&&!String.IsNullOrWhiteSpace(supporterToken)&&IsAllowedSponsorEndpoint(currentUri,false);
                            UpdateResponse response;
                            if(resumable!=null&&(existingBytes>0||disableKeepAlive)){
                                response=resumable.GetRange(currentUri,existingBytes,savedEtag,sendAuth?supporterToken:null,disableKeepAlive,reqToken);
                            }else{
                                response=SendRequest(transport,conditional,authorized,currentUri,redirects,null,false,true,supporterToken,reqToken);
                            }
                            using(response){
                                reqToken.ThrowIfCancellationRequested();checkTimeout();
                                if(response==null)throw new InvalidDataException("Empty update response.");
                                if(response.Status==301||response.Status==302||response.Status==303||response.Status==307||response.Status==308){
                                    Uri next;if(redirects>=5||String.IsNullOrEmpty(response.Location)||!Uri.TryCreate(currentUri,response.Location,out next))throw new InvalidDataException("Invalid update redirect.");ValidateUri(next,true);currentUri=next;continue;
                                }
                                if(response.Status==416){
                                    DeletePartFiles(partFilePath,metaPath);
                                    if(!resetDone){resetDone=true;restartFromZero=true;break;}
                                    throw new UpdateHttpFailure(response.Status,response.RetryAfter,response.RateLimitRemaining,response.RateLimitReset);
                                }
                                if(response.Status==206){
                                    long rangeStart,rangeEnd,rangeTotal;
                                    if(existingBytes<=0||!TryParseContentRange(response.ContentRange,out rangeStart,out rangeEnd,out rangeTotal)||rangeStart!=existingBytes||rangeTotal>limit){
                                        DeletePartFiles(partFilePath,metaPath);
                                        if(!resetDone){resetDone=true;restartFromZero=true;break;}
                                        throw new InvalidDataException("Invalid partial content range.");
                                    }
                                    if(response.Body==null)throw new InvalidDataException("Empty update response body.");
                                    if(UpdateHttp.IsSafeETag(response.ETag))WritePartMeta(metaPath,expectedHashTag,response.ETag);
                                    long expectedChunk=rangeEnd-rangeStart+1;
                                    byte[] buffer=new byte[65536];long count=0;long lastEmit=0;
                                    using(var output=new FileStream(partFilePath,FileMode.Open,FileAccess.Write,FileShare.None)){
                                        output.Seek(existingBytes,SeekOrigin.Begin);
                                        try{
                                            while(true){
                                                reqToken.ThrowIfCancellationRequested();checkTimeout();
                                                int read=response.Body.Read(buffer,0,buffer.Length);
                                                reqToken.ThrowIfCancellationRequested();checkTimeout();if(read==0)break;lastData=activeClock();
                                                count+=read;
                                                if(existingBytes+count>limit)throw new InvalidDataException("Update download exceeds its limit.");
                                                if(watchdog!=null)watchdog.RecordProgress(count);
                                                output.Write(buffer,0,read);
                                                long nowMs=stopwatch.ElapsedMilliseconds;
                                                if(telemetryProgress!=null&&(nowMs-lastEmit>=policy.ProgressSampleIntervalMs||count==expectedChunk)){
                                                    lastEmit=nowMs;
                                                    telemetryProgress(new UpdateTransferTelemetry(existingBytes+count,rangeTotal,speedWindow.Sample(nowMs,existingBytes+count),1));
                                                }
                                                if(progress!=null)progress(existingBytes+count,rangeTotal);
                                            }
                                        }finally{
                                            try{output.Flush();}catch(IOException ex){SafeDiagnostic.Transition("updates","part_flush:"+ex.GetType().Name);}
                                        }
                                    }
                                    reqToken.ThrowIfCancellationRequested();
                                    if(count!=expectedChunk)throw new InvalidDataException("Truncated update download.");
                                    if(rangeEnd+1<rangeTotal)throw new InvalidDataException("Truncated update download.");
                                    return;
                                }
                                if(response.Status!=200)throw new UpdateHttpFailure(response.Status,response.RetryAfter,response.RateLimitRemaining,response.RateLimitReset);
                                if(response.Length>limit)throw new InvalidDataException("Update download exceeds its limit.");
                                if(response.Body==null)throw new InvalidDataException("Empty update response body.");
                                var zipHeader=new ZipHeaderVerifier();
                                byte[] fullBuf=new byte[65536];long fullCount=0;long fullEmit=0;
                                bool partCreated=false;
                                try{
                                    FileStream output=null;
                                    try{
                                        while(true){
                                            reqToken.ThrowIfCancellationRequested();checkTimeout();
                                            int read=response.Body.Read(fullBuf,0,fullBuf.Length);
                                            reqToken.ThrowIfCancellationRequested();checkTimeout();if(read==0)break;lastData=activeClock();
                                            byte[] wBuf=fullBuf;int wOff=0,wCnt=read;
                                            if(requireZipMagic&&!zipHeader.CheckAndBuffer(fullBuf,0,read,out wBuf,out wOff,out wCnt))continue;
                                            if(output==null){
                                                WritePartMeta(metaPath,expectedHashTag,response.ETag);
                                                output=new FileStream(partFilePath,FileMode.Create,FileAccess.Write,FileShare.None);
                                                partCreated=true;
                                            }
                                            fullCount+=wCnt;
                                            if(fullCount>limit)throw new InvalidDataException("Update download exceeds its limit.");
                                            if(watchdog!=null)watchdog.RecordProgress(fullCount);
                                            output.Write(wBuf,wOff,wCnt);
                                            long nowMs=stopwatch.ElapsedMilliseconds;
                                            if(telemetryProgress!=null&&(nowMs-fullEmit>=policy.ProgressSampleIntervalMs||(response.Length>0&&fullCount==response.Length))){
                                                fullEmit=nowMs;
                                                telemetryProgress(new UpdateTransferTelemetry(fullCount,response.Length,speedWindow.Sample(nowMs,fullCount),1));
                                            }
                                            if(progress!=null)progress(fullCount,response.Length);
                                        }
                                        if(output!=null)output.Flush();
                                    }finally{if(output!=null)output.Dispose();}
                                }catch(InvalidDataException){
                                    if(!partCreated)DeletePartFiles(partFilePath,metaPath);
                                    throw;
                                }
                                reqToken.ThrowIfCancellationRequested();
                                if(response.Length>=0&&response.Length!=fullCount)throw new InvalidDataException("Truncated update download.");
                                return;
                            }
                        }
                    }catch(Exception ex){
                        if(watchdog!=null){
                            var mapped=watchdog.MapExceptionIfWatchdog(ex);
                            if(mapped!=null)throw mapped;
                        }
                        throw;
                    }
                }
                if(!restartFromZero)return;
            }
        }
        static void Transfer(IUpdateTransport transport,Uri uri,Stream output,long limit,CancellationToken token,Action<long,long> progress,bool download,Func<TimeSpan> clock,string ifNoneMatch,bool acceptCompressed,string supporterToken,out bool notModified,out string etag){
            try{DownloadCore(transport,uri,output,limit,token,progress,download,clock,ifNoneMatch,acceptCompressed,supporterToken,out notModified,out etag);}catch(Exception){token.ThrowIfCancellationRequested();throw;}
        }
        static void CheckTimeout(TimeSpan elapsed,TimeSpan idle,bool download){
            if(download?elapsed.TotalMinutes>=30:elapsed.TotalSeconds>120)throw new TimeoutException("Update download timed out.");
            if(download&&idle.TotalSeconds>=45)throw new TimeoutException("Update download stalled.");
        }
        static UpdateResponse SendRequest(IUpdateTransport transport,IConditionalUpdateTransport conditional,IAuthorizedUpdateTransport authorized,Uri uri,int redirects,string ifNoneMatch,bool acceptCompressed,bool download,string supporterToken,CancellationToken token){
            bool sendAuth=redirects==0&&!String.IsNullOrWhiteSpace(supporterToken)&&IsAllowedSponsorEndpoint(uri,false);
            if(sendAuth&&authorized!=null)return authorized.Get(uri,ifNoneMatch,acceptCompressed&&!download,supporterToken,token);
            if(conditional!=null)return conditional.Get(uri,redirects==0?ifNoneMatch:null,acceptCompressed&&!download,token);
            return transport.Get(uri,token);
        }
        static void DownloadCore(IUpdateTransport transport,Uri uri,Stream output,long limit,CancellationToken token,Action<long,long> progress,bool download,Func<TimeSpan> clock,string ifNoneMatch,bool acceptCompressed,string supporterToken,out bool notModified,out string etag){
            if(transport==null)throw new ArgumentNullException("transport");
            if(output==null)throw new ArgumentNullException("output");
            if(limit<0)throw new ArgumentOutOfRangeException("limit");
            notModified=false;etag=null;
            var stopwatch=Stopwatch.StartNew();if(clock==null)clock=delegate{return stopwatch.Elapsed;};
            var started=clock();var lastData=started;
            Action checkTimeout=delegate{var now=clock();CheckTimeout(now-started,now-lastData,download);};
            var conditional=transport as IConditionalUpdateTransport;
            var authorized=transport as IAuthorizedUpdateTransport;
            for(int redirects=0;;redirects++){
                token.ThrowIfCancellationRequested();ValidateUri(uri,redirects!=0);checkTimeout();
                using(var response=SendRequest(transport,conditional,authorized,uri,redirects,ifNoneMatch,acceptCompressed,download,supporterToken,token)){
                    token.ThrowIfCancellationRequested();checkTimeout();
                    if(response==null)throw new InvalidDataException("Empty update response.");
                    if(response.Status==301||response.Status==302||response.Status==303||response.Status==307||response.Status==308){
                        Uri next;if(redirects>=5||String.IsNullOrEmpty(response.Location)||!Uri.TryCreate(uri,response.Location,out next))throw new InvalidDataException("Invalid update redirect.");ValidateUri(next,true);uri=next;continue;
                    }
                    if(!download&&response.Status==304){
                        notModified=true;etag=response.ETag;return;
                    }
                    if(response.Status!=200)throw new UpdateHttpFailure(response.Status,response.RetryAfter,response.RateLimitRemaining,response.RateLimitReset);
                    if(response.Length>limit)throw new InvalidDataException("Update download exceeds its limit.");
                    if(response.Body==null)throw new InvalidDataException("Empty update response body.");
                    // UpdateHttp keeps its 30 second ReadWriteTimeout to interrupt a blocked read.
                    // This clock also bounds the whole transfer and is injectable for offline tests.
                    byte[] buffer=new byte[65536];long count=0;
                    while(true){
                        token.ThrowIfCancellationRequested();checkTimeout();
                        int read=response.Body.Read(buffer,0,buffer.Length);
                        token.ThrowIfCancellationRequested();checkTimeout();if(read==0)break;lastData=clock();
                        count+=read;if(count>limit)throw new InvalidDataException("Update download exceeds its limit.");output.Write(buffer,0,read);if(progress!=null)progress(count,response.Length);
                    }
                    token.ThrowIfCancellationRequested();if(response.Length>=0&&response.Length!=count)throw new InvalidDataException("Truncated update download.");etag=response.ETag;return;
                }
            }
        }
    }
    [DataContract] internal sealed class UpdateState {
        [DataMember] public DateTime LastCheckUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
        [DataMember] public DateTime NotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
        [DataMember] public string SkippedVersion;
        [DataMember] public string NotifiedVersion;
        [DataMember(EmitDefaultValue=false)] public string SeenVersion;
        [DataMember(EmitDefaultValue=false)] public UpdateRelease AvailableRelease;
        [DataMember(EmitDefaultValue=false)] public DateTime CatalogNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
        [DataMember(EmitDefaultValue=false)] public DateTime AssetNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
        [DataMember(EmitDefaultValue=false)] public int CatalogFailureCount;
        [DataMember(EmitDefaultValue=false)] public int AssetFailureCount;
        [DataMember(EmitDefaultValue=false)] public string CatalogBackoffSource;
        [DataMember(EmitDefaultValue=false)] public string AssetBackoffSource;
        [DataMember(EmitDefaultValue=false)] public bool CatalogRetryPending;
        [DataMember(EmitDefaultValue=false)] public string CatalogETag;
        [DataMember(EmitDefaultValue=false)] public string CatalogEndpoint;
        [DataMember(EmitDefaultValue=false)] public DateTime ApiNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
        [DataMember(EmitDefaultValue=false)] public string WebCatalogETag;
        [DataMember(EmitDefaultValue=false)] public string WebCatalogEndpoint;
        [DataMember(EmitDefaultValue=false)] public long ManifestSeq;
        [DataMember(EmitDefaultValue=false)] public string ManifestETag;
        [DataMember(EmitDefaultValue=false)] public DateTime ManifestExpiresUtc;
        [DataMember(EmitDefaultValue=false)] public CloudMirrorLink[] CloudMirrors;
        [DataMember(EmitDefaultValue=false)] public string CloudNotice;
        [DataMember(EmitDefaultValue=false)] public string[] GhProxies;
        [DataMember(EmitDefaultValue=false)] public string RolloutSalt;
        [DataMember(EmitDefaultValue=false)] public string MinSafeVersion;
        [DataMember(EmitDefaultValue=false)] public string[] RevokedVersions;
        [OnDeserializing] void Defaults(StreamingContext context){LastCheckUtc=NotBeforeUtc=CatalogNotBeforeUtc=AssetNotBeforeUtc=ApiNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);CatalogFailureCount=AssetFailureCount=0;ManifestSeq=0;CatalogBackoffSource=AssetBackoffSource=CatalogETag=CatalogEndpoint=WebCatalogETag=WebCatalogEndpoint=ManifestETag=CloudNotice=RolloutSalt=MinSafeVersion=null;CloudMirrors=null;GhProxies=null;RevokedVersions=null;ManifestExpiresUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);}
    }
    internal static class UpdateSchedule {
        internal static readonly TimeSpan NormalInterval=TimeSpan.FromHours(6);
        static readonly TimeSpan RecoveryInterval=TimeSpan.FromMinutes(15);
        static readonly TimeSpan ClockRollbackTolerance=TimeSpan.FromSeconds(5);
        internal static bool CanCheck(UpdateState state,DateTime now,DateTime started,bool automatic,bool enabled){
            if(state==null)return false;
            now=UpdateChecker.Utc(now);started=UpdateChecker.Utc(started);DateTime lastCheck=UpdateChecker.Utc(state.LastCheckUtc);
            if(now<UpdateChecker.EffectiveNotBefore(state,UpdateBackoffScope.Catalog))return false;if(!automatic)return true;
            var interval=state.CatalogRetryPending?RecoveryInterval:NormalInterval;
            bool startupReady=(now-started)>=TimeSpan.FromMinutes(2)||(started-now)>ClockRollbackTolerance;
            return enabled&&startupReady&&(lastCheck==DateTime.MinValue||(lastCheck-now)>ClockRollbackTolerance||(now-lastCheck)>=interval);
        }
    }
    internal sealed class UpdateChecker {
        readonly IUpdateTransport transport;readonly string path,current;readonly DateTime started;
        readonly object gate=new object();readonly UpdateState state;
        static readonly DateTime UtcEpoch=new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc);
        static readonly TimeSpan AtomRegexTimeout=TimeSpan.FromSeconds(2);
        volatile string errorCode;
        internal string ErrorCode {get{return errorCode;}private set{errorCode=value;}}
        internal Func<bool> IncludeBeta;
        internal bool PreferCloudManifest {get;set;}
        internal string ManifestPublicKeyOverride {get;set;}
        internal DateTime? UtcNowOverride {get;set;}
        internal string RolloutSaltOverride {get;set;}
        internal string LastRolloutHeldVersion {get;private set;}
        internal int? LastRolloutHeldPercent {get;private set;}
        internal string[] ActiveRevokedVersions {get{lock(gate){return state.RevokedVersions==null?new string[0]:(string[])state.RevokedVersions.Clone();}}}
        string ResolveRolloutSaltLocked(){
            if(UpdateRolloutPolicy.IsValidSalt(RolloutSaltOverride))return RolloutSaltOverride.Trim().ToLowerInvariant();
            if(!UpdateRolloutPolicy.IsValidSalt(state.RolloutSalt))state.RolloutSalt=UpdateRolloutPolicy.GenerateSalt();
            return state.RolloutSalt;
        }
        bool? Betas {get{var include=IncludeBeta;return include==null?(bool?)null:include();}}
        internal CloudMirrorLink[] ActiveMirrors {get{lock(gate){
            try{
                if(state.CloudMirrors!=null&&state.CloudMirrors.Length>0){
                    return UpdateManifestV2Validator.ValidateCloudMirrors(state.CloudMirrors);
                }
            }catch(Exception ex){
                SafeDiagnostic.Transition("updates","cached_mirrors_invalid:"+ex.GetType().Name);
            }
            return UpdateCloudMirrors.All;
        }}}
        internal string[] ActiveGhProxies {get{lock(gate){
            try{
                if(state.GhProxies!=null&&state.GhProxies.Length>0){
                    return UpdateManifestV2Validator.ValidateGhProxies(state.GhProxies);
                }
            }catch(Exception ex){
                SafeDiagnostic.Transition("updates","cached_gh_proxies_invalid:"+ex.GetType().Name);
            }
            return UpdateTrust.DefaultGhProxyPrefixes;
        }}}
        internal static DateTime ParseManifestExpiry(string value){
            DateTime parsed;
            if(String.IsNullOrWhiteSpace(value)||!DateTime.TryParse(value.Trim(),CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out parsed))
                throw new InvalidDataException("Invalid timestamp for expires_at_utc.");
            return DateTime.SpecifyKind(parsed,DateTimeKind.Utc);
        }
        // A 304 only proves the bytes are unchanged; the cached manifest's own validity window
        // must still be enforced, otherwise an expired manifest would be trusted indefinitely.
        bool CachedManifestStillValid(DateTime now){
            DateTime expires=Utc(state.ManifestExpiresUtc);
            return expires>DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc)&&expires>Utc(now);
        }
        static bool IsBidiControl(char c){
            return c=='\u061C'||c=='\u200E'||c=='\u200F'||(c>='\u202A'&&c<='\u202E')||(c>='\u2066'&&c<='\u2069');
        }
        internal static string SanitizeCloudNotice(string value){
            if(String.IsNullOrWhiteSpace(value))return "";
            string notes=UpdateText.Notes(value);
            if(String.IsNullOrWhiteSpace(notes))return "";
            var sb=new StringBuilder(Math.Min(notes.Length,UpdateManifestV2Validator.MaxNoticeLength));
            for(int i=0;i<notes.Length;i++){
                char c=notes[i];
                if(IsBidiControl(c))continue;
                if(Char.IsControl(c)&&c!='\r'&&c!='\n'&&c!='\t')continue;
                if(Char.IsHighSurrogate(c)){
                    if(i+1<notes.Length&&Char.IsLowSurrogate(notes[i+1])){
                        if(sb.Length+2>UpdateManifestV2Validator.MaxNoticeLength)break;
                        sb.Append(c);sb.Append(notes[++i]);
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                if(sb.Length+1>UpdateManifestV2Validator.MaxNoticeLength)break;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }
        internal string ActiveCloudNotice {get{lock(gate){return SanitizeCloudNotice(state.CloudNotice);}}}
        internal UpdateChecker(IUpdateTransport http,string statePath,string version,DateTime startedAt){
            transport=http;path=statePath;current=version;started=Utc(startedAt);
            if(!String.IsNullOrWhiteSpace(path)&&File.Exists(path)){
                // Corrupt or linked state waits for the automatic check interval instead of hammering the API at each launch.
                try{UpdatePaths.NoLinks(path);state=UpdateJson.ReadFile<UpdateState>(path,65536);if(state==null)throw new InvalidDataException();}catch(Exception){state=new UpdateState {LastCheckUtc=DateTime.UtcNow};ErrorCode="update_state_invalid";}
            }else state=new UpdateState();
            NormalizeLoadedDeadlines();
        }
        // Persist a fixed bound before either gate can short-circuit the request.
        // Recomputing min(saved, now + horizon) on every check never expires.
        void NormalizeLoadedDeadlines(){
            DateTime legacy=ClampBackoff(started,Utc(state.NotBeforeUtc));
            DateTime catalog=ClampBackoff(started,Utc(state.CatalogNotBeforeUtc));
            DateTime asset=ClampBackoff(started,Utc(state.AssetNotBeforeUtc));
            DateTime api=Utc(state.ApiNotBeforeUtc);
            if(api-started>TimeSpan.FromHours(2)){
                try{api=started.AddHours(2);}catch(ArgumentOutOfRangeException){api=DateTime.MaxValue;}
            }
            if(legacy==Utc(state.NotBeforeUtc)&&catalog==Utc(state.CatalogNotBeforeUtc)
                &&asset==Utc(state.AssetNotBeforeUtc)&&api==Utc(state.ApiNotBeforeUtc))return;
            state.NotBeforeUtc=legacy;state.CatalogNotBeforeUtc=catalog;
            state.AssetNotBeforeUtc=asset;state.ApiNotBeforeUtc=api;
            try{Save();}catch(Exception ex){SafeDiagnostic.Transition("updates","deadline_migration_failed:"+ex.GetType().Name);}
        }
        void Save(){UpdatePaths.NoLinks(path);AtomicText.Write(path,UpdateJson.Text(state));}
        internal static DateTime EffectiveNotBefore(UpdateState value,UpdateBackoffScope scope){
            if(value==null)return DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);DateTime legacy=Utc(value.NotBeforeUtc);DateTime scoped=Utc(scope==UpdateBackoffScope.Catalog?value.CatalogNotBeforeUtc:value.AssetNotBeforeUtc);return legacy>scoped?legacy:scoped;
        }
        internal static DateTime Utc(DateTime value){
            if(value==DateTime.MinValue)return DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
            if(value.Kind==DateTimeKind.Utc)return value;
            if(value.Kind==DateTimeKind.Unspecified)return DateTime.SpecifyKind(value,DateTimeKind.Utc);
            if(value<=DateTime.MinValue.AddDays(1)||value>=DateTime.MaxValue.AddDays(-1))return DateTime.SpecifyKind(value,DateTimeKind.Utc);
            return value.ToUniversalTime();
        }
        internal UpdateBackoffInfo Backoff(UpdateBackoffScope scope,DateTime now){now=Utc(now);lock(gate){
            DateTime scoped=Utc(scope==UpdateBackoffScope.Catalog?state.CatalogNotBeforeUtc:state.AssetNotBeforeUtc);DateTime until=EffectiveNotBefore(state,scope);string source;
            if(until>now&&Utc(state.NotBeforeUtc)>=scoped&&Utc(state.NotBeforeUtc)>now)source="legacy";
            else source=scope==UpdateBackoffScope.Catalog?state.CatalogBackoffSource:state.AssetBackoffSource;
            return new UpdateBackoffInfo(until,source,scope==UpdateBackoffScope.Catalog?state.CatalogFailureCount:state.AssetFailureCount);
        }}
        internal UpdateRelease CachedRelease {get{lock(gate){
            try{
                string unusedHeld;int? unusedPct;
                var release=UpdateCatalog.Select(new[]{state.AvailableRelease},current,state.SkippedVersion,Betas,ResolveRolloutSaltLocked(),state.MinSafeVersion,state.RevokedVersions,out unusedHeld,out unusedPct);
                if(release!=null){
                    if(release.CloudMirrorOnly||(release.CloudMirrors!=null&&release.CloudMirrors.Length>0)){
                        UpdateManifestV2Validator.ValidateCloudMirrors(release.CloudMirrors);
                    }
                    if(!release.CloudMirrorOnly||release.SponsorDirectAvailable){
                        UpdateCatalog.ValidateAssets(release,release.Version);
                    }
                }
                return release;
            }catch(Exception ex){
                SafeDiagnostic.Transition("updates","cached_release_invalid:"+ex.GetType().Name);
                return null;
            }
        }}}
        internal bool BadgeVisible(bool enabled,bool automatic){lock(gate){
            return enabled&&automatic&&CachedRelease!=null;
        }}
        internal void MarkSeen(string version,bool userInitiated){
            if(!userInitiated)return;var next=UpdateVersion.Parse(version);
            lock(gate){UpdateVersion seen;if(UpdateVersion.TryParse(state.SeenVersion,out seen)&&next.CompareTo(seen)<=0)return;string previous=state.SeenVersion;state.SeenVersion=version;try{Save();}catch{state.SeenVersion=previous;throw;}}
        }
        internal UpdateRelease Check(bool automatic,bool enabled,DateTime now,CancellationToken token=default(CancellationToken)){
            now=Utc(now);
            bool earlyRetry;
            bool apiBackedOff;
            lock(gate){
                if(!UpdateSchedule.CanCheck(state,now,started,automatic,enabled)){
                    if(now<EffectiveNotBefore(state,UpdateBackoffScope.Catalog)){
                        if(!automatic||String.IsNullOrEmpty(ErrorCode))ErrorCode="update_waiting_catalog";
                    }else{
                        ErrorCode=null;
                    }
                    return null;
                }
                DateTime lastCheck=Utc(state.LastCheckUtc);
                earlyRetry=automatic&&state.CatalogRetryPending&&now>=lastCheck&&now-lastCheck<UpdateSchedule.NormalInterval;
                apiBackedOff=now<Utc(state.ApiNotBeforeUtc);
                ErrorCode=null;
                DateTime prevLastCheck=state.LastCheckUtc;
                bool prevRetryPending=state.CatalogRetryPending;
                state.LastCheckUtc=now;
                state.CatalogRetryPending=false;
                try{Save();}catch(Exception ex){
                    state.LastCheckUtc=prevLastCheck;
                    state.CatalogRetryPending=prevRetryPending;
                    SafeDiagnostic.Transition("updates","check_state_save_failed:"+ex.GetType().Name);
                    ErrorCode="update_state_write_failed";
                    return null;
                }
            }
            try {
                bool? betas=Betas;
                if(PreferCloudManifest){
                    return CheckManifestV2(betas,now,earlyRetry,token);
                }
                UpdateVersion installedVersion;
                bool useBetaFeed=betas??(UpdateVersion.TryParse(current,out installedVersion)&&installedVersion.IsBeta);
                if(apiBackedOff){
                    return CheckWebCatalog(useBetaFeed,betas,now,token,true);
                }
                // Stable channel queries /releases/latest (immune to >100 release page-1 truncation);
                // beta channel queries a compact recent page. Both reuse persisted ETag for zero-quota 304 checks.
                string endpoint=useBetaFeed?(UpdateTrust.ApiUrl+"?per_page=30"):(UpdateTrust.ApiUrl+"/latest");
                string priorETag=null;
                lock(gate){if(String.Equals(state.CatalogEndpoint,endpoint,StringComparison.Ordinal)&&UpdateHttp.IsSafeETag(state.CatalogETag))priorETag=state.CatalogETag;}
                bool notModified;string nextETag;
                var bytes=UpdateNetwork.FetchConditional(transport,new Uri(endpoint),2097152,priorETag,token,out notModified,out nextETag);
                if(notModified){
                    lock(gate){
                        if(UpdateHttp.IsSafeETag(nextETag))state.CatalogETag=nextETag.Trim();
                        state.CatalogEndpoint=endpoint;
                        state.ApiNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
                        Clear(UpdateBackoffScope.Catalog);
                        Save();
                    }
                    ErrorCode=null;return CachedRelease;
                }
                var releases=ParseCatalogReleases(bytes);UpdateRelease candidate;
                lock(gate)candidate=UpdateCatalog.Select(releases,current,state.SkippedVersion,betas);
                if(candidate!=null){
                    var assets=UpdateCatalog.ValidateAssets(candidate,candidate.Version);
                    // Bound the cached metadata just like the dialog notes; retain only required assets.
                    candidate=new UpdateRelease {Tag=candidate.Tag,Prerelease=candidate.Prerelease,Body=UpdateText.Notes(candidate.Body),Assets=new List<UpdateAsset>(assets.Values).ToArray()};
                }
                lock(gate){
                    if(candidate!=null&&String.Equals(candidate.Version,state.SkippedVersion,StringComparison.Ordinal)){
                        candidate=UpdateCatalog.Select(releases,current,state.SkippedVersion,betas);
                        if(candidate!=null){
                            var assets=UpdateCatalog.ValidateAssets(candidate,candidate.Version);
                            candidate=new UpdateRelease {Tag=candidate.Tag,Prerelease=candidate.Prerelease,Body=UpdateText.Notes(candidate.Body),Assets=new List<UpdateAsset>(assets.Values).ToArray()};
                        }
                    }
                    var prevRelease=state.AvailableRelease;string prevEndpoint=state.CatalogEndpoint,prevETag=state.CatalogETag;DateTime prevApi=state.ApiNotBeforeUtc;
                    state.AvailableRelease=candidate;
                    state.CatalogEndpoint=endpoint;
                    state.CatalogETag=UpdateHttp.IsSafeETag(nextETag)?nextETag.Trim():null;
                    state.ApiNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
                    Clear(UpdateBackoffScope.Catalog);
                    try{Save();}catch{
                        state.AvailableRelease=prevRelease;state.CatalogEndpoint=prevEndpoint;state.CatalogETag=prevETag;state.ApiNotBeforeUtc=prevApi;
                        throw;
                    }
                }ErrorCode=null;return candidate;
            }catch(UpdateHttpFailure error){
                if(!apiBackedOff&&(error.Status==403||error.Status==429)){
                    // Shared proxy/VPN IPs frequently exhaust api.github.com's 60 req/hr anonymous quota.
                    // Respect the API backoff strictly, then immediately fall back to github.com's non-API
                    // release feed (still verified by offline RSA-3072 signatures before any install).
                    lock(gate){RecordApiBackoff(error,now);}
                    bool? betas=Betas;
                    UpdateVersion installedVersion;
                    bool useBetaFeed=betas??(UpdateVersion.TryParse(current,out installedVersion)&&installedVersion.IsBeta);
                    try{
                        return CheckWebCatalog(useBetaFeed,betas,now,token,true);
                    }catch(OperationCanceledException){
                        ErrorCode="update_cancelled";
                        return null;
                    }catch(Exception){
                        // Both api.github.com and github.com fallback failed; preserve the original API rate-limit status.
                        ErrorCode="update_http_"+error.Status;
                        lock(gate){ApplyBackoff(UpdateBackoffScope.Catalog,error,now);try{Save();}catch(Exception ex){SafeDiagnostic.Transition("updates","update_state_save_failed:"+ex.GetType().Name);}}
                        return null;
                    }
                }
                ErrorCode="update_http_"+error.Status;
                if(error.Status==403||error.Status==429)lock(gate){ApplyBackoff(UpdateBackoffScope.Catalog,error,now);try{Save();}catch(Exception ex){SafeDiagnostic.Transition("updates","update_state_save_failed:"+ex.GetType().Name);}}
            }catch(OperationCanceledException){ErrorCode="update_cancelled";}
            catch(WebException error){
                ErrorCode=error.Status==WebExceptionStatus.Timeout?"update_timeout":"update_network_failed";
                if(!earlyRetry&&TransientConnection(error.Status))ScheduleCatalogRetry(now);
            }catch(TimeoutException){
                ErrorCode="update_timeout";
                if(!earlyRetry)ScheduleCatalogRetry(now);
            }catch(Exception){ErrorCode="update_check_failed";}
            return null;
        }
        internal int ManifestMismatchRetryDelayMs=1500;
        UpdateManifestV2 FetchAndVerifyManifestFromEndpoint(string signedUrl,string rawUrl,string sigUrl,long minSeq,string priorETag,DateTime now,CancellationToken token,out string nextETag,out bool notModified){
            nextETag=null;notModified=false;
            byte[] bytes=null;byte[] sigBytes=null;bool usedSignedBundle=false;
            try{
                byte[] bundleBytes=UpdateNetwork.FetchConditional(transport,new Uri(signedUrl),UpdateManifestV2Validator.MaxSignedEnvelopeBytes,priorETag,token,out notModified,out nextETag);
                if(notModified)return null;
                if(UpdateManifestV2Validator.TryUnpackSignedEnvelope(bundleBytes,out bytes,out sigBytes)){
                    usedSignedBundle=true;
                }
            }catch(UpdateHttpFailure bundleErr){
                if(bundleErr.Status!=404)throw;
                bytes=null;sigBytes=null;
            }
            if(usedSignedBundle){
                return UpdateManifestV2Validator.VerifyAndParse(bytes,sigBytes,minSeq,ManifestPublicKeyOverride,UtcNowOverride??now);
            }
            bytes=UpdateNetwork.FetchConditional(transport,new Uri(rawUrl),UpdateManifestV2Validator.MaxManifestBytes,priorETag,token,out notModified,out nextETag);
            if(notModified)return null;
            sigBytes=UpdateNetwork.Fetch(transport,new Uri(sigUrl),UpdateManifestV2Validator.MaxSignatureBytes,token,null);
            try{
                return UpdateManifestV2Validator.VerifyAndParse(bytes,sigBytes,minSeq,ManifestPublicKeyOverride,UtcNowOverride??now);
            }catch(InvalidDataException){
                int retryMs=Math.Max(0,ManifestMismatchRetryDelayMs);
                if(retryMs>0&&token.WaitHandle.WaitOne(retryMs))throw new OperationCanceledException(token);
                bool retryNotMod;string retryETag;
                bytes=UpdateNetwork.FetchConditional(transport,new Uri(rawUrl),UpdateManifestV2Validator.MaxManifestBytes,null,token,out retryNotMod,out retryETag);
                nextETag=retryETag;
                sigBytes=UpdateNetwork.Fetch(transport,new Uri(sigUrl),UpdateManifestV2Validator.MaxSignatureBytes,token,null);
                return UpdateManifestV2Validator.VerifyAndParse(bytes,sigBytes,minSeq,ManifestPublicKeyOverride,UtcNowOverride??now);
            }
        }
        UpdateRelease CheckManifestV2(bool? betas,DateTime now,bool earlyRetry,CancellationToken token){
            try{
                long minSeq;string priorETag;
                lock(gate){
                    minSeq=Math.Max(0,state.ManifestSeq);
                    priorETag=UpdateHttp.IsSafeETag(state.ManifestETag)?state.ManifestETag:null;
                }
                string[][] endpoints={
                    new[]{UpdateTrust.MirrorManifestSignedUrl,UpdateTrust.MirrorManifestUrl,UpdateTrust.MirrorManifestSigUrl},
                    new[]{UpdateTrust.MirrorManifestSignedPagesUrl,UpdateTrust.MirrorManifestPagesUrl,UpdateTrust.MirrorManifestSigPagesUrl}
                };
                UpdateManifestV2 manifest=null;
                string nextETag=null;
                bool notModified=false;
                DateTime checkNow=UtcNowOverride??now;
                for(int pass=0;pass<2;pass++){
                Exception lastFailoverEx=null;
                manifest=null;notModified=false;nextETag=null;
                for(int ep=0;ep<endpoints.Length;ep++){
                    try{
                        string epETag=ep==0?priorETag:null;
                        manifest=FetchAndVerifyManifestFromEndpoint(endpoints[ep][0],endpoints[ep][1],endpoints[ep][2],minSeq,epETag,now,token,out nextETag,out notModified);
                        lastFailoverEx=null;
                        break;
                    }catch(OperationCanceledException){
                        throw;
                    }catch(InvalidDataException){
                        throw;
                    }catch(UpdateHttpFailure httpEx){
                        lastFailoverEx=httpEx;
                        bool canFailover=ep+1<endpoints.Length&&(UpdateDownload.IsTransientHttpStatus(httpEx.Status)||httpEx.Status==404);
                        if(!canFailover)throw;
                        SafeDiagnostic.Transition("updates","manifest_failover_ep"+(ep+1)+":http_"+httpEx.Status);
                    }catch(Exception netEx){
                        lastFailoverEx=netEx;
                        if(ep+1>=endpoints.Length)throw;
                        SafeDiagnostic.Transition("updates","manifest_failover_ep"+(ep+1)+":"+netEx.GetType().Name);
                    }
                }
                if(lastFailoverEx!=null)throw lastFailoverEx;
                if(notModified){
                    bool cachedValid;
                    lock(gate)cachedValid=CachedManifestStillValid(checkNow);
                    if(!cachedValid&&pass==0){
                        // Expired (or pre-upgrade state without an expiry): drop the ETag and refetch in full.
                        SafeDiagnostic.Transition("updates","manifest_304_expired_refetch");
                        lock(gate){state.ManifestETag=null;}
                        priorETag=null;
                        continue;
                    }
                    if(!cachedValid)throw new InvalidDataException("Cached update manifest has expired.");
                }
                break;
                }
                if(notModified){
                    lock(gate){
                        if(UpdateHttp.IsSafeETag(nextETag))state.ManifestETag=nextETag.Trim();
                        Clear(UpdateBackoffScope.Catalog);
                        Save();
                    }
                    ErrorCode=null;return CachedRelease;
                }
                var releases=UpdateManifestV2Validator.ToReleases(manifest);
                string minSafe=String.IsNullOrWhiteSpace(manifest.MinSafeVersion)?null:UpdateVersion.Parse(manifest.MinSafeVersion).ToString();
                string[] revoked=UpdateManifestV2Validator.ValidateRevokedVersions(manifest.Revoked);
                UpdateRelease candidate;
                string heldVer;int? heldPct;
                string prevSalt;
                lock(gate){
                    prevSalt=state.RolloutSalt;
                    string salt=ResolveRolloutSaltLocked();
                    candidate=UpdateCatalog.Select(releases,current,state.SkippedVersion,betas,salt,minSafe,revoked,out heldVer,out heldPct);
                }
                LastRolloutHeldVersion=heldVer;
                LastRolloutHeldPercent=heldPct;
                if(candidate==null&&!String.IsNullOrEmpty(heldVer)){
                    SafeDiagnostic.Transition("updates","rollout_held:v"+heldVer+":"+(heldPct??0)+"%");
                }
                CloudMirrorLink[] globalMirrors=UpdateManifestV2Validator.ToEffectiveGlobalMirrors(manifest);
                if(globalMirrors.Length==0&&releases.Length>0){
                    globalMirrors=(candidate!=null&&candidate.CloudMirrors!=null&&candidate.CloudMirrors.Length>0)?candidate.CloudMirrors:releases[0].CloudMirrors;
                }
                string cleanNotice=SanitizeCloudNotice(manifest.Notice);
                string[] validGhProxies=UpdateManifestV2Validator.ValidateGhProxies(manifest.GhProxies);
                DateTime manifestExpiresUtc=ParseManifestExpiry(manifest.ExpiresAtUtc);
                lock(gate){
                    var prevRelease=state.AvailableRelease;long prevSeq=state.ManifestSeq;string prevETag=state.ManifestETag;
                    var prevMirrors=state.CloudMirrors;string prevNotice=state.CloudNotice;var prevGhProxies=state.GhProxies;var prevExpires=state.ManifestExpiresUtc;
                    string prevMinSafe=state.MinSafeVersion;var prevRevoked=state.RevokedVersions;
                    state.AvailableRelease=candidate;
                    state.ManifestSeq=Math.Max(state.ManifestSeq,manifest.Seq);
                    state.ManifestETag=UpdateHttp.IsSafeETag(nextETag)?nextETag.Trim():null;
                    state.ManifestExpiresUtc=manifestExpiresUtc;
                    if(globalMirrors!=null&&globalMirrors.Length>0)state.CloudMirrors=globalMirrors;
                    state.CloudNotice=cleanNotice;
                    state.GhProxies=validGhProxies.Length>0?validGhProxies:null;
                    state.MinSafeVersion=minSafe;
                    state.RevokedVersions=revoked.Length>0?revoked:null;
                    Clear(UpdateBackoffScope.Catalog);
                    try{Save();}catch{
                        state.AvailableRelease=prevRelease;state.ManifestSeq=prevSeq;state.ManifestETag=prevETag;
                        state.CloudMirrors=prevMirrors;state.CloudNotice=prevNotice;state.GhProxies=prevGhProxies;state.ManifestExpiresUtc=prevExpires;
                        state.MinSafeVersion=prevMinSafe;state.RevokedVersions=prevRevoked;state.RolloutSalt=prevSalt;
                        throw;
                    }
                }
                ErrorCode=null;return candidate;
            }catch(UpdateHttpFailure error){
                ErrorCode="update_http_"+error.Status;
                if(error.Status==403||error.Status==429||error.Status==503){
                    lock(gate){ApplyBackoff(UpdateBackoffScope.Catalog,error,now);try{Save();}catch(Exception ex){SafeDiagnostic.Transition("updates","update_state_save_failed:"+ex.GetType().Name);}}
                }
                return null;
            }catch(InvalidDataException error){
                SafeDiagnostic.Transition("updates","manifest_invalid:"+error.Message);
                ErrorCode="update_manifest_invalid";
                return null;
            }catch(OperationCanceledException){
                ErrorCode="update_cancelled";
                return null;
            }catch(WebException error){
                ErrorCode=error.Status==WebExceptionStatus.Timeout?"update_timeout":"update_network_failed";
                if(!earlyRetry&&TransientConnection(error.Status))ScheduleCatalogRetry(now);
                return null;
            }catch(TimeoutException){
                ErrorCode="update_timeout";
                if(!earlyRetry)ScheduleCatalogRetry(now);
                return null;
            }catch(Exception ex){
                SafeDiagnostic.Transition("updates","manifest_check_failed:"+ex.GetType().Name);
                ErrorCode="update_check_failed";
                return null;
            }
        }
        UpdateRelease CheckWebCatalog(bool useBetaFeed,bool? betas,DateTime now,CancellationToken token,bool keepApiBackoff){
            if(!useBetaFeed){
                var latest=FetchWebStableLatest(token);
                var releases=latest==null?new UpdateRelease[0]:new[]{latest};
                UpdateRelease candidate;
                lock(gate)candidate=UpdateCatalog.Select(releases,current,state.SkippedVersion,betas);
                if(candidate!=null){
                    var assets=UpdateCatalog.ValidateAssets(candidate,candidate.Version);
                    candidate=new UpdateRelease {Tag=candidate.Tag,Prerelease=candidate.Prerelease,Body=UpdateText.Notes(candidate.Body),Assets=new List<UpdateAsset>(assets.Values).ToArray()};
                }
                lock(gate){
                    if(candidate!=null&&String.Equals(candidate.Version,state.SkippedVersion,StringComparison.Ordinal))candidate=null;
                    var prevRelease=state.AvailableRelease;string prevWebEndpoint=state.WebCatalogEndpoint,prevWebETag=state.WebCatalogETag;DateTime prevApi=state.ApiNotBeforeUtc;
                    state.AvailableRelease=candidate;
                    state.WebCatalogEndpoint=UpdateTrust.Repository+"/releases/latest";
                    state.WebCatalogETag=null;
                    if(!keepApiBackoff)state.ApiNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
                    Clear(UpdateBackoffScope.Catalog);
                    try{Save();}catch{
                        state.AvailableRelease=prevRelease;state.WebCatalogEndpoint=prevWebEndpoint;state.WebCatalogETag=prevWebETag;state.ApiNotBeforeUtc=prevApi;
                        throw;
                    }
                }
                ErrorCode=null;return candidate;
            }
            string webEndpoint=UpdateTrust.Repository+"/releases.atom";
            string priorWebETag=null;
            lock(gate){if(String.Equals(state.WebCatalogEndpoint,webEndpoint,StringComparison.Ordinal)&&UpdateHttp.IsSafeETag(state.WebCatalogETag))priorWebETag=state.WebCatalogETag;}
            bool notModified;string nextETag;
            var bytes=UpdateNetwork.FetchConditional(transport,new Uri(webEndpoint),2097152,priorWebETag,token,out notModified,out nextETag);
            if(notModified){
                lock(gate){
                    if(UpdateHttp.IsSafeETag(nextETag))state.WebCatalogETag=nextETag.Trim();
                    state.WebCatalogEndpoint=webEndpoint;
                    Clear(UpdateBackoffScope.Catalog);
                    Save();
                }
                ErrorCode=null;return CachedRelease;
            }
            var atomReleases=ParseAtomReleases(bytes);
            UpdateRelease betaCandidate;
            lock(gate)betaCandidate=UpdateCatalog.Select(atomReleases,current,state.SkippedVersion,betas);
            if(betaCandidate!=null){
                var assets=UpdateCatalog.ValidateAssets(betaCandidate,betaCandidate.Version);
                betaCandidate=new UpdateRelease {Tag=betaCandidate.Tag,Prerelease=betaCandidate.Prerelease,Body=UpdateText.Notes(betaCandidate.Body),Assets=new List<UpdateAsset>(assets.Values).ToArray()};
            }
            lock(gate){
                if(betaCandidate!=null&&String.Equals(betaCandidate.Version,state.SkippedVersion,StringComparison.Ordinal)){
                    betaCandidate=UpdateCatalog.Select(atomReleases,current,state.SkippedVersion,betas);
                    if(betaCandidate!=null){
                        var assets=UpdateCatalog.ValidateAssets(betaCandidate,betaCandidate.Version);
                        betaCandidate=new UpdateRelease {Tag=betaCandidate.Tag,Prerelease=betaCandidate.Prerelease,Body=UpdateText.Notes(betaCandidate.Body),Assets=new List<UpdateAsset>(assets.Values).ToArray()};
                    }
                }
                var prevRelease=state.AvailableRelease;string prevWebEndpoint=state.WebCatalogEndpoint,prevWebETag=state.WebCatalogETag;DateTime prevApi=state.ApiNotBeforeUtc;
                state.AvailableRelease=betaCandidate;
                state.WebCatalogEndpoint=webEndpoint;
                state.WebCatalogETag=UpdateHttp.IsSafeETag(nextETag)?nextETag.Trim():null;
                if(!keepApiBackoff)state.ApiNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);
                Clear(UpdateBackoffScope.Catalog);
                try{Save();}catch{
                    state.AvailableRelease=prevRelease;state.WebCatalogEndpoint=prevWebEndpoint;state.WebCatalogETag=prevWebETag;state.ApiNotBeforeUtc=prevApi;
                    throw;
                }
            }
            ErrorCode=null;return betaCandidate;
        }
        UpdateRelease FetchWebStableLatest(CancellationToken token){
            var uri=new Uri(UpdateTrust.Repository+"/releases/latest");
            UpdateNetwork.ValidateUri(uri,false);
            UpdateResponse response;
            try{response=transport.Get(uri,token);}catch(Exception){token.ThrowIfCancellationRequested();throw;}
            using(response){
                token.ThrowIfCancellationRequested();
                if(response==null)throw new InvalidDataException("Empty stable release response.");
                if(response.Status!=301&&response.Status!=302&&response.Status!=303&&response.Status!=307&&response.Status!=308){
                    throw new UpdateHttpFailure(response.Status,response.RetryAfter,response.RateLimitRemaining,response.RateLimitReset);
                }
                Uri next;
                if(String.IsNullOrWhiteSpace(response.Location)||!Uri.TryCreate(uri,response.Location.Trim(),out next))throw new InvalidDataException("Invalid stable release redirect.");
                UpdateNetwork.ValidateUri(next,true);
                string tagPrefix=UpdateTrust.Repository+"/releases/tag/";
                if(!next.AbsoluteUri.StartsWith(tagPrefix,StringComparison.Ordinal)||!String.IsNullOrEmpty(next.Query))throw new InvalidDataException("Unexpected stable release target.");
                string rawTag=Uri.UnescapeDataString(next.AbsoluteUri.Substring(tagPrefix.Length));
                string version=rawTag.StartsWith("v",StringComparison.Ordinal)?rawTag.Substring(1):rawTag;
                UpdateVersion parsed;
                if(!UpdateVersion.TryParse(version,out parsed)||parsed.IsBeta)return null;
                string canonicalTag="v"+parsed;
                if(!String.Equals(rawTag,canonicalTag,StringComparison.Ordinal))return null;
                return new UpdateRelease {
                    Tag=canonicalTag,
                    Prerelease=false,
                    Draft=false,
                    Body="已通过 GitHub 发布页检测到稳定版 "+parsed+"，安装前将离线校验数字签名与文件哈希。",
                    Assets=BuildExpectedAssets(canonicalTag,parsed.ToString())
                };
            }
        }
        static UpdateAsset[] BuildExpectedAssets(string tag,string version){
            string baseUrl=UpdateTrust.Repository+"/releases/download/"+Uri.EscapeDataString(tag)+"/";
            string zip=UpdateTrust.ZipName(version);
            // Conservative placeholder sizes for disk preflight; real download enforces Content-Length,
            // RSA-3072 signature verification and exact SHA-256 checksum verification before extraction.
            return new[]{
                new UpdateAsset {Name=zip,Url=baseUrl+Uri.EscapeDataString(zip),Size=25L*1024*1024},
                new UpdateAsset {Name="SHA256SUMS.txt",Url=baseUrl+"SHA256SUMS.txt",Size=4096},
                new UpdateAsset {Name="SHA256SUMS.txt.sig",Url=baseUrl+"SHA256SUMS.txt.sig",Size=1024}
            };
        }
        static UpdateRelease[] ParseAtomReleases(byte[] bytes){
            if(bytes==null||bytes.Length==0)return new UpdateRelease[0];
            int start=bytes.Length>=3&&bytes[0]==0xEF&&bytes[1]==0xBB&&bytes[2]==0xBF?3:0;
            string xml=Encoding.UTF8.GetString(bytes,start,bytes.Length-start);
            if(xml.IndexOf("<feed",StringComparison.OrdinalIgnoreCase)<0)throw new InvalidDataException("Unexpected Atom feed payload.");
            string tagPrefix=UpdateTrust.Repository+"/releases/tag/";
            var list=new List<UpdateRelease>();
            try{
                var entries=Regex.Matches(xml,@"<entry\b[^>]*>([\s\S]*?)</entry>",RegexOptions.IgnoreCase,AtomRegexTimeout);
                foreach(Match entry in entries){
                    string block=entry.Groups[1].Value;
                    string tag=null;
                    foreach(Match link in Regex.Matches(block,@"href\s*=\s*(?:""([^""]+)""|'([^']+)')",RegexOptions.IgnoreCase,AtomRegexTimeout)){
                        string rawHref=link.Groups[1].Success?link.Groups[1].Value:link.Groups[2].Value;
                        string href=WebUtility.HtmlDecode(rawHref).Trim();
                        if(href.StartsWith(tagPrefix,StringComparison.Ordinal)){
                            string candidate=href.Substring(tagPrefix.Length);
                            int cut=candidate.IndexOfAny(new[]{'?','#','/'});
                            if(cut>=0)candidate=candidate.Substring(0,cut);
                            try{tag=Uri.UnescapeDataString(candidate);}catch(UriFormatException){tag=null;}
                            break;
                        }
                    }
                    if(String.IsNullOrWhiteSpace(tag))continue;
                    string version=tag.StartsWith("v",StringComparison.Ordinal)?tag.Substring(1):tag;
                    UpdateVersion parsed;
                    if(!UpdateVersion.TryParse(version,out parsed))continue;
                    string canonicalTag="v"+parsed;
                    if(!String.Equals(tag,canonicalTag,StringComparison.Ordinal))continue;
                    string body="";
                    var content=Regex.Match(block,@"<content\b[^>]*>([\s\S]*?)</content>",RegexOptions.IgnoreCase,AtomRegexTimeout);
                    if(content.Success)body=CleanAtomNotes(content.Groups[1].Value);
                    if(String.IsNullOrWhiteSpace(body))body="已通过 GitHub 发布流检测到版本 "+parsed+"，安装前将离线校验数字签名与文件哈希。";
                    list.Add(new UpdateRelease {
                        Tag=canonicalTag,
                        Prerelease=parsed.IsBeta,
                        Draft=false,
                        Body=body,
                        Assets=BuildExpectedAssets(canonicalTag,parsed.ToString())
                    });
                }
            }catch(RegexMatchTimeoutException error){
                throw new InvalidDataException("Atom feed parsing timed out.",error);
            }
            return list.ToArray();
        }
        static string CleanAtomNotes(string raw){
            if(String.IsNullOrWhiteSpace(raw))return "";
            string html=WebUtility.HtmlDecode(raw);
            html=Regex.Replace(html,@"<li\b[^>]*>","- ",RegexOptions.IgnoreCase,AtomRegexTimeout);
            html=Regex.Replace(html,@"</(?:p|div|li|h[1-6]|ul|ol|tr)>|<br\s*/?>","\n",RegexOptions.IgnoreCase,AtomRegexTimeout);
            html=Regex.Replace(html,@"<[^>]+>","",RegexOptions.None,AtomRegexTimeout);
            html=WebUtility.HtmlDecode(html);
            html=Regex.Replace(html,@"\r\n?","\n",RegexOptions.None,AtomRegexTimeout);
            html=Regex.Replace(html,@"\n{3,}","\n\n",RegexOptions.None,AtomRegexTimeout);
            return UpdateText.Notes(html.Trim());
        }
        void RecordApiBackoff(UpdateHttpFailure error,DateTime now){
            now=Utc(now);
            DateTime deadline;
            if(!TryServerDeadline(now,error.RetryAfter,error.RateLimitRemaining,error.RateLimitReset,out deadline)){
                deadline=FallbackDeadline(now,Math.Max(1,state.CatalogFailureCount+1));
            }
            DateTime maxApiWait;
            try{maxApiWait=now.AddHours(2);}catch(ArgumentOutOfRangeException){maxApiWait=DateTime.MaxValue;}
            if(deadline>maxApiWait)deadline=maxApiWait;
            DateTime old=Utc(state.ApiNotBeforeUtc);
            if(old>maxApiWait)old=maxApiWait;
            state.ApiNotBeforeUtc=Utc(old>deadline?old:deadline);
        }
        static bool TransientConnection(WebExceptionStatus status){
            switch(status){
                case WebExceptionStatus.Timeout:
                case WebExceptionStatus.NameResolutionFailure:
                case WebExceptionStatus.ProxyNameResolutionFailure:
                case WebExceptionStatus.ConnectFailure:
                case WebExceptionStatus.SendFailure:
                case WebExceptionStatus.ReceiveFailure:
                case WebExceptionStatus.ConnectionClosed:
                case WebExceptionStatus.KeepAliveFailure:return true;
                default:return false;
            }
        }
        void ScheduleCatalogRetry(DateTime attempt){
            lock(gate){
                if(state.LastCheckUtc!=attempt)return;
                state.CatalogRetryPending=true;
                try{Save();}catch(IOException ex){SafeDiagnostic.Transition("update_backoff","save:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("update_backoff","save:"+ex.GetType().Name);}
            }
        }
        internal void Defer(UpdateHttpFailure error,DateTime now){Defer(error,now,UpdateBackoffScope.Asset);}
        internal void Defer(UpdateHttpFailure error,DateTime now,UpdateBackoffScope scope){if(error==null||error.Status!=403&&error.Status!=429)return;now=Utc(now);lock(gate){ApplyBackoff(scope,error,now);Save();}}
        internal void Complete(UpdateBackoffScope scope){lock(gate){Clear(scope);try{Save();}catch(Exception ex){SafeDiagnostic.Transition("update_backoff","complete:"+ex.GetType().Name);}}}
        internal bool DownloadsAllowed(DateTime now){now=Utc(now);return !Backoff(UpdateBackoffScope.Asset,now).Waiting(now);}
        static DateTime Scoped(UpdateState value,UpdateBackoffScope scope){return Utc(scope==UpdateBackoffScope.Catalog?value.CatalogNotBeforeUtc:value.AssetNotBeforeUtc);}
        static int Failures(UpdateState value,UpdateBackoffScope scope){return scope==UpdateBackoffScope.Catalog?value.CatalogFailureCount:value.AssetFailureCount;}
        static void SetFailure(UpdateState value,UpdateBackoffScope scope,int count){if(scope==UpdateBackoffScope.Catalog)value.CatalogFailureCount=count;else value.AssetFailureCount=count;}
        static void SetDeadline(UpdateState value,UpdateBackoffScope scope,DateTime until,string source){until=Utc(until);if(scope==UpdateBackoffScope.Catalog){value.CatalogNotBeforeUtc=until;value.CatalogBackoffSource=source;}else{value.AssetNotBeforeUtc=until;value.AssetBackoffSource=source;}}
        void Clear(UpdateBackoffScope scope){if(scope==UpdateBackoffScope.Catalog){state.CatalogNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);state.CatalogFailureCount=0;state.CatalogBackoffSource=null;}else{state.AssetNotBeforeUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);state.AssetFailureCount=0;state.AssetBackoffSource=null;}}
        internal static readonly TimeSpan MaxBackoffHorizon=TimeSpan.FromDays(7);
        static DateTime ClampBackoff(DateTime now,DateTime deadline){
            DateTime maxWait;
            try{maxWait=now.Add(MaxBackoffHorizon);}catch(ArgumentOutOfRangeException){maxWait=DateTime.MaxValue;}
            return deadline>maxWait?maxWait:deadline;
        }
        void ApplyBackoff(UpdateBackoffScope scope,UpdateHttpFailure error,DateTime now){
            int previous=Failures(state,scope);int count=previous==Int32.MaxValue?Int32.MaxValue:previous+1;SetFailure(state,scope,count);DateTime deadline;string source;
            if(TryServerDeadline(now,error.RetryAfter,error.RateLimitRemaining,error.RateLimitReset,out deadline))source="server";else{deadline=FallbackDeadline(now,count);source="fallback";}
            deadline=ClampBackoff(now,deadline);
            DateTime old=ClampBackoff(now,Scoped(state,scope));if(old>deadline){deadline=old;string oldSource=scope==UpdateBackoffScope.Catalog?state.CatalogBackoffSource:state.AssetBackoffSource;if(!String.IsNullOrEmpty(oldSource))source=oldSource;}SetDeadline(state,scope,deadline,source);
        }
        static DateTime FallbackDeadline(DateTime now,int failures){double minutes=failures<=1?5:failures==2?10:failures==3?20:failures==4?40:60;try{return now.AddMinutes(minutes);}catch(ArgumentOutOfRangeException){return DateTime.MaxValue;}}
        static DateTime Max(DateTime first,DateTime second){return first>second?first:second;}
        static bool TryServerDeadline(DateTime now,string retry,string remaining,string reset,out DateTime deadline){
            deadline=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);bool found=false;DateTime candidate;long seconds;
            if(!String.IsNullOrWhiteSpace(retry)&&Int64.TryParse(retry.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out seconds)&&seconds>=0&&TryAdd(now,seconds,out candidate)){if(candidate>=now){deadline=candidate;found=true;}}
            DateTime date;string httpDate=String.IsNullOrWhiteSpace(retry)?null:retry.Trim();
            if(httpDate!=null&&DateTime.TryParseExact(httpDate,"R",CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out date)&&Utc(date)>now){deadline=found?Max(deadline,Utc(date)):Utc(date);found=true;}
            long left,epoch;if(Int64.TryParse((remaining??"").Trim(),NumberStyles.Integer,CultureInfo.InvariantCulture,out left)&&left==0&&Int64.TryParse((reset??"").Trim(),NumberStyles.Integer,CultureInfo.InvariantCulture,out epoch)&&TryEpoch(epoch,out date)&&date>now){deadline=found?Max(deadline,date):date;found=true;}
            if(found)deadline=ClampBackoff(now,deadline);
            return found;
        }
        static bool TryAdd(DateTime now,long seconds,out DateTime result){try{result=now.AddSeconds(seconds);return true;}catch(ArgumentOutOfRangeException){result=DateTime.MinValue;return false;}}
        static bool TryEpoch(long seconds,out DateTime result){try{if(seconds<0){result=DateTime.MinValue;return false;}result=UtcEpoch.AddSeconds(seconds);return true;}catch(ArgumentOutOfRangeException){result=DateTime.MinValue;return false;}}
        internal bool MarkNotified(string version){
            lock(gate){
                if(state.SkippedVersion==version)return false;
                UpdateVersion previous;
                if(UpdateVersion.TryParse(state.NotifiedVersion,out previous)&&UpdateVersion.Parse(version).CompareTo(previous)<=0)return false;
                string oldNotified=state.NotifiedVersion;
                state.NotifiedVersion=version;
                try{Save();}catch{state.NotifiedVersion=oldNotified;throw;}
                return true;
            }
        }
        // The cache holds one release chosen under the previous beta choice; let the next
        // automatic check run now (still honouring any server back-off).
        internal void ForgetLastCheck(){lock(gate){state.LastCheckUtc=DateTime.SpecifyKind(DateTime.MinValue,DateTimeKind.Utc);state.CatalogETag=null;state.CatalogEndpoint=null;state.WebCatalogETag=null;state.WebCatalogEndpoint=null;state.ManifestETag=null;try{Save();}catch(Exception ex){SafeDiagnostic.Transition("updates","update_state_save_failed:"+ex.GetType().Name);}}}
        static UpdateRelease[] ParseCatalogReleases(byte[] bytes){
            if(bytes==null||bytes.Length==0)return new UpdateRelease[0];
            int start=bytes.Length>=3&&bytes[0]==0xEF&&bytes[1]==0xBB&&bytes[2]==0xBF?3:0;
            while(start<bytes.Length&&(bytes[start]==' '||bytes[start]=='\t'||bytes[start]=='\r'||bytes[start]=='\n'))start++;
            if(start<bytes.Length&&bytes[start]=='{'){
                var single=UpdateJson.Read<UpdateRelease>(bytes);
                return single==null?new UpdateRelease[0]:new[]{single};
            }
            return UpdateJson.Read<UpdateRelease[]>(bytes)??new UpdateRelease[0];
        }
        internal void Skip(string version){
            UpdateVersion.Parse(version);
            lock(gate){
                string prevSkipped=state.SkippedVersion,prevCatalogETag=state.CatalogETag,prevCatalogEndpoint=state.CatalogEndpoint,
                    prevWebETag=state.WebCatalogETag,prevWebEndpoint=state.WebCatalogEndpoint,prevManifestETag=state.ManifestETag;
                state.SkippedVersion=version;state.CatalogETag=null;state.CatalogEndpoint=null;state.WebCatalogETag=null;state.WebCatalogEndpoint=null;state.ManifestETag=null;
                try{Save();}catch{
                    state.SkippedVersion=prevSkipped;state.CatalogETag=prevCatalogETag;state.CatalogEndpoint=prevCatalogEndpoint;
                    state.WebCatalogETag=prevWebETag;state.WebCatalogEndpoint=prevWebEndpoint;state.ManifestETag=prevManifestETag;
                    throw;
                }
            }
        }
    }
    internal interface IUpdateInstaller {
        bool IsStable(CancellationToken token);
        void Start(PreparedUpdate update);
    }
    internal sealed class PreparedUpdate {
        internal string WorkDirectory,PackageDirectory,InstallDirectory,Version;
        internal bool PortableInstall;
    }
    internal sealed class UpdateProbeResult {
        internal byte[] SumsBytes;
        internal byte[] SigBytes;
        internal UpdateOriginRoute[] RankedRoutes;
    }
    internal static class UpdateMultiOriginProber {
        static bool BytesEqual(byte[] a,byte[] b){
            if(a==null||b==null||a.Length!=b.Length)return false;
            for(int i=0;i<a.Length;i++)if(a[i]!=b[i])return false;
            return true;
        }
        static bool TryFetchBounded(IUpdateTransport transport,Uri uri,long limit,bool sendAuth,string supporterToken,int timeoutMs,CancellationToken parentToken,out byte[] data,out long elapsedMs){
            data=null;elapsedMs=0;
            var sw=Stopwatch.StartNew();
            using(var cts=CancellationTokenSource.CreateLinkedTokenSource(parentToken)){
                if(timeoutMs>0)cts.CancelAfter(timeoutMs);
                try{
                    byte[] got=UpdateNetwork.Fetch(transport,uri,limit,cts.Token,null,null,sendAuth?supporterToken:null);
                    sw.Stop();elapsedMs=sw.ElapsedMilliseconds;
                    data=got;
                    return got!=null&&got.Length>0;
                }catch(Exception){
                    sw.Stop();elapsedMs=sw.ElapsedMilliseconds;
                    return false;
                }
            }
        }
        internal static UpdateProbeResult Probe(
            IUpdateTransport transport,
            UpdateOriginRoute[] candidates,
            string zipName,
            string publicKeyXml,
            string supporterToken,
            long expectedZipSize,
            UpdateWatchdogPolicy watchdogPolicy,
            CancellationToken token){
            if(transport==null)throw new ArgumentNullException("transport");
            if(candidates==null||candidates.Length==0)throw new InvalidDataException("No update origins configured.");
            var policy=watchdogPolicy??UpdateWatchdogPolicy.Default;
            string backupKey=UpdateTrust.ResolveBackupFor(publicKeyXml);

            // Phase 1: Concurrently fetch SHA256SUMS.txt across all candidate origins and .sig from trusted (non-proxy) origins.
            var sumsResults=new byte[candidates.Length][];
            var sumsLatency=new long[candidates.Length];
            var sigCandidates=new byte[candidates.Length][];
            var p1Watch=Stopwatch.StartNew();
            using(var p1Cts=CancellationTokenSource.CreateLinkedTokenSource(token)){
                if(policy.ProbePhase1TotalTimeoutMs>0)p1Cts.CancelAfter(policy.ProbePhase1TotalTimeoutMs);
                var threads=new List<Thread>();
                for(int i=0;i<candidates.Length;i++){
                    int idx=i;
                    var route=candidates[idx];
                    bool auth=route.SendSupporterAuth&&!String.IsNullOrWhiteSpace(supporterToken)&&UpdateNetwork.IsAllowedSponsorEndpoint(route.SumsUri,false);
                    var t=new Thread(delegate(){
                        byte[] sb;long ms;
                        if(TryFetchBounded(transport,route.SumsUri,262144,auth,supporterToken,policy.ProbePhase1RouteTimeoutMs,p1Cts.Token,out sb,out ms)){
                            sumsResults[idx]=sb;sumsLatency[idx]=Math.Max(1L,ms);
                        }
                    });
                    t.IsBackground=true;t.Start();threads.Add(t);
                    if(!route.IsThirdPartyProxy){
                        bool sigAuth=route.SendSupporterAuth&&!String.IsNullOrWhiteSpace(supporterToken)&&UpdateNetwork.IsAllowedSponsorEndpoint(route.SigUri,false);
                        var ts=new Thread(delegate(){
                            byte[] gb;long gms;
                            if(TryFetchBounded(transport,route.SigUri,16384,sigAuth,supporterToken,policy.ProbePhase1RouteTimeoutMs,p1Cts.Token,out gb,out gms)){
                                sigCandidates[idx]=gb;
                            }
                        });
                        ts.IsBackground=true;ts.Start();threads.Add(ts);
                    }
                }
                int joinWait=Math.Max(100,policy.ProbePhase1TotalTimeoutMs+500);
                for(int i=0;i<threads.Count;i++){
                    long left=joinWait-p1Watch.ElapsedMilliseconds;
                    if(left<=0)break;
                    threads[i].Join((int)Math.Min(left,joinWait));
                }
            }
            token.ThrowIfCancellationRequested();

            // Verify RSA-3072 signature over any (sums, sig) pair to obtain authoritative SHA256SUMS.txt.
            byte[] authSums=null;byte[] authSig=null;
            for(int si=0;si<candidates.Length&&authSums==null;si++){
                if(sumsResults[si]==null||candidates[si].IsThirdPartyProxy)continue;
                for(int gi=0;gi<candidates.Length&&authSums==null;gi++){
                    if(sigCandidates[gi]==null)continue;
                    try{
                        UpdatePackageVerifier.VerifySignature(sumsResults[si],sigCandidates[gi],publicKeyXml,backupKey);
                        // Ensure zip entry exists and is valid
                        UpdatePackageVerifier.ExpectedHash(sumsResults[si],zipName);
                        authSums=sumsResults[si];
                        authSig=sigCandidates[gi];
                    }catch(InvalidDataException){SafeDiagnostic.Transition("updates","probe_sig_mismatch");}
                    catch(FormatException){SafeDiagnostic.Transition("updates","probe_sig_format");}
                }
            }
            // Fallback: allow proxy-returned sums ONLY if it matches a valid signature from a trusted origin.
            if(authSums==null){
                for(int si=0;si<candidates.Length&&authSums==null;si++){
                    if(sumsResults[si]==null||!candidates[si].IsThirdPartyProxy)continue;
                    for(int gi=0;gi<candidates.Length&&authSums==null;gi++){
                        if(sigCandidates[gi]==null)continue;
                        try{
                            UpdatePackageVerifier.VerifySignature(sumsResults[si],sigCandidates[gi],publicKeyXml,backupKey);
                            UpdatePackageVerifier.ExpectedHash(sumsResults[si],zipName);
                            authSums=sumsResults[si];
                            authSig=sigCandidates[gi];
                        }catch(InvalidDataException){SafeDiagnostic.Transition("updates","probe_proxy_sig_mismatch");}
                        catch(FormatException){SafeDiagnostic.Transition("updates","probe_proxy_sig_format");}
                    }
                }
            }
            if(authSums==null||authSig==null)return null;

            var alive=new List<UpdateOriginRoute>();
            for(int i=0;i<candidates.Length;i++){
                if(sumsResults[i]!=null&&BytesEqual(sumsResults[i],authSums)){
                    candidates[i].LatencyMs=sumsLatency[i];
                    candidates[i].Disabled=false;
                    candidates[i].SupportsRange=false;
                    candidates[i].MeasuredBytesPerSec=0;
                    candidates[i].ETag=null;
                    candidates[i].TotalSize=0;
                    candidates[i].CooldownUntilMs=0;
                    alive.Add(candidates[i]);
                }else{
                    candidates[i].Disabled=true;
                }
            }
            if(alive.Count==0)return null;
            alive.Sort((a,b)=>a.LatencyMs.CompareTo(b.LatencyMs));

            // Phase 2: Concurrently probe 256 KiB Range throughput & PK magic on top N alive routes.
            var chunked=transport as IChunkedUpdateTransport;
            if(chunked!=null){
                int probeCount=Math.Min(Math.Max(1,policy.ProbePhase2MaxRoutes),alive.Count);
                long probeEnd=Math.Max(1024L,policy.ProbeRangeBytes-1L);
                var p2Watch=Stopwatch.StartNew();
                using(var p2Cts=CancellationTokenSource.CreateLinkedTokenSource(token)){
                    if(policy.ProbePhase2TotalTimeoutMs>0)p2Cts.CancelAfter(policy.ProbePhase2TotalTimeoutMs);
                    var p2Threads=new Thread[probeCount];
                    for(int i=0;i<probeCount;i++){
                        var route=alive[i];
                        p2Threads[i]=new Thread(delegate(){
                            using(var routeCts=CancellationTokenSource.CreateLinkedTokenSource(p2Cts.Token)){
                                if(policy.ProbePhase2RouteTimeoutMs>0)routeCts.CancelAfter(policy.ProbePhase2RouteTimeoutMs);
                                var sw=Stopwatch.StartNew();
                                try{
                                    bool auth=route.SendSupporterAuth&&!String.IsNullOrWhiteSpace(supporterToken)&&UpdateNetwork.IsAllowedSponsorEndpoint(route.AssetUri,false);
                                    Uri cur=route.AssetUri;
                                    for(int redirects=0;;redirects++){
                                        routeCts.Token.ThrowIfCancellationRequested();
                                        UpdateNetwork.ValidateUri(cur,redirects!=0);
                                        bool sendAuth=redirects==0&&auth;
                                        using(var resp=chunked.GetBoundedRange(cur,0,probeEnd,null,sendAuth?supporterToken:null,false,routeCts.Token)){
                                            if(resp==null)return;
                                            if(resp.Status==301||resp.Status==302||resp.Status==303||resp.Status==307||resp.Status==308){
                                                Uri next;if(redirects>=5||String.IsNullOrEmpty(resp.Location)||!Uri.TryCreate(cur,resp.Location,out next))return;
                                                UpdateNetwork.ValidateUri(next,true);cur=next;continue;
                                            }
                                            if(resp.Status!=206&&resp.Status!=200){route.Disabled=true;return;}
                                            if(resp.Body==null){route.Disabled=true;return;}
                                            long rs=0,re=0,rt=0;
                                            bool validRange=false;
                                            if(resp.Status==206){
                                                if(UpdateNetwork.TryParseContentRange(resp.ContentRange,out rs,out re,out rt)&&rs==0&&rt>0&&rt<=UpdateTrust.MaxDownloadBytes){
                                                    if(expectedZipSize<=0||rt==expectedZipSize){
                                                        validRange=true;
                                                    }else{
                                                        route.Disabled=true;return;
                                                    }
                                                }
                                            }else if(expectedZipSize>0&&resp.Length>0&&resp.Length!=expectedZipSize){
                                                route.Disabled=true;return;
                                            }
                                            var hdr=new ZipHeaderVerifier();
                                            byte[] buf=new byte[32768];
                                            long totalRead=0;
                                            long targetBytes=policy.ProbeRangeBytes;
                                            while(totalRead<targetBytes){
                                                routeCts.Token.ThrowIfCancellationRequested();
                                                int want=(int)Math.Min(buf.Length,targetBytes-totalRead);
                                                int n=resp.Body.Read(buf,0,want);
                                                if(n<=0)break;
                                                hdr.Check(buf,0,n);
                                                totalRead+=n;
                                            }
                                            if(!hdr.IsVerified){route.Disabled=true;return;}
                                            sw.Stop();
                                            if(validRange){
                                                route.SupportsRange=true;
                                                route.TotalSize=rt;
                                                route.ETag=UpdateHttp.IsSafeETag(resp.ETag)?resp.ETag.Trim():null;
                                            }else{
                                                route.SupportsRange=false;
                                            }
                                            long sizeRef=validRange?rt:(expectedZipSize>0?expectedZipSize:totalRead);
                                            long minBytes=Math.Min(policy.ProbeMinMeasuredBytes,Math.Max(2L,sizeRef));
                                            if(totalRead>=minBytes){
                                                long ms=Math.Max(policy.ProbeMinElapsedMs,sw.ElapsedMilliseconds);
                                                route.MeasuredBytesPerSec=totalRead*1000L/ms;
                                            }
                                            return;
                                        }
                                    }
                                }catch(InvalidDataException){
                                    route.Disabled=true;
                                }catch(Exception){
                                    SafeDiagnostic.Transition("updates","probe_p2_fail:"+route.Id);
                                }
                            }
                        });
                        p2Threads[i].IsBackground=true;p2Threads[i].Start();
                    }
                    int joinWait=Math.Max(100,policy.ProbePhase2TotalTimeoutMs+500);
                    for(int i=0;i<p2Threads.Length;i++){
                        long left=joinWait-p2Watch.ElapsedMilliseconds;
                        if(left<=0)break;
                        p2Threads[i].Join((int)Math.Min(left,joinWait));
                    }
                }
                token.ThrowIfCancellationRequested();
            }

            // Rank: measured throughput > 0 first, then bandwidth desc, then latency asc.
            var ranked=new List<UpdateOriginRoute>();
            for(int i=0;i<alive.Count;i++){
                if(!alive[i].Disabled)ranked.Add(alive[i]);
            }
            if(ranked.Count==0)return null;
            ranked.Sort(delegate(UpdateOriginRoute a,UpdateOriginRoute b){
                bool ha=a.MeasuredBytesPerSec>0,hb=b.MeasuredBytesPerSec>0;
                if(ha!=hb)return ha?-1:1;
                int bw=b.MeasuredBytesPerSec.CompareTo(a.MeasuredBytesPerSec);
                if(bw!=0)return bw;
                return a.LatencyMs.CompareTo(b.LatencyMs);
            });
            return new UpdateProbeResult {SumsBytes=authSums,SigBytes=authSig,RankedRoutes=ranked.ToArray()};
        }
    }
    internal sealed class UpdateDownload {
        readonly IUpdateTransport transport;readonly IUpdateInstaller installer;readonly string current,installDirectory;
        internal readonly string UpdatesDirectory;
        internal bool? AllowBeta;
        internal bool AllowPortableInstall;
        internal string SupporterToken;
        internal string[] RevokedVersions;
        internal int TransientRetryCount = 5;
        internal int TransientRetryDelayMs = 1200;
        internal UpdateWatchdogPolicy WatchdogPolicy;
        internal bool? EnableMultiOrigin;
        // Legacy wiring from UpdateUi; ignored by the download engine (zero-GitHub-assets policy).
        internal string[] GhProxies;
        internal Action<UpdateTransferTelemetry> TelemetryProgress;
        internal Action<string> StatusNotice;
        internal UpdateDownload(IUpdateTransport http,IUpdateInstaller runner,string version,string target,string updatesDirectory){
            if(http==null)throw new ArgumentNullException("http");
            if(runner==null)throw new ArgumentNullException("runner");
            if(String.IsNullOrWhiteSpace(target))throw new ArgumentNullException("target");
            if(String.IsNullOrWhiteSpace(updatesDirectory))throw new ArgumentNullException("updatesDirectory");
            transport=http;installer=runner;current=version;installDirectory=target;UpdatesDirectory=Path.GetFullPath(updatesDirectory);
        }
        internal void Install(UpdateRelease release,CancellationToken token,Action<long,long> progress,Action commit=null){InstallSigned(release,token,progress,UpdateTrust.PublicKeyXml,commit);}
        internal string InstallLocalZip(string zipPath,CancellationToken token,Action<long,long> progress,Action commit=null){return InstallLocalZipSigned(zipPath,token,progress,UpdateTrust.PublicKeyXml,null,commit);}
#if UPDATE_TESTS
        // This seam does not exist in the shipped binary. Tests never need the release private key.
        internal void InstallForTests(UpdateRelease release,CancellationToken token,Action<long,long> progress,string key,Action commit=null){InstallSigned(release,token,progress,key,commit);}
        internal string InstallLocalZipForTests(string zipPath,CancellationToken token,Action<long,long> progress,string key,string backupKey=null,Action commit=null){return InstallLocalZipSigned(zipPath,token,progress,key,backupKey,commit);}
#endif
        internal static Dictionary<string,long> RequiredSpaceBytes(string updatesDirectory,string tempDirectory,string installDirectory,long zipAssetSize){
            var required=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
            long zipBytes=Math.Max(16L*1024*1024,Math.Min(UpdateTrust.MaxDownloadBytes,zipAssetSize>0?zipAssetSize:UpdateTrust.MaxDownloadBytes));
            long unpacked=Math.Min(UpdateTrust.MaxExpandedBytes,Math.Max(128L*1024*1024,zipBytes*5));
            Action<string,long> reserve=delegate(string directory,long bytes){UpdatePaths.NoLinks(directory);string drive=Path.GetPathRoot(Path.GetFullPath(directory));long old;required.TryGetValue(drive,out old);required[drive]=old+bytes;};
            // ZIP + two independent extractions; installer candidate + rollback copies in TEMP;
            // and destination growth, sized from the signed asset instead of worst-case hard caps.
            reserve(updatesDirectory,zipBytes+unpacked*2);
            reserve(tempDirectory,unpacked*2);
            reserve(installDirectory,unpacked);
            return required;
        }
        void CheckSpace(long zipAssetSize){
            var required=RequiredSpaceBytes(UpdatesDirectory,Path.GetTempPath(),installDirectory,zipAssetSize);
            foreach(var entry in required){
                if(String.IsNullOrEmpty(entry.Key)||entry.Key.StartsWith(@"\\",StringComparison.Ordinal))continue;
                long available=new DriveInfo(entry.Key).AvailableFreeSpace;
                if(available<entry.Value){
                    long needMb=(entry.Value+1048575)/1048576;
                    long freeMb=available/1048576;
                    throw new IOException("磁盘 "+entry.Key+" 可用空间不足（更新约需 "+needMb.ToString(CultureInfo.InvariantCulture)+" MB，当前可用 "+freeMb.ToString(CultureInfo.InvariantCulture)+" MB）。");
                }
            }
        }
        internal static bool IsTransientHttpStatus(int status){
            return status==500||status==502||status==503||status==504||status==520||status==521||status==522||status==523||status==524;
        }
        internal static bool IsLocalFileIoError(IOException error){
            if(error==null)return false;
            uint code=unchecked((uint)error.HResult);
            return code==0x80070020||code==0x80070021||code==0x80070005||code==0x80070070||code==0x80070027;
        }
        internal static bool IsTransientDownloadError(Exception error){
            if(error==null)return false;
            var httpErr=error as UpdateHttpFailure;
            if(httpErr!=null)return IsTransientHttpStatus(httpErr.Status);
            var cause=error.GetBaseException();
            if(error is TimeoutException||cause is TimeoutException)return true;
            if(error is SocketException||cause is SocketException)return true;
            var web=error as WebException??cause as WebException;
            if(web!=null){
                return web.Status==WebExceptionStatus.Timeout
                    ||web.Status==WebExceptionStatus.ConnectionClosed
                    ||web.Status==WebExceptionStatus.ReceiveFailure
                    ||web.Status==WebExceptionStatus.KeepAliveFailure
                    ||web.Status==WebExceptionStatus.SendFailure
                    ||web.Status==WebExceptionStatus.ConnectFailure
                    ||web.Status==WebExceptionStatus.NameResolutionFailure
                    ||web.Status==WebExceptionStatus.SecureChannelFailure
                    ||web.Status==WebExceptionStatus.PipelineFailure
                    ||web.Status==WebExceptionStatus.ServerProtocolViolation
                    ||web.Status==WebExceptionStatus.UnknownError;
            }
            var io=error as IOException;
            if(io!=null&&!IsLocalFileIoError(io))return true;
            var baseIo=cause as IOException;
            if(baseIo!=null&&!(baseIo is UpdateHttpFailure)&&!IsLocalFileIoError(baseIo))return true;
            return error is InvalidDataException&&error.Message=="Truncated update download.";
        }
        static void WaitRetryDelay(int delayMs,CancellationToken token){
            if(delayMs<=0){token.ThrowIfCancellationRequested();return;}
            if(token.WaitHandle.WaitOne(delayMs))token.ThrowIfCancellationRequested();
        }
        static int RetryBackoffMs(int baseMs,int attempt){
            if(baseMs<=0)return 0;
            return Math.Min(6500,baseMs*(attempt+1));
        }
        byte[] FetchWithRetry(Uri uri,long limit,CancellationToken token,string supporterToken){
            int maxRetries=Math.Max(0,TransientRetryCount);
            for(int attempt=0;;attempt++){
                try{
                    return UpdateNetwork.Fetch(transport,uri,limit,token,null,null,supporterToken);
                }catch(Exception ex){
                    token.ThrowIfCancellationRequested();
                    if(attempt>=maxRetries||!IsTransientDownloadError(ex))throw;
                    SafeDiagnostic.Transition("updates","fetch_retry_"+(attempt+1)+":"+ex.GetType().Name);
                    WaitRetryDelay(RetryBackoffMs(TransientRetryDelayMs,attempt),token);
                }
            }
        }
        internal static bool HasPartialDownload(string updatesDirectory,string version){
            if(String.IsNullOrWhiteSpace(updatesDirectory)||String.IsNullOrWhiteSpace(version))return false;
            try{
                string name=UpdateTrust.ZipName(version);
                string versionDir=UpdatePaths.Resolve(Path.GetFullPath(updatesDirectory),version);
                string partPath=Path.Combine(versionDir,name+".part");
                return File.Exists(partPath)&&new FileInfo(partPath).Length>0;
            }catch(Exception){return false;}
        }
        static long CurrentDownloadProgressBytes(string partPath,string expectedHashTag){
            long chunkedBytes=UpdateNetwork.CompletedChunkBytes(partPath,expectedHashTag);
            if(chunkedBytes>0)return chunkedBytes;
            try{return File.Exists(partPath)?new FileInfo(partPath).Length:0;}catch(IOException){return 0;}
        }
        void DownloadWithRetry(Uri uri,string partPath,string metaPath,string expectedHashTag,string zipPath,long limit,CancellationToken token,Action<long,long> progress,string supporterToken,UpdateOriginRoute[] multiRoutes=null){
            const int MaxTotalResumeAttempts=24;
            const long ProgressResetThresholdBytes=131072;
            int maxStallRetries=Math.Max(0,TransientRetryCount);
            int consecutiveStalls=0;
            bool hasMulti=multiRoutes!=null&&multiRoutes.Length>0;
            bool tryMultiChunked=hasMulti&&(transport is IChunkedUpdateTransport);
            bool tryChunked=!hasMulti&&(transport is IChunkedUpdateTransport)&&UpdateNetwork.IsAllowedSponsorEndpoint(uri,false);
            string lastResumableRouteId=null;
            int routeCursor=0;
            for(int attempt=0;;attempt++){
                long beforeBytes=CurrentDownloadProgressBytes(partPath,expectedHashTag);
                try{
                    if(attempt>0&&beforeBytes>0&&StatusNotice!=null){
                        string mb=(beforeBytes/1048576.0).ToString("F1",CultureInfo.InvariantCulture);
                        StatusNotice("网络波动，已保留 "+mb+" MB，正切换连接断点续传（第 "+attempt.ToString(CultureInfo.InvariantCulture)+" 次）…");
                    }
                    if(tryMultiChunked){
                        bool done=UpdateNetwork.DownloadChunkedMultiOrigin((IChunkedUpdateTransport)transport,multiRoutes,partPath,metaPath,expectedHashTag,limit,token,progress,supporterToken,UpdateNetwork.SponsorPerChunkMaxRetries,TransientRetryDelayMs,WatchdogPolicy,TelemetryProgress);
                        if(done){
                            if(File.Exists(zipPath))File.Delete(zipPath);
                            File.Copy(partPath,zipPath,true);
                            return;
                        }
                        tryMultiChunked=false;
                        SafeDiagnostic.Transition("updates","multichunk_fallback_single");
                    }else if(tryChunked){
                        bool done=UpdateNetwork.DownloadChunkedSponsor((IChunkedUpdateTransport)transport,uri,partPath,metaPath,expectedHashTag,limit,token,progress,supporterToken,UpdateNetwork.SponsorPerChunkMaxRetries,TransientRetryDelayMs,WatchdogPolicy,TelemetryProgress);
                        if(done){
                            if(File.Exists(zipPath))File.Delete(zipPath);
                            File.Copy(partPath,zipPath,true);
                            return;
                        }
                        tryChunked=false;
                        SafeDiagnostic.Transition("updates","chunked_fallback_single");
                    }
                    Uri activeUri=uri;
                    string activeToken=supporterToken;
                    if(hasMulti){
                        var picked=multiRoutes[routeCursor%multiRoutes.Length];
                        routeCursor++;
                        activeUri=picked.AssetUri;
                        activeToken=picked.SendSupporterAuth?supporterToken:null;
                        if(lastResumableRouteId!=null&&!String.Equals(lastResumableRouteId,picked.Id,StringComparison.Ordinal)){
                            // Cross-origin resume must not send the previous CDN's ETag as If-Range.
                            try{if(File.Exists(metaPath))AtomicText.Write(metaPath,(expectedHashTag??"")+"|");}catch(IOException ex){SafeDiagnostic.Transition("updates","part_meta_clear_xorigin:"+ex.GetType().Name);}
                        }
                        lastResumableRouteId=picked.Id;
                    }
                    UpdateNetwork.DownloadResumable(transport,activeUri,partPath,metaPath,expectedHashTag,limit,attempt>0,token,progress,null,activeToken,WatchdogPolicy,TelemetryProgress,true);
                    if(File.Exists(zipPath))File.Delete(zipPath);
                    File.Copy(partPath,zipPath,true);
                    return;
                }catch(Exception ex){
                    token.ThrowIfCancellationRequested();
                    if(!IsTransientDownloadError(ex))throw;
                    long afterBytes=CurrentDownloadProgressBytes(partPath,expectedHashTag);
                    if(afterBytes-beforeBytes>=ProgressResetThresholdBytes){
                        consecutiveStalls=0;
                    }else{
                        consecutiveStalls++;
                    }
                    int totalLimit=hasMulti?Math.Max(maxStallRetries,multiRoutes.Length+1):maxStallRetries;
                    if(consecutiveStalls>totalLimit||attempt+1>=MaxTotalResumeAttempts)throw;
                    SafeDiagnostic.Transition("updates","download_retry_"+(attempt+1)+"_stall_"+consecutiveStalls+":"+ex.GetType().Name);
                    WaitRetryDelay(RetryBackoffMs(TransientRetryDelayMs,Math.Max(0,consecutiveStalls-1)),token);
                }
            }
        }
        internal static bool TryReadTargetDirectoryVersion(string targetDirectory,out UpdateVersion existingVersion){
            existingVersion=null;
            if(String.IsNullOrWhiteSpace(targetDirectory)||!Directory.Exists(targetDirectory))return false;
            try{
                UpdatePaths.NoLinks(targetDirectory);
                string releasePath=null;
                string currentPath=Path.Combine(targetDirectory,"current.json");
                if(File.Exists(currentPath)){
                    UpdatePaths.NoLinks(currentPath);
                    var ptr=UpdateJson.Read<Dictionary<string,object>>(UpdateJson.ReadBytes(currentPath,65536),true);
                    object slotObj;
                    if(ptr!=null&&ptr.TryGetValue("activeSlot",out slotObj)&&slotObj is string){
                        string slot=((string)slotObj).Trim();
                        if(UpdateProcess.SlotDirRegex.IsMatch(slot)){
                            releasePath=Path.Combine(targetDirectory,slot,"release.json");
                        }
                    }
                }
                if(releasePath==null){
                    releasePath=Path.Combine(targetDirectory,"release.json");
                }
                if(!File.Exists(releasePath))return false;
                UpdatePaths.NoLinks(releasePath);
                var doc=UpdateJson.Read<Dictionary<string,object>>(UpdateJson.ReadBytes(releasePath,65536),true);
                object verObj;
                if(doc==null||!doc.TryGetValue("version",out verObj)||!(verObj is string))return false;
                string ver=((string)verObj).Trim();
                return UpdateVersion.TryParse(ver,out existingVersion);
            }catch{
                existingVersion=null;
                return false;
            }
        }
        void InstallSigned(UpdateRelease release,CancellationToken token,Action<long,long> progress,string key,Action commit){
            if(release==null)throw new ArgumentNullException("release");
            token.ThrowIfCancellationRequested();
            bool portableInstall=false;
            if(!installer.IsStable(token)){
                if(!AllowPortableInstall)throw new InvalidOperationException("Portable copies cannot be updated in place.");
                portableInstall=true;
            }
            string version=release.Version;var targetVersion=UpdateVersion.Parse(version);var installedVersion=UpdateVersion.Parse(current);
            if(UpdateRolloutPolicy.IsVersionRevoked(version,RevokedVersions))throw new InvalidDataException("Refused to install a revoked release version: "+version);
            if(targetVersion.CompareTo(installedVersion)<=0||!(AllowBeta??installedVersion.IsBeta)&&(release.Prerelease||targetVersion.IsBeta))throw new InvalidDataException("Update downgrade or channel mismatch refused.");
            UpdateVersion existingTargetVersion;
            if(!String.IsNullOrWhiteSpace(installDirectory)
                &&TryReadTargetDirectoryVersion(installDirectory,out existingTargetVersion)
                &&targetVersion.CompareTo(existingTargetVersion)<0){
                throw new InvalidDataException("Target update downgrade refused: "+version+" < "+existingTargetVersion);
            }
            var assets=UpdateCatalog.ValidateAssets(release,version);
            string activeSupporterToken=null;
            if(release.SponsorDirectAvailable){
                if(String.IsNullOrWhiteSpace(SupporterToken))throw new InvalidOperationException("Supporter token is required for sponsor direct update.");
                activeSupporterToken=SupporterBadgeVerifier.NormalizeTokenInput(SupporterToken);
                if(String.IsNullOrEmpty(activeSupporterToken))throw new InvalidOperationException("Supporter token is invalid for sponsor direct update.");
            }
            string name=UpdateTrust.ZipName(version);
            CheckSpace(assets[name].Size);
            string versionDirectory=UpdatePaths.Resolve(UpdatesDirectory,version);UpdatePaths.NoLinks(versionDirectory);
            Directory.CreateDirectory(versionDirectory);string work=Path.Combine(versionDirectory,"run-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(work);bool handedOff=false;
            bool useMultiOrigin=EnableMultiOrigin??(transport is UpdateHttp);
            try {
                byte[] sums=null;byte[] sig=null;UpdateOriginRoute[] rankedRoutes=null;
                // gh_proxies (release.GhProxies / GhProxies) are intentionally ignored for downloads.
                var candidates=useMultiOrigin?UpdateNetwork.BuildCandidateOrigins(version,name,release.SponsorDirectAvailable):new UpdateOriginRoute[0];
                if(candidates.Length>0){
                    var probe=UpdateMultiOriginProber.Probe(transport,candidates,name,key,activeSupporterToken,assets[name].Size,WatchdogPolicy,token);
                    if(probe!=null){
                        sums=probe.SumsBytes;sig=probe.SigBytes;rankedRoutes=probe.RankedRoutes;
                        if(StatusNotice!=null&&rankedRoutes.Length>1){
                            StatusNotice("已优选 "+rankedRoutes.Length.ToString(CultureInfo.InvariantCulture)+" 条高速源，正在并发下载与验签…");
                        }
                    }
                }
                if(sums==null||sig==null){
                    sums=FetchWithRetry(new Uri(assets["SHA256SUMS.txt"].Url),262144,token,activeSupporterToken);
                    sig=FetchWithRetry(new Uri(assets["SHA256SUMS.txt.sig"].Url),16384,token,activeSupporterToken);
                }
                UpdatePackageVerifier.VerifySignature(sums,sig,key);
                string expectedHash=UpdatePackageVerifier.ExpectedHash(sums,name);
                string expectedHashTag=expectedHash.Length>=16?expectedHash.Substring(0,16):expectedHash;
                string partPath=Path.Combine(versionDirectory,name+".part");
                string metaPath=partPath+".meta";
                string zip=Path.Combine(work,name);string package=Path.Combine(work,"package");
                Uri zipUri=new Uri(assets[name].Url);
                DownloadWithRetry(zipUri,partPath,metaPath,expectedHashTag,zip,UpdateTrust.MaxDownloadBytes,token,progress,activeSupporterToken,rankedRoutes);
                try{
                    UpdatePackageVerifier.VerifyAndExtract(zip,sums,sig,key,package,version,token);
                }catch(InvalidDataException verifyEx){
                    // Guard against rare corrupted resumed bytes or poisoned third-party proxy chunks:
                    // wipe .part and retry strictly from trusted (own CF dual-origin) sources only.
                    UpdateNetwork.DeletePartFiles(partPath,metaPath);
                    if(StatusNotice!=null)StatusNotice("分片校验未通过，正在切回官方可信源重新完整下载…");
                    SafeDiagnostic.Transition("updates","part_verify_reset:"+verifyEx.Message);
                    if(Directory.Exists(package))UpdatePaths.DeleteTree(package);
                    UpdateOriginRoute[] trustedOnly=null;
                    if(useMultiOrigin&&rankedRoutes!=null){
                        var trustedList=new List<UpdateOriginRoute>();
                        for(int ti=0;ti<rankedRoutes.Length;ti++){
                            if(!rankedRoutes[ti].IsThirdPartyProxy){
                                rankedRoutes[ti].Disabled=false;
                                rankedRoutes[ti].CooldownUntilMs=0;
                                trustedList.Add(rankedRoutes[ti]);
                            }
                        }
                        if(trustedList.Count>0)trustedOnly=trustedList.ToArray();
                    }
                    DownloadWithRetry(zipUri,partPath,metaPath,expectedHashTag,zip,UpdateTrust.MaxDownloadBytes,token,progress,activeSupporterToken,trustedOnly);
                    UpdatePackageVerifier.VerifyAndExtract(zip,sums,sig,key,package,version,token);
                }
                token.ThrowIfCancellationRequested();if(!portableInstall&&!installer.IsStable(token))throw new InvalidOperationException("The installation changed during download.");
                // Retain signed input for an independent recheck by the helper after this process exits.
                File.WriteAllBytes(Path.Combine(work,"SHA256SUMS.txt"),sums);File.WriteAllBytes(Path.Combine(work,"SHA256SUMS.txt.sig"),sig);
                if(commit!=null)commit();token.ThrowIfCancellationRequested();
                installer.Start(new PreparedUpdate {WorkDirectory=work,PackageDirectory=package,InstallDirectory=installDirectory,Version=version,PortableInstall=portableInstall});
                handedOff=true;
                UpdateNetwork.DeletePartFiles(partPath,metaPath);
            }finally{if(!handedOff){
                try{UpdatePaths.DeleteTree(work);}catch(Exception ex){SafeDiagnostic.Transition("updates","install_work_cleanup:"+ex.GetType().Name);}
                try{if(Directory.Exists(versionDirectory)&&Directory.GetFileSystemEntries(versionDirectory).Length==0)Directory.Delete(versionDirectory);}catch(Exception ex){SafeDiagnostic.Transition("updates","install_dir_cleanup:"+ex.GetType().Name);}
            }}
        }
        string InstallLocalZipSigned(string zipPath,CancellationToken token,Action<long,long> progress,string key,string backupKey,Action commit){
            if(String.IsNullOrWhiteSpace(zipPath))throw new InvalidDataException("Local update archive path is missing.");
            token.ThrowIfCancellationRequested();
            bool portableInstall=false;
            if(!installer.IsStable(token)){
                if(!AllowPortableInstall)throw new InvalidOperationException("Portable copies cannot be updated in place.");
                portableInstall=true;
            }
            string fullTarget=Path.GetFullPath(zipPath);
            UpdatePaths.NoLinks(fullTarget);
            bool isDirectory=Directory.Exists(fullTarget);
            if(!isDirectory&&!File.Exists(fullTarget))throw new FileNotFoundException("Local update archive or folder was not found.",fullTarget);
            long zipSize=isDirectory?32L*1024*1024:new FileInfo(fullTarget).Length;
            if(!isDirectory&&(zipSize<1||zipSize>UpdateTrust.MaxDownloadBytes))throw new InvalidDataException("Invalid local update archive size.");
            CheckSpace(zipSize);
            if(progress!=null)progress(0,zipSize);
            string stagingRoot=Path.Combine(UpdatesDirectory,"local-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingRoot);
            string packageDir=Path.Combine(stagingRoot,"package");
            string versionDirectory=null;
            string work=null;
            bool handedOff=false;
            try{
                var verified=isDirectory
                    ?UpdatePackageVerifier.VerifyAndCopyUnpackedDirectory(fullTarget,packageDir,key,token,backupKey)
                    :UpdatePackageVerifier.VerifyAndExtractLocalZip(fullTarget,packageDir,key,token,backupKey);
                if(progress!=null)progress(zipSize,zipSize);
                string version=verified.Version;
                var targetVersion=UpdateVersion.Parse(version);
                var installedVersion=UpdateVersion.Parse(current);
                if(UpdateRolloutPolicy.IsVersionRevoked(version,RevokedVersions)){
                    throw new InvalidDataException("Refused to install a revoked release version: "+version);
                }
                if(targetVersion.CompareTo(installedVersion)<=0){
                    throw new InvalidDataException("Local update downgrade refused: "+version+" <= "+current);
                }
                UpdateVersion existingTargetVersion;
                if(!String.IsNullOrWhiteSpace(installDirectory)
                    &&TryReadTargetDirectoryVersion(installDirectory,out existingTargetVersion)
                    &&targetVersion.CompareTo(existingTargetVersion)<0){
                    throw new InvalidDataException("Target update downgrade refused: "+version+" < "+existingTargetVersion);
                }
                token.ThrowIfCancellationRequested();
                if(!portableInstall&&!installer.IsStable(token))throw new InvalidOperationException("The installation changed during local verification.");
                versionDirectory=UpdatePaths.Resolve(UpdatesDirectory,version);
                UpdatePaths.NoLinks(versionDirectory);
                Directory.CreateDirectory(versionDirectory);
                work=Path.Combine(versionDirectory,"run-"+Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                if(!isDirectory){
                    string canonicalZip=Path.Combine(work,UpdateTrust.ZipName(version));
                    File.Copy(fullTarget,canonicalZip,false);
                }
                if(verified.SignatureKind==UpdatePackageVerifier.LocalZipSignatureKind.ChecksumFile&&verified.ChecksumsBytes!=null&&verified.SignatureBytes!=null){
                    File.WriteAllBytes(Path.Combine(work,"SHA256SUMS.txt"),verified.ChecksumsBytes);
                    File.WriteAllBytes(Path.Combine(work,"SHA256SUMS.txt.sig"),verified.SignatureBytes);
                }else if(verified.SignatureBytes!=null){
                    File.WriteAllBytes(Path.Combine(work,"package-manifest.json.sig"),verified.SignatureBytes);
                }
                string workPackage=Path.Combine(work,"package");
                Directory.Move(packageDir,workPackage);
                if(commit!=null)commit();
                token.ThrowIfCancellationRequested();
                installer.Start(new PreparedUpdate {WorkDirectory=work,PackageDirectory=workPackage,InstallDirectory=installDirectory,Version=version,PortableInstall=portableInstall});
                handedOff=true;
                return version;
            }finally{
                try{if(Directory.Exists(stagingRoot))UpdatePaths.DeleteTree(stagingRoot);}catch(Exception ex){SafeDiagnostic.Transition("updates","local_stage_cleanup:"+ex.GetType().Name);}
                if(!handedOff&&!String.IsNullOrEmpty(work)){
                    try{UpdatePaths.DeleteTree(work);}catch(Exception ex){SafeDiagnostic.Transition("updates","local_work_cleanup:"+ex.GetType().Name);}
                    try{if(!String.IsNullOrEmpty(versionDirectory)&&Directory.Exists(versionDirectory)&&Directory.GetFileSystemEntries(versionDirectory).Length==0)Directory.Delete(versionDirectory);}catch(Exception ex){SafeDiagnostic.Transition("updates","local_dir_cleanup:"+ex.GetType().Name);}
                }
            }
        }
        internal static void CleanStale(string updatesDirectory,DateTime now){
            if(String.IsNullOrWhiteSpace(updatesDirectory))return;
            now=UpdateChecker.Utc(now);
            DateTime cutoff=now>DateTime.MinValue.AddDays(1)?now.AddDays(-1):DateTime.MinValue;
            UpdatePaths.NoLinks(updatesDirectory);if(!Directory.Exists(updatesDirectory))return;
            foreach(string version in Directory.GetDirectories(updatesDirectory)){
                try{
                    UpdateVersion parsed;if(!UpdateVersion.TryParse(Path.GetFileName(version),out parsed))continue;UpdatePaths.NoLinks(version);
                    foreach(string run in Directory.GetDirectories(version)){
                        try{
                            if(System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(run),@"\Arun-[0-9a-f]{32}\z",RegexOptions.None,TimeSpan.FromSeconds(1))){
                                UpdatePaths.NoLinks(run);
                                if(Directory.GetLastWriteTimeUtc(run)<cutoff)UpdatePaths.DeleteTree(run);
                            }
                        }catch(Exception ex){
                            SafeDiagnostic.Transition("updates","clean_stale_run:"+ex.GetType().Name);
                        }
                    }
                    foreach(string file in Directory.GetFiles(version)){
                        try{
                            string fn=Path.GetFileName(file);
                            if(fn.EndsWith(".part",StringComparison.OrdinalIgnoreCase)||fn.EndsWith(".part.meta",StringComparison.OrdinalIgnoreCase)||fn.EndsWith(".part.chunks",StringComparison.OrdinalIgnoreCase)){
                                UpdatePaths.NoLinks(file);
                                if(File.GetLastWriteTimeUtc(file)<cutoff)File.Delete(file);
                            }
                        }catch(Exception ex){
                            SafeDiagnostic.Transition("updates","clean_stale_part:"+ex.GetType().Name);
                        }
                    }
                    if(Directory.GetFileSystemEntries(version).Length==0)Directory.Delete(version);
                }catch(Exception ex){
                    SafeDiagnostic.Transition("updates","clean_stale_ver:"+ex.GetType().Name);
                }
            }
        }
    }
}
