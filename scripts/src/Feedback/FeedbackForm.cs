using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBattery {
    internal static class FeedbackRelay {
        internal const string Url="https://fb.ugnas.cc";
        internal const string PagesUrl="https://myfinder-fb.pages.dev";
        internal const string WebPortalUrl=Url;
        internal const int FastConnectTimeoutMs=4500;
        static readonly string[] TextRoutes={Url,PagesUrl};
        static readonly string[] ImageRoutes={Url,PagesUrl};
        internal static void ValidateUri(Uri uri){
            if(uri==null||!uri.IsAbsoluteUri||uri.Scheme!=Uri.UriSchemeHttps||uri.UserInfo.Length!=0||uri.Query.Length!=0||uri.Fragment.Length!=0)throw new ArgumentException("Invalid feedback relay URL.");
        }
        internal static Uri Endpoint(string address){if(String.IsNullOrWhiteSpace(address))throw new ArgumentException("Invalid feedback relay URL.");var uri=new Uri(address.TrimEnd('/')+"/feedback",UriKind.Absolute);ValidateUri(uri);return uri;}
        static bool IsAllowedSubPath(string subPath){
            return subPath==""||subPath=="/with-images"||subPath=="/replies"||subPath=="/supplement"||subPath=="/supplement/with-images";
        }
        internal static bool IsShippedRelay(string address){
            return !String.IsNullOrEmpty(address)&&String.Equals(address.TrimEnd('/'),Url,StringComparison.OrdinalIgnoreCase);
        }
        internal static string[] Routes(string address,bool hasImages){
            if(IsShippedRelay(address))return (string[])(hasImages?ImageRoutes:TextRoutes).Clone();
            return new[]{address};
        }
        internal static UpdateResponse PostWithFailover(string address,string subPath,bool hasImages,byte[] body,IFeedbackTransport http,CancellationToken cancel){
            if(!IsAllowedSubPath(subPath))throw new ArgumentException("Invalid feedback sub-path.");
            bool requiresImages=hasImages||subPath.EndsWith("/with-images",StringComparison.Ordinal);
            var routes=Routes(address,requiresImages);
            var fast=http as IConnectTimeoutFeedbackTransport;
            FeedbackNotSentException lastError=null;
            for(int i=0;i<routes.Length;i++){
                bool hasFallback=i+1<routes.Length;
                var target=new Uri(Endpoint(routes[i]).AbsoluteUri+subPath,UriKind.Absolute);
                try{
                    return fast!=null?fast.Post(target,body,hasFallback?FastConnectTimeoutMs:0,cancel):http.Post(target,body,cancel);
                }catch(FeedbackNotSentException error){
                    lastError=error;
                    if(cancel.IsCancellationRequested||!hasFallback)throw;
                }
            }
            throw lastError??new FeedbackNotSentException(new IOException("No feedback route available."));
        }
    }
    internal static class FeedbackInput {
        static readonly string[] categories={"device","battery","ui","other"};
        static readonly string[] categoryKeys={"feedback.category.device","feedback.category.battery","feedback.category.ui","feedback.category.other"};
        static readonly string[] labels={"设备不识别","电量或 DPI 不对","界面或操作","其他"}; // hygiene:allow-cjk
        internal static string CategoryAt(int index){return categories[index];}
        internal static string CategoryLabel(string category){int index=Array.IndexOf(categories,category);if(index<0)throw new ArgumentException("Invalid feedback category.");return AtkBatteryTray.Localization.T(categoryKeys[index],labels[index]);}
        internal static string DefaultCategory(bool deviceMissing){return deviceMissing?"device":"other";}
        internal static bool Valid(string category,string description){int length=(description??"").Trim().Length;return Array.IndexOf(categories,category)>=0&&length>=5&&length<=2000;}
        internal const string ComparisonQuestion = "MyFinder 显示的电量和官方软件一致吗？"; // hygiene:allow-cjk
        internal static string ComparisonQuestionText { get { return AtkBatteryTray.Localization.T("feedback.comparison.question", ComparisonQuestion); } }
        internal static string WithComparison(string description, int choice, int difference) {
            string answer;
            switch (choice) {
                case 1: answer = AtkBatteryTray.Localization.T("feedback.comparison.agree", "一致"); break;
                case 2:
                    if (difference < 1 || difference > 100) return description;
                    answer = AtkBatteryTray.Localization.Format("feedback.comparison.diff_fmt", "相差 {0}%", difference.ToString(CultureInfo.InvariantCulture));
                    break;
                case 3: answer = AtkBatteryTray.Localization.T("feedback.comparison.unavailable", "官方读不到"); break;
                default: return description;
            }
            return (description??"").TrimEnd() + "\r\n" + ComparisonQuestionText + answer;
        }
        internal static string Prefix(string text,int length){if(String.IsNullOrEmpty(text)||length<=0)return "";if(length>=text.Length)return text;if(Char.IsHighSurrogate(text[length-1]))length--;return text.Substring(0,length);}
    }
    [DataContract] internal sealed class FeedbackPayload {
        [DataMember(Name="schema")] public int Schema=1;
        [DataMember(Name="category")] public string Category;
        [DataMember(Name="description")] public string Description;
        [DataMember(Name="diagnostics")] public string Diagnostics;
        [DataMember(Name="appVersion")] public string AppVersion;
        [DataMember(Name="replyKey",EmitDefaultValue=false)] public string ReplyKey;
        [DataMember(Name="images",EmitDefaultValue=false)] public FeedbackImageDto[] Images;
        internal static string LimitDiagnostics(string diagnostics){
            string marker=AtkBatteryTray.Localization.T("feedback.diagnostics.truncated_marker","[已截断]");
            return diagnostics!=null&&diagnostics.Length>20000?FeedbackInput.Prefix(diagnostics,20000-marker.Length)+marker:diagnostics;
        }
        internal static FeedbackImageDto[] ToDtos(IList<FeedbackImageAttachment> images){
            if(images==null||images.Count==0)return null;
            if(images.Count>FeedbackImageEncoder.MaxImages)throw new ArgumentException("Too many feedback images.");
            var dtos=new FeedbackImageDto[images.Count];
            for(int i=0;i<images.Count;i++){
                if(images[i]==null)throw new ArgumentException("Invalid feedback image.");
                dtos[i]=images[i].ToDto();
            }
            return dtos;
        }
        internal static byte[] Create(string category,string description,string diagnostics,string replyKey=null){
            return Create(category,description,diagnostics,replyKey,null,false);
        }
        internal static byte[] Create(string category,string description,string diagnostics,string replyKey,IList<FeedbackImageAttachment> images){
            return Create(category,description,diagnostics,replyKey,images,false);
        }
        internal static byte[] CreateForRelay(string relayAddress,string category,string description,string diagnostics,string replyKey=null,IList<FeedbackImageAttachment> images=null){
            return Create(category,description,diagnostics,replyKey,images,!FeedbackRelay.IsShippedRelay(relayAddress));
        }
        internal static byte[] Create(string category,string description,string diagnostics,string replyKey,IList<FeedbackImageAttachment> images,bool redactSensitiveTokens){
            if(!FeedbackInput.Valid(category,description))throw new ArgumentException("Invalid feedback input.");
            if(replyKey!=null&&!FeedbackProtocol.ValidKey(replyKey))throw new ArgumentException("Invalid feedback key.");
            string safeDesc=description.Trim();
            string safeDiag=diagnostics;
            if(redactSensitiveTokens){
                safeDesc=FeedbackInput.Prefix(AdaptationEvidence.RedactSensitiveTokens(safeDesc),2000);
                if(safeDiag!=null)safeDiag=AdaptationEvidence.RedactSensitiveTokens(safeDiag);
            }
            var payload=new FeedbackPayload {Schema=replyKey==null?1:2,ReplyKey=replyKey,Category=category,Description=safeDesc,Diagnostics=LimitDiagnostics(safeDiag),AppVersion=AppRuntime.Version,Images=ToDtos(images)};
            using(var stream=new MemoryStream()){new DataContractJsonSerializer(typeof(FeedbackPayload)).WriteObject(stream,payload);return stream.ToArray();}
        }
    }
    internal interface IFeedbackTransport {UpdateResponse Post(Uri uri,byte[] body,CancellationToken token);}
    internal interface IConnectTimeoutFeedbackTransport:IFeedbackTransport {UpdateResponse Post(Uri uri,byte[] body,int connectTimeoutMilliseconds,CancellationToken token);}
    internal sealed class FeedbackNotSentException:IOException {
        internal FeedbackNotSentException(Exception error):base("Feedback request was not sent.",error){}
    }
    internal sealed class FeedbackHttp:IConnectTimeoutFeedbackTransport {
        internal static HttpWebRequest CreateRequest(Uri uri){
            FeedbackRelay.ValidateUri(uri);
            UpdateHttp.ConfigureTls();
            var request=(HttpWebRequest)WebRequest.Create(uri);
            request.Method="POST";request.ContentType="application/json";request.UserAgent="MyFinderDeviceBattery/"+AppRuntime.Version;
            request.AllowAutoRedirect=false;request.Timeout=20000;request.ReadWriteTimeout=20000;
            request.UseDefaultCredentials=false;request.Credentials=null;request.PreAuthenticate=false;request.AutomaticDecompression=DecompressionMethods.None;
            request.ServicePoint.Expect100Continue=false;return request;
        }
        public UpdateResponse Post(Uri uri,byte[] body,CancellationToken token){return Post(uri,body,0,token);}
        public UpdateResponse Post(Uri uri,byte[] body,int connectTimeoutMilliseconds,CancellationToken token){
            var request=CreateRequest(uri);
            if(uri.AbsolutePath.EndsWith("/with-images",StringComparison.Ordinal)){
                request.Timeout=45000;request.ReadWriteTimeout=45000;
            }
            request.ContentLength=body.Length;
            bool sending=false;HttpWebResponse response=null;
            CancellationTokenRegistration registration=default(CancellationTokenRegistration);
            try{
                // Keep cancellation registered through response reads, not just through GetResponse.
                registration=token.Register(request.Abort);
                token.ThrowIfCancellationRequested();
                Stream stream;
                if(connectTimeoutMilliseconds>0){
                    var asyncConnect=request.BeginGetRequestStream(null,null);
                    int signaled;
                    if(token.CanBeCanceled){
                        signaled=WaitHandle.WaitAny(new[]{asyncConnect.AsyncWaitHandle,token.WaitHandle},connectTimeoutMilliseconds);
                    }else{
                        signaled=asyncConnect.AsyncWaitHandle.WaitOne(connectTimeoutMilliseconds)?0:WaitHandle.WaitTimeout;
                    }
                    if(signaled!=0){
                        request.Abort();
                        ThreadPool.QueueUserWorkItem(delegate{
                            try{using(request.EndGetRequestStream(asyncConnect)){}}
                            catch(Exception ex){SafeDiagnostic.Transition("feedback_form","abort_stream:"+ex.GetType().Name);}
                            finally{try{asyncConnect.AsyncWaitHandle.Close();}catch(Exception ex){SafeDiagnostic.Transition("feedback_form","abort_wait:"+ex.GetType().Name);}}
                        });
                        token.ThrowIfCancellationRequested();
                        throw new WebException("Feedback relay connect timed out.",WebExceptionStatus.Timeout);
                    }
                    try{stream=request.EndGetRequestStream(asyncConnect);}
                    finally{try{asyncConnect.AsyncWaitHandle.Close();}catch(Exception ex){SafeDiagnostic.Transition("feedback_form","connect_wait:"+ex.GetType().Name);}}
                }else{
                    stream=request.GetRequestStream();
                }
                using(stream){
                    token.ThrowIfCancellationRequested();
                    sending=true;
                    stream.Write(body,0,body.Length);
                }
                token.ThrowIfCancellationRequested();
                try{response=(HttpWebResponse)request.GetResponse();}catch(WebException error){response=error.Response as HttpWebResponse;if(response==null)throw;}
                return new UpdateResponse((int)response.StatusCode,response.GetResponseStream(),response.ContentLength,null,response.Headers["Retry-After"],delegate{response.Dispose();registration.Dispose();});
            }catch(Exception error){
                if(response!=null)try{response.Dispose();}catch(Exception ex){SafeDiagnostic.Transition("feedback_form","dispose_response:"+ex.GetType().Name);}
                registration.Dispose();
                if(!sending)throw new FeedbackNotSentException(error);
                throw;
            }
        }
    }
    internal sealed class FeedbackSession {
        internal static readonly FeedbackSession Current=new FeedbackSession();
        readonly object gate=new object();readonly Func<DateTime> clock;DateTime? lastSuccess;
        internal FeedbackSession(Func<DateTime> now=null){clock=now??delegate{return DateTime.UtcNow;};}
        internal bool NeedsConfirmation {get{lock(gate){if(!lastSuccess.HasValue)return false;TimeSpan elapsed=clock()-lastSuccess.Value;return elapsed>=TimeSpan.FromSeconds(-5)&&elapsed<TimeSpan.FromMinutes(10);}}}
        internal void MarkSuccess(){lock(gate)lastSuccess=clock();}
    }
    internal enum FeedbackResultKind {Success,RateLimited,Unavailable,Browser}
    internal enum FeedbackFailure {Unspecified,Connection,Service,Disabled,ImagesUnavailable}
    internal sealed class FeedbackResult {
        internal readonly FeedbackResultKind Kind;internal readonly long Number;internal readonly string Url;
        internal readonly FeedbackFailure Failure;
        internal readonly bool ReplyAccess,Saved;
        internal FeedbackResult(FeedbackResultKind kind,long number=0,string url=null,bool replyAccess=false,bool saved=true,FeedbackFailure failure=FeedbackFailure.Unspecified){Kind=kind;Number=number;Url=url;ReplyAccess=replyAccess;Saved=saved;Failure=failure;}
    }
    [DataContract] internal sealed class FeedbackReceipt {
        [DataMember(Name="number",IsRequired=true)] public long Number {get;set;}
        [DataMember(Name="url",IsRequired=true)] public string Url {get;set;}
        [DataMember(Name="replyAccess")] public bool ReplyAccess {get;set;}
    }
    internal sealed class FeedbackClient {
        readonly string relay;readonly IFeedbackTransport http;readonly FeedbackSession session;readonly int timeoutMilliseconds;readonly FeedbackStore store;readonly Func<DateTime> clock;readonly Func<byte[],FeedbackReceipt> readReceipt;
        internal FeedbackClient(string address,IFeedbackTransport transport,FeedbackSession history,int timeout=20000,FeedbackStore records=null,Func<DateTime> now=null,Func<byte[],FeedbackReceipt> receiptReader=null){relay=address;http=transport;session=history??FeedbackSession.Current;timeoutMilliseconds=timeout;store=records??new FeedbackStore(null);clock=now??delegate{return DateTime.UtcNow;};readReceipt=receiptReader??delegate(byte[] bytes){return UpdateJson.Read<FeedbackReceipt>(bytes);};}
        internal static string IssueUrl(long number){if(number<=0||number>9007199254740991L)throw new ArgumentException("Invalid issue number.");return "https://github.com/wushuai0802/myfinder-device-battery/issues/"+number.ToString(CultureInfo.InvariantCulture);}
        internal static bool IsIssueUrl(long number,string url){return number>0&&number<=9007199254740991L&&String.Equals(url,IssueUrl(number),StringComparison.Ordinal);}
        internal FeedbackResult Submit(string category,string description,string diagnostics,CancellationToken token){
            return Submit(category,description,diagnostics,token,null);
        }
        internal FeedbackResult Submit(string category,string description,string diagnostics,CancellationToken token,IList<FeedbackImageAttachment> images){
            token.ThrowIfCancellationRequested();
            if(!FeedbackInput.Valid(category,description))return new FeedbackResult(FeedbackResultKind.Unavailable);
            if(String.IsNullOrEmpty(relay))return new FeedbackResult(FeedbackResultKind.Browser);
            bool hasImages=images!=null&&images.Count>0;
            string creation=null;bool mayHaveCreated=false;
            var failure=FeedbackFailure.Unspecified;
            try{
                string key=FeedbackProtocol.NewKey();
                creation=store.BeginCreation(category,description,key,clock());
                FeedbackRelay.Endpoint(relay);
                string subPath=hasImages?"/with-images":"";
                bool production=FeedbackRelay.IsShippedRelay(relay);
                int effectiveTimeout=hasImages&&timeoutMilliseconds==20000?45000:timeoutMilliseconds;
                using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token)){
                    timeout.CancelAfter(effectiveTimeout);
                    var cancel=timeout.Token;
                    // A legacy custom relay may explicitly reject schema 2 before creating anything.
                    int attempts=production||hasImages?1:2;
                    for(int attempt=0;attempt<attempts;attempt++){
                        var payload=FeedbackPayload.Create(category,description,diagnostics,attempt==0?key:null,images,!production);
                        cancel.ThrowIfCancellationRequested();
                        mayHaveCreated=true;
                        using(var response=FeedbackRelay.PostWithFailover(relay,subPath,hasImages,payload,http,cancel)){
                            if(response==null)return new FeedbackResult(FeedbackResultKind.Unavailable,failure:FeedbackFailure.Connection);
                            int status=response.Status;
                            if(status==400||status==413||(hasImages&&status==404)||!production&&(status==429||status==503))mayHaveCreated=false;
                            if(status>=500&&status<600)failure=FeedbackFailure.Service;
                            cancel.ThrowIfCancellationRequested();
                            if(hasImages&&status==404){
                                failure=FeedbackFailure.ImagesUnavailable;
                                return new FeedbackResult(FeedbackResultKind.Unavailable,failure:failure);
                            }
                            if(status==429||status==503){
                                // Only the relay's explicit pre-write rejection clears an uncertain creation.
                                FeedbackError error=null;
                                try{error=UpdateJson.Read<FeedbackError>(FeedbackProtocol.Read(response,16384,cancel));}
                                catch(Exception ex){SafeDiagnostic.Transition("feedback_form","read_err_body:"+ex.GetType().Name);cancel.ThrowIfCancellationRequested();}
                                if(error!=null){
                                    if(status==429&&error.Error=="rate_limited")mayHaveCreated=false;
                                    if(status==503&&error.Error=="disabled"){mayHaveCreated=false;failure=FeedbackFailure.Disabled;}
                                    if(status==503&&error.Error=="images_unavailable"){mayHaveCreated=false;failure=FeedbackFailure.ImagesUnavailable;}
                                }
                                if(status==429)return new FeedbackResult(FeedbackResultKind.RateLimited);
                            }
                            if(status==400&&!production&&!hasImages&&attempt==0){
                                var error=UpdateJson.Read<FeedbackError>(FeedbackProtocol.Read(response,16384,cancel));
                                if(error!=null&&error.Error=="invalid")continue;
                            }
                            if(status!=201)return new FeedbackResult(FeedbackResultKind.Unavailable,failure:failure);
                            var receipt=readReceipt(FeedbackProtocol.Read(response,16384,cancel));
                            if(receipt==null||!IsIssueUrl(receipt.Number,receipt.Url))return new FeedbackResult(FeedbackResultKind.Unavailable);
                            session.MarkSuccess();
                            var result=new FeedbackResult(FeedbackResultKind.Success,receipt.Number,receipt.Url,attempt==0&&receipt.ReplyAccess);
                            try{store.CompleteCreation(creation,result,clock());}
                            catch(Exception ex){SafeDiagnostic.Transition("feedback_form","complete_creation:"+ex.GetType().Name);return new FeedbackResult(FeedbackResultKind.Success,receipt.Number,receipt.Url,result.ReplyAccess,false);}
                            return result;
                        }
                    }
                }
                return new FeedbackResult(FeedbackResultKind.Unavailable,failure:failure);
            }catch(FeedbackNotSentException){
                mayHaveCreated=false;
                token.ThrowIfCancellationRequested();
                return new FeedbackResult(FeedbackResultKind.Unavailable,failure:FeedbackFailure.Connection);
            }catch(OperationCanceledException){
                token.ThrowIfCancellationRequested();
                return new FeedbackResult(FeedbackResultKind.Unavailable,failure:FeedbackFailure.Connection);
            }catch(WebException){
                token.ThrowIfCancellationRequested();
                if(failure==FeedbackFailure.Unspecified)failure=FeedbackFailure.Connection;
                return new FeedbackResult(FeedbackResultKind.Unavailable,failure:failure);
            }catch(Exception ex){
                SafeDiagnostic.Transition("feedback_form","submit_ex:"+ex.GetType().Name);
                token.ThrowIfCancellationRequested();
                return new FeedbackResult(FeedbackResultKind.Unavailable,failure:failure);
            }
            finally{if(creation!=null&&!mayHaveCreated)try{store.CancelCreation(creation);}catch(Exception ex){SafeDiagnostic.Transition("feedback_form","cancel_creation:"+ex.GetType().Name);}}
        }
    }
    internal sealed class FeedbackBrowserSubmission {
        internal readonly string Text,Url;
        readonly bool requiresAccount;
        internal FeedbackBrowserSubmission(string text,string url,bool requiresGitHubAccount=true){Text=text;Url=url;requiresAccount=requiresGitHubAccount;}
        internal string Open(Action<string> copy,Action<string> open){
            string review=requiresAccount?AtkBatteryTray.Localization.T("feedback.browser.review_github","提交前可检查内容；提交需要 GitHub 账号。"):AtkBatteryTray.Localization.T("feedback.browser.review_web","提交前可检查内容；网页端免 GitHub 账号。");bool copied=false;
            try{copy(Text);copied=true;}catch(Exception ex){SafeDiagnostic.Transition("feedback_form","copy_text:"+ex.GetType().Name);}
            try{open(Url);return (copied?AtkBatteryTray.Localization.T("feedback.browser.copied_prefix","完整报告已复制。"):AtkBatteryTray.Localization.T("feedback.browser.copy_failed_prefix","剪贴板不可用，请检查浏览器预填内容。"))+review;}
            catch(Exception ex){SafeDiagnostic.Transition("feedback_form","open_browser:"+ex.GetType().Name);return (copied?AtkBatteryTray.Localization.T("feedback.browser.open_failed_copied","无法打开浏览器，完整报告已复制。"):AtkBatteryTray.Localization.T("feedback.browser.open_failed_both","无法打开浏览器或复制报告，请稍后重试。"))+review;}
        }
    }
}

