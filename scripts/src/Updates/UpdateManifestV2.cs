using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AtkBattery {
    [DataContract] internal sealed class UpdateMirrorEntry {
        [DataMember(Name="id")] public string Id {get;set;}
        [DataMember(Name="label")] public string Label {get;set;}
        [DataMember(Name="url")] public string Url {get;set;}
        [DataMember(Name="extract_code",EmitDefaultValue=false)] public string ExtractCode {get;set;}
    }

    [DataContract] internal sealed class UpdateSponsorPackage {
        [DataMember(Name="zip_size")] public long ZipSize {get;set;}
        [DataMember(Name="sums_size")] public long SumsSize {get;set;}
        [DataMember(Name="sig_size")] public long SigSize {get;set;}
    }

    [DataContract] internal sealed class UpdateMirrorChannel {
        [DataMember(Name="version")] public string Version {get;set;}
        [DataMember(Name="published_at_utc",EmitDefaultValue=false)] public string PublishedAtUtc {get;set;}
        [DataMember(Name="highlights",EmitDefaultValue=false)] public string[] Highlights {get;set;}
        [DataMember(Name="notes",EmitDefaultValue=false)] public string Notes {get;set;}
        [DataMember(Name="notice",EmitDefaultValue=false)] public string Notice {get;set;}
        [DataMember(Name="mirrors",EmitDefaultValue=false)] public UpdateMirrorEntry[] Mirrors {get;set;}
        [DataMember(Name="extra_mirrors",EmitDefaultValue=false)] public UpdateMirrorEntry[] ExtraMirrors {get;set;}
        [DataMember(Name="sponsor_package",EmitDefaultValue=false)] public UpdateSponsorPackage SponsorPackage {get;set;}
        [DataMember(Name="gh_proxies",EmitDefaultValue=false)] public string[] GhProxies {get;set;}
        [DataMember(Name="rollout_percent",EmitDefaultValue=false)] public int? RolloutPercent {get;set;}
    }

    [DataContract] internal sealed class UpdateMirrorChannels {
        [DataMember(Name="stable",EmitDefaultValue=false)] public UpdateMirrorChannel Stable {get;set;}
        [DataMember(Name="beta",EmitDefaultValue=false)] public UpdateMirrorChannel Beta {get;set;}
    }

    [DataContract] internal sealed class UpdateManifestV2 {
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="app_id")] public string AppId {get;set;}
        [DataMember(Name="key_id",EmitDefaultValue=false)] public string KeyId {get;set;}
        [DataMember(Name="seq")] public long Seq {get;set;}
        [DataMember(Name="published_at_utc")] public string PublishedAtUtc {get;set;}
        [DataMember(Name="expires_at_utc")] public string ExpiresAtUtc {get;set;}
        [DataMember(Name="min_supported_version",EmitDefaultValue=false)] public string MinSupportedVersion {get;set;}
        [DataMember(Name="min_safe_version",EmitDefaultValue=false)] public string MinSafeVersion {get;set;}
        [DataMember(Name="revoked",EmitDefaultValue=false)] public string[] Revoked {get;set;}
        [DataMember(Name="notice",EmitDefaultValue=false)] public string Notice {get;set;}
        [DataMember(Name="mirrors",EmitDefaultValue=false)] public UpdateMirrorEntry[] Mirrors {get;set;}
        [DataMember(Name="extra_mirrors",EmitDefaultValue=false)] public UpdateMirrorEntry[] ExtraMirrors {get;set;}
        [DataMember(Name="gh_proxies",EmitDefaultValue=false)] public string[] GhProxies {get;set;}
        [DataMember(Name="channels")] public UpdateMirrorChannels Channels {get;set;}
    }

    [DataContract] internal sealed class UpdateSignedManifestEnvelope {
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="manifest_b64")] public string ManifestBase64 {get;set;}
        [DataMember(Name="sig_b64")] public string SignatureBase64 {get;set;}
    }

    internal static class UpdateManifestV2Validator {
        internal const int MaxManifestBytes=262144;
        internal const int MaxSignatureBytes=16384;
        internal const int MaxSignedEnvelopeBytes=393216;
        internal static bool TryUnpackSignedEnvelope(byte[] rawBytes,out byte[] manifestBytes,out byte[] signatureBytes) {
            manifestBytes=null;
            signatureBytes=null;
            if(rawBytes==null||rawBytes.Length==0||rawBytes.Length>MaxSignedEnvelopeBytes)return false;
            UpdateSignedManifestEnvelope env;
            try {
                env=UpdateJson.Read<UpdateSignedManifestEnvelope>(rawBytes);
            }catch(Exception) {
                return false;
            }
            if(env==null||env.Schema!=1||String.IsNullOrWhiteSpace(env.ManifestBase64)||String.IsNullOrWhiteSpace(env.SignatureBase64))return false;
            try {
                byte[] mb=Convert.FromBase64String(env.ManifestBase64.Trim());
                byte[] sb=Convert.FromBase64String(env.SignatureBase64.Trim());
                if(mb.Length==0||mb.Length>MaxManifestBytes||sb.Length==0||sb.Length>MaxSignatureBytes)return false;
                manifestBytes=mb;
                signatureBytes=sb;
                return true;
            }catch(FormatException) {
                return false;
            }
        }
        internal const int MaxHighlights=12;
        internal const int MaxHighlightLength=240;
        internal const int MaxNoticeLength=500;
        internal const int MaxRevokedVersions=64;
        static readonly HashSet<string> AllowedMirrorHosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase){
            "pan.quark.cn",
            "pan.baidu.com",
            "drive.uc.cn",
            "yun.uc.cn",
            "pan.xunlei.com"
        };

        static UpdateMirrorEntry[] CombineMirrors(UpdateMirrorEntry[] primary,UpdateMirrorEntry[] extra) {
            int pLen=primary==null?0:primary.Length;
            int eLen=extra==null?0:extra.Length;
            if(pLen==0&&eLen==0)return new UpdateMirrorEntry[0];
            if(eLen==0)return primary;
            if(pLen==0)return extra;
            var merged=new UpdateMirrorEntry[pLen+eLen];
            Array.Copy(primary,0,merged,0,pLen);
            Array.Copy(extra,0,merged,pLen,eLen);
            return merged;
        }

        static UpdateMirrorEntry[] ResolveEffectiveMirrors(UpdateMirrorChannel channel,UpdateManifestV2 manifest) {
            if(channel!=null&&channel.Mirrors!=null&&channel.Mirrors.Length>0) {
                return CombineMirrors(channel.Mirrors,channel.ExtraMirrors);
            }
            UpdateMirrorEntry[] extra=(channel!=null&&channel.ExtraMirrors!=null&&channel.ExtraMirrors.Length>0)
                ?channel.ExtraMirrors
                :(manifest==null?null:manifest.ExtraMirrors);
            return CombineMirrors(manifest==null?null:manifest.Mirrors,extra);
        }

        internal static CloudMirrorLink[] ToEffectiveGlobalMirrors(UpdateManifestV2 manifest) {
            if(manifest==null)return new CloudMirrorLink[0];
            return ToCloudMirrors(CombineMirrors(manifest.Mirrors,manifest.ExtraMirrors));
        }

        internal static bool IsAllowedMirrorUri(Uri uri) {
            if(uri==null||!uri.IsAbsoluteUri||uri.Scheme!=Uri.UriSchemeHttps||!uri.IsDefaultPort||uri.UserInfo.Length!=0||uri.Fragment.Length!=0)return false;
            return AllowedMirrorHosts.Contains(uri.IdnHost);
        }

        internal static UpdateManifestV2 VerifyAndParse(byte[] manifestBytes,byte[] signatureBytes,long minimumSeq=0,string publicKeyOverride=null,DateTime? utcNowOverride=null) {
            if(manifestBytes==null||manifestBytes.Length==0||manifestBytes.Length>MaxManifestBytes||signatureBytes==null||signatureBytes.Length==0||signatureBytes.Length>MaxSignatureBytes) {
                throw new InvalidDataException("Signed manifest or signature is missing or exceeds limit.");
            }
            // Reject invalid UTF-8 sequences and leading BOM before signature verification.
            if(manifestBytes.Length>=3&&manifestBytes[0]==0xEF&&manifestBytes[1]==0xBB&&manifestBytes[2]==0xBF) {
                throw new InvalidDataException("Signed manifest must not contain a UTF-8 BOM.");
            }
            string rawText;
            try {
                rawText=new UTF8Encoding(false,true).GetString(manifestBytes);
            } catch(DecoderFallbackException ex) {
                throw new InvalidDataException("Signed manifest contains invalid UTF-8.",ex);
            }
            string preKeyId=null;
            bool useOverride=!String.IsNullOrWhiteSpace(publicKeyOverride);
            if(!useOverride)TryReadTopLevelJsonStringField(rawText,"key_id",out preKeyId);
            string resolvedKey=useOverride?publicKeyOverride:UpdateTrust.ResolvePublicKey(preKeyId);
            if(String.IsNullOrWhiteSpace(resolvedKey))throw new InvalidDataException("Unknown manifest signing key id.");
            using(var rsa=new RSACryptoServiceProvider()) {
                rsa.PersistKeyInCsp=false;
                rsa.FromXmlString(resolvedKey);
                if(!rsa.VerifyData(manifestBytes,CryptoConfig.MapNameToOID("SHA256"),signatureBytes)) {
                    throw new InvalidDataException("Update manifest signature verification failed.");
                }
            }

            UpdateManifestV2 manifest=UpdateJson.Read<UpdateManifestV2>(manifestBytes);
            if(manifest==null)throw new InvalidDataException("Signed manifest is empty.");
            if(!useOverride&&!String.Equals(UpdateTrust.ResolvePublicKey(manifest.KeyId),resolvedKey,StringComparison.Ordinal)) {
                throw new InvalidDataException("Manifest signing key id mismatch.");
            }

            ValidateSemantics(manifest,minimumSeq,utcNowOverride??DateTime.UtcNow);
            return manifest;
        }

        internal static void ValidateSemantics(UpdateManifestV2 manifest,long minimumSeq,DateTime utcNow) {
            if(manifest==null||manifest.Schema!=2||!String.Equals(manifest.AppId,UpdateTrust.AppId,StringComparison.Ordinal)) {
                throw new InvalidDataException("Update manifest schema or app_id mismatch.");
            }
            if(manifest.Seq<1||manifest.Seq<minimumSeq) {
                throw new InvalidDataException("Update manifest sequence rollback detected.");
            }
            DateTime publishedAt=ParseUtcTimestamp(manifest.PublishedAtUtc,"published_at_utc");
            DateTime expiresAt=ParseUtcTimestamp(manifest.ExpiresAtUtc,"expires_at_utc");
            DateTime nowUtc=utcNow.Kind==DateTimeKind.Utc?utcNow:utcNow.Kind==DateTimeKind.Unspecified?DateTime.SpecifyKind(utcNow,DateTimeKind.Utc):utcNow.ToUniversalTime();
            if(expiresAt<=publishedAt||(expiresAt-publishedAt)>TimeSpan.FromDays(400)||expiresAt<=nowUtc) {
                throw new InvalidDataException("Update manifest is expired or has invalid validity bounds.");
            }
            if(!String.IsNullOrWhiteSpace(manifest.MinSupportedVersion)) {
                UpdateVersion.Parse(manifest.MinSupportedVersion);
            }
            if(!String.IsNullOrWhiteSpace(manifest.MinSafeVersion)) {
                UpdateVersion.Parse(manifest.MinSafeVersion);
            }
            ValidateRevokedVersions(manifest.Revoked);
            SanitizeText(manifest.Notice,MaxNoticeLength);
            ValidateMirrorEntries(CombineMirrors(manifest.Mirrors,manifest.ExtraMirrors),false);
            if(manifest.Channels==null||(manifest.Channels.Stable==null&&manifest.Channels.Beta==null)) {
                throw new InvalidDataException("Update manifest contains no release channels.");
            }
            if(manifest.Channels.Stable!=null)ValidateChannel(manifest.Channels.Stable,false,manifest);
            if(manifest.Channels.Beta!=null)ValidateChannel(manifest.Channels.Beta,true,manifest);
        }

        static void ValidateChannel(UpdateMirrorChannel channel,bool isBeta,UpdateManifestV2 manifest) {
            UpdateVersion parsed=UpdateVersion.Parse(channel.Version);
            if(!isBeta&&parsed.IsBeta)throw new InvalidDataException("Stable channel cannot point to a prerelease version.");
            if(!String.IsNullOrWhiteSpace(channel.PublishedAtUtc))ParseUtcTimestamp(channel.PublishedAtUtc,"channel.published_at_utc");
            if(channel.RolloutPercent.HasValue&&(channel.RolloutPercent.Value<0||channel.RolloutPercent.Value>100)) {
                throw new InvalidDataException("Channel rollout_percent must be between 0 and 100.");
            }
            SanitizeText(channel.Notice,MaxNoticeLength);
            SanitizeHighlights(channel.Highlights);
            UpdateText.Notes(channel.Notes);
            UpdateMirrorEntry[] effective=ResolveEffectiveMirrors(channel,manifest);
            ValidateMirrorEntries(effective,true);
            if(channel.SponsorPackage!=null) {
                var pkg=channel.SponsorPackage;
                if(pkg.ZipSize<1||pkg.ZipSize>UpdateTrust.MaxDownloadBytes
                    ||pkg.SumsSize<1||pkg.SumsSize>262144
                    ||pkg.SigSize<1||pkg.SigSize>16384) {
                    throw new InvalidDataException("Invalid sponsor package metadata.");
                }
            }
        }

        internal static UpdateMirrorEntry[] ValidateMirrorEntries(UpdateMirrorEntry[] entries,bool requireNonEmpty) {
            if(entries==null||entries.Length==0) {
                if(requireNonEmpty)throw new InvalidDataException("Update manifest mirror list is empty.");
                return new UpdateMirrorEntry[0];
            }
            if(entries.Length>8)throw new InvalidDataException("Too many mirror entries in update manifest.");
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in entries) {
                if(entry==null||String.IsNullOrWhiteSpace(entry.Id)||!Regex.IsMatch(entry.Id,@"\A[a-z0-9_-]{1,24}\z")) {
                    throw new InvalidDataException("Invalid mirror identifier.");
                }
                if(!seen.Add(entry.Id))throw new InvalidDataException("Duplicate mirror identifier.");
                string label=SanitizeSingleLine(entry.Label,40);
                if(String.IsNullOrEmpty(label))throw new InvalidDataException("Mirror label is required.");
                if(String.IsNullOrEmpty(entry.Url)||entry.Url.Length>512||ContainsUnsafeUrlChars(entry.Url)||ContainsEncodedPathTraversal(entry.Url)) {
                    throw new InvalidDataException("Mirror URL is missing, unsafe, or too long.");
                }
                Uri uri;
                if(!Uri.TryCreate(entry.Url,UriKind.Absolute,out uri)||!IsAllowedMirrorUri(uri)||ContainsEncodedPathTraversal(uri.AbsolutePath)) {
                    throw new InvalidDataException("Mirror URL host is not in the allowlist.");
                }
                if(!String.IsNullOrEmpty(entry.ExtractCode)&&(entry.ExtractCode.Length>32||!Regex.IsMatch(entry.ExtractCode,@"\A[A-Za-z0-9_-]+\z"))) {
                    throw new InvalidDataException("Invalid mirror extract code.");
                }
            }
            return entries;
        }

        internal static CloudMirrorLink[] ValidateCloudMirrors(CloudMirrorLink[] mirrors) {
            if(mirrors==null||mirrors.Length==0)throw new InvalidDataException("Cloud mirror list is empty.");
            var entries=new UpdateMirrorEntry[mirrors.Length];
            for(int i=0;i<mirrors.Length;i++) {
                var mirror=mirrors[i];
                if(mirror==null)throw new InvalidDataException("Cloud mirror item is null.");
                entries[i]=new UpdateMirrorEntry {
                    Id=mirror.Id,
                    Label=mirror.Name,
                    Url=mirror.Url,
                    ExtractCode=mirror.ExtractCode
                };
            }
            ValidateMirrorEntries(entries,true);
            return mirrors;
        }

        internal static CloudMirrorLink[] ToCloudMirrors(UpdateMirrorEntry[] entries) {
            UpdateMirrorEntry[] validated=ValidateMirrorEntries(entries,false);
            var links=new CloudMirrorLink[validated.Length];
            for(int i=0;i<validated.Length;i++) {
                var e=validated[i];
                Uri uri=new Uri(e.Url,UriKind.Absolute);
                links[i]=new CloudMirrorLink(e.Id,SanitizeSingleLine(e.Label,40),uri.AbsoluteUri,String.IsNullOrWhiteSpace(e.ExtractCode)?null:e.ExtractCode.Trim());
            }
            return links;
        }

        internal static UpdateRelease[] ToReleases(UpdateManifestV2 manifest) {
            if(manifest==null||manifest.Channels==null)return new UpdateRelease[0];
            var list=new List<UpdateRelease>();
            if(manifest.Channels.Stable!=null)list.Add(BuildRelease(manifest.Channels.Stable,false,manifest));
            if(manifest.Channels.Beta!=null)list.Add(BuildRelease(manifest.Channels.Beta,true,manifest));
            return list.ToArray();
        }

        internal static string[] ValidateRevokedVersions(string[] versions) {
            if(versions==null||versions.Length==0)return new string[0];
            if(versions.Length>MaxRevokedVersions)throw new InvalidDataException("Too many revoked versions in update manifest.");
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var normalized=new string[versions.Length];
            for(int i=0;i<versions.Length;i++) {
                string raw=versions[i];
                if(String.IsNullOrWhiteSpace(raw))throw new InvalidDataException("Revoked version entry is empty.");
                UpdateVersion parsed=UpdateVersion.Parse(raw);
                string canonical=parsed.ToString();
                if(!seen.Add(canonical))throw new InvalidDataException("Duplicate revoked version in update manifest.");
                normalized[i]=canonical;
            }
            return normalized;
        }

        internal static string[] ValidateGhProxies(string[] proxies) {
            if(proxies==null||proxies.Length==0)return new string[0];
            if(proxies.Length>UpdateTrust.MaxGhProxies)throw new InvalidDataException("Too many GitHub proxy prefixes.");
            var result=new List<string>();
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(int i=0;i<proxies.Length;i++) {
                string clean=UpdateTrust.NormalizeGhProxyPrefix(proxies[i]);
                if(String.IsNullOrEmpty(clean))throw new InvalidDataException("Invalid GitHub proxy prefix in signed manifest.");
                if(seen.Add(clean))result.Add(clean);
            }
            return result.ToArray();
        }
        static UpdateRelease BuildRelease(UpdateMirrorChannel channel,bool isBeta,UpdateManifestV2 manifest) {
            UpdateVersion parsed=UpdateVersion.Parse(channel.Version);
            UpdateMirrorEntry[] entries=ResolveEffectiveMirrors(channel,manifest);
            string[] highlights=SanitizeHighlights(channel.Highlights);
            string notes=UpdateText.Notes(channel.Notes);
            string notice=SanitizeText(!String.IsNullOrWhiteSpace(channel.Notice)?channel.Notice:manifest.Notice,MaxNoticeLength);
            string[] ghProxies=ValidateGhProxies(channel.GhProxies!=null&&channel.GhProxies.Length>0?channel.GhProxies:(manifest==null?null:manifest.GhProxies));
            bool hasSponsorPkg=channel.SponsorPackage!=null;
            UpdateAsset[] assets=hasSponsorPkg
                ?new[]{
                    new UpdateAsset {Name=UpdateTrust.ZipName(parsed.ToString()),Size=channel.SponsorPackage.ZipSize,Url=UpdateTrust.SponsorAssetUrl(parsed.ToString(),UpdateTrust.ZipName(parsed.ToString()))},
                    new UpdateAsset {Name="SHA256SUMS.txt",Size=channel.SponsorPackage.SumsSize,Url=UpdateTrust.SponsorAssetUrl(parsed.ToString(),"SHA256SUMS.txt")},
                    new UpdateAsset {Name="SHA256SUMS.txt.sig",Size=channel.SponsorPackage.SigSize,Url=UpdateTrust.SponsorAssetUrl(parsed.ToString(),"SHA256SUMS.txt.sig")}
                }
                :new UpdateAsset[0];
            return new UpdateRelease {
                Tag="v"+parsed.ToString(),
                Draft=false,
                Prerelease=isBeta||parsed.IsBeta,
                Highlights=highlights,
                Body=BuildChannelBody(highlights,notes),
                Assets=assets,
                CloudMirrors=ToCloudMirrors(entries),
                CloudNotice=notice,
                CloudMirrorOnly=true,
                SponsorDirectAvailable=hasSponsorPkg,
                GhProxies=ghProxies.Length>0?ghProxies:null,
                RolloutPercent=channel.RolloutPercent
            };
        }

        static string BuildChannelBody(string[] highlights,string notes) {
            var builder=new StringBuilder();
            if(highlights!=null&&highlights.Length>0) {
                for(int i=0;i<highlights.Length;i++) {
                    if(builder.Length>0)builder.AppendLine();
                    builder.Append("- ").Append(highlights[i]);
                }
            }
            if(!String.IsNullOrWhiteSpace(notes)) {
                if(builder.Length>0)builder.AppendLine().AppendLine();
                builder.Append(notes.Trim());
            }
            return builder.ToString();
        }

        static DateTime ParseUtcTimestamp(string value,string fieldName) {
            DateTime parsed;
            if(String.IsNullOrWhiteSpace(value)||!DateTime.TryParseExact(value.Trim(),new[]{
                "yyyy-MM-dd'T'HH:mm:ss'Z'",
                "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                "yyyy-MM-dd'T'HH:mm:ssK"
            },CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out parsed)) {
                throw new InvalidDataException("Invalid timestamp for "+fieldName+".");
            }
            return DateTime.SpecifyKind(parsed,DateTimeKind.Utc);
        }

        static string[] SanitizeHighlights(string[] values) {
            if(values==null||values.Length==0)return new string[0];
            var list=new List<string>();
            for(int i=0;i<values.Length&&list.Count<MaxHighlights;i++) {
                string clean=SanitizeSingleLine(values[i],MaxHighlightLength);
                if(!String.IsNullOrEmpty(clean))list.Add(clean);
            }
            return list.ToArray();
        }

        static bool IsBidiFormatChar(char c) {
            return c=='\u200e'||c=='\u200f'||c=='\u061c'||(c>='\u202a'&&c<='\u202e')||(c>='\u2066'&&c<='\u2069');
        }

        static bool ContainsUnsafeUrlChars(string url) {
            for(int i=0;i<url.Length;i++) {
                char c=url[i];
                if(c<=0x20||c=='\\'||Char.IsWhiteSpace(c)||Char.IsControl(c)||IsBidiFormatChar(c)||Char.IsSurrogate(c))return true;
            }
            return false;
        }

        static bool ContainsEncodedPathTraversal(string value) {
            if(String.IsNullOrEmpty(value))return false;
            string current=value;
            for(int pass=0;pass<3;pass++) {
                if(current.IndexOf("..",StringComparison.Ordinal)>=0||current.IndexOf('\\')>=0)return true;
                for(int i=0;i<current.Length;i++) {
                    if(Char.IsControl(current[i]))return true;
                }
                string decoded;
                try {
                    decoded=Uri.UnescapeDataString(current);
                }catch(UriFormatException) {
                    return true;
                }
                if(String.Equals(decoded,current,StringComparison.Ordinal))break;
                current=decoded;
            }
            return current.IndexOf("..",StringComparison.Ordinal)>=0||current.IndexOf('\\')>=0;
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
                        if(!Int32.TryParse(json.Substring(i+1,4),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out code))return false;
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

        static string SanitizeSingleLine(string value,int maxLength) {
            if(maxLength<=0||String.IsNullOrWhiteSpace(value))return "";
            string trimmed=value.Trim();
            var builder=new StringBuilder();
            for(int i=0;i<trimmed.Length;i++) {
                char c=trimmed[i];
                if(c=='\r'||c=='\n'||c=='\t'||c=='\u2028'||c=='\u2029'||IsBidiFormatChar(c)||Char.IsControl(c)) {
                    if(builder.Length>0&&builder[builder.Length-1]!=' ') {
                        if(builder.Length>=maxLength)break;
                        builder.Append(' ');
                    }
                    continue;
                }
                if(Char.IsHighSurrogate(c)) {
                    if(i+1<trimmed.Length&&Char.IsLowSurrogate(trimmed[i+1])) {
                        if(builder.Length+2>maxLength)break;
                        builder.Append(c);
                        builder.Append(trimmed[i+1]);
                        i++;
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                if(builder.Length>=maxLength)break;
                builder.Append(c);
            }
            return builder.ToString().Trim();
        }

        static string SanitizeText(string value,int maxLength) {
            if(maxLength<=0||String.IsNullOrWhiteSpace(value))return "";
            string notes=UpdateText.Notes(value);
            if(String.IsNullOrEmpty(notes))return "";
            var builder=new StringBuilder(Math.Min(notes.Length,maxLength));
            for(int i=0;i<notes.Length;i++) {
                char c=notes[i];
                if(IsBidiFormatChar(c))continue;
                if(c=='\u2028'||c=='\u2029') {
                    if(builder.Length>=maxLength)break;
                    builder.Append('\n');
                    continue;
                }
                if(Char.IsHighSurrogate(c)) {
                    if(i+1<notes.Length&&Char.IsLowSurrogate(notes[i+1])) {
                        if(builder.Length+2>maxLength)break;
                        builder.Append(c);
                        builder.Append(notes[i+1]);
                        i++;
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                if(builder.Length>=maxLength)break;
                builder.Append(c);
            }
            return builder.ToString().Trim();
        }
    }
}
