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
        internal static readonly string[] AllStyles={"star","coffee","bolt","heart","diamond","flame","shield","rocket"};
        internal static readonly string[] AllCardThemes={"gold","aurora","obsidian","sakura","cyber"};

        // Test seam for offline RSA keypairs. Production callers always leave this null.
        internal static string PublicKeyOverride {get;set;}
        // 独立赞赏发码子公钥扩展位（按 key_id 匹配，与软件更新主密钥彻底隔离；现有主密钥签发的感谢码 100% 兼容）
        internal static readonly System.Collections.Generic.Dictionary<string,string> SupporterSubPublicKeys=
            new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) {
                { "supporter-2026", @"<RSAKeyValue><Modulus>2S3HRrjaB72S/MIa+nmXtn5c9DsaIQy488hjA6j93cgD1IOQ9hoRsnHgCe5K3xzxhyfgSlgkUGk82yuv+sYw/i4jFbv/HC8Nicw5DhMRRIZTk6Rhw+fSdS4N9O+kfNRANCHw5fW1LCxik1S1cJHyxmL65Z+ANJ/vAUStDTxHygleIqTSZ8l/2me8WT+ICa7n+56jUjTt4ucjYD7hXJdGN8pIVoXSqIIyeLgc3hMqZhbd6UA1KDBBKt+ELKyvZzrJR+Ma6+DpZ9iWaxadI6dl0jacRlA5odvI3mP+Ox0Yi0LazJrpimpMLG3lOZXTRGBes1Nl9C2Y5AqKJ8VeGSdstQ==</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>" }
            };

        static string ResolveSupporterPublicKey(string keyId) {
            string subKey;
            if(!String.IsNullOrWhiteSpace(keyId)&&SupporterSubPublicKeys.TryGetValue(keyId.Trim(),out subKey)&&!String.IsNullOrWhiteSpace(subKey)) {
                return subKey;
            }
            return UpdateTrust.ResolvePublicKey(keyId);
        }

        internal static string GenerateClaimCode() {
            byte[] buf=new byte[2];
            using(var rng=RandomNumberGenerator.Create()) { rng.GetBytes(buf); }
            int num=1000+(((buf[0]<<8)|buf[1])%9000);
            return "MF-"+num.ToString(CultureInfo.InvariantCulture);
        }

        internal static bool TryExtractValidToken(string text,out string normalizedToken,out SupporterBadgeInfo info) {
            normalizedToken=null;
            info=null;
            if(String.IsNullOrWhiteSpace(text))return false;
            MatchCollection matches=Regex.Matches(text,@"MF-SUP1\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}");
            for(int i=0;i<matches.Count;i++) {
                string cand=NormalizeTokenInput(matches[i].Value);
                SupporterBadgeInfo parsed;
                string err;
                if(TryVerify(cand,out parsed,out err)) {
                    normalizedToken=cand;
                    info=parsed;
                    return true;
                }
            }
            return false;
        }

        internal static string NormalizeBadgeStyle(string style) {
            if(String.IsNullOrWhiteSpace(style))return "";
            string clean=style.Trim().ToLowerInvariant();
            for(int i=0;i<AllStyles.Length;i++)if(AllStyles[i]==clean)return clean;
            return "";
        }

        internal static string NormalizeCardTheme(string theme) {
            if(String.IsNullOrWhiteSpace(theme))return "";
            string clean=theme.Trim().ToLowerInvariant();
            for(int i=0;i<AllCardThemes.Length;i++)if(AllCardThemes[i]==clean)return clean;
            return "";
        }

        internal static string EffectiveCardTheme(string preferredTheme,SupporterBadgeInfo badge) {
            string clean=NormalizeCardTheme(preferredTheme);
            if(!String.IsNullOrEmpty(clean))return clean;
            if(badge!=null&&badge.IsFounder)return "gold";
            if(badge!=null&&String.Equals(badge.TierCode,"coffee",StringComparison.OrdinalIgnoreCase))return "gold";
            return "aurora";
        }

        internal static string LabelForCardTheme(string theme) {
            string clean=NormalizeCardTheme(theme);
            if(clean=="aurora")return "极光幻彩";
            if(clean=="obsidian")return "黑曜碳纤";
            if(clean=="sakura")return "樱霞柔璃";
            if(clean=="cyber")return "赛博霓虹";
            return "曜金流光";
        }

        internal static void ResolveCardThemeColors(string theme,bool dark,SupporterBadgeInfo badge,Color styleAccent,out Color bgA,out Color bgB,out Color bgC,out Color tone,out Color fgMain,out Color fgSub) {
            string eff=EffectiveCardTheme(theme,badge);
            if(eff=="aurora") {
                tone=dark?Color.FromArgb(94,234,212):Color.FromArgb(13,148,136);
                bgA=dark?Color.FromArgb(16,44,54):Color.FromArgb(236,253,249);
                bgB=dark?Color.FromArgb(24,34,62):Color.FromArgb(219,238,254);
                bgC=dark?Color.FromArgb(38,24,62):Color.FromArgb(228,220,255);
                fgMain=dark?Color.FromArgb(236,254,255):Color.FromArgb(15,41,58);
                fgSub=dark?Color.FromArgb(153,246,228):Color.FromArgb(17,94,89);
            } else if(eff=="obsidian") {
                tone=dark?Color.FromArgb(232,196,118):Color.FromArgb(168,118,32);
                bgA=dark?Color.FromArgb(38,40,46):Color.FromArgb(56,58,66);
                bgB=dark?Color.FromArgb(22,24,28):Color.FromArgb(36,38,44);
                bgC=dark?Color.FromArgb(14,15,18):Color.FromArgb(24,25,30);
                fgMain=Color.FromArgb(250,244,228);
                fgSub=Color.FromArgb(214,190,138);
            } else if(eff=="sakura") {
                tone=dark?Color.FromArgb(251,146,184):Color.FromArgb(219,39,119);
                bgA=dark?Color.FromArgb(56,28,44):Color.FromArgb(255,243,248);
                bgB=dark?Color.FromArgb(44,26,52):Color.FromArgb(252,226,240);
                bgC=dark?Color.FromArgb(32,20,46):Color.FromArgb(240,214,248);
                fgMain=dark?Color.FromArgb(255,240,246):Color.FromArgb(80,22,48);
                fgSub=dark?Color.FromArgb(249,168,212):Color.FromArgb(157,23,77);
            } else if(eff=="cyber") {
                tone=dark?Color.FromArgb(56,189,248):Color.FromArgb(2,132,199);
                bgA=dark?Color.FromArgb(14,28,54):Color.FromArgb(22,36,68);
                bgB=dark?Color.FromArgb(18,18,48):Color.FromArgb(26,22,60);
                bgC=dark?Color.FromArgb(42,16,58):Color.FromArgb(52,20,72);
                fgMain=Color.FromArgb(236,248,255);
                fgSub=Color.FromArgb(165,243,252);
            } else {
                bool isCoffee=badge!=null&&String.Equals(badge.TierCode,"coffee",StringComparison.OrdinalIgnoreCase);
                bool isFounder=badge!=null&&badge.IsFounder;
                if(isCoffee&&!isFounder&&String.IsNullOrEmpty(NormalizeCardTheme(theme))) {
                    tone=dark?Color.FromArgb(245,166,62):Color.FromArgb(182,94,16);
                    bgA=dark?Color.FromArgb(54,34,22):Color.FromArgb(255,250,242);
                    bgB=dark?Color.FromArgb(30,20,14):Color.FromArgb(246,220,190);
                    bgC=dark?Color.FromArgb(22,15,11):Color.FromArgb(232,194,152);
                    fgMain=dark?Color.FromArgb(255,242,224):Color.FromArgb(68,34,8);
                    fgSub=dark?Color.FromArgb(232,194,150):Color.FromArgb(128,72,24);
                } else {
                    tone=dark?Color.FromArgb(245,200,92):Color.FromArgb(196,126,16);
                    bgA=dark?Color.FromArgb(51,40,22):Color.FromArgb(255,253,245);
                    bgB=dark?Color.FromArgb(27,22,14):Color.FromArgb(248,229,176);
                    bgC=dark?Color.FromArgb(20,17,11):Color.FromArgb(235,208,138);
                    fgMain=dark?Color.FromArgb(255,246,220):Color.FromArgb(62,36,4);
                    fgSub=dark?Color.FromArgb(228,202,146):Color.FromArgb(124,84,18);
                }
            }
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
            if(clean=="diamond")return "◆";
            if(clean=="flame")return "🔥";
            if(clean=="shield")return "🛡";
            if(clean=="rocket")return "🚀";
            return "✦";
        }

        internal static string LabelForStyle(string style) {
            string clean=NormalizeBadgeStyle(style);
            if(clean=="coffee")return "☕ 咖啡";
            if(clean=="bolt")return "⚡ 闪电";
            if(clean=="heart")return "♥ 爱心";
            if(clean=="diamond")return "◆ 棱钻";
            if(clean=="flame")return "🔥 炽焰";
            if(clean=="shield")return "🛡 守护盾";
            if(clean=="rocket")return "🚀 领航箭";
            return "✦ 星芒";
        }

        internal static string ShortNameForStyle(string style) {
            string clean=NormalizeBadgeStyle(style);
            if(clean=="coffee")return "咖啡";
            if(clean=="bolt")return "闪电";
            if(clean=="heart")return "爱心";
            if(clean=="diamond")return "棱钻";
            if(clean=="flame")return "炽焰";
            if(clean=="shield")return "守护盾";
            if(clean=="rocket")return "领航箭";
            return "星芒";
        }

        internal static Color AccentColorForStyle(string style,bool dark) {
            string clean=NormalizeBadgeStyle(style);
            if(clean=="coffee")return dark?Color.FromArgb(245,158,11):Color.FromArgb(180,83,9);
            if(clean=="bolt")return dark?Color.FromArgb(56,189,248):Color.FromArgb(2,132,199);
            if(clean=="heart")return dark?Color.FromArgb(251,113,133):Color.FromArgb(225,29,72);
            if(clean=="diamond")return dark?Color.FromArgb(129,140,248):Color.FromArgb(79,70,229);
            if(clean=="flame")return dark?Color.FromArgb(251,146,60):Color.FromArgb(234,88,12);
            if(clean=="shield")return dark?Color.FromArgb(52,211,153):Color.FromArgb(5,150,105);
            if(clean=="rocket")return dark?Color.FromArgb(192,132,252):Color.FromArgb(126,34,206);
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
                :!String.IsNullOrWhiteSpace(PublicKeyOverride)?PublicKeyOverride:ResolveSupporterPublicKey(preKeyId);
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
            if(!hasKeyOverride&&!String.Equals(ResolveSupporterPublicKey(payload.KeyId),effectiveKey,StringComparison.Ordinal)) {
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

    // 免费用户每日 3 分钟实景典藏流光体验管理器（DPAPI 加密本地防篡改；严格不解锁海报高清导出、直连更新或常驻侧栏徽章）
    internal static class SupporterTrialManager {
        internal const int TrialDurationSeconds=180;
        static readonly object Gate=new object();
        static string activePreviewStyle;
        static long trialEndTicksUtc;
        static string lastLoadedPath;
        static bool stateLoaded;
        static readonly byte[] Entropy=Encoding.UTF8.GetBytes("MyFinderDeviceBattery.SupporterTrial.v1|"+Environment.MachineName+"|"+Environment.UserName);

        internal static string TrialFilePathOverride {get;set;}
        internal static Func<DateTime> UtcNowProvider {get;set;}

        static DateTime NowUtc {
            get { return UtcNowProvider!=null?UtcNowProvider():DateTime.UtcNow; }
        }

        static string DefaultFilePath() {
            if(!String.IsNullOrEmpty(TrialFilePathOverride))return TrialFilePathOverride;
            string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MyFinderDeviceBattery");
            return Path.Combine(dir,"supporter-trial.dat");
        }

        static string TodayLocalKey() {
            return NowUtc.ToLocalTime().ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        }

        static void EnsureLoadedLocked(string path) {
            if(stateLoaded&&String.Equals(lastLoadedPath,path,StringComparison.OrdinalIgnoreCase))return;
            lastLoadedPath=path;
            stateLoaded=true;
            activePreviewStyle=null;
            trialEndTicksUtc=0;
            try {
                if(!File.Exists(path))return;
                byte[] enc=File.ReadAllBytes(path);
                if(enc.Length<4||enc.Length>4096)return;
                byte[] raw=ProtectedData.Unprotect(enc,Entropy,DataProtectionScope.CurrentUser);
                string text=Encoding.UTF8.GetString(raw);
                string[] parts=text.Split('|');
                if(parts.Length>=3&&parts[0]=="v1") {
                    long endTicks;
                    if(Int64.TryParse(parts[2],NumberStyles.Integer,CultureInfo.InvariantCulture,out endTicks)) {
                        long nowTicks=NowUtc.Ticks;
                        // 防时钟回拨：剩余时间不得超过单次 180 秒上限
                        long maxEnd=nowTicks+TimeSpan.FromSeconds(TrialDurationSeconds+5).Ticks;
                        if(endTicks>nowTicks&&endTicks<=maxEnd&&String.Equals(parts[1],TodayLocalKey(),StringComparison.Ordinal)) {
                            trialEndTicksUtc=endTicks;
                            string st=parts.Length>=4?SupporterBadgeVerifier.NormalizeCardTheme(parts[3]):"";
                            activePreviewStyle=String.IsNullOrEmpty(st)?"gold":st;
                        }
                    }
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_trial","load_failed:"+ex.GetType().Name);
            }
        }

        static bool TryReadRecordLocked(string path,out string lastDate,out long endTicks,out string style) {
            lastDate=null;endTicks=0;style="gold";
            try {
                if(!File.Exists(path))return false;
                byte[] enc=File.ReadAllBytes(path);
                if(enc.Length<4||enc.Length>4096)return false;
                byte[] raw=ProtectedData.Unprotect(enc,Entropy,DataProtectionScope.CurrentUser);
                string[] parts=Encoding.UTF8.GetString(raw).Split('|');
                if(parts.Length<3||parts[0]!="v1")return false;
                lastDate=parts[1];
                if(!Int64.TryParse(parts[2],NumberStyles.Integer,CultureInfo.InvariantCulture,out endTicks))return false;
                string st=parts.Length>=4?SupporterBadgeVerifier.NormalizeCardTheme(parts[3]):"";
                if(!String.IsNullOrEmpty(st))style=st;
                return true;
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_trial","read_failed:"+ex.GetType().Name);
                return false;
            }
        }

        static bool WriteRecordLocked(string path,string dateKey,long endTicks,string style) {
            try {
                string dir=Path.GetDirectoryName(path);
                if(!String.IsNullOrEmpty(dir)&&!Directory.Exists(dir))Directory.CreateDirectory(dir);
                string cleanStyle=SupporterBadgeVerifier.NormalizeCardTheme(style);
                if(String.IsNullOrEmpty(cleanStyle))cleanStyle="gold";
                string payload="v1|"+dateKey+"|"+endTicks.ToString(CultureInfo.InvariantCulture)+"|"+cleanStyle;
                byte[] raw=Encoding.UTF8.GetBytes(payload);
                byte[] enc=ProtectedData.Protect(raw,Entropy,DataProtectionScope.CurrentUser);
                string tmp=path+".tmp";
                File.WriteAllBytes(tmp,enc);
                if(File.Exists(path))File.Replace(tmp,path,null);
                else File.Move(tmp,path);
                return true;
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_trial","write_failed:"+ex.GetType().Name);
                return false;
            }
        }

        internal static void ResetCacheForTests() {
            lock(Gate) {
                stateLoaded=false;
                lastLoadedPath=null;
                activePreviewStyle=null;
                trialEndTicksUtc=0;
            }
        }

        internal static bool IsTrialActive {
            get { return RemainingSeconds>0; }
        }

        internal static int RemainingSeconds {
            get {
                lock(Gate) {
                    string path=DefaultFilePath();
                    EnsureLoadedLocked(path);
                    if(trialEndTicksUtc<=0)return 0;
                    long nowTicks=NowUtc.Ticks;
                    if(trialEndTicksUtc<=nowTicks) {
                        trialEndTicksUtc=0;
                        activePreviewStyle=null;
                        return 0;
                    }
                    double rem=(trialEndTicksUtc-nowTicks)/(double)TimeSpan.TicksPerSecond;
                    if(rem>TrialDurationSeconds+5) {
                        trialEndTicksUtc=0;
                        activePreviewStyle=null;
                        return 0;
                    }
                    return Math.Max(0,(int)Math.Ceiling(rem));
                }
            }
        }

        internal static string ActiveTrialStyle {
            get {
                lock(Gate) {
                    if(RemainingSeconds<=0)return "";
                    return String.IsNullOrEmpty(activePreviewStyle)?"gold":activePreviewStyle;
                }
            }
        }

        internal static bool CanStartTodayTrial {
            get {
                lock(Gate) {
                    string path=DefaultFilePath();
                    EnsureLoadedLocked(path);
                    if(trialEndTicksUtc>NowUtc.Ticks)return false;
                    string lastDate;long endTicks;string style;
                    if(!TryReadRecordLocked(path,out lastDate,out endTicks,out style))return true;
                    return !String.Equals(lastDate,TodayLocalKey(),StringComparison.Ordinal);
                }
            }
        }

        internal static bool TryStartTrial(string style,out string message) {
            string clean=SupporterBadgeVerifier.NormalizeCardTheme(style);
            if(String.IsNullOrEmpty(clean))clean="gold";
            lock(Gate) {
                string path=DefaultFilePath();
                EnsureLoadedLocked(path);
                long nowTicks=NowUtc.Ticks;
                string today=TodayLocalKey();
                if(trialEndTicksUtc>nowTicks) {
                    activePreviewStyle=clean;
                    WriteRecordLocked(path,today,trialEndTicksUtc,clean);
                    int rem=Math.Max(1,(int)Math.Ceiling((trialEndTicksUtc-nowTicks)/(double)TimeSpan.TicksPerSecond));
                    message="已切换典藏流光体验质感，剩余 "+rem+" 秒";
                    return true;
                }
                string lastDate;long prevEnd;string prevStyle;
                if(TryReadRecordLocked(path,out lastDate,out prevEnd,out prevStyle)&&String.Equals(lastDate,today,StringComparison.Ordinal)) {
                    message="今日 3 分钟典藏流光体验已使用，赞赏即可永久常驻全部 5 套质感";
                    return false;
                }
                long nextEnd=nowTicks+TimeSpan.FromSeconds(TrialDurationSeconds).Ticks;
                if(!WriteRecordLocked(path,today,nextEnd,clean)) {
                    message="无法保存体验状态，请稍后重试";
                    return false;
                }
                trialEndTicksUtc=nextEnd;
                activePreviewStyle=clean;
                message="已开启今日 3 分钟典藏质感体验（"+SupporterBadgeVerifier.LabelForCardTheme(clean)+"）";
                return true;
            }
        }

        internal static void SwitchTrialStyleIfActive(string style) {
            string clean=SupporterBadgeVerifier.NormalizeCardTheme(style);
            if(String.IsNullOrEmpty(clean))return;
            lock(Gate) {
                string path=DefaultFilePath();
                EnsureLoadedLocked(path);
                if(trialEndTicksUtc<=NowUtc.Ticks)return;
                activePreviewStyle=clean;
                WriteRecordLocked(path,TodayLocalKey(),trialEndTicksUtc,clean);
            }
        }

        internal static void StopTrial() {
            lock(Gate) {
                string path=DefaultFilePath();
                EnsureLoadedLocked(path);
                if(trialEndTicksUtc<=0)return;
                trialEndTicksUtc=0;
                activePreviewStyle=null;
                // 写回今日日期但截止时间设为过去，防止通过关闭体验重复白嫖今日次数
                WriteRecordLocked(path,TodayLocalKey(),NowUtc.Ticks-TimeSpan.TicksPerSecond,"gold");
            }
        }

        internal static string EffectiveAmbientStyleForUser(ShowcaseDeviceEntry entry,SupporterBadgeInfo badge) {
            if(entry==null)return "none";
            if(badge!=null)return entry.EffectiveAmbientStyle(badge);
            string requested=ShowcaseDeviceEntry.NormalizeAmbientStyle(entry.AmbientStyle);
            if(ShowcaseDeviceEntry.IsSupporterOnlyAmbientStyle(requested)) {
                return IsTrialActive?requested:"subtle";
            }
            if(IsTrialActive&&requested=="none")return "none";
            return requested;
        }
    }
}
