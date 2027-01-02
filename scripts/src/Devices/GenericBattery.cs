using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AtkBattery {
    // An explicit public-data projection, independent of local diagnostics.
    // Construction is offline. Only the click handler copies/opens anything.
    internal sealed class FeedbackReport {
        const string IssueBase="https://github.com/wushuai0802/myfinder-device-battery/issues/new?template=device-request.yml";
        const string Title="[设备反馈] 电量与连接";
        const int UrlLimit=6000;
        readonly List<string> devices=new List<string>(),suppressed=new List<string>(),unadapted=new List<string>(),health=new List<string>(),unadaptedVidPids=new List<string>();
        readonly string header;
        internal FeedbackReport(string version,string windows,IEnumerable<WirelessDevice> cards,IEnumerable<SuppressedDevice> hidden,IEnumerable<UnadaptedDevice> unknown,IEnumerable<ReaderHealth> readers,IEnumerable<string> privateValues,string devicePack=DevicePackManager.NotUsedDiagnostic,string engineDiagnostic=null,string taskbarDiagnostic=null,string autoSwitchDiagnostic=null){
            var secrets=new List<string>();if(privateValues!=null)foreach(string value in privateValues)if(!String.IsNullOrEmpty(value))secrets.Add(value);
            secrets.Sort(delegate(string a,string b){return b.Length.CompareTo(a.Length);});
            Func<string,string> clean=delegate(string value){
                foreach(string secret in secrets)value=Regex.Replace(value??"",Regex.Escape(secret),"[redacted]",RegexOptions.IgnoreCase);
                return CleanField(value);
            };
            header="MyFinder Device Battery "+CleanField(version)+"\r\nWindows "+CleanField(windows)+"\r\n"+devicePack;
            if(!String.IsNullOrWhiteSpace(engineDiagnostic))header+="\r\n通用读取状态："+clean(engineDiagnostic);
            if(!String.IsNullOrWhiteSpace(taskbarDiagnostic)){
                string cleanedTaskbar=taskbarDiagnostic;
                foreach(string secret in secrets)cleanedTaskbar=Regex.Replace(cleanedTaskbar,Regex.Escape(secret),"[redacted]",RegexOptions.IgnoreCase);
                cleanedTaskbar=Regex.Replace(cleanedTaskbar,@"(?i)(?:[a-z]:[\\/]|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#]|(?<!\w)/(?:[^\s/]+/))[^\r\n""']*","[path]");
                cleanedTaskbar=AdaptationEvidence.RedactSensitiveTokens(cleanedTaskbar);
                cleanedTaskbar=AppendBoundedClean(cleanedTaskbar,160,true).Trim();
                if(!String.IsNullOrEmpty(cleanedTaskbar))header+="\r\n任务栏浮层："+cleanedTaskbar;
            }
            if(!String.IsNullOrWhiteSpace(autoSwitchDiagnostic)){
                string cleanedAuto=AppendBoundedClean(autoSwitchDiagnostic,160,true).Trim();
                if(!String.IsNullOrEmpty(cleanedAuto))header+="\r\n音频自动切源："+cleanedAuto; // hygiene:allow-cjk
            }
            if(cards!=null)foreach(var d in cards){
                // The worker permits 64 cards, plus the two native readers.
                if(d==null||devices.Count>=66)continue;
                string model=d.VendorId.HasValue&&d.ProductId.HasValue&&UnadaptedDevice.Word(d.VendorId.Value)&&UnadaptedDevice.Word(d.ProductId.Value)?" | "+d.VendorId.Value.ToString("X4")+":"+d.ProductId.Value.ToString("X4"):"";
                devices.Add(clean(d.Name)+" | "+clean(d.Kind)+" | "+clean(d.Provider)+" | "+(d.Percent.HasValue?(d.Approximate?"约":"")+d.Percent+"%"+(d.Unconfirmed?"（待确认）":""):"未知")+" | 当前读数："+(d.MeasurementState=="current"?"是":"否")+model+(d.ModelSource=="pack"?" | 来自数据包，待验证":""));
            }
            if(hidden!=null)foreach(var d in hidden)if(d!=null&&suppressed.Count<16)suppressed.Add(clean(d.Name)+" | "+clean(d.Kind));
            if(unknown!=null)foreach(var d in unknown)if(d!=null&&unadapted.Count<16&&UnadaptedDevice.Word(d.VendorId)&&UnadaptedDevice.Word(d.ProductId)){
                string vidPid=d.VendorId.ToString("X4")+":"+d.ProductId.ToString("X4");
                if(!unadaptedVidPids.Contains(vidPid))unadaptedVidPids.Add(vidPid);
                var line=new StringBuilder(vidPid+" \""+clean(d.Product)+"\"");
                int count=0;foreach(var c in d.Collections??new UnadaptedCollection[0])if(c!=null&&UnadaptedDevice.Word(c.UsagePage)&&UnadaptedDevice.Word(c.Usage)&&count++<8)line.Append(" "+c.UsagePage.ToString("X4")+":"+c.Usage.ToString("X4"));
                unadapted.Add(line.ToString());
            }
            if(readers!=null)foreach(var r in readers)if(r!=null&&health.Count<64&&(r.State!="ok"&&r.State!="no_devices"&&r.State!="unsupported"||IsProjectedMchoseReason(r)))health.Add(clean(r.Provider)+" | "+clean(r.State)+" | "+clean(r.ErrorCode));
        }
        static bool IsProjectedMchoseReason(ReaderHealth r){
            if(r.Provider!="mchose"||(r.State!="ok"&&r.State!="no_devices"))return false;
            return r.ErrorCode=="A5V2 topology_unproven"||r.ErrorCode=="A5V2 collection_ambiguous"||r.ErrorCode=="A5V2 feature_unproven"||r.ErrorCode=="A5V2 set_failed"||r.ErrorCode=="A5V2 no_stable_reply"||r.ErrorCode=="A5V2 io_failed";
        }
        internal static bool IsBidiFormatChar(char c){
            return (c>='\u202a'&&c<='\u202e')||(c>='\u2066'&&c<='\u2069')||c=='\u200e'||c=='\u200f'||c=='\u061c';
        }
        internal static string AppendBoundedClean(string value,int max,bool controlToSpace){
            if(String.IsNullOrEmpty(value)||max<=0)return "";
            var sb=new StringBuilder(Math.Min(value.Length,max));
            for(int i=0;i<value.Length&&sb.Length<max;i++){
                char c=value[i];
                if(IsBidiFormatChar(c))continue;
                if(Char.IsControl(c)){if(controlToSpace)sb.Append(' ');continue;}
                if(Char.IsHighSurrogate(c)){
                    if(i+1<value.Length&&Char.IsLowSurrogate(value[i+1])){
                        if(sb.Length+2>max)break;
                        sb.Append(c);sb.Append(value[++i]);
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                sb.Append(c);
            }
            return sb.ToString();
        }
        internal static string CleanField(string value){
            value=Regex.Replace(value??"",@"(?i)(?:[a-z]:[\\/]|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#]|(?<!\w)/(?:[^\s/]+/))[^\r\n""']*","[path]");
            value=AdaptationEvidence.RedactSensitiveTokens(value);
            value=Regex.Replace(value,@"(?i)(?:\b(?:serial(?:[_ -]?number)?|s/n|sn|physical[_ -]?id|process[_ -]?id|pid|instance[_ -]?(?:id|time)|endpoint[_ -]?(?:id|name))\b|序列号|进程号)\s*[:=#：]?\s*(?:""[^""]*""|'[^']*'|[^\s]+)","[private]");
            value=Regex.Replace(value,@"(?i)\bdevice-[a-f0-9]{24}\b|\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b|\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b|\b\d{4}-\d{2}-\d{2}T\S+","[device]");
            return AppendBoundedClean(value,80,true).Trim();
        }
        static void Section(StringBuilder text,string title,List<string> items,int count){
            text.Append("\r\n\r\n").Append(title);if(count==0)text.Append("\r\n无记录");
            for(int i=0;i<count;i++)text.Append("\r\n").Append(items[i]);
        }
        string Render(int dc,int sc,int uc,int hc,bool truncated){
            var text=new StringBuilder(header);Section(text,"有卡片的设备",devices,dc);Section(text,"已隐藏的重复连接",suppressed,sc);Section(text,"未取得电量的设备",unadapted,uc);
            if(hc>0)Section(text,"读取器健康",health,hc);
            if(truncated)text.Append("\r\n\r\n已截断");return AdaptationEvidence.RedactSensitiveTokens(text.ToString());
        }
        internal string FullText {get{return Render(devices.Count,suppressed.Count,unadapted.Count,health.Count,false);}}
        internal IList<string> UnadaptedVidPids {get{return unadaptedVidPids.AsReadOnly();}}
        internal static string EncodeUrlWithPrefix(string prefix,string title,string diagnostics){
            // EscapeDataString never shrinks input and throws UriFormatException above ~32766 chars.
            if(prefix.Length+title.Length+diagnostics.Length>UrlLimit)return new string('x',UrlLimit+1);
            return prefix+Uri.EscapeDataString(title)+"&diagnostics="+Uri.EscapeDataString(diagnostics);
        }
        internal static string EncodeUrl(string title,string diagnostics){return EncodeUrlWithPrefix(IssueBase+"&title=",title,diagnostics);}
        internal string IssueUrl {get{
            int dc=devices.Count,sc=suppressed.Count,uc=unadapted.Count,hc=health.Count;bool truncated=false;
            while(true){
                string url=EncodeUrl(Title,Render(dc,sc,uc,hc,truncated));if(url.Length<=UrlLimit)return url;
                truncated=true;
                if(hc>0)hc=0;else if(uc>0)uc--;else if(sc>0)sc--;else if(dc>0)dc--;
                else throw new InvalidOperationException("Feedback header exceeds URL budget.");
            }
        }}
        internal FeedbackBrowserSubmission BrowserSubmission(string category,string description,bool includeDiagnostics,string extraDiagnostics=null){
            return BuildBrowserSubmission(IssueBase+"&title=",true,category,description,includeDiagnostics,extraDiagnostics);
        }
        internal FeedbackBrowserSubmission WebSubmission(string category,string description,bool includeDiagnostics,string extraDiagnostics=null){
            return BuildBrowserSubmission(FeedbackRelay.WebPortalUrl+"/#title=",false,category,description,includeDiagnostics,extraDiagnostics);
        }
        FeedbackBrowserSubmission BuildBrowserSubmission(string urlPrefix,bool requiresAccount,string category,string description,bool includeDiagnostics,string extraDiagnostics=null){
            if(!FeedbackInput.Valid(category,description))throw new ArgumentException("Invalid feedback input.");
            description=AdaptationEvidence.RedactSensitiveTokens(description.Trim());string prefix="类型："+FeedbackInput.CategoryLabel(category)+"\r\n描述：\r\n";
            string combinedFull=AdaptationEvidence.RedactSensitiveTokens(AdaptationEvidence.CombineDiagnostics(FullText,includeDiagnostics,extraDiagnostics,!String.IsNullOrEmpty(extraDiagnostics)));
            string full=prefix+description+(!String.IsNullOrEmpty(combinedFull)?"\r\n\r\n"+combinedFull:"");
            int dc=devices.Count,sc=suppressed.Count,uc=unadapted.Count,hc=health.Count;bool truncated=false;
            while(true){
                string tail=includeDiagnostics?"\r\n\r\n"+Render(dc,sc,uc,hc,truncated):"";
                string marker=truncated?"\r\n[已截断；完整内容已复制]":"";
                string url=EncodeUrlWithPrefix(urlPrefix,Title,prefix+description+tail+marker);
                if(url.Length<=UrlLimit)return new FeedbackBrowserSubmission(full,url,requiresAccount);
                truncated=true;
                if(includeDiagnostics&&(hc>0||uc>0||sc>0||dc>0)){
                    if(hc>0)hc=0;else if(uc>0)uc--;else if(sc>0)sc--;else dc--;
                }else{
                    // The full text is already retained for the clipboard. Bound only the prefill,
                    // preserving UTF-16 pairs and the existing diagnostic reduction order.
                    tail=includeDiagnostics?"\r\n\r\n"+Render(dc,sc,uc,hc,true):"";
                    marker="\r\n[已截断；完整内容已复制]";
                    int low=0,high=description.Length;
                    while(low<high){int mid=(low+high+1)/2;if(EncodeUrlWithPrefix(urlPrefix,Title,prefix+FeedbackInput.Prefix(description,mid)+tail+marker).Length<=UrlLimit)low=mid;else high=mid-1;}
                    return new FeedbackBrowserSubmission(full,EncodeUrlWithPrefix(urlPrefix,Title,prefix+FeedbackInput.Prefix(description,low)+tail+marker),requiresAccount);
                }
            }
        }
    }

    [DataContract] public sealed class WirelessBudsInfo {
        [DataMember(Name="left",EmitDefaultValue=false)] public int? Left;
        [DataMember(Name="right",EmitDefaultValue=false)] public int? Right;
        [DataMember(Name="case",EmitDefaultValue=false)] public int? Case;
        [DataMember(Name="leftCharging",EmitDefaultValue=false)] public bool LeftCharging;
        [DataMember(Name="rightCharging",EmitDefaultValue=false)] public bool RightCharging;
        [DataMember(Name="caseCharging",EmitDefaultValue=false)] public bool CaseCharging;
        [DataMember(Name="leftInCase",EmitDefaultValue=false)] public bool LeftInCase;
        [DataMember(Name="rightInCase",EmitDefaultValue=false)] public bool RightInCase;
        internal void Sanitize() {
            if(Left.HasValue&&(Left.Value<0||Left.Value>100))Left=null;
            if(Right.HasValue&&(Right.Value<0||Right.Value>100))Right=null;
            if(Case.HasValue&&(Case.Value<0||Case.Value>100))Case=null;
            if(!Left.HasValue)LeftCharging=false;
            if(!Right.HasValue)RightCharging=false;
            if(!Case.HasValue)CaseCharging=false;
        }
        internal bool HasAnyReading {get{return Left.HasValue||Right.HasValue||Case.HasValue;}}
        internal string FormatTripleSummary() {
            string l=Left.HasValue?("左 "+Left.Value+"%"+(LeftCharging?"⚡":"")+(LeftInCase?"(盒)":"")):"左 --";
            string r=Right.HasValue?("右 "+Right.Value+"%"+(RightCharging?"⚡":"")+(RightInCase?"(盒)":"")):"右 --";
            string c=Case.HasValue?("盒 "+Case.Value+"%"+(CaseCharging?"⚡":"")):"盒 --";
            return l+" · "+r+" · "+c;
        }
        public string Key {get{return Left+":"+LeftCharging+":"+LeftInCase+"|"+Right+":"+RightCharging+":"+RightInCase+"|"+Case+":"+CaseCharging;}}
    }
    [DataContract] public sealed class WirelessDpi {
        [DataMember(Name="supported")] public bool Supported;
        public bool CanSet;
        [DataMember(Name="canSet")] bool WireCanSet {get{return false;}set{CanSet=value;}}
        public bool CanEditValue;
        [DataMember(Name="canEditValue",EmitDefaultValue=false)] bool WireCanEditValue {get{return false;}set{CanEditValue=value;}}
        [DataMember(Name="current")] public int? Current;
        [DataMember(Name="stages")] public int[] Stages=new int[0];
        [DataMember(Name="activeStageIndex",EmitDefaultValue=false)] public int? ActiveStageIndex;
        [DataMember(Name="minDpi",EmitDefaultValue=false)] public int? MinDpi;
        [DataMember(Name="maxDpi",EmitDefaultValue=false)] public int? MaxDpi;
        [DataMember(Name="stepDpi",EmitDefaultValue=false)] public int? StepDpi;
        [DataMember(Name="stageSource")] public string StageSource;
        [DataMember(Name="checkedAtUtc")] public string CheckedAtUtc;
        public string TargetToken;
        // Action leases are accepted from the live worker only. Serializing a
        // device for a historical cache must never preserve an actionable token.
        [DataMember(Name="targetToken",EmitDefaultValue=false)] string WireTargetToken {get{return null;}set{TargetToken=value;}}
        [DataMember(Name="error")] public string Error;
        public DateTime CheckedTime {get{DateTime value;return GenericBatteryWorker.TryParseUtcTimestamp(CheckedAtUtc,out value)?value:DateTime.MinValue;}}
        internal static bool ValidValue(int value){return value>=50&&value<=65535;}
        internal static bool ValidToken(string value){return value!=null&&Regex.IsMatch(value,@"\A[a-f0-9]{64}\z");}
        internal int EffectiveMinDpi {get{return MinDpi.HasValue&&MinDpi.Value>=50&&MinDpi.Value<=20000?MinDpi.Value:100;}}
        internal int EffectiveMaxDpi {get{int lo=EffectiveMinDpi;return MaxDpi.HasValue&&MaxDpi.Value>=lo&&MaxDpi.Value<=65535?MaxDpi.Value:20000;}}
        internal int EffectiveStepDpi {get{return StepDpi.HasValue&&StepDpi.Value>=1&&StepDpi.Value<=1000?StepDpi.Value:50;}}
        internal bool IsInEditableRange(int value){return value>=EffectiveMinDpi&&value<=EffectiveMaxDpi;}
        internal int SnapToStep(int value){
            int lo=EffectiveMinDpi,hi=EffectiveMaxDpi,step=EffectiveStepDpi;
            int clamped=Math.Max(lo,Math.Min(hi,value));
            if(step<=1)return clamped;
            int snapped=lo+(int)Math.Round((clamped-lo)/(double)step)*step;
            return Math.Max(lo,Math.Min(hi,snapped));
        }
        internal bool HasStage(int value){return Stages!=null&&Array.IndexOf(Stages,value)>=0;}
        internal bool CanWrite(WirelessDevice device,string token){
            DateTime time=CheckedTime,now=DateTime.UtcNow;
            if(Stages==null||Stages.Length==0||Stages.Length>8)return false;
            var seen=new HashSet<int>();
            foreach(int stage in Stages){
                if(!ValidValue(stage))return false;
                if(!CanEditValue&&!seen.Add(stage))return false;
            }
            return device!=null&&device.Kind=="mouse"&&device.AllowsOperation("set_dpi")&&!String.IsNullOrEmpty(device.Provider)&&device.Provider!="bluetooth"&&device.Provider!="xinput"&&device.Provider!="standard_hid"&&device.Provider!="unknown"&&device.Online&&device.ConnectionState=="connected"&&Supported&&CanSet&&Current.HasValue&&ValidValue(Current.Value)&&String.IsNullOrEmpty(Error)&&ValidToken(token)&&String.Equals(TargetToken,token,StringComparison.Ordinal)&&(StageSource=="onboard"||StageSource=="quick"&&device.Provider!="pulsar"&&device.Provider!="families")&&time!=DateTime.MinValue&&time<=now.AddSeconds(5)&&(now-time).TotalSeconds<=90;
        }
        internal bool CanEditCustomValue(WirelessDevice device,string token){
            return CanEditValue&&CanWrite(device,token);
        }
        public string Key {get{return Supported+"|"+CanSet+"|"+CanEditValue+"|"+Current+"|"+ActiveStageIndex+"|"+MinDpi+"|"+MaxDpi+"|"+StepDpi+"|"+String.Join(",",Stages??new int[0])+"|"+StageSource+"|"+CheckedAtUtc+"|"+TargetToken+"|"+Error;}}
    }
    [DataContract] public sealed class WirelessDpiResult {
        [DataMember(Name="deviceId")] public string DeviceId;
        [DataMember(Name="targetToken")] public string TargetToken;
        [DataMember(Name="requestedDpi")] public int RequestedDpi;
        [DataMember(Name="confirmedDpi")] public int? ConfirmedDpi;
        [DataMember(Name="success")] public bool Success;
        [DataMember(Name="outcomeUnknown")] public bool OutcomeUnknown;
        [DataMember(Name="error")] public string Error;
        [DataMember(Name="checkedAtUtc")] public string CheckedAtUtc;
    }
    internal sealed class WirelessDpiRequest {
        internal readonly string DeviceId,TargetToken,Provider,Kind,Mode;
        internal readonly int Dpi,ExpectedDpi,Epoch;
        internal readonly int? StageIndex;
        internal WirelessDpiRequest(string deviceId,string targetToken,int dpi,int expectedDpi,string provider,string kind,int epoch,string mode="stage",int? stageIndex=null){DeviceId=deviceId;TargetToken=targetToken;Dpi=dpi;ExpectedDpi=expectedDpi;Provider=provider;Kind=kind;Epoch=epoch;Mode=String.Equals(mode,"value",StringComparison.OrdinalIgnoreCase)?"value":"stage";StageIndex=stageIndex;}
    }
    // Public projection of engine/server.py:normalise_controls. Capability flags and the
    // target token are write-only on the wire: a serialized (cached) copy can show the last
    // values but can never authorise a change.
    [DataContract] public sealed class WirelessControls {
        internal const string SetPollingRate="set_polling_rate",SetProfileSlot="set_profile_slot",SetOnboardMode="set_onboard_mode",PersistOnboardDpi="persist_onboard_dpi",SetKeyLayout="set_key_layout",SetBacklight="set_backlight";
        internal const double LeaseSeconds=90;
        [DataMember(Name="supported")] public bool Supported;
        [DataMember(Name="pollingRatesHz",EmitDefaultValue=false)] public int[] PollingRatesHz;
        [DataMember(Name="currentPollingHz",EmitDefaultValue=false)] public int? CurrentPollingHz;
        public bool CanSetPollingRate;
        [DataMember(Name="canSetPollingRate",EmitDefaultValue=false)] bool WireCanSetPollingRate {get{return false;}set{CanSetPollingRate=value;}}
        [DataMember(Name="onboardMode",EmitDefaultValue=false)] public string OnboardMode;
        public bool CanSwitchOnboardMode;
        [DataMember(Name="canSwitchOnboardMode",EmitDefaultValue=false)] bool WireCanSwitchOnboardMode {get{return false;}set{CanSwitchOnboardMode=value;}}
        [DataMember(Name="onboardPreflightOk",EmitDefaultValue=false)] public bool? OnboardPreflightOk;
        [DataMember(Name="onboardPreflightReason",EmitDefaultValue=false)] public string OnboardPreflightReason;
        [DataMember(Name="activeProfileSlot",EmitDefaultValue=false)] public int? ActiveProfileSlot;
        [DataMember(Name="profileSlotCount",EmitDefaultValue=false)] public int? ProfileSlotCount;
        [DataMember(Name="enabledProfileSlots",EmitDefaultValue=false)] public int[] EnabledProfileSlots;
        public bool CanSwitchProfileSlot;
        [DataMember(Name="canSwitchProfileSlot",EmitDefaultValue=false)] bool WireCanSwitchProfileSlot {get{return false;}set{CanSwitchProfileSlot=value;}}
        public bool CanPersistOnboardDpi;
        [DataMember(Name="canPersistOnboardDpi",EmitDefaultValue=false)] bool WireCanPersistOnboardDpi {get{return false;}set{CanPersistOnboardDpi=value;}}
        [DataMember(Name="keyLayoutMode",EmitDefaultValue=false)] public string KeyLayoutMode;
        public bool CanSwitchKeyLayout;
        [DataMember(Name="canSwitchKeyLayout",EmitDefaultValue=false)] bool WireCanSwitchKeyLayout {get{return false;}set{CanSwitchKeyLayout=value;}}
        [DataMember(Name="backlightLevel",EmitDefaultValue=false)] public int? BacklightLevel;
        [DataMember(Name="maxBacklightLevel",EmitDefaultValue=false)] public int? MaxBacklightLevel;
        public bool CanSetBacklight;
        [DataMember(Name="canSetBacklight",EmitDefaultValue=false)] bool WireCanSetBacklight {get{return false;}set{CanSetBacklight=value;}}
        [DataMember(Name="webDriverUrl",EmitDefaultValue=false)] public string WebDriverUrl;
        [DataMember(Name="webDriverLabel",EmitDefaultValue=false)] public string WebDriverLabel;
        public string TargetToken;
        [DataMember(Name="targetToken",EmitDefaultValue=false)] string WireTargetToken {get{return null;}set{TargetToken=value;}}
        [DataMember(Name="checkedAtUtc",EmitDefaultValue=false)] public string CheckedAtUtc;
        [DataMember(Name="error",EmitDefaultValue=false)] public string Error;
        public DateTime CheckedTime {get{DateTime value;return GenericBatteryWorker.TryParseUtcTimestamp(CheckedAtUtc,out value)?value:DateTime.MinValue;}}
        internal static bool KnownOp(string op){return op==SetPollingRate||op==SetProfileSlot||op==SetOnboardMode||op==PersistOnboardDpi||op==SetKeyLayout||op==SetBacklight;}
        // The client keeps its own copy of the engine allowlist: exact host, https, no port or user info.
        internal static string SafeWebDriverUrl(string value){
            if(value==null||!Regex.IsMatch(value,@"\Ahttps://(?:control\.openmouse\.app|launcher\.keychron\.com)(?:[/?#][!-\[\]-~]{0,160})?\z"))return null;
            Uri uri;
            return Uri.TryCreate(value,UriKind.Absolute,out uri)&&uri.Scheme==Uri.UriSchemeHttps&&uri.IsDefaultPort&&uri.UserInfo.Length==0&&(uri.Host=="control.openmouse.app"||uri.Host=="launcher.keychron.com")?value:null;
        }
        // Only an int, a short string or null may travel in a control request or reply.
        internal static bool NormalizeValue(object value,out object clean){
            clean=null;if(value==null)return true;
            if(value is int){clean=value;return true;}
            string text=value as string;if(text!=null&&text.Length<=16){clean=text;return true;}
            return false;
        }
        internal static bool Confirms(object requested,object confirmed){return requested==null?confirmed is int:confirmed!=null&&confirmed.GetType()==requested.GetType()&&confirmed.Equals(requested);}
        internal bool Can(string op){
            switch(op){
                case SetPollingRate:return CanSetPollingRate;
                case SetProfileSlot:return CanSwitchProfileSlot;
                case SetOnboardMode:return CanSwitchOnboardMode;
                case PersistOnboardDpi:return CanPersistOnboardDpi;
                case SetKeyLayout:return CanSwitchKeyLayout;
                case SetBacklight:return CanSetBacklight;
                default:return false;
            }
        }
        internal object LiveValue(string op){
            switch(op){
                case SetPollingRate:return CurrentPollingHz;
                case SetProfileSlot:return ActiveProfileSlot;
                case SetOnboardMode:return OnboardMode;
                case SetKeyLayout:return KeyLayoutMode;
                case SetBacklight:return BacklightLevel;
                default:return null;
            }
        }
        // Same rules and codes as engine/server.py:control_request_error; null means the request fits.
        internal string RequestError(string op,object value){
            if(!KnownOp(op))return "control_unknown_op";
            if(!Can(op))return "control_unsupported";
            int number=value is int?(int)value:-1;string text=value as string;bool valid;
            switch(op){
                case SetPollingRate:valid=number>0&&PollingRatesHz!=null&&Array.IndexOf(PollingRatesHz,number)>=0;break;
                case SetProfileSlot:
                    valid=number>=1&&number<=(ProfileSlotCount??0);
                    if(valid&&!SlotEnabled(number))return "control_profile_slot_disabled";
                    break;
                case SetOnboardMode:
                    valid=text=="onboard"||text=="host";
                    if(text=="onboard"&&OnboardMode!="onboard"&&OnboardPreflightOk!=true)return String.IsNullOrEmpty(OnboardPreflightReason)?"onboard_unknown":OnboardPreflightReason;
                    break;
                case PersistOnboardDpi:valid=value==null||WirelessDpi.ValidValue(number);break;
                case SetKeyLayout:valid=text=="win"||text=="mac";break;
                default:valid=number>=0&&number<=(MaxBacklightLevel??-1);break;
            }
            return valid?null:"control_invalid_value";
        }
        internal bool SlotEnabled(int slot){return EnabledProfileSlots==null||EnabledProfileSlots.Length==0||Array.IndexOf(EnabledProfileSlots,slot)>=0;}
        internal bool HasLease(WirelessDevice device,string token){
            DateTime time=CheckedTime,now=DateTime.UtcNow;
            return device!=null&&device.AllowsControls&&!String.IsNullOrEmpty(device.Provider)&&device.Provider!="bluetooth"&&device.Provider!="xinput"&&device.Provider!="standard_hid"&&device.Provider!="unknown"&&device.Online&&device.ConnectionState=="connected"
                &&Supported&&String.IsNullOrEmpty(Error)&&WirelessDpi.ValidToken(token)&&String.Equals(TargetToken,token,StringComparison.Ordinal)
                &&time!=DateTime.MinValue&&time<=now.AddSeconds(5)&&(now-time).TotalSeconds<=LeaseSeconds;
        }
        internal WirelessControls Clone(){
            var copy=(WirelessControls)MemberwiseClone();
            if(PollingRatesHz!=null)copy.PollingRatesHz=(int[])PollingRatesHz.Clone();
            if(EnabledProfileSlots!=null)copy.EnabledProfileSlots=(int[])EnabledProfileSlots.Clone();
            return copy;
        }
        internal void DisableWrites(){TargetToken=null;CanSetPollingRate=CanSwitchOnboardMode=CanSwitchProfileSlot=CanPersistOnboardDpi=CanSwitchKeyLayout=CanSetBacklight=false;}
        static int[] CleanList(int[] values,int low,int high,int limit){
            if(values==null)return null;
            var clean=new SortedSet<int>();foreach(int value in values)if(value>=low&&value<=high)clean.Add(value);
            if(clean.Count==0)return null;
            var list=new List<int>(clean);if(list.Count>limit)list.RemoveRange(limit,list.Count-limit);return list.ToArray();
        }
        static int? Bounded(int? value,int low,int high){return value.HasValue&&value.Value>=low&&value.Value<=high?value:null;}
        internal void Sanitize(WirelessDevice device,bool liveSnapshot){
            PollingRatesHz=CleanList(PollingRatesHz,1,8000,16);CurrentPollingHz=Bounded(CurrentPollingHz,1,8000);
            if(OnboardMode!="onboard"&&OnboardMode!="host")OnboardMode=null;
            if(KeyLayoutMode!="win"&&KeyLayoutMode!="mac")KeyLayoutMode=null;
            ProfileSlotCount=Bounded(ProfileSlotCount,1,16);ActiveProfileSlot=Bounded(ActiveProfileSlot,1,ProfileSlotCount??0);EnabledProfileSlots=CleanList(EnabledProfileSlots,1,ProfileSlotCount??0,16);
            MaxBacklightLevel=Bounded(MaxBacklightLevel,1,255);BacklightLevel=Bounded(BacklightLevel,0,MaxBacklightLevel??-1);
            if(OnboardPreflightReason!=null&&!Regex.IsMatch(OnboardPreflightReason,@"\A[a-z0-9_]{1,48}\z"))OnboardPreflightReason="onboard_unknown";
            if(!String.IsNullOrEmpty(Error)&&!Regex.IsMatch(Error,@"\A[a-z0-9_]{1,48}\z"))Error="control_error";
            WebDriverUrl=SafeWebDriverUrl(WebDriverUrl);
            WebDriverLabel=WebDriverUrl==null?null:FeedbackReport.AppendBoundedClean(WebDriverLabel,32,false);
            CanSetPollingRate&=PollingRatesHz!=null;CanSwitchOnboardMode&=OnboardMode!=null;CanPersistOnboardDpi&=OnboardMode!=null;
            CanSwitchProfileSlot&=ProfileSlotCount.HasValue;CanSwitchKeyLayout&=KeyLayoutMode!=null;CanSetBacklight&=MaxBacklightLevel.HasValue;
            if(device!=null&&device.ModelSource=="pack"){
                CanSetPollingRate&=device.AllowsOperation(SetPollingRate);
                CanSwitchProfileSlot&=device.AllowsOperation(SetProfileSlot);
                CanSetBacklight&=device.AllowsOperation(SetBacklight);
                CanSwitchOnboardMode=CanPersistOnboardDpi=CanSwitchKeyLayout=false;
            }
            if(!liveSnapshot||!HasLease(device,TargetToken))DisableWrites();
        }
        public string Key {get{return Supported+"|"+String.Join(",",PollingRatesHz??new int[0])+"|"+CurrentPollingHz+"|"+CanSetPollingRate+"|"+OnboardMode+"|"+CanSwitchOnboardMode+"|"+OnboardPreflightOk+"|"+OnboardPreflightReason+"|"+ActiveProfileSlot+"|"+ProfileSlotCount+"|"+String.Join(",",EnabledProfileSlots??new int[0])+"|"+CanSwitchProfileSlot+"|"+CanPersistOnboardDpi+"|"+KeyLayoutMode+"|"+CanSwitchKeyLayout+"|"+BacklightLevel+"|"+MaxBacklightLevel+"|"+CanSetBacklight+"|"+WebDriverUrl+"|"+WebDriverLabel+"|"+CheckedAtUtc+"|"+TargetToken+"|"+Error;}}
    }
    [DataContract] public sealed class WirelessControlResult {
        [DataMember(Name="deviceId")] public string DeviceId;
        [DataMember(Name="targetToken")] public string TargetToken;
        [DataMember(Name="op")] public string Op;
        [DataMember(Name="requestedValue")] public object RequestedValue;
        [DataMember(Name="confirmedValue")] public object ConfirmedValue;
        [DataMember(Name="success")] public bool Success;
        [DataMember(Name="outcomeUnknown")] public bool OutcomeUnknown;
        [DataMember(Name="error")] public string Error;
        [DataMember(Name="checkedAtUtc")] public string CheckedAtUtc;
        internal bool Matches(WirelessControlResult request){return DeviceId==request.DeviceId&&TargetToken==request.TargetToken&&Op==request.Op&&Object.Equals(RequestedValue,request.RequestedValue);}
        internal void Sanitize(){
            object requested,confirmed;
            bool valid=WirelessControls.NormalizeValue(RequestedValue,out requested)&WirelessControls.NormalizeValue(ConfirmedValue,out confirmed);
            RequestedValue=requested;ConfirmedValue=confirmed;
            if(!GenericBatteryWorker.IsValidDeviceId(DeviceId))DeviceId=null;
            if(!WirelessDpi.ValidToken(TargetToken))TargetToken=null;
            if(!WirelessControls.KnownOp(Op))Op=null;
            Error=String.IsNullOrEmpty(Error)?null:Regex.IsMatch(Error,@"\A[a-z0-9_]{1,48}\z")?Error:"control_error";
            if(!valid||DeviceId==null||TargetToken==null||Op==null||Success&&(OutcomeUnknown||Error!=null||!WirelessControls.Confirms(RequestedValue,ConfirmedValue))){Success=false;OutcomeUnknown=true;ConfirmedValue=null;Error="outcome_unknown";}
        }
    }
    [DataContract] public sealed class WirelessDevice {
        [DataMember(Name="id")] public string Id;
        [DataMember(Name="legacyId")] public string LegacyId;
        [DataMember(Name="physicalId",EmitDefaultValue=false)] public string PhysicalId;
        [DataMember(Name="name")] public string Name;
        [DataMember(Name="vendorId",EmitDefaultValue=false)] public int? VendorId;
        [DataMember(Name="productId",EmitDefaultValue=false)] public int? ProductId;
        [DataMember(Name="kind")] public string Kind;
        [DataMember(Name="percent")] public int? Percent;
        [DataMember(Name="charging")] public bool? Charging;
        [DataMember(Name="chargingTwinId",EmitDefaultValue=false)] public string ChargingTwinId;
        [DataMember(Name="chargingSource",EmitDefaultValue=false)] public string ChargingSource;
        [DataMember(Name="online")] public bool Online;
        [DataMember(Name="fresh")] public bool Fresh;
        [DataMember(Name="approximate")] public bool Approximate;
        [DataMember(Name="unconfirmed",EmitDefaultValue=false)] public bool Unconfirmed;
        [DataMember(Name="externalChargeSpike",EmitDefaultValue=false)] public bool ExternalChargeSpike;
        [DataMember(Name="provider")] public string Provider;
        [DataMember(Name="transport")] public string Transport;
        [DataMember(Name="modelSource",EmitDefaultValue=false)] public string ModelSource;
        [DataMember(Name="familyProbe",EmitDefaultValue=false)] public bool FamilyProbe;
        [DataMember(Name="packVersion",EmitDefaultValue=false)] public long? PackVersion;
        [DataMember(Name="modelReference",EmitDefaultValue=false)] public string ModelReference;
        string[] packControlOps;
        // Leases are live-engine evidence. Never serialize them into cached cards.
        [DataMember(Name="packControlOps",EmitDefaultValue=false)] string[] WirePackOps {get{return null;}set{packControlOps=value;}}
        internal void BindPack(WirelessDevicePack pack){
            if(pack==null||!pack.Loaded||pack.Loader!=2||!pack.Version.HasValue||pack.Version!=PackVersion||
                Provider!="families"||FamilyProbe||!Regex.IsMatch(ModelReference??"",@"\Afamily:[a-z0-9_]{1,48}\z"))
                packControlOps=null;
        }
        internal bool AllowsOperation(string op){
            return ModelSource!="pack"||packControlOps!=null&&Array.IndexOf(packControlOps,op)>=0;
        }
        internal bool AllowsControls {get{return AllowsOperation(WirelessControls.SetPollingRate)||
            AllowsOperation(WirelessControls.SetProfileSlot)||AllowsOperation(WirelessControls.SetBacklight);}}
        [DataMember(Name="canDisable",EmitDefaultValue=false)] public bool CanDisable;
        [DataMember(Name="confirmedAtUtc")] public string ConfirmedAtUtc;
        [DataMember(Name="measuredAtUtc")] public string MeasuredAtUtc;
        [DataMember(Name="connectionCheckedAtUtc")] public string ConnectionCheckedAtUtc;
        [DataMember(Name="chargingCheckedAtUtc")] public string ChargingCheckedAtUtc;
        [DataMember(Name="queriedAtUtc")] public string QueriedAtUtc;
        [DataMember(Name="sourceQuality")] public string SourceQuality;
        [DataMember(Name="connectionState")] public string ConnectionState;
        [DataMember(Name="verificationLevel")] public string VerificationLevel;
        [DataMember(Name="verificationLabel")] public string VerificationLabel;
        [DataMember(Name="measurementState")] public string MeasurementState;
        [DataMember(Name="refreshScope")] public string RefreshScope;
        [DataMember(Name="dpi",EmitDefaultValue=false)] public WirelessDpi Dpi;
        [DataMember(Name="controls",EmitDefaultValue=false)] public WirelessControls Controls;
        [DataMember(Name="buds",EmitDefaultValue=false)] public WirelessBudsInfo Buds;
        public DateTime ConfirmedTime {get{DateTime value;return GenericBatteryWorker.TryParseUtcTimestamp(ConfirmedAtUtc,out value)?value:DateTime.MinValue;}}
        public DateTime QueryTime {get{DateTime value;return GenericBatteryWorker.TryParseUtcTimestamp(QueriedAtUtc,out value)?value:DateTime.MinValue;}}
        internal bool SameCacheIdentity(WirelessDevice other){return other!=null&&Id==other.Id&&Kind==other.Kind&&Provider==other.Provider;}
        internal WirelessDevice BatteryCacheCopy(){var copy=(WirelessDevice)MemberwiseClone();copy.Dpi=null;copy.Controls=null;return copy;}
        public string Key {get{return Id+"|"+PhysicalId+"|"+Name+"|"+Percent+"|"+Charging+"|"+ChargingTwinId+"|"+ChargingSource+"|"+Online+"|"+Fresh+"|"+Approximate+"|"+Unconfirmed+"|"+ExternalChargeSpike+"|"+ConfirmedAtUtc+"|"+SourceQuality+"|"+QueriedAtUtc+"|"+FamilyProbe+"|"+CanDisable+"|"+(Dpi==null?"":Dpi.Key)+"|"+(Controls==null?"":Controls.Key)+"|"+(Buds==null?"":Buds.Key);}}
    }
    [DataContract] public sealed class ReaderHealth {
        [DataMember(Name="physicalId",EmitDefaultValue=false)] public string PhysicalId;
        [DataMember(Name="provider")] public string Provider;
        [DataMember(Name="state")] public string State;
        [DataMember(Name="reason",EmitDefaultValue=false)] public string Reason;
        [DataMember(Name="scope")] public string Scope;
        [DataMember(Name="errorCode")] public string ErrorCode;
        [DataMember(Name="deviceCount")] public int DeviceCount;
        [DataMember(Name="nextRetryAtUtc")] public string NextRetryAtUtc;
    }
    internal sealed class VendorStepAsideEntry {
        internal string Provider;
        internal string FamilyId;
        internal string AppName;
        internal string RawReason;
    }
    internal static class VendorStepAsideHelper {
        internal static bool IsStepAsideHealth(ReaderHealth h) {
            if (h == null) return false;
            string code = h.ErrorCode ?? "";
            string reason = h.Reason ?? "";
            return code.IndexOf("stepping aside", StringComparison.OrdinalIgnoreCase) >= 0 ||
                reason.IndexOf("stepping_aside", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        internal static List<VendorStepAsideEntry> Collect(IEnumerable<ReaderHealth> health) {
            var list = new List<VendorStepAsideEntry>();
            if (health == null) return list;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in health) {
                if (!IsStepAsideHealth(h)) continue;
                string provider = (h.Provider ?? "").Trim();
                string raw = (h.ErrorCode ?? h.Reason ?? "").Trim();
                string familyId = null;
                string appName = "官方驱动";
                if (raw.IndexOf("M HUB", StringComparison.OrdinalIgnoreCase) >= 0) {
                    appName = "M HUB（迈从官方驱动）";
                } else if (raw.IndexOf("AULA SC360SE", StringComparison.OrdinalIgnoreCase) >= 0) {
                    appName = "狼蛛官方驱动";
                } else {
                    int vsIdx = raw.IndexOf(": vendor software running", StringComparison.OrdinalIgnoreCase);
                    if (vsIdx > 0) {
                        familyId = raw.Substring(0, vsIdx).Trim();
                        appName = String.IsNullOrEmpty(familyId) ? "官方驱动" : ("官方驱动（" + familyId + "）");
                    } else {
                        int runIdx = raw.IndexOf(" running", StringComparison.OrdinalIgnoreCase);
                        if (runIdx > 0) {
                            string candidate = raw.Substring(0, runIdx).Trim();
                            if (candidate.Length > 0 && candidate.Length <= 40) appName = candidate;
                        }
                    }
                }
                string key = provider + "|" + (familyId ?? "") + "|" + appName;
                if (seen.Add(key)) {
                    list.Add(new VendorStepAsideEntry {
                        Provider = provider,
                        FamilyId = familyId,
                        AppName = appName,
                        RawReason = raw
                    });
                }
            }
            return list;
        }
        internal static VendorStepAsideEntry MatchUnadapted(UnadaptedDevice device, IList<VendorStepAsideEntry> entries, Func<int, int, IList<string>> lookupIds = null) {
            if (device == null || entries == null || entries.Count == 0) return null;
            IList<string> matchedIds = lookupIds != null ? lookupIds(device.VendorId, device.ProductId) : null;
            string product = (device.Product ?? "").ToUpperInvariant();
            for (int i = 0; i < entries.Count; i++) {
                var e = entries[i];
                if (e == null) continue;
                if (matchedIds != null) {
                    for (int j = 0; j < matchedIds.Count; j++) {
                        string id = matchedIds[j];
                        if (String.Equals(id, e.Provider, StringComparison.OrdinalIgnoreCase) ||
                            (!String.IsNullOrEmpty(e.FamilyId) && String.Equals(id, "family:" + e.FamilyId, StringComparison.OrdinalIgnoreCase))) {
                            return e;
                        }
                    }
                }
                if (String.Equals(e.Provider, "mchose", StringComparison.OrdinalIgnoreCase)) {
                    if (device.VendorId == 0x3837 || device.VendorId == 0x5253 ||
                        product.Contains("MCHOSE") || product.Contains("迈从")) {
                        return e;
                    }
                } else if (String.Equals(e.Provider, "aula_sc360se", StringComparison.OrdinalIgnoreCase)) {
                    if (product.Contains("AULA") || product.Contains("SC360")) {
                        return e;
                    }
                }
            }
            return null;
        }
        internal static string JoinAppNames(IList<VendorStepAsideEntry> entries) {
            if (entries == null || entries.Count == 0) return "";
            var names = new List<string>();
            for (int i = 0; i < entries.Count; i++) {
                var e = entries[i];
                if (e != null && !String.IsNullOrWhiteSpace(e.AppName) && !names.Contains(e.AppName)) names.Add(e.AppName);
            }
            return String.Join("、", names.ToArray());
        }
        internal static string BuildSignature(IList<VendorStepAsideEntry> entries) {
            if (entries == null || entries.Count == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < entries.Count; i++) {
                var e = entries[i];
                if (e == null) continue;
                sb.Append(e.Provider ?? "").Append(':').Append(e.FamilyId ?? "").Append(':').Append(e.AppName ?? "").Append(';');
            }
            return sb.ToString();
        }
    }
    [DataContract] public sealed class UnadaptedCollection {
        [DataMember(Name="usagePage")] public int UsagePage;
        [DataMember(Name="usage")] public int Usage;
    }
    [DataContract] public sealed class UnadaptedDevice {
        [DataMember(Name="vendorId")] public int VendorId;
        [DataMember(Name="productId")] public int ProductId;
        [DataMember(Name="product")] public string Product;
        [DataMember(Name="inferredKind",EmitDefaultValue=false)] public string InferredKind;
        [DataMember(Name="collections")] public UnadaptedCollection[] Collections;
        internal static bool Word(int value){return value>=0&&value<=65535;}
        internal static string CleanProduct(string value){
            // This extra cleanup is restricted to the new inventory section.
            // Model IDs are formatted from bounded integers, never from names.
            value=Regex.Replace(value??"",@"(?i)(?:[a-z]:\\|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#])[^\s""']+","[path]");
            value=Regex.Replace(value,@"(?i)(?:\b(?:serial(?:[_ -]?number)?|s/n|sn)|序列号)\s*[:=#：]?\s*[^\s""']+","[serial]");
            value=SafeDiagnostic.Clean(value).Replace('"','\'');
            return FeedbackReport.AppendBoundedClean(value,48,false).Trim();
        }
        internal string DiagnosticLine(){
            var line=new StringBuilder(VendorId.ToString("X4")+":"+ProductId.ToString("X4")+" \""+CleanProduct(Product)+"\"");
            int count=0;foreach(var item in Collections??new UnadaptedCollection[0])if(item!=null&&Word(item.UsagePage)&&Word(item.Usage)&&count++<8)line.Append(" "+item.UsagePage.ToString("X4")+":"+item.Usage.ToString("X4"));
            return line.ToString();
        }
    }
    [DataContract] public sealed class SuppressedDevice {
        [DataMember(Name="name")] public string Name;
        [DataMember(Name="kind")] public string Kind;
    }
    [DataContract] public sealed class WirelessDevicePack {
        [DataMember(Name="version")] public long? Version;
        [DataMember(Name="loaded")] public bool Loaded;
        [DataMember(Name="loader")] public int? Loader;
        [DataMember(Name="accepted")] public int Accepted;
        [DataMember(Name="rejected")] public string[] Rejected;
        [DataMember(Name="disabled")] public object[] Disabled;
    }
    [DataContract] public sealed class WirelessSnapshot {
        [DataMember(Name="schema")] public int Schema;
        [DataMember(Name="requestId")] public long RequestId;
        [DataMember(Name="generation")] public int Generation;
        [DataMember(Name="complete")] public bool Complete;
        [DataMember(Name="ready")] public bool Ready;
        [DataMember(Name="devicePack",EmitDefaultValue=false)] public WirelessDevicePack DevicePack;
        [DataMember(Name="devices")] public WirelessDevice[] Devices;
        [DataMember(Name="unadapted",EmitDefaultValue=false)] public UnadaptedDevice[] Unadapted;
        [DataMember(Name="suppressed",EmitDefaultValue=false)] public SuppressedDevice[] Suppressed;
        [DataMember(Name="nativeMousePresent")] public bool? NativeMousePresent;
        [DataMember(Name="providerCount")] public int ProviderCount;
        [DataMember(Name="importedProviderCount")] public int ImportedProviderCount;
        [DataMember(Name="health")] public ReaderHealth[] Health;
        [DataMember(Name="errors")] public string[] Errors;
        [DataMember(Name="error")] public string Error;
        [DataMember(Name="checkedAtUtc")] public string CheckedAtUtc;
        [DataMember(Name="dpiResult",EmitDefaultValue=false)] public WirelessDpiResult DpiResult;
        [DataMember(Name="controlResult",EmitDefaultValue=false)] public WirelessControlResult ControlResult;
        [DataMember(Name="probeFamilies",EmitDefaultValue=false)] public bool? ProbeFamilies;
        [DataMember(Name="supportsHotplugSync",EmitDefaultValue=false)] public bool SupportsHotplugSync;
        // #4244: the engine asks for one PMIC settle re-poll this many ms after attach/detach.
        [DataMember(Name="settleRepollMs",EmitDefaultValue=false)] public int SettleRepollMs;
        [DataMember(Name="capabilities",EmitDefaultValue=false)] public string[] Capabilities;
        public string FamilyMemoryJson;
    }
    internal sealed class FamilyMemoryResult {
        internal bool Ok;
        internal string MemoryKey;
        internal string FamilyMemoryJson;
        internal string ErrorCode;
        internal bool? ProbeFamilies;
    }
    internal sealed class GenericBatteryWorker:IDisposable {
        readonly string root;
        readonly bool smoke;
        readonly int queryBudget;
        readonly Func<Process,bool> terminate;
        readonly Func<bool> isSystemShuttingDown;
        readonly object lifecycle=new object();
        readonly object query=new object();
        sealed class StdoutFrame {
            internal readonly string Line;
            internal readonly Exception Error;
            internal readonly bool Eof;
            internal StdoutFrame(string line,Exception error,bool eof){Line=line;Error=error;Eof=eof;}
        }
        sealed class ProcessStdoutPump:IDisposable {
            readonly BlockingCollection<StdoutFrame> queue=new BlockingCollection<StdoutFrame>(128);
            readonly CancellationTokenSource stop=new CancellationTokenSource();
            readonly Thread thread;
            volatile bool closed;
            int owners=2;
            int disposeCalled;
            internal ProcessStdoutPump(StreamReader reader){
                thread=new Thread(new ThreadStart(delegate{
                    try{
                        while(!closed){
                            string line=AppRuntime.ReadLineBounded(reader,524288);
                            if(line==null){TryPost(new StdoutFrame(null,null,true));break;}
                            if(!TryPost(new StdoutFrame(line,null,false)))break;
                        }
                    }catch(Exception ex){
                        TryPost(new StdoutFrame(null,ex,true));
                    }finally{
                        CompleteQueue();
                        ReleaseOwner();
                    }
                })) {IsBackground=true,Name="MyFinderEngineStdout"};
                thread.Start();
            }
            void CompleteQueue(){
                try{queue.CompleteAdding();}
                catch(ObjectDisposedException ex){SafeDiagnostic.Transition("generic_battery","pump_complete:"+ex.GetType().Name);}
                catch(InvalidOperationException ex){SafeDiagnostic.Transition("generic_battery","pump_complete:"+ex.GetType().Name);}
            }
            void ReleaseOwner(){
                if(Interlocked.Decrement(ref owners)!=0)return;
                try{queue.Dispose();}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("generic_battery","pump_queue_dispose:"+ex.GetType().Name);}
                try{stop.Dispose();}catch(ObjectDisposedException ex){SafeDiagnostic.Transition("generic_battery","pump_stop_dispose:"+ex.GetType().Name);}
            }
            bool TryPost(StdoutFrame frame){
                try{if(closed||queue.IsAddingCompleted)return false;queue.Add(frame,stop.Token);return true;}
                catch(Exception){return false;}
            }
            internal bool TryTake(int timeoutMilliseconds,CancellationToken token,out StdoutFrame frame){
                frame=null;
                try{
                    if(queue.TryTake(out frame,Math.Max(1,timeoutMilliseconds),token))return true;
                    if(closed||queue.IsCompleted){frame=new StdoutFrame(null,null,true);return true;}
                    return false;
                }
                catch(ObjectDisposedException){frame=new StdoutFrame(null,null,true);return true;}
                catch(InvalidOperationException){frame=new StdoutFrame(null,null,true);return true;}
            }
            public void Dispose(){
                if(Interlocked.Exchange(ref disposeCalled,1)!=0)return;
                closed=true;
                try{stop.Cancel();}
                catch(ObjectDisposedException ex){SafeDiagnostic.Transition("generic_battery","pump_cancel:"+ex.GetType().Name);}
                CompleteQueue();
                try{thread.Join(200);}
                catch(ThreadStateException ex){SafeDiagnostic.Transition("generic_battery","pump_join:"+ex.GetType().Name);}
                ReleaseOwner();
            }
        }
        int generation,externalResetEpoch;long sequence;
        Process process;
        ProcessStdoutPump stdoutPump;
        IntPtr job;
        bool disposed,quarantined,hotplugSyncSupported;
        volatile bool shuttingDown;
        long fullscreenFreezeState = -1L; // <0: unset; >=0: ((long)generation << 1) | (frozen ? 1L : 0L)
        int freezeRevision;
        internal bool FullscreenFrozen { get { long s = Interlocked.Read(ref fullscreenFreezeState); return s >= 0 && (s & 1L) != 0; } }

        // A one-way notification must neither start the engine nor wait behind a long poll.
        // Generation and state are packed into one 64-bit word so Send never observes a torn pair.
        // Every subsequent command also carries the paired state and generation so the engine self-heals.
        internal void SetFullscreenFreeze(bool frozen,int generation){
            if(generation<0)return;
            long next=((long)generation<<1)|(frozen?1L:0L);
            long prev;
            while(true){
                prev=Interlocked.Read(ref fullscreenFreezeState);
                int prevGen=prev<0?-1:(int)(prev>>1);
                if(generation<=prevGen)return;
                if(Interlocked.CompareExchange(ref fullscreenFreezeState,next,prev)==prev)break;
            }
            bool prevFrozen=prev>=0&&(prev&1L)!=0;
            if(prevFrozen==frozen)return;
            int revision=Interlocked.Increment(ref freezeRevision);
            Process child=process;
            if(child==null||ShuttingDown)return;
            ThreadPool.QueueUserWorkItem(delegate{
                try{
                    Send(child,"{\"command\":\"set_fullscreen_freeze\",\"frozen\":"+(frozen?"true":"false")+",\"generation\":"+generation+"}",500,
                        permitted:delegate{return revision==Volatile.Read(ref freezeRevision)&&process==child&&!ShuttingDown;});
                }catch(TimeoutException){return;} // The next command repeats the state and freezeGeneration.
                catch(OperationCanceledException){return;} // Superseded by a newer transition.
                catch(AggregateException){return;} // The worker may have closed its pipe.
                catch(InvalidOperationException){return;}
            });
        }
        DevicePackManager packManager;
        FamilyMemoryStore familyMemory;
        Func<bool> probeFamiliesReader;
        bool? probeFamiliesOverride;
        readonly string explicitPackPath;readonly long explicitPackVersion;
        long loadedPackVersion;int failedPackGeneration=-1;int exitedGeneration=-1;
        sealed class DpiLease {internal string Token,Provider;internal int Current,MinDpi,MaxDpi,StepDpi;internal bool CanEditValue;internal int[] Stages;internal DateTime Checked;internal int Generation;}
        readonly Dictionary<string,DpiLease> dpiLeases=new Dictionary<string,DpiLease>(StringComparer.Ordinal);
        sealed class ControlLease {internal string Token,Provider,Kind;internal WirelessControls Controls;internal DateTime Checked;internal int Generation;}
        readonly Dictionary<string,ControlLease> controlLeases=new Dictionary<string,ControlLease>(StringComparer.Ordinal);
        // Units whose last change was never confirmed: no write is offered again until a read newer than this time.
        readonly Dictionary<string,DateTime> controlLockouts=new Dictionary<string,DateTime>(StringComparer.Ordinal);
        internal const int MaxYieldSeconds=300;
        sealed class YieldEntry {internal DateTime Until;internal string PhysicalId;}
        readonly object yieldGate=new object();
        // #3416 per-device override for reading next to vendor software: public id -> allow.
        // true = keep reading (conflict backoff still applies), false = always stand aside.
        readonly Dictionary<string,bool> vendorAppOverrides=new Dictionary<string,bool>(StringComparer.Ordinal);
        internal void SetAllowReadWithVendorApp(string id,bool? allow){
            if(!IsValidDeviceId(id))return;
            lock(yieldGate){if(allow.HasValue){if(vendorAppOverrides.Count<64||vendorAppOverrides.ContainsKey(id))vendorAppOverrides[id]=allow.Value;}else vendorAppOverrides.Remove(id);}
        }
        internal string VendorAppOverridesJson(){
            lock(yieldGate){
                var sb=new StringBuilder("{");bool first=true;
                foreach(var pair in vendorAppOverrides){if(!first)sb.Append(',');first=false;sb.Append('"').Append(pair.Key).Append("\":").Append(pair.Value?"true":"false");}
                return sb.Append('}').ToString();
            }
        }
        readonly Dictionary<string,YieldEntry> pausedDevices=new Dictionary<string,YieldEntry>(StringComparer.Ordinal);
        readonly Dictionary<string,string> physicalByDevice=new Dictionary<string,string>(StringComparer.Ordinal);
        internal GenericBatteryWorker(string engineRoot=null,bool packageSmoke=false,int timeoutMilliseconds=45000,Func<Process,bool> terminateProcess=null,string devicePackPath=null,long devicePackVersion=0,Func<bool> shutdownCheck=null){root=engineRoot??Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"..","engine"));smoke=packageSmoke;queryBudget=Math.Max(100,Math.Min(45000,timeoutMilliseconds));terminate=terminateProcess??TryTerminate;isSystemShuttingDown=shutdownCheck??new Func<bool>(delegate{return SystemShutdown.IsShuttingDown;});explicitPackPath=devicePackPath;explicitPackVersion=devicePackVersion;}
        bool ShuttingDown {get{return disposed||shuttingDown||isSystemShuttingDown();}}
        internal void MarkShuttingDown(){shuttingDown=true;Interlocked.Increment(ref externalResetEpoch);}
        internal void StopIfShuttingDown(){lock(lifecycle){if(shuttingDown)Stop();}}
        internal void BeginShutdown(){lock(lifecycle){shuttingDown=true;externalResetEpoch++;Stop();}}
        internal void CancelShutdown(){lock(lifecycle){if(!disposed)shuttingDown=false;}}
        internal void UseDevicePacks(DevicePackManager manager){lock(query){if(process!=null)throw new InvalidOperationException("Attach device packs before starting the worker.");packManager=manager;}}
        internal void UseFamilyMemory(FamilyMemoryStore store){lock(query){if(process!=null)throw new InvalidOperationException("Attach family memory before starting the worker.");familyMemory=store;}}
        internal void UseProbeFamilies(Func<bool> reader){lock(query){probeFamiliesReader=reader;}}
        bool CurrentProbeFamilies(){if(probeFamiliesOverride.HasValue)return probeFamiliesOverride.Value;if(probeFamiliesReader!=null)return probeFamiliesReader();return DeviceSettings.Current.AutoDetectMoreDevices;}
        internal bool Available {get{return File.Exists(Path.Combine(root,"runtime","python.exe"))&&File.Exists(Path.Combine(root,"server.py"));}}
        [StructLayout(LayoutKind.Sequential)] struct BasicLimits {
            public long PerProcess,PerJob;public uint Flags;public UIntPtr MinWorking,MaxWorking;public uint ActiveLimit;public UIntPtr Affinity;public uint Priority,Scheduling;
        }
        [StructLayout(LayoutKind.Sequential)] struct Counters {public ulong Read,Write,Other,ReadBytes,WriteBytes,OtherBytes;}
        [StructLayout(LayoutKind.Sequential)] struct ExtendedLimits {public BasicLimits Basic;public Counters Io;public UIntPtr ProcessMemory,JobMemory,PeakProcess,PeakJob;}
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr CreateJobObject(IntPtr security,string name);
        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool SetInformationJobObject(IntPtr job,int kind,ref ExtendedLimits limits,uint length);
        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool CloseHandle(IntPtr handle);
        Process Start() {
            lock(lifecycle){
                if(disposed)throw new ObjectDisposedException("GenericBatteryWorker");
                if(ShuttingDown)throw new OperationCanceledException("System is shutting down.");
                if(quarantined&&!Stop())throw new IOException("上次设备读取进程仍未退出，控制暂时停用。");
                if(process!=null&&!process.HasExited)return process;
                if(process!=null)ReportPackFailure();
                if(!Stop())throw new IOException("上次设备读取进程仍未退出，控制暂时停用。");
                if(!Available)throw new IOException("请使用带设备读取组件的完整发行包。");
            }
            for(int attempt=0;attempt<3;attempt++)using(var lease=packManager==null?null:packManager.OpenForStart()){
                Process child;
                int childGen,resetEpoch;
                long childPackVer;
                lock(lifecycle){
                    if(disposed)throw new ObjectDisposedException("GenericBatteryWorker");
                    if(ShuttingDown)throw new OperationCanceledException("System is shutting down.");
                    string packPath=lease==null?explicitPackPath:lease.Path;
                    childPackVer=lease==null?explicitPackVersion:lease.Record.Version;
                    loadedPackVersion=childPackVer;
                    var info=new ProcessStartInfo(Path.Combine(root,"runtime","python.exe"),"-I -B -u \""+Path.Combine(root,"server.py")+"\""+(smoke?" --package-smoke":"")+(packPath==null?"":" --device-pack "+UpdateProcess.Quote(packPath))+" --probe-families "+(CurrentProbeFamilies()?"on":"off")) {
                        WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
                        RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
                    };
                    process=Process.Start(info);
                    if(process==null)throw new IOException("Unable to start the device reader process.");
                    process.ErrorDataReceived+=delegate{};process.BeginErrorReadLine();
                    job=CreateJobObject(IntPtr.Zero,null);
                    if(job!=IntPtr.Zero){var limits=new ExtendedLimits();limits.Basic.Flags=0x2000;
                        if(!SetInformationJobObject(job,9,ref limits,(uint)Marshal.SizeOf(typeof(ExtendedLimits)))||!AssignProcessToJobObject(job,process.Handle)){Stop();throw new IOException("Reader process lifetime protection failed.");}}
                    else{Stop();throw new IOException("Reader process lifetime protection failed.");}
                    stdoutPump=new ProcessStdoutPump(process.StandardOutput);
                    generation++;
                    hotplugSyncSupported=false;
                    child=process;
                    childGen=generation;resetEpoch=externalResetEpoch;
                }
                // Release lifecycle before synchronous IPC waits so BeginShutdown/Reset/Dispose can stop immediately.
                // A handshake failure caused by Reset() (superseded child) must not roll back a good device pack.
                if(lease!=null){
                    try{var ready=ReadyCore(child,childPackVer,Math.Min(20000,queryBudget),CancellationToken.None,childGen);packManager.SetLoaded(childPackVer,ready.DevicePack.Disabled==null?0:ready.DevicePack.Disabled.Length);}
                    catch(Exception error){
                        lock(lifecycle){
                            if(!Stop())throw new IOException("pack_engine_stop_failed");
                            if(disposed)throw new ObjectDisposedException("GenericBatteryWorker");
                            if(ShuttingDown)throw new OperationCanceledException("System is shutting down.");
                            // Receive may already have reaped this child on timeout or EOF.
                            if(resetEpoch!=externalResetEpoch||generation!=childGen)throw new IOException("读取组件已重置，请重新同步。");
                            packManager.StartupRejected(childPackVer,IsPackRefusal(error));
                        }
                        continue;
                    }
                }
                if(familyMemory!=null&&familyMemory.HasEntries){
                    FamilyMemoryResult restore;
                    try{restore=SendFamilyMemoryCore(child,childGen,"set",null,null,familyMemory.GetFamilyMemoryJson(),Math.Min(20000,queryBudget));}
                    catch(Exception){Stop();throw;}
                    if(!restore.Ok){Stop();throw new IOException("family_memory_restore_failed:"+(restore.ErrorCode??"unknown"));}
                }
                lock(lifecycle){
                    if(disposed)throw new ObjectDisposedException("GenericBatteryWorker");
                    if(ShuttingDown)throw new OperationCanceledException("System is shutting down.");
                    if(process!=child||generation!=childGen)throw new IOException("读取组件已重置，请重新同步。");
                    return child;
                }
            }
            throw new IOException("pack_startup_failed");
        }
        // A stuck writer owns only this child's pipe. Receive uses the same clock.
        Stopwatch Send(Process child,string message,int timeout=0,CancellationToken token=default(CancellationToken),Func<bool> permitted=null,bool manualRead=false){
            int budget=timeout>0?timeout:queryBudget;
            var clock=Stopwatch.StartNew();
            string line=message;
            var ids=GetPausedSkipIds(DateTime.UtcNow);
            if(ids.Length>0)line=message.Substring(0,message.Length-1)+",\"pausedPhysicalIds\":[\""+String.Join("\",\"",ids)+"\"]}";
            if(line.EndsWith("}",StringComparison.Ordinal))line=line.Substring(0,line.Length-1)+",\"allowReadWithVendorApp\":"+VendorAppOverridesJson()+"}";
            var send=Task.Factory.StartNew(delegate{
                // Serialize just the writes for this child. A wedged pipe cannot block its replacement.
                var writer=child.StandardInput;
                if(!Monitor.TryEnter(writer,Math.Max(0,budget-(int)clock.ElapsedMilliseconds)))return false;
                try{
                    if(clock.ElapsedMilliseconds>=budget||token.IsCancellationRequested||permitted!=null&&!permitted())return false;
                    long packedFreeze=Interlocked.Read(ref fullscreenFreezeState);
                    int freezeGen=packedFreeze<0?-1:(int)(packedFreeze>>1);
                    bool frozen=packedFreeze>=0&&(packedFreeze&1L)!=0&&!manualRead;
                    string freezeSuffix=",\"fullscreenFrozen\":"+(frozen?"true":"false")+((!manualRead&&freezeGen>=0)?",\"freezeGeneration\":"+freezeGen:"")+"}";
                    writer.WriteLine(line.Substring(0,line.Length-1)+freezeSuffix);
                    writer.Flush();
                    return true;
                }finally{Monitor.Exit(writer);}
            },CancellationToken.None,TaskCreationOptions.None,TaskScheduler.Default);
            if(!send.Wait(Math.Max(0,budget-(int)clock.ElapsedMilliseconds),token)||clock.ElapsedMilliseconds>=budget)
                throw new TimeoutException("ipc_send_timeout");
            if(!send.Result)throw new OperationCanceledException();
            return clock;
        }
        internal WirelessSnapshot Ready(long version,int timeoutMilliseconds,CancellationToken token){lock(query){try{return ReadyCore(Start(),version,Math.Min(20000,timeoutMilliseconds),token);}catch{Stop();throw;}}}
        WirelessSnapshot ReadyCore(Process child,long version,int timeoutMilliseconds,CancellationToken token,int? expectedGeneration=null){
            token.ThrowIfCancellationRequested();long request=Interlocked.Increment(ref sequence);
            int currentGeneration;
            if(expectedGeneration.HasValue)currentGeneration=expectedGeneration.Value;
            else lock(lifecycle)currentGeneration=generation;
            var clock=Send(child,"{\"command\":\"ready\",\"requestId\":"+request+",\"generation\":"+currentGeneration+"}",timeoutMilliseconds,token);
            var result=Receive(child,request,currentGeneration,null,null,clock,timeoutMilliseconds,token);
            // No reply, timeout or exit is not evidence against the pack (Receive reports those as Error on a
            // snapshot without a ready schema-2 frame): report them as an unresponsive engine.
            if(result.Schema!=2||!result.Ready||result.DevicePack==null)throw new TimeoutException("pack_engine_unresponsive");
            // A ready reply that did not load exactly this pack is the engine's deterministic verdict on the pack.
            if(!String.IsNullOrEmpty(result.Error)||!result.DevicePack.Loaded||result.DevicePack.Version!=version
                // No rejected row is currently allowlisted. Disabled rules are accepted independently.
                ||(result.DevicePack.Rejected!=null&&Array.Exists(result.DevicePack.Rejected,delegate(string reason){return !String.IsNullOrEmpty(reason);})))throw new InvalidDataException("pack_ready_rejected");
            return result;
        }
        static bool IsPackRefusal(Exception error){var data=error as InvalidDataException;return data!=null&&data.Message=="pack_ready_rejected";}
        internal bool ActivatePack(string staging,long version,Func<string> promote,CancellationToken token){lock(query){
            token.ThrowIfCancellationRequested();if(disposed)throw new ObjectDisposedException("GenericBatteryWorker");
            if(ShuttingDown)throw new OperationCanceledException("System is shutting down.");
            using(var lease=packManager==null?null:packManager.LockTrial(staging))
            using(var trial=new GenericBatteryWorker(root,smoke,20000,null,staging,version,isSystemShuttingDown)){
                try{trial.Ready(version,20000,token);}catch(TimeoutException){throw new TimeoutException("pack_trial_timeout");}
                if(!trial.Stop())throw new IOException("pack_trial_stop_failed");
                token.ThrowIfCancellationRequested();if(ShuttingDown)throw new OperationCanceledException("System is shutting down.");promote();
            }
            if(!Stop())throw new IOException("pack_engine_stop_failed");
            try{Start();}catch{Stop();throw;}
            lock(lifecycle)return loadedPackVersion==version;
        }}
        // Only an engine process that exited (or failed to answer at all) soon after loading a pack is reported, and
        // EngineFailed merely counts it toward a non-quarantining rollback. Device-level problems (Bluetooth timeouts,
        // sleeping devices, driver contention, read errors, DPI results not confirmed) reach callers as snapshot
        // errors and are never reported here.
        void ReportPackFailure(){lock(lifecycle){if(!ShuttingDown&&packManager!=null&&loadedPackVersion>0&&failedPackGeneration!=generation){failedPackGeneration=generation;packManager.EngineFailed(loadedPackVersion,DateTime.UtcNow);}}}
        // Reports only with evidence that the engine process itself died: its stdout closed or broke, or the still
        // attached process has exited. A timeout (the engine was stopped, not dead) is never reported. Call before
        // Stop() in catch paths so the live process can still be inspected.
        void ReportEngineExit(){lock(lifecycle){
            bool exited=exitedGeneration==generation;
            if(!exited&&process!=null)try{exited=process.HasExited;}catch(InvalidOperationException ex){SafeDiagnostic.Transition("engine_exit_probe",ex.GetType().Name);}catch(System.ComponentModel.Win32Exception ex){SafeDiagnostic.Transition("engine_exit_probe",ex.GetType().Name);}
            if(exited)ReportPackFailure();
        }}
        internal FamilyMemoryResult DisableFamilyDevice(string deviceId){
            if(!Regex.IsMatch(deviceId??"",@"\Adevice-[a-f0-9]{24}\z"))return new FamilyMemoryResult {Ok=false,ErrorCode="unknown_device"};
            lock(query){
                Process child;int currentGeneration;
                lock(lifecycle){child=process;currentGeneration=generation;if(disposed||quarantined||child==null||child.HasExited)return new FamilyMemoryResult {Ok=false,ErrorCode="engine_not_ready"};}
                try{return SendFamilyMemoryCore(child,currentGeneration,"disable",deviceId,null,null);}
                catch(Exception){Stop();return new FamilyMemoryResult {Ok=false,ErrorCode="engine_not_ready"};}
            }
        }
        internal FamilyMemoryResult EnableFamilyDevice(string memoryKey){
            if(!FamilyMemoryJson.IsValidMemoryKey(memoryKey))return new FamilyMemoryResult {Ok=false,ErrorCode="invalid_memory_key"};
            lock(query){
                try{
                    var child=Start();int currentGeneration;lock(lifecycle)currentGeneration=generation;
                    return SendFamilyMemoryCore(child,currentGeneration,"enable",null,memoryKey,null);
                }catch(Exception){Stop();return new FamilyMemoryResult {Ok=false,ErrorCode="engine_not_ready"};}
            }
        }
        internal bool RestartForProbeFamilies(bool enabled){
            lock(query){
                probeFamiliesOverride=enabled;
                if(ShuttingDown||!Available)return false;
                if(!Stop())return false;
                try{
                    var child=Start();int currentGeneration;lock(lifecycle)currentGeneration=generation;
                    var check=SendFamilyMemoryCore(child,currentGeneration,"get",null,null,null,Math.Min(20000,queryBudget));
                    if(!check.Ok){Stop();return false;}
                    return true;
                }catch(Exception){Stop();return false;}
            }
        }
        FamilyMemoryResult SendFamilyMemoryCore(Process child,int currentGeneration,string op,string deviceId,string memoryKey,string memoryJson,int timeoutMilliseconds=0){
            long request=Interlocked.Increment(ref sequence);
            var cmd=new StringBuilder("{\"command\":\"family_memory\",\"op\":");
            FamilyMemoryJson.WriteString(cmd,op);
            cmd.Append(",\"requestId\":").Append(request).Append(",\"generation\":").Append(currentGeneration);
            if(deviceId!=null){cmd.Append(",\"deviceId\":");FamilyMemoryJson.WriteString(cmd,deviceId);}
            if(memoryKey!=null){cmd.Append(",\"memoryKey\":");FamilyMemoryJson.WriteString(cmd,memoryKey);}
            if(memoryJson!=null){cmd.Append(",\"familyMemory\":").Append(memoryJson);}
            cmd.Append('}');
            string line=cmd.ToString();
            if(Encoding.UTF8.GetByteCount(line)>FamilyMemoryJson.MaxFileBytes)return new FamilyMemoryResult {Ok=false,ErrorCode="payload_too_large"};
            var clock=Send(child,line,timeoutMilliseconds);
            return ReceiveFamilyMemory(child,request,currentGeneration,clock,timeoutMilliseconds);
        }
        FamilyMemoryResult ReceiveFamilyMemory(Process child,long request,int currentGeneration,Stopwatch clock,int timeoutMilliseconds=0){
            int budget=timeoutMilliseconds>0?timeoutMilliseconds:queryBudget;
            ProcessStdoutPump pump;lock(lifecycle)pump=process==child?stdoutPump:null;
            if(pump==null){Stop();return new FamilyMemoryResult {Ok=false,ErrorCode="engine_not_ready"};}
            for(int frames=0;frames<128;frames++){
                int remaining=Math.Max(1,budget-(int)clock.ElapsedMilliseconds);
                StdoutFrame frame;
                if(clock.ElapsedMilliseconds>=budget||!pump.TryTake(remaining,CancellationToken.None,out frame)||clock.ElapsedMilliseconds>=budget){Stop();return new FamilyMemoryResult {Ok=false,ErrorCode="timeout"};}
                if(frame==null||frame.Error!=null||frame.Eof||frame.Line==null){Stop();return new FamilyMemoryResult {Ok=false,ErrorCode="engine_not_ready"};}
                FamilyMemoryResult parsed;bool matches;
                if(!TryParseFamilyMemoryReply(frame.Line,request,currentGeneration,out parsed,out matches)||!matches){
                    if(clock.ElapsedMilliseconds>=budget)break;
                    continue;
                }
                lock(lifecycle)if(disposed||process!=child||generation!=currentGeneration)return new FamilyMemoryResult {Ok=false,ErrorCode="engine_not_ready"};
                return parsed;
            }
            Stop();return new FamilyMemoryResult {Ok=false,ErrorCode="timeout"};
        }
        static bool TryParseFamilyMemoryReply(string json,long expectedRequest,int expectedGeneration,out FamilyMemoryResult result,out bool matches){
            result=null;matches=false;
            if(String.IsNullOrEmpty(json)||json.Length>524288)return false;
            Dictionary<string,object> obj;
            try{obj=PackJson.Parse(Encoding.UTF8.GetBytes(json)) as Dictionary<string,object>;}
            catch(InvalidDataException){return false;}
            if(obj==null)return false;
            object replyObj;if(!obj.TryGetValue("reply",out replyObj)||!String.Equals(replyObj as string,"family_memory",StringComparison.Ordinal))return false;
            object reqObj;long reqId=-1;
            if(!obj.TryGetValue("requestId",out reqObj))return false;
            try{reqId=PackJson.Integer(reqObj);}catch(InvalidDataException){return false;}
            object errObj;string error=obj.TryGetValue("error",out errObj)?errObj as string:null;
            if(reqId==0&&String.Equals(error,"payload_too_large",StringComparison.Ordinal)){
                matches=true;result=new FamilyMemoryResult {Ok=false,ErrorCode="payload_too_large"};return true;
            }
            object genObj;long gen=-1;
            if(!obj.TryGetValue("generation",out genObj))return false;
            try{gen=PackJson.Integer(genObj);}catch(InvalidDataException){return false;}
            if(reqId!=expectedRequest||gen!=expectedGeneration)return false;
            matches=true;
            object okObj;bool ok=obj.TryGetValue("ok",out okObj)&&okObj is bool&&(bool)okObj;
            object keyObj;string memKey=obj.TryGetValue("memoryKey",out keyObj)?keyObj as string:null;
            if(memKey!=null&&!FamilyMemoryJson.IsValidMemoryKey(memKey))memKey=null;
            object probeObj;bool? probeFamilies=obj.TryGetValue("probeFamilies",out probeObj)&&probeObj is bool?(bool?)probeObj:null;
            string memJson=null;
            object memObj;
            if(obj.TryGetValue("familyMemory",out memObj)&&memObj!=null){
                try{memJson=FamilyMemoryJson.SerializeMemoryMap(FamilyMemoryJson.ParseMemoryMapObject(memObj));}
                catch(InvalidDataException){
                    result=new FamilyMemoryResult {Ok=false,ErrorCode="invalid_snapshot"};return true;
                }
            }
            result=new FamilyMemoryResult {
                Ok=ok,MemoryKey=memKey,FamilyMemoryJson=memJson,
                ErrorCode=CleanErrorCode(error),ProbeFamilies=probeFamilies
            };
            return true;
        }
        static string CleanErrorCode(string value){
            if(String.IsNullOrEmpty(value))return null;
            return Regex.IsMatch(value,@"\A[a-z0-9_]{1,48}\z")?value:"unknown_error";
        }
        internal static bool SnapshotAdvertisesHotplugSync(WirelessSnapshot snapshot){
            if(snapshot==null)return false;
            if(snapshot.SupportsHotplugSync)return true;
            if(snapshot.Capabilities!=null){
                foreach(string cap in snapshot.Capabilities){
                    if(String.Equals(cap,"hotplug_sync",StringComparison.Ordinal))return true;
                }
            }
            return false;
        }
        // False while a stopped engine process could not be confirmed dead: it may still hold a receiver open.
        internal bool DeviceAccessReleased {get{lock(lifecycle)return !quarantined;}}
        internal bool HotplugSyncSupported {get{lock(lifecycle)return hotplugSyncSupported;}}
        // ---- Web configurator yield: one exact receiver is left alone while a browser owns it. ----
        internal void PauseDevicePollingUntil(string deviceId,DateTime untilUtc,string physicalId=null){
            if(!IsValidDeviceId(deviceId))return;
            DateTime now=DateTime.UtcNow,limit=now.AddSeconds(MaxYieldSeconds);
            lock(yieldGate){
                if(untilUtc<=now){pausedDevices.Remove(deviceId);return;}
                if(!IsValidDeviceId(physicalId)&&!physicalByDevice.TryGetValue(deviceId,out physicalId))physicalId=null;
                pausedDevices[deviceId]=new YieldEntry {Until=untilUtc<limit?untilUtc:limit,PhysicalId=physicalId};
            }
        }
        // Devices behind one receiver pause and resume together, whichever card the user acts on.
        List<string> YieldKeysFor(string deviceId){
            var keys=new List<string>();if(deviceId==null||pausedDevices.Count==0)return keys;
            string physicalId;YieldEntry own;
            if(pausedDevices.TryGetValue(deviceId,out own)&&own.PhysicalId!=null)physicalId=own.PhysicalId;else physicalByDevice.TryGetValue(deviceId,out physicalId);
            foreach(var pair in pausedDevices)if(pair.Key==deviceId||physicalId!=null&&pair.Value.PhysicalId==physicalId)keys.Add(pair.Key);
            return keys;
        }
        internal bool ResumeDevicePolling(string deviceId){lock(yieldGate){var keys=YieldKeysFor(deviceId);foreach(string key in keys)pausedDevices.Remove(key);return keys.Count>0;}}
        internal int GetWebYieldRemainingSeconds(string deviceId){
            DateTime now=DateTime.UtcNow;int remaining=0;
            lock(yieldGate){PruneYields(now);foreach(string key in YieldKeysFor(deviceId))remaining=Math.Max(remaining,Math.Max(1,(int)Math.Ceiling((pausedDevices[key].Until-now).TotalSeconds)));}
            return remaining;
        }
        internal string[] GetPausedDeviceIds(DateTime nowUtc){lock(yieldGate){PruneYields(nowUtc);var ids=new List<string>(pausedDevices.Keys);ids.Sort(StringComparer.Ordinal);return ids.ToArray();}}
        // The engine skips by physical receiver id, so both ids go into the skip list.
        internal string[] GetPausedSkipIds(DateTime nowUtc){
            lock(yieldGate){
                PruneYields(nowUtc);var ids=new SortedSet<string>(StringComparer.Ordinal);
                foreach(var pair in pausedDevices){ids.Add(pair.Key);if(pair.Value.PhysicalId!=null)ids.Add(pair.Value.PhysicalId);}
                var list=new string[ids.Count];ids.CopyTo(list);return list;
            }
        }
        internal bool IsPollingPaused(string deviceId,string physicalId,DateTime nowUtc){
            lock(yieldGate){
                PruneYields(nowUtc);if(pausedDevices.Count==0)return false;
                if(deviceId!=null&&pausedDevices.ContainsKey(deviceId))return true;
                if(physicalId==null&&deviceId!=null)physicalByDevice.TryGetValue(deviceId,out physicalId);
                if(physicalId!=null)foreach(var entry in pausedDevices.Values)if(entry.PhysicalId==physicalId)return true;
                return false;
            }
        }
        // Caller holds yieldGate. A clock that jumped back must not extend a pause beyond its limit.
        void PruneYields(DateTime now){
            List<string> expired=null;
            foreach(var pair in pausedDevices)if(pair.Value.Until<=now||(pair.Value.Until-now).TotalSeconds>MaxYieldSeconds+5){if(expired==null)expired=new List<string>();expired.Add(pair.Key);}
            if(expired!=null)foreach(string id in expired)pausedDevices.Remove(id);
        }
        void RememberPhysicalIds(WirelessSnapshot snapshot){
            lock(yieldGate)foreach(var device in snapshot.Devices??new WirelessDevice[0]){
                if(device==null||device.Id==null||device.PhysicalId==null)continue;
                if(physicalByDevice.Count>=256&&!physicalByDevice.ContainsKey(device.Id))physicalByDevice.Clear();
                physicalByDevice[device.Id]=device.PhysicalId;
                YieldEntry entry;if(pausedDevices.TryGetValue(device.Id,out entry)&&entry.PhysicalId==null)entry.PhysicalId=device.PhysicalId;
            }
        }
        internal WirelessSnapshot HotplugSync(Action<WirelessSnapshot> progress=null,bool parkEmptyReaders=false) {lock(query){
            // hotplug_sync takes no skip list, so a paused receiver needs the skip-aware full poll instead.
            if(GetPausedSkipIds(DateTime.UtcNow).Length>0)return Poll(false,null,progress,parkEmptyReaders);
            try {
                if(ShuttingDown)return new WirelessSnapshot {Error="系统正在关机，已停止设备读取。"};
                var child=Start();
                int currentGeneration;bool useHotplug;
                lock(lifecycle){currentGeneration=generation;useHotplug=hotplugSyncSupported;}
                long request=Interlocked.Increment(ref sequence);
                bool readDpi=DeviceSettings.Current.DpiControlEnabled;
                Stopwatch clock;
                if(!useHotplug){
                    clock=Send(child,"{\"command\":\"poll\",\"requestId\":"+request+",\"generation\":"+currentGeneration+",\"force\":true,\"parkEmptyReaders\":"+(parkEmptyReaders?"true":"false")+",\"readDpi\":"+(readDpi?"true":"false")+"}");
                }else{
                    clock=Send(child,"{\"command\":\"hotplug_sync\",\"requestId\":"+request+",\"generation\":"+currentGeneration+",\"parkEmptyReaders\":"+(parkEmptyReaders?"true":"false")+",\"readDpi\":"+(readDpi?"true":"false")+"}");
                }
                var result=Receive(child,request,currentGeneration,progress,null,clock);
                if(!String.IsNullOrEmpty(result.Error)){
                    if(useHotplug){lock(lifecycle)hotplugSyncSupported=false;}
                    ReportEngineExit();
                }
                return result;
            }catch(OperationCanceledException){Stop();return new WirelessSnapshot {Error="系统正在关机，已停止设备读取。"};}
            catch(Exception){ReportEngineExit();Stop();return new WirelessSnapshot {Error="设备读取组件暂不可用，保留最近数据。"};}
        }}
        internal static bool TryParseUtcTimestamp(string text,out DateTime utc){
            return DateTime.TryParse(text,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AdjustToUniversal|System.Globalization.DateTimeStyles.AssumeUniversal,out utc);
        }
        internal static bool IsValidDeviceId(string value){
            return value!=null&&Regex.IsMatch(value,@"\Adevice-[a-f0-9]{24}\z");
        }
        internal WirelessSnapshot Poll(bool force=false,string deviceId=null,Action<WirelessSnapshot> progress=null,bool parkEmptyReaders=false,string physicalId=null,string[] skipIdlePhysicalIds=null,bool manualRefresh=false) {lock(query){
            try {
                if(ShuttingDown)return new WirelessSnapshot {Error="系统正在关机，已停止设备读取。"};
                if(deviceId!=null&&physicalId!=null||deviceId!=null&&!IsValidDeviceId(deviceId)||physicalId!=null&&!IsValidDeviceId(physicalId))return new WirelessSnapshot {Error="无效或冲突的设备刷新目标。"};
                var child=Start();int currentGeneration;lock(lifecycle)currentGeneration=generation;long request=Interlocked.Increment(ref sequence);
                bool readDpi=DeviceSettings.Current.DpiControlEnabled;
                string[] pausedIds=GetPausedSkipIds(DateTime.UtcNow);
                if(pausedIds.Length>0){
                    // The engine ignores the skip list for forced or targeted reads: a read aimed at a paused
                    // receiver becomes a normal full poll that leaves this receiver out.
                    if((deviceId!=null||physicalId!=null)&&IsPollingPaused(deviceId,physicalId,DateTime.UtcNow)){deviceId=null;physicalId=null;}
                    if(deviceId==null&&physicalId==null){
                        force=false;
                        var merged=new List<string>(pausedIds);
                        foreach(string id in skipIdlePhysicalIds??new string[0])if(id!=null&&!merged.Contains(id))merged.Add(id);
                        skipIdlePhysicalIds=merged.ToArray();
                    }
                }
                string skipJson="";
                if(!force&&deviceId==null&&physicalId==null&&skipIdlePhysicalIds!=null&&skipIdlePhysicalIds.Length>0){
                    var sb=new StringBuilder(",\"skipIdlePhysicalIds\":[");int added=0;
                    for(int i=0;i<skipIdlePhysicalIds.Length&&added<64;i++){
                        string sid=skipIdlePhysicalIds[i];
                        if(IsValidDeviceId(sid)){
                            if(added>0)sb.Append(',');
                            sb.Append('"').Append(sid).Append('"');added++;
                        }
                    }
                    sb.Append(']');
                    if(added>0)skipJson=sb.ToString();
                }
                var clock=Send(child,"{\"command\":\"poll\",\"requestId\":"+request+",\"generation\":"+currentGeneration+",\"force\":"+(force?"true":"false")+",\"parkEmptyReaders\":"+(parkEmptyReaders?"true":"false")+",\"readDpi\":"+(readDpi?"true":"false")+(manualRefresh&&force&&deviceId==null&&physicalId==null?",\"manualRefresh\":true":"")+(deviceId==null?"":",\"deviceId\":\""+deviceId+"\"")+(physicalId==null?"":",\"physicalId\":\""+physicalId+"\"")+skipJson+"}",manualRead:manualRefresh);
                var result=Receive(child,request,currentGeneration,progress,null,clock);if(!String.IsNullOrEmpty(result.Error))ReportEngineExit();return result;
            }catch(OperationCanceledException){Stop();return new WirelessSnapshot {Error="系统正在关机，已停止设备读取。"};}
            catch(Exception){ReportEngineExit();Stop();return new WirelessSnapshot {Error="设备读取组件暂不可用，保留最近数据。"};}
        }}
        internal WirelessSnapshot SetDpi(string deviceId,string targetToken,int dpi,int expectedDpi,string mode="stage",int? stageIndex=null,Func<bool> permitted=null) {
            int submittedGeneration;lock(lifecycle)submittedGeneration=generation;
            bool isValueMode=String.Equals(mode,"value",StringComparison.OrdinalIgnoreCase);
            lock(query){
            var write=new WirelessDpiResult {DeviceId=deviceId,TargetToken=targetToken,RequestedDpi=dpi};bool attempted=false;
            if(!DeviceSettings.Current.DpiControlEnabled)return DpiFailure(write,"DPI 控制已在设置中关闭。",false);
            if(!IsValidDeviceId(deviceId)||!WirelessDpi.ValidToken(targetToken)||!WirelessDpi.ValidValue(dpi)||!WirelessDpi.ValidValue(expectedDpi))return DpiFailure(write,"无效的DPI控制目标。",false);
            if(IsPollingPaused(deviceId,null,DateTime.UtcNow))return DpiFailure(write,AtkBatteryTray.Localization.T("controls.error.paused","设备正在让路给网页配置，请先恢复监控。"),false);
            try {
                Process child;int currentGeneration;string expectedProvider;
                lock(lifecycle){
                    DpiLease lease=null;child=process;currentGeneration=generation;
                    bool leaseValid=!(disposed||quarantined||child==null||child.HasExited||generation!=submittedGeneration||!dpiLeases.TryGetValue(deviceId,out lease)||lease.Generation!=submittedGeneration||lease.Token!=targetToken||lease.Current!=expectedDpi||(DateTime.UtcNow-lease.Checked).TotalSeconds>90||lease.Checked>DateTime.UtcNow.AddSeconds(5));
                    if(stageIndex.HasValue&&(!leaseValid||stageIndex.Value<0||stageIndex.Value>=lease.Stages.Length
                        ||!isValueMode&&lease.Stages[stageIndex.Value]!=dpi))return DpiFailure(write,"dpi_target_changed",false);
                    bool targetAllowed=leaseValid&&(isValueMode?(lease.CanEditValue&&dpi>=lease.MinDpi&&dpi<=lease.MaxDpi):(Array.IndexOf(lease.Stages,dpi)>=0));
                    if(!targetAllowed)return DpiFailure(write,isValueMode&&leaseValid&&!lease.CanEditValue?"此设备暂不支持自定义 DPI 数值修改。":(isValueMode&&leaseValid?"dpi_out_of_range":"DPI状态或设备已改变，请先同步。"),false);
                    expectedProvider=lease.Provider;dpiLeases.Remove(deviceId);
                }
                long request=Interlocked.Increment(ref sequence);
                attempted=true;
                string extraMode=(isValueMode?",\"mode\":\"value\"":"")+(stageIndex.HasValue?",\"stageIndex\":"+stageIndex.Value:"");
                var clock=Send(child,"{\"command\":\"set_dpi\",\"requestId\":"+request+",\"generation\":"+currentGeneration+",\"deviceId\":\""+deviceId+"\",\"dpi\":"+dpi+",\"targetToken\":\""+targetToken+"\",\"expectedDpi\":"+expectedDpi+extraMode+"}",permitted:delegate{return DeviceSettings.Current.DpiControlEnabled&&(permitted==null||permitted());});
                // A DPI result that is unknown or refused is a device-side outcome, never a device-pack failure.
                return Receive(child,request,currentGeneration,null,write,clock,expectedProvider:expectedProvider,valueMode:isValueMode,stageIndex:stageIndex);
            }catch(OperationCanceledException){
                // Withdrawn before the request was written: nothing reached the device.
                return DpiFailure(write,DeviceSettings.Current.DpiControlEnabled?"dpi_request_cancelled":"DPI 控制已在设置中关闭。",false);
            }catch(Exception){Stop();return DpiFailure(write,attempted?"DPI操作结果未确认，请先同步；未自动重试。":"DPI控制暂不可用，请先同步。",attempted);}
        }}
        // One leased change with read-back. Never retried: an unconfirmed outcome removes the lease and
        // the next write needs a fresh poll.
        internal WirelessSnapshot SetControl(string deviceId,string targetToken,string op,object value,int? expectedLiveValue=null,Func<bool> permitted=null){
            int submittedGeneration;lock(lifecycle)submittedGeneration=generation;
            lock(query){
            object clean;bool knownValue=WirelessControls.NormalizeValue(value,out clean);
            var write=new WirelessControlResult {DeviceId=deviceId,TargetToken=targetToken,Op=op,RequestedValue=clean};bool attempted=false;
            if(!DeviceSettings.Current.DpiControlEnabled)return ControlFailure(write,"device_control_disabled",false);
            if(!knownValue||!IsValidDeviceId(deviceId)||!WirelessDpi.ValidToken(targetToken))return ControlFailure(write,"invalid_request",false);
            if(!WirelessControls.KnownOp(op))return ControlFailure(write,"control_unknown_op",false);
            if(IsPollingPaused(deviceId,null,DateTime.UtcNow))return ControlFailure(write,"device_paused",false);
            try {
                Process child;int currentGeneration;ControlLease lease;
                lock(lifecycle){
                    child=process;currentGeneration=generation;DateTime now=DateTime.UtcNow;
                    if(disposed||quarantined||child==null||child.HasExited||generation!=submittedGeneration||!controlLeases.TryGetValue(deviceId,out lease)||lease.Generation!=submittedGeneration||lease.Token!=targetToken||(now-lease.Checked).TotalSeconds>WirelessControls.LeaseSeconds||lease.Checked>now.AddSeconds(5))return ControlFailure(write,"stale_target",false);
                    if(expectedLiveValue.HasValue&&!Object.Equals(lease.Controls.LiveValue(op),expectedLiveValue.Value))
                        return ControlFailure(write,"control_current_changed",false);
                    string problem=lease.Controls.RequestError(op,clean);
                    if(problem!=null)return ControlFailure(write,problem,false);
                    controlLeases.Remove(deviceId);
                }
                long request=Interlocked.Increment(ref sequence);
                string valueJson=clean==null?"null":clean is int?((int)clean).ToString(System.Globalization.CultureInfo.InvariantCulture):"\""+(string)clean+"\"";
                attempted=true;
                var clock=Send(child,"{\"command\":\"set_control\",\"requestId\":"+request+",\"generation\":"+currentGeneration+",\"deviceId\":\""+deviceId+"\",\"targetToken\":\""+targetToken+"\",\"op\":\""+op+"\",\"value\":"+valueJson+(expectedLiveValue.HasValue?",\"expectedLiveValue\":"+expectedLiveValue.Value:"")+"}",permitted:delegate{return DeviceSettings.Current.DpiControlEnabled&&(permitted==null||permitted());});
                return Receive(child,request,currentGeneration,null,null,clock,expectedProvider:lease.Provider,control:write);
            }catch(OperationCanceledException){return ControlFailure(write,DeviceSettings.Current.DpiControlEnabled?"stale_target":"device_control_disabled",false);
            }catch(Exception ex){SafeDiagnostic.Transition("device_control","write:"+ex.GetType().Name);Stop();return ControlFailure(write,attempted?"outcome_unknown":"control_error",attempted);}
        }}
        WirelessSnapshot ControlFailure(WirelessControlResult write,string code,bool unknown){
            if(unknown&&IsValidDeviceId(write.DeviceId))lock(lifecycle){controlLockouts[write.DeviceId]=DateTime.UtcNow;controlLeases.Remove(write.DeviceId);}
            return new WirelessSnapshot {Schema=2,Complete=true,Error=code,ControlResult=new WirelessControlResult {DeviceId=write.DeviceId,TargetToken=write.TargetToken,Op=write.Op,RequestedValue=write.RequestedValue,Success=false,OutcomeUnknown=unknown,Error=code,CheckedAtUtc=DateTime.UtcNow.ToString("o")}};
        }
        // Null when the reply proves the requested change; otherwise the change stays unconfirmed.
        static string ControlReplyProblem(WirelessControlResult write,WirelessSnapshot snapshot,string expectedProvider){
            var result=snapshot.ControlResult;
            if(result==null||!result.Matches(write))return "control_target_changed";
            if(!result.Success)return null;
            DateTime checkedTime;
            if(result.OutcomeUnknown||!String.IsNullOrEmpty(result.Error)||!WirelessControls.Confirms(write.RequestedValue,result.ConfirmedValue)||!TryParseUtcTimestamp(result.CheckedAtUtc,out checkedTime)||!FreshDpiTime(checkedTime))return "outcome_unknown";
            var device=Array.Find(snapshot.Devices,delegate(WirelessDevice value){return value.Id==write.DeviceId;});
            if(device==null||device.Provider!=expectedProvider||device.Controls==null)return "outcome_unknown";
            object live=device.Controls.LiveValue(write.Op);
            return live!=null&&!live.Equals(result.ConfirmedValue)?"control_readback_mismatch":null;
        }
        void ApplyControlLockouts(WirelessSnapshot snapshot){lock(lifecycle){
            if(controlLockouts.Count==0)return;
            foreach(var device in snapshot.Devices??new WirelessDevice[0]){
                DateTime since;if(device==null||device.Controls==null||!controlLockouts.TryGetValue(device.Id,out since))continue;
                if(device.Controls.CheckedTime>since&&snapshot.ControlResult==null)controlLockouts.Remove(device.Id);
                else device.Controls.DisableWrites();
            }
        }}
        static WirelessSnapshot Unfinished(string readError,WirelessDpiResult write,string dpiError){return write==null?new WirelessSnapshot {Error=readError}:DpiFailure(write,dpiError,true);}
        internal static bool MatchesDpiReadback(WirelessDpi dpi,int? confirmed,bool valueMode,int? stageIndex){
            if(dpi==null||!confirmed.HasValue)return false;
            // Shortcut values are not device slots, so an edit made from one is proven by the sensor value alone.
            if(!stageIndex.HasValue||valueMode&&dpi.StageSource=="quick")return dpi.Current==confirmed;
            int index=stageIndex.Value;
            return index>=0&&dpi.Stages!=null&&index<dpi.Stages.Length&&dpi.Stages[index]==confirmed
                &&(valueMode||dpi.Current==confirmed&&dpi.ActiveStageIndex==index);
        }
        WirelessSnapshot Receive(Process child,long request,int currentGeneration,Action<WirelessSnapshot> progress,WirelessDpiResult write,Stopwatch clock,int timeoutMilliseconds=0,CancellationToken token=default(CancellationToken),string expectedProvider=null,bool valueMode=false,int? stageIndex=null,WirelessControlResult control=null){
            int budget=timeoutMilliseconds>0?timeoutMilliseconds:queryBudget;
            ProcessStdoutPump pump;lock(lifecycle)pump=process==child?stdoutPump:null;
            if(pump==null){Stop();return control!=null?ControlFailure(control,"outcome_unknown",true):Unfinished("读取组件已重置，请重新同步。",write,"读取组件已重置，DPI结果未确认。");}
            for(int frames=0;frames<128;frames++){
                StdoutFrame frame;
                if(clock.ElapsedMilliseconds>=budget||!pump.TryTake(Math.Max(1,budget-(int)clock.ElapsedMilliseconds),token,out frame)||clock.ElapsedMilliseconds>=budget){Stop();return control!=null?ControlFailure(control,"outcome_unknown",true):Unfinished("设备读取超时，保留最近数据。",write,"DPI响应超时，结果未确认；未自动重试。");}
                if(frame!=null&&(frame.Error!=null||frame.Eof))lock(lifecycle)if(process==child)exitedGeneration=currentGeneration;
                if(frame!=null&&frame.Error!=null){Stop();throw frame.Error;}
                var snapshot=Parse(frame==null||frame.Eof?null:frame.Line);
                if(control!=null&&(!String.IsNullOrEmpty(snapshot.Error)||snapshot.Schema==1)){Stop();return ControlFailure(control,"outcome_unknown",true);}
                if(!String.IsNullOrEmpty(snapshot.Error)){Stop();return write==null?snapshot:DpiFailure(write,"DPI返回结果无效，结果未确认。",true);}
                if(snapshot.Schema==1){if(write!=null){Stop();return DpiFailure(write,"DPI返回结果不能核对，结果未确认。",true);}snapshot.Complete=true;RememberDpi(snapshot,child,currentGeneration);return snapshot;}
                if(snapshot.RequestId!=request||snapshot.Generation!=currentGeneration)continue;
                lock(lifecycle)if(disposed||process!=child||generation!=currentGeneration)return control!=null?ControlFailure(control,"outcome_unknown",true):Unfinished("读取组件已重置，请重新同步。",write,"读取组件已重置，DPI结果未确认。");
                RememberPhysicalIds(snapshot);
                if(snapshot.Complete&&control!=null){
                    string problem=ControlReplyProblem(control,snapshot,expectedProvider);
                    if(problem!=null){Stop();return ControlFailure(control,problem,true);}
                    if(snapshot.ControlResult.OutcomeUnknown)lock(lifecycle)controlLockouts[control.DeviceId]=DateTime.UtcNow;
                }
                ApplyControlLockouts(snapshot);
                if(snapshot.Complete){
                    if(write!=null){
                        var result=snapshot.DpiResult;
                        if(result==null||result.DeviceId!=write.DeviceId||result.TargetToken!=write.TargetToken||result.RequestedDpi!=write.RequestedDpi){Stop();return DpiFailure(write,"DPI返回目标不一致，结果未确认。",true);}
                        if(result.Success){
                            var device=Array.Find(snapshot.Devices,delegate(WirelessDevice value){return value.Id==write.DeviceId;});
                            DateTime checkedTime;
                            bool resultFresh=TryParseUtcTimestamp(result.CheckedAtUtc,out checkedTime)&&FreshDpiTime(checkedTime);
                            bool stepAdjusted=valueMode&&result.Error=="dpi_step_adjusted"&&result.ConfirmedDpi.HasValue&&WirelessDpi.ValidValue(result.ConfirmedDpi.Value);
                            bool confirmedMatches=stepAdjusted||(String.IsNullOrEmpty(result.Error)&&result.ConfirmedDpi==write.RequestedDpi);
                            bool valueConfirmedOnDevice=MatchesDpiReadback(device==null?null:device.Dpi,result.ConfirmedDpi,valueMode,stageIndex);
                            bool deviceDpiOk=device!=null&&device.Provider==expectedProvider&&device.Kind=="mouse"&&device.Dpi!=null&&valueConfirmedOnDevice&&(valueMode?(WirelessDpi.ValidToken(device.Dpi.TargetToken)&&device.Dpi.CanWrite(device,device.Dpi.TargetToken)):(device.Dpi.TargetToken==write.TargetToken&&device.Dpi.CanWrite(device,write.TargetToken)&&device.Dpi.HasStage(write.RequestedDpi)));
                            if(result.OutcomeUnknown||!resultFresh||!confirmedMatches||!deviceDpiOk){Stop();return DpiFailure(write,"DPI重新读取未能确认目标值。",true);}
                        }else foreach(var device in snapshot.Devices)if(device.Id==write.DeviceId){
                            if(result.Error=="dpi_device_readonly"&&device.Dpi!=null)device.Dpi.CanEditValue=false;
                            else if(result.Error!="dpi_out_of_range")DisableDpi(device.Dpi);
                        }
                    }
                    RememberDpi(snapshot,child,currentGeneration);return snapshot;
                }
                if(write==null&&progress!=null)progress(snapshot);
                if(clock.ElapsedMilliseconds>=budget)break;
            }
            Stop();return control!=null?ControlFailure(control,"outcome_unknown",true):Unfinished("设备读取未能在预算内完成。",write,"DPI操作未能在预算内确认；未自动重试。");
        }
        void RememberDpi(WirelessSnapshot snapshot,Process child,int currentGeneration){lock(lifecycle){
            dpiLeases.Clear();controlLeases.Clear();if(disposed||process!=child||generation!=currentGeneration||snapshot.Schema!=2)return;
            if(SnapshotAdvertisesHotplugSync(snapshot))hotplugSyncSupported=true;
            foreach(var device in snapshot.Devices??new WirelessDevice[0])if(device.Dpi!=null&&device.Dpi.CanWrite(device,device.Dpi.TargetToken))dpiLeases[device.Id]=new DpiLease {Token=device.Dpi.TargetToken,Provider=device.Provider,Current=device.Dpi.Current.Value,CanEditValue=device.Dpi.CanEditValue,MinDpi=device.Dpi.EffectiveMinDpi,MaxDpi=device.Dpi.EffectiveMaxDpi,StepDpi=device.Dpi.EffectiveStepDpi,Stages=(int[])device.Dpi.Stages.Clone(),Checked=device.Dpi.CheckedTime,Generation=currentGeneration};
            RememberControls(snapshot,currentGeneration);
        }}
        void RememberControls(WirelessSnapshot snapshot,int currentGeneration){
            foreach(var device in snapshot.Devices??new WirelessDevice[0]){
                var controls=device.Controls;
                if(controls!=null&&!controlLockouts.ContainsKey(device.Id)&&controls.HasLease(device,controls.TargetToken))controlLeases[device.Id]=new ControlLease {Token=controls.TargetToken,Provider=device.Provider,Kind=device.Kind,Controls=controls.Clone(),Checked=controls.CheckedTime,Generation=currentGeneration};
            }
        }
        static WirelessSnapshot DpiFailure(WirelessDpiResult write,string message,bool unknown){return new WirelessSnapshot {Schema=2,Complete=true,Error=message,DpiResult=new WirelessDpiResult {DeviceId=write.DeviceId,TargetToken=write.TargetToken,RequestedDpi=write.RequestedDpi,Success=false,OutcomeUnknown=unknown,Error=message,CheckedAtUtc=DateTime.UtcNow.ToString("o")}};}
        static bool FreshDpiTime(DateTime time){var now=DateTime.UtcNow;return time!=DateTime.MinValue&&time<=now.AddSeconds(5)&&(now-time).TotalSeconds<=90;}
        internal static void DisableDpi(WirelessDpi dpi){if(dpi!=null){dpi.CanSet=false;dpi.CanEditValue=false;dpi.TargetToken=null;}}
        internal static WirelessSnapshot Parse(string json) {
            if(String.IsNullOrEmpty(json)||json.Length>524288)return new WirelessSnapshot {Error="无效的设备读取结果。"};
            const string InvalidParseError="设备读取结果格式无效。";
            WirelessSnapshot snapshot;
            try {using(var stream=new MemoryStream(Encoding.UTF8.GetBytes(json)))snapshot=(WirelessSnapshot)new DataContractJsonSerializer(typeof(WirelessSnapshot),new DataContractJsonSerializerSettings {MaxItemsInObjectGraph=32768}).ReadObject(stream);}
            catch(SerializationException){return new WirelessSnapshot {Error=InvalidParseError};}
            catch(System.Xml.XmlException){return new WirelessSnapshot {Error=InvalidParseError};}
            catch(InvalidDataException){return new WirelessSnapshot {Error=InvalidParseError};}
            catch(FormatException){return new WirelessSnapshot {Error=InvalidParseError};}
            catch(ArgumentException){return new WirelessSnapshot {Error=InvalidParseError};}
            if(snapshot==null||(snapshot.Schema!=1&&snapshot.Schema!=2)||!String.IsNullOrEmpty(snapshot.Error))return new WirelessSnapshot {Error="设备读取尚未完成。"};
            var devices=new List<WirelessDevice>();var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var value in snapshot.Devices??new WirelessDevice[0]) {
                if(devices.Count>=64)break;
                if(value==null||!IsValidDeviceId(value.Id)||!seen.Add(value.Id))continue;
                if(!IsValidDeviceId(value.LegacyId))value.LegacyId=null;
                if(!IsValidDeviceId(value.PhysicalId))value.PhysicalId=null;
                value.Name=Clean(value.Name,80,"无线设备");value.Provider=Clean(value.Provider,48,"");value.Transport=Clean(value.Transport,32,"");
                value.ModelSource=IsAllowedModelSource(value.ModelSource)?value.ModelSource:null;
                value.BindPack(snapshot.DevicePack);
                if(!value.VendorId.HasValue||!value.ProductId.HasValue||!UnadaptedDevice.Word(value.VendorId.Value)||!UnadaptedDevice.Word(value.ProductId.Value)){value.VendorId=null;value.ProductId=null;}
                if(value.Kind!="mouse"&&value.Kind!="headset"&&value.Kind!="keyboard"&&value.Kind!="gamepad"&&value.Kind!="earbuds"&&value.Kind!="phone")value.Kind="device";
                if(value.Buds!=null){value.Buds.Sanitize();if(!value.Buds.HasAnyReading)value.Buds=null;}
                if(value.Percent<0||value.Percent>100)value.Percent=null;
                DateTime time=value.ConfirmedTime;
                double freshWindow=AtkBatteryTray.UiState.FreshWindowSeconds();
                if(time==DateTime.MinValue||time>DateTime.UtcNow.AddSeconds(5)){value.Percent=null;value.Fresh=false;value.ConfirmedAtUtc=null;}
                if(!value.Online||!value.Percent.HasValue||(DateTime.UtcNow-time).TotalSeconds>freshWindow||value.SourceQuality=="system_property"||value.SourceQuality=="cached")value.Fresh=false;
                if(!value.Fresh){value.Charging=null;value.ChargingTwinId=null;value.ChargingSource=null;}
                else {
                    if(!IsValidDeviceId(value.ChargingTwinId))value.ChargingTwinId=null;
                    if(value.ChargingSource!="wired_twin"&&value.ChargingSource!="wired"&&value.ChargingSource!="wireless")value.ChargingSource=null;
                }
                value.SourceQuality=Clean(value.SourceQuality,24,snapshot.Schema==1?"legacy":"unknown");value.MeasurementState=Clean(value.MeasurementState,16,"unknown");value.RefreshScope=value.RefreshScope=="device"?"device":"provider";
                value.ConnectionState=Clean(value.ConnectionState,24,snapshot.Schema==1&&value.Online?"connected":"unconfirmed");value.VerificationLevel=Clean(value.VerificationLevel,1,"C");value.VerificationLabel=Clean(value.VerificationLabel,64,"协议已接入，待型号实测");
                if(value.Dpi!=null){
                    var dpi=value.Dpi;bool validStages=dpi.Stages!=null&&dpi.Stages.Length>0&&dpi.Stages.Length<=8;var stages=new List<int>();
                    foreach(int stage in dpi.Stages??new int[0]){if(!WirelessDpi.ValidValue(stage)||(!dpi.CanEditValue&&stages.Contains(stage))){validStages=false;continue;}if(stages.Count<8)stages.Add(stage);}
                    dpi.Stages=stages.ToArray();if(dpi.Current.HasValue&&!WirelessDpi.ValidValue(dpi.Current.Value))dpi.Current=null;
                    if(dpi.ActiveStageIndex.HasValue&&(dpi.ActiveStageIndex.Value<0||dpi.ActiveStageIndex.Value>=dpi.Stages.Length))dpi.ActiveStageIndex=null;
                    dpi.Error=Clean(dpi.Error,160,"");if(dpi.StageSource!="onboard"&&dpi.StageSource!="quick")dpi.StageSource=null;
                    if(snapshot.Schema!=2||value.Kind!="mouse"||!value.AllowsOperation("set_dpi"))dpi.Supported=false;
                    if(value.ModelSource=="pack")dpi.CanEditValue=false;
                    dpi.CanSet=dpi.CanSet&&snapshot.RequestId>0&&snapshot.Generation>0&&validStages&&dpi.CanWrite(value,dpi.TargetToken);
                    bool validRangeMeta=(!dpi.MinDpi.HasValue||!dpi.MaxDpi.HasValue||dpi.MinDpi.Value<=dpi.MaxDpi.Value)&&(!dpi.StepDpi.HasValue||dpi.StepDpi.Value>0);
                    dpi.CanEditValue=dpi.CanEditValue&&dpi.CanSet&&validRangeMeta;
                    if(!dpi.CanSet)DisableDpi(dpi);
                }
                if(value.Controls!=null){
                    if(snapshot.Schema!=2||!value.AllowsControls||!value.Controls.Supported)value.Controls=null;
                    else value.Controls.Sanitize(value,snapshot.RequestId>0&&snapshot.Generation>0);
                }
                devices.Add(value);
            }
            var errors=new List<string>();foreach(var error in snapshot.Errors??new string[0])if(errors.Count<32)errors.Add(Clean(error,96,"read_failed"));snapshot.Errors=errors.ToArray();
            if(snapshot.Suppressed!=null){
                var suppressed=new List<SuppressedDevice>();
                foreach(var item in snapshot.Suppressed){
                    if(suppressed.Count>=16)break;if(item==null)continue;
                    item.Name=FeedbackReport.CleanField(item.Name);
                    if(item.Kind!="mouse"&&item.Kind!="keyboard"&&item.Kind!="headset"&&item.Kind!="gamepad"&&item.Kind!="earbuds"&&item.Kind!="phone")item.Kind="device";
                    suppressed.Add(item);
                }
                snapshot.Suppressed=suppressed.ToArray();
            }
            if(snapshot.Unadapted!=null){
                var unadapted=new List<UnadaptedDevice>();
                foreach(var item in snapshot.Unadapted){
                    if(unadapted.Count>=16)break;
                    if(item==null||!UnadaptedDevice.Word(item.VendorId)||!UnadaptedDevice.Word(item.ProductId))continue;
                    item.Product=UnadaptedDevice.CleanProduct(item.Product);
                    var collections=new List<UnadaptedCollection>();
                    foreach(var collection in item.Collections??new UnadaptedCollection[0])if(collection!=null&&UnadaptedDevice.Word(collection.UsagePage)&&UnadaptedDevice.Word(collection.Usage)&&collections.Count<8)collections.Add(collection);
                    item.Collections=collections.ToArray();unadapted.Add(item);
                }
                snapshot.Unadapted=unadapted.ToArray();
            }
            var health=new List<ReaderHealth>();foreach(var item in snapshot.Health??new ReaderHealth[0])if(item!=null&&health.Count<160){if(!IsValidDeviceId(item.PhysicalId))item.PhysicalId=null;item.Provider=Clean(item.Provider,48,"unknown");item.State=Clean(item.State,24,"unknown");item.Reason=Regex.IsMatch(item.Reason??"",@"\A[a-z0-9_]{1,48}\z")?item.Reason:null;item.ErrorCode=Clean(item.ErrorCode,48,"");item.Scope=item.Scope=="device"?"device":"provider";item.DeviceCount=Math.Max(0,Math.Min(64,item.DeviceCount));health.Add(item);}snapshot.Health=health.ToArray();
            if(snapshot.DpiResult!=null){
                var result=snapshot.DpiResult;result.Error=Clean(result.Error,160,"");
                if(!IsValidDeviceId(result.DeviceId))result.DeviceId=null;
                if(!WirelessDpi.ValidToken(result.TargetToken))result.TargetToken=null;
                if(result.ConfirmedDpi.HasValue&&!WirelessDpi.ValidValue(result.ConfirmedDpi.Value))result.ConfirmedDpi=null;
                bool stepAdjustedOk=result.Success&&!result.OutcomeUnknown&&result.Error=="dpi_step_adjusted"&&result.ConfirmedDpi.HasValue;
                if(result.DeviceId==null||result.TargetToken==null||!WirelessDpi.ValidValue(result.RequestedDpi)||(result.Success&&!stepAdjustedOk&&(result.OutcomeUnknown||!String.IsNullOrEmpty(result.Error)||result.ConfirmedDpi!=result.RequestedDpi))){result.Success=false;result.OutcomeUnknown=true;result.Error="DPI操作返回内容未通过核对。";}
            }
            if(snapshot.ControlResult!=null)snapshot.ControlResult.Sanitize();
            if(snapshot.Complete){
                string memorySlice=FamilyMemoryJson.ExtractTopLevelField(json,"familyMemory");
                if(memorySlice!=null){
                    try{snapshot.FamilyMemoryJson=FamilyMemoryJson.SerializeMemoryMap(FamilyMemoryJson.ParseMemoryMapJson(memorySlice));}
                    catch(InvalidDataException){snapshot.FamilyMemoryJson=null;}
                }
            }else snapshot.FamilyMemoryJson=null;
            snapshot.Devices=devices.ToArray();return snapshot;
        }
        static bool IsAllowedModelSource(string source){return source=="pack"||source!=null&&Regex.IsMatch(source,@"\Afamily:[a-z0-9_-]{1,48}\z");}
        static string Clean(string value,int max,string fallback){string clean=FeedbackReport.AppendBoundedClean(value,max,false);return clean.Length==0?fallback:clean;}
        internal void Reset(){lock(lifecycle){externalResetEpoch++;failedPackGeneration=generation;Stop();}}
        static bool TryTerminate(Process value){
            try{if(value.HasExited)return true;value.Kill();return value.WaitForExit(2000)||value.HasExited;}
            catch(InvalidOperationException){try{return value.HasExited;}catch(InvalidOperationException){return false;}catch(System.ComponentModel.Win32Exception){return false;}}
            catch(System.ComponentModel.Win32Exception){try{return value.HasExited;}catch(InvalidOperationException){return false;}catch(System.ComponentModel.Win32Exception){return false;}}
        }
        bool Stop() {lock(lifecycle){
            dpiLeases.Clear();controlLeases.Clear();
            hotplugSyncSupported=false;
            var pump=stdoutPump;stdoutPump=null;
            // Terminate before disposing any stream that could flush a full pipe.
            if(job!=IntPtr.Zero){CloseHandle(job);job=IntPtr.Zero;}
            if(process!=null){bool confirmed=false;try{confirmed=terminate(process);}catch(InvalidOperationException ex){SafeDiagnostic.Transition("generic_battery","terminate:"+ex.GetType().Name);}catch(System.ComponentModel.Win32Exception ex){SafeDiagnostic.Transition("generic_battery","terminate:"+ex.GetType().Name);}
                if(!confirmed){if(pump!=null)pump.Dispose();quarantined=true;return false;}
                try{process.StandardInput.BaseStream.Close();}catch(Exception ex){SafeDiagnostic.Transition("generic_battery","stdin_close:"+ex.GetType().Name);}
                process.Dispose();process=null;}
            if(pump!=null)pump.Dispose();
            quarantined=false;return true;
        }}
        public void Dispose(){lock(lifecycle){disposed=true;Stop();}}
    }
}
