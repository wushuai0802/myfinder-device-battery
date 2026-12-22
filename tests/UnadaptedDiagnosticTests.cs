using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// In-memory snapshots and fake native readers only; no HID or settings writes.
static class UnadaptedDiagnosticTests {
    static int checks;
    static void Check(bool value,string message){if(!value)throw new Exception("FAIL: "+message);checks++;}
    static void Apply(TrayContext owner,string json){
        var snapshot=GenericBatteryWorker.Parse(json);
        Check(snapshot.Error==null,"diagnostic snapshot parses");
        typeof(TrayContext).GetMethod("ApplyWireless",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(owner,new object[]{snapshot,false});
    }
    [STAThread] static int Main(string[] args){
        TrayContext owner=null;
        try {
            DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false});
            owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("Unexpected DPI write");});
            const string old="{\"schema\":2,\"complete\":true,\"devices\":[]}";
            Check(GenericBatteryWorker.Parse(old).Error==null,"old snapshot without unadapted is accepted");
            Check(GenericBatteryWorker.Parse("{\"schema\":1,\"devices\":[]}").Error==null,"schema 1 still parses");
            const string frame="{\"schema\":2,\"complete\":true,\"devices\":[],\"unadapted\":[{\"vendorId\":14139,\"productId\":4618,\"product\":\"ATK A9 Air\",\"collections\":[{\"usagePage\":65282,\"usage\":2},{\"usagePage\":65284,\"usage\":2}]}]}";
            Apply(owner,frame);
            string summary=owner.DiagnosticSummary();
            Check(summary.Contains("未取得电量的设备（可能未适配，也可能正在休眠）"),"summary explains missing battery without claiming incompatibility");
            Check(summary.Contains("373B:120A \"ATK A9 Air\" FF02:0002 FF04:0002"),"fixed model and collection IDs survive sanitizing");
            string status=owner.BuildStatusJson();
            Check(!status.Contains("unadapted")&&!status.Contains("373B:120A")&&!status.Contains("ATK A9 Air"),"status.json excludes the diagnostic list");
            Apply(owner,old);
            Check(owner.DiagnosticSummary().Contains("373B:120A"),"omitted optional field preserves the previous list");
            string path="C:\\private\\mouse",serial="SN=PRIVATE-SERIAL",pnp=@"HID\VID_373B&PID_120A\PRIVATE-PNP";
            string hostile=frame.Replace("ATK A9 Air","ATK "+(path+" "+serial+" "+pnp).Replace("\\","\\\\"));
            Apply(owner,hostile);
            summary=owner.DiagnosticSummary();
            Check(summary.Contains("373B:120A"),"trusted model IDs remain in the hostile-name fixture");
            Check(!summary.Contains("private")&&!summary.Contains("PRIVATE-SERIAL")&&!summary.Contains("PRIVATE-PNP"),"product paths and labelled serials are removed");
            Check(SafeDiagnostic.Clean(@"C:\private\mouse AA:BB:CC:DD:EE:FF")=="[path] [device]","existing path and device-ID sanitizer is unchanged");
            Apply(owner,frame.Replace("14139","-1"));
            Check(!owner.DiagnosticSummary().Contains("373B:120A"),"out-of-range model IDs are rejected");
            Apply(owner,"{\"schema\":2,\"devices\":[],\"unadapted\":[]}");
            Check(!owner.DiagnosticSummary().Contains("373B:120A"),"explicit empty list clears previous diagnostics");
            using(var cc=new ControlCenterForm(owner,ControlCenterPage.Diagnostics,null,null)){
                var texts=new System.Text.StringBuilder();
                Action<Control> walk=null;
                walk=delegate(Control c){if(c==null)return;if(!String.IsNullOrEmpty(c.Text))texts.AppendLine(c.Text);for(int i=0;i<c.Controls.Count;i++)walk(c.Controls[i]);};
                walk(cc);
                string all=texts.ToString();
                Check(all.Contains("AGPL-3.0-only"),"Control Center diagnostics page names the license");
                Check(all.Contains("无担保"),"Control Center diagnostics page displays no warranty");
                Check(all.Contains("myfinder-device-battery"),"Control Center diagnostics page exposes the source repository");
                Check(cc.Controls.Find("CopyDiagnosticsButton",true).Length==1||all.Contains("复制诊断摘要"),"Control Center diagnostics page exposes copy diagnostics action");
            }
            DevicePackStoreGuards(args.Length>0?Path.GetFullPath(args[0]):Path.GetTempPath());
            CompatibilityCatalogGuards(args.Length>0?Path.GetFullPath(args[0]):Path.GetTempPath());
            DiagnosticsPageSaveFailureAndDelegateGuards();
            Console.WriteLine("PASS "+checks+" unadapted diagnostics/license checks; fake devices only");return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally{if(owner!=null)owner.ExitThread();}
    }
    static string Base64Url(byte[] data){
        return Convert.ToBase64String(data).TrimEnd('=').Replace('+','-').Replace('/','_');
    }
    static void InvokeControlClick(Control control){
        typeof(Control).GetMethod("OnClick",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(control,new object[]{EventArgs.Empty});
    }
    static string ReadNoticeText(ControlCenterForm form){
        var lbl=(Label)typeof(ControlCenterForm).GetField("noticeLabel",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(form);
        return lbl!=null?lbl.Text:"";
    }
    static void DiagnosticsPageSaveFailureAndDelegateGuards(){
        var origPub=SupporterBadgeVerifier.PublicKeyOverride;
        var origPref=DeviceSettings.Current.Clone();
        TrayContext failOwner=null;
        try {
            using(var rsa=new System.Security.Cryptography.RSACryptoServiceProvider(2048)) {
                rsa.PersistKeyInCsp=false;
                SupporterBadgeVerifier.PublicKeyOverride=rsa.ToXmlString(false);
                byte[] payload=System.Text.Encoding.UTF8.GetBytes("{\"v\":1,\"app\":\"myfinder-device-battery\",\"nick\":\"测试支持者\",\"badge\":\"star\",\"tier\":\"supporter\",\"issued\":\"2026-12-13\",\"key_id\":\"primary\"}");
                byte[] sig=rsa.SignData(payload,System.Security.Cryptography.CryptoConfig.MapNameToOID("SHA256"));
                string token=SupporterBadgeVerifier.TokenPrefix+Base64Url(payload)+"."+Base64Url(sig);

                var pref=new AudioBindings {RememberReadings=false,SupporterToken=token,HideSupporterBadge=false};
                DeviceSettings.UseTransientConfiguration(pref);
                failOwner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("Unexpected DPI write");});
                typeof(TrayContext).GetField("saveConfiguration",BindingFlags.Instance|BindingFlags.NonPublic)
                    .SetValue(failOwner,(Action<AudioBindings>)delegate{throw new IOException("disk readonly");});

                // 1. Null copyText fallback does not throw NullReferenceException
                using(var ccNull=new ControlCenterForm(failOwner,ControlCenterPage.Diagnostics,null,null)) {
                    var copyBtn=ccNull.Controls.Find("CopyDiagnosticsButton",true)[0];
                    InvokeControlClick(copyBtn);
                    Check(ReadNoticeText(ccNull).Contains("已复制诊断摘要"),"null copyText falls back to SafeCopyToClipboard without NRE");
                }

                // 2. Throwing copyText/openLink delegates surface graceful notices instead of crashing
                using(var ccErr=new ControlCenterForm(failOwner,ControlCenterPage.Diagnostics,
                    delegate{throw new System.Runtime.InteropServices.ExternalException("clipboard busy");},
                    delegate{throw new System.ComponentModel.Win32Exception("no browser");})) {
                    ccErr.Opacity=0;ccErr.ShowInTaskbar=false;ccErr.Show();Application.DoEvents();
                    InvokeControlClick(ccErr.Controls.Find("CopyDiagnosticsButton",true)[0]);
                    Check(ReadNoticeText(ccErr).Contains("复制失败"),"copyText exception is caught and surfaced via notice");
                    InvokeControlClick(ccErr.Controls.Find("DiagnosticsCompatButton",true)[0]);
                    Check(ReadNoticeText(ccErr).Contains("无法打开链接"),"compat openLink exception is caught and surfaced via notice");
                    InvokeControlClick(ccErr.Controls.Find("DiagnosticsSourceButton",true)[0]);
                    Check(ReadNoticeText(ccErr).Contains("无法打开链接"),"source openLink exception is caught and surfaced via notice");

                    // 3. Save failure reverts ShowSupporterBadgeToggle and never overwrites error notice for style/clear buttons
                    var toggle=(ControlCenterToggle)ccErr.Controls.Find("ShowSupporterBadgeToggle",true)[0];
                    Check(toggle.Checked,"ShowSupporterBadgeToggle starts checked");
                    InvokeControlClick(toggle);
                    Application.DoEvents();
                    var rebuiltToggle=(ControlCenterToggle)ccErr.Controls.Find("ShowSupporterBadgeToggle",true)[0];
                    Check(rebuiltToggle.Checked,"ShowSupporterBadgeToggle reverts to checked after save failure");
                    Check(ReadNoticeText(ccErr).Contains("设置未保存"),"ShowSupporterBadgeToggle failure preserves save-error notice");

                    string targetStyle=SupporterBadgeVerifier.AllStyles[SupporterBadgeVerifier.AllStyles.Length-1];
                    InvokeControlClick(ccErr.Controls.Find("SupporterStyle_"+targetStyle,true)[0]);
                    Application.DoEvents();
                    Check(ReadNoticeText(ccErr).Contains("设置未保存")&&!ReadNoticeText(ccErr).Contains("已切换支持者勋章样式"),
                        "style button failure does not overwrite save-error notice with success text");

                    ccErr.ConfirmationOverride=delegate{return true;};
                    InvokeControlClick(ccErr.Controls.Find("ClearSupporterTokenButton",true)[0]);
                    Application.DoEvents();
                    Check(ReadNoticeText(ccErr).Contains("设置未保存")&&!ReadNoticeText(ccErr).Contains("已清除支持者感谢码")&&!ReadNoticeText(ccErr).Contains("已清除本机支持者记录"),
                        "clear supporter token failure does not overwrite save-error notice");
                    Check(ccErr.Controls.Find("ClearSupporterTokenButton",true).Length==1,"supporter controls remain intact after failed clear");

                    ccErr.Close();
                }
            }
        } finally {
            SupporterBadgeVerifier.PublicKeyOverride=origPub;
            DeviceSettings.UseTransientConfiguration(origPref);
            if(failOwner!=null)failOwner.ExitThread();
        }
    }
    sealed class BlockingTransport:IUpdateTransport {
        internal readonly System.Threading.ManualResetEventSlim Entered=new System.Threading.ManualResetEventSlim(false);
        internal readonly System.Threading.ManualResetEventSlim Release=new System.Threading.ManualResetEventSlim(false);
        internal int Calls;
        public UpdateResponse Get(Uri uri,System.Threading.CancellationToken token){
            System.Threading.Interlocked.Increment(ref Calls);
            Entered.Set();
            Release.Wait(5000);
            return new UpdateResponse(404,new MemoryStream(),0,null,null);
        }
    }
    static void DevicePackStoreGuards(string root){
        // 1. NormalizeUtc keeps Unspecified wall timestamps as UTC without local timezone offset shift.
        var unspec=new DateTime(2026,12,11,8,0,0,DateTimeKind.Unspecified);
        var norm=DevicePackManager.NormalizeUtc(unspec);
        Check(norm.Kind==DateTimeKind.Utc&&norm.Hour==8&&norm.Minute==0,"NormalizeUtc treats Unspecified DateTime as UTC without shifting by local offset");

        // 2. Global single-flight contract holds concurrent Check() and releases cleanly on completion.
        string dirA=Path.Combine(root,"dp-a-"+Guid.NewGuid().ToString("N"));
        string dirB=Path.Combine(root,"dp-b-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirA);Directory.CreateDirectory(dirB);
        var tA=new BlockingTransport();
        var tB=new BlockingTransport();
        tB.Release.Set();
        try{
            var start=new DateTime(2026,12,11,0,0,0,DateTimeKind.Utc);
            var mgrA=new DevicePackManager(dirA,tA,delegate{return false;},start);
            var mgrB=new DevicePackManager(dirB,tB,delegate{return false;},start);
            var threadA=new System.Threading.Thread((System.Threading.ThreadStart)delegate{mgrA.Check(false,start.AddMinutes(1),System.Threading.CancellationToken.None);});
            threadA.Start();
            Check(tA.Entered.Wait(3000),"manager A entered Check()");
            mgrB.Check(false,start.AddMinutes(1),System.Threading.CancellationToken.None);
            Check(tB.Calls==0,"global single-flight prevents overlapping Check() while manager A is active");
            tA.Release.Set();
            threadA.Join(5000);
            mgrB.Check(false,start.AddMinutes(1),System.Threading.CancellationToken.None);
            Check(tB.Calls>0,"manager B Check() runs after global single-flight releases");

            // 3. AutomaticCheckDue recovers cleanly on backward clock rollback instead of freezing.
            var dueMethod=typeof(DevicePackManager).GetMethod("AutomaticCheckDue",BindingFlags.Instance|BindingFlags.NonPublic);
            Check(!(bool)dueMethod.Invoke(mgrB,new object[]{start.AddMinutes(2)}),"forward check within 12h cooldown is not yet due");
            Check((bool)dueMethod.Invoke(mgrB,new object[]{start.AddHours(-2)}),"backward clock rollback before LastCheckUtc triggers automatic check instead of stalling");
        }finally{
            tA.Release.Set();
            tA.Entered.Dispose();tA.Release.Dispose();tB.Entered.Dispose();tB.Release.Dispose();
            if(Directory.Exists(dirA))Directory.Delete(dirA,true);
            if(Directory.Exists(dirB))Directory.Delete(dirB,true);
        }
    }
    static void CompatibilityCatalogGuards(string root){
        string dir=Path.Combine(root,"cc-guard-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try{
            string sample=Path.Combine(dir,"sample.json");
            File.WriteAllText(sample,"{\"ok\":true}",new System.Text.UTF8Encoding(false));

            // 1. ReadBoundedBytes handles maxBytes == Int32.MaxValue without signed overflow ArgumentOutOfRangeException
            byte[] maxRead=CompatibilityCatalog.ReadBoundedBytes(sample,Int32.MaxValue);
            Check(maxRead!=null&&maxRead.Length==11,"ReadBoundedBytes handles maxBytes == Int32.MaxValue without signed int overflow");

            // 2. ReadBoundedBytes catches IOException on exclusively locked file and rejects UNC/invalid paths safely
            using(var locked=new FileStream(sample,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){
                Check(CompatibilityCatalog.ReadBoundedBytes(sample,4096)==null,"ReadBoundedBytes returns null cleanly on locked file IOException");
            }
            Check(CompatibilityCatalog.ReadBoundedBytes(@"\\invalid-unc-host\share\compat.json",4096)==null,"ReadBoundedBytes rejects UNC paths");
            Check(CompatibilityCatalog.ReadBoundedBytes("C:\\bad|path.json",4096)==null,"ReadBoundedBytes rejects invalid path characters cleanly");

            // 3. SafeTruncatePreview strips multiple trailing lone high surrogates at boundary
            string multiHigh="AB\uD800\uD800tail";
            Check(CompatibilityCatalog.SafeTruncatePreview(multiHigh,4)=="AB","SafeTruncatePreview trims consecutive lone high surrogates at cut boundary");

            // 4. Search(non-positive maxResults) & FindEntryIdsForVidPid(out-of-range) return empty safely
            Check(CompatibilityCatalog.Search("",0).Count==0&&CompatibilityCatalog.Search("mouse",-5).Count==0,"CompatibilityCatalog.Search handles <= 0 maxResults safely");
            Check(CompatibilityCatalog.FindEntryIdsForVidPid(-1,0x120A).Count==0&&CompatibilityCatalog.FindEntryIdsForVidPid(0x10000,0x120A).Count==0,"FindEntryIdsForVidPid rejects out-of-range VID/PID");
        }finally{
            if(Directory.Exists(dir))Directory.Delete(dir,true);
        }
    }
}
