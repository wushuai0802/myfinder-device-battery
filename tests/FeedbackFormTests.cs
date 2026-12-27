using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Offline only: fake HTTP, clipboard, browser and clock. Build and run under TEMP.
static class FeedbackFormTests {
    const string Relay="https://feedback.invalid/service";
    const string Issue="https://github.com/wushuai0802/myfinder-device-battery/issues/42";
    const string Submitted="已提交，编号 #42。";
    const string GenericFailure="提交失败：暂时无法提交。可点「改用浏览器提交」（免账号），或走群公告收集表。";
    const string ConnectionFailure="提交失败：连不上反馈服务。可点「改用浏览器提交」（免账号），或走群公告收集表。";
    const string ServiceFailure="提交失败：反馈服务暂时不可用。可点「改用浏览器提交」（免账号），或走群公告收集表。";
    const string RateLimit="提交太频繁，请过一会儿再试。";
    static int checks,failures;
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window,IntPtr insertAfter,int x,int y,int width,int height,uint flags);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    static void Check(bool value,string message){if(!value)throw new Exception(message);checks++;}
    static void Run(string name,Action action){try{action();Console.WriteLine("PASS "+name);}catch(Exception error){failures++;Console.Error.WriteLine("FAIL "+name+": "+error);}}
    static void Pump(Func<bool> ready){var until=DateTime.UtcNow.AddSeconds(5);while(!ready()&&DateTime.UtcNow<until){Application.DoEvents();Thread.Sleep(2);}Check(ready(),"background work settles without blocking the UI");}
    static T Find<T>(Control form,string name) where T:Control {var controls=form.Controls.Find(name,true);Check(controls.Length==1,"one control named "+name);return (T)controls[0];}
    static FeedbackReport Report(){return new FeedbackReport("fixture-version","fixture-windows",new[]{new WirelessDevice {Name="diagnostic-mouse",Kind="mouse",Provider="fixture",Percent=65}},new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[0]);}
    static string Decode(string url){return Uri.UnescapeDataString(url.Substring(url.IndexOf("&diagnostics=",StringComparison.Ordinal)+13));}
    static UpdateResponse Response(int status,string body=null,long? length=null){var bytes=Encoding.UTF8.GetBytes(body??"{}");return new UpdateResponse(status,new MemoryStream(bytes),length??bytes.Length,null,null);}
    static UpdateResponse Success(){return Response(201,"{\"number\":42,\"url\":\""+Issue+"\"}");}
    sealed class FakeHttp:IFeedbackTransport {
        internal int Calls;internal Uri Uri;internal byte[] Body;
        internal Func<CancellationToken,UpdateResponse> Reply=delegate{return Success();};
        public UpdateResponse Post(Uri uri,byte[] body,CancellationToken token){Interlocked.Increment(ref Calls);Uri=uri;Body=body;return Reply(token);}
    }
    static FeedbackResult Submit(FakeHttp http,string relay=Relay,int timeout=20000){return new FeedbackClient(relay,http,new FeedbackSession(),timeout).Submit("other"," valid description ",Report().FullText,CancellationToken.None);}
    static FeedbackForm Form(FakeHttp http,string relay=Relay,Action<string> copy=null,Action<string> open=null,FeedbackSession session=null,Func<string,bool> confirm=null){
        return new FeedbackForm(Report(),false,false,copy??delegate{},open??delegate{},relay,http,session??new FeedbackSession(),confirm??delegate{return true;});
    }
    static void Show(FeedbackForm form){form.Opacity=0;form.Show();Application.DoEvents();Find<TextBox>(form,"Description").Text="设备连接后没有显示电量";}
    static void RelayConfiguration(){
        var uri=new Uri(FeedbackRelay.Url,UriKind.Absolute);
        Check(uri.Scheme==Uri.UriSchemeHttps,"shipped relay uses HTTPS");
        Check(uri.Host=="fb.ugnas.cc","shipped relay uses the primary custom domain");
        Check(FeedbackRelay.Url=="https://fb.ugnas.cc","shipped relay is the exact base URL without a trailing slash");
        Check(FeedbackRelay.PagesUrl=="https://myfinder-fb.pages.dev","shipped relay includes Pages backup");
        Check(String.Join(",",FeedbackRelay.Routes(FeedbackRelay.Url,false))=="https://fb.ugnas.cc,https://myfinder-fb.pages.dev","text routes try primary then Pages backup");
        Check(String.Join(",",FeedbackRelay.Routes(FeedbackRelay.Url,true))=="https://fb.ugnas.cc,https://myfinder-fb.pages.dev","image routes only target R2-backed Cloudflare gateways");
        Check(FeedbackRelay.Endpoint(FeedbackRelay.Url).AbsoluteUri==FeedbackRelay.Url+"/feedback","shipped relay builds the feedback endpoint");
        var http=new FakeHttp();using(var form=Form(http,null)){
            Show(form);var submit=Find<Button>(form,"SubmitFeedback");
            Check(submit.Text=="提交"&&Find<Label>(form,"FeedbackNotice").Text.Contains("加密中继")&&Find<Label>(form,"FeedbackNotice").Text.Contains("公开 GitHub Issue"),"default form offers in-app submission with honest public GitHub relay notice");
            submit.PerformClick();Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==Submitted;});
            Check(http.Calls==1&&http.Uri.AbsoluteUri==FeedbackRelay.Url+"/feedback","default form sends once to the shipped primary endpoint when healthy");form.Close();
        }
        var seen=new List<string>();
        var failover=new FakeHttp {Reply=delegate{
            seen.Add(http.Uri==null?"":seen.Count.ToString());
            return Success();
        }};
        seen.Clear();
        var routeHttp=new RouteFakeHttp(delegate(Uri target){
            seen.Add(target.AbsoluteUri);
            if(seen.Count<2)throw new FeedbackNotSentException(new WebException("blocked",WebExceptionStatus.ConnectFailure));
            return Success();
        });
        var routed=new FeedbackClient(FeedbackRelay.Url,routeHttp,new FeedbackSession()).Submit("device","valid description",null,CancellationToken.None);
        Check(routed.Kind==FeedbackResultKind.Success&&String.Join(",",seen.ToArray())=="https://fb.ugnas.cc/feedback,https://myfinder-fb.pages.dev/feedback",
            "pre-send connection blocks fail over across primary and Pages backup without duplicating issues");
    }
    sealed class RouteFakeHttp:IConnectTimeoutFeedbackTransport {
        readonly Func<Uri,UpdateResponse> handler;
        internal RouteFakeHttp(Func<Uri,UpdateResponse> reply){handler=reply;}
        public UpdateResponse Post(Uri uri,byte[] body,CancellationToken token){return handler(uri);}
        public UpdateResponse Post(Uri uri,byte[] body,int connectTimeoutMilliseconds,CancellationToken token){
            Check(uri.Host=="myfinder-fb.pages.dev"?connectTimeoutMilliseconds==0:connectTimeoutMilliseconds==FeedbackRelay.FastConnectTimeoutMs,"fast connect timeout applied only when fallback route exists");
            return handler(uri);
        }
    }
    static void Validation(){
        Check(FeedbackInput.DefaultCategory(true)=="device"&&FeedbackInput.DefaultCategory(false)=="other","two entry defaults");
        string[] ids={"device","battery","ui","other"},labels={"设备不识别","电量或 DPI 不对","界面或操作","其他"};
        for(int i=0;i<ids.Length;i++){Check(FeedbackInput.CategoryAt(i)==ids[i],"category mapping "+i);Check(FeedbackInput.CategoryLabel(ids[i])==labels[i],"category label "+i);}
        foreach(string text in new[]{null,""," \r\n\t ","1234"," 1234 ",new string('中',2001)})Check(!FeedbackInput.Valid("other",text),"invalid trimmed length");
        foreach(string text in new[]{"12345"," \r\n12345\t ",new string('中',2000)})Check(FeedbackInput.Valid("device",text),"valid trimmed boundary");
        Check(!FeedbackInput.Valid("invented","12345"),"unknown category rejected");
        foreach(bool missing in new[]{false,true})using(var form=new FeedbackForm(Report(),missing,false,delegate{},delegate{},"")){
            Check(form.SelectedCategory==FeedbackInput.DefaultCategory(missing),"actual radio default");Check(form.Text=="反馈问题"&&form.ShowInTaskbar&&form.AutoScaleMode==AutoScaleMode.Dpi,"modal/DPI window properties");
            Check(Find<CheckBox>(form,"IncludeDiagnostics").Checked,"diagnostics checked by default");
            Check(Find<Label>(form,"FeedbackNotice").Text=="将打开 GitHub 提交，需要 GitHub 账号","explicit empty relay retains the browser account notice");
            var submit=Find<Button>(form,"SubmitFeedback");var input=Find<TextBox>(form,"Description");Check(submit.Enabled&&submit.Text=="在浏览器中提交","browser submission can explain invalid input");
            input.Text=" 12345 ";Check(submit.Enabled&&Find<Label>(form,"FeedbackRemaining").Text.Contains("1995"),"trimmed remaining count");
            input.Text=new string('中',2001);Check(submit.Enabled&&Find<Label>(form,"FeedbackRemaining").Text.Contains("超出 1"),"over-limit count stays visible");
            input.Text="1234";Check(submit.Enabled&&Find<Label>(form,"FeedbackRemaining").Text.Contains("还需输入 1"),"minimum count");
        }
    }
    static void ShortDescriptionClick(){
        var http=new FakeHttp();
        using(var form=Form(http)){
            Show(form);
            var input=Find<TextBox>(form,"Description");
            var submit=Find<Button>(form,"SubmitFeedback");
            var status=Find<Label>(form,"FeedbackStatus");
            input.Text="  测试  ";
            submit.Focus();submit.PerformClick();Application.DoEvents();
            Check(http.Calls==0&&submit.Enabled&&status.Visible&&status.Text=="描述至少 5 个字，还差 3 个字","invalid click explains exactly what is missing without sending");
            Check(form.ActiveControl==input||input.Focused,"invalid click returns focus to the description");
            Check(status.RectangleToScreen(status.ClientRectangle).Bottom<=submit.RectangleToScreen(submit.ClientRectangle).Top,"validation text remains above the button");
            var notice=Find<Label>(form,"FeedbackNotice");
            var viewport=Find<Panel>(form,"DialogContentViewport");
            Check(viewport.VerticalScroll.Visible||
                viewport.RectangleToScreen(viewport.ClientRectangle).Contains(notice.RectangleToScreen(notice.ClientRectangle)),
                "showing the validation message does not hide the notice in a non-scrolling window");
            input.Text="设备反馈内容";
            Check(!status.Visible,"editing clears the stale validation prompt");
            submit.PerformClick();Pump(delegate{return status.Text==Submitted;});
            Check(http.Calls==1,"valid input submits once");
            form.Close();
        }
    }
    static void PayloadAndPolicy(){
        var http=new FakeHttp();Check(Submit(http).Kind==FeedbackResultKind.Success,"valid response");
        Check(http.Calls==1&&http.Uri.AbsoluteUri==Relay+"/feedback","one POST to the configured endpoint");
        var fields=UpdateJson.Read<Dictionary<string,object>>(http.Body,true);var keys=new List<string>(fields.Keys);keys.Sort(StringComparer.Ordinal);
        Check(String.Join(",",keys.ToArray())=="appVersion,category,description,diagnostics,replyKey,schema","exact request field set");
        Check(Convert.ToInt32(fields["schema"])==2&&FeedbackProtocol.ValidKey((string)fields["replyKey"])&&(string)fields["category"]=="other"&&(string)fields["description"]=="valid description","schema, key, category and trimmed description");
        Check((string)fields["diagnostics"]==Report().FullText&&(string)fields["appVersion"]==AppRuntime.Version,"whitelisted diagnostics and runtime version only");
        fields=UpdateJson.Read<Dictionary<string,object>>(FeedbackPayload.Create("ui","中文 & \"描述\"\n第二行",null),true);
        Check(fields.ContainsKey("diagnostics")&&fields["diagnostics"]==null&&(string)fields["description"]=="中文 & \"描述\"\n第二行","null diagnostics and JSON escaping");
        string longText=new string('中',20001);fields=UpdateJson.Read<Dictionary<string,object>>(FeedbackPayload.Create("device","12345",longText),true);
        Check(((string)fields["diagnostics"]).Length==20000&&((string)fields["diagnostics"]).EndsWith("[已截断]"),"bounded diagnostics include truncation marker");
        fields=UpdateJson.Read<Dictionary<string,object>>(FeedbackPayload.Create("battery","12345",new string('中',20000)),true);Check(((string)fields["diagnostics"]).Length==20000&&!((string)fields["diagnostics"]).EndsWith("[已截断]"),"exact diagnostics limit is unchanged");
        var request=FeedbackHttp.CreateRequest(new Uri(Relay+"/feedback"));
        Check(request.Method=="POST"&&request.ContentType=="application/json"&&request.UserAgent=="MyFinderDeviceBattery/"+AppRuntime.Version,"HTTP method and only application headers");
        Check(!request.AllowAutoRedirect&&request.Timeout==20000&&request.ReadWriteTimeout==20000,"no redirects and bounded I/O");
        Check(!request.UseDefaultCredentials&&request.Credentials==null&&!request.PreAuthenticate&&request.CookieContainer==null,"no account, cookies or default credentials");
        foreach(string header in request.Headers.AllKeys)Check(header=="Content-Type"||header=="User-Agent","no extra application header: "+header);
        Check((ServicePointManager.SecurityProtocol&SecurityProtocolType.Tls12)==SecurityProtocolType.Tls12&&!ServicePointManager.CheckCertificateRevocationList,"TLS 1.2+ enabled without blocking overseas CRL stalls");request.Abort();
        bool rejected=false;try{FeedbackHttp.CreateRequest(new Uri("http://feedback.invalid/feedback"));}catch(ArgumentException){rejected=true;}Check(rejected,"HTTP also rejected by concrete transport before I/O");
    }
    static void Failures(){
        var http=new FakeHttp();Check(Submit(http,"http://feedback.invalid").Kind==FeedbackResultKind.Unavailable&&http.Calls==0,"plain HTTP rejected before transport");
        foreach(int status in new[]{301,302,303,307,308,500,200}){http=new FakeHttp {Reply=delegate{return Response(status);}};Check(Submit(http).Kind==FeedbackResultKind.Unavailable&&http.Calls==1,"status rejected without following: "+status);}
        http=new FakeHttp {Reply=delegate{return Response(429);}};Check(Submit(http).Kind==FeedbackResultKind.RateLimited,"429 distinguished");
        foreach(string body in new[]{"not JSON","{}","{\"number\":0,\"url\":\""+Issue+"\"}","{\"number\":42,\"url\":\"https://evil.invalid/issues/42\"}","{\"number\":42,\"url\":\""+Issue+"?x=1\"}","{\"number\":42,\"url\":\""+Issue+"/\"}","{\"number\":41,\"url\":\""+Issue+"\"}","{\"number\":42,\"url\":\""+Issue+"\"} garbage"}){
            http=new FakeHttp {Reply=delegate{return Response(201,body);}};Check(Submit(http).Kind==FeedbackResultKind.Unavailable,"malformed or mismatched 201");
        }
        http=new FakeHttp {Reply=delegate{return Response(201,new string(' ',16385),-1);}};Check(Submit(http).Kind==FeedbackResultKind.Unavailable,"streamed response cap");
        string receipt="{\"number\":42,\"url\":\""+Issue+"\"}";
        var bounded=new CountingBody(Encoding.UTF8.GetBytes(receipt+new string(' ',16385-receipt.Length)));
        http=new FakeHttp {Reply=delegate{return new UpdateResponse(201,bounded,-1,null,null);}};
        Check(Submit(http).Kind==FeedbackResultKind.Unavailable&&bounded.BytesRead==16384,"oversized valid JSON prefix rejected without reading past 16 KB");
        http=new FakeHttp {Reply=delegate{return Response(201,receipt+new string(' ',16384-receipt.Length));}};
        Check(Submit(http).Kind==FeedbackResultKind.Success,"known-length response at exactly 16 KB");
        http=new FakeHttp {Reply=delegate{return Response(201,"{}",16385);}};Check(Submit(http).Kind==FeedbackResultKind.Unavailable,"declared response cap");
        http=new FakeHttp {Reply=delegate{return Response(201,"{}",10);}};Check(Submit(http).Kind==FeedbackResultKind.Unavailable,"truncated response");
        http=new FakeHttp {Reply=delegate{throw new WebException("offline");}};Check(Submit(http).Kind==FeedbackResultKind.Unavailable,"network failure");
        http=new FakeHttp {Reply=delegate{throw new WebException("timeout",WebExceptionStatus.Timeout);}};Check(Submit(http).Kind==FeedbackResultKind.Unavailable,"transport timeout");
        http=new FakeHttp {Reply=delegate(CancellationToken token){token.WaitHandle.WaitOne();token.ThrowIfCancellationRequested();return Success();}};
        Check(Submit(http,Relay,35).Kind==FeedbackResultKind.Unavailable,"whole-operation timeout cancels blocked transport");
        http=new FakeHttp();Check(Submit(http,"").Kind==FeedbackResultKind.Browser&&http.Calls==0,"empty relay never calls HTTP");
        bool blocked=false;try{UpdateNetwork.ValidateUri(new Uri(Relay),false);}catch(InvalidDataException){blocked=true;}Check(blocked,"feedback relay is not added to the updater whitelist");
    }
    sealed class CountingBody:MemoryStream {
        internal int BytesRead;
        internal CountingBody(byte[] bytes):base(bytes){}
        public override int Read(byte[] buffer,int offset,int count){int read=base.Read(buffer,offset,count);BytesRead+=read;return read;}
    }
    sealed class BlockingBody:Stream {
        readonly CancellationToken token;internal readonly ManualResetEvent Reading=new ManualResetEvent(false);internal bool Aborted;
        internal BlockingBody(CancellationToken value){token=value;}
        public override int Read(byte[] b,int o,int c){Reading.Set();token.WaitHandle.WaitOne();Aborted=true;token.ThrowIfCancellationRequested();return 0;}
        public override bool CanRead{get{return true;}}public override bool CanSeek{get{return false;}}public override bool CanWrite{get{return false;}}
        public override long Length{get{throw new NotSupportedException();}}public override long Position{get{throw new NotSupportedException();}set{throw new NotSupportedException();}}
        public override void Flush(){}public override long Seek(long x,SeekOrigin y){throw new NotSupportedException();}public override void SetLength(long x){throw new NotSupportedException();}public override void Write(byte[] b,int o,int c){throw new NotSupportedException();}
    }
    static void Cancellation(){
        foreach(bool dispose in new[]{false,true}){
            var entered=new ManualResetEvent(false);var stopped=new ManualResetEvent(false);bool aborted=false;int thread=Thread.CurrentThread.ManagedThreadId;
            var http=new FakeHttp {Reply=delegate(CancellationToken token){Check(Thread.CurrentThread.ManagedThreadId!=thread,"request runs off UI thread");using(token.Register(delegate{aborted=true;})){entered.Set();token.WaitHandle.WaitOne();stopped.Set();token.ThrowIfCancellationRequested();return Success();}}};
            using(var form=Form(http)){
                Show(form);Find<Button>(form,"SubmitFeedback").PerformClick();Pump(delegate{return entered.WaitOne(0);});
                Check(Find<Label>(form,"FeedbackStatus").Text=="正在提交…"&&!Find<TextBox>(form,"Description").Enabled&&!Find<CheckBox>(form,"IncludeDiagnostics").Enabled&&!Find<LinkLabel>(form,"ViewDiagnostics").Enabled,"all inputs disabled during submission");
                Check(Find<Button>(form,"CancelFeedback").Enabled,"cancel stays enabled");
                if(dispose)form.Dispose();else Find<Button>(form,"CancelFeedback").PerformClick();
                Pump(delegate{return stopped.WaitOne(0);});Check(aborted,"closing or disposal aborts pending transport");
            }
            entered.Dispose();stopped.Dispose();
        }
        var cancellation=new CancellationTokenSource();BlockingBody stream=null;var complete=new ManualResetEvent(false);bool cancelled=false;
        var blocked=new FakeHttp {Reply=delegate(CancellationToken token){stream=new BlockingBody(token);return new UpdateResponse(201,stream,-1,null,null);}};
        ThreadPool.QueueUserWorkItem(delegate{try{new FeedbackClient(Relay,blocked,new FeedbackSession()).Submit("ui","12345",null,cancellation.Token);}catch(OperationCanceledException){cancelled=true;}finally{complete.Set();}});
        Pump(delegate{return stream!=null&&stream.Reading.WaitOne(0);});cancellation.Cancel();Pump(delegate{return complete.WaitOne(0);});Check(cancelled&&stream.Aborted,"cancel also interrupts response reading");
        stream.Reading.Dispose();complete.Dispose();cancellation.Dispose();
        stream=null;blocked=new FakeHttp {Reply=delegate(CancellationToken token){stream=new BlockingBody(token);return new UpdateResponse(201,stream,-1,null,null);}};
        Check(Submit(blocked,Relay,35).Kind==FeedbackResultKind.Unavailable&&stream.Aborted,"whole-operation timeout also aborts a blocked body read");stream.Reading.Dispose();
    }
    static void BrowserFallback(){
        string copied=null,opened=null;var http=new FakeHttp();
        using(var form=Form(http,"",delegate(string value){copied=value;},delegate(string value){opened=value;})){
            Show(form);Find<TextBox>(form,"Description").Text=" 中文说明 & #\r\n连接失败 ";Find<ThemedSegments>(form,"Categories").GetOption("Category-battery").DoDefaultAction();
            Find<Button>(form,"SubmitFeedback").PerformClick();Check(http.Calls==0&&copied.StartsWith("类型：电量或 DPI 不对\r\n描述：\r\n中文说明 & #\r\n连接失败"),"empty relay copies category and trimmed description first");
            Check(copied.Contains(Report().FullText)&&Decode(opened).Contains("中文说明 & #\r\n连接失败")&&opened.Length<=6000,"full diagnostics copied and description prefilled");
            Find<CheckBox>(form,"IncludeDiagnostics").Checked=false;Find<Button>(form,"SubmitFeedback").PerformClick();Check(!copied.Contains("diagnostic-mouse")&&!Decode(opened).Contains("diagnostic-mouse"),"unchecking diagnostics also respected by browser workflow");
            Find<TextBox>(form,"Description").Text=new string('中',2000);Find<Button>(form,"SubmitFeedback").PerformClick();Check(opened.Length<=6000&&Decode(opened).Contains("完整内容已复制")&&copied.Contains(new string('中',2000)),"long description bounded only in URL");
            Find<TextBox>(form,"Description").Text=String.Concat(new string('中',1998),"😀");Find<Button>(form,"SubmitFeedback").PerformClick();Check(opened.Length<=6000,"truncation does not break a surrogate pair");
            form.Close();
        }
        http=new FakeHttp {Reply=delegate{return Response(500);}};
        using(var form=Form(http,Relay,delegate(string value){copied=value;},delegate(string value){opened=value;})){
            Show(form);Find<Button>(form,"SubmitFeedback").PerformClick();Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==ServiceFailure;});
            var fallback=Find<Button>(form,"BrowserFallback");Check(fallback.Visible&&fallback.Text=="改用浏览器提交"&&Find<TextBox>(form,"Description").Enabled,"failure offers browser and restores inputs");
            fallback.PerformClick();Check(http.Calls==1&&opened.StartsWith(FeedbackRelay.WebPortalUrl+"/#title=",StringComparison.Ordinal)&&Find<Label>(form,"FeedbackStatus").Text.Contains("免 GitHub 账号")&&copied.Contains("设备连接后没有显示电量")&&Decode(opened).Contains("设备连接后没有显示电量"),"explicit fallback copies and opens Mainland web portal without a second POST");form.Close();
        }
        http=new FakeHttp {Reply=delegate{return Response(429);}};using(var form=Form(http)){
            Show(form);Find<Button>(form,"SubmitFeedback").PerformClick();Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==RateLimit;});Check(Find<Button>(form,"BrowserFallback").Visible&&Find<Button>(form,"CopyFeedbackReport").Visible,"429 uses its specific message and offers both fallbacks");form.Close();
        }
        var devices=new List<WirelessDevice>();for(int i=0;i<64;i++)devices.Add(new WirelessDevice {Name=new string('中',80)+i,Kind="mouse",Provider="fixture",Percent=50});
        var large=new FeedbackReport(new string('版',80),new string('窗',80),devices,new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[0]);
        var browser=large.BrowserSubmission("device",new string('中',2000),true);
        Check(browser.Url.Length<=6000&&Decode(browser.Url).Contains("完整内容已复制")&&browser.Text.Contains(large.FullText),"worst-case report and description keep complete clipboard content and bounded prefill");
    }
    static void FailureStatusAndCopy(){
        foreach(bool network in new[]{true,false}){
            FeedbackDraft.Clear();
            var http=new FakeHttp {Reply=delegate{
                if(network)throw new WebException("fixture");
                return Response(502,"{\"error\":\"unavailable\"}");
            }};
            string copied=null,opened=null;
            using(var form=Form(http,Relay,value=>copied=value,value=>opened=value)){
                Show(form);
                var status=Find<Label>(form,"FeedbackStatus");
                Find<Button>(form,"SubmitFeedback").PerformClick();
                Pump(delegate{return status.Text==(network?ConnectionFailure:ServiceFailure);});
                var copy=Find<Button>(form,"CopyFeedbackReport");
                Check(status.ForeColor==form.Theme.Foreground&&copy.Visible&&copy.Enabled&&Find<Button>(form,"BrowserFallback").Visible,"feedback failure uses readable foreground text and both actions");
                copy.PerformClick();
                Check(status.Text=="已复制"&&copied==Report().BrowserSubmission("other","设备连接后没有显示电量",true).Text&&opened==null&&http.Calls==1,"copy leaves only the full report in the injected clipboard");
                Find<CheckBox>(form,"IncludeDiagnostics").Checked=false;
                copy.PerformClick();
                Check(copied==Report().BrowserSubmission("other","设备连接后没有显示电量",false).Text,"copy respects the diagnosis switch");
                form.Close();
            }
        }
        int calls=0;
        var fallbackFailure=new FakeHttp {Reply=delegate{
            calls++;
            return Response(503,"{\"error\":\"unavailable\"}");
        }};
        var failed=Submit(fallbackFailure,FeedbackRelay.Url);
        Check(failed.Kind==FeedbackResultKind.Unavailable&&failed.Failure==FeedbackFailure.Service&&calls==1,"temporary upstream failure is reported without replay");
    }
    static void SuccessAndRepeat(){
        DateTime now=new DateTime(2026,11,3,0,0,0,DateTimeKind.Utc);var session=new FeedbackSession(delegate{return now;});var http=new FakeHttp();string opened=null;
        using(var form=Form(http,Relay,null,delegate(string url){opened=url;},session)){
            Show(form);Find<CheckBox>(form,"IncludeDiagnostics").Checked=false;Find<Button>(form,"SubmitFeedback").PerformClick();Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==Submitted;});
            Check(UpdateJson.Read<Dictionary<string,object>>(http.Body,true)["diagnostics"]==null,"unchecked diagnostics are null in the actual POST body");
            Check(opened==null&&!Find<TextBox>(form,"Description").Enabled&&Find<Button>(form,"SubmitFeedback").Text=="关闭","success state shows the number without opening automatically");
            var viewBtn=Find<Button>(form,"ViewIssue");Check(!viewBtn.Visible&&!viewBtn.Enabled,"ViewIssue remains hidden and disabled after submission");viewBtn.PerformClick();Check(opened==null,"ViewIssue click never opens public GitHub issues");Check(session.NeedsConfirmation,"successful submission remembered in this process");Find<Button>(form,"SubmitFeedback").PerformClick();Check(form.IsDisposed||!form.Visible,"success submit button closes");
        }
        bool allow=false;int confirmations=0;http=new FakeHttp();using(var form=Form(http,Relay,null,null,session,delegate(string question){confirmations++;Check(question=="刚刚已提交过一次，确定还要再提交吗？","exact repeat question");return allow;})){
            Show(form);Find<Button>(form,"SubmitFeedback").PerformClick();Check(http.Calls==0&&confirmations==1,"declining repeat leaves request unsent");allow=true;
            Find<Button>(form,"SubmitFeedback").PerformClick();Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==Submitted;});Check(http.Calls==1&&confirmations==2,"confirmed repeat submitted once");form.Close();
        }
        now=now.AddMinutes(10).AddTicks(-1);Check(session.NeedsConfirmation,"just inside ten minutes");now=now.AddTicks(1);Check(!session.NeedsConfirmation,"ten-minute boundary");Check(!new FeedbackSession().NeedsConfirmation,"separate process session starts clean");
        http=new FakeHttp {Reply=delegate{return Response(201,"{\"number\":42,\"url\":\"https://evil.invalid/\"}");}};int opens=0;using(var form=Form(http,Relay,null,delegate{opens++;})){
            Show(form);Find<Button>(form,"SubmitFeedback").PerformClick();Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==GenericFailure;});Check(!Find<Button>(form,"ViewIssue").Visible&&opens==0,"untrusted success URL never exposed as a browser action");form.Close();
        }
    }
    static void ModalHistoryNavigation(){
        FeedbackDraft.Clear();
        try{foreach(string state in new[]{"draft","failure","success"}){
            FeedbackDraft.Clear();bool succeeded=state=="success";
            var http=new FakeHttp {Reply=delegate{return state=="failure"?Response(500):Success();}};
            var store=new FeedbackStore(null);
            store.Change(delegate(FeedbackData data){data.Records.Add(new FeedbackRecord {
                Number=43,Url=FeedbackClient.IssueUrl(43),Category="other",Summary="已有反馈",
                CreatedAt=DateTime.UtcNow.AddMinutes(-1),LastActivityAt=DateTime.UtcNow
            });});
            var service=new FeedbackReplies(store,http,Relay);string opened=null;
            using(var owner=new System.Windows.Forms.Form())
            using(var history=new MyFeedbackDialog(service,Report(),false,delegate(string url){opened=url;},43)){
                owner.Opacity=0;history.Opacity=0;owner.Show();history.Show();Application.DoEvents();
                int navigations=0;long selected=-1;FeedbackForm active=null;
                using(var form=new FeedbackForm(Report(),false,false,delegate{},delegate{},Relay,http,new FeedbackSession(),
                    feedbackReplies:service,openMyFeedback:delegate(long number){
                        navigations++;selected=number;
                        Check(active!=null&&!active.Visible&&!active.Modal&&IsWindowEnabled(owner.Handle)&&IsWindowEnabled(history.Handle),
                            state+": navigation runs after modal dismissal and native owner restoration");
                        history.Reload(number);
                    })){
                    active=form;form.Opacity=0;
                    bool started=false,clicked=false,timedOut=false;Exception timerError=null;
                    var until=DateTime.UtcNow.AddSeconds(5);
                    using(var guard=new System.Windows.Forms.Timer {Interval=10}){
                        guard.Tick+=delegate{
                            try{
                                if(DateTime.UtcNow>=until){timedOut=true;guard.Stop();form.Close();return;}
                                var mine=Find<Button>(form,"MyFeedback");
                                if(!started){
                                    started=true;
                                    Check(!IsWindowEnabled(owner.Handle)&&!IsWindowEnabled(history.Handle),
                                        state+": the real modal loop disables the existing windows");
                                    Check(mine.Enabled,"history entry is available before submission");
                                    if(state!="draft"){
                                        Find<TextBox>(form,"Description").Text="设备连接后没有显示电量";
                                        Find<Button>(form,"SubmitFeedback").PerformClick();
                                        Check(!mine.Enabled,"history entry is disabled while submitting");
                                        return;
                                    }
                                }
                                if(state!="draft"&&Find<Label>(form,"FeedbackStatus").Text!=(succeeded?Submitted:ServiceFailure))return;
                                var list=Find<ListBox>(history,"FeedbackRecords");
                                if(succeeded&&list.Items.Count!=2)return;
                                Check(mine.Enabled&&mine.Text==(succeeded?"查看我的反馈":"我的反馈"),
                                    state+": history entry has the expected enabled state and copy");
                                Check(!Find<Button>(form,"ViewIssue").Visible&&!Find<Button>(form,"ViewIssue").Enabled,
                                    state+": ViewIssue remains hidden and disabled even after submission");
                                if(succeeded){
                                    Check(store.Find(42)!=null&&list.Items.Count==2,
                                        "an already-open history window refreshes after actual fake-transport submission");
                                    Check(list.GetItemText(list.SelectedItem).StartsWith("#43 ·",StringComparison.Ordinal),
                                        "automatic refresh preserves the existing selection");
                                }
                                clicked=true;mine.PerformClick();
                                Check(navigations==0,"the history click does not navigate inside the modal loop");
                                guard.Stop();
                            }catch(Exception error){timerError=error;guard.Stop();form.Close();}
                        };
                        guard.Start();form.ShowDialog(owner);guard.Stop();
                    }
                    if(timerError!=null)throw timerError;
                    Check(clicked&&!timedOut&&navigations==0,"the modal history request returns to its caller before navigation");
                    form.OpenRequestedHistory();
                    Check(navigations==1&&selected==(succeeded?42L:0L),
                        state+": dismissal opens history with the receipt number only after success");
                    var webBtn=Find<Button>(history,"OpenFeedbackWeb");
                    Check(!webBtn.Visible&&!webBtn.Enabled,state+": history hides GitHub web entry");
                    webBtn.PerformClick();
                    Check(opened==null,state+": hidden web button never opens GitHub issues");
                    form.OpenRequestedHistory();Check(navigations==1,"a deferred history request is consumed once");
                }
                history.Close();owner.Close();
            }
        }}finally{FeedbackDraft.Clear();}
    }
    static void DraftAndDeactivation(){
        FeedbackDraft.Clear();try{
            var http=new FakeHttp();using(var form=Form(http)){
                Show(form);var input=Find<TextBox>(form,"Description");input.Text="abcde";
                Find<ThemedSegments>(form,"Categories").GetOption("Category-battery").DoDefaultAction();Find<CheckBox>(form,"IncludeDiagnostics").Checked=false;
                typeof(Form).GetMethod("OnDeactivate",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(form,new object[]{EventArgs.Empty});
                Check(form.Visible&&input.Text=="abcde"&&form.SelectedCategory=="battery"&&!Find<CheckBox>(form,"IncludeDiagnostics").Checked,"deactivation preserves the visible feedback dialog and values");form.Close();
            }
            using(var restored=Form(new FakeHttp())){
                restored.Opacity=0;restored.Show();Application.DoEvents();Check(Find<TextBox>(restored,"Description").Text=="abcde"&&restored.SelectedCategory=="battery"&&!Find<CheckBox>(restored,"IncludeDiagnostics").Checked,"closing and reopening restores the process draft");
                Find<TextBox>(restored,"Description").Text="";Find<ThemedSegments>(restored,"Categories").GetOption("Category-other").DoDefaultAction();Find<CheckBox>(restored,"IncludeDiagnostics").Checked=true;restored.Close();
            }
            using(var emptied=Form(new FakeHttp())){
                emptied.Opacity=0;emptied.Show();Application.DoEvents();Check(Find<TextBox>(emptied,"Description").Text==""&&emptied.SelectedCategory=="other"&&Find<CheckBox>(emptied,"IncludeDiagnostics").Checked,"clearing a restored draft clears it for the next open");emptied.Close();
            }
            FeedbackDraft.Clear();using(var restored=Form(new FakeHttp())){
                Show(restored);Find<TextBox>(restored,"Description").Text="abcde";Find<ThemedSegments>(restored,"Categories").GetOption("Category-battery").DoDefaultAction();Find<CheckBox>(restored,"IncludeDiagnostics").Checked=false;restored.Close();
            }
            using(var restored=Form(new FakeHttp())){
                restored.Opacity=0;restored.Show();Application.DoEvents();Check(Find<TextBox>(restored,"Description").Text=="abcde","restored draft remains available before successful submission");
                Find<Button>(restored,"SubmitFeedback").PerformClick();Pump(delegate{return Find<Label>(restored,"FeedbackStatus").Text==Submitted;});restored.Close();
            }
            using(var cleared=Form(new FakeHttp())){Show(cleared);Check(Find<TextBox>(cleared,"Description").Text=="设备连接后没有显示电量","successful submission clears the process draft");cleared.Close();}
            FeedbackDraft.Clear();using(var untouched=Form(new FakeHttp())){Show(untouched);untouched.Close();}
            using(var defaults=Form(new FakeHttp())){Check(defaults.SelectedCategory=="other","untouched feedback does not retain an empty draft");defaults.Close();}
            FeedbackDraft.Clear();using(var browser=Form(new FakeHttp(),"")){Show(browser);Find<TextBox>(browser,"Description").Text="browser draft";Find<Button>(browser,"SubmitFeedback").PerformClick();browser.Close();}
            using(var reopened=Form(new FakeHttp())){reopened.Opacity=0;reopened.Show();Application.DoEvents();Check(Find<TextBox>(reopened,"Description").Text=="browser draft","browser prefill does not discard an unsent draft");reopened.Close();}
        }finally{FeedbackDraft.Clear();}
    }
    static void SmallWorkAreaStates(){
        var previous=ThemedDialog.WorkingAreaProvider;var area=new Rectangle(0,0,1024,768);
        ThemedDialog.WorkingAreaProvider=delegate{return area;};
        // Keep the original desktop size, plus a smaller area that still needs
        // scrolling after removal of the nested card padding.
        try{foreach(int height in new[]{768,560})foreach(string state in new[]{"browser","failure","success"}){
            area.Height=height;
            var http=new FakeHttp {Reply=delegate{return state=="failure"?Response(500):Success();}};
            using(var form=Form(http,state=="browser"?"":Relay)){
                form.Scale(new SizeF(2,2));form.Font=new Font("Microsoft YaHei UI",24,FontStyle.Regular,GraphicsUnit.Pixel);Show(form);
                if(state!="browser"){
                    Find<Button>(form,"SubmitFeedback").PerformClick();
                    Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==(state=="failure"?ServiceFailure:Submitted);});
                }
                Check(area.Contains(form.Bounds),state+": entire feedback window fits (window="+form.Bounds+", client="+form.ClientSize+", work area="+area+")");
                var notice=Find<Label>(form,"FeedbackNotice");
                int noticePreferredHeight=notice.GetPreferredSize(new Size(notice.Width,0)).Height;
                Check(noticePreferredHeight<=notice.Height,state+": the public feedback notice fits its full height (needed "+noticePreferredHeight+", got "+notice.Height+")");
                var noticeBounds=notice.RectangleToScreen(notice.ClientRectangle);
                Check(notice.Parent.RectangleToScreen(notice.Parent.ClientRectangle).Contains(noticeBounds),state+": the parent does not clip the public feedback notice");
                var history=Find<Button>(form,"MyFeedback");
                var historyBounds=history.RectangleToScreen(history.ClientRectangle);
                var actionsBounds=Rectangle.Empty;
                foreach(string name in new[]{"SubmitFeedback","CancelFeedback","BrowserFallback","CopyFeedbackReport","ViewIssue"}){
                    var button=Find<Button>(form,name);if(!button.Visible)continue;
                    var bounds=button.RectangleToScreen(button.ClientRectangle);
                    actionsBounds=actionsBounds.IsEmpty?bounds:Rectangle.Union(actionsBounds,bounds);
                    Check(historyBounds.Right<=bounds.Left,state+": "+name+" stays to the right of My Feedback");
                    for(Control parent=button.Parent;parent!=null;parent=parent.Parent)Check(parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds),state+": "+name+" fully visible through ancestors");
                }
                Check(Math.Abs(historyBounds.Top+historyBounds.Height/2-actionsBounds.Top-actionsBounds.Height/2)<=1,
                    state+": My Feedback stays vertically centered beside the action rows");
                var input=Find<TextBox>(form,"Description");Check(input.Height>=3*input.Font.Height,state+": description keeps three lines");
                var viewport=Find<Panel>(form,"DialogContentViewport");if(height==560)Check(viewport.AutoScroll&&viewport.VerticalScroll.Visible,state+": constrained content can scroll");
                viewport.AutoScrollPosition=new Point(0,Int32.MaxValue);Application.DoEvents();
                var status=Find<Label>(form,"FeedbackStatus");
                if(status.Visible){
                    var statusBounds=status.RectangleToScreen(status.ClientRectangle);
                    var primary=Find<Button>(form,"SubmitFeedback");
                    Check(form.RectangleToScreen(form.ClientRectangle).Contains(statusBounds)&&statusBounds.Bottom<=primary.RectangleToScreen(primary.ClientRectangle).Top,state+": final status is visible above the actions");
                    Check(status.GetPreferredSize(new Size(status.Width,0)).Height<=status.Height,state+": final status fits the footer");
                }
                form.Close();
            }
        }
        area.Size=new Size(1600,900);
        using(var form=Form(new FakeHttp {Reply=delegate{return Response(500);}})){
            Show(form);
            var submit=Find<Button>(form,"SubmitFeedback");
            var cancel=Find<Button>(form,"CancelFeedback");
            var browser=Find<Button>(form,"BrowserFallback");
            var copy=Find<Button>(form,"CopyFeedbackReport");
            submit.PerformClick();
            Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==ServiceFailure;});

            int oneRowWidth=0;
            foreach(Button button in new[]{submit,cancel,browser,copy})
                oneRowWidth+=button.GetPreferredSize(Size.Empty).Width+button.Margin.Horizontal;
            int nonActionWidth=form.ClientSize.Width-submit.Parent.ClientSize.Width;
            form.ClientSize=new Size(nonActionWidth+oneRowWidth-1,form.ClientSize.Height);
            Application.DoEvents();
            Check(submit.Top==cancel.Top&&cancel.Bottom==submit.Parent.ClientSize.Height&&
                submit.Top>browser.Top&&browser.Top==copy.Top&&browser.Left<copy.Left&&cancel.Left<submit.Left,
                "wrapped feedback failure puts both fallback actions above Cancel and Submit");

            form.ClientSize=new Size(nonActionWidth+oneRowWidth+16,form.ClientSize.Height);
            Application.DoEvents();
            Check(copy.Top==browser.Top&&browser.Top==cancel.Top&&cancel.Top==submit.Top&&
                copy.Left<browser.Left&&browser.Left<cancel.Left&&cancel.Left<submit.Left,
                "wide feedback failure keeps the original single-row action order");
            form.Close();
        }
        }finally{ThemedDialog.WorkingAreaProvider=previous;}
    }
    static void NativeBoundsAfterSubmission(){
        var previous=ThemedDialog.WorkingAreaProvider;var area=new Rectangle(0,24,1024,560);
        ThemedDialog.WorkingAreaProvider=delegate{return area;};
        try{foreach(string state in new[]{"failure","success"})using(var form=Form(new FakeHttp {Reply=delegate{return state=="failure"?Response(500):Success();}})){
            form.Scale(new SizeF(2,2));form.Font=new Font("Microsoft YaHei UI",24,FontStyle.Regular,GraphicsUnit.Pixel);Show(form);
            var initial=form.Bounds;Check(area.Contains(initial),state+": initial fit");
            // A native move/resize can arrive after OnLoad's initial fit. Keep the
            // same work area: correcting only monitor changes misses this path.
            Check(SetWindowPos(form.Handle,IntPtr.Zero,initial.Left,initial.Top,initial.Width,initial.Height+32,0x0004|0x0010),"native resize delivered");
            Check(area.Contains(form.Bounds),state+": late native size remains inside work area ("+form.Bounds+")");
            Check(SetWindowPos(form.Handle,IntPtr.Zero,initial.Left+17,initial.Top+23,form.Width,form.Height,0x0004|0x0010),"native move delivered");
            Check(area.Contains(form.Bounds),state+": late same-monitor move remains inside work area ("+form.Bounds+")");
            Find<Button>(form,"SubmitFeedback").PerformClick();
            Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==(state=="failure"?ServiceFailure:Submitted);});
            Check(area.Contains(form.Bounds),state+": result-state layout retains the native bounds constraint");
            Check(SetWindowPos(form.Handle,IntPtr.Zero,area.Left-11,area.Top-13,form.Width+40,form.Height+32,0x0004|0x0010),"result-state native bounds delivered");
            Check(area.Contains(form.Bounds),state+": result-state native move and size remain inside work area ("+form.Bounds+")");
            // Legitimate resizing inside the work area must not restore the
            // original preferred size (the diagnostic viewer is resizable).
            var smaller=new Size(form.Width-40,form.Height-40);form.Size=smaller;Application.DoEvents();
            Check(form.Size==smaller&&area.Contains(form.Bounds),state+": valid smaller size is preserved");
            SendMessage(form.Handle,0x0231,IntPtr.Zero,IntPtr.Zero);
            Check(SetWindowPos(form.Handle,IntPtr.Zero,area.Right-20,area.Top+20,form.Width,form.Height,0x0004|0x0010),"interactive move delivered");
            Check(form.Left==area.Right-20,state+": interactive drag can cross a monitor boundary");
            SendMessage(form.Handle,0x0232,IntPtr.Zero,IntPtr.Zero);
            Check(area.Contains(form.Bounds),state+": completed interactive move fits the destination work area");
            form.Close();
        }}finally{ThemedDialog.WorkingAreaProvider=previous;}
    }
    static void PreviewAndLayout(string output){
        var previous=ThemedDialog.WorkingAreaProvider;
        // Request a roomy layout, but Windows may still clamp the actual window.
        ThemedDialog.WorkingAreaProvider=delegate{return new Rectangle(0,0,3200,2400);};
        try{
        using(var form=Form(new FakeHttp(),"")){
            Show(form);Exception failure=null;bool previewed=false;using(var timer=new System.Windows.Forms.Timer {Interval=10}){
                timer.Tick+=delegate{foreach(Form window in Application.OpenForms)if(window.Text=="诊断信息"){timer.Stop();try{var text=Find<TextBox>(window,"DiagnosticText");Check(text.ReadOnly&&text.Multiline&&text.Text==Report().FullText&&!window.ShowInTaskbar,"preview shows exactly the full diagnostics in a read-only modal");previewed=true;}catch(Exception e){failure=e;}window.Close();break;}};
                timer.Start();var link=Find<LinkLabel>(form,"ViewDiagnostics");typeof(LinkLabel).GetMethod("OnLinkClicked",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(link,new object[]{new LinkLabelLinkClickedEventArgs(link.Links[0])});
            }
            if(failure!=null)throw failure;Check(previewed&&!form.IsDisposed,"preview returns to the feedback form");form.Close();
        }
        foreach(bool dark in new[]{false,true})foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f})using(var form=new FeedbackForm(Report(),false,dark,delegate{},delegate{},Relay,new FakeHttp(),new FeedbackSession())){
            form.Scale(new SizeF(scale,scale));form.Font=new Font("Microsoft YaHei UI",9*scale);Show(form);var submit=Find<Button>(form,"SubmitFeedback");var input=Find<TextBox>(form,"Description");
            var viewport=Find<Panel>(form,"DialogContentViewport");
            Check(submit.Visible&&form.RectangleToScreen(form.ClientRectangle).Contains(submit.RectangleToScreen(submit.ClientRectangle)),"primary button fits actual client at scale "+scale);
            Check(input.Height>=100||viewport.AutoScroll&&viewport.VerticalScroll.Visible&&input.Height>=3*input.Font.Height,"description stays roomy or scrolls at its readable minimum at scale "+scale);
            var note=Find<Label>(form,"FeedbackNotice");
            var noteCard=Find<Control>(form,"FeedbackNoticeCard");
            int measuredNoteH=TextRenderer.MeasureText(note.Text??"",note.Font,new Size(Math.Max(1,note.Width),Int32.MaxValue),TextFormatFlags.WordBreak|TextFormatFlags.TextBoxControl).Height;
            Check(note.GetPreferredSize(new Size(note.Width,0)).Height<=note.Height && measuredNoteH<=note.Height,"full public/privacy notice fits at scale "+scale);
            Check(noteCard!=null && noteCard.Height>=measuredNoteH+noteCard.Padding.Vertical,"notice card reserves full wrapped height at scale "+scale);
            Check(note.Parent.ClientRectangle.Contains(note.Bounds),"the public/privacy notice stays inside its card at scale "+scale);
            if(output!=null&&scale==1f)using(var image=new Bitmap(form.Width,form.Height)){form.DrawToBitmap(image,new Rectangle(0,0,image.Width,image.Height));image.Save(Path.Combine(output,dark?"feedback-dark.png":"feedback-light.png"));}
            form.Close();
        }
        }finally{ThemedDialog.WorkingAreaProvider=previous;}
    }
    static void AdaptationEvidenceAttachment(){
        FeedbackDraft.Clear();
        var unadaptedReport=new FeedbackReport("1.4.2-beta.10","10.0.22631",new WirelessDevice[0],new SuppressedDevice[0],new[]{new UnadaptedDevice {VendorId=0x3554,ProductId=0xFA09,Product="INFI75"}},new ReaderHealth[0],new string[0]);
        Check(unadaptedReport.UnadaptedVidPids.Count==1&&unadaptedReport.UnadaptedVidPids[0]=="3554:FA09","FeedbackReport exposes deduplicated unadapted VID:PID priority list");

        // Default checked across all categories; respects manual user toggle across category switches
        using(var deviceForm=new FeedbackForm(unadaptedReport,true,false,delegate{},delegate{},Relay,new FakeHttp(),new FeedbackSession())){
            Check(deviceForm.SelectedCategory=="device"&&Find<CheckBox>(deviceForm,"IncludeAdaptationEvidence").Checked,"device category defaults IncludeAdaptationEvidence to checked");
            Find<ThemedSegments>(deviceForm,"Categories").GetOption("Category-ui").DoDefaultAction();
            Check(Find<CheckBox>(deviceForm,"IncludeAdaptationEvidence").Checked,"switching away from device keeps IncludeAdaptationEvidence checked by default when untouched");
            Find<ThemedSegments>(deviceForm,"Categories").GetOption("Category-device").DoDefaultAction();
            Check(Find<CheckBox>(deviceForm,"IncludeAdaptationEvidence").Checked,"switching back to device keeps IncludeAdaptationEvidence checked when untouched");
            Find<CheckBox>(deviceForm,"IncludeAdaptationEvidence").Checked=false;
            Find<ThemedSegments>(deviceForm,"Categories").GetOption("Category-battery").DoDefaultAction();
            Find<ThemedSegments>(deviceForm,"Categories").GetOption("Category-device").DoDefaultAction();
            Check(!Find<CheckBox>(deviceForm,"IncludeAdaptationEvidence").Checked,"manual user toggle is respected across subsequent category switches");
            deviceForm.Close();
        }
        FeedbackDraft.Clear();
        using(var otherForm=new FeedbackForm(unadaptedReport,false,false,delegate{},delegate{},Relay,new FakeHttp(),new FeedbackSession())){
            Check(otherForm.SelectedCategory=="other"&&Find<CheckBox>(otherForm,"IncludeAdaptationEvidence").Checked,"non-device category also defaults IncludeAdaptationEvidence to checked");
            otherForm.Close();
        }

        // Background collection + redaction + <= 20,000-char payload integration
        FeedbackDraft.Clear();
        var http=new FakeHttp();
        int uiThread=Thread.CurrentThread.ManagedThreadId;
        int collectorThread=-1;
        IList<string> seenPriorities=null;
        Func<int,IList<string>,string> fakeCollector=delegate(int budget,IList<string> prio){
            collectorThread=Thread.CurrentThread.ManagedThreadId;
            seenPriorities=prio;
            return "{\"schema\":1,\"compact\":true,\"total\":1,\"included\":1,\"omitted\":0,\"interfaces\":[{\"vid\":\"3554\",\"pid\":\"FA09\",\"up\":\"FF02\",\"prod\":\"INFI75 SN: PRIVATE-888 C:\\\\Users\\\\bob\\\\hid.txt\"}]}";
        };
        using(var form=new FeedbackForm(unadaptedReport,true,false,delegate{},delegate{},Relay,http,new FeedbackSession(),null,null,null,fakeCollector)){
            Show(form);
            Find<TextBox>(form,"Description").Text="设备连接后无法识别电量";
            Find<Button>(form,"SubmitFeedback").PerformClick();
            Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==Submitted;});
            Check(collectorThread!=-1&&collectorThread!=uiThread,"adaptation evidence collector executes off the UI thread during Submit");
            Check(seenPriorities!=null&&seenPriorities.Count==1&&seenPriorities[0]=="3554:FA09","Submit passes report.UnadaptedVidPids to collector");
            var body=UpdateJson.Read<Dictionary<string,object>>(http.Body,true);
            string diag=(string)body["diagnostics"];
            Check(diag!=null&&diag.Length<=20000&&diag.Contains(unadaptedReport.FullText)&&diag.Contains(AdaptationEvidence.SectionHeader)&&diag.Contains("\"vid\":\"3554\",\"pid\":\"FA09\""),"submitted diagnostics merge base report and compact adaptation JSON within 20,000 chars");
            Check(!diag.Contains("PRIVATE-888")&&!diag.Contains("bob"),"submitted adaptation JSON leaks zero serials or raw file paths");
            form.Close();
        }
        FeedbackDraft.Clear();
    }
    static void WorkerRecoveryClockRollbackAndNullGuards(){
        // 1. FeedbackRelay.Endpoint and FeedbackInput.Prefix null/bounds guards
        bool nullEndpointRejected=false;
        try{FeedbackRelay.Endpoint(null);}catch(ArgumentException){nullEndpointRejected=true;}
        Check(nullEndpointRejected,"FeedbackRelay.Endpoint throws ArgumentException on null address");
        Check(FeedbackInput.Prefix(null,5)==""&&FeedbackInput.Prefix("abc",0)==""&&FeedbackInput.Prefix("abc",10)=="abc","FeedbackInput.Prefix handles null, zero, and overlong lengths safely");

        // 2. FeedbackSession.NeedsConfirmation honors -5s NTP jitter tolerance and recovers on backward rollback
        DateTime fakeNow=new DateTime(2026,12,11,8,0,0,DateTimeKind.Utc);
        var session=new FeedbackSession(delegate{return fakeNow;});
        session.MarkSuccess();
        Check(session.NeedsConfirmation,"NeedsConfirmation is true immediately after MarkSuccess");
        fakeNow=fakeNow.AddSeconds(-3);
        Check(session.NeedsConfirmation,"NeedsConfirmation tolerates small -3s NTP clock jitter");
        fakeNow=fakeNow.AddMinutes(-30);
        Check(!session.NeedsConfirmation,"NeedsConfirmation clears on backward clock rollback instead of sticking until clock catches up");

        // 2b. FeedbackClient tolerates null FeedbackSession and null transport response without throwing NRE
        var nullRespClient=new FeedbackClient(Relay,new FakeHttp {Reply=delegate{return null;}},null,20000);
        var nullRespResult=nullRespClient.Submit("other","测试空响应与空会话的容错处理",null,CancellationToken.None);
        Check(nullRespResult.Kind==FeedbackResultKind.Unavailable&&nullRespResult.Failure==FeedbackFailure.Connection,"FeedbackClient handles null session and null transport response cleanly");

        // 2c. FeedbackForm guards null report across CreateDiagnosticsDialog, CopyReport, and OpenBrowser
        using(var nullReportForm=new FeedbackForm(null,true,false,delegate{},delegate{},Relay,new FakeHttp(),new FeedbackSession())){
            using(var diagDlg=nullReportForm.CreateDiagnosticsDialog()){
                Check(diagDlg!=null,"CreateDiagnosticsDialog handles null report without throwing");
            }
            Find<TextBox>(nullReportForm,"Description").Text="测试空报告句柄下的复制和浏览器回退";
            typeof(FeedbackForm).GetMethod("CopyReport",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(nullReportForm,null);
            Check(Find<Label>(nullReportForm,"FeedbackStatus").Text.Contains("无法复制"),"CopyReport handles null report gracefully");
            typeof(FeedbackForm).GetMethod("OpenBrowser",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(nullReportForm,null);
            Check(Find<Label>(nullReportForm,"FeedbackStatus").Text.Contains("不可用"),"OpenBrowser handles null report gracefully");
        }

        // 3. FeedbackForm.SetStatus(null) and Submit() unexpected collector exception recovery
        FeedbackDraft.Clear();
        var http=new FakeHttp();
        Func<int,IList<string>,string> throwingCollector=delegate(int budget,IList<string> prio){throw new InvalidOperationException("collector boom");};
        using(var form=new FeedbackForm(Report(),true,false,delegate{},delegate{},Relay,http,new FeedbackSession(),null,null,null,throwingCollector)){
            Show(form);
            typeof(FeedbackForm).GetMethod("SetStatus",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(form,new object[]{null});
            Check(!Find<Label>(form,"FeedbackStatus").Visible,"SetStatus(null) hides status cleanly without throwing");
            Find<TextBox>(form,"Description").Text="这是一条用于测试反馈窗体异常恢复的描述";
            var submitBtn=Find<Button>(form,"SubmitFeedback");
            submitBtn.PerformClick();
            Pump(delegate{return submitBtn.Enabled&&Find<Label>(form,"FeedbackStatus").Text.Contains("提交失败");});
            Check(submitBtn.Enabled&&Find<Button>(form,"BrowserFallback").Visible,"unexpected worker exception in FeedbackForm.Submit recovers UI and surfaces browser fallback instead of crashing");
            form.Close();
        }
        FeedbackDraft.Clear();
    }
    static int DraftChild(string operation) {
        if(operation=="write") {
            using(var bitmap=new Bitmap(2,2))using(var ms=new MemoryStream()) {
                bitmap.Save(ms,System.Drawing.Imaging.ImageFormat.Png);byte[] data=ms.ToArray();
                using(var image=new FeedbackImageAttachment("image/png",Convert.ToBase64String(data),data.Length,2,2,"test",new Bitmap(bitmap)))
                    FeedbackDraft.SaveIfChanged("other","跨重启的反馈草稿",false,"bug",2,17,new[]{image});
            }
            return File.Exists(FeedbackDraft.DraftPath)?0:1;
        }
        FeedbackDraft.LoadFromDisk();
        if(operation=="read")return FeedbackDraft.Description=="跨重启的反馈草稿"&&!FeedbackDraft.Diagnostics&&FeedbackDraft.ComparisonDifference==17&&FeedbackDraft.HasImages?0:2;
        FeedbackDraft.Clear();return File.Exists(FeedbackDraft.DraftPath)?3:0;
    }
    static void DiskDraftPersistence() {
        FeedbackDraft.Clear();
        foreach(string operation in new[]{"write","read","clear"}) {
            var start=new System.Diagnostics.ProcessStartInfo {FileName=Application.ExecutablePath,Arguments="--draft-"+operation,UseShellExecute=false,CreateNoWindow=true};
            using(var child=System.Diagnostics.Process.Start(start)) {
                bool exited=child.WaitForExit(5000);if(!exited)child.Kill();
                Check(exited&&child.ExitCode==0,"independent process draft "+operation);
            }
        }
        File.WriteAllText(FeedbackDraft.DraftPath,"broken JSON");FeedbackDraft.LoadFromDisk();
        Check(FeedbackDraft.Category==null,"corrupt JSON does not create a draft");
        using(var stream=new FileStream(FeedbackDraft.DraftPath,FileMode.Create))stream.SetLength(3*1024*1024+1);
        FeedbackDraft.LoadFromDisk();Check(FeedbackDraft.Category==null,"oversized draft is rejected before reading");FeedbackDraft.Clear();
        using(var form=Form(new FakeHttp())) {
            Check(form.ShowInTaskbar,"feedback remains discoverable in taskbar");
            form.Show();Find<TextBox>(form,"Description").Text="输入时持久化反馈草稿";
            Pump(delegate{return File.Exists(FeedbackDraft.DraftPath);});
            Find<Button>(form,"SubmitFeedback").PerformClick();
            Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==Submitted;});
            Check(!File.Exists(FeedbackDraft.DraftPath),"successful submission removes disk draft");form.Close();
        }
        FeedbackDraft.Clear();
    }
    static void DraftReparseAtomicAndTimerDispose() {
        FeedbackDraft.Clear();
        string prevDir=Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
        string root=Path.Combine(Path.GetTempPath(),"mf-feedback-draft-"+Guid.NewGuid().ToString("N"));
        string realDir=Path.Combine(root,"real");
        string junctionDir=Path.Combine(root,"link");
        string normalDir=Path.Combine(root,"normal");
        string dirTargetDir=Path.Combine(root,"dirtarget");
        try {
            Directory.CreateDirectory(realDir);
            Directory.CreateDirectory(normalDir);
            Directory.CreateDirectory(dirTargetDir);
            string sentinelDraft="{\"Category\":\"other\",\"Description\":\"来自联接目标的哨兵草稿\",\"Diagnostics\":true}";
            string realDraftFile=Path.Combine(realDir,"feedback-draft.json");
            File.WriteAllText(realDraftFile,sentinelDraft);

            var mklink=new System.Diagnostics.ProcessStartInfo {
                FileName="cmd.exe",
                Arguments="/c mklink /J \""+junctionDir+"\" \""+realDir+"\"",
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true
            };
            using(var proc=System.Diagnostics.Process.Start(mklink)) {
                proc.WaitForExit(5000);
                Check(proc.ExitCode==0&&Directory.Exists(junctionDir),"created NTFS junction for FeedbackDraft reparse test");
            }

            // 1. Ancestor NTFS directory junction (e.g. moved AppData) still allows LoadFromDisk (including shared-open), Persist, and Clear
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR",junctionDir);
            using(var sharedHold=new FileStream(realDraftFile,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)) {
                FeedbackDraft.LoadFromDisk();
                Check(FeedbackDraft.Category=="other"&&FeedbackDraft.Description=="来自联接目标的哨兵草稿","LoadFromDisk reads draft through ancestor NTFS junction even while shared-open");
            }
            FeedbackDraft.SaveIfChanged("other","经联接目录更新后的草稿内容",true,"other");
            Check(Directory.GetFiles(realDir,"*.tmp").Length==0,"Persist leaves no .tmp files inside junction target");
            FeedbackDraft.Clear();
            Check(!File.Exists(realDraftFile),"Clear deletes regular draft file through ancestor NTFS junction");

            // 2. Directory at DraftPath is rejected safely on load/persist/clear
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR",dirTargetDir);
            string dirAtDraft=Path.Combine(dirTargetDir,"feedback-draft.json");
            Directory.CreateDirectory(dirAtDraft);
            FeedbackDraft.LoadFromDisk();
            Check(FeedbackDraft.Category==null,"LoadFromDisk ignores directory at DraftPath");
            FeedbackDraft.SaveIfChanged("other","目标为目录时安全放弃写入",true,"other");
            Check(Directory.Exists(dirAtDraft)&&Directory.GetFiles(dirTargetDir,"*.tmp").Length==0,"Persist cleans up temp file when DraftPath is a directory");
            FeedbackDraft.Clear();
            Check(Directory.Exists(dirAtDraft),"Clear does not delete directory at DraftPath");

            // 3. Normal atomic persist leaves zero .tmp files and round-trips cleanly
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR",normalDir);
            FeedbackDraft.Clear();
            FeedbackDraft.SaveIfChanged("other","正常原子落盘草稿内容",true,"other");
            Check(File.Exists(FeedbackDraft.DraftPath),"normal atomic persist writes feedback-draft.json");
            Check(Directory.GetFiles(normalDir,"*.tmp").Length==0,"normal atomic persist leaves no .tmp files");
            FeedbackDraft.Clear();
            Check(!File.Exists(FeedbackDraft.DraftPath),"normal Clear deletes regular draft file");

            // 4. Disposing an unshown FeedbackForm stops & disposes draftTimer so late tick cannot fire
            var form=Form(new FakeHttp());
            var desc=Find<TextBox>(form,"Description");
            desc.Text="未展示窗体直接释放时的草稿输入";
            var timerField=typeof(FeedbackForm).GetField("draftTimer",BindingFlags.Instance|BindingFlags.NonPublic);
            var disposedField=typeof(FeedbackForm).GetField("draftTimerDisposed",BindingFlags.Instance|BindingFlags.NonPublic);
            var timer=(System.Windows.Forms.Timer)timerField.GetValue(form);
            Check(timer.Enabled,"InputChanged arms draftTimer on unshown form");
            form.Dispose();
            Check(!timer.Enabled&&(bool)disposedField.GetValue(form),"Dispose(bool) stops and disposes draftTimer even when FormClosed never ran");
            var sw=System.Diagnostics.Stopwatch.StartNew();
            while(sw.ElapsedMilliseconds<500){Application.DoEvents();System.Threading.Thread.Sleep(15);}
            Check(FeedbackDraft.Category==null&&!File.Exists(FeedbackDraft.DraftPath),"disposed unshown form never fires late SaveDraft tick");
        } finally {
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR",prevDir);
            FeedbackDraft.Clear();
            try { if(Directory.Exists(junctionDir))Directory.Delete(junctionDir,false); } catch (Exception ex) { SafeDiagnostic.Transition("feedback_draft_test","cleanup_link:"+ex.GetType().Name); }
            try { if(Directory.Exists(root))Directory.Delete(root,true); } catch (Exception ex) { SafeDiagnostic.Transition("feedback_draft_test","cleanup_root:"+ex.GetType().Name); }
        }
    }
    static void LocalPrecheckNonBlocking(){
        string root=Path.Combine(Path.GetTempPath(),"mf-precheck-"+Guid.NewGuid().ToString("N"));
        string dataDir=Path.Combine(root,"data");
        string appRoot=Path.Combine(root,"app");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(appRoot,".github","triage"));
        Directory.CreateDirectory(Path.Combine(appRoot,"engine"));
        try{
            File.WriteAllText(Path.Combine(dataDir,"update-state.json"),
                "{\"AvailableRelease\":{\"tag_name\":\"v2.2.0\",\"draft\":false,\"prerelease\":false,\"body\":\"fix\"}}",
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(appRoot,".github","triage","device-status.json"),
                "{\"schema\":1,\"devices\":{\"1532:0577\":{\"status\":\"beta\",\"version\":\"2.1.0\",\"note\":\"BlackShark V3 Pro known note\"}}}",
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(appRoot,"engine","compatibility.json"),
                "{\"schema\":1,\"nativeProfiles\":[{\"match\":{\"vendorId\":\"03F0\",\"productId\":\"098D\"},\"driverCoexistence\":\"NGENUITY may occupy HID\"}],\"readers\":[]}",
                new UTF8Encoding(false));

            var rep=new FeedbackReport("2.0.9","Windows 11",new[]{new WirelessDevice {Name="Razer BlackShark",Kind="headset",Provider="razer",Percent=70}},new SuppressedDevice[0],new[]{new UnadaptedDevice {VendorId=0x1532,ProductId=0x0577,Product="Razer 1532:0577"}},new ReaderHealth[0],new string[0]);
            var findings=FeedbackPrecheck.Evaluate("2.0.9",dataDir,appRoot,rep,"My Razer Synapse device 1532:0577 has issue");
            bool hasOutdated=false,hasStatus=false,hasDriver=false;
            for(int i=0;i<findings.Length;i++){
                if(findings[i].Kind==FeedbackPrecheckKind.OutdatedVersion)hasOutdated=true;
                if(findings[i].Kind==FeedbackPrecheckKind.DeviceStatus)hasStatus=true;
                if(findings[i].Kind==FeedbackPrecheckKind.DriverConflict)hasDriver=true;
            }
            Check(hasOutdated&&hasStatus&&hasDriver,"FeedbackPrecheck detects outdated version, device-status VID:PID and driver conflict hints");

            // Non-blocking contract: even with all precheck findings shown, submit button stays enabled and submits in 1 click!
            var http=new FakeHttp();
            using(var form=new FeedbackForm(rep,false,false,delegate{},delegate{},Relay,http,new FeedbackSession(),delegate{return true;},null,null,null,null,dataDir,appRoot,"2.0.9")){
                form.Opacity=0;form.Show();Application.DoEvents();
                var desc=Find<TextBox>(form,"Description");
                desc.Text="Razer 1532:0577 电量异常排查测试";
                form.RefreshPrecheck();Application.DoEvents();
                var card=Find<Control>(form,"FeedbackPrecheckCard");
                var body=Find<Label>(form,"FeedbackPrecheckBody");
                var submit=Find<Button>(form,"SubmitFeedback");
                Check(card.Visible&&body.Text.Contains("2.2.0")&&body.Text.Contains("1532:0577"),"FeedbackForm displays concise precheck card with version and device status hints");
                var comparison=Find<Control>(form,"FeedbackComparison");var rows=(TableLayoutPanel)card.Parent;
                Check(rows==comparison.Parent&&rows.RowCount==6&&rows.RowStyles.Count==6&&rows.GetRow(comparison)==4&&rows.GetRow(card)==5,"battery comparison and precheck card use separate rows");
                form.RefreshPrecheck();Application.DoEvents();
                Check(card.Visible&&(!comparison.Visible||!card.Bounds.IntersectsWith(comparison.Bounds)),"precheck card never overlaps the battery comparison");
                var images=Find<Control>(form,"FeedbackImagesCard");var noticeCard=Find<Control>(form,"FeedbackNoticeCard");
                Check(images.Height>=images.GetPreferredSize(new Size(images.Width,0)).Height&&noticeCard.Height>=noticeCard.GetPreferredSize(new Size(noticeCard.Width,0)).Height&&card.Bottom<=rows.ClientSize.Height,"add-image row and privacy notice keep their full height with the precheck card shown");
                var themedSubmit=(ThemedButton)submit;string typed=desc.Text;
                desc.Text="";Check(submit.Enabled&&themedSubmit.Softened&&themedSubmit.FillFor(false,false)==form.Theme.Track,"empty description softens submit without disabling it");
                desc.Text=typed;Check(!themedSubmit.Softened&&themedSubmit.FillFor(false,false)==form.Theme.Selected,"typing restores the primary submit button");
                form.RefreshPrecheck();
                Check(submit.Enabled&&submit.Text=="仍要提交反馈","bottom-right submit button switches to non-blocking '仍要提交反馈' and remains enabled");
                submit.PerformClick();
                Pump(delegate{return Find<Label>(form,"FeedbackStatus").Text==Submitted;});
                Check(http.Calls==1,"precheck hints NEVER block or lock normal one-click feedback submission");
                form.Close();
            }
        }finally{
            try{if(Directory.Exists(root))Directory.Delete(root,true);}catch(Exception ex){SafeDiagnostic.Transition("feedback_precheck_test","cleanup:"+ex.GetType().Name);}
        }
    }

    static bool HasCjk(string text){
        if(String.IsNullOrEmpty(text))return false;
        foreach(char c in text)if((c>='\u3400'&&c<='\u4dbf')||(c>='\u4e00'&&c<='\u9fff'))return true;
        return false;
    }
    static void DraftDpapiEncryptionAndLegacyUpgrade(){
        FeedbackDraft.Clear();
        string prevDir=Environment.GetEnvironmentVariable("MYFINDER_DATA_DIR");
        string root=Path.Combine(Path.GetTempPath(),"mf-draft-dpapi-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR",root);
            string secretText="我的敏感反馈正文 SECRET-DRAFT-987654";
            string imgB64;
            using(var bmp=new Bitmap(4,4))using(var ms=new MemoryStream()){
                bmp.Save(ms,System.Drawing.Imaging.ImageFormat.Png);
                byte[] imgBytes=ms.ToArray();
                imgB64=Convert.ToBase64String(imgBytes);
                using(var att=new FeedbackImageAttachment("image/png",imgB64,imgBytes.Length,4,4,"shot.png",new Bitmap(bmp))){
                    FeedbackDraft.SaveIfChanged("other",secretText,false,"other",2,19,new[]{att});
                }
            }
            string draftPath=FeedbackDraft.DraftPath;
            Check(File.Exists(draftPath),"DPAPI draft file created");
            byte[] diskBytes=File.ReadAllBytes(draftPath);
            Check(FeedbackDraft.HasDpapiHeader(diskBytes),"DPAPI draft starts with MFDRFT1 header");
            string diskUtf8=Encoding.UTF8.GetString(diskBytes);
            Check(!diskUtf8.Contains("SECRET-DRAFT-987654")&&!diskUtf8.Contains("我的敏感反馈正文"),"DPAPI draft file contains no plaintext description");
            Check(!diskUtf8.Contains(imgB64.Substring(0,Math.Min(24,imgB64.Length))),"DPAPI draft file contains no plaintext base64 image data");

            // Clear in-memory fields without deleting the file, then reload from disk.
            typeof(FeedbackDraft).GetField("Category",BindingFlags.Static|BindingFlags.NonPublic).SetValue(null,null);
            typeof(FeedbackDraft).GetField("Description",BindingFlags.Static|BindingFlags.NonPublic).SetValue(null,null);
            FeedbackDraft.LoadFromDisk();
            Check(FeedbackDraft.Description==secretText&&!FeedbackDraft.Diagnostics&&FeedbackDraft.ComparisonChoice==2&&FeedbackDraft.ComparisonDifference==19&&FeedbackDraft.HasImages,"DPAPI draft reloads all text, flags, comparison and image losslessly");

            // Backward compatibility: legacy plaintext JSON loads and auto-upgrades to DPAPI on next save.
            FeedbackDraft.Clear();
            string legacyJson="{\"Category\":\"battery\",\"Description\":\"旧版明文草稿 LEGACY-PLAIN-123\",\"EntryCategory\":\"other\",\"Diagnostics\":true,\"ComparisonChoice\":0,\"ComparisonDifference\":0}";
            File.WriteAllText(draftPath,legacyJson,new UTF8Encoding(false));
            FeedbackDraft.LoadFromDisk();
            Check(FeedbackDraft.Category=="battery"&&FeedbackDraft.Description=="旧版明文草稿 LEGACY-PLAIN-123","legacy plaintext JSON draft loads cleanly");
            FeedbackDraft.SaveIfChanged(FeedbackDraft.Category,FeedbackDraft.Description,true,"other");
            byte[] upgradedBytes=File.ReadAllBytes(draftPath);
            Check(FeedbackDraft.HasDpapiHeader(upgradedBytes)&&!Encoding.UTF8.GetString(upgradedBytes).Contains("LEGACY-PLAIN-123"),"next save upgrades legacy plaintext draft to DPAPI ciphertext");

            // Fail-closed: if DPAPI protection throws, never write plaintext or leave .tmp files.
            FeedbackDraft.Clear();
            var prevOverride=FeedbackDraft.DpapiProtectOverride;
            try{
                FeedbackDraft.DpapiProtectOverride=delegate{throw new System.Security.Cryptography.CryptographicException("simulated failure");};
                FeedbackDraft.SaveIfChanged("ui","绝不应以明文落盘 SECRET-FAIL-CLOSED",true,"other");
                Check(!File.Exists(draftPath),"DPAPI failure never falls back to writing plaintext draft");
                Check(Directory.GetFiles(root,"*.tmp").Length==0,"DPAPI failure leaves no temp files");
            }finally{
                FeedbackDraft.DpapiProtectOverride=prevOverride;
            }
        }finally{
            Environment.SetEnvironmentVariable("MYFINDER_DATA_DIR",prevDir);
            FeedbackDraft.Clear();
            try{if(Directory.Exists(root))Directory.Delete(root,true);}catch(Exception ex){SafeDiagnostic.Transition("feedback_draft_test","dpapi_cleanup:"+ex.GetType().Name);}
        }
    }
    static void CustomRelayClientPreRedaction(){
        string ghTok="ghp_"+"1234567890abcdefghijklmnop";
        string skTok="sk-"+"testsecret987654";
        string supTok="MF-SUP1."+"deadbeef.sigtoken";
        string bearerTok="tok_secret_value_12345";
        string desc="Device issue "+ghTok+" and "+skTok;
        string diag="Authorization: Bearer "+bearerTok+"\r\nCode: "+supTok+"\r\nNormal: Mouse 72%";

        // Custom relay client Submit must pre-redact both description and diagnostics.
        var http=new FakeHttp();
        var client=new FeedbackClient("https://custom-relay.invalid/svc",http,new FeedbackSession());
        var res=client.Submit("device",desc,diag,CancellationToken.None);
        Check(res.Kind==FeedbackResultKind.Success&&http.Calls==1,"custom relay submit succeeds with fake transport");
        var customFields=UpdateJson.Read<Dictionary<string,object>>(http.Body,true);
        string sentDesc=(string)customFields["description"];
        string sentDiag=(string)customFields["diagnostics"];
        Check(!sentDesc.Contains(ghTok)&&!sentDesc.Contains(skTok)&&sentDesc.Contains("[redacted-token]"),"custom relay redacts sensitive tokens in description");
        Check(!sentDiag.Contains(bearerTok)&&!sentDiag.Contains(supTok)&&sentDiag.Contains("[redacted-token]")&&sentDiag.Contains("Normal: Mouse 72%"),"custom relay redacts sensitive tokens in diagnostics while preserving normal text");

        // Direct CreateForRelay matches Submit policy; official relay keeps default non-redacting payload path.
        var shippedFields=UpdateJson.Read<Dictionary<string,object>>(FeedbackPayload.CreateForRelay(FeedbackRelay.Url,"device",desc,diag),true);
        Check(((string)shippedFields["description"]).Contains(ghTok),"shipped relay CreateForRelay keeps original description");
        var customDirect=UpdateJson.Read<Dictionary<string,object>>(FeedbackPayload.CreateForRelay("https://thirdparty.invalid","device",desc,diag),true);
        Check(!((string)customDirect["description"]).Contains(ghTok)&&!((string)customDirect["diagnostics"]).Contains(bearerTok),"custom relay CreateForRelay pre-redacts before sending");
    }
    static void EnglishLocalizationNoCjkLeak(){
        FeedbackDraft.Clear();
        try{
            Localization.SetLanguage("en-US");
            foreach(string cat in new[]{"device","battery","ui","other"}){
                Check(!HasCjk(FeedbackInput.CategoryLabel(cat)),"en-US category label has no CJK: "+cat);
            }
            Check(!HasCjk(FeedbackInput.ComparisonQuestionText),"en-US comparison question has no CJK");
            Check(!HasCjk(FeedbackInput.WithComparison("Mouse battery mismatch",1,0)),"en-US comparison agree has no CJK");
            Check(!HasCjk(FeedbackInput.WithComparison("Mouse battery mismatch",2,15)),"en-US comparison diff has no CJK");
            Check(!HasCjk(FeedbackInput.WithComparison("Mouse battery mismatch",3,0)),"en-US comparison unavailable has no CJK");
            Check(!HasCjk(FeedbackPayload.LimitDiagnostics(new string('A',20050))),"en-US truncation marker has no CJK");

            var browserSub=new FeedbackBrowserSubmission("body","https://example.invalid",true);
            Check(!HasCjk(browserSub.Open(delegate{},delegate{})),"en-US browser submission notice has no CJK");
            var webSub=new FeedbackBrowserSubmission("body","https://example.invalid",false);
            Check(!HasCjk(webSub.Open(delegate{throw new IOException("no clip");},delegate{throw new IOException("no browser");})),"en-US web submission error notice has no CJK");

            using(var form=Form(new FakeHttp())){
                form.Opacity=0;form.Show();Application.DoEvents();
                Check(!HasCjk(form.Text),"en-US FeedbackForm title has no CJK");
                foreach(string name in new[]{"SubmitFeedback","CancelFeedback","BrowserFallback","CopyFeedbackReport","ViewIssue","MyFeedback","FeedbackNotice","FeedbackRemaining"}){
                    Check(!HasCjk(Find<Control>(form,name).Text),"en-US control "+name+" has no CJK");
                }
                Check(!HasCjk(Find<CheckBox>(form,"IncludeDiagnostics").Text)&&!HasCjk(Find<CheckBox>(form,"IncludeAdaptationEvidence").Text),"en-US checkboxes have no CJK");
                Find<Button>(form,"SubmitFeedback").PerformClick();Application.DoEvents();
                Check(!HasCjk(Find<Label>(form,"FeedbackStatus").Text),"en-US short description validation error has no CJK");
                using(var diag=form.CreateDiagnosticsDialog())Check(!HasCjk(diag.Text),"en-US diagnostics dialog title has no CJK");
                using(var adapt=form.CreateAdaptationEvidenceDialog(false))Check(!HasCjk(adapt.Text),"en-US adaptation dialog title has no CJK");
                form.Close();
            }
        }finally{
            Localization.SetLanguage("zh-CN");
            FeedbackDraft.Clear();
        }
    }
    [STAThread] static int Main(string[] args){
        if(args.Length==1&&args[0].StartsWith("--draft-",StringComparison.Ordinal))return DraftChild(args[0].Substring(8));
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);NativeDisplay.EnableDpiAwareness();Application.EnableVisualStyles();
        if(args.Length==1&&args[0]=="--fit-only"){
            Run("small work area feedback states",SmallWorkAreaStates);
            Run("native bounds after submission",NativeBoundsAfterSubmission);
            Console.WriteLine(checks+" feedback fit checks, "+failures+" failed groups");return failures==0?0:1;
        }
        Run("disk draft cross-process persistence and taskbar",DiskDraftPersistence);
        Run("disk draft reparse/atomic safety and unshown timer dispose",DraftReparseAtomicAndTimerDispose);
        Run("shipped relay configuration",RelayConfiguration);Run("validation and defaults",Validation);Run("exact payload and HTTP policy",PayloadAndPolicy);Run("HTTP failure boundaries",Failures);Run("cancellation during send and read",Cancellation);Run("browser fallback",BrowserFallback);Run("success and repeat confirmation",SuccessAndRepeat);Run("draft and deactivation",DraftAndDeactivation);Run("diagnostic preview and DPI bounds",delegate{PreviewAndLayout(args.Length>0?args[0]:null);});
        Run("modal dismissal and selected feedback navigation",ModalHistoryNavigation);
        Run("short description click",ShortDescriptionClick);
        Run("failure status and report copy",FailureStatusAndCopy);
        Run("small work area feedback states",SmallWorkAreaStates);
        Run("native bounds after submission",NativeBoundsAfterSubmission);
        Run("adaptation evidence attachment defaults, redaction and budget",AdaptationEvidenceAttachment);
        Run("worker recovery, clock rollback and null guards",WorkerRecoveryClockRollbackAndNullGuards);
        Run("local precheck hints and non-blocking submit",LocalPrecheckNonBlocking);
        Run("DPAPI draft encryption, legacy upgrade and fail-closed guard",DraftDpapiEncryptionAndLegacyUpgrade);
        Run("custom relay client pre-redaction",CustomRelayClientPreRedaction);
        Run("en-US feedback form localization has no CJK leaks",EnglishLocalizationNoCjkLeak);
        Console.WriteLine(checks+" feedback checks, "+failures+" failed groups; no network or real clipboard/browser/configuration");return failures==0?0:1;
    }
}