namespace AtkBatteryTray {
    internal static class FeedbackDraft {
        internal static string Category,Description,EntryCategory;
        internal static bool Diagnostics;
        internal static bool AdaptationEvidence,AdaptationEvidenceTouched;
        internal static int ComparisonChoice, ComparisonDifference;
        static List<FeedbackImageAttachment> images;
        const int MaxDraftBytes = 3 * 1024 * 1024;
        static readonly byte[] DraftDpapiEntropy = Encoding.UTF8.GetBytes("MyFinderDeviceBattery/feedback-draft-v1");
        static readonly byte[] DraftDpapiHeader = Encoding.ASCII.GetBytes("MFDRFT1\0");
        internal static Func<byte[], byte[]> DpapiProtectOverride;
        internal static Func<byte[], byte[]> DpapiUnprotectOverride;
        [DataContract]
        sealed class DiskDraft {
            [DataMember] public string Category,Description,EntryCategory;
            [DataMember] public bool Diagnostics,AdaptationEvidence,AdaptationEvidenceTouched;
            [DataMember] public int ComparisonChoice,ComparisonDifference;
            [DataMember] public List<FeedbackImageDto> Images;
        }
        internal static bool HasDpapiHeader(byte[] raw) {
            if(raw==null||raw.Length<=DraftDpapiHeader.Length)return false;
            for(int i=0;i<DraftDpapiHeader.Length;i++)if(raw[i]!=DraftDpapiHeader[i])return false;
            return true;
        }
        static bool LooksLikePlaintextJson(byte[] raw) {
            if(raw==null||raw.Length==0)return false;
            int i=0;
            if(raw.Length>=3&&raw[0]==0xEF&&raw[1]==0xBB&&raw[2]==0xBF)i=3;
            while(i<raw.Length&&(raw[i]==' '||raw[i]=='\t'||raw[i]=='\r'||raw[i]=='\n'))i++;
            return i<raw.Length&&raw[i]=='{';
        }
        static byte[] ProtectBytes(byte[] plain) {
            return DpapiProtectOverride!=null
                ?DpapiProtectOverride(plain)
                :ProtectedData.Protect(plain,DraftDpapiEntropy,DataProtectionScope.CurrentUser);
        }
        static byte[] UnprotectBytes(byte[] cipher) {
            return DpapiUnprotectOverride!=null
                ?DpapiUnprotectOverride(cipher)
                :ProtectedData.Unprotect(cipher,DraftDpapiEntropy,DataProtectionScope.CurrentUser);
        }
        internal static string DraftPath {
            get {
                return Path.Combine(DeviceSettings.DataDirectory,"feedback-draft.json");
            }
        }
        static bool IsReparseOrDirectory(string path) {
            if(String.IsNullOrWhiteSpace(path))return true;
            if(ReadingCache.HasReparsePointInPath(path))return true;
            try {
                FileAttributes attrs=File.GetAttributes(path);
                return (attrs&FileAttributes.Directory)!=0
                    ||((attrs&FileAttributes.ReparsePoint)!=0&&!AtkBattery.AdaptationEvidence.IsCloudPlaceholderReparsePoint(path));
            } catch(FileNotFoundException) {
                return false;
            } catch(DirectoryNotFoundException) {
                return false;
            }
        }
        internal static void LoadFromDisk() {
            // Do not overwrite a draft still being edited by another in-process window.
            if(Category!=null)return;
            var restored=new List<FeedbackImageAttachment>();
            try {
                string path=DraftPath;
                if(String.IsNullOrWhiteSpace(path))return;
                string fullPath=Path.GetFullPath(path);
                if(IsReparseOrDirectory(fullPath))throw new InvalidDataException("draft_reparse");
                if(!File.Exists(fullPath))return;
                byte[] raw;
                using(var stream=new FileStream(fullPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                using(var buffer=new MemoryStream()) {
                    if(stream.Length<=0||stream.Length>MaxDraftBytes)throw new InvalidDataException("draft_size");
                    byte[] chunk=new byte[4096];
                    int read;
                    while((read=stream.Read(chunk,0,chunk.Length))>0) {
                        if(buffer.Length+read>MaxDraftBytes)throw new InvalidDataException("draft_size");
                        buffer.Write(chunk,0,read);
                    }
                    if(IsReparseOrDirectory(fullPath))throw new InvalidDataException("draft_reparse");
                    raw=buffer.ToArray();
                }
                byte[] jsonBytes;
                if(HasDpapiHeader(raw)) {
                    byte[] cipher=new byte[raw.Length-DraftDpapiHeader.Length];
                    Buffer.BlockCopy(raw,DraftDpapiHeader.Length,cipher,0,cipher.Length);
                    jsonBytes=UnprotectBytes(cipher);
                    if(jsonBytes==null||jsonBytes.Length==0||jsonBytes.Length>MaxDraftBytes)throw new InvalidDataException("draft_decrypt");
                } else if(LooksLikePlaintextJson(raw)) {
                    // Backward compatibility: load legacy plaintext JSON draft; next Persist() upgrades it to DPAPI ciphertext.
                    jsonBytes=raw;
                } else {
                    throw new InvalidDataException("draft_format");
                }
                using(var payloadStream=new MemoryStream(jsonBytes,false)) {
                    var value=(DiskDraft)new DataContractJsonSerializer(typeof(DiskDraft)).ReadObject(payloadStream);
                    if(value==null||value.Category==null||(value.Description!=null&&value.Description.Length>8000))throw new InvalidDataException("draft_content");
                    if(value.Images!=null) {
                        if(value.Images.Count>FeedbackImageEncoder.MaxImages)throw new InvalidDataException("draft_images");
                        foreach(var image in value.Images) {
                            if(image==null||image.Data==null||image.Data.Length>700000||(image.Mime!="image/png"&&image.Mime!="image/jpeg"))throw new InvalidDataException("draft_image");
                            byte[] bytes=Convert.FromBase64String(image.Data);
                            if(bytes.Length>FeedbackImageEncoder.MaxEncodedBytes)throw new InvalidDataException("draft_image_size");
                            using(var ms=new MemoryStream(bytes))using(var decoded=Image.FromStream(ms)) {
                                if(decoded.Width<=0||decoded.Height<=0||decoded.Width>FeedbackImageEncoder.MaxLongEdge||decoded.Height>FeedbackImageEncoder.MaxLongEdge)throw new InvalidDataException("draft_dimensions");
                                var thumb=new Bitmap(decoded,new Size(Math.Max(1,Math.Min(160,decoded.Width)),Math.Max(1,Math.Min(120,decoded.Height))));
                                try {
                                    restored.Add(new FeedbackImageAttachment(image.Mime,image.Data,bytes.Length,decoded.Width,decoded.Height,Localization.T("feedback.image.draft_name","草稿图片"),thumb));
                                    thumb=null;
                                } finally {
                                    if(thumb!=null)thumb.Dispose();
                                }
                            }
                        }
                    }
                    Category=value.Category;Description=value.Description;EntryCategory=value.EntryCategory;Diagnostics=value.Diagnostics;
                    AdaptationEvidence=value.AdaptationEvidence;AdaptationEvidenceTouched=value.AdaptationEvidenceTouched;
                    ComparisonChoice=Math.Max(0,Math.Min(3,value.ComparisonChoice));ComparisonDifference=Math.Max(0,Math.Min(100,value.ComparisonDifference));
                    ReplaceImages(restored);
                }
            } catch(Exception ex) { SafeDiagnostic.Transition("feedback_draft","load:"+ex.GetType().Name); }
            finally { foreach(var image in restored)image.Dispose(); }
        }
        static void Persist() {
            string temp=null;
            try {
                var value=new DiskDraft {Category=Category,Description=Description,EntryCategory=EntryCategory,Diagnostics=Diagnostics,
                    AdaptationEvidence=AdaptationEvidence,AdaptationEvidenceTouched=AdaptationEvidenceTouched,ComparisonChoice=ComparisonChoice,ComparisonDifference=ComparisonDifference,
                    Images=new List<FeedbackImageDto>()};
                if(images!=null)foreach(var image in images)value.Images.Add(image.ToDto());
                byte[] plain;
                using(var ms=new MemoryStream()) {
                    new DataContractJsonSerializer(typeof(DiskDraft)).WriteObject(ms,value);
                    if(ms.Length>MaxDraftBytes)throw new InvalidDataException("draft_size");
                    plain=ms.ToArray();
                }
                byte[] cipher;
                try {
                    cipher=ProtectBytes(plain);
                } catch(Exception ex) {
                    // Fail closed: never fall back to writing plaintext draft or image base64 to disk.
                    SafeDiagnostic.Transition("feedback_draft","protect:"+ex.GetType().Name);
                    return;
                }
                if(cipher==null||cipher.Length==0||DraftDpapiHeader.Length+cipher.Length>MaxDraftBytes)throw new InvalidDataException("draft_size");
                byte[] payload=new byte[DraftDpapiHeader.Length+cipher.Length];
                Buffer.BlockCopy(DraftDpapiHeader,0,payload,0,DraftDpapiHeader.Length);
                Buffer.BlockCopy(cipher,0,payload,DraftDpapiHeader.Length,cipher.Length);
                string path=DraftPath;
                if(String.IsNullOrWhiteSpace(path))return;
                string fullPath=Path.GetFullPath(path);
                string dir=Path.GetDirectoryName(fullPath);
                if(String.IsNullOrEmpty(dir)||ReadingCache.HasReparsePointInPath(fullPath))throw new InvalidDataException("draft_reparse");
                Directory.CreateDirectory(dir);
                if(IsReparseOrDirectory(fullPath))throw new InvalidDataException("draft_reparse");
                temp=fullPath+"."+Guid.NewGuid().ToString("N")+".tmp";
                // FileMode.CreateNew fails through an NTFS directory junction on Windows (reports "already exists"
                // for a fresh GUID name); Create is safe here because the temp name is unique and checked afterwards.
                using(var fs=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None)) {
                    fs.Write(payload,0,payload.Length);
                    fs.Flush(true);
                }
                if(IsReparseOrDirectory(fullPath)||IsReparseOrDirectory(temp))throw new InvalidDataException("draft_reparse");
                AtomicText.ReplaceFile(temp,fullPath);
            } catch(Exception ex) { SafeDiagnostic.Transition("feedback_draft","save:"+ex.GetType().Name); }
            finally {
                if(!String.IsNullOrEmpty(temp)) {
                    try {
                        if(!IsReparseOrDirectory(temp)&&File.Exists(temp))File.Delete(temp);
                    } catch(IOException ex) {
                        SafeDiagnostic.Transition("feedback_draft","temp_cleanup:"+ex.GetType().Name);
                    } catch(UnauthorizedAccessException ex) {
                        SafeDiagnostic.Transition("feedback_draft","temp_cleanup:"+ex.GetType().Name);
                    }
                }
            }
        }
        internal static List<FeedbackImageAttachment> CloneImages(){
            var copy=new List<FeedbackImageAttachment>();
            try{
                if(images!=null)for(int i=0;i<images.Count;i++)copy.Add(images[i].Clone());
                return copy;
            }catch{
                for(int i=0;i<copy.Count;i++)copy[i].Dispose();
                throw;
            }
        }
        internal static bool HasImages {get{return images!=null&&images.Count>0;}}
        static void ReplaceImages(IList<FeedbackImageAttachment> next){
            if(images!=null){for(int i=0;i<images.Count;i++)images[i].Dispose();images=null;}
            if(next!=null&&next.Count>0){
                var list=new List<FeedbackImageAttachment>(next.Count);
                try{
                    for(int i=0;i<next.Count;i++)if(next[i]!=null)list.Add(next[i].Clone());
                    images=list;
                }catch{
                    for(int i=0;i<list.Count;i++)list[i].Dispose();
                    throw;
                }
            }
        }
        internal static void Clear(){
            Category=null;Description=null;EntryCategory=null;Diagnostics=true;AdaptationEvidence=false;AdaptationEvidenceTouched=false;ComparisonChoice=0;ComparisonDifference=0;ReplaceImages(null);
            try{
                string path=DraftPath;
                if(String.IsNullOrWhiteSpace(path))return;
                string fullPath=Path.GetFullPath(path);
                if(!IsReparseOrDirectory(fullPath)&&File.Exists(fullPath))File.Delete(fullPath);
            }catch(Exception ex){SafeDiagnostic.Transition("feedback_draft","clear:"+ex.GetType().Name);}
        }
        internal static void SaveIfChanged(string category,string description,bool diagnostics,string initialCategory,int comparisonChoice=0,int comparisonDifference=0,IList<FeedbackImageAttachment> attachedImages=null,bool adaptationEvidence=false,bool adaptationEvidenceTouched=false){
            bool hasImages=attachedImages!=null&&attachedImages.Count>0;
            bool defaultAdapt=initialCategory=="device"&&diagnostics;
            bool adaptChanged=adaptationEvidenceTouched&&adaptationEvidence!=defaultAdapt;
            if(category==initialCategory&&String.IsNullOrEmpty(description)&&diagnostics&&!adaptChanged&&comparisonChoice==0&&!hasImages){Clear();return;}
            Category=category;Description=description;Diagnostics=diagnostics;EntryCategory=initialCategory;
            AdaptationEvidence=adaptationEvidence;AdaptationEvidenceTouched=adaptationEvidenceTouched;
            ComparisonChoice=comparisonChoice;ComparisonDifference=comparisonDifference;
            ReplaceImages(attachedImages);Persist();
        }
    }

