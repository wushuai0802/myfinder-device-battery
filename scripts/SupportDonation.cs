using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;

namespace AtkBattery {
    [DataContract] internal sealed class SupportDonationConfig {
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="title",EmitDefaultValue=false)] public string Title {get;set;}
        [DataMember(Name="description",EmitDefaultValue=false)] public string Description {get;set;}
        [DataMember(Name="payeeHint",EmitDefaultValue=false)] public string PayeeHint {get;set;}
        [DataMember(Name="wechatLabel",EmitDefaultValue=false)] public string WeChatLabel {get;set;}
        [DataMember(Name="alipayLabel",EmitDefaultValue=false)] public string AlipayLabel {get;set;}
    }

    internal sealed class SupportDonationAssets:IDisposable {
        internal const int MaxConfigBytes=65536;
        internal const int MaxQrImageBytes=2097152;
        internal const string DefaultTitle="自愿支持项目维护";
        internal const string DefaultDescription="本软件完全免费、基于 AGPL-3.0-only 开源且不设任何付费功能限制；如对你有帮助欢迎自愿赞赏，纯属个人致谢，不构成商业服务或定制承诺。";
        internal const string DefaultWeChatLabel="微信赞赏";
        internal const string DefaultAlipayLabel="支付宝赞赏";

        bool disposed;
        internal SupportDonationConfig Config {get;private set;}
        internal Image WeChatQr {get;private set;}
        internal Image AlipayQr {get;private set;}
        internal bool IsConfigured {
            get {
                return !disposed
                    &&Config!=null
                    &&!String.IsNullOrWhiteSpace(Config.PayeeHint)
                    &&(WeChatQr!=null||AlipayQr!=null);
            }
        }

        SupportDonationAssets(SupportDonationConfig config,Image weChatQr,Image alipayQr) {
            Config=NormalizeConfig(config);
            WeChatQr=weChatQr;
            AlipayQr=alipayQr;
        }

        internal static SupportDonationAssets LoadEmbedded(Assembly assembly=null) {
            Assembly target=assembly??typeof(SupportDonationAssets).Assembly;
            SupportDonationConfig config=LoadConfigResource(target);
            Image wechat=LoadImageResource(target,"SupportWeChatQr");
            Image alipay=LoadImageResource(target,"SupportAlipayQr");
            return new SupportDonationAssets(config,wechat,alipay);
        }

        internal static SupportDonationAssets CreateForTests(SupportDonationConfig config,Image weChatQr,Image alipayQr) {
            return new SupportDonationAssets(
                config,
                weChatQr==null?null:new Bitmap(weChatQr),
                alipayQr==null?null:new Bitmap(alipayQr)
            );
        }

        static SupportDonationConfig NormalizeConfig(SupportDonationConfig raw) {
            var cfg=raw??new SupportDonationConfig {Schema=1};
            return new SupportDonationConfig {
                Schema=cfg.Schema==0?1:cfg.Schema,
                Title=String.IsNullOrWhiteSpace(cfg.Title)?DefaultTitle:cfg.Title.Trim(),
                Description=String.IsNullOrWhiteSpace(cfg.Description)?DefaultDescription:cfg.Description.Trim(),
                PayeeHint=String.IsNullOrWhiteSpace(cfg.PayeeHint)?"":cfg.PayeeHint.Trim(),
                WeChatLabel=String.IsNullOrWhiteSpace(cfg.WeChatLabel)?DefaultWeChatLabel:cfg.WeChatLabel.Trim(),
                AlipayLabel=String.IsNullOrWhiteSpace(cfg.AlipayLabel)?DefaultAlipayLabel:cfg.AlipayLabel.Trim()
            };
        }

        static SupportDonationConfig LoadConfigResource(Assembly assembly) {
            try {
                using(Stream stream=assembly.GetManifestResourceStream("SupportConfig")) {
                    if(stream==null)return null;
                    byte[] bytes=ReadBounded(stream,MaxConfigBytes);
                    if(bytes.Length==0)return null;
                    var parsed=UpdateJson.Read<SupportDonationConfig>(bytes);
                    if(parsed==null||parsed.Schema!=1)return null;
                    return parsed;
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("support","config_load_failed:"+ex.GetType().Name);
                return null;
            }
        }

        static Image LoadImageResource(Assembly assembly,string resourceName) {
            try {
                using(Stream stream=assembly.GetManifestResourceStream(resourceName)) {
                    if(stream==null)return null;
                    byte[] bytes=ReadBounded(stream,MaxQrImageBytes);
                    if(bytes.Length==0)return null;
                    using(var memory=new MemoryStream(bytes,false))
                    using(var decoded=Image.FromStream(memory,false,true)) {
                        return new Bitmap(decoded);
                    }
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("support","qr_load_failed:"+resourceName+":"+ex.GetType().Name);
                return null;
            }
        }

        static byte[] ReadBounded(Stream stream,int maxBytes) {
            using(var output=new MemoryStream()) {
                byte[] buffer=new byte[8192];
                int read;
                while((read=stream.Read(buffer,0,buffer.Length))>0) {
                    if(output.Length+read>maxBytes)throw new InvalidDataException("Embedded support resource exceeds limit.");
                    output.Write(buffer,0,read);
                }
                return output.ToArray();
            }
        }

        public void Dispose() {
            if(disposed)return;
            disposed=true;
            if(WeChatQr!=null){WeChatQr.Dispose();WeChatQr=null;}
            if(AlipayQr!=null){AlipayQr.Dispose();AlipayQr=null;}
        }
    }
}
