using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AtkBatteryTray;
using MyFinder.SharedUi;

namespace AtkBattery {
    [DataContract] internal sealed class SupporterTokenPayload {
        [DataMember(Name="v")] public int Version {get;set;}
        [DataMember(Name="app")] public string AppId {get;set;}
        [DataMember(Name="nick")] public string Nickname {get;set;}
        [DataMember(Name="badge",EmitDefaultValue=false)] public string Badge {get;set;}
        [DataMember(Name="tier",EmitDefaultValue=false)] public string Tier {get;set;}
        [DataMember(Name="issued",EmitDefaultValue=false)] public string Issued {get;set;}
        [DataMember(Name="key_id",EmitDefaultValue=false)] public string KeyId {get;set;}
        [DataMember(Name="jti",EmitDefaultValue=false)] public string TokenId {get;set;}
        [DataMember(Name="max_dev",EmitDefaultValue=false)] public int MaxDevices {get;set;}
    }

    [DataContract] internal sealed class SupporterActivationLeasePayload {
        [DataMember(Name="v")] public int Version {get;set;}
        [DataMember(Name="app")] public string AppId {get;set;}
        [DataMember(Name="token_hash")] public string TokenHash {get;set;}
        [DataMember(Name="device_id")] public string DeviceId {get;set;}
        [DataMember(Name="tier",EmitDefaultValue=false)] public string Tier {get;set;}
        [DataMember(Name="max_dev")] public int MaxDevices {get;set;}
        [DataMember(Name="used_dev")] public int UsedDevices {get;set;}
        [DataMember(Name="bound_at",EmitDefaultValue=false)] public string BoundAt {get;set;}
        [DataMember(Name="key_id",EmitDefaultValue=false)] public string KeyId {get;set;}
    }