    internal enum FeedbackPrecheckKind {OutdatedVersion,DeviceStatus,DriverConflict}
    internal sealed class FeedbackPrecheckFinding {
        internal readonly FeedbackPrecheckKind Kind;
        internal readonly string Message;
        internal FeedbackPrecheckFinding(FeedbackPrecheckKind kind,string message){Kind=kind;Message=message;}
    }
    internal static class FeedbackPrecheck {
        static readonly Regex VidPidRegex=new Regex(@"\b([0-9A-Fa-f]{4}):([0-9A-Fa-f]{4})\b",RegexOptions.CultureInvariant);
        static readonly string[][] KnownDriverKeywords={
            new[]{"razer","Razer Synapse"},
            new[]{"synapse","Razer Synapse"},
            new[]{"logitech","Logitech G HUB"},
            new[]{"g hub","Logitech G HUB"},
            new[]{"ghub","Logitech G HUB"},
            new[]{"hyperx","HyperX NGENUITY"},
            new[]{"ngenuity","HyperX NGENUITY"},
            new[]{"steelseries","SteelSeries GG"},
            new[]{"corsair","Corsair iCUE"},
            new[]{"icue","Corsair iCUE"},
            new[]{"armoury","ASUS Armoury Crate"},
            new[]{"rog","ASUS Armoury Crate"}
        };
        static string ResolveAppRoot(string explicitRoot){
            if(!String.IsNullOrWhiteSpace(explicitRoot))return Path.GetFullPath(explicitRoot);
            try{
                string baseDir=AppDomain.CurrentDomain.BaseDirectory;
                string parent=Path.GetDirectoryName(baseDir.TrimEnd('\\','/'));
                if(!String.IsNullOrEmpty(parent)&&File.Exists(Path.Combine(parent,@"engine\compatibility.json")))return parent;
                if(File.Exists(Path.Combine(baseDir,@"engine\compatibility.json")))return baseDir;
                string cwd=Environment.CurrentDirectory;
                if(!String.IsNullOrEmpty(cwd)&&File.Exists(Path.Combine(cwd,@"engine\compatibility.json")))return cwd;
            }catch(Exception ex){
                SafeDiagnostic.Transition("feedback_precheck","root_resolve:"+ex.GetType().Name);
            }
            return null;
        }
        static HashSet<string> CollectVidPids(FeedbackReport report,string description){
            var set=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if(report!=null&&report.UnadaptedVidPids!=null){
                for(int i=0;i<report.UnadaptedVidPids.Count;i++){
                    string item=(report.UnadaptedVidPids[i]??"").Trim();
                    if(VidPidRegex.IsMatch(item))set.Add(item.ToUpperInvariant());
                }
            }
            string[] sources={report!=null?report.FullText:null,description};
            for(int s=0;s<sources.Length;s++){
                string text=sources[s];
                if(String.IsNullOrEmpty(text))continue;
                foreach(Match m in VidPidRegex.Matches(text)){
                    set.Add((m.Groups[1].Value+":"+m.Groups[2].Value).ToUpperInvariant());
                    if(set.Count>=12)break;
                }
            }
            return set;
        }
        static void CheckOutdatedVersion(string currentVersion,string dataDirectory,List<FeedbackPrecheckFinding> findings){
            if(String.IsNullOrWhiteSpace(currentVersion)||String.IsNullOrWhiteSpace(dataDirectory))return;
            UpdateVersion currentParsed;
            if(!UpdateVersion.TryParse(currentVersion.Trim(),out currentParsed))return;
            try{
                string statePath=Path.Combine(dataDirectory,"update-state.json");
                if(!File.Exists(statePath))return;
                UpdatePaths.NoLinks(statePath);
                var state=UpdateJson.ReadFile<UpdateState>(statePath,65536);
                if(state==null||state.AvailableRelease==null||String.IsNullOrWhiteSpace(state.AvailableRelease.Version))return;
                UpdateVersion latestParsed;
                if(!UpdateVersion.TryParse(state.AvailableRelease.Version.Trim(),out latestParsed))return;
                if(latestParsed.CompareTo(currentParsed)>0){
                    findings.Add(new FeedbackPrecheckFinding(
                        FeedbackPrecheckKind.OutdatedVersion,
                        Localization.Format("feedback.precheck.outdated","当前版本 {0} 已有更新版本 {1}，部分问题可能已在新版修复，建议先升级体验。",currentParsed.ToString(),latestParsed.ToString())));
                }
            }catch(Exception ex){
                SafeDiagnostic.Transition("feedback_precheck","version_check:"+ex.GetType().Name);
            }
        }
        [DataContract] sealed class PrecheckDeviceStatusEntry {
            [DataMember(Name="status")] public string Status {get;set;}
            [DataMember(Name="version")] public string Version {get;set;}
            [DataMember(Name="note")] public string Note {get;set;}
        }
        [DataContract] sealed class PrecheckDeviceStatusFile {
            [DataMember(Name="devices")] public Dictionary<string,PrecheckDeviceStatusEntry> Devices {get;set;}
        }
        static void CheckDeviceStatus(string root,HashSet<string> vidPids,List<FeedbackPrecheckFinding> findings){
            if(String.IsNullOrEmpty(root)||vidPids.Count==0)return;
            try{
                string statusPath=Path.Combine(root,@".github\triage\device-status.json");
                if(!File.Exists(statusPath))return;
                UpdatePaths.NoLinks(statusPath);
                var doc=UpdateJson.Read<PrecheckDeviceStatusFile>(UpdateJson.ReadBytes(statusPath,1048576),true);
                if(doc==null||doc.Devices==null)return;
                var lookup=new Dictionary<string,PrecheckDeviceStatusEntry>(doc.Devices,StringComparer.OrdinalIgnoreCase);
                foreach(string vidPid in vidPids){
                    PrecheckDeviceStatusEntry entry;
                    if(!lookup.TryGetValue(vidPid,out entry)||entry==null)continue;
                    string status=String.IsNullOrWhiteSpace(entry.Status)?"known":entry.Status.Trim();
                    string ver=(entry.Version??"").Trim();
                    string note=(entry.Note??"").Trim();
                    string tag=String.IsNullOrWhiteSpace(ver)?status:(status+" "+ver);
                    findings.Add(new FeedbackPrecheckFinding(
                        FeedbackPrecheckKind.DeviceStatus,
                        Localization.Format("feedback.precheck.device_status","设备 {0}（{1}）：{2}",vidPid,tag,UpdateDialog.SafeTruncate(note,140))));
                    if(findings.Count>=4)return;
                }
            }catch(Exception ex){
                SafeDiagnostic.Transition("feedback_precheck","device_status:"+ex.GetType().Name);
            }
        }
        static void CheckCompatibilityHints(string root,HashSet<string> vidPids,string combinedText,List<FeedbackPrecheckFinding> findings){
            if(String.IsNullOrEmpty(combinedText)&&vidPids.Count==0)return;
            var matchedDrivers=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if(!String.IsNullOrEmpty(combinedText)){
                for(int i=0;i<KnownDriverKeywords.Length;i++){
                    if(combinedText.IndexOf(KnownDriverKeywords[i][0],StringComparison.OrdinalIgnoreCase)>=0){
                        matchedDrivers.Add(KnownDriverKeywords[i][1]);
                    }
                }
            }
            if(!String.IsNullOrEmpty(root)&&vidPids.Count>0){
                try{
                    string compatPath=Path.Combine(root,@"engine\compatibility.json");
                    if(File.Exists(compatPath)){
                        UpdatePaths.NoLinks(compatPath);
                        string raw=Encoding.UTF8.GetString(UpdateJson.ReadBytes(compatPath,2097152));
                        foreach(string vidPid in vidPids){
                            int idx=raw.IndexOf(vidPid,StringComparison.OrdinalIgnoreCase);
                            if(idx<0)continue;
                            int windowStart=Math.Max(0,idx-260);
                            int windowLen=Math.Min(raw.Length-windowStart,640);
                            string slice=raw.Substring(windowStart,windowLen);
                            if(slice.IndexOf("driverCoexistence",StringComparison.OrdinalIgnoreCase)>=0
                                ||slice.IndexOf("独占",StringComparison.OrdinalIgnoreCase)>=0
                                ||slice.IndexOf("驱动",StringComparison.OrdinalIgnoreCase)>=0){
                                matchedDrivers.Add(vidPid);
                            }
                        }
                    }
                }catch(Exception ex){
                    SafeDiagnostic.Transition("feedback_precheck","compat_check:"+ex.GetType().Name);
                }
            }
            foreach(string driver in matchedDrivers){
                findings.Add(new FeedbackPrecheckFinding(
                    FeedbackPrecheckKind.DriverConflict,
                    Localization.Format("feedback.precheck.driver_hint","已知兼容提示（{0}）：若同时运行厂商驱动软件可能独占 HID 接口，建议先退出厂商驱动后刷新重试。",driver)));
                if(findings.Count>=4)return;
            }
        }
        internal static FeedbackPrecheckFinding[] Evaluate(string currentVersion,string dataDirectory,string appRoot,FeedbackReport report,string userDescription){
            var findings=new List<FeedbackPrecheckFinding>();
            CheckOutdatedVersion(currentVersion,dataDirectory,findings);
            string resolvedRoot=ResolveAppRoot(appRoot);
            var vidPids=CollectVidPids(report,userDescription);
            CheckDeviceStatus(resolvedRoot,vidPids,findings);
            string combined=(report!=null?report.FullText:"")+"\n"+(userDescription??"");
            CheckCompatibilityHints(resolvedRoot,vidPids,combined,findings);
            return findings.ToArray();
        }
    }

