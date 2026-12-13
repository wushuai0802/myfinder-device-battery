using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AtkBattery {
    [DataContract] internal sealed class SupporterTokenPayload {
        [DataMember(Name="v")] public int Version {get;set;}
        [DataMember(Name="app")] public string AppId {get;set;}
        [DataMember(Name="nick")] public string Nickname {get;set;}
        [DataMember(Name="badge",EmitDefaultValue=false)] public string Badge {get;set;}
        [DataMember(Name="tier",EmitDefaultValue=false)] public string Tier {get;set;}
        [DataMember(Name="issued",EmitDefaultValue=false)] public string Issued {get;set;}
        [DataMember(Name="key_id",EmitDefaultValue=false)] public string KeyId {get;set;}
    }

    internal sealed class SupporterBadgeInfo {
        internal readonly string Nickname;
        internal readonly string BadgeStyle;
        internal readonly string TierCode;
        internal readonly string TierLabel;
        internal readonly string IssuedDate;

        internal SupporterBadgeInfo(string nickname,string badgeStyle,string tierCode,string tierLabel,string issuedDate) {
            Nickname=nickname;
            BadgeStyle=badgeStyle;
            TierCode=tierCode;
            TierLabel=tierLabel;
            IssuedDate=issuedDate??"";
        }

        internal bool IsFounder {
            get { return TierCode=="founder"; }
        }

        internal bool IsCoffeeOrHigher {
            get { return TierCode=="coffee"||TierCode=="founder"; }
        }

        internal bool CanDirectUpdate {
            get { return IsCoffeeOrHigher; }
        }

        internal string Glyph {
            get { return SupporterBadgeVerifier.GlyphForStyle(BadgeStyle); }
        }

        internal string SidebarText {
            get { return Glyph+" "+Nickname; }
        }

        internal string RailText {
            get { return TierLabel+" · "+Nickname; }
        }

        internal string BannerText {
            get {
                if(TierCode=="founder")return Glyph+" 感谢核心赞助者「"+Nickname+"」的鼎力支持！已激活专属小勋章、典藏桌面皮肤与尊享一键直连更新。";
                if(TierCode=="coffee")return Glyph+" 感谢咖啡支持者「"+Nickname+"」请的一杯咖啡！已激活支持者小勋章、典藏桌面皮肤与一键直连更新。";
                return Glyph+" 感谢支持项目维护，"+Nickname+"！已激活支持者小勋章与典藏桌面皮肤。";
            }
        }

        internal Color AccentColor(bool dark) {
            return SupporterBadgeVerifier.AccentColorForStyle(BadgeStyle,dark);
        }
    }

    internal static class SupporterBadgeVerifier {
        internal const string TokenPrefix="MF-SUP1.";
        internal const int MaxTokenLength=2048;
        internal const int MaxPayloadBytes=1024;
        internal const int MaxSignatureBytes=1024;
        internal static readonly string[] AllStyles={"star","coffee","bolt","heart"};

        // Test seam for offline RSA keypairs. Production callers always leave this null.
        internal static string PublicKeyOverride {get;set;}

        internal static string NormalizeBadgeStyle(string style) {
            if(String.IsNullOrWhiteSpace(style))return "";
            string clean=style.Trim().ToLowerInvariant();
            for(int i=0;i<AllStyles.Length;i++)if(AllStyles[i]==clean)return clean;
            return "";
        }

        internal static string NormalizeTokenInput(string raw) {
            if(String.IsNullOrWhiteSpace(raw))return "";
            string clean=Regex.Replace(raw,@"\s+","");
            if(clean.Length>MaxTokenLength) {
                int cut=MaxTokenLength;
                if(cut>0&&Char.IsHighSurrogate(clean[cut-1]))cut--;
                return clean.Substring(0,cut);
            }
            return clean;
        }

        internal static string GlyphForStyle(string style) {
            string clean=NormalizeBadgeStyle(style);
            if(clean=="coffee")return "☕";
            if(clean=="bolt")return "⚡";
            if(clean=="heart")return "♥";
            return "✦";
        }

        internal static string LabelForStyle(string style) {
            string clean=NormalizeBadgeStyle(style);
            if(clean=="coffee")return "☕ 咖啡";
            if(clean=="bolt")return "⚡ 闪电";
            if(clean=="heart")return "♥ 爱心";
            return "✦ 星芒";
        }

        internal static Color AccentColorForStyle(string style,bool dark) {
            string clean=NormalizeBadgeStyle(style);
            if(clean=="coffee")return dark?Color.FromArgb(245,158,11):Color.FromArgb(180,83,9);
            if(clean=="bolt")return dark?Color.FromArgb(56,189,248):Color.FromArgb(2,132,199);
            if(clean=="heart")return dark?Color.FromArgb(251,113,133):Color.FromArgb(225,29,72);
            return dark?Color.FromArgb(251,191,36):Color.FromArgb(217,119,6);
        }

        internal static bool TryVerify(string rawToken,out SupporterBadgeInfo info,out string error,string publicKeyOverride=null) {
            info=null;
            error=null;
            if(String.IsNullOrWhiteSpace(rawToken)) {
                error="请输入感谢码后再激活。";
                return false;
            }
            string trimmed=Regex.Replace(rawToken,@"\s+","");
            if(trimmed.Length>MaxTokenLength||!trimmed.StartsWith(TokenPrefix,StringComparison.Ordinal)) {
                error="感谢码格式不正确（应以 MF-SUP1. 开头）。";
                return false;
            }
            string rest=trimmed.Substring(TokenPrefix.Length);
            int dot=rest.IndexOf('.');
            if(dot<=0||dot==rest.Length-1||rest.IndexOf('.',dot+1)>=0) {
                error="感谢码格式不完整，请确认已复制整段感谢码。";
                return false;
            }
            string payloadSegment=rest.Substring(0,dot);
            string sigSegment=rest.Substring(dot+1);

            byte[] payloadBytes;
            byte[] sigBytes;
            if(!TryDecodeBase64Url(payloadSegment,MaxPayloadBytes,out payloadBytes)||
               !TryDecodeBase64Url(sigSegment,MaxSignatureBytes,out sigBytes)) {
                error="感谢码编码无效，请检查是否多字或漏字。";
                return false;
            }
            if(payloadBytes.Length==0||sigBytes.Length==0) {
                error="感谢码内容为空，无法验证。";
                return false;
            }
            if(payloadBytes.Length>=3&&payloadBytes[0]==0xEF&&payloadBytes[1]==0xBB&&payloadBytes[2]==0xBF) {
                error="感谢码包含无效的 UTF-8 BOM 标记。";
                return false;
            }

            string rawPayload;
            try {
                rawPayload=new UTF8Encoding(false,true).GetString(payloadBytes);
            }catch(DecoderFallbackException ex) {
                SafeDiagnostic.Transition("supporter","token_utf8_failed:"+ex.GetType().Name);
                error="感谢码内容编码无效，请检查是否完整复制。";
                return false;
            }

            bool hasKeyOverride=!String.IsNullOrWhiteSpace(publicKeyOverride)||!String.IsNullOrWhiteSpace(PublicKeyOverride);
            string preKeyId=null;
            if(!hasKeyOverride)TryReadTopLevelJsonStringField(rawPayload,"key_id",out preKeyId);
            string effectiveKey=!String.IsNullOrWhiteSpace(publicKeyOverride)
                ?publicKeyOverride
                :!String.IsNullOrWhiteSpace(PublicKeyOverride)?PublicKeyOverride:UpdateTrust.ResolvePublicKey(preKeyId);
            if(String.IsNullOrWhiteSpace(effectiveKey)) {
                error="未识别的感谢码签名密钥标识。";
                return false;
            }

            try {
                using(var rsa=new RSACryptoServiceProvider()) {
                    rsa.PersistKeyInCsp=false;
                    rsa.FromXmlString(effectiveKey);
                    if(!rsa.VerifyData(payloadBytes,CryptoConfig.MapNameToOID("SHA256"),sigBytes)) {
                        error="感谢码签名校验未通过，请核对是否原样复制。";
                        return false;
                    }
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter","token_verify_failed:"+ex.GetType().Name);
                error="感谢码签名校验失败。";
                return false;
            }

            SupporterTokenPayload payload;
            try {
                payload=UpdateJson.Read<SupporterTokenPayload>(payloadBytes);
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter","token_parse_failed:"+ex.GetType().Name);
                error="感谢码内容无法解析，请检查是否完整复制。";
                return false;
            }

            if(payload==null||payload.Version!=1||!String.Equals(payload.AppId,UpdateTrust.AppId,StringComparison.Ordinal)) {
                error="感谢码版本或所属应用不匹配。";
                return false;
            }
            if(!hasKeyOverride&&!String.Equals(UpdateTrust.ResolvePublicKey(payload.KeyId),effectiveKey,StringComparison.Ordinal)) {
                error="未识别的感谢码签名密钥标识。";
                return false;
            }

            string nick=CleanSingleLine(payload.Nickname,24);
            if(String.IsNullOrEmpty(nick)) {
                error="感谢码缺少有效支持者称呼。";
                return false;
            }
            string style=NormalizeBadgeStyle(payload.Badge);
            if(String.IsNullOrEmpty(style))style="star";
            string tierCode=CleanSingleLine(payload.Tier,16).ToLowerInvariant();
            if(String.IsNullOrEmpty(tierCode))tierCode="supporter";
            string tierLabel=ResolveTierLabel(tierCode);
            string issued=CleanSingleLine(payload.Issued,24);

            info=new SupporterBadgeInfo(nick,style,tierCode,tierLabel,issued);
            return true;
        }

        internal static SupporterBadgeInfo ResolveActive(AudioBindings settings) {
            if(settings==null||String.IsNullOrWhiteSpace(settings.SupporterToken))return null;
            SupporterBadgeInfo verified;
            string unused;
            if(!TryVerify(settings.SupporterToken,out verified,out unused))return null;
            string overrideStyle=NormalizeBadgeStyle(settings.SupporterBadgeStyle);
            if(!String.IsNullOrEmpty(overrideStyle)&&overrideStyle!=verified.BadgeStyle) {
                return new SupporterBadgeInfo(verified.Nickname,overrideStyle,verified.TierCode,verified.TierLabel,verified.IssuedDate);
            }
            return verified;
        }

        static string ResolveTierLabel(string tierCode) {
            if(tierCode=="founder")return "核心赞助者";
            if(tierCode=="coffee")return "咖啡支持者";
            return "支持者";
        }

        static bool TryReadTopLevelJsonStringField(string json,string fieldName,out string value) {
            value=null;
            if(String.IsNullOrEmpty(json))return false;
            int i=0,len=json.Length;
            while(i<len&&Char.IsWhiteSpace(json[i]))i++;
            if(i>=len||json[i]!='{')return false;
            int depth=0;
            bool expectingKey=false;
            for(;i<len;i++) {
                char c=json[i];
                if(Char.IsWhiteSpace(c))continue;
                if(c=='"') {
                    bool captureKey=depth==1&&expectingKey;
                    string token;
                    if(!TryReadJsonString(json,ref i,captureKey?64:0,out token))return false;
                    if(captureKey) {
                        expectingKey=false;
                        int j=i+1;
                        while(j<len&&Char.IsWhiteSpace(json[j]))j++;
                        if(j>=len||json[j]!=':')return false;
                        j++;
                        while(j<len&&Char.IsWhiteSpace(json[j]))j++;
                        if(j>=len)return false;
                        if(String.Equals(token,fieldName,StringComparison.Ordinal)) {
                            if(json[j]=='"') {
                                i=j;
                                return TryReadJsonString(json,ref i,128,out value);
                            }
                            if(j+4<=len&&String.CompareOrdinal(json,j,"null",0,4)==0) {
                                value=null;
                                return true;
                            }
                            return false;
                        }
                        i=j-1;
                    }
                    continue;
                }
                if(c=='{'||c=='[') {
                    depth++;
                    if(depth==1&&c=='{')expectingKey=true;
                } else if(c=='}'||c==']') {
                    depth--;
                    expectingKey=false;
                    if(depth<=0)break;
                } else if(c==','&&depth==1) {
                    expectingKey=true;
                }
            }
            return false;
        }

        static bool TryReadJsonString(string json,ref int index,int maxCapture,out string text) {
            text=null;
            int len=json.Length;
            if(index<0||index>=len||json[index]!='"')return false;
            StringBuilder sb=maxCapture>0?new StringBuilder():null;
            bool overflow=false;
            for(int i=index+1;i<len;i++) {
                char c=json[i];
                if(c=='"') {
                    index=i;
                    text=sb!=null&&!overflow?sb.ToString():null;
                    return true;
                }
                if(c=='\\') {
                    i++;
                    if(i>=len)return false;
                    char esc=json[i];
                    char decoded;
                    if(esc=='"'||esc=='\\'||esc=='/')decoded=esc;
                    else if(esc=='b')decoded='\b';
                    else if(esc=='f')decoded='\f';
                    else if(esc=='n')decoded='\n';
                    else if(esc=='r')decoded='\r';
                    else if(esc=='t')decoded='\t';
                    else if(esc=='u') {
                        if(i+4>=len)return false;
                        int code;
                        if(!Int32.TryParse(json.Substring(i+1,4),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out code))return false;
                        decoded=(char)code;
                        i+=4;
                    } else {
                        return false;
                    }
                    if(sb!=null&&!overflow) {
                        if(sb.Length<maxCapture)sb.Append(decoded);
                        else overflow=true;
                    }
                } else if(sb!=null&&!overflow) {
                    if(sb.Length<maxCapture)sb.Append(c);
                    else overflow=true;
                }
            }
            return false;
        }

        static string CleanSingleLine(string value,int maxLength) {
            if(maxLength<=0||String.IsNullOrWhiteSpace(value))return "";
            string trimmed=value.Trim();
            var sb=new StringBuilder();
            for(int i=0;i<trimmed.Length;i++) {
                char c=trimmed[i];
                if(c=='\u200e'||c=='\u200f'||c=='\u061c'||(c>='\u202a'&&c<='\u202e')||(c>='\u2066'&&c<='\u2069'))continue;
                if(c=='\r'||c=='\n'||c=='\t'||c=='\u2028'||c=='\u2029'||Char.IsControl(c)) {
                    if(sb.Length>0&&sb[sb.Length-1]!=' ') {
                        if(sb.Length>=maxLength)break;
                        sb.Append(' ');
                    }
                    continue;
                }
                if(Char.IsHighSurrogate(c)) {
                    if(i+1<trimmed.Length&&Char.IsLowSurrogate(trimmed[i+1])) {
                        if(sb.Length+2>maxLength)break;
                        sb.Append(c);
                        sb.Append(trimmed[i+1]);
                        i++;
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                if(sb.Length>=maxLength)break;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        static bool TryDecodeBase64Url(string segment,int maxBytes,out byte[] bytes) {
            bytes=null;
            if(String.IsNullOrEmpty(segment)||segment.Length>maxBytes*2)return false;
            for(int i=0;i<segment.Length;i++) {
                char c=segment[i];
                bool ok=(c>='A'&&c<='Z')||(c>='a'&&c<='z')||(c>='0'&&c<='9')||c=='-'||c=='_';
                if(!ok)return false;
            }
            string padded=segment.Replace('-','+').Replace('_','/');
            int mod=padded.Length%4;
            if(mod==1)return false;
            if(mod==2)padded+="==";
            else if(mod==3)padded+="=";
            try {
                bytes=Convert.FromBase64String(padded);
                return bytes.Length<=maxBytes;
            }catch(FormatException ex) {
                SafeDiagnostic.Transition("supporter","base64url_decode_failed:"+ex.GetType().Name);
                bytes=null;
                return false;
            }
        }
    }
}