    [DataContract] internal sealed class SupporterActivationRequestDto {
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="token")] public string Token {get;set;}
        [DataMember(Name="deviceId")] public string DeviceId {get;set;}
    }

    [DataContract] internal sealed class SupporterOffline2faDto {
        [DataMember(Name="tag",EmitDefaultValue=false)] public string Tag {get;set;}
        [DataMember(Name="secret",EmitDefaultValue=false)] public string Secret {get;set;}
        [DataMember(Name="groupId",EmitDefaultValue=false)] public string GroupId {get;set;}
        [DataMember(Name="groupName",EmitDefaultValue=false)] public string GroupName {get;set;}
    }

    // 支持者 VIP 群无状态离线 2FA 动态口令生成器（与 Cloudflare Worker / Koishi Bot 字节级对齐）。
    internal static class SupporterOffline2fa {
        internal const int StepSeconds=300;
        const string Base32Alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        static readonly DateTime UnixEpochUtc=new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc);
        static readonly Regex TagRegex=new Regex(@"\A[SCF][0-9A-F]{10}\z");
        static readonly Regex SecretRegex=new Regex(@"\A[A-Z2-7]{32}\z");

        internal static bool IsValidCredential(string tag,string secretBase32) {
            if(String.IsNullOrWhiteSpace(tag)||String.IsNullOrWhiteSpace(secretBase32))return false;
            return TagRegex.IsMatch(tag.Trim().ToUpperInvariant())&&SecretRegex.IsMatch(secretBase32.Trim().ToUpperInvariant());
        }

        internal static string Base32Encode(byte[] data) {
            if(data==null||data.Length==0)return "";
            var sb=new StringBuilder((data.Length*8+4)/5);
            int bits=0;
            int val=0;
            for(int i=0;i<data.Length;i++) {
                val=(val<<8)|data[i];
                bits+=8;
                while(bits>=5) {
                    sb.Append(Base32Alphabet[(val>>(bits-5))&31]);
                    bits-=5;
                }
            }
            if(bits>0)sb.Append(Base32Alphabet[(val<<(5-bits))&31]);
            return sb.ToString();
        }

        internal static byte[] Base32Decode(string text) {
            if(String.IsNullOrWhiteSpace(text))return new byte[0];
            string clean=text.Trim().ToUpperInvariant();
            var list=new System.Collections.Generic.List<byte>((clean.Length*5)/8);
            int bits=0;
            int val=0;
            for(int i=0;i<clean.Length;i++) {
                int idx=Base32Alphabet.IndexOf(clean[i]);
                if(idx<0)return null;
                val=(val<<5)|idx;
                bits+=5;
                if(bits>=8) {
                    list.Add((byte)((val>>(bits-8))&255));
                    bits-=8;
                }
            }
            return list.ToArray();
        }

        internal static long ComputeSlot(DateTime utcNow) {
            DateTime utc=utcNow.Kind==DateTimeKind.Utc?utcNow:utcNow.ToUniversalTime();
            long unixSeconds=(long)Math.Floor((utc-UnixEpochUtc).TotalSeconds);
            if(unixSeconds<0)unixSeconds=0;
            return unixSeconds/StepSeconds;
        }

        internal static int SecondsRemainingInSlot(DateTime utcNow) {
            DateTime utc=utcNow.Kind==DateTimeKind.Utc?utcNow:utcNow.ToUniversalTime();
            long unixSeconds=(long)Math.Floor((utc-UnixEpochUtc).TotalSeconds);
            if(unixSeconds<0)return StepSeconds;
            int elapsed=(int)(unixSeconds%StepSeconds);
            return StepSeconds-elapsed;
        }

        internal static string GenerateJoinCode(string tag,string secretBase32,string qqNumber,DateTime utcNow) {
            string cleanTag=(tag??"").Trim().ToUpperInvariant();
            string cleanSecret=(secretBase32??"").Trim().ToUpperInvariant();
            string cleanQq=(qqNumber??"").Trim();
            if(!IsValidCredential(cleanTag,cleanSecret)||!SupporterQqJoinClient.IsValidQqNumber(cleanQq))return null;
            byte[] keyBytes=Base32Decode(cleanSecret);
            if(keyBytes==null||keyBytes.Length!=20)return null;
            long slot=ComputeSlot(utcNow);
            byte[] msgBytes=Encoding.UTF8.GetBytes("mf-qq-otp:v1|"+cleanTag+"|"+cleanQq+"|"+slot.ToString(CultureInfo.InvariantCulture));
            byte[] mac;
            using(var hmac=new HMACSHA256(keyBytes)) {
                mac=hmac.ComputeHash(msgBytes);
            }
            string otp=Base32Encode(mac).Substring(0,8);
            return "MF2F-"+cleanTag+"-"+otp;
        }
    }

    [DataContract] internal sealed class SupporterActivationResponseDto {
        [DataMember(Name="schema",EmitDefaultValue=false)] public int Schema {get;set;}
        [DataMember(Name="lease",EmitDefaultValue=false)] public string Lease {get;set;}
        [DataMember(Name="usedDevices",EmitDefaultValue=false)] public int UsedDevices {get;set;}
        [DataMember(Name="maxDevices",EmitDefaultValue=false)] public int MaxDevices {get;set;}
        [DataMember(Name="alreadyBound",EmitDefaultValue=false)] public bool AlreadyBound {get;set;}
        [DataMember(Name="unbound",EmitDefaultValue=false)] public bool Unbound {get;set;}
        [DataMember(Name="error",EmitDefaultValue=false)] public string Error {get;set;}
        [DataMember(Name="retryAfterDays",EmitDefaultValue=false)] public int RetryAfterDays {get;set;}
        [DataMember(Name="nextAvailableAt",EmitDefaultValue=false)] public string NextAvailableAt {get;set;}
        [DataMember(Name="offline2fa",EmitDefaultValue=false)] public SupporterOffline2faDto Offline2fa {get;set;}
    }

    internal sealed class SupporterActivationLeaseInfo {
        internal readonly string TokenHash;
        internal readonly string DeviceId;
        internal readonly string TierCode;
        internal readonly int MaxDevices;
        internal readonly int UsedDevices;
        internal readonly string BoundAt;
        internal SupporterActivationLeaseInfo(string tokenHash,string deviceId,string tierCode,int maxDevices,int usedDevices,string boundAt) {
            TokenHash=tokenHash??"";
            DeviceId=deviceId??"";
            TierCode=tierCode??"";
            MaxDevices=maxDevices;
            UsedDevices=usedDevices;
            BoundAt=boundAt??"";
        }
    }

    internal sealed class SupporterActivationHttpResponse {
        internal readonly int StatusCode;
        internal readonly string Body;
        internal SupporterActivationHttpResponse(int statusCode,string body) {
            StatusCode=statusCode;
            Body=body??"";
        }
    }

    internal sealed class SupporterActivationResult {
        internal readonly bool Success;
        internal readonly string Lease;
        internal readonly int UsedDevices;
        internal readonly int MaxDevices;
        internal readonly bool AlreadyBound;
        internal readonly bool Unbound;
        internal readonly string ErrorCode;
        internal readonly string Message;
        internal readonly string Offline2faTag;
        internal readonly string Offline2faSecret;
        internal readonly string Offline2faGroupId;
        internal readonly string Offline2faGroupName;
        internal SupporterActivationResult(bool success,string lease,int usedDevices,int maxDevices,bool alreadyBound,bool unbound,string errorCode,string message,string offline2faTag=null,string offline2faSecret=null,string offline2faGroupId=null,string offline2faGroupName=null) {
            Success=success;
            Lease=lease;
            UsedDevices=usedDevices;
            MaxDevices=maxDevices;
            AlreadyBound=alreadyBound;
            Unbound=unbound;
            ErrorCode=errorCode??"";
            Message=message??"";
            Offline2faTag=offline2faTag??"";
            Offline2faSecret=offline2faSecret??"";
            Offline2faGroupId=offline2faGroupId??"";
            Offline2faGroupName=offline2faGroupName??"";
        }
    }

    internal sealed class SupporterBadgeInfo {
        internal readonly string Nickname;
        internal readonly string BadgeStyle;
        internal readonly string TierCode;
        internal readonly string TierLabel;
        internal readonly string IssuedDate;
        internal readonly string TokenId;
        internal readonly int MaxDevices;
        internal readonly int BoundUsedDevices;
        internal readonly int BoundMaxDevices;

        internal SupporterBadgeInfo(string nickname,string badgeStyle,string tierCode,string tierLabel,string issuedDate,string tokenId="",int maxDevices=0,int boundUsedDevices=0,int boundMaxDevices=0) {
            Nickname=nickname;
            BadgeStyle=badgeStyle;
            TierCode=tierCode;
            TierLabel=tierLabel;
            IssuedDate=issuedDate??"";
            TokenId=tokenId??"";
            MaxDevices=maxDevices>0?maxDevices:0;
            BoundUsedDevices=boundUsedDevices>0?boundUsedDevices:0;
            BoundMaxDevices=boundMaxDevices>0?boundMaxDevices:0;
        }

        internal bool RequiresDeviceActivation {
            get { return MaxDevices>0; }
        }

        internal SupporterBadgeInfo WithBinding(int used,int max) {
            return new SupporterBadgeInfo(Nickname,BadgeStyle,TierCode,TierLabel,IssuedDate,TokenId,MaxDevices,used,max);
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

        // Legacy data contract only. Visible controls draw the badge separately from their text.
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
                if(TierCode=="founder")return "感谢核心赞助者「"+Nickname+"」的鼎力支持！已激活专属小勋章、典藏桌面皮肤与尊享一键直连更新。";
                if(TierCode=="coffee")return "感谢咖啡支持者「"+Nickname+"」请的一杯咖啡！已激活支持者小勋章、典藏桌面皮肤与一键直连更新。";
                return "感谢支持项目维护，"+Nickname+"！已激活支持者小勋章与典藏桌面皮肤。";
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

        internal static void DrawBadge(Graphics g, string style, RectangleF bounds, Color ink, bool large) {
            string id = style == "crown" ? "founder" : style == "opensource" ? style : NormalizeBadgeStyle(style);
            string stem = (large ? "b1-titanium-96-" : "b1-titanium-18-") + id + "-2x";
            if (UiV2Assets.Shared.TryDraw(g, stem, bounds)) return;
            string fallback = id == "founder" ? "crown" : id == "opensource" ? "star" : id;
            if (!VectorIconRegistry.Draw(g, fallback, bounds, ink, IconRenderMode.Outline))
                CompactRenderer.DrawSymbol(g, fallback, bounds, ink);
        }

        internal static string LabelForStyle(string style) {
            return ShortNameForStyle(style);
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
            if(clean=="bolt")return dark?Color.FromArgb(56,189,248):Color.FromArgb(3,105,161);
            if(clean=="heart")return dark?Color.FromArgb(251,113,133):Color.FromArgb(190,18,60);
            if(clean=="diamond")return dark?Color.FromArgb(129,140,248):Color.FromArgb(79,70,229);
            if(clean=="flame")return dark?Color.FromArgb(251,146,60):Color.FromArgb(194,65,12);
            if(clean=="shield")return dark?Color.FromArgb(52,211,153):Color.FromArgb(4,120,87);
            if(clean=="rocket")return dark?Color.FromArgb(192,132,252):Color.FromArgb(126,34,206);
            return dark?Color.FromArgb(251,191,36):Color.FromArgb(161,98,7);
        }

        static readonly object VerifyCacheGate=new object();
        static readonly System.Collections.Generic.Dictionary<string,SupporterBadgeInfo> VerifyCache=new System.Collections.Generic.Dictionary<string,SupporterBadgeInfo>(StringComparer.Ordinal);
        const int MaxVerifyCacheEntries=8;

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
            string verifyCacheKey=trimmed+"\n"+effectiveKey;
            lock(VerifyCacheGate) {
                SupporterBadgeInfo cachedInfo;
                if(VerifyCache.TryGetValue(verifyCacheKey,out cachedInfo)) {
                    info=cachedInfo;
                    return true;
                }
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
            string tokenId=CleanSingleLine(payload.TokenId,64);
            if(payload.MaxDevices<0||payload.MaxDevices>20) {
                error="感谢码设备数量上限字段无效。";
                return false;
            }
            int maxDevices=payload.MaxDevices;

            info=new SupporterBadgeInfo(nick,style,tierCode,tierLabel,issued,tokenId,maxDevices,0,0);
            lock(VerifyCacheGate) {
                if(VerifyCache.Count>=MaxVerifyCacheEntries)VerifyCache.Clear();
                VerifyCache[verifyCacheKey]=info;
            }
            return true;
        }

        internal static SupporterBadgeInfo ResolveActive(AudioBindings settings) {
            if(settings==null||String.IsNullOrWhiteSpace(settings.SupporterToken))return null;
            SupporterBadgeInfo verified;
            string unused;
            if(!TryVerify(settings.SupporterToken,out verified,out unused))return null;
            if(verified.RequiresDeviceActivation) {
                string cleanToken=NormalizeTokenInput(settings.SupporterToken);
                string devId=SupporterDeviceIdentity.CurrentDeviceId;
                SupporterActivationLeaseInfo leaseInfo;
                string leaseErr;
                if(!SupporterActivationLeaseVerifier.TryVerifyForTokenAndDevice(settings.SupporterActivationLease,cleanToken,devId,out leaseInfo,out leaseErr)) {
                    return null;
                }
                verified=verified.WithBinding(leaseInfo.UsedDevices,leaseInfo.MaxDevices);
            }
            string overrideStyle=NormalizeBadgeStyle(settings.SupporterBadgeStyle);
            if(!String.IsNullOrEmpty(overrideStyle)&&overrideStyle!=verified.BadgeStyle) {
                return new SupporterBadgeInfo(verified.Nickname,overrideStyle,verified.TierCode,verified.TierLabel,verified.IssuedDate,verified.TokenId,verified.MaxDevices,verified.BoundUsedDevices,verified.BoundMaxDevices);
            }
            return verified;
        }

        internal static string ComputeTokenSha256Hex(string normalizedToken) {
            if(String.IsNullOrEmpty(normalizedToken))return "";
            using(var sha=SHA256.Create()) {
                byte[] hash=sha.ComputeHash(Encoding.UTF8.GetBytes(normalizedToken));
                var sb=new StringBuilder(hash.Length*2);
                for(int i=0;i<hash.Length;i++)sb.Append(hash[i].ToString("x2",CultureInfo.InvariantCulture));
                return sb.ToString();
            }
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

        internal static bool TryDecodeBase64UrlSegment(string segment,int maxBytes,out byte[] bytes) {
            return TryDecodeBase64Url(segment,maxBytes,out bytes);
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

    // 典藏试装账本锚点：文件与注册表各存一份 DPAPI 密文。Read 返回 null 表示缺失，返回空数组表示存在但不可读（损坏）。
    internal interface ISupporterTrialAnchor {
        byte[] Read();
        bool Write(byte[] data);
    }

    internal sealed class SupporterTrialFileAnchor : ISupporterTrialAnchor {
        internal readonly string FilePath;
        internal SupporterTrialFileAnchor(string filePath) { FilePath=filePath; }

        public byte[] Read() {
            try {
                if(String.IsNullOrEmpty(FilePath)||!File.Exists(FilePath))return null;
                long len=new FileInfo(FilePath).Length;
                if(len<4||len>4096)return new byte[0];
                return File.ReadAllBytes(FilePath);
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_trial","file_read_failed:"+ex.GetType().Name);
                return new byte[0];
            }
        }

        public bool Write(byte[] data) {
            if(data==null||data.Length<4||data.Length>4096||String.IsNullOrEmpty(FilePath))return false;
            try {
                string dir=Path.GetDirectoryName(FilePath);
                if(!String.IsNullOrEmpty(dir)&&!Directory.Exists(dir))Directory.CreateDirectory(dir);
                string tmp=FilePath+".tmp";
                File.WriteAllBytes(tmp,data);
                if(File.Exists(FilePath))File.Replace(tmp,FilePath,null);
                else File.Move(tmp,FilePath);
                return true;
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_trial","file_write_failed:"+ex.GetType().Name);
                return false;
            }
        }
    }

    internal sealed class SupporterTrialRegistryAnchor : ISupporterTrialAnchor {
        internal const string DefaultSubKey=@"Software\MyFinderDeviceBattery\TrialLedger";
        internal const string ValueName="Ledger";
        readonly string subKey;
        internal SupporterTrialRegistryAnchor(string subKeyPath) { subKey=String.IsNullOrWhiteSpace(subKeyPath)?DefaultSubKey:subKeyPath; }

        public byte[] Read() {
            try {
                using(var key=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey,false)) {
                    if(key==null)return null;
                    object value=key.GetValue(ValueName);
                    if(value==null)return null;
                    var bytes=value as byte[];
                    if(bytes==null||bytes.Length<4||bytes.Length>4096)return new byte[0];
                    return bytes;
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_trial","reg_read_failed:"+ex.GetType().Name);
                return new byte[0];
            }
        }

        public bool Write(byte[] data) {
            if(data==null||data.Length<4||data.Length>4096)return false;
            try {
                using(var key=Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subKey)) {
                    if(key==null)return false;
                    key.SetValue(ValueName,data,Microsoft.Win32.RegistryValueKind.Binary);
                    return true;
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_trial","reg_write_failed:"+ex.GetType().Name);
                return false;
            }
        }
    }

    // 进程内锚点：单元测试与 MYFINDER_TESTS 构建使用，保证测试永不触碰真实注册表账本。
    internal sealed class SupporterTrialMemoryAnchor : ISupporterTrialAnchor {
        byte[] data;
        internal bool FailWrites;
        internal int WriteCount;
        internal bool HasData { get { return data!=null; } }
        public byte[] Read() { return data==null?null:(byte[])data.Clone(); }
        public bool Write(byte[] value) {
            if(FailWrites||value==null)return false;
            data=(byte[])value.Clone();
            WriteCount++;
            return true;
        }
        internal void Clear() { data=null; }
        internal void Corrupt() { data=new byte[] { 0x13,0x37,0x00,0x42,0x99,0x01 }; }
    }

    internal sealed class SupporterTrialLedger {
        internal int Major;
        internal int UsedCount;
        internal long HighWaterUtcTicks;
        internal bool ClaimGraceUsed;
        internal string LastTrialDay="";
        internal long SessionEndUtcTicks;
        internal string SessionKind="";
        internal string Style="gold";

        internal SupporterTrialLedger Clone() {
            return new SupporterTrialLedger {
                Major=Major,UsedCount=UsedCount,HighWaterUtcTicks=HighWaterUtcTicks,ClaimGraceUsed=ClaimGraceUsed,
                LastTrialDay=LastTrialDay??"",SessionEndUtcTicks=SessionEndUtcTicks,SessionKind=SessionKind??"",Style=Style??"gold"
            };
        }

        internal string Serialize() {
            var inv=CultureInfo.InvariantCulture;
            return "v2|"+Major.ToString(inv)+"|"+UsedCount.ToString(inv)+"|"+HighWaterUtcTicks.ToString(inv)+"|"+(ClaimGraceUsed?"1":"0")+"|"
                +(LastTrialDay??"")+"|"+SessionEndUtcTicks.ToString(inv)+"|"+(SessionKind??"")+"|"+(Style??"gold");
        }

        internal static bool TryParse(string text,out SupporterTrialLedger ledger) {
            ledger=null;
            if(String.IsNullOrEmpty(text)||text.Length>512)return false;
            string[] p=text.Split('|');
            if(p.Length!=9||p[0]!="v2")return false;
            var inv=CultureInfo.InvariantCulture;
            int major,used;long hw,end;
            if(!Int32.TryParse(p[1],NumberStyles.Integer,inv,out major)||major<0)return false;
            if(!Int32.TryParse(p[2],NumberStyles.Integer,inv,out used)||used<0||used>1000)return false;
            if(!Int64.TryParse(p[3],NumberStyles.Integer,inv,out hw)||hw<0||hw>DateTime.MaxValue.Ticks)return false;
            if(p[4]!="0"&&p[4]!="1")return false;
            if(p[5].Length!=0&&!Regex.IsMatch(p[5],@"\A\d{4}-\d{2}-\d{2}\z"))return false;
            if(!Int64.TryParse(p[6],NumberStyles.Integer,inv,out end)||end<0||end>DateTime.MaxValue.Ticks)return false;
            if(p[7].Length!=0&&p[7]!=SupporterTrialManager.SessionKindTrial&&p[7]!=SupporterTrialManager.SessionKindGrace)return false;
            string style=SupporterBadgeVerifier.NormalizeCardTheme(p[8]);
            ledger=new SupporterTrialLedger {
                Major=major,UsedCount=used,HighWaterUtcTicks=hw,ClaimGraceUsed=p[4]=="1",LastTrialDay=p[5],
                SessionEndUtcTicks=end,SessionKind=p[7],Style=String.IsNullOrEmpty(style)?"gold":style
            };
            return true;
        }

        // 双锚点保守合并：次数 / 高水位取最大，宽限标记取或，会话截止取更早（任一侧无会话即视为无会话）。
        internal static SupporterTrialLedger Merge(SupporterTrialLedger a,SupporterTrialLedger b) {
            if(a==null)return b==null?null:b.Clone();
            if(b==null)return a.Clone();
            var m=a.Clone();
            m.UsedCount=Math.Max(a.UsedCount,b.UsedCount);
            m.HighWaterUtcTicks=Math.Max(a.HighWaterUtcTicks,b.HighWaterUtcTicks);
            m.ClaimGraceUsed=a.ClaimGraceUsed||b.ClaimGraceUsed;
            m.LastTrialDay=String.CompareOrdinal(a.LastTrialDay??"",b.LastTrialDay??"")>=0?(a.LastTrialDay??""):(b.LastTrialDay??"");
            var session=a.SessionEndUtcTicks<=b.SessionEndUtcTicks?a:b;
            m.SessionEndUtcTicks=session.SessionEndUtcTicks;
            m.SessionKind=session.SessionKind??"";
            m.Style=session.Style??"gold";
            return m;
        }
    }

    // 典藏试装 v2：五层防滥用账本（双锚点 DPAPI / 保守合并自愈 / 每日 1 次 + 每大版本 3 次 / 单调时钟倒计时 / 时钟回拨拒绝）。
    // 画廊弹窗预览不限次数；实景桌面试装每次 5 分钟。试装与登记宽限永不解锁高清无水印海报、R2 直连更新或 VIP QQ 群码（见 SupporterEntitlements）。
    internal static class SupporterTrialManager {
        internal const int TrialDurationSeconds=300;
        internal const int MaxTrialsPerDay=1;
        internal const int MaxLifetimeTrials=3;
        internal const int ClaimGraceSeconds=900;
        internal const int ClockRollbackToleranceSeconds=300;
        internal const string SessionKindTrial="trial";
        internal const string SessionKindGrace="grace";
        internal const string TrialFileName="supporter-trial.dat";
        const string EntropyPrefix="MyFinderDeviceBattery.SupporterTrial.v2|";

        static readonly object Gate=new object();
        static readonly System.Collections.Generic.Dictionary<string,SupporterTrialMemoryAnchor> MemoryAnchors=new System.Collections.Generic.Dictionary<string,SupporterTrialMemoryAnchor>(StringComparer.OrdinalIgnoreCase);
        static SupporterTrialLedger ledger;
        static string loadedKey;
        static bool stateLoaded;
        static long sessionMonoDeadline;
        static bool sessionSuppressed;
        static string cachedVolumeSerial;
        static int cachedAppMajor=-1;
        // 生产环境注册表锚点为进程内单例，保证缓存键稳定（避免绘制路径反复解密重载）。
        static readonly SupporterTrialRegistryAnchor ProductionRegistryAnchor=new SupporterTrialRegistryAnchor(SupporterTrialRegistryAnchor.DefaultSubKey);

        internal static string TrialFilePathOverride {get;set;}
        internal static ISupporterTrialAnchor FileAnchorOverride {get;set;}
        internal static ISupporterTrialAnchor RegistryAnchorOverride {get;set;}
        internal static Func<DateTime> UtcNowProvider {get;set;}
        internal static Func<long> MonotonicTimestampProvider {get;set;}
        internal static long MonotonicFrequencyOverride {get;set;}
        internal static string EntropySeedOverride {get;set;}
        internal static int? MajorVersionOverride {get;set;}

        [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
        static extern bool GetVolumeInformation(string rootPathName,StringBuilder volumeNameBuffer,int volumeNameSize,out uint volumeSerialNumber,out uint maximumComponentLength,out uint fileSystemFlags,StringBuilder fileSystemNameBuffer,int fileSystemNameSize);

        static DateTime NowUtc {
            get { return UtcNowProvider!=null?UtcNowProvider():DateTime.UtcNow; }
        }

        static long MonoNow() {
            return MonotonicTimestampProvider!=null?MonotonicTimestampProvider():System.Diagnostics.Stopwatch.GetTimestamp();
        }

        static long MonoFrequency {
            get { return MonotonicFrequencyOverride>0?MonotonicFrequencyOverride:System.Diagnostics.Stopwatch.Frequency; }
        }

        internal static int CurrentMajor() {
            if(MajorVersionOverride.HasValue)return Math.Max(0,MajorVersionOverride.Value);
            if(cachedAppMajor>=0)return cachedAppMajor;
            string v=AppRuntime.Version??"";
            int dot=v.IndexOf('.');
            int major;
            if(!(dot>0&&Int32.TryParse(v.Substring(0,dot),NumberStyles.Integer,CultureInfo.InvariantCulture,out major)&&major>=0))major=0;
            cachedAppMajor=major;
            return major;
        }

        static string DefaultFilePath() {
            if(!String.IsNullOrEmpty(TrialFilePathOverride))return TrialFilePathOverride;
            return Path.Combine(DeviceSettings.DataDirectory,TrialFileName);
        }

        static SupporterTrialMemoryAnchor MemoryAnchorFor(string key) {
            SupporterTrialMemoryAnchor anchor;
            if(!MemoryAnchors.TryGetValue(key,out anchor)) {
                anchor=new SupporterTrialMemoryAnchor();
                MemoryAnchors[key]=anchor;
            }
            return anchor;
        }

        static string ResolveAnchorsLocked(out ISupporterTrialAnchor fileAnchor,out ISupporterTrialAnchor regAnchor) {
            string fileKey;
            if(FileAnchorOverride!=null) {
                fileAnchor=FileAnchorOverride;
                fileKey="file-override#"+System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(FileAnchorOverride).ToString(CultureInfo.InvariantCulture);
            } else {
                string path=DefaultFilePath();
                fileAnchor=new SupporterTrialFileAnchor(path);
                fileKey="file:"+path;
            }
            if(RegistryAnchorOverride!=null) {
                regAnchor=RegistryAnchorOverride;
            } else if(FileAnchorOverride!=null||!String.IsNullOrEmpty(TrialFilePathOverride)) {
                regAnchor=MemoryAnchorFor(fileKey);
            } else {
#if MYFINDER_TESTS
                regAnchor=MemoryAnchorFor(fileKey);
#else
                regAnchor=ProductionRegistryAnchor;
#endif
            }
            return fileKey+"|reg#"+System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(regAnchor).ToString(CultureInfo.InvariantCulture)
                +"|major:"+CurrentMajor().ToString(CultureInfo.InvariantCulture)+"|seed:"+(EntropySeedOverride??"");
        }

        static string SystemVolumeSerial() {
            if(cachedVolumeSerial!=null)return cachedVolumeSerial;
            string serialText="";
            try {
                string root=Path.GetPathRoot(Environment.SystemDirectory);
                if(!String.IsNullOrEmpty(root)) {
                    uint serial,maxLen,flags;
                    if(GetVolumeInformation(root,null,0,out serial,out maxLen,out flags,null,0))serialText=serial.ToString("X8",CultureInfo.InvariantCulture);
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_trial","volume_serial_failed:"+ex.GetType().Name);
            }
            cachedVolumeSerial=serialText;
            return serialText;
        }

        static byte[] BuildEntropy() {
            string seed=EntropySeedOverride;
            if(seed==null)seed=Environment.MachineName+"|"+Environment.UserName+"|"+SystemVolumeSerial();
            return Encoding.UTF8.GetBytes(EntropyPrefix+seed);
        }

        static byte[] Protect(SupporterTrialLedger value) {
            try {
                return ProtectedData.Protect(Encoding.UTF8.GetBytes(value.Serialize()),BuildEntropy(),DataProtectionScope.CurrentUser);
            }catch(CryptographicException ex) {
                SafeDiagnostic.Transition("supporter_trial","protect_failed:"+ex.GetType().Name);
                return null;
            }
        }

        // 返回 null 表示缺失、损坏或属于其他大版本（均视为「不完整锚点」，需由另一侧自愈）。
        static SupporterTrialLedger ReadAnchorLocked(ISupporterTrialAnchor anchor,int major) {
            if(anchor==null)return null;
            byte[] enc=anchor.Read();
            if(enc==null||enc.Length<4)return null;
            try {
                byte[] raw=ProtectedData.Unprotect(enc,BuildEntropy(),DataProtectionScope.CurrentUser);
                SupporterTrialLedger parsed;
                if(!SupporterTrialLedger.TryParse(Encoding.UTF8.GetString(raw),out parsed))return null;
                return parsed.Major==major?parsed:null;
            }catch(CryptographicException ex) {
                SafeDiagnostic.Transition("supporter_trial","anchor_corrupt:"+ex.GetType().Name);
                return null;
            }
        }

        static bool PersistBothLocked(ISupporterTrialAnchor fileAnchor,ISupporterTrialAnchor regAnchor,SupporterTrialLedger value) {
            byte[] enc=Protect(value);
            if(enc==null)return false;
            bool fileOk=fileAnchor!=null&&fileAnchor.Write(enc);
            bool regOk=regAnchor!=null&&regAnchor.Write(enc);
            if(!fileOk||!regOk)SafeDiagnostic.Transition("supporter_trial","persist_partial:file="+(fileOk?"1":"0")+",reg="+(regOk?"1":"0"));
            return fileOk&&regOk;
        }

        static bool PersistLocked(SupporterTrialLedger value) {
            ISupporterTrialAnchor fileAnchor,regAnchor;
            ResolveAnchorsLocked(out fileAnchor,out regAnchor);
            return PersistBothLocked(fileAnchor,regAnchor,value);
        }

        static string TodayLocalKey() {
            return NowUtc.ToLocalTime().ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        }

        static int MaxSessionSeconds(string kind) {
            return kind==SessionKindGrace?ClaimGraceSeconds:TrialDurationSeconds;
        }

        static void EnsureLoadedLocked() {
            ISupporterTrialAnchor fileAnchor,regAnchor;
            string key=ResolveAnchorsLocked(out fileAnchor,out regAnchor);
            if(stateLoaded&&ledger!=null&&String.Equals(loadedKey,key,StringComparison.Ordinal))return;
            loadedKey=key;
            stateLoaded=true;
            sessionMonoDeadline=0;
            sessionSuppressed=false;
            int major=CurrentMajor();
            var fromFile=ReadAnchorLocked(fileAnchor,major);
            var fromReg=ReadAnchorLocked(regAnchor,major);
            var merged=SupporterTrialLedger.Merge(fromFile,fromReg);
            if(merged==null) {
                ledger=new SupporterTrialLedger {Major=major};
                return;
            }
            ledger=merged;
            string mergedText=merged.Serialize();
            bool fileStale=fromFile==null||fromFile.Serialize()!=mergedText;
            bool regStale=fromReg==null||fromReg.Serialize()!=mergedText;
            if(fileStale||regStale) {
                // 自愈：任一锚点缺失 / 损坏 / 落后时，用保守合并结果重写该锚点。
                byte[] enc=Protect(merged);
                if(enc!=null) {
                    if(fileStale&&!fileAnchor.Write(enc))SafeDiagnostic.Transition("supporter_trial","heal_file_failed");
                    if(regStale&&!regAnchor.Write(enc))SafeDiagnostic.Transition("supporter_trial","heal_reg_failed");
                    SafeDiagnostic.Transition("supporter_trial","healed:file="+(fileStale?"1":"0")+",reg="+(regStale?"1":"0"));
                }
            }
            RestoreSessionDeadlineLocked();
        }

        static void RestoreSessionDeadlineLocked() {
            sessionMonoDeadline=0;
            if(ledger==null||ledger.SessionEndUtcTicks<=0)return;
            long wallRemTicks=ledger.SessionEndUtcTicks-NowUtc.Ticks;
            if(wallRemTicks<=0)return;
            long maxTicks=TimeSpan.FromSeconds(MaxSessionSeconds(ledger.SessionKind)+5).Ticks;
            if(wallRemTicks>maxTicks) {
                // 冷启动发现剩余时长超过单次上限：时钟被回拨，忽略该会话（仅内存，不改写账本）。
                sessionSuppressed=true;
                return;
            }
            sessionMonoDeadline=MonoNow()+(long)(wallRemTicks/(double)TimeSpan.TicksPerSecond*MonoFrequency);
        }

        static int RemainingSecondsLocked() {
            if(ledger==null||sessionSuppressed||sessionMonoDeadline==0||ledger.SessionEndUtcTicks<=0)return 0;
            double wallRem=(ledger.SessionEndUtcTicks-NowUtc.Ticks)/(double)TimeSpan.TicksPerSecond;
            double monoRem=(sessionMonoDeadline-MonoNow())/(double)MonoFrequency;
            // 单调时钟兜底：运行中回拨系统时间不会延长剩余时长；系统时间前跳则保守提前结束。
            double rem=Math.Min(wallRem,monoRem);
            if(rem<=0) {
                sessionMonoDeadline=0;
                return 0;
            }
            return Math.Max(1,Math.Min(MaxSessionSeconds(ledger.SessionKind),(int)Math.Ceiling(rem)));
        }

        static bool EvaluateStartLocked(out string reason) {
            long nowTicks=NowUtc.Ticks;
            if(ledger.HighWaterUtcTicks>0&&nowTicks<ledger.HighWaterUtcTicks-TimeSpan.FromSeconds(ClockRollbackToleranceSeconds).Ticks) {
                reason="clock_rollback";
                return false;
            }
            if(ledger.UsedCount>=MaxLifetimeTrials) {
                reason="lifetime_cap";
                return false;
            }
            if(String.Equals(ledger.LastTrialDay,TodayLocalKey(),StringComparison.Ordinal)) {
                reason="daily_cap";
                return false;
            }
            reason=null;
            return true;
        }

        internal static void ResetCacheForTests() {
            lock(Gate) {
                stateLoaded=false;
                loadedKey=null;
                ledger=null;
                sessionMonoDeadline=0;
                sessionSuppressed=false;
            }
        }

        internal static void ResetMemoryAnchorsForTests() {
            lock(Gate) {
                MemoryAnchors.Clear();
                stateLoaded=false;
                loadedKey=null;
                ledger=null;
                sessionMonoDeadline=0;
                sessionSuppressed=false;
            }
        }

        internal static SupporterTrialLedger SnapshotLedgerForTests() {
            lock(Gate) {
                EnsureLoadedLocked();
                return ledger.Clone();
            }
        }

        // 画廊（荣誉卡弹窗）预览永远不限次数、不消耗试装次数。
        internal static bool CanPreviewInGallery {
            get { return true; }
        }

        internal static bool IsTrialActive {
            get { return RemainingSeconds>0; }
        }

        internal static bool IsClaimGraceActive {
            get {
                lock(Gate) {
                    EnsureLoadedLocked();
                    return RemainingSecondsLocked()>0&&ledger.SessionKind==SessionKindGrace;
                }
            }
        }

        internal static int RemainingSeconds {
            get {
                lock(Gate) {
                    EnsureLoadedLocked();
                    return RemainingSecondsLocked();
                }
            }
        }

        internal static int RemainingLifetimeTrials {
            get {
                lock(Gate) {
                    EnsureLoadedLocked();
                    return Math.Max(0,MaxLifetimeTrials-ledger.UsedCount);
                }
            }
        }

        internal static bool ClaimGraceUsed {
            get {
                lock(Gate) {
                    EnsureLoadedLocked();
                    return ledger.ClaimGraceUsed;
                }
            }
        }

        internal static string ActiveTrialStyle {
            get {
                lock(Gate) {
                    EnsureLoadedLocked();
                    if(RemainingSecondsLocked()<=0)return "";
                    return String.IsNullOrEmpty(ledger.Style)?"gold":ledger.Style;
                }
            }
        }

        // WP-08 渲染用：实景试装徽章文案，例如「典藏试装 · 04:59」。
        internal static string FormatTrialBadgeText(int remainingSeconds) {
            int s=Math.Max(0,remainingSeconds);
            string clock=(s/60).ToString("00",CultureInfo.InvariantCulture)+":"+(s%60).ToString("00",CultureInfo.InvariantCulture);
            return AtkBatteryTray.Localization.Format("trial.badge","典藏试装 · {0}",clock);
        }

        internal static string CurrentTrialBadgeText {
            get {
                int rem=RemainingSeconds;
                return rem>0?FormatTrialBadgeText(rem):"";
            }
        }

        internal static bool CanStartTodayTrial {
            get {
                lock(Gate) {
                    EnsureLoadedLocked();
                    if(RemainingSecondsLocked()>0)return false;
                    string reason;
                    return EvaluateStartLocked(out reason);
                }
            }
        }

        internal static bool TryStartTrial(string style,out string message) {
            string clean=SupporterBadgeVerifier.NormalizeCardTheme(style);
            if(String.IsNullOrEmpty(clean))clean="gold";
            lock(Gate) {
                EnsureLoadedLocked();
                int rem=RemainingSecondsLocked();
                if(rem>0) {
                    var switched=ledger.Clone();
                    switched.Style=clean;
                    PersistLocked(switched);
                    ledger=switched;
                    message=AtkBatteryTray.Localization.Format("trial.switched","已切换典藏流光体验质感，剩余 {0} 秒",rem);
                    return true;
                }
                string reason;
                if(!EvaluateStartLocked(out reason)) {
                    if(reason=="clock_rollback")message=AtkBatteryTray.Localization.T("trial.clock_rollback","检测到系统时间早于上次典藏试装记录，请校准系统时间后再试");
                    else if(reason=="lifetime_cap")message=AtkBatteryTray.Localization.Format("trial.lifetime_cap","本大版本 {0} 次典藏试装机会已用完，赞赏即可永久常驻全部 5 套质感",MaxLifetimeTrials);
                    else message=AtkBatteryTray.Localization.T("trial.daily_cap","今日 5 分钟典藏试装已使用，赞赏即可永久常驻全部 5 套质感");
                    return false;
                }
                long nowTicks=NowUtc.Ticks;
                var next=ledger.Clone();
                next.UsedCount=ledger.UsedCount+1;
                next.LastTrialDay=TodayLocalKey();
                next.HighWaterUtcTicks=Math.Max(ledger.HighWaterUtcTicks,nowTicks);
                next.SessionEndUtcTicks=nowTicks+TimeSpan.FromSeconds(TrialDurationSeconds).Ticks;
                next.SessionKind=SessionKindTrial;
                next.Style=clean;
                if(!PersistLocked(next)) {
                    message=AtkBatteryTray.Localization.T("trial.save_failed","无法保存体验状态，请稍后重试");
                    return false;
                }
                ledger=next;
                sessionSuppressed=false;
                sessionMonoDeadline=MonoNow()+TrialDurationSeconds*MonoFrequency;
                message=AtkBatteryTray.Localization.Format("trial.started","已开启今日 5 分钟典藏试装（{0}），本大版本剩余 {1} 次",SupporterBadgeVerifier.LabelForCardTheme(clean),Math.Max(0,MaxLifetimeTrials-next.UsedCount));
                return true;
            }
        }

        // 中继确认成功（HTTP 200；中继创建工单返回 201 Created，同属成功）才计入。
        internal static bool IsRelaySuccessStatus(int httpStatus) {
            return httpStatus==200||httpStatus==201;
        }

        // 废除「提交即送 48h」：仅在附带有效付款截图且中继确认成功后，一次性授予 15 分钟登记宽限（双锚点立即写入 ClaimGraceUsed=1）。
        internal static bool TryGrantClaimPendingGrace(bool receiptImageValid,int relayHttpStatus,out string message) {
            if(!receiptImageValid) {
                message=AtkBatteryTray.Localization.T("trial.claim_grace.need_receipt","需附带有效的付款截图并提交成功后，才能开启一次性登记宽限");
                return false;
            }
            if(!IsRelaySuccessStatus(relayHttpStatus)) {
                message=AtkBatteryTray.Localization.T("trial.claim_grace.not_confirmed","登记尚未被服务确认，暂不开启登记宽限");
                return false;
            }
            lock(Gate) {
                EnsureLoadedLocked();
                if(ledger.ClaimGraceUsed) {
                    message=AtkBatteryTray.Localization.T("trial.claim_grace.used","一次性 15 分钟登记宽限已使用过，审核通过后即可永久启用典藏质感");
                    return false;
                }
                long nowTicks=NowUtc.Ticks;
                var next=ledger.Clone();
                next.ClaimGraceUsed=true;
                next.HighWaterUtcTicks=Math.Max(ledger.HighWaterUtcTicks,nowTicks);
                next.SessionEndUtcTicks=nowTicks+TimeSpan.FromSeconds(ClaimGraceSeconds).Ticks;
                next.SessionKind=SessionKindGrace;
                if(String.IsNullOrEmpty(next.Style))next.Style="gold";
                if(!PersistLocked(next)) {
                    message=AtkBatteryTray.Localization.T("trial.claim_grace.save_failed","无法保存登记宽限状态，请稍后重试");
                    return false;
                }
                ledger=next;
                sessionSuppressed=false;
                sessionMonoDeadline=MonoNow()+ClaimGraceSeconds*MonoFrequency;
                message=AtkBatteryTray.Localization.T("trial.claim_grace.granted","已开启一次性 15 分钟登记宽限体验，审核通过后感谢码会回复到「我的反馈」");
                return true;
            }
        }

        internal static void SwitchTrialStyleIfActive(string style) {
            string clean=SupporterBadgeVerifier.NormalizeCardTheme(style);
            if(String.IsNullOrEmpty(clean))return;
            lock(Gate) {
                EnsureLoadedLocked();
                if(RemainingSecondsLocked()<=0)return;
                var switched=ledger.Clone();
                switched.Style=clean;
                PersistLocked(switched);
                ledger=switched;
            }
        }

        internal static void StopTrial() {
            lock(Gate) {
                EnsureLoadedLocked();
                if(ledger.SessionEndUtcTicks<=0)return;
                bool active=RemainingSecondsLocked()>0||ledger.SessionEndUtcTicks>NowUtc.Ticks;
                sessionMonoDeadline=0;
                if(!active)return;
                long nowTicks=NowUtc.Ticks;
                var stopped=ledger.Clone();
                // 截止时间写回过去而保留今日日期与累计次数，防止通过关闭体验重复白嫖今日次数
                stopped.SessionEndUtcTicks=Math.Max(1,nowTicks-TimeSpan.TicksPerSecond);
                stopped.HighWaterUtcTicks=Math.Max(ledger.HighWaterUtcTicks,nowTicks);
                PersistLocked(stopped);
                ledger=stopped;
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

    // 付费权益唯一判定入口：只认已验签的 SupporterBadgeInfo，典藏试装 / 登记宽限状态永不参与。
    internal static class SupporterEntitlements {
        internal const int RankFree=0;
        internal const int RankSupporter=1;
        internal const int RankCoffee=2;
        internal const int RankFounder=3;

        internal static int TierRank(string tierCode) {
            string t=(tierCode??"").Trim().ToLowerInvariant();
            if(t=="founder")return RankFounder;
            if(t=="coffee")return RankCoffee;
            if(t=="supporter"||t=="basic"||t=="sponsor")return RankSupporter;
            return RankFree;
        }

        internal static int TierRank(SupporterBadgeInfo badge) {
            return badge==null?RankFree:TierRank(badge.TierCode);
        }

        internal static string TierCodeForRank(int rank) {
            if(rank>=RankFounder)return "founder";
            if(rank>=RankCoffee)return "coffee";
            if(rank>=RankSupporter)return "supporter";
            return "free";
        }

        internal static string UnlockBadgeText(int requiredRank) {
            if(requiredRank>=RankFounder)return "曜金独占"; // hygiene:allow-cjk
            if(requiredRank>=RankCoffee)return "咖啡解锁"; // hygiene:allow-cjk
            if(requiredRank>=RankSupporter)return "支持者解锁"; // hygiene:allow-cjk
            return "";
        }

        internal static bool HasTier(SupporterBadgeInfo badge,int requiredRank) {
            return TierRank(badge)>=requiredRank;
        }

        internal static bool CanExportWatermarkFreeHdPoster(SupporterBadgeInfo badge) {
            return badge!=null;
        }

        internal static bool CanUseCoffeePosterStamp(SupporterBadgeInfo badge) {
            return TierRank(badge)>=RankCoffee;
        }

        internal static bool CanUseFounderWaxSealStamp(SupporterBadgeInfo badge) {
            return TierRank(badge)>=RankFounder;
        }

        internal static bool CanUseR2DirectUpdate(SupporterBadgeInfo badge) {
            return badge!=null&&badge.CanDirectUpdate;
        }

        internal static bool CanRequestVipQqJoinCode(SupporterBadgeInfo badge) {
            return badge!=null&&!String.IsNullOrWhiteSpace(badge.TierCode);
        }
    }

    // 不可逆匿名本机标识（仅向激活服务端发送单向 SHA-256 哈希，不采集或上传原始硬件序列号）
    internal static class SupporterDeviceIdentity {
        [System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
        static extern bool GetVolumeInformation(string rootPathName,StringBuilder volumeNameBuffer,int volumeNameSize,out uint volumeSerialNumber,out uint maximumComponentLength,out uint fileSystemFlags,StringBuilder fileSystemNameBuffer,int fileSystemNameSize);

        static readonly object Gate=new object();
        static string cachedDeviceId;
        internal static Func<string> DeviceIdProviderOverride {get;set;}

        internal static string CurrentDeviceId {
            get {
                var overrideFn=DeviceIdProviderOverride;
                if(overrideFn!=null) {
                    string val=(overrideFn()??"").Trim().ToLowerInvariant();
                    return Regex.IsMatch(val,@"\A[0-9a-f]{64}\z")?val:"";
                }
                lock(Gate) {
                    if(!String.IsNullOrEmpty(cachedDeviceId))return cachedDeviceId;
                    cachedDeviceId=ComputeMachineHash();
                    return cachedDeviceId;
                }
            }
        }

        static string ComputeMachineHash() {
            string machineGuid="";
            string volSerial="";
            try {
                using(var hklm=Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine,Microsoft.Win32.RegistryView.Registry64))
                using(var key=hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography")) {
                    if(key!=null) {
                        object raw=key.GetValue("MachineGuid");
                        if(raw is string)machineGuid=((string)raw).Trim();
                    }
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_device","machine_guid_err:"+ex.GetType().Name);
            }
            try {
                string sysRoot=Path.GetPathRoot(Environment.SystemDirectory);
                if(!String.IsNullOrEmpty(sysRoot)) {
                    uint serial;uint maxComp;uint flags;
                    if(GetVolumeInformation(sysRoot,null,0,out serial,out maxComp,out flags,null,0)) {
                        volSerial=serial.ToString("x8",CultureInfo.InvariantCulture);
                    }
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_device","vol_serial_err:"+ex.GetType().Name);
            }
            string seed="MyFinderDeviceBattery.Device.v1|"+machineGuid+"|"+volSerial;
            if(String.IsNullOrEmpty(machineGuid)&&String.IsNullOrEmpty(volSerial)) {
                seed+="|"+Environment.MachineName+"|"+Environment.UserName;
            }
            return SupporterBadgeVerifier.ComputeTokenSha256Hex(seed);
        }
    }

    // 激活票据离线验签器（独立于更新主公钥与赞赏发码子公钥，确保设备绑定票据不可伪造或跨机复用）
    internal static class SupporterActivationLeaseVerifier {
        internal const string LeasePrefix="MF-LEASE1.";
        internal const string LeaseKeyId="lease-2026";
        internal const int MaxLeaseLength=2048;
        internal const string LeasePublicKeyXml=@"<RSAKeyValue><Modulus>qFmTIP14x6rTFJQ5f4izGvWuOWa9OP5xtPQBa357qvgNy1FHN4yIpj1b8MYmYH1JuRyxWaXTiNDqqbKaovRfHtxej/uTqj6N5uEWWGdKIWRXdIYMi2P0f+5fUEH0mcE7+W6alSEeXwKskaXX6rItKhLBRmozyuiPNRmwltw/z5+YBnGIHBYgR74s8DXpVcwbyqO82ddcgeETURJX1zZ/VUPDnrTH26+Ae2MPc5cDUlFIW68/7kWgU+QFVuH7mGCkvXlFbCWsPLmfXtQmqFZ9RGspv6VADb05CHzmxjrLSYNTzQUNr/7ewPag/iZyyk4NQHi3/GSiemQEzkgOFeYZYw==</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";

        internal static string LeasePublicKeyOverride {get;set;}

        internal static bool TryVerifyForTokenAndDevice(string rawLease,string normalizedToken,string expectedDeviceId,out SupporterActivationLeaseInfo leaseInfo,out string error) {
            leaseInfo=null;
            error=null;
            if(String.IsNullOrWhiteSpace(rawLease)) {
                error="本机尚未完成设备激活绑定。";
                return false;
            }
            string clean=Regex.Replace(rawLease,@"\s+","");
            if(clean.Length>MaxLeaseLength||!clean.StartsWith(LeasePrefix,StringComparison.Ordinal)) {
                error="本地激活票据格式无效。";
                return false;
            }
            string rest=clean.Substring(LeasePrefix.Length);
            int dot=rest.IndexOf('.');
            if(dot<=0||dot==rest.Length-1||rest.IndexOf('.',dot+1)>=0) {
                error="本地激活票据不完整。";
                return false;
            }
            byte[] payloadBytes;
            byte[] sigBytes;
            if(!SupporterBadgeVerifier.TryDecodeBase64UrlSegment(rest.Substring(0,dot),1024,out payloadBytes)||
               !SupporterBadgeVerifier.TryDecodeBase64UrlSegment(rest.Substring(dot+1),1024,out sigBytes)) {
                error="本地激活票据编码无效。";
                return false;
            }
            bool hasOverride=!String.IsNullOrWhiteSpace(LeasePublicKeyOverride);
            string pubXml=hasOverride?LeasePublicKeyOverride:LeasePublicKeyXml;
            string leaseCacheKey=clean+"\n"+pubXml+"\n"+(normalizedToken??"")+"\n"+(expectedDeviceId??"");
            lock(LeaseVerifyCacheGate) {
                SupporterActivationLeaseInfo cachedLease;
                if(LeaseVerifyCache.TryGetValue(leaseCacheKey,out cachedLease)) {
                    leaseInfo=cachedLease;
                    return true;
                }
            }
            try {
                using(var rsa=new RSACryptoServiceProvider()) {
                    rsa.PersistKeyInCsp=false;
                    rsa.FromXmlString(pubXml);
                    if(!rsa.VerifyData(payloadBytes,CryptoConfig.MapNameToOID("SHA256"),sigBytes)) {
                        error="本地激活票据签名无效。";
                        return false;
                    }
                }
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_lease","verify_failed:"+ex.GetType().Name);
                error="本地激活票据验签失败。";
                return false;
            }
            SupporterActivationLeasePayload payload;
            try {
                payload=UpdateJson.Read<SupporterActivationLeasePayload>(payloadBytes);
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_lease","parse_failed:"+ex.GetType().Name);
                error="本地激活票据解析失败。";
                return false;
            }
            if(payload==null||payload.Version!=1||!String.Equals(payload.AppId,UpdateTrust.AppId,StringComparison.Ordinal)) {
                error="本地激活票据版本或应用不匹配。";
                return false;
            }
            if(!hasOverride&&!String.Equals(payload.KeyId,LeaseKeyId,StringComparison.OrdinalIgnoreCase)) {
                error="本地激活票据密钥标识不匹配。";
                return false;
            }
            string expectedTokenHash=SupporterBadgeVerifier.ComputeTokenSha256Hex(normalizedToken);
            if(String.IsNullOrEmpty(expectedTokenHash)||!String.Equals(payload.TokenHash,expectedTokenHash,StringComparison.OrdinalIgnoreCase)) {
                error="本地激活票据与当前感谢码不匹配。";
                return false;
            }
            if(String.IsNullOrEmpty(expectedDeviceId)||!String.Equals(payload.DeviceId,expectedDeviceId,StringComparison.OrdinalIgnoreCase)) {
                error="本地激活票据与当前设备不匹配。";
                return false;
            }
            leaseInfo=new SupporterActivationLeaseInfo(payload.TokenHash,payload.DeviceId,payload.Tier,payload.MaxDevices,payload.UsedDevices,payload.BoundAt);
            lock(LeaseVerifyCacheGate) {
                if(LeaseVerifyCache.Count>=MaxLeaseVerifyCacheEntries)LeaseVerifyCache.Clear();
                LeaseVerifyCache[leaseCacheKey]=leaseInfo;
            }
            return true;
        }
        static readonly object LeaseVerifyCacheGate=new object();
        static readonly System.Collections.Generic.Dictionary<string,SupporterActivationLeaseInfo> LeaseVerifyCache=new System.Collections.Generic.Dictionary<string,SupporterActivationLeaseInfo>(StringComparer.Ordinal);
        const int MaxLeaseVerifyCacheEntries=8;
    }

    // 支持者联网 POST 共用助手：启动 TLS 1.2/1.3、关闭 CRL 阻塞与 Expect:100-continue、瞬态错误自动重试并细分网络诊断。
    internal static class SupporterHttpHelper {
        internal const int DefaultMaxTransientRetries=2;
        static int retryDelayMs=600;
        internal static int RetryDelayMs {
            get { return retryDelayMs; }
            set { retryDelayMs=value<0?0:value; }
        }

        internal static bool IsTransientStatus(System.Net.WebExceptionStatus status) {
            return status==System.Net.WebExceptionStatus.Timeout
                ||status==System.Net.WebExceptionStatus.ConnectFailure
                ||status==System.Net.WebExceptionStatus.ConnectionClosed
                ||status==System.Net.WebExceptionStatus.ReceiveFailure
                ||status==System.Net.WebExceptionStatus.SendFailure
                ||status==System.Net.WebExceptionStatus.KeepAliveFailure
                ||status==System.Net.WebExceptionStatus.PipelineFailure
                ||status==System.Net.WebExceptionStatus.SecureChannelFailure
                ||status==System.Net.WebExceptionStatus.NameResolutionFailure
                ||status==System.Net.WebExceptionStatus.TrustFailure;
        }

        internal static bool IsTransientHttpCode(int statusCode) {
            return statusCode==502||statusCode==503||statusCode==504||statusCode==520||statusCode==521||statusCode==522||statusCode==523||statusCode==524;
        }

        internal static SupporterActivationHttpResponse SendJsonPost(string url,string jsonBody,int timeoutMs,int maxResponseBytes,string diagnosticScope,Func<string,string,SupporterActivationHttpResponse> transportOverride,out System.Net.WebExceptionStatus? lastNetStatus,out string lastErrorType) {
            lastNetStatus=null;
            lastErrorType=null;
            UpdateHttp.ConfigureTls();
            byte[] payload=Encoding.UTF8.GetBytes(jsonBody??"{}");
            string[] routes=UpdateTrust.ResolveSupporterFailoverUrls(url);
            SupporterActivationHttpResponse lastTransientHttp=null;
            for(int r=0;r<routes.Length;r++) {
                string targetUrl=routes[r];
                bool hasNextRoute=r+1<routes.Length;
                int maxAttempts=hasNextRoute?1:DefaultMaxTransientRetries;
                for(int attempt=0;attempt<=maxAttempts;attempt++) {
                    try {
                        if(transportOverride!=null) {
                            var overridden=transportOverride(targetUrl,jsonBody);
                            if(overridden==null) {
                                if(hasNextRoute)break;
                                return null;
                            }
                            if(hasNextRoute&&IsTransientHttpCode(overridden.StatusCode)) {
                                lastTransientHttp=overridden;
                                break;
                            }
                            return overridden;
                        }
                        var req=(System.Net.HttpWebRequest)System.Net.WebRequest.Create(targetUrl);
                        req.Method="POST";
                        req.Timeout=timeoutMs;
                        req.ReadWriteTimeout=timeoutMs;
                        req.AllowAutoRedirect=false;
                        req.UserAgent="MyFinderDeviceBattery/"+AppRuntime.Version;
                        req.UseDefaultCredentials=false;
                        req.Credentials=null;
                        req.AutomaticDecompression=System.Net.DecompressionMethods.None;
                        req.ServicePoint.Expect100Continue=false;
                        if(attempt>0||r>0)req.KeepAlive=false;
                        req.ContentType="application/json; charset=utf-8";
                        req.Accept="application/json";
                        req.ContentLength=payload.Length;
                        using(var reqStream=req.GetRequestStream()) {
                            reqStream.Write(payload,0,payload.Length);
                        }
                        using(var resp=(System.Net.HttpWebResponse)req.GetResponse()) {
                            return new SupporterActivationHttpResponse((int)resp.StatusCode,ReadBoundedText(resp.GetResponseStream(),maxResponseBytes));
                        }
                    }catch(System.Net.WebException wex) {
                        var errResp=wex.Response as System.Net.HttpWebResponse;
                        if(errResp!=null) {
                            using(errResp) {
                                var httpRes=new SupporterActivationHttpResponse((int)errResp.StatusCode,ReadBoundedText(errResp.GetResponseStream(),maxResponseBytes));
                                if(hasNextRoute&&IsTransientHttpCode(httpRes.StatusCode)) {
                                    lastTransientHttp=httpRes;
                                    SafeDiagnostic.Transition(diagnosticScope,"http_failover:"+httpRes.StatusCode+":r"+r);
                                    break;
                                }
                                return httpRes;
                            }
                        }
                        lastNetStatus=wex.Status;
                        lastErrorType=wex.GetType().Name;
                        SafeDiagnostic.Transition(diagnosticScope,"net_err:"+wex.Status+":r"+r+":a"+attempt);
                        if(!IsTransientStatus(wex.Status))return null;
                        if(attempt>=maxAttempts) {
                            if(hasNextRoute)break;
                            return lastTransientHttp;
                        }
                        int waitMs=retryDelayMs*(attempt+1);
                        if(waitMs>0)System.Threading.Thread.Sleep(waitMs);
                    }catch(Exception ex) {
                        lastErrorType=ex.GetType().Name;
                        SafeDiagnostic.Transition(diagnosticScope,"http_err:"+ex.GetType().Name+":r"+r+":a"+attempt);
                        if(hasNextRoute)break;
                        return lastTransientHttp;
                    }
                }
            }
            return lastTransientHttp;
        }

        internal static string FormatNetworkError(string serviceLabel,System.Net.WebExceptionStatus? status,string errorType) {
            if(!status.HasValue) {
                return "无法连接"+serviceLabel+"（fb.ugnas.cc / myfinder-fb.pages.dev），请检查网络后重试。";
            }
            var st=status.Value;
            if(st==System.Net.WebExceptionStatus.SecureChannelFailure||st==System.Net.WebExceptionStatus.TrustFailure) {
                return "无法与"+serviceLabel+"（fb.ugnas.cc / myfinder-fb.pages.dev）建立安全连接（TLS 握手失败），请检查系统时间或代理/安全软件 HTTPS 扫描设置后重试。";
            }
            if(st==System.Net.WebExceptionStatus.Timeout) {
                return "连接"+serviceLabel+"（fb.ugnas.cc / myfinder-fb.pages.dev）超时，请检查当前网络后重试。";
            }
            if(st==System.Net.WebExceptionStatus.NameResolutionFailure) {
                return "无法解析"+serviceLabel+"域名（fb.ugnas.cc / myfinder-fb.pages.dev），请检查 DNS 或网络连接后重试。";
            }
            if(st==System.Net.WebExceptionStatus.ProxyNameResolutionFailure) {
                return "系统代理异常，无法访问"+serviceLabel+"（fb.ugnas.cc / myfinder-fb.pages.dev），请检查代理设置后重试。";
            }
            return "无法连接"+serviceLabel+"（fb.ugnas.cc / myfinder-fb.pages.dev，状态："+st+"），请检查网络后重试。";
        }

        static string ReadBoundedText(Stream stream,int maxResponseBytes) {
            if(stream==null)return "";
            using(var ms=new MemoryStream()) {
                byte[] buf=new byte[2048];
                int read;
                while((read=stream.Read(buf,0,buf.Length))>0) {
                    if(ms.Length+read>maxResponseBytes)break;
                    ms.Write(buf,0,read);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }

    // 方案 A：首次联网绑定设备并签发本地离线票据；支持每 90 天自助换机解绑 1 次。
    internal static class SupporterActivationClient {
        internal const int TimeoutMs=15000;
        internal const int MaxResponseBytes=16384;
        internal static Func<string,string,SupporterActivationHttpResponse> TransportOverride {get;set;}

        internal static SupporterActivationResult Activate(string normalizedToken,string deviceId=null) {
            string cleanToken=SupporterBadgeVerifier.NormalizeTokenInput(normalizedToken);
            string devId=String.IsNullOrWhiteSpace(deviceId)?SupporterDeviceIdentity.CurrentDeviceId:deviceId.Trim().ToLowerInvariant();
            if(String.IsNullOrEmpty(cleanToken)||String.IsNullOrEmpty(devId)) {
                return new SupporterActivationResult(false,null,0,0,false,false,"invalid","感谢码或本机标识无效，无法完成激活。");
            }
            var reqDto=new SupporterActivationRequestDto {Schema=1,Token=cleanToken,DeviceId=devId};
            string bodyJson=SerializeRequest(reqDto);
            System.Net.WebExceptionStatus? netStatus;
            string errType;
            var resp=SupporterHttpHelper.SendJsonPost(UpdateTrust.SupporterActivateUrl,bodyJson,TimeoutMs,MaxResponseBytes,"supporter_activation",TransportOverride,out netStatus,out errType);
            if(resp==null) {
                return new SupporterActivationResult(false,null,0,0,false,false,"network",SupporterHttpHelper.FormatNetworkError("激活服务器",netStatus,errType));
            }
            var dto=ParseResponse(resp.Body);
            if(resp.StatusCode==200&&dto!=null&&!String.IsNullOrWhiteSpace(dto.Lease)) {
                SupporterActivationLeaseInfo leaseInfo;
                string leaseErr;
                if(!SupporterActivationLeaseVerifier.TryVerifyForTokenAndDevice(dto.Lease,cleanToken,devId,out leaseInfo,out leaseErr)) {
                    return new SupporterActivationResult(false,null,0,0,false,false,"invalid_lease",leaseErr??"激活服务端返回了无效票据。");
                }
                return new SupporterActivationResult(true,Regex.Replace(dto.Lease,@"\s+",""),dto.UsedDevices,dto.MaxDevices,dto.AlreadyBound,false,"","激活成功，已绑定本机（"+dto.UsedDevices+"/"+dto.MaxDevices+" 台）。",
                    dto.Offline2fa!=null?(dto.Offline2fa.Tag??"").Trim().ToUpperInvariant():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.Secret??"").Trim().ToUpperInvariant():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.GroupId??"").Trim():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.GroupName??"").Trim():null);
            }
            return MapError(resp.StatusCode,dto);
        }

        internal static SupporterActivationResult Deactivate(string normalizedToken,string deviceId=null) {
            string cleanToken=SupporterBadgeVerifier.NormalizeTokenInput(normalizedToken);
            string devId=String.IsNullOrWhiteSpace(deviceId)?SupporterDeviceIdentity.CurrentDeviceId:deviceId.Trim().ToLowerInvariant();
            if(String.IsNullOrEmpty(cleanToken)||String.IsNullOrEmpty(devId)) {
                return new SupporterActivationResult(false,null,0,0,false,false,"invalid","感谢码或本机标识无效，无法解绑。");
            }
            var reqDto=new SupporterActivationRequestDto {Schema=1,Token=cleanToken,DeviceId=devId};
            string bodyJson=SerializeRequest(reqDto);
            System.Net.WebExceptionStatus? netStatus;
            string errType;
            var resp=SupporterHttpHelper.SendJsonPost(UpdateTrust.SupporterDeactivateUrl,bodyJson,TimeoutMs,MaxResponseBytes,"supporter_activation",TransportOverride,out netStatus,out errType);
            if(resp==null) {
                return new SupporterActivationResult(false,null,0,0,false,false,"network",SupporterHttpHelper.FormatNetworkError("激活服务器",netStatus,errType));
            }
            var dto=ParseResponse(resp.Body);
            if(resp.StatusCode==200&&dto!=null) {
                string msg=dto.Unbound
                    ?("已解绑本机，当前占用名额 "+dto.UsedDevices+"/"+dto.MaxDevices+" 台。")
                    :"本机当前未占用绑定名额，已清除本地记录。";
                return new SupporterActivationResult(true,null,dto.UsedDevices,dto.MaxDevices,false,dto.Unbound,"",msg);
            }
            return MapError(resp.StatusCode,dto);
        }

        static SupporterActivationResult MapError(int statusCode,SupporterActivationResponseDto dto) {
            string code=dto!=null?(dto.Error??"").Trim().ToLowerInvariant():"";
            if(code=="device_limit_reached") {
                int used=dto!=null?dto.UsedDevices:0;
                int max=dto!=null?dto.MaxDevices:0;
                return new SupporterActivationResult(false,null,used,max,false,false,code,"该感谢码已达设备绑定上限（"+used+"/"+max+" 台）。请先在旧电脑点击「解绑本机」释放名额，或联系维护者协助重置。");
            }
            if(code=="unbind_cooldown") {
                int days=dto!=null&&dto.RetryAfterDays>0?dto.RetryAfterDays:90;
                return new SupporterActivationResult(false,null,0,0,false,false,code,"距离上次换机解绑未满 90 天冷却期，请 "+days+" 天后再试（或联系维护者协助重置）。");
            }
            if(code=="revoked") {
                return new SupporterActivationResult(false,null,0,0,false,false,code,"该感谢码已被停用，如有疑问请联系维护者核实。");
            }
            if(code=="rate_limited"||statusCode==429) {
                return new SupporterActivationResult(false,null,0,0,false,false,"rate_limited","操作过于频繁，请稍后再试。");
            }
            if(code=="lease_unavailable"||statusCode==503) {
                return new SupporterActivationResult(false,null,0,0,false,false,"lease_unavailable","激活服务暂不可用，请稍后重试。");
            }
            if(statusCode==401||code=="invalid_token"||code=="unauthorized") {
                return new SupporterActivationResult(false,null,0,0,false,false,"invalid_token","感谢码校验未通过，请核对是否原样完整复制。");
            }
            return new SupporterActivationResult(false,null,0,0,false,false,String.IsNullOrEmpty(code)?"http_"+statusCode:code,"激活请求未通过（HTTP "+statusCode+"），请稍后重试。");
        }

        static string SerializeRequest(SupporterActivationRequestDto dto) {
            using(var ms=new MemoryStream()) {
                var ser=new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(SupporterActivationRequestDto));
                ser.WriteObject(ms,dto);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static SupporterActivationResponseDto ParseResponse(string body) {
            if(String.IsNullOrWhiteSpace(body))return null;
            try {
                return UpdateJson.Read<SupporterActivationResponseDto>(Encoding.UTF8.GetBytes(body));
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_activation","parse_err:"+ex.GetType().Name);
                return null;
            }
        }
    }

    [DataContract] internal sealed class SupporterQqJoinCodeRequestDto {
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="token")] public string Token {get;set;}
        [DataMember(Name="deviceId")] public string DeviceId {get;set;}
        [DataMember(Name="qqNumber")] public string QqNumber {get;set;}
    }

    [DataContract] internal sealed class SupporterQqJoinCodeResponseDto {
        [DataMember(Name="schema",EmitDefaultValue=false)] public int Schema {get;set;}
        [DataMember(Name="groupId",EmitDefaultValue=false)] public string GroupId {get;set;}
        [DataMember(Name="groupName",EmitDefaultValue=false)] public string GroupName {get;set;}
        [DataMember(Name="joinCode",EmitDefaultValue=false)] public string JoinCode {get;set;}
        [DataMember(Name="qqNumber",EmitDefaultValue=false)] public string QqNumber {get;set;}
        [DataMember(Name="tier",EmitDefaultValue=false)] public string Tier {get;set;}
        [DataMember(Name="tierLabel",EmitDefaultValue=false)] public string TierLabel {get;set;}
        [DataMember(Name="nick",EmitDefaultValue=false)] public string Nickname {get;set;}
        [DataMember(Name="expiresAt",EmitDefaultValue=false)] public string ExpiresAt {get;set;}
        [DataMember(Name="ttlSeconds",EmitDefaultValue=false)] public int TtlSeconds {get;set;}
        [DataMember(Name="alreadyBound",EmitDefaultValue=false)] public bool AlreadyBound {get;set;}
        [DataMember(Name="reboundBeforeJoin",EmitDefaultValue=false)] public bool ReboundBeforeJoin {get;set;}
        [DataMember(Name="error",EmitDefaultValue=false)] public string Error {get;set;}
        [DataMember(Name="maskedQq",EmitDefaultValue=false)] public string MaskedQq {get;set;}
        [DataMember(Name="offline2fa",EmitDefaultValue=false)] public SupporterOffline2faDto Offline2fa {get;set;}
    }

    internal sealed class SupporterQqJoinCodeResult {
        internal readonly bool Success;
        internal readonly string GroupId;
        internal readonly string GroupName;
        internal readonly string JoinCode;
        internal readonly string QqNumber;
        internal readonly string TierLabel;
        internal readonly string ExpiresAt;
        internal readonly int TtlSeconds;
        internal readonly bool AlreadyBound;
        internal readonly bool ReboundBeforeJoin;
        internal readonly string ErrorCode;
        internal readonly string Message;
        internal readonly string Offline2faTag;
        internal readonly string Offline2faSecret;
        internal readonly string Offline2faGroupId;
        internal readonly string Offline2faGroupName;
        internal SupporterQqJoinCodeResult(bool success,string groupId,string groupName,string joinCode,string qqNumber,string tierLabel,string expiresAt,int ttlSeconds,bool alreadyBound,string errorCode,string message,bool reboundBeforeJoin=false,string offline2faTag=null,string offline2faSecret=null,string offline2faGroupId=null,string offline2faGroupName=null) {
            Success=success;
            GroupId=groupId??"";
            GroupName=groupName??"";
            JoinCode=joinCode??"";
            QqNumber=qqNumber??"";
            TierLabel=tierLabel??"";
            ExpiresAt=expiresAt??"";
            TtlSeconds=ttlSeconds;
            AlreadyBound=alreadyBound;
            ReboundBeforeJoin=reboundBeforeJoin;
            ErrorCode=errorCode??"";
            Message=message??"";
            Offline2faTag=offline2faTag??"";
            Offline2faSecret=offline2faSecret??"";
            Offline2faGroupId=offline2faGroupId??"";
            Offline2faGroupName=offline2faGroupName??"";
        }
    }

    // 支持者 VIP QQ 群一次性进群口令客户端（服务端验签支持者感谢码后返回群号与预绑 QQ 的短口令）。
    internal static class SupporterQqJoinClient {
        internal const int TimeoutMs=15000;
        internal const int MaxResponseBytes=16384;
        internal static Func<string,string,SupporterActivationHttpResponse> TransportOverride {get;set;}

        internal static bool IsValidQqNumber(string raw) {
            if(String.IsNullOrWhiteSpace(raw))return false;
            return Regex.IsMatch(raw.Trim(),@"\A[1-9][0-9]{4,11}\z");
        }

        internal static SupporterQqJoinCodeResult RequestJoinCode(string normalizedToken,string qqNumber,string deviceId=null) {
            string cleanToken=SupporterBadgeVerifier.NormalizeTokenInput(normalizedToken);
            string cleanQq=(qqNumber??"").Trim();
            if(String.IsNullOrEmpty(cleanToken)) {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,"invalid_token","感谢码无效，请重新激活后再试。");
            }
            if(!IsValidQqNumber(cleanQq)) {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,"invalid_qq","请输入正确的 QQ 号（5–12 位纯数字，不以 0 开头）。");
            }
            string devId=deviceId!=null?deviceId.Trim().ToLowerInvariant():SupporterDeviceIdentity.CurrentDeviceId;
            var reqDto=new SupporterQqJoinCodeRequestDto {Schema=1,Token=cleanToken,DeviceId=devId??"",QqNumber=cleanQq};
            string bodyJson=SerializeRequest(reqDto);
            System.Net.WebExceptionStatus? netStatus;
            string errType;
            var resp=SupporterHttpHelper.SendJsonPost(UpdateTrust.SupporterQqJoinCodeUrl,bodyJson,TimeoutMs,MaxResponseBytes,"supporter_qq",TransportOverride,out netStatus,out errType);
            if(resp==null) {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,"network",SupporterHttpHelper.FormatNetworkError("支持者验证服务",netStatus,errType));
            }
            var dto=ParseResponse(resp.Body);
            if(resp.StatusCode==200&&dto!=null&&!String.IsNullOrWhiteSpace(dto.GroupId)&&!String.IsNullOrWhiteSpace(dto.JoinCode)) {
                int mins=dto.TtlSeconds>0?Math.Max(1,(int)Math.Ceiling(dto.TtlSeconds/60.0)):30;
                string msg=dto.ReboundBeforeJoin
                    ?("已将绑定 QQ 更正为 "+cleanQq+"（旧口令已作废），请在 "+mins+" 分钟内用该 QQ 申请加群。")
                    :(dto.AlreadyBound
                        ?("已为你重新签发进群口令（旧口令已作废），请在 "+mins+" 分钟内申请加群。")
                        :("已获取 VIP 群号与一次性进群口令，请在 "+mins+" 分钟内申请加群。"));
                return new SupporterQqJoinCodeResult(true,dto.GroupId.Trim(),(dto.GroupName??"").Trim(),dto.JoinCode.Trim(),cleanQq,(dto.TierLabel??"").Trim(),(dto.ExpiresAt??"").Trim(),dto.TtlSeconds,dto.AlreadyBound,"",msg,dto.ReboundBeforeJoin,
                    dto.Offline2fa!=null?(dto.Offline2fa.Tag??"").Trim().ToUpperInvariant():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.Secret??"").Trim().ToUpperInvariant():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.GroupId??"").Trim():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.GroupName??"").Trim():null);
            }
            return MapError(resp.StatusCode,dto);
        }

        static SupporterQqJoinCodeResult MapError(int statusCode,SupporterQqJoinCodeResponseDto dto) {
            string code=dto!=null?(dto.Error??"").Trim().ToLowerInvariant():"";
            if(code=="tier_required") {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,code,"当前感谢码档位暂不支持加入 VIP 支持者群，请检查感谢码状态或联系维护者。");
            }
            if(code=="qq_already_bound") {
                string masked=dto!=null&&!String.IsNullOrWhiteSpace(dto.MaskedQq)?("（"+dto.MaskedQq.Trim()+"）"):"";
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,code,"该感谢码已关联 QQ 号"+masked+"。若该 QQ 尚未入群但刚提交过申请，请等待 5 分钟后再更正；如已入群，退群重进请使用原绑定 QQ 号重新取码；确需人工换绑请联系维护者。");
            }
            if(code=="device_not_bound") {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,code,"当前设备尚未完成感谢码激活绑定，请先在客户端完成激活后再获取进群口令。");
            }
            if(code=="revoked") {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,code,"该感谢码已被停用，如有疑问请联系维护者核实。");
            }
            if(code=="invalid_qq") {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,code,"请输入正确的 QQ 号（5–12 位纯数字，不以 0 开头）。");
            }
            if(code=="rate_limited"||statusCode==429) {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,"rate_limited","获取进群口令过于频繁，请稍后再试。");
            }
            if(code=="qq_vip_unavailable"||statusCode==503) {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,"qq_vip_unavailable","VIP 群验证服务暂不可用，请稍后重试。");
            }
            if(statusCode==401||code=="invalid_token"||code=="unauthorized") {
                return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,"invalid_token","感谢码校验未通过，请核对是否原样完整复制。");
            }
            return new SupporterQqJoinCodeResult(false,"","","","","","",0,false,String.IsNullOrEmpty(code)?"http_"+statusCode:code,"获取进群口令未通过（HTTP "+statusCode+"），请稍后重试。");
        }

        static string SerializeRequest(SupporterQqJoinCodeRequestDto dto) {
            using(var ms=new MemoryStream()) {
                var ser=new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(SupporterQqJoinCodeRequestDto));
                ser.WriteObject(ms,dto);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static SupporterQqJoinCodeResponseDto ParseResponse(string body) {
            if(String.IsNullOrWhiteSpace(body))return null;
            try {
                return UpdateJson.Read<SupporterQqJoinCodeResponseDto>(Encoding.UTF8.GetBytes(body));
            }catch(Exception ex) {
                SafeDiagnostic.Transition("supporter_qq","parse_err:"+ex.GetType().Name);
                return null;
            }
        }
    }

    [DataContract] internal sealed class SupporterClaimVaultRequestDto {
        [DataMember(Name="schema")] public int Schema=1;
        [DataMember(Name="number")] public long Number;
        [DataMember(Name="replyKey")] public string ReplyKey;
    }

    [DataContract] internal sealed class SupporterClaimVaultResponseDto {
        [DataMember(Name="schema")] public int Schema;
        [DataMember(Name="number")] public long Number;
        [DataMember(Name="token")] public string Token;
        [DataMember(Name="tier")] public string Tier;
        [DataMember(Name="nick")] public string Nick;
        [DataMember(Name="error")] public string Error;
        [DataMember(Name="offline2fa",EmitDefaultValue=false)] public SupporterOffline2faDto Offline2fa;
    }

    internal sealed class SupporterClaimVaultResult {
        internal readonly bool Success;
        internal readonly string Token;
        internal readonly string Tier;
        internal readonly string Nick;
        internal readonly string ErrorCode;
        internal readonly string Message;
        internal readonly string Offline2faTag;
        internal readonly string Offline2faSecret;
        internal readonly string Offline2faGroupId;
        internal readonly string Offline2faGroupName;
        internal SupporterClaimVaultResult(bool success,string token,string tier,string nick,string errorCode,string message,string offline2faTag=null,string offline2faSecret=null,string offline2faGroupId=null,string offline2faGroupName=null) {
            Success=success;Token=token??"";Tier=tier??"";Nick=nick??"";ErrorCode=errorCode??"";Message=message??"";
            Offline2faTag=offline2faTag??"";Offline2faSecret=offline2faSecret??"";Offline2faGroupId=offline2faGroupId??"";Offline2faGroupName=offline2faGroupName??"";
        }
    }

    // 私密感谢码领取保险库客户端（P0-1：仅凭本机专属 replyKey 取回令牌，公开 GitHub Issue 不再出现明文）。
    internal static class SupporterClaimVaultClient {
        internal const int TimeoutMs=15000;
        internal const int MaxResponseBytes=16384;
        internal static Func<string,string,SupporterActivationHttpResponse> TransportOverride {get;set;}

        internal static SupporterClaimVaultResult FetchToken(long issueNumber,string replyKey) {
            if(issueNumber<=0||String.IsNullOrWhiteSpace(replyKey)) {
                return new SupporterClaimVaultResult(false,"","","","invalid","缺少本地反馈凭证，无法私密领取感谢码。");
            }
            string jsonBody;
            using(var ms=new MemoryStream()) {
                var ser=new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(SupporterClaimVaultRequestDto));
                ser.WriteObject(ms,new SupporterClaimVaultRequestDto {Schema=1,Number=issueNumber,ReplyKey=replyKey.Trim()});
                jsonBody=Encoding.UTF8.GetString(ms.ToArray());
            }
            System.Net.WebExceptionStatus? netStatus;
            string errType;
            var resp=SupporterHttpHelper.SendJsonPost(UpdateTrust.SupporterClaimVaultFetchUrl,jsonBody,TimeoutMs,MaxResponseBytes,"claim_vault",TransportOverride,out netStatus,out errType);
            if(resp==null) {
                return new SupporterClaimVaultResult(false,"","","","network",SupporterHttpHelper.FormatNetworkError("支持者领取服务",netStatus,errType));
            }
            SupporterClaimVaultResponseDto dto=null;
            if(!String.IsNullOrWhiteSpace(resp.Body)) {
                try { dto=UpdateJson.Read<SupporterClaimVaultResponseDto>(Encoding.UTF8.GetBytes(resp.Body)); }
                catch(Exception ex) { SafeDiagnostic.Transition("claim_vault","parse_err:"+ex.GetType().Name); }
            }
            if(resp.StatusCode==200&&dto!=null&&!String.IsNullOrWhiteSpace(dto.Token)) {
                return new SupporterClaimVaultResult(true,dto.Token.Trim(),(dto.Tier??"").Trim(),(dto.Nick??"").Trim(),"","已安全取回专属感谢码。",
                    dto.Offline2fa!=null?(dto.Offline2fa.Tag??"").Trim().ToUpperInvariant():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.Secret??"").Trim().ToUpperInvariant():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.GroupId??"").Trim():null,
                    dto.Offline2fa!=null?(dto.Offline2fa.GroupName??"").Trim():null);
            }
            string code=dto!=null?(dto.Error??"").Trim().ToLowerInvariant():"";
            if(code=="not_found"||resp.StatusCode==404) {
                return new SupporterClaimVaultResult(false,"","","","not_found","尚未检测到可私密领取的感谢码，请确认维护者已完成核对。");
            }
            if(code=="denied"||resp.StatusCode==403) {
                return new SupporterClaimVaultResult(false,"","","","denied","本地反馈凭证不匹配，无法领取此工单的感谢码。");
            }
            if(code=="revoked") {
                return new SupporterClaimVaultResult(false,"","","","revoked","该感谢码已被停用，如有疑问请联系维护者。");
            }
            if(resp.StatusCode==429||code=="rate_limited") {
                return new SupporterClaimVaultResult(false,"","","","rate_limited","领取尝试过于频繁，请稍后再试。");
            }
            return new SupporterClaimVaultResult(false,"","","",String.IsNullOrEmpty(code)?"http_"+resp.StatusCode:code,"私密领取感谢码未通过（HTTP "+resp.StatusCode+"），请稍后重试。");
        }
    }
}