    internal sealed class FeedbackForm:ThemedDialog {
        readonly FeedbackReport report;readonly FeedbackClient client;readonly FeedbackSession session;readonly string relay;readonly FeedbackReplies replies;
        readonly Action<string> copy,open;readonly Func<string,bool> confirm;
        readonly Func<int,IList<string>,string> adaptationCollector;
        readonly Action<long> openHistory;long? requestedHistory;
        readonly ThemedSegments categories,comparison;
        readonly TextBox description=new TextBox();readonly CheckBox diagnostics,adaptationEvidence;readonly LinkLabel preview=new ThemedLinkLabel(),previewAdaptation=new ThemedLinkLabel();
        readonly FeedbackImageStrip imageStrip;
        readonly System.Windows.Forms.Timer draftTimer=new System.Windows.Forms.Timer {Interval=400};
        bool draftReady,draftTimerDisposed;
        string draftInitialCategory;
        readonly TextBox difference = new TextBox { Name="BatteryComparisonDifference", AccessibleName=Localization.T("feedback.comparison.diff_label","相差百分比"), MaxLength=3, TextAlign=HorizontalAlignment.Right };
        readonly Label remaining=new Label(),status=new Label(),precheckTitle=new Label(),precheckBody=new Label();
        readonly Font precheckTitleFont;
        readonly ThemedSection precheckCard;
        readonly ThemedButton submit,cancel,fallback,copyReport,view,mine,dismissPrecheck;
        readonly FeedbackActionBar actionBar;
        readonly string precheckDataDirectory,precheckAppRoot,precheckVersion,defaultSubmitText;
        bool precheckDismissed,hasPrecheckFindings;
        readonly object pendingGate=new object();
        CancellationTokenSource pending;FeedbackResult receipt;bool busy,inputError,adaptationUserToggled,suppressAdaptationToggle,adaptationCollected;
        string cachedAdaptationJson;
        internal string SelectedCategory {get{return categories.SelectedValue??"other";}}
        internal bool PrecheckVisible {get{return precheckCard!=null&&precheckCard.Visible;}}
        internal FeedbackForm(FeedbackReport snapshot,bool deviceMissing,bool dark,Action<string> copyText=null,Action<string> openLink=null,string address=null,IFeedbackTransport transport=null,FeedbackSession history=null,Func<string,bool> confirmation=null,FeedbackReplies feedbackReplies=null,Action<long> openMyFeedback=null,Func<int,IList<string>,string> collectAdaptationEvidence=null,string initialDescription=null,string precheckDataDir=null,string precheckRootDir=null,string precheckVersionOverride=null):base(dark){
            report=snapshot;relay=address??FeedbackRelay.Url;session=history??FeedbackSession.Current;openHistory=openMyFeedback;
            precheckDataDirectory=precheckDataDir??DeviceSettings.DataDirectory;
            precheckAppRoot=precheckRootDir;
            precheckVersion=precheckVersionOverride??AppRuntime.Version;
            adaptationCollector=collectAdaptationEvidence??AdaptationEvidence.CollectCompactForReport;
            copy=copyText??Clipboard.SetText;open=openLink??delegate(string url){using(Process.Start(new ProcessStartInfo(url) {UseShellExecute=true})){}};
            confirm=confirmation??delegate(string question){return ThemedMessage.Show(this,Localization.T("feedback.form.title","反馈问题"),question,MessageBoxButtons.YesNo,MessageBoxDefaultButton.Button2)==DialogResult.Yes;};
            replies=feedbackReplies??new FeedbackReplies(new FeedbackStore(null),transport??new FeedbackHttp(),relay);
            client=new FeedbackClient(relay,transport??new FeedbackHttp(),session,20000,replies.Store);
            FeedbackDraft.LoadFromDisk();
            Text=Localization.T("feedback.form.title","反馈问题");ShowInTaskbar=true;StartPosition=FormStartPosition.CenterParent;FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;MinimizeBox=false;
            ClientSize=new Size(540,656);AllowDrop=true;categories=new ThemedSegments(Theme) {Name="Categories",AccessibleName=Localization.T("feedback.form.type","类型")};diagnostics=new ThemedSwitch(Theme);adaptationEvidence=new ThemedSwitch(Theme);
            imageStrip=new FeedbackImageStrip(Theme);
            submit=new ThemedButton(Theme,ThemedButtonKind.Primary);cancel=new ThemedButton(Theme);fallback=new ThemedButton(Theme);copyReport=new ThemedButton(Theme);view=new ThemedButton(Theme,ThemedButtonKind.Text);
            mine=new ThemedButton(Theme,ThemedButtonKind.Text) {Name="MyFeedback",Text=replies.Store.MenuText,AutoSize=true,Enabled=openMyFeedback!=null};
            mine.Click+=delegate{
                if(busy||openHistory==null)return;
                requestedHistory=receipt==null?0:receipt.Number;
                bool modal=Modal;Close();
                if(!modal)OpenRequestedHistory();
            };
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=6,Margin=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for(int i=0;i<6;i++)layout.RowStyles.Add(new RowStyle(i==1?SizeType.Percent:SizeType.AutoSize,i==1?100:0));
            var typeCard=new ThemedSection(Theme) {Name="FeedbackTypeCard",Dock=DockStyle.Fill,Height=54};
            var typeTitle=Caption(Localization.T("feedback.form.type","类型"),false,false,true);typeTitle.Dock=DockStyle.Top;
            categories.Dock=DockStyle.Bottom;categories.Margin=Padding.Empty;
            for(int i=0;i<4;i++){
                string category=FeedbackInput.CategoryAt(i);categories.AddOption("Category-"+category,FeedbackInput.CategoryLabel(category),category);
                if(category==FeedbackInput.DefaultCategory(deviceMissing))categories.SelectedIndex=i;
            }
            comparison=new ThemedSegments(Theme) {
                Name="BatteryComparison",AccessibleName=FeedbackInput.ComparisonQuestionText,
                Anchor=AnchorStyles.Left|AnchorStyles.Right,Margin=Padding.Empty
            };
            comparison.AddOption("Comparison-Unanswered",Localization.T("feedback.comparison.unanswered","不填"),"unanswered");
            comparison.AddOption("Comparison-Agreement",Localization.T("feedback.comparison.agree","一致"),"agreement");
            comparison.AddOption("Comparison-Difference",Localization.T("feedback.comparison.diff","有差异"),"difference");
            comparison.AddOption("Comparison-Unavailable",Localization.T("feedback.comparison.unavailable","官方读不到"),"unavailable");
            bool hasInitialDescription=!String.IsNullOrWhiteSpace(initialDescription);
            bool restoreDraft=!hasInitialDescription&&(FeedbackDraft.Description!=null||FeedbackDraft.HasImages)&&FeedbackDraft.EntryCategory==FeedbackInput.DefaultCategory(deviceMissing);
            if(restoreDraft){
                for(int i=0;i<categories.OptionCount;i++)if(FeedbackInput.CategoryAt(i)==FeedbackDraft.Category){categories.SelectedIndex=i;break;}
            }
            Action sizeTypeCard=delegate{typeCard.Height=typeCard.Padding.Vertical+typeTitle.PreferredHeight+4+categories.Height;};
            categories.SizeChanged+=delegate{sizeTypeCard();};typeTitle.SizeChanged+=delegate{sizeTypeCard();};
            typeCard.Controls.Add(categories);typeCard.Controls.Add(typeTitle);layout.Controls.Add(typeCard,0,0);
            sizeTypeCard();
            var descriptionCard=new ThemedSection(Theme) {Name="FeedbackDescriptionCard",Dock=DockStyle.Fill};
            var descriptionLayout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=6,Margin=Padding.Empty};descriptionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for(int i=0;i<6;i++)descriptionLayout.RowStyles.Add(new RowStyle(i==2?SizeType.Percent:SizeType.AutoSize,i==2?100:0));
            descriptionLayout.Controls.Add(Caption(Localization.T("feedback.form.description","描述"),false,false,true),0,0);
            var hint=Caption(Localization.T("feedback.form.description_hint","发生了什么？用的是什么设备、怎么连接的？"),false,true);descriptionLayout.Controls.Add(hint,0,1);
            description.Name="Description";description.AccessibleName=Localization.T("feedback.form.description","描述");description.Multiline=true;description.AcceptsReturn=true;description.Dock=DockStyle.Fill;
            description.TextChanged+=delegate{InputChanged();};descriptionLayout.Controls.Add(new ThemedTextBox(Theme,description) {Dock=DockStyle.Fill,Margin=new Padding(0,5,0,4)},0,2);
            remaining.Name="FeedbackRemaining";remaining.AutoSize=true;remaining.Font=hint.Font;remaining.BackColor=Theme.Card;remaining.ForeColor=Theme.Muted;remaining.Margin=Padding.Empty;descriptionLayout.Controls.Add(remaining,0,3);
            descriptionCard.Controls.Add(descriptionLayout);layout.Controls.Add(descriptionCard,0,1);
            var diagnosticCard=new ThemedSection(Theme) {Name="FeedbackDiagnosticsCard",Dock=DockStyle.Fill,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink};
            var diagnosticRows=new TableLayoutPanel {Dock=DockStyle.Top,AutoSize=true,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
            diagnosticRows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            diagnosticRows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            diagnosticRows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var diagnosticRow=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Top,Margin=Padding.Empty,WrapContents=true};
            diagnostics.Name="IncludeDiagnostics";diagnostics.Text=Localization.T("feedback.form.include_diagnostics","附带诊断信息（推荐）");diagnostics.AccessibleName=diagnostics.Text;diagnostics.Checked=true;diagnostics.Margin=new Padding(0,0,12,0);
            if(hasInitialDescription){
                string prefill=FeedbackInput.Prefix(initialDescription,2000);
                description.Text=prefill;
                description.SelectionStart=description.Text.Length;
                description.SelectionLength=0;
            }else if(restoreDraft){description.Text=FeedbackDraft.Description??"";diagnostics.Checked=FeedbackDraft.Diagnostics;}
            preview.Name="ViewDiagnostics";preview.Text=Localization.T("feedback.form.view_diagnostics","查看内容");preview.AutoSize=true;preview.BackColor=Theme.Card;preview.LinkColor=Theme.Accent;preview.ActiveLinkColor=preview.LinkColor;preview.VisitedLinkColor=preview.LinkColor;preview.DisabledLinkColor=Theme.Muted;preview.Margin=new Padding(0,4,0,3);preview.LinkClicked+=delegate{ShowDiagnostics();};
            diagnosticRow.Controls.Add(diagnostics);diagnosticRow.Controls.Add(preview);
            var adaptationRow=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Top,Margin=new Padding(0,4,0,0),WrapContents=true};
            adaptationEvidence.Name="IncludeAdaptationEvidence";adaptationEvidence.Text=Localization.T("feedback.form.include_adaptation","附带外设适配资料（已脱敏，不含序列号）");adaptationEvidence.AccessibleName=adaptationEvidence.Text;adaptationEvidence.Margin=new Padding(0,0,12,0);
            suppressAdaptationToggle=true;
            if(restoreDraft&&FeedbackDraft.AdaptationEvidenceTouched){
                adaptationEvidence.Checked=FeedbackDraft.AdaptationEvidence;
                adaptationUserToggled=true;
            }else{
                adaptationEvidence.Checked=diagnostics.Checked;
            }
            suppressAdaptationToggle=false;
            adaptationEvidence.CheckedChanged+=delegate{if(!suppressAdaptationToggle)adaptationUserToggled=true;};
            diagnostics.CheckedChanged+=delegate{
                if(!diagnostics.Checked&&adaptationEvidence.Checked){
                    suppressAdaptationToggle=true;
                    try{adaptationEvidence.Checked=false;}finally{suppressAdaptationToggle=false;}
                }else if(diagnostics.Checked&&!adaptationUserToggled){
                    suppressAdaptationToggle=true;
                    try{adaptationEvidence.Checked=true;}finally{suppressAdaptationToggle=false;}
                }
            };
            categories.SelectedIndexChanged+=delegate{
                if(!adaptationUserToggled&&diagnostics.Checked&&!adaptationEvidence.Checked){
                    suppressAdaptationToggle=true;
                    try{adaptationEvidence.Checked=true;}finally{suppressAdaptationToggle=false;}
                }
            };
            previewAdaptation.Name="ViewAdaptationEvidence";previewAdaptation.Text=Localization.T("feedback.form.view_adaptation","查看/重检");previewAdaptation.AutoSize=true;previewAdaptation.BackColor=Theme.Card;previewAdaptation.LinkColor=Theme.Accent;previewAdaptation.ActiveLinkColor=previewAdaptation.LinkColor;previewAdaptation.VisitedLinkColor=previewAdaptation.LinkColor;previewAdaptation.DisabledLinkColor=Theme.Muted;previewAdaptation.Margin=new Padding(0,4,0,3);previewAdaptation.LinkClicked+=delegate{ShowAdaptationEvidence();};
            adaptationRow.Controls.Add(adaptationEvidence);adaptationRow.Controls.Add(previewAdaptation);
            diagnosticRows.Controls.Add(diagnosticRow,0,0);diagnosticRows.Controls.Add(adaptationRow,0,1);
            diagnosticCard.Controls.Add(diagnosticRows);layout.Controls.Add(diagnosticCard,0,2);
            imageStrip.Font=hint.Font;
            if(restoreDraft&&FeedbackDraft.HasImages){
                var restored=FeedbackDraft.CloneImages();
                try{imageStrip.SetAttachments(restored);}finally{for(int i=0;i<restored.Count;i++)restored[i].Dispose();}
            }
            var imagesCard=new FeedbackImageSection(Theme,imageStrip) {Name="FeedbackImagesCard",Dock=DockStyle.Fill};
            layout.Controls.Add(imagesCard,0,3);
            imageStrip.ImagesChanged+=delegate{LayoutFooter();};
            imageStrip.StatusMessage+=delegate(string message){if(!busy)SetStatus(message);};
            DragEnter+=delegate(object s,DragEventArgs e){
                if(!busy&&receipt==null&&e.Data!=null&&e.Data.GetDataPresent(DataFormats.FileDrop))e.Effect=DragDropEffects.Copy;
                else e.Effect=DragDropEffects.None;
            };
            DragDrop+=delegate(object s,DragEventArgs e){
                if(busy||receipt!=null||e.Data==null||!e.Data.GetDataPresent(DataFormats.FileDrop))return;
                var files=e.Data.GetData(DataFormats.FileDrop) as string[];
                string err;
                imageStrip.TryAddFiles(files,out err);
            };
            var comparisonPanel=new TableLayoutPanel {Name="FeedbackComparison",Dock=DockStyle.Fill,AutoSize=true,RowCount=2,ColumnCount=1,Margin=new Padding(0,10,0,0)};
            comparisonPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            comparisonPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            comparisonPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var comparisonCaption=Caption(FeedbackInput.ComparisonQuestionText+Localization.T("feedback.comparison.optional_suffix","（可选）"),false,true);
            comparisonCaption.Dock=DockStyle.Fill;
            comparison.SelectedIndex=restoreDraft?FeedbackDraft.ComparisonChoice:0;
            if(restoreDraft&&FeedbackDraft.ComparisonDifference>0)
                difference.Text=FeedbackDraft.ComparisonDifference.ToString(CultureInfo.InvariantCulture);
            difference.Dock=DockStyle.Fill;
            var differenceBox=new ThemedTextBox(Theme,difference) {Width=60,Height=difference.PreferredHeight+20,Margin=new Padding(4,0,0,0)};
            var percentLabel=Caption("%",false,true);
            percentLabel.Margin=new Padding(2,Math.Max(0,(differenceBox.Height-percentLabel.PreferredHeight)/2),0,0);
            var comparisonRow=new TableLayoutPanel {
                AutoSize=true,Dock=DockStyle.Fill,Margin=Padding.Empty,RowCount=1,ColumnCount=2
            };
            comparisonRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            comparisonRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            comparisonRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var percentageRow=new FlowLayoutPanel {
                AutoSize=true,Anchor=AnchorStyles.Left,Margin=Padding.Empty,WrapContents=false
            };
            percentageRow.Controls.Add(differenceBox);
            percentageRow.Controls.Add(percentLabel);
            comparisonRow.Controls.Add(comparison,0,0);
            comparisonRow.Controls.Add(percentageRow,1,0);
            Action showDifference=delegate {
                percentageRow.Visible=comparison.SelectedIndex==2;
            };
            showDifference();
            comparison.SelectedIndexChanged+=delegate{showDifference();InputChanged();};
            difference.TextChanged+=delegate{InputChanged();};
            comparisonPanel.Controls.Add(comparisonCaption,0,0);
            comparisonPanel.Controls.Add(comparisonRow,0,1);
            descriptionLayout.Controls.Add(comparisonPanel,0,4);
            var notice=Caption(String.IsNullOrEmpty(relay)?Localization.T("feedback.form.notice_github","将打开 GitHub 提交，需要 GitHub 账号"):Localization.T("feedback.form.notice_relay","反馈将经加密中继提交到公开 GitHub Issue（可在「我的反馈」查看回复）。诊断不含序列号和路径，请勿包含个人隐私、感谢码或密码。"),false,true);
            notice.Name="FeedbackNotice";
            notice.AutoSize=false;
            notice.Margin=Padding.Empty;
            notice.Dock=DockStyle.Fill;
            var noticeCard=new FeedbackNoticeSection(Theme,notice) {Name="FeedbackNoticeCard",Dock=DockStyle.Fill};
            layout.Controls.Add(noticeCard,0,4);
            precheckCard=new ThemedSection(Theme) {Name="FeedbackPrecheckCard",Dock=DockStyle.Fill,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Visible=false};
            var precheckLayout=new TableLayoutPanel {Dock=DockStyle.Fill,AutoSize=true,ColumnCount=2,RowCount=2,Margin=Padding.Empty};
            precheckLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            precheckLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            precheckLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            precheckLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            precheckTitleFont=new Font(hint.Font,FontStyle.Bold);
            precheckTitle.Name="FeedbackPrecheckTitle";precheckTitle.AutoSize=true;precheckTitle.Font=precheckTitleFont;precheckTitle.BackColor=Theme.Card;precheckTitle.ForeColor=Theme.Accent;precheckTitle.Text=Localization.T("feedback.precheck.title","提交前本地排查提示（不阻断提交）");precheckTitle.Margin=Padding.Empty;
            dismissPrecheck=new ThemedButton(Theme,ThemedButtonKind.Text) {Name="DismissPrecheck",Text=Localization.T("feedback.precheck.dismiss","知道了"),AutoSize=true,Margin=Padding.Empty};
            dismissPrecheck.Click+=delegate{precheckDismissed=true;precheckCard.Visible=false;LayoutFooter();};
            precheckBody.Name="FeedbackPrecheckBody";precheckBody.AutoSize=true;precheckBody.MaximumSize=new Size(480,0);precheckBody.Font=hint.Font;precheckBody.BackColor=Theme.Card;precheckBody.ForeColor=Theme.Foreground;precheckBody.Margin=new Padding(0,4,0,0);
            precheckLayout.Controls.Add(precheckTitle,0,0);precheckLayout.Controls.Add(dismissPrecheck,1,0);
            precheckLayout.Controls.Add(precheckBody,0,1);precheckLayout.SetColumnSpan(precheckBody,2);
            precheckCard.Controls.Add(precheckLayout);
            descriptionLayout.Controls.Add(precheckCard,0,5);
            status.Name="FeedbackStatus";status.AutoSize=true;status.Dock=DockStyle.Fill;status.Font=hint.Font;status.BackColor=Theme.Card;status.ForeColor=Theme.Foreground;status.Margin=new Padding(0,0,0,6);status.Visible=false;
            defaultSubmitText=String.IsNullOrEmpty(relay)?Localization.T("feedback.form.submit_browser","在浏览器中提交"):Localization.T("feedback.form.submit","提交");
            submit.Name="SubmitFeedback";submit.Text=defaultSubmitText;submit.AutoSize=true;submit.MinimumSize=new Size(82,30);submit.Click+=delegate{Submit();};
            cancel.Name="CancelFeedback";cancel.Text=Localization.T("feedback.form.cancel","取消");cancel.AutoSize=true;cancel.MinimumSize=new Size(82,30);cancel.Click+=delegate{Close();};
            fallback.Name="BrowserFallback";fallback.Text=Localization.T("feedback.form.fallback_browser","改用浏览器提交");fallback.AutoSize=true;fallback.MinimumSize=new Size(132,30);fallback.Visible=false;fallback.Click+=delegate{if(ConfirmRepeat())OpenBrowser();};
            copyReport.Name="CopyFeedbackReport";copyReport.Text=Localization.T("feedback.form.copy_report","复制报告");copyReport.AutoSize=true;copyReport.MinimumSize=new Size(82,30);copyReport.Visible=false;copyReport.Click+=delegate{CopyReport();};
            view.Name="ViewIssue";view.Text=Localization.T("feedback.form.view_issue","在浏览器中查看");view.AutoSize=true;view.MinimumSize=new Size(132,30);view.Visible=false;view.Enabled=false;
            view.Click+=delegate{SetStatus(Localization.T("feedback.form.view_issue_hint","请通过「我的反馈」查看进展与维护者回复。"));};
            actionBar=new FeedbackActionBar(mine,submit,cancel,view,fallback,copyReport) {Dock=DockStyle.Fill,Margin=Padding.Empty};
            var footer=new TableLayoutPanel {AutoSize=true,Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            footer.Controls.Add(status,0,0);footer.Controls.Add(actionBar,0,1);
            layout.Controls.Add(footer,0,5);Controls.Add(layout);AcceptButton=submit;CancelButton=cancel;
            ConfigureLayout(layout,footer,delegate(int width){
                int textWidth=Math.Max(1,width-descriptionCard.Padding.Horizontal);
                int minimum=descriptionCard.Padding.Vertical;
                foreach(Control child in descriptionLayout.Controls){
                    // The precheck card is measured here with its own row, only while it is shown.
                    if(child==precheckCard&&!precheckCard.Visible)continue;
                    minimum+=child.Margin.Vertical;
                    minimum+=child is ThemedTextBox?3*description.Font.Height+child.Padding.Vertical+4:child.GetPreferredSize(new Size(textWidth,0)).Height;
                }
                return typeCard.Height+typeCard.Margin.Vertical+minimum+descriptionCard.Margin.Vertical
                    +diagnosticCard.GetPreferredSize(new Size(width,0)).Height+diagnosticCard.Margin.Vertical
                    +imagesCard.GetPreferredSize(new Size(width,0)).Height+imagesCard.Margin.Vertical
                    +noticeCard.GetPreferredSize(new Size(width,0)).Height+noticeCard.Margin.Vertical;
            });
            string initialCategory=FeedbackInput.DefaultCategory(deviceMissing);
            draftInitialCategory=initialCategory;draftReady=true;
            categories.SelectedIndexChanged+=delegate{InputChanged();};
            diagnostics.CheckedChanged+=delegate{InputChanged();};
            adaptationEvidence.CheckedChanged+=delegate{InputChanged();};
            imageStrip.ImagesChanged+=delegate{InputChanged();};
            draftTimer.Tick+=delegate{if(IsDisposed||Disposing||draftTimerDisposed)return;draftTimer.Stop();SaveDraft();RefreshPrecheck();};
            FormClosed+=delegate{DisposeDraftTimer();};
            Shown+=delegate{RefreshPrecheck();LayoutFooter();};
            FormClosing+=delegate{draftTimer.Stop();AbortSubmission();if(receipt==null)FeedbackDraft.SaveIfChanged(SelectedCategory,description.Text,diagnostics.Checked,initialCategory,comparison.SelectedIndex,DifferenceValue,imageStrip.SnapshotAttachments(),adaptationEvidence.Checked,adaptationUserToggled);else FeedbackDraft.Clear();};RefreshPrecheck();UpdateValidation();
        }
        protected override bool ProcessCmdKey(ref Message msg,Keys keyData){
            if(keyData==(Keys.Control|Keys.V)&&!busy&&receipt==null){
                if(FeedbackClipboardHelper.TryPasteInto(imageStrip))return true;
            }
            return base.ProcessCmdKey(ref msg,keyData);
        }
        sealed class FeedbackImageSection:ThemedSection {
            readonly FeedbackImageStrip strip;
            internal FeedbackImageSection(DialogTheme theme,FeedbackImageStrip strip):base(theme){
                this.strip=strip;
                strip.Dock=DockStyle.Fill;
                Controls.Add(strip);
                AutoSizeMode=AutoSizeMode.GrowAndShrink;
                AutoSize=true;
            }
            public override Size GetPreferredSize(Size proposedSize){
                if(strip==null)return base.GetPreferredSize(proposedSize);
                int width=proposedSize.Width>0?proposedSize.Width:Width;
                int innerWidth=Math.Max(1,width-Padding.Horizontal);
                return new Size(width,strip.GetPreferredSize(new Size(innerWidth,0)).Height+Padding.Vertical);
            }
        }
        sealed class FeedbackNoticeSection:ThemedSection {
            readonly Label notice;

