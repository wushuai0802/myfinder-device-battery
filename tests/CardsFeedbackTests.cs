using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Offline snapshots and injected clipboard/browser only.
static class CardsFeedbackTests {
    static int checks;
    const string A="device-aaaaaaaaaaaaaaaaaaaaaaaa",B="device-bbbbbbbbbbbbbbbbbbbbbbbb";
    static void Check(bool value,string message){if(!value)throw new Exception("FAIL: "+message);checks++;}
    static object Call(object owner,string name,params object[] args){return owner.GetType().GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public).Invoke(owner,args);}
    static WirelessDevice Device(string id,string name){return new WirelessDevice {Id=id,Name=name,Kind="mouse",Provider="logitech",Percent=10,Fresh=true,Online=true,ConnectionState="connected",MeasurementState="current",ConfirmedAtUtc=DateTime.UtcNow.ToString("o"),PhysicalId=id};}
    static void Apply(TrayContext owner,WirelessSnapshot value){Call(owner,"ApplyWireless",value,false);}
    static string Decode(string url){return Uri.UnescapeDataString(url.Substring(url.IndexOf("&diagnostics=",StringComparison.Ordinal)+13));}
    static WirelessSnapshot HealthSnapshot(string entries,string errors="[]"){
        var snapshot=GenericBatteryWorker.Parse("{\"schema\":2,\"nativeMousePresent\":false,\"devices\":[],\"health\":["+entries+"],\"errors\":"+errors+"}");
        Check(String.IsNullOrEmpty(snapshot.Error),"health fixture passes the real worker parser");return snapshot;
    }
    static void CheckFooter(TrayContext owner,string text,bool failure){
        var layout=WirelessLayout.Build(owner,0,1000);
        float textRight=PopupPages.WirelessFooterWidth(layout);
        var surface=VisualDesign.FooterSurfaceRect(layout.Footer);
        foreach(bool dark in new[]{false,true})using(var actual=new Bitmap(layout.Size.Width,layout.Size.Height))using(var expected=new Bitmap(layout.Size.Width,layout.Size.Height))using(var opposite=new Bitmap(layout.Size.Width,layout.Size.Height)){
            using(var g=Graphics.FromImage(actual))CompactRenderer.PaintWireless(g,owner,layout,dark,new PanelFeedback());
            foreach(bool wrongStyle in new[]{false,true})using(var g=Graphics.FromImage(wrongStyle?opposite:expected)){
                g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;g.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                typeof(CompactRenderer).GetMethod("DrawFooterCard",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,new object[]{g,layout.Footer,dark,layout.ReaderNotice});
                typeof(CompactRenderer).GetMethod("DrawSync",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,new object[]{g,text,layout.Footer,textRight,dark,wrongStyle?!failure:failure,new PanelFeedback()});
            }
            bool matches=true,styleDiffers=false;
            for(int y=(int)surface.Top+2;y<(int)surface.Bottom-2;y++)for(int x=6;x<(int)textRight;x++){
                if(actual.GetPixel(x,y)!=expected.GetPixel(x,y))matches=false;
                if(expected.GetPixel(x,y)!=opposite.GetPixel(x,y))styleDiffers=true;
            }
            Check(matches&&styleDiffers,"wireless footer shows the expected text using "+(failure?"failure":"normal")+" styling, dark="+dark);
        }
    }
    static void CheckHealthPresentation(TrayContext owner,int failures,int idle){
        string failed=failures>0?"部分读取暂不可用（"+failures+"项）":null;
        string sleeping=idle>0&&failures==0?idle+" 台设备暂未取得读数":null;
        Check(owner.GenericFailureCount==failures&&owner.GenericIdleCount==idle,"idle and failed readers are counted separately");
        Check(owner.GenericHealthSummary==failed&&owner.GenericIdleSummary==sleeping,"only failures populate reader health and take precedence over idle");
        Check(owner.DiagnosticSummary().Contains("\r\n读取健康："+(failed??sleeping??"正常")+"\r\n"),"diagnostic health text distinguishes idle from failure");
        Check(owner.BuildStatusJson().Contains("\"readerHealth\":\""+(failed??"")+"\",\"readerFailures\":"+failures+",\"readerIdle\":"+idle+","),"status JSON keeps reader health/failures separate from idle");
        string reason=failed!=null?"部分读取器暂不可用":sleeping!=null?"设备暂未取得读数":"尚未连接兼容设备";
        Check(WirelessLayout.EmptyReason(owner,false)==reason,"missing-device explanation distinguishes idle from failure");
        CheckFooter(owner,failed??sleeping??"暂无可读取电量的设备",failures>0);
    }
    static void ReaderHealthStates(TrayContext owner){
        owner.Headset=null;owner.Audio=null;
        var keyboard=Device(A,"ROG keyboard");keyboard.Kind="keyboard";keyboard.Provider="asus_keyboard";
        var unpaired=HealthSnapshot("{\"provider\":\"asus_omni\",\"state\":\"unavailable\",\"reason\":\"no_measurement\",\"deviceCount\":0}");
        unpaired.Devices=new[]{keyboard};Apply(owner,unpaired);
        Check(owner.GenericIdleCount==0&&owner.GenericFailureCount==0,"OMNI with only a keyboard must not count the unpaired mouse as idle");
        var mouse=Device(B,"ROG mouse");mouse.Provider="asus_omni";
        unpaired.Devices=new[]{keyboard,mouse};Apply(owner,unpaired);
        Check(owner.GenericIdleCount==1&&owner.GenericFailureCount==0,"an existing OMNI mouse card still counts as idle");
        unpaired.Health[0].Scope="device";unpaired.Health[0].PhysicalId=A;Apply(owner,unpaired);
        Check(owner.GenericIdleCount==0,"a card from the same reader on a different physical device does not count");
        const string idle="{\"provider\":\"vgn\",\"state\":\"unavailable\",\"reason\":\"no_measurement\",\"deviceCount\":1}";
        var snapshot=HealthSnapshot(idle);Check(snapshot.Health[0].Reason=="no_measurement","worker preserves the no_measurement reason");
        Apply(owner,snapshot);CheckHealthPresentation(owner,0,1);
        Apply(owner,HealthSnapshot(idle+","+idle));CheckHealthPresentation(owner,0,2);
        foreach(string entry in new[]{"{\"state\":\"unavailable\"}","{\"state\":\"unavailable\",\"reason\":\"no_matched_model\"}","{\"state\":\"error\",\"reason\":\"no_measurement\"}","{\"state\":\"timeout\",\"reason\":\"no_measurement\"}","{\"state\":\"backoff\",\"reason\":\"no_measurement\"}"}){
            Apply(owner,HealthSnapshot(entry));CheckHealthPresentation(owner,1,0);
        }
        Apply(owner,HealthSnapshot(idle+",{\"state\":\"timeout\"}"));CheckHealthPresentation(owner,1,1);
        Apply(owner,HealthSnapshot(idle,"[\"vgn: timeout\"]"));CheckHealthPresentation(owner,1,1);
        Apply(owner,HealthSnapshot("{\"state\":\"unavailable\"},{\"state\":\"error\"},{\"state\":\"timeout\"},{\"state\":\"backoff\"},"+idle));CheckHealthPresentation(owner,4,1);
        string longest=new string('a',48);Check(HealthSnapshot("{\"state\":\"unavailable\",\"reason\":\""+longest+"\"}").Health[0].Reason==longest,"reason tokens accept the bounded character set");
        foreach(string reason in new[]{"no_measurement\\n","no_measurement/path","NO_MEASUREMENT","休眠",new string('a',49)}){
            snapshot=HealthSnapshot("{\"state\":\"unavailable\",\"reason\":\""+reason+"\"}");
            Check(snapshot.Health[0].Reason==null,"invalid reason is rejected rather than normalized to idle");Apply(owner,snapshot);CheckHealthPresentation(owner,1,0);
        }
        Apply(owner,HealthSnapshot(idle));
        Apply(owner,GenericBatteryWorker.Parse("{\"schema\":2,\"error\":\"fixture failure\"}"));
        Check(owner.GenericIdleSummary==null&&owner.GenericIdleCount==0&&!String.IsNullOrEmpty(owner.GenericError),"worker failure clears stale idle state");
        CheckFooter(owner,"读取组件暂不可用",true);
        Apply(owner,HealthSnapshot("{\"state\":\"ok\"},{\"state\":\"unsupported\"},{\"state\":\"no_devices\"},{\"state\":\"deferred\",\"reason\":\"round_budget\"}"));CheckHealthPresentation(owner,0,0);
        var manyHealth=new List<string>();
        for(int i=0;i<94;i++)manyHealth.Add("{\"provider\":\"idle_"+i+"\",\"state\":\"no_devices\"}");
        manyHealth.Add("{\"provider\":\"vgn_v4_keyboard\",\"state\":\"timeout\",\"errorCode\":\"timeout\"}");
        var largeHealthSnap=HealthSnapshot(String.Join(",",manyHealth.ToArray()),"[\"vgn_v4_keyboard: timeout\"]");
        Check(largeHealthSnap.Health.Length==95,"worker preserves >64 health items up to 160 cap");
        Apply(owner,largeHealthSnap);CheckHealthPresentation(owner,1,0);
        Check(owner.DiagnosticSummary().Contains("vgn_v4_keyboard：timeout / timeout"),"diagnostic text retains tail reader failure beyond 64 providers");
    }
    static void ReaderFooterActions(TrayContext owner){
        var original=DeviceSettings.Current;
        try {
            var failure=HealthSnapshot("{\"provider\":\"reader-a\",\"state\":\"error\",\"errorCode\":\"read_failed\"}");
            foreach(string layoutName in new[]{"ring","bar","grid"}){
                var pref=DeviceSettings.Current;
                pref.PanelLayout=layoutName;
                pref.ReducedMotion=true;
                DeviceSettings.UseTransientConfiguration(pref);
                Apply(owner,failure);
                using(var window=new Details(owner,delegate(string text){},delegate(string url){})){
                    var navigation=(PopupNavigation)typeof(Details).GetField("navigation",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(window);
                    var controls=(List<PopupControl>)Call(window,"ControlsForPage");
                    var banner=controls.Find(delegate(PopupControl control){return control.Text==owner.GenericHealthSummary;});
                    Check(banner!=null&&banner.Enabled&&!banner.Information,layoutName+" exposes the health text as an action");
                    var clicked=PopupPages.Hit(controls,new PointF(banner.Rect.X+2,banner.Rect.Y+2));
                    Call(window,"PerformAction",clicked);
                    Check(owner.ActiveControlCenter!=null&&owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Diagnostics,layoutName+" health text opens Control Center diagnostics on click");
                    owner.ActiveControlCenter.Close();
                    controls=(List<PopupControl>)Call(window,"ControlsForPage");
                    banner=controls.Find(delegate(PopupControl control){return control.Text==owner.GenericHealthSummary;});
                    Call(window,"FocusControl",banner);
                    Call(window,"ProcessCmdKey",new System.Windows.Forms.Message(),System.Windows.Forms.Keys.Enter);
                    Check(owner.ActiveControlCenter!=null&&owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Diagnostics,layoutName+" keyboard action opens Control Center diagnostics");
                    owner.ActiveControlCenter.Close();
                    controls=(List<PopupControl>)Call(window,"ControlsForPage");
                    Check(controls.Exists(delegate(PopupControl control){return control.Id==0&&control.Text=="立即同步全部设备";}),layoutName+" retains refresh action 0");
                }
            }
            using(var window=new Details(owner,delegate(string text){},delegate(string url){})){
                var controls=(List<PopupControl>)Call(window,"ControlsForPage");
                var dismiss=controls.Find(delegate(PopupControl control){return control.Text=="知道了";});
                Check(dismiss!=null&&dismiss.Enabled&&!dismiss.Information,"dismiss is an available action");
                Call(window,"PerformAction",dismiss);
                Check(owner.DiagnosticSummary().Contains("read_failed"),"dismiss preserves reader diagnostics");
                Apply(owner,failure);
                controls=(List<PopupControl>)Call(window,"ControlsForPage");
                Check(!controls.Exists(delegate(PopupControl control){return control.Text=="知道了";}),"the same failure group remains dismissed");
                var other=HealthSnapshot("{\"provider\":\"reader-b\",\"state\":\"error\",\"errorCode\":\"read_failed\"}");
                Apply(owner,other);
                controls=(List<PopupControl>)Call(window,"ControlsForPage");
                dismiss=controls.Find(delegate(PopupControl control){return control.Text=="知道了";});
                Check(dismiss!=null,"changed reader identity shows a same-count failure again");
                Call(window,"PerformAction",dismiss);
                Call(owner,"ApplyWireless",HealthSnapshot("{\"provider\":\"reader-b\",\"state\":\"ok\"}"),true);
                Apply(owner,other);
                controls=(List<PopupControl>)Call(window,"ControlsForPage");
                Check(controls.Exists(delegate(PopupControl control){return control.Text=="知道了";}),"a failure following recovery is visible");
            }
            Apply(owner,new WirelessSnapshot());
        }finally{DeviceSettings.UseTransientConfiguration(original);}
    }
    [STAThread] static int Main(string[] args){
        TrayContext owner=null;
        try {
            var settings=new AudioBindings {RememberReadings=false,LowBatteryNotifications=false,TrayDeviceId=B,MouseAlias="PRIVATE-ALIAS",HeadsetAlias="PRIVATE-HEADSET"};
            settings.DeviceAliases[A]="PRIVATE-CARD-ALIAS";DeviceSettings.UseTransientConfiguration(settings);
            owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int s){throw new Exception("No DPI writes");});
            owner.NativeMousePresent=false;
            var a=Device(A,"Raw 中文 & # Mouse");var b=Device(B,"Old Mouse");b.Fresh=false;b.MeasurementState="cached";
            Apply(owner,new WirelessSnapshot {Devices=new[]{a,b}});
            var cache=(Dictionary<string,WirelessDevice>)typeof(TrayContext).GetField("wirelessCache",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(owner);
            var snapshot=GenericBatteryWorker.Parse("{\"schema\":2,\"devices\":[],\"suppressed\":[{\"name\":\"Old Mouse\",\"kind\":\"mouse\"}]}");
            snapshot.Devices=new[]{a};Apply(owner,snapshot);
            var pads=GenericBatteryWorker.Parse("{\"schema\":2,\"devices\":[{\"id\":\""+A+"\",\"name\":\"Xbox Wireless Controller\",\"kind\":\"gamepad\"},{\"id\":\""+B+"\",\"name\":\"Odd\",\"kind\":\"toaster\"}],\"suppressed\":[{\"name\":\"Pad\",\"kind\":\"gamepad\"}]}");
            Check(pads.Devices[0].Kind=="gamepad"&&pads.Devices[1].Kind=="device"&&pads.Suppressed[0].Kind=="gamepad","parsed snapshots keep gamepad kind and still reduce unknown kinds to device");
            Check(owner.WirelessDevices.Length==1&&cache.ContainsKey(B),"suppression does not delete cached readings");
            var tray=(TrayView)Call(owner,"WirelessTray","auto");Check(tray.Battery.Percent==10&&tray.Tooltip.Contains("PRIVATE-CARD-ALIAS"),"hidden pinned device falls back to surviving card");
            Check(!owner.CanSetWirelessDpi(B,new string('a',64)),"hidden card cannot target DPI");
            Check(!(bool)Call(owner,"FreshActivitySource",B,false),"hidden connection remains eligible for activity refresh");
            snapshot.Health=new[]{new ReaderHealth {PhysicalId=B,Provider="logitech",State="ok",DeviceCount=1}};
            var withoutMouse=typeof(TrayContext).GetMethod("HealthyPhysicalWithoutMouse",BindingFlags.Static|BindingFlags.NonPublic);
            Check(!(bool)withoutMouse.Invoke(null,new object[]{snapshot,B}),"first seen suppressed mouse is not marked permanently unsupported");
            Check(owner.DiagnosticSummary().Contains("已隐藏的重复连接")&&owner.DiagnosticSummary().Contains("Old Mouse"),"suppressed cards appear in diagnostics");
            Check(!owner.BuildStatusJson().Contains("Old Mouse")&&!owner.BuildStatusJson().Contains("suppressed"),"suppression stays out of status.json");
            var policy=new LowBatteryPolicy();int alerts=0;for(int i=0;i<2;i++)foreach(var d in owner.WirelessDevices)if(policy.Observe(d.Id,WirelessLayout.View(d),true))alerts++;
            Check(alerts==1&&!policy.IsLatched(B),"only visible current card alerts once");
            var rows=PopupPages.Build(owner,new PopupNavigation {Page=PopupPage.More,VisibleChoices=100},false);
            Check(rows.Exists(delegate(PopupControl row){return row.Id==202&&row.Text=="诊断与反馈";}),"slim popup More menu routes diagnostics & feedback to Control Center");
            var page=new PopupNavigation {Page=PopupPage.More};rows=PopupPages.Build(owner,page,false);
            if(args.Length>0){var size=PopupPages.SizeFor(rows);using(var bitmap=new Bitmap(size.Width,size.Height))using(var graphics=Graphics.FromImage(bitmap)){PopupPages.Paint(graphics,owner,page,rows,false,-1,-1,-1);bitmap.Save(Path.Combine(Path.GetFullPath(args[0]),"feedback-page.png"));}}
            var report=owner.CreateFeedbackReport();string full=report.FullText;
            Check(full.Contains("Raw 中文 & # Mouse")&&full.Contains(AppRuntime.Version)&&full.Contains("Windows"),"raw name and versions are included");
            foreach(string secret in new[]{"PRIVATE-ALIAS","PRIVATE-CARD-ALIAS","PRIVATE-HEADSET",A,B,"physicalId","当前实例"})Check(!full.Contains(secret),"private field absent: "+secret);
            string encoded=FeedbackReport.EncodeUrl("中文 & #\nTitle","中文 & #\nBody");
            Check(encoded.StartsWith("https://github.com/wushuai0802/myfinder-device-battery/issues/new?template=device-request.yml&title="),"fixed issue template URL");
            Check(Decode(encoded)=="中文 & #\nBody"&&encoded.Contains("%26")&&encoded.Contains("%23")&&encoded.Contains("%0A"),"values are encoded without query/fragment injection");
            int opened=0;string copied=null;var order=new List<string>();
            report=owner.CreateFeedbackReport();Check(opened==0,"constructing report and page never launches browser");
            string notice=owner.OpenFeedback(delegate(string text){copied=text;order.Add("copy");},delegate(string url){opened++;order.Add("open");Check(url==report.IssueUrl,"browser gets bounded URL");throw new InvalidOperationException("browser unavailable");});
            Check(opened==1&&copied==report.FullText&&String.Join(",",order.ToArray())=="copy,open","full report copied before browser attempt");
            Check(notice.Contains("无法打开")&&notice.Contains("GitHub 账号")&&notice.Contains("检查"),"launch failure is a useful notice");
            notice=owner.OpenFeedback(delegate(string text){throw new InvalidOperationException("clipboard busy");},delegate(string url){opened++;});
            Check(opened==2&&notice.Contains("剪贴板不可用"),"clipboard failure is reported without crashing or blocking browser");
            var hostile=Device(A,@"Mouse C:\private\path SN=PRIVATE-SERIAL HID\VID_373B&PID_120A\PRIVATE-PNP physicalId=PRIVATE-ID pid=987654");
            owner.WirelessDevices=new[]{hostile};full=owner.CreateFeedbackReport().FullText;
            foreach(string secret in new[]{"private","PRIVATE-SERIAL","PRIVATE-PNP","PRIVATE-ID","987654",A})Check(full.IndexOf(secret,StringComparison.OrdinalIgnoreCase)<0,"hostile product sanitized: "+secret);
            owner.Audio=new AudioReading {SpeakerName="PRIVATE-ENDPOINT-NAME",SpeakerId="PRIVATE-ENDPOINT-ID",Devices=new[]{new AudioDeviceChoice {Name="PRIVATE-AUDIO-NAME",Id="PRIVATE-AUDIO-ID"}}};
            foreach(string product in new[]{"SN PRIVATE-SERIAL","serial_number=PRIVATE-SERIAL","序列号：PRIVATE-SERIAL","physicalId="+A,"processId=987654","endpointName=PRIVATE-ENDPOINT-NAME","PRIVATE-ENDPOINT-ID","PRIVATE-AUDIO-NAME","PRIVATE-AUDIO-ID","2026-11-02T10:11:12Z",@"\\host\share\PRIVATE-PATH",@"C:/PRIVATE-PATH/file"}){
                hostile.Name="Mouse "+product;full=owner.CreateFeedbackReport().FullText;
                Check(!full.Contains("PRIVATE-")&&!full.Contains(A)&&!full.Contains("987654")&&!full.Contains("2026-11-02"),"independent hostile name removed: "+product);
            }
            var metadata=GenericBatteryWorker.Parse("{\"schema\":2,\"devices\":[{\"id\":\""+A+"\",\"name\":\"Model\",\"vendorId\":14139,\"productId\":4618}]}");
            Check(metadata.Devices[0].VendorId==0x373B&&metadata.Devices[0].ProductId==0x120A,"optional model IDs are parsed");
            metadata=GenericBatteryWorker.Parse("{\"schema\":2,\"devices\":[{\"id\":\""+A+"\",\"vendorId\":-1,\"productId\":4618}]}");
            Check(!metadata.Devices[0].VendorId.HasValue&&!metadata.Devices[0].ProductId.HasValue,"invalid model identity is omitted as a pair");
            a.VendorId=0x373B;a.ProductId=0x120A;owner.WirelessDevices=new[]{a};Check(owner.CreateFeedbackReport().FullText.Contains("373B:120A"),"model IDs reach report");
            owner.NativeMousePresent=true;owner.Current=new BatteryReading {Product="RAW-NATIVE-ATK",Percent=90};owner.Headset=new HeadsetReading {Product="RAW-NATIVE-HEADSET",ReceiverPresent=true,Connected=true,ConnectionVerified=true,Percent=70,BatteryTimestampUtc=DateTime.UtcNow};
            full=owner.CreateFeedbackReport().FullText;Check(full.Contains("RAW-NATIVE-ATK")&&full.Contains("RAW-NATIVE-HEADSET")&&!full.Contains("PRIVATE-ALIAS")&&!full.Contains("PRIVATE-HEADSET"),"native cards use product names instead of aliases");
            owner.NativeMousePresent=false;owner.Headset=null;
            var devices=new List<WirelessDevice>();for(int i=0;i<64;i++)devices.Add(Device("device-"+i.ToString("x24"),"设备"+i+new string('中',70)));
            var unadapted=new List<UnadaptedDevice>();for(int i=0;i<16;i++)unadapted.Add(new UnadaptedDevice {VendorId=1,ProductId=i,Product="U"+i+new string('中',40)});
            Apply(owner,new WirelessSnapshot {Devices=devices.ToArray(),Unadapted=unadapted.ToArray(),Health=new[]{new ReaderHealth {Provider="health-marker",State="timeout",ErrorCode="timeout"},new ReaderHealth {Provider="healthy-marker",State="unsupported"}}});
            report=owner.CreateFeedbackReport();Check(report.IssueUrl.Length<=6000&&Decode(report.IssueUrl).Contains("已截断"),"worst-case devices still fit URL");
            Check(report.FullText.Contains("health-marker")&&!report.FullText.Contains("healthy-marker")&&report.FullText.Contains("U15"),"clipboard preserves full whitelisted report");
            Check(!Decode(report.IssueUrl).Contains("health-marker"),"health dropped before unadapted");
            owner.WirelessDevices=new[]{a};report=owner.CreateFeedbackReport();string reduced=Decode(report.IssueUrl);
            Check(report.IssueUrl.Length<=6000&&reduced.Contains("U0")&&!reduced.Contains("U15")&&!reduced.Contains("health-marker"),"unadapted removed from tail after health");
            var readers=new List<ReaderHealth>();for(int i=0;i<64;i++)readers.Add(new ReaderHealth {Provider=new string('中',48),State="timeout"});
            report=new FeedbackReport("1","10",new[]{a},new SuppressedDevice[0],new[]{unadapted[0]},readers,new string[0]);reduced=Decode(report.IssueUrl);
            Check(reduced.Contains("U0")&&!reduced.Contains("读取器健康")&&reduced.Contains("已截断"),"health-only overflow retains all unadapted items");
            Apply(owner,new WirelessSnapshot {Devices=new[]{a}});Check(owner.DiagnosticSummary().Contains("Old Mouse"),"omitted optional suppression preserves diagnostics");
            Apply(owner,new WirelessSnapshot {Devices=new[]{a},Suppressed=new SuppressedDevice[0]});Check(!owner.DiagnosticSummary().Contains("Old Mouse"),"explicit empty suppression clears diagnostics");
            ReaderHealthStates(owner);
            var a5v2Readers=new[]{
                new ReaderHealth {Provider="mchose",State="unavailable",ErrorCode="A5V2 no_stable_reply"},
                new ReaderHealth {Provider="mchose",State="ok",ErrorCode="A5V2 topology_unproven"},
                new ReaderHealth {Provider="mchose",State="no_devices",ErrorCode="A5V2 feature_unproven"},
                new ReaderHealth {Provider="mchose",State="ok",ErrorCode="A5V2 stable_reply_C_pending_hardware"},
                new ReaderHealth {Provider="mchose",State="ok",ErrorCode="arbitrary_secret_reason"},
                new ReaderHealth {Provider="other",State="ok",ErrorCode="A5V2 no_stable_reply"}
            };
            var a5v2Report=new FeedbackReport("1","10",new WirelessDevice[0],new SuppressedDevice[0],new UnadaptedDevice[0],a5v2Readers,new string[0]).FullText;
            Check(a5v2Report.Contains("mchose | unavailable | A5V2 no_stable_reply")&&a5v2Report.Contains("mchose | ok | A5V2 topology_unproven")&&a5v2Report.Contains("mchose | no_devices | A5V2 feature_unproven"),"FeedbackReport projects fixed A5V2 failure reasons across states");
            Check(!a5v2Report.Contains("stable_reply_C_pending_hardware")&&!a5v2Report.Contains("arbitrary_secret_reason")&&!a5v2Report.Contains("other | ok"),"FeedbackReport ignores non-whitelisted ok/no_devices reasons");
            var enginePathReport=new FeedbackReport("1.4.4","10",new WirelessDevice[0],new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[0],DevicePackManager.NotUsedDiagnostic,@"C:\Users\alice\engine\python.exe missing").FullText;
            Check(enginePathReport.Contains("通用读取状态：")&&enginePathReport.Contains("[path]")&&!enginePathReport.Contains(@"C:\Users\alice"),"FeedbackReport includes sanitized engineDiagnostic and strips local paths");
            var autoDiagReport=new FeedbackReport("2.4.6","11",new WirelessDevice[0],new SuppressedDevice[0],new UnadaptedDevice[0],new ReaderHealth[0],new string[]{"SECRET-EP-NAME","{0.0.0.00000000}.{deadbeef-1234}"},DevicePackManager.NotUsedDiagnostic,null,null,"已开启（上线切换并断开切回） | 耳机端点：未绑定或多端点冲突 | 扬声器端点：已就绪").FullText;
            Check(autoDiagReport.Contains("音频自动切源：已开启（上线切换并断开切回） | 耳机端点：未绑定或多端点冲突 | 扬声器端点：已就绪"),"FeedbackReport includes sanitized autoSwitchDiagnostic");
            Check(!autoDiagReport.Contains("SECRET-EP-NAME")&&!autoDiagReport.Contains("deadbeef-1234"),"FeedbackReport autoSwitchDiagnostic never leaks endpoint names or IDs");
            string prevErr=owner.GenericError;bool prevReady=owner.GenericReady;var prevCards=owner.WirelessDevices;
            try{
                owner.WirelessDevices=new WirelessDevice[0];owner.GenericReady=false;owner.GenericError="后台读取组件异常";
                string ownerEngReport=owner.CreateFeedbackReport().FullText;
                Check(ownerEngReport.Contains("通用读取状态：后台读取组件异常"),"CreateFeedbackReport projects GenericError when worker fails");
            }finally{
                owner.GenericError=prevErr;owner.GenericReady=prevReady;owner.WirelessDevices=prevCards;
            }
            ReaderFooterActions(owner);
            GridLayoutGuards();
            ControlCenterDevicesGuards();
            PopupPagesGuards();
            CardMatcher78AliasesPackHintsAndAiClipboardImport();
            CardFolderScan(owner, Path.Combine(args[0], "scan-" + Guid.NewGuid().ToString("N")));
            Console.WriteLine("PASS "+checks+" cards/feedback checks; no HID or browser");return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}finally{if(owner!=null)owner.ExitThread();}
    }
    static void GridLayoutGuards() {
        Check(GridLayout.DpiCount(null)==0,"GridLayout.DpiCount(null) returns 0");
        Check(GridLayout.DetailAction(null,null)==-1&&GridLayout.DetailAction(new WirelessLayout(),new WirelessCard {Id="absent"})==-1,"GridLayout.DetailAction returns -1 for null or absent card instead of 999");
        Check(GridLayout.Tag(new RectangleF(0,0,120,92),null).IsEmpty&&GridLayout.Tag(new RectangleF(0,0,120,92),"").IsEmpty,"GridLayout.Tag returns empty for null/empty status");
        Check(GridLayout.Segment(null,0).IsEmpty&&GridLayout.Microphone(null).IsEmpty,"GridLayout.Segment/Microphone guard null group");
        var tinyTile=new RectangleF(0,0,4,20);
        Check(GridLayout.Bar(tinyTile).Width>=0f&&GridLayout.Name(tinyTile).Width>=1f&&GridLayout.Number(tinyTile).Width>=0f,"GridLayout tile sub-rectangles stay non-negative on tiny tiles");
        Check(GridLayout.Spatial(null,null,1,0)==null,"GridLayout.Spatial guards null tiles list");
        var ctrlA=new PopupControl {Id=1,Rect=new RectangleF(0,0,40,40)};
        var ctrlB=new PopupControl {Id=2,Rect=new RectangleF(60,0,40,40)};
        Check(GridLayout.Spatial(new List<PopupControl>{null,ctrlA,null,ctrlB},null,1,0)==ctrlA,"GridLayout.Spatial skips null elements when picking default tile");
        Check(GridLayout.Spatial(new List<PopupControl>{null,ctrlA,null,ctrlB},ctrlA,1,0)==ctrlB,"GridLayout.Spatial skips null elements when moving spatially");
        var gl=new GridLayout {Viewport=new RectangleF(0,100,260,80),MaximumScroll=50,ScrollOffset=12};
        Check(gl.RevealOffset(new RectangleF(0,float.NaN,10,10))==12&&gl.RevealOffset(new RectangleF(0,float.PositiveInfinity,10,10))==12,"GridLayout.RevealOffset ignores non-finite bounds");
        Check(gl.RevealOffset(new RectangleF(0,1e12f,10,10))==50&&gl.RevealOffset(new RectangleF(0,-1e12f,10,10))==0,"GridLayout.RevealOffset clamps huge finite offsets without int overflow");
        var layoutWithNull=new WirelessLayout();
        layoutWithNull.All.Add(null);
        layoutWithNull.All.Add(new WirelessCard {Id="c1",Name="Test",Kind="mouse"});
        GridLayout.Arrange(null,0,500);
        GridLayout.Arrange(layoutWithNull,0,Int32.MinValue);
        Check(layoutWithNull.Grid!=null&&layoutWithNull.Cards.Count==1,"GridLayout.Arrange handles null elements and negative maximumHeight safely");
        GridLayout.Arrange(layoutWithNull,0,500);
        Check(layoutWithNull.Cards.Count==1,"GridLayout.Arrange clears prior visible Cards before re-layout instead of duplicating");
        var layoutMulti=new WirelessLayout();
        for(int i=0;i<6;i++)layoutMulti.All.Add(new WirelessCard {Id="m"+i,Name="Mouse "+i,Kind="mouse"});
        GridLayout.Arrange(layoutMulti,0,260);
        int firstPassCount=layoutMulti.Cards.Count;
        GridLayout.Arrange(layoutMulti,2,260);
        Check(firstPassCount>0&&layoutMulti.Cards.Count==firstPassCount&&layoutMulti.Cards[0].Id=="m2","GridLayout.Arrange replaces Cards cleanly across scroll offset re-layouts");
        Check(GridLayout.Status(new BatteryView {Percent=15,Fresh=true},false)=="电量低"&&GridLayout.Status(null,false)==null&&GridLayout.Status(null,true)=="休眠","GridLayout.Status evaluates warning threshold, null view, and sleeping safely");
    }
    static void ControlCenterDevicesGuards() {
        var origPref=DeviceSettings.Current.Clone();
        TrayContext ccOwner=null;
        try {
            // 1. Alias sanitization strips C0/C1/Bidi/lone surrogates while preserving valid emoji pairs
            var sanitize=typeof(ControlCenterForm).GetMethod("SanitizeDeviceAlias",BindingFlags.Static|BindingFlags.NonPublic);
            string dirty="  My\u0007Mouse\u202E\u200F\u061C\uD800\uD83D\uDE80\uDC00  ";
            string cleaned=(string)sanitize.Invoke(null,new object[]{dirty,64});
            Check(cleaned=="MyMouse\uD83D\uDE80","SanitizeDeviceAlias strips control/Bidi/lone surrogates and keeps valid surrogate pair");
            string capInput=new string('A',63)+"\uD83D\uDE80tail";
            string capped=(string)sanitize.Invoke(null,new object[]{capInput,64});
            Check(capped==new string('A',63),"SanitizeDeviceAlias stops cleanly before splitting surrogate pair at maxChars");

            var escape=typeof(ControlCenterForm).GetMethod("EscapeMenuMnemonic",BindingFlags.Static|BindingFlags.NonPublic);
            Check((string)escape.Invoke(null,new object[]{"A&B"})=="A&&B"&&(string)escape.Invoke(null,new object[]{null})=="","EscapeMenuMnemonic doubles ampersands and handles null");

            // 2. BuildDeviceDetailCard handles null VerificationText without NullReferenceException
            var pref=new AudioBindings {RememberReadings=false,OnboardingDismissed=true,DevicesOverviewLayout="list",DeviceSortMode="manual",MouseAlias="OldAlias"};
            DeviceSettings.UseTransientConfiguration(pref);
            ccOwner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot {Battery=new BatteryReading {Percent=80,TimestampUtc=DateTime.UtcNow}};},delegate(int stage){throw new Exception("No DPI writes");});
            ccOwner.NativeMousePresent=true;
            ccOwner.Current=new BatteryReading {Product="ATK X1",Percent=80,TimestampUtc=DateTime.UtcNow};

            using(var form=new ControlCenterForm(ccOwner,ControlCenterPage.Devices,delegate{},delegate{})) {
                form.Opacity=0;form.ShowInTaskbar=false;form.Show();Application.DoEvents();
                var item=new ControlCenterDeviceItem {
                    Key="native:mouse",
                    Name="ATK X1",
                    Kind="mouse",
                    Transport="2.4G",
                    StateText="在线",
                    VerificationText=null,
                    Capability=DeviceBatteryCapability.Supported
                };
                var buildDetail=typeof(ControlCenterForm).GetMethod("BuildDeviceDetailCard",BindingFlags.Instance|BindingFlags.NonPublic);
                using(var detail=(Control)buildDetail.Invoke(form,new object[]{item})) {
                    Check(detail!=null,"BuildDeviceDetailCard renders cleanly when VerificationText is null");
                }

                // 3. Clearing native MouseAlias persists null (not empty string) on successful save
                AudioBindings saved=null;
                typeof(TrayContext).GetField("saveConfiguration",BindingFlags.Instance|BindingFlags.NonPublic)
                    .SetValue(ccOwner,(Action<AudioBindings>)delegate(AudioBindings p){saved=p.Clone();DeviceSettings.UseTransientConfiguration(p);});
                var renameBox=form.Controls.Find("DeviceRenameTextBox",true)[0];
                var innerBox=(TextBox)renameBox.GetType().GetField("inner",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(renameBox);
                innerBox.Text="   \u202E  ";
                typeof(Control).GetMethod("OnKeyDown",BindingFlags.Instance|BindingFlags.NonPublic)
                    .Invoke(innerBox,new object[]{new KeyEventArgs(Keys.Enter)});
                Application.DoEvents();
                Check(saved!=null&&saved.MouseAlias==null,"clearing native MouseAlias stores null instead of empty string");

                // 4. Save failures revert toggles/segments and preserve save-error notices
                typeof(TrayContext).GetField("saveConfiguration",BindingFlags.Instance|BindingFlags.NonPublic)
                    .SetValue(ccOwner,(Action<AudioBindings>)delegate{throw new IOException("disk readonly");});
                Func<string> noticeText=delegate{
                    var lbl=(Label)typeof(ControlCenterForm).GetField("noticeLabel",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(form);
                    return lbl!=null?lbl.Text:"";
                };
                Action<Control> invokeClick=delegate(Control c){
                    typeof(Control).GetMethod("OnClick",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(c,new object[]{EventArgs.Empty});
                };

                var showToggle=(ControlCenterToggle)form.Controls.Find("DeviceShowInMainToggle",true)[0];
                Check(showToggle.Checked,"DeviceShowInMainToggle starts checked");
                invokeClick(showToggle);
                Application.DoEvents();
                var showAfter=(ControlCenterToggle)form.Controls.Find("DeviceShowInMainToggle",true)[0];
                Check(showAfter.Checked&&noticeText().Contains("设置未保存"),"DeviceShowInMainToggle reverts after save failure");

                var pinToggle=(ControlCenterToggle)form.Controls.Find("DevicePinTrayToggle",true)[0];
                Check(!pinToggle.Checked,"DevicePinTrayToggle starts unchecked");
                invokeClick(pinToggle);
                Application.DoEvents();
                var pinAfter=(ControlCenterToggle)form.Controls.Find("DevicePinTrayToggle",true)[0];
                Check(!pinAfter.Checked&&noticeText().Contains("设置未保存"),"DevicePinTrayToggle reverts after save failure");

                var permMuteBtn=form.Controls.Find("DevicePermanentMuteButton",true)[0];
                invokeClick(permMuteBtn);
                Application.DoEvents();
                Check(noticeText().Contains("设置未保存")&&!noticeText().Contains("已永久静音"),"DevicePermanentMuteButton failure does not overwrite save-error notice");

                var viewSeg=form.Controls.Find("DeviceViewModeSegments",true)[0];
                ((Action<int>)viewSeg.GetType().GetField("onSelect",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(viewSeg))(0);
                Application.DoEvents();
                Check(noticeText().Contains("设置未保存")&&form.Controls.Find("DevicesOverviewGrid",true).Length==0,"DeviceViewModeSegments failure keeps list layout and save-error notice");

                form.Close();
            }
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
            if(ccOwner!=null)ccOwner.ExitThread();
        }
    }
    static void PopupPagesGuards() {
        var origPref=DeviceSettings.Current.Clone();
        TrayContext ppOwner=null;
        try {
            // 1. VolumeAt rejects infinite track.Left and clamps tiny track.Width without int overflow
            var infLeftRow=new RectangleF(Single.PositiveInfinity,0f,200f,54f);
            Check(PopupPages.VolumeAt(infLeftRow,100f)==0,"VolumeAt returns 0 safely on infinite track.Left");
            var tinyTrackRow=new RectangleF(0f,0f,34f+1e-5f,54f);
            Check(PopupPages.VolumeAt(tinyTrackRow,1e6f)==100,"VolumeAt clamps huge ratio to 100 without overflowing int to 0");
            Check(PopupPages.VolumeAt(tinyTrackRow,-1e6f)==0,"VolumeAt clamps huge negative ratio to 0 without overflow");

            // 2. Native DPI stages > 8 are capped at 8 in both Main bar layout and BuildWireless (no ID collision)
            var barPref=new AudioBindings {PanelLayout="bar",ReducedMotion=true,RememberReadings=false,DpiControlEnabled=true};
            DeviceSettings.UseTransientConfiguration(barPref);
            ppOwner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int s){throw new Exception("No DPI writes");});
            ppOwner.NativeMousePresent=true;
            ppOwner.Current=new BatteryReading {Percent=80,TimestampUtc=DateTime.UtcNow};
            var manyDpi=new DpiConfig {ActiveStage=0,TimestampUtc=DateTime.UtcNow};
            for(int i=0;i<12;i++)manyDpi.Stages.Add(new DpiStage {XDpi=400*(i+1),YDpi=400*(i+1)});
            ppOwner.Dpi=manyDpi;
            var mainRows=PopupPages.Build(ppOwner,new PopupNavigation {Page=PopupPage.Main},false);
            int dpiCount=mainRows.FindAll(delegate(PopupControl c){return c!=null&&c.Id>=10&&c.Id<100;}).Count;
            Check(dpiCount==8,"PopupPages.Build caps native DPI stage controls at 8");

            // 3. PopupPages.Paint skips null controls safely without NullReferenceException
            var audioNav=new PopupNavigation {Page=PopupPage.VolumeMixer,VisibleChoices=20};
            var rowsWithNull=new List<PopupControl>{null,new PopupControl {Id=240,Slider=true,Enabled=false,Rect=new RectangleF(10,50,240,54)},null};
            using(var bmp=new Bitmap(260,160))using(var g=Graphics.FromImage(bmp)) {
                PopupPages.Paint(g,ppOwner,audioNav,rowsWithNull,false,-1,-1,-1);
            }
            Check(true,"PopupPages.Paint tolerates null elements in controls list");

            // 4. Scoped Audio page with unavailable controls hides master volume value in Paint cleanly
            ppOwner.Audio=new AudioReading {OutputVolumePercent=75,VolumeEndpointId="ep-spk",TimestampUtc=DateTime.UtcNow};
            var scopedNav=new PopupNavigation {Page=PopupPage.Audio,AudioDeviceKey="other-headset",AudioDeviceName="Other"};
            var scopedRows=PopupPages.Build(ppOwner,scopedNav,false);
            using(var bmp=new Bitmap(260,240))using(var g=Graphics.FromImage(bmp)) {
                PopupPages.Paint(g,ppOwner,scopedNav,scopedRows,false,-1,-1,-1);
            }
            Check(true,"PopupPages.Paint handles scoped Audio page cleanly");
        } finally {
            DeviceSettings.UseTransientConfiguration(origPref);
            if(ppOwner!=null)ppOwner.ExitThread();
        }
    }

    static void CardFolderScan(TrayContext owner, string root) {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        string valid = Directory.CreateDirectory(Path.Combine(source, "valid")).FullName;
        string link = Path.Combine(source, "link");
        string image = Path.Combine(valid, "mouse.png");
        File.WriteAllText(image, "fixture");
        File.WriteAllText(Path.Combine(outside, "outside.png"), "fixture");
        var none = System.Threading.CancellationToken.None;
        var mk = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/d /c mklink /J \"" + link + "\" \"" + outside + "\"") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        using (var process = System.Diagnostics.Process.Start(mk)) {
            Check(process.WaitForExit(5000) && process.ExitCode == 0, "create isolated scan junction");
        }
        try {
            var files = CardImagePackMatcher.ScanFolder(source, none);
            Check(files.Count == 1 && files[0] == image && CardImagePackMatcher.ScanFolder(link, none).Count == 0,
                "neither nested nor root reparse points are followed");
        } finally { Directory.Delete(link, false); }
        using (var cancel = new System.Threading.CancellationTokenSource()) {
            var saved = SkinPluginLauncher.ReparsePointOverride;
            bool stopped = false;
            try {
                SkinPluginLauncher.ReparsePointOverride = delegate(string path) { if (path == valid) cancel.Cancel(); return false; };
                CardImagePackMatcher.MatchFolder(source, null, cancel.Token);
            } catch (OperationCanceledException) { stopped = true; }
            finally { SkinPluginLauncher.ReparsePointOverride = saved; }
            Check(stopped, "cancellation during nested traversal propagates instead of returning partial matches");
        }
        using (var form = new ControlCenterForm(owner, ControlCenterPage.Devices, delegate {}, delegate {}))
        using (var started = new System.Threading.ManualResetEventSlim())
        using (var release = new System.Threading.ManualResetEventSlim()) {
            var saved = SkinPluginLauncher.ReparsePointOverride;
            var queued = typeof(ControlCenterForm).GetField("cardImageScan", BindingFlags.Instance | BindingFlags.NonPublic);
            int uiThread = System.Threading.Thread.CurrentThread.ManagedThreadId, workerThread = uiThread;
            var targets = new List<ControlCenterDeviceItem> { new ControlCenterDeviceItem { Key = A, Name = "mouse", Kind = "mouse" } };
            try {
                Check(form.Handle != IntPtr.Zero, "scan has a live UI handle");
                SkinPluginLauncher.ReparsePointOverride = delegate(string path) {
                    if (path == source) {
                        workerThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
                        started.Set();
                        release.Wait(5000);
                    }
                    return false;
                };
                Call(form, "RunCardImageBatchMatch", source, false, targets);
                Check(started.Wait(3000) && workerThread != uiThread, "folder access runs off the UI thread");
                var first = (System.Threading.CancellationTokenSource)queued.GetValue(form);
                Call(form, "RunCardImageBatchMatch", source, false, targets);
                var second = (System.Threading.CancellationTokenSource)queued.GetValue(form);
                Check(first != second && first.IsCancellationRequested, "re-entry cancels the previous scan");
                form.Dispose();
                Check(second.IsCancellationRequested, "disposing the owner cancels the active scan");
            } finally {
                release.Set();
                SkinPluginLauncher.ReparsePointOverride = saved;
                var until = DateTime.UtcNow.AddSeconds(5);
                while (queued.GetValue(form) != null && DateTime.UtcNow < until) {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(5);
                }
            }
            Check(queued.GetValue(form) == null, "cancelled continuation releases the scan without opening a dialog");
        }
        string many = Directory.CreateDirectory(Path.Combine(root, "many")).FullName;
        for (int i = 0; i < 2501; i++) File.WriteAllText(Path.Combine(many, i + ".png"), "x");
        Check(CardImagePackMatcher.ScanFolder(many, none).Count == 2500, "directory traversal stops at 2500 entries");
    }

    static void CardMatcher78AliasesPackHintsAndAiClipboardImport() {
        // 1. WP-08 expanded Chinese/English brand aliases match accurately
        var positivePairs = new[] {
            new[] { "北通 阿修罗2 Pro 手柄", "gamepad", "Betop Asura 2 Pro" },
            new[] { "盖世小鸡 G7 SE", "gamepad", "GameSir G7 SE" },
            new[] { "英菲克 IN9 无线鼠标", "mouse", "Inphic IN9" },
            new[] { "西伯利亚 S21 头戴耳机", "headset", "Xiberia S21" },
            new[] { "竹林鸟 惊鸿", "headset", "Zhulinniao Jinghong" },
            new[] { "凌豹 Hi75 机械键盘", "keyboard", "Leobog Hi75" },
            new[] { "怒喵 Cyberboard R4", "keyboard", "AngryMiao Cyberboard R4" },
            new[] { "漫步者电竞 G3M Pro", "mouse", "HECATE G3M Pro" },
            new[] { "狼途 LT75", "keyboard", "Langtu LT75" },
            new[] { "珂芝 K75 Pro", "keyboard", "KZZI K75 Pro" },
            new[] { "机械师 K500F", "keyboard", "Machenike K500F" },
            new[] { "蜜氪 M75", "keyboard", "Mikk M75" },
            new[] { "魔极客 M1W V3", "keyboard", "MonsGeek M1W V3" },
            new[] { "觅声 天鹅", "headset", "Misheng Swan" },
            new[] { "洛斐 小顺 Flow84", "keyboard", "Lofree Flow84" },
            new[] { "飞智 八爪鱼4", "gamepad", "Flydigi Apex 4" },
            new[] { "八位堂 猎户座", "gamepad", "8BitDo Ultimate" },
            new[] { "水月雨 Aria 2", "headset", "Moondrop Aria 2" },
            new[] { "仁魔 ES21 Pro 无线鼠标", "mouse", "RAWM ES21 Pro" },
            new[] { "造品 Z2 Mini 鼠标", "mouse", "Zaopin Z2 Mini" },
            new[] { "盈科特 G23 Pro", "mouse", "Incott G23 Pro" }
        };
        for (int i = 0; i < positivePairs.Length; i++) {
            int s = CardImagePackMatcher.ComputeMatchScore(positivePairs[i][0], positivePairs[i][1], positivePairs[i][2]);
            Check(s >= 60, "WP-08 alias match '" + positivePairs[i][0] + "' <-> '" + positivePairs[i][2] + "' expected >=60, got " + s);
        }

        // 2. Cross-brand / same-model collision guards (zero false positives)
        Check(CardImagePackMatcher.ComputeMatchScore("漫步者电竞 G3M Pro", "mouse", "Edifier G3M Pro") <= 35,
            "HECATE (漫步者电竞) must not false-match Edifier (漫步者) on same model code");
        Check(CardImagePackMatcher.ComputeMatchScore("机械师 K500", "keyboard", "Mechrevo K500") <= 35,
            "Machenike (机械师) must not false-match Mechrevo (机械革命) on same model code");
        Check(CardImagePackMatcher.ComputeMatchScore("北通 阿修罗2", "gamepad", "GameSir G7") <= 35,
            "Betop must not false-match GameSir gamepad");
        Check(CardImagePackMatcher.ComputeMatchScore("雷蛇 毒蝰 V3 Pro", "mouse", "Razer DeathAdder V3 Pro") <= 42,
            "Razer Viper V3 Pro must not false-match DeathAdder V3 Pro");
        Check(CardImagePackMatcher.ComputeMatchScore("华硕 ROG 龙鳞 Ace", "mouse", "ASUS Harpe Ace") >= 60,
            "ASUS ROG sibling brand family stays compatible");

        // 3. Local-only V2.3 unmatched brand category pack hints (01..09) & priority/WebP guards
        Check(CardImagePackMatcher.CategoryPackCatalog.Length == 9
            && CardImagePackMatcher.CategoryPackCatalog[0].Code == "01"
            && CardImagePackMatcher.CategoryPackCatalog[8].Code == "09",
            "V2.3 CategoryPackCatalog exposes all 01..09 official packs");
        var devItems = new List<ControlCenterDeviceItem> {
            new ControlCenterDeviceItem { Key = "k-mouse-cn", Name = "英菲克 IN9", Kind = "mouse" },
            new ControlCenterDeviceItem { Key = "k-mouse-intl", Name = "罗技 GPW 3", Kind = "mouse" },
            new ControlCenterDeviceItem { Key = "k-kb", Name = "洛斐 Flow84", Kind = "keyboard" },
            new ControlCenterDeviceItem { Key = "k-pad", Name = "盖世小鸡 G7 SE", Kind = "gamepad" }
        };
        var emptyPref = new AudioBindings();
        var hints = CardImagePackMatcher.BuildUnmatchedPackHints(devItems, emptyPref);
        Check(hints.Count == 4
            && hints[0].Pack.Code == "02" && hints[0].Pack.DefaultTitle.Contains("国产热门")
            && hints[1].Pack.Code == "03" && hints[1].Pack.DefaultTitle.Contains("国际大牌")
            && hints[2].Pack.Code == "04" && hints[2].Pack.DefaultTitle.Contains("键盘")
            && hints[3].Pack.Code == "05" && hints[3].Pack.DefaultTitle.Contains("耳机与手柄"),
            "unmatched devices map deterministically to V2.3 02/03/04/05 category packs");
        Check(hints[0].Brands.Contains("inphic") && hints[1].Brands.Contains("logitech")
            && hints[2].Brands.Contains("lofree") && hints[3].Brands.Contains("gamesir"),
            "local brand detector identifies inphic/logitech/lofree/gamesir offline");
        Check(CardImagePackMatcher.RecommendCategoryPack("mic", "Fifine AM8").Code == "06"
            && CardImagePackMatcher.RecommendCategoryPack("gpu", "RTX 5090").Code == "07"
            && CardImagePackMatcher.RecommendCategoryPack("chair", "Sihoo X5").Code == "08"
            && CardImagePackMatcher.RecommendCategoryPack("generic", null).Code == "01"
            && CardImagePackMatcher.RecommendCategoryPack("all", null).Code == "09",
            "RecommendCategoryPack covers V2.3 01..09 buckets accurately");
        var brandDetectCheck = CardImagePackMatcher.DetectBrandTokens("仁魔 RAWM 造品 Zaopin 盈科特 Incott");
        Check(brandDetectCheck.Contains("rawm") && brandDetectCheck.Contains("zaopin") && brandDetectCheck.Contains("incott"),
            "DetectBrandTokens recognizes rawm, zaopin, and incott aliases");
        string summary = CardImagePackMatcher.FormatUnmatchedPackSummary(hints);
        Check(summary.Contains("02") && summary.Contains("MB"), "category pack summary includes V2.3 pack code and MB size");

        // 3b. WebP extension filtering aligned with CustomDeviceCardImageStore (.NET 4.x GDI+ has no WebP decoder)
        string[] sampleExts = { "a.png", "b.jpg", "c.jpeg", "d.bmp", "e.webp", "f.WEBP", "g.gif" };
        for (int eIdx = 0; eIdx < sampleExts.Length; eIdx++) {
            string fn = sampleExts[eIdx];
            Check(CardImagePackMatcher.IsSupportedImageName(fn) == CustomDeviceCardImageStore.IsSupportedImportExtension(fn),
                "IsSupportedImageName and CustomDeviceCardImageStore.IsSupportedImportExtension agree on " + fn);
        }
        Check(!CardImagePackMatcher.IsSupportedImageName("hero.webp"), "CardImagePackMatcher rejects .webp files");

        // 3c. V2.3 bundle path category collision regressions (0/481 misclassifications)
        Check(CardImagePackMatcher.InferKindFromPath("05-耳机与手柄/HyperX/HyperX-Cloud-III-Gaming-Headset.png") == "headset",
            "headset inside 05-耳机与手柄 is not hijacked by 手柄");
        Check(CardImagePackMatcher.InferKindFromPath("05-耳机与手柄/Microsoft/Xbox-Wireless-Controller-Carbon-Black.png") == "gamepad",
            "Microsoft controller inside 05-耳机与手柄 is not misclassified as mic");
        Check(CardImagePackMatcher.InferKindFromPath("06-独立麦克风与桌面音箱/Creative/Creative-Pebble-Pro-Speakers.png") == "speaker"
            && CardImagePackMatcher.InferKindFromPath("06-独立麦克风与桌面音箱/Edifier/MR4.5-Bi-amped-Studio-Monitor.png") == "speaker",
            "speakers and studio monitors inside 06-独立麦克风与桌面音箱 are not hijacked by mic or monitor");
        Check(CardImagePackMatcher.InferKindFromPath("06-独立麦克风与桌面音箱/Fifine/FIFINE-K669C-XLR-Condenser-Microphone.png") == "mic"
            && CardImagePackMatcher.InferKindFromPath("08-桌搭配件与声卡工学椅/Elgato/Elgato-Wave-XLR-Pro-Microphone-Interface.png") == "audio_interface",
            "XLR microphone stays mic while XLR microphone interface resolves to audio_interface");
        Check(CardImagePackMatcher.InferKindFromPath("07-显示器与显卡核心硬件/NVIDIA/NVIDIA-RTX-5090-FE.png") == "gpu"
            && CardImagePackMatcher.InferKindFromPath("07-显示器与显卡核心硬件/AMD/AMD-Ryzen-7-9800X3D-Processor.png") == "cpu"
            && CardImagePackMatcher.InferKindFromPath("07-显示器与显卡核心硬件/Lian-Li/Lian-Li-O11-Vision-Case.png") == "pc_case",
            "GPU, CPU, and PC case inside 07-显示器与显卡核心硬件 are not hijacked by 显示器");
        Check(CardImagePackMatcher.InferKindFromPath("08-桌搭配件与声卡工学椅/SteelSeries/SteelSeries-QcK-Heavy-Mouse-Pad.png") == "mousepad"
            && CardImagePackMatcher.InferKindFromPath("08-桌搭配件与声卡工学椅/Lumivida/Lumivida-Monitor-Light-Bar-with-Touch-Control.png") == "lightbar"
            && CardImagePackMatcher.InferKindFromPath("08-桌搭配件与声卡工学椅/Razer/Razer-Iskur-V2-Gaming-Chair.png") == "chair"
            && CardImagePackMatcher.InferKindFromPath("08-桌搭配件与声卡工学椅/UGREEN/UGREEN-Revodok-Max-Thunderbolt-Dock.png") == "dock",
            "mousepad, lightbar, chair, and dock inside 08-桌搭配件与声卡工学椅 are not hijacked by mouse or audio_interface");
        Check(CardImagePackMatcher.ComputeMatchScore("Corsair HS80 MAX", "headset", "05-耳机与手柄/Corsair/Corsair-HS80-MAX-Wireless.png") >= 60
            && CardImagePackMatcher.ComputeMatchScore("Corsair HS80 MAX", "mouse", "05-耳机与手柄/Corsair/Corsair-HS80-MAX-Wireless.png") == 0
            && CardImagePackMatcher.ComputeMatchScore("SteelSeries Arctis GameBuds", "earbuds", "05-耳机与手柄/SteelSeries/SteelSeries-Arctis-GameBuds.png") >= 60,
            "mixed bundle directory allows matching headset/earbuds while blocking unrelated mouse category");

        // 4. OpenUI AI skin prompt & safe clipboard importer (Markdown fence strip + zero-script whitelist + atomic write)
        string prompt = SkinClipboardImporter.BuildAiSkinPrompt();
        Check(prompt.Contains("Schema v1.2") && prompt.Contains("\"$surface\"") && prompt.Contains("NO scripts"),
            "AI skin prompt documents Schema v1.2, OpenUI $tokens, and zero-script rule");

        string fencedFromLlm = "Here is your custom skin:\r\n```json\r\n"
            + "{\"schema\":1,\"schemaVersion\":\"1.2\",\"id\":\"supporter-ai-test\",\"name\":\"Neon Desk\",\"tokens\":{\"surface\":\"#101828E0\",\"accent\":\"#38BDF8FF\"},\"canvas\":{\"background\":\"$surface\"},\"layout\":{\"mode\":\"vertical\",\"maxDevices\":4},\"deviceTemplate\":[{\"type\":\"text\",\"x\":8,\"y\":8,\"width\":120,\"height\":20,\"text\":\"{name} {percentText}\",\"color\":\"$accent\"}]}"
            + "\r\n```\r\nEnjoy!";
        string extracted = SkinClipboardImporter.ExtractJsonFromClipboard(fencedFromLlm);
        Check(extracted.StartsWith("{") && extracted.EndsWith("}"), "ExtractJsonFromClipboard strips LLM prose and ```json fences cleanly");

        string tmpSkins = Path.Combine(Path.GetTempPath(), "myfinder-wp08-clip-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(tmpSkins);
        try {
            string savedFile, skinName, impErr;
            Check(SkinClipboardImporter.TryImportFromClipboardText(fencedFromLlm, tmpSkins, out savedFile, out skinName, out impErr),
                "valid fenced Schema v1.2 JSON imports cleanly: " + impErr);
            Check(savedFile == "custom-ai-test.json" && skinName == "Neon Desk" && File.Exists(Path.Combine(tmpSkins, savedFile)),
                "imported supporter-* id is neutralized to custom-*.json and persisted atomically");

            // Security rejections: script, URL, path traversal image, bad schema, unknown element
            string[] hostilePayloads = {
                "{\"schema\":1,\"id\":\"x\",\"layout\":{\"mode\":\"vertical\"},\"elements\":[{\"type\":\"text\",\"text\":\"<script>alert(1)</script>\"}]}",
                "{\"schema\":1,\"id\":\"x\",\"layout\":{\"mode\":\"vertical\"},\"elements\":[{\"type\":\"text\",\"text\":\"https://evil.test/a.png\"}]}",
                "{\"schema\":1,\"id\":\"x\",\"layout\":{\"mode\":\"vertical\"},\"elements\":[{\"type\":\"image\",\"src\":\"../secret.png\"}]}",
                "{\"schema\":99,\"id\":\"x\",\"layout\":{\"mode\":\"vertical\"},\"elements\":[{\"type\":\"text\",\"text\":\"ok\"}]}",
                "{\"schema\":1,\"id\":\"x\",\"layout\":{\"mode\":\"vertical\"},\"elements\":[{\"type\":\"webview\",\"text\":\"ok\"}]}"
            };
            for (int h = 0; h < hostilePayloads.Length; h++) {
                string fOut, nOut, eOut;
                Check(!SkinClipboardImporter.TryImportFromClipboardText(hostilePayloads[h], tmpSkins, out fOut, out nOut, out eOut),
                    "hostile clipboard payload[" + h + "] rejected cleanly");
            }

            // 5. 4-tier custom skin slot limits (free=1, supporter=3, coffee/founder=unlimited) & tiered AI presets
            Check(SkinClipboardImporter.ResolveCustomSkinSlotLimit("free") == 1
                && SkinClipboardImporter.ResolveCustomSkinSlotLimit("supporter") == 3
                && SkinClipboardImporter.ResolveCustomSkinSlotLimit("coffee") == Int32.MaxValue
                && SkinClipboardImporter.ResolveCustomSkinSlotLimit("founder") == Int32.MaxValue,
                "custom skin import slot limits match 4-tier ladder (1 / 3 / unlimited / unlimited)");
            Check(SkinPluginLauncher.DefaultMinTierFor("ink-crystal.json") == "free"
                && SkinPluginLauncher.DefaultMinTierFor("supporter-obsidian-carbon.json") == "supporter"
                && SkinPluginLauncher.DefaultMinTierFor("supporter-split-flap.json") == "coffee"
                && SkinPluginLauncher.DefaultMinTierFor("supporter-neo-brutal.json") == "coffee"
                && SkinPluginLauncher.DefaultMinTierFor("supporter-champagne-acoustic.json") == "founder"
                && SkinPluginLauncher.DefaultMinTierFor("supporter-holo-prism.json") == "founder",
                "SkinPluginLauncher.DefaultMinTierFor enforces 4-tier skin mapping");
            string coffeePrompt = SkinClipboardImporter.BuildAiSkinPrompt("coffee", "carbon-pro");
            string founderPrompt = SkinClipboardImporter.BuildAiSkinPrompt("founder", "holo-prism");
            Check(coffeePrompt.Contains("brushedMetal") && coffeePrompt.Contains("carbon") && !coffeePrompt.Contains("holoPrism"),
                "coffee AI preset unlocks brushedMetal/carbon without founder holoPrism");
            Check(founderPrompt.Contains("holoPrism") && founderPrompt.Contains("prismBorder") && founderPrompt.Contains("champagneGold"),
                "founder AI preset unlocks exclusive 18K gold & holographic prism nodes");

            Func<string, string> makeValidSkin = delegate(string id) {
                return "{\"schema\":1,\"schemaVersion\":\"1.2\",\"id\":\"" + id + "\",\"name\":\"" + id + "\",\"canvas\":{\"background\":\"#101828E0\"},\"layout\":{\"mode\":\"vertical\"},\"deviceTemplate\":[{\"type\":\"text\",\"x\":8,\"y\":8,\"width\":120,\"height\":20,\"text\":\"{name}\"}]}";
            };
            string s2File, s2Name, s2Err;
            // tmpSkins already has 1 skin (custom-ai-test.json): free blocks importing a 2nd skin (no silent overwrite of existing custom skin)
            Check(!SkinClipboardImporter.TryImportFromClipboardText(makeValidSkin("slot-two"), tmpSkins, "free", out s2File, out s2Name, out s2Err),
                "free tier blocks importing a 2nd distinct custom skin");
            Check(!SkinClipboardImporter.TryImportFromClipboardText(makeValidSkin("custom-ai-test"), tmpSkins, "free", out s2File, out s2Name, out s2Err),
                "free tier refuses silent duplicate overwrite when quota is full");
            // supporter allows up to 3 (same-name import picks non-colliding -2 suffix), blocks 4th
            Check(SkinClipboardImporter.TryImportFromClipboardText(makeValidSkin("custom-ai-test"), tmpSkins, "supporter", out s2File, out s2Name, out s2Err) && s2File == "custom-ai-test-2.json",
                "supporter tier saves duplicate name under non-colliding -2.json suffix");
            Check(SkinClipboardImporter.TryImportFromClipboardText(makeValidSkin("slot-three"), tmpSkins, "supporter", out s2File, out s2Name, out s2Err),
                "supporter tier allows 3rd custom skin");
            Check(!SkinClipboardImporter.TryImportFromClipboardText(makeValidSkin("slot-four"), tmpSkins, "supporter", out s2File, out s2Name, out s2Err),
                "supporter tier blocks 4th custom skin");
            // coffee & founder allow unlimited
            Check(SkinClipboardImporter.TryImportFromClipboardText(makeValidSkin("slot-four"), tmpSkins, "coffee", out s2File, out s2Name, out s2Err),
                "coffee tier allows 4th+ unlimited custom skins");
            Check(SkinClipboardImporter.TryImportFromClipboardText(makeValidSkin("slot-five"), tmpSkins, "founder", out s2File, out s2Name, out s2Err),
                "founder tier allows unlimited custom skins");
            // Built-in skin ID collision is neutralized with custom- prefix
            string biFile, biName, biErr;
            Check(SkinClipboardImporter.TryImportFromClipboardText(makeValidSkin("glass-minimal"), tmpSkins, "coffee", out biFile, out biName, out biErr) && biFile == "custom-glass-minimal.json",
                "built-in skin ID is prefixed with custom- to avoid shadowing built-in skins");
            // P2-11 generic keyword & tier-only false positive regression
            Check(CardImagePackMatcher.ComputeMatchScore("HHKB 静电容", "keyboard", "REALFORCE.png") < 60,
                "generic switch term 静电容 no longer falsely matches REALFORCE");
            Check(CardImagePackMatcher.ComputeMatchScore("Pro Max", "mouse", "Apple Pro Max.png") < 60,
                "tier-only device name Pro Max never auto-matches unrelated brand asset");
        } finally {
            try { if (Directory.Exists(tmpSkins)) Directory.Delete(tmpSkins, true); } catch (IOException) { }
        }
    }
}