            internal FeedbackNoticeSection(DialogTheme theme,Label notice):base(theme){
                this.notice=notice;
                Controls.Add(notice);
                AutoSizeMode=AutoSizeMode.GrowAndShrink;
                AutoSize=true;
            }

            public override Size GetPreferredSize(Size proposedSize){
                if(notice==null)return base.GetPreferredSize(proposedSize);
                int width=proposedSize.Width>0?proposedSize.Width:Width;
                int textWidth=Math.Max(1,width-Padding.Horizontal);
                int labelH=notice.GetPreferredSize(new Size(textWidth,0)).Height;
                int measuredH=TextRenderer.MeasureText(
                    notice.Text??"",
                    notice.Font,
                    new Size(textWidth,Int32.MaxValue),
                    TextFormatFlags.WordBreak|TextFormatFlags.TextBoxControl).Height+4;
                return new Size(width,Math.Max(labelH,measuredH)+Padding.Vertical);
            }
        }
        sealed class FeedbackActionBar:Panel {
            readonly ThemedButton history;
            readonly ThemedButton browserFallback,copyReport;
            readonly FlowLayoutPanel actions;
            readonly Control[] singleRowOrder,groupedOrder;
            bool arranging;

            internal FeedbackActionBar(ThemedButton history,ThemedButton submit,ThemedButton cancel,
                    ThemedButton view,ThemedButton browserFallback,ThemedButton copyReport){
                this.history=history;
                this.browserFallback=browserFallback;
                this.copyReport=copyReport;
                singleRowOrder=new Control[]{submit,cancel,view,browserFallback,copyReport};
                // The flow is right to left within each row.
                groupedOrder=new Control[]{copyReport,browserFallback,submit,cancel,view};
                actions=new FlowLayoutPanel {FlowDirection=FlowDirection.RightToLeft,WrapContents=true,Margin=Padding.Empty};
                actions.Controls.AddRange(singleRowOrder);
                AutoSize=true;
                AutoSizeMode=AutoSizeMode.GrowAndShrink;
                Controls.Add(history);
                Controls.Add(actions);
            }

            public override Size GetPreferredSize(Size proposedSize){
                if(history==null||actions==null)return base.GetPreferredSize(proposedSize);
                Size historySize=history.GetPreferredSize(Size.Empty);
                int historyWidth=historySize.Width+history.Margin.Horizontal;
                int width=proposedSize.Width>0?proposedSize.Width:Width;
                int actionWidth=Math.Max(1,width-historyWidth);
                int actionsHeight=MeasureActions(actionWidth,NeedsGroupedRows(actionWidth));
                return new Size(width,Math.Max(historySize.Height+history.Margin.Vertical,actionsHeight));
            }

            bool NeedsGroupedRows(int width){
                if(!browserFallback.Visible||!copyReport.Visible)return false;
                int required=0;
                foreach(Control action in singleRowOrder){
                    if(action.Visible)required+=action.GetPreferredSize(Size.Empty).Width+action.Margin.Horizontal;
                }
                return required>width;
            }

            int MeasureActions(int width,bool grouped){
                int height=0,rowWidth=0,rowHeight=0;
                foreach(Control action in grouped?groupedOrder:singleRowOrder){
                    if(!action.Visible)continue;
                    Size size=action.GetPreferredSize(Size.Empty)+action.Margin.Size;
                    if(rowWidth>0&&rowWidth+size.Width>width){
                        height+=rowHeight;
                        rowWidth=rowHeight=0;
                    }
                    rowWidth+=size.Width;
                    rowHeight=Math.Max(rowHeight,size.Height);
                    if(grouped&&action==browserFallback){
                        height+=rowHeight;
                        rowWidth=rowHeight=0;
                    }
                }
                return height+rowHeight;
            }

            void SetGroupedRows(bool grouped){
                if(actions.GetFlowBreak(browserFallback)==grouped)return;
                var order=grouped?groupedOrder:singleRowOrder;
                actions.SuspendLayout();
                try{
                    for(int i=0;i<order.Length;i++)actions.Controls.SetChildIndex(order[i],i);
                    actions.SetFlowBreak(browserFallback,grouped);
                }finally{actions.ResumeLayout(false);}
            }

            protected override void OnLayout(LayoutEventArgs e){
                base.OnLayout(e);
                if(history==null||actions==null||arranging)return;
                arranging=true;
                try{
                    Size historySize=history.GetPreferredSize(Size.Empty);
                    int historyWidth=historySize.Width+history.Margin.Horizontal;
                    int actionWidth=Math.Max(1,ClientSize.Width-historyWidth);
                    bool grouped=NeedsGroupedRows(actionWidth);
                    int actionHeight=MeasureActions(actionWidth,grouped);
                    int actionTop=Math.Max(0,ClientSize.Height-actionHeight);
                    SetGroupedRows(grouped);
                    actions.Bounds=new Rectangle(historyWidth,actionTop,actionWidth,actionHeight);
                    actions.PerformLayout();
                    int historyTop=history.Margin.Top+Math.Max(0,actionTop+(actionHeight-historySize.Height-history.Margin.Vertical)/2);
                    history.Bounds=new Rectangle(history.Margin.Left,historyTop,historySize.Width,historySize.Height);
                }finally{arranging=false;}
            }
        }
        int DifferenceValue {
            get {
                int value;
                return Int32.TryParse(difference.Text,NumberStyles.None,CultureInfo.InvariantCulture,out value)&&value>=1&&value<=100?value:0;
            }
        }
        string SubmittedDescription {get{return FeedbackInput.WithComparison(description.Text,comparison.SelectedIndex,DifferenceValue);}}
        bool InputValid {get{return (comparison.SelectedIndex!=2||DifferenceValue>0)&&FeedbackInput.Valid(SelectedCategory,description.Text)&&FeedbackInput.Valid(SelectedCategory,SubmittedDescription);}}
        void LayoutFooter(){
            actionBar.Parent.PerformLayout(actionBar,"PreferredSize");
            actionBar.PerformLayout();
            PerformLayout();
        }
        // Modal callers consume this only after ShowDialog has returned and
        // Windows has restored the windows disabled by its modal loop.
        internal void OpenRequestedHistory(){
            if(Modal||Visible||!requestedHistory.HasValue||openHistory==null)return;
            long number=requestedHistory.Value;requestedHistory=null;openHistory(number);
        }
        void SetStatus(string text){
            text=text??"";
            status.Text=text;
            status.Visible=text.Length!=0;
            LayoutFooter();
        }
        void SaveDraft(){
            if(IsDisposed||Disposing||!draftReady||receipt!=null)return;
            FeedbackDraft.SaveIfChanged(SelectedCategory,description.Text,diagnostics.Checked,draftInitialCategory,comparison.SelectedIndex,DifferenceValue,imageStrip.SnapshotAttachments(),adaptationEvidence.Checked,adaptationUserToggled);
        }
        internal void RefreshPrecheck(){
            if(IsDisposed||Disposing||receipt!=null)return;
            var findings=FeedbackPrecheck.Evaluate(precheckVersion,precheckDataDirectory,precheckAppRoot,report,description.Text);
            hasPrecheckFindings=findings!=null&&findings.Length>0;
            if(hasPrecheckFindings){
                var sb=new StringBuilder();
                for(int i=0;i<findings.Length;i++){
                    if(i>0)sb.AppendLine();
                    sb.Append("• ").Append(findings[i].Message);
                }
                precheckBody.Text=sb.ToString();
                if(!precheckDismissed)precheckCard.Visible=true;
                if(!String.IsNullOrEmpty(relay))submit.Text=Localization.T("feedback.precheck.submit_anyway","仍要提交反馈");
            }else{
                precheckBody.Text="";
                precheckCard.Visible=false;
                if(!String.IsNullOrEmpty(relay))submit.Text=defaultSubmitText;
            }
            if(actionBar!=null&&actionBar.Parent!=null)LayoutFooter();
        }
        void InputChanged(){
            if(IsDisposed||Disposing)return;
            if(draftReady&&receipt==null&&!draftTimerDisposed){draftTimer.Stop();draftTimer.Start();}
            if(inputError){inputError=false;SetStatus("");}
            UpdateValidation();
        }
        void UpdateValidation(){
            int length=description.Text.Trim().Length;
            int total=SubmittedDescription.Trim().Length;
            remaining.Text=length<5?Localization.Format("feedback.form.remaining_short","还需输入 {0} 字（必填 5–2000 字）；还可输入 {1} 字",(5-length),(2000-total)):total>2000?Localization.Format("feedback.form.remaining_over","已超出 {0} 字（最多 2000 字）",(total-2000)):Localization.Format("feedback.form.remaining_ok","必填，5–2000 字 · 还可输入 {0} 字",(2000-total));
            if(comparison.SelectedIndex==2&&DifferenceValue==0)remaining.Text+=Localization.T("feedback.form.diff_range_suffix","。相差请输入 1–100 的整数。");
            submit.Enabled=!busy;submit.Softened=length==0;
            mine.Enabled=!busy&&openHistory!=null;
            fallback.Enabled=copyReport.Enabled=!busy&&InputValid;
        }
        bool ConfirmRepeat(){return !session.NeedsConfirmation||confirm(Localization.T("feedback.form.confirm_repeat","刚刚已提交过一次，确定还要再提交吗？"));}
        void EnableInputs(bool enabled){categories.Enabled=enabled;description.Enabled=enabled;diagnostics.Enabled=enabled;preview.Enabled=enabled;adaptationEvidence.Enabled=enabled;previewAdaptation.Enabled=enabled;comparison.Enabled=enabled;difference.Enabled=enabled;imageStrip.Enabled=enabled;}
        string ResolveAdaptationJson(bool forceRefresh,bool includeBase){
            if(!forceRefresh&&adaptationCollected)return cachedAdaptationJson;
            string reportText=report!=null?report.FullText:null;
            IList<string> unadapted=report!=null?report.UnadaptedVidPids:null;
            int budget=AdaptationEvidence.ComputeEmbeddedBudget(includeBase?reportText:null);
            string raw=budget>=AdaptationEvidence.MinEmbeddedChars?adaptationCollector(budget,unadapted):null;
            cachedAdaptationJson=budget>=AdaptationEvidence.MinEmbeddedChars?AdaptationEvidence.BoundCompactJson(raw,budget):null;
            adaptationCollected=true;
            return cachedAdaptationJson;
        }
        void PostUi(Action action){
            if(IsDisposed||Disposing||!IsHandleCreated)return;
            try{BeginInvoke((MethodInvoker)delegate{if(!IsDisposed&&!Disposing)action();});}
            catch(InvalidOperationException ex){SafeDiagnostic.Transition("feedback_form","complete_invoke:"+ex.GetType().Name);}
        }
        void Submit(){
            if(receipt!=null){Close();return;}
            if(busy)return;
            if(!InputValid){
                inputError=true;
                int length=description.Text.Trim().Length;
                if(length<5){
                    SetStatus(Localization.Format("feedback.form.err_too_short","描述至少 5 个字，还差 {0} 个字",(5-length)));
                    description.Focus();
                }else if(comparison.SelectedIndex==2&&DifferenceValue==0){
                    SetStatus(Localization.T("feedback.form.err_diff_range","相差请输入 1–100 的整数。"));
                    difference.Focus();
                }else{
                    SetStatus(Localization.T("feedback.form.err_too_long","描述最多 2000 个字，请缩短后再提交。"));
                    description.Focus();
                }
                return;
            }
            if(!ConfirmRepeat())return;
            if(String.IsNullOrEmpty(relay)){OpenBrowser();return;}
            string category=SelectedCategory,text=SubmittedDescription;
            bool includeBase=diagnostics.Checked,includeAdapt=adaptationEvidence.Checked;
            string preCollectedAdapt=includeAdapt&&adaptationCollected?cachedAdaptationJson:null;
            bool needsCollectAdapt=includeAdapt&&!adaptationCollected;
            string reportText=report!=null?report.FullText:null;
            IList<string> unadapted=report!=null?report.UnadaptedVidPids:null;
            var attachedImages=imageStrip.CloneAttachments();
            busy=true;EnableInputs(false);fallback.Visible=copyReport.Visible=false;SetStatus(attachedImages.Count>0?Localization.T("feedback.form.submitting_images","正在上传图片并提交…"):Localization.T("feedback.form.submitting","正在提交…"));UpdateValidation();
            var cancellation=new CancellationTokenSource();
            lock(pendingGate){pending=cancellation;}
            var token=cancellation.Token;
            bool queued=false;
            try{
                queued=ThreadPool.QueueUserWorkItem(delegate{
                    try{
                        string adaptJson=preCollectedAdapt;
                        if(needsCollectAdapt){
                            int budget=AdaptationEvidence.ComputeEmbeddedBudget(includeBase?reportText:null);
                            string raw=budget>=AdaptationEvidence.MinEmbeddedChars?adaptationCollector(budget,unadapted):null;
                            adaptJson=budget>=AdaptationEvidence.MinEmbeddedChars?AdaptationEvidence.BoundCompactJson(raw,budget):null;
                        }
                        string diagnosticText=AdaptationEvidence.CombineDiagnostics(reportText,includeBase,adaptJson,includeAdapt);
                        var result=client.Submit(category,text,diagnosticText,token,attachedImages);
                        if(!token.IsCancellationRequested){
                            PostUi(delegate{if(!token.IsCancellationRequested){if(needsCollectAdapt){cachedAdaptationJson=adaptJson;adaptationCollected=true;}Complete(result);}});
                        }
                    }catch(OperationCanceledException){
                        SafeDiagnostic.Transition("feedback_form","submit_canceled");
                        PostUi(delegate{lock(pendingGate){if(pending==cancellation)pending=null;}busy=false;EnableInputs(true);UpdateValidation();});
                    }catch(Exception ex){
                        SafeDiagnostic.Transition("feedback_form","submit_failed:"+ex.GetType().Name);
                        PostUi(delegate{if(!token.IsCancellationRequested)Complete(new FeedbackResult(FeedbackResultKind.Unavailable));});
                    }finally{
                        for(int i=0;i<attachedImages.Count;i++)attachedImages[i].Dispose();
                        lock(pendingGate){if(pending==cancellation)pending=null;}
                        cancellation.Dispose();
                    }
                });
            }finally{
                if(!queued){
                    for(int i=0;i<attachedImages.Count;i++)attachedImages[i].Dispose();
                    lock(pendingGate){if(pending==cancellation)pending=null;}
                    cancellation.Dispose();
                    busy=false;EnableInputs(true);SetStatus(Localization.T("feedback.form.err_start_failed","无法启动提交任务，请稍后再试。"));UpdateValidation();
                }
            }
        }
        void Complete(FeedbackResult result){
            result=result??new FeedbackResult(FeedbackResultKind.Unavailable);
            lock(pendingGate){pending=null;}busy=false;
            if(result.Kind==FeedbackResultKind.Success){
                FeedbackDraft.Clear();receipt=result;
                submit.Text=Localization.T("feedback.form.close","关闭");mine.Text=Localization.T("feedback.form.view_my_feedback","查看我的反馈");view.Visible=false;view.Enabled=false;cancel.Visible=false;CancelButton=submit;
                SetStatus(Localization.Format("feedback.form.submitted","已提交，编号 #{0}。",result.Number.ToString(CultureInfo.InvariantCulture))+(result.Saved?"":Localization.T("feedback.form.submitted_unsaved","本地记录未保存，请记下编号并通过「我的反馈」或重新提交跟进。")));
            }
            else{
                EnableInputs(true);
                fallback.Visible=copyReport.Visible=true;
                if(result.Kind==FeedbackResultKind.RateLimited)SetStatus(Localization.T("feedback.form.rate_limited","提交太频繁，请过一会儿再试。"));
                else if(result.Failure==FeedbackFailure.ImagesUnavailable)SetStatus(Localization.T("feedback.form.fail_images_unavailable","提交失败：当前图片上传暂时不可用（可能已达本月限额或维护中），请先移除图片后再提交，或改用浏览器提交。"));
                else{
                    string reason=Localization.T("feedback.form.fail_reason_default","暂时无法提交");
                    if(result.Failure==FeedbackFailure.Connection)reason=Localization.T("feedback.form.fail_reason_connection","连不上反馈服务");
                    else if(result.Failure==FeedbackFailure.Disabled)reason=Localization.T("feedback.form.fail_reason_disabled","反馈服务已停用");
                    else if(result.Failure==FeedbackFailure.Service)reason=Localization.T("feedback.form.fail_reason_service","反馈服务暂时不可用");
                    SetStatus(Localization.Format("feedback.form.fail_fmt","提交失败：{0}。可点「改用浏览器提交」（免账号），或走群公告收集表。",reason));
                }
            }
            UpdateValidation();
        }
        void OpenBrowser(){
            if(busy||!InputValid)return;
            if(report==null){SetStatus(Localization.T("feedback.form.err_report_unavailable","诊断报告不可用，请关闭后重试。"));return;}
            string extra=adaptationEvidence.Checked?ResolveAdaptationJson(false,diagnostics.Checked):null;
            var submission=String.IsNullOrEmpty(relay)
                ?report.BrowserSubmission(SelectedCategory,SubmittedDescription,diagnostics.Checked,extra)
                :report.WebSubmission(SelectedCategory,SubmittedDescription,diagnostics.Checked,extra);
            string msg=submission.Open(copy,open);
            if(imageStrip.ImageCount>0)msg+=Localization.T("feedback.browser.image_manual_note","（浏览器提交需手动粘贴或上传图片）");
            SetStatus(msg);
        }
        void CopyReport(){
            if(busy||!InputValid)return;
            if(report==null){SetStatus(Localization.T("feedback.form.err_copy_failed","无法复制报告，请稍后再试。"));return;}
            try{
                string extra=adaptationEvidence.Checked?ResolveAdaptationJson(false,diagnostics.Checked):null;
                copy(report.BrowserSubmission(SelectedCategory,SubmittedDescription,diagnostics.Checked,extra).Text);
                SetStatus(Localization.T("feedback.form.copied","已复制"));
            }catch(Exception ex){SafeDiagnostic.Transition("feedback_form","copy_report:"+ex.GetType().Name);SetStatus(Localization.T("feedback.form.err_copy_failed","无法复制报告，请稍后再试。"));}
        }
        internal ThemedDialog CreateDiagnosticsDialog(){return CreateDiagnosticsDialog(Theme.Dark,report!=null?report.FullText:"");}
        internal ThemedDialog CreateAdaptationEvidenceDialog(bool forceRefresh=true){
            string json=ResolveAdaptationJson(forceRefresh,diagnostics.Checked);
            string text=String.IsNullOrEmpty(json)?AdaptationEvidence.UnavailableNote:AdaptationEvidence.SectionHeader+"\r\n"+json;
            return CreateDiagnosticsDialog(Theme.Dark,text,Localization.T("feedback.dialog.adaptation_title","外设接口适配资料（已脱敏）"));
        }
        internal static ThemedDialog CreateDiagnosticsDialog(bool dark,string contents,string title=null){
            string dialogTitle=title??Localization.T("feedback.dialog.diagnostics_title","诊断信息");
            var dialog=new ThemedDialog(dark) {Text=dialogTitle,ClientSize=new Size(620,420),FormBorderStyle=FormBorderStyle.Sizable};
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var text=new TextBox {Name="DiagnosticText",AccessibleName=dialogTitle,Text=contents,ReadOnly=true,Multiline=true,WordWrap=false,HideSelection=true,SelectionLength=0,TabStop=true};
            new DialogCaret(text);
            var card=new ThemedTextBox(dialog.Theme,text) {Name="DiagnosticsCard",Dock=DockStyle.Fill};layout.Controls.Add(card,0,0);
            var close=new ThemedButton(dialog.Theme,ThemedButtonKind.Primary) {Text=Localization.T("feedback.form.close","关闭"),DialogResult=DialogResult.Cancel,AutoSize=true,Anchor=AnchorStyles.Right,Margin=Padding.Empty};layout.Controls.Add(close,0,1);
            dialog.Controls.Add(layout);dialog.AcceptButton=close;dialog.CancelButton=close;dialog.ActiveControl=close;
            dialog.ConfigureLayout(layout,close,delegate(int width){return card.Padding.Vertical+card.Margin.Vertical+5*text.Font.Height+SystemInformation.HorizontalScrollBarHeight+4;});return dialog;
        }
        void ShowDiagnostics(){using(var dialog=CreateDiagnosticsDialog())dialog.ShowDialog(this);}
        void ShowAdaptationEvidence(){using(var dialog=CreateAdaptationEvidenceDialog(true))dialog.ShowDialog(this);}
        void DisposeDraftTimer(){
            if(draftTimerDisposed)return;
            draftTimerDisposed=true;
            try{draftTimer.Stop();}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("feedback_form","timer_stop:"+ex.GetType().Name);}
            try{draftTimer.Dispose();}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("feedback_form","timer_dispose:"+ex.GetType().Name);}
        }
        void AbortSubmission(){
            lock(pendingGate){
                var cancellation=pending;
                if(cancellation!=null)try{cancellation.Cancel();}catch(ObjectDisposedException){SafeDiagnostic.Transition("feedback_form","abort_disposed");}
            }
        }
        protected override void Dispose(bool disposing){if(disposing){DisposeDraftTimer();AbortSubmission();if(precheckTitleFont!=null)precheckTitleFont.Dispose();}base.Dispose(disposing);}
    }
}
