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

    [DataContract] internal sealed class UpdateMirrorChannel {
        [DataMember(Name="version")] public string Version {get;set;}
        [DataMember(Name="published_at_utc",EmitDefaultValue=false)] public string PublishedAtUtc {get;set;}
        [DataMember(Name="highlights",EmitDefaultValue=false)] public string[] Highlights {get;set;}
        [DataMember(Name="notes",EmitDefaultValue=false)] public string Notes {get;set;}
        [DataMember(Name="notice",EmitDefaultValue=false)] public string Notice {get;set;}
        [DataMember(Name="mirrors",EmitDefaultValue=false)] public UpdateMirrorEntry[] Mirrors {get;set;}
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
        [DataMember(Name="notice",EmitDefaultValue=false)] public string Notice {get;set;}
        [DataMember(Name="mirrors",EmitDefaultValue=false)] public UpdateMirrorEntry[] Mirrors {get;set;}
        [DataMember(Name="channels")] public UpdateMirrorChannels Channels {get;set;}
    }

    internal static class UpdateManifestV2Validator {
        internal const int MaxManifestBytes=262144;
        internal const int MaxSignatureBytes=16384;
        internal const int MaxHighlights=12;
        internal const int MaxHighlightLength=240;
        internal const int MaxNoticeLength=500;
        static readonly HashSet<string> AllowedMirrorHosts=new HashSet<string>(StringComparer.OrdinalIgnoreCase){
            "pan.quark.cn",
            "pan.baidu.com",
            "drive.uc.cn",
            "yun.uc.cn"
        };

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
            new UTF8Encoding(false,true).GetString(manifestBytes);
            UpdateManifestV2 manifest=UpdateJson.Read<UpdateManifestV2>(manifestBytes);
            if(manifest==null)throw new InvalidDataException("Signed manifest is empty.");

            string resolvedKey=!String.IsNullOrWhiteSpace(publicKeyOverride)?publicKeyOverride:UpdateTrust.ResolvePublicKey(manifest.KeyId);
            if(String.IsNullOrWhiteSpace(resolvedKey))throw new InvalidDataException("Unknown manifest signing key id.");
            using(var rsa=new RSACryptoServiceProvider()) {
                rsa.PersistKeyInCsp=false;
                rsa.FromXmlString(resolvedKey);
                if(!rsa.VerifyData(manifestBytes,CryptoConfig.MapNameToOID("SHA256"),signatureBytes)) {
                    throw new InvalidDataException("Update manifest signature verification failed.");
                }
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
            if(expiresAt<=publishedAt||(expiresAt-publishedAt)>TimeSpan.FromDays(400)||expiresAt<=utcNow) {
                throw new InvalidDataException("Update manifest is expired or has invalid validity bounds.");
            }
            if(!String.IsNullOrWhiteSpace(manifest.MinSupportedVersion)) {
                UpdateVersion.Parse(manifest.MinSupportedVersion);
            }
            SanitizeText(manifest.Notice,MaxNoticeLength);
            ValidateMirrorEntries(manifest.Mirrors,false);
            if(manifest.Channels==null||(manifest.Channels.Stable==null&&manifest.Channels.Beta==null)) {
                throw new InvalidDataException("Update manifest contains no release channels.");
            }
            if(manifest.Channels.Stable!=null)ValidateChannel(manifest.Channels.Stable,false,manifest.Mirrors);
            if(manifest.Channels.Beta!=null)ValidateChannel(manifest.Channels.Beta,true,manifest.Mirrors);
        }

        static void ValidateChannel(UpdateMirrorChannel channel,bool isBeta,UpdateMirrorEntry[] fallbackMirrors) {
            UpdateVersion parsed=UpdateVersion.Parse(channel.Version);
            if(!isBeta&&parsed.IsBeta)throw new InvalidDataException("Stable channel cannot point to a prerelease version.");
            if(!String.IsNullOrWhiteSpace(channel.PublishedAtUtc))ParseUtcTimestamp(channel.PublishedAtUtc,"channel.published_at_utc");
            SanitizeText(channel.Notice,MaxNoticeLength);
            SanitizeHighlights(channel.Highlights);
            UpdateText.Notes(channel.Notes);
            UpdateMirrorEntry[] effective=(channel.Mirrors!=null&&channel.Mirrors.Length>0)?channel.Mirrors:fallbackMirrors;
            ValidateMirrorEntries(effective,true);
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
                if(String.IsNullOrWhiteSpace(entry.Url)||entry.Url.Length>512||entry.Url.Contains("..")) {
                    throw new InvalidDataException("Mirror URL is missing or too long.");
                }
                Uri uri;
                if(!Uri.TryCreate(entry.Url,UriKind.Absolute,out uri)||!IsAllowedMirrorUri(uri)) {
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
                links[i]=new CloudMirrorLink(e.Id,SanitizeSingleLine(e.Label,40),e.Url,String.IsNullOrWhiteSpace(e.ExtractCode)?null:e.ExtractCode.Trim());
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

        static UpdateRelease BuildRelease(UpdateMirrorChannel channel,bool isBeta,UpdateManifestV2 manifest) {
            UpdateVersion parsed=UpdateVersion.Parse(channel.Version);
            UpdateMirrorEntry[] entries=(channel.Mirrors!=null&&channel.Mirrors.Length>0)?channel.Mirrors:manifest.Mirrors;
            string[] highlights=SanitizeHighlights(channel.Highlights);
            string notes=UpdateText.Notes(channel.Notes);
            string notice=SanitizeText(!String.IsNullOrWhiteSpace(channel.Notice)?channel.Notice:manifest.Notice,MaxNoticeLength);
            return new UpdateRelease {
                Tag="v"+parsed.ToString(),
                Draft=false,
                Prerelease=isBeta||parsed.IsBeta,
                Highlights=highlights,
                Body=BuildChannelBody(highlights,notes),
                Assets=new UpdateAsset[0],
                CloudMirrors=ToCloudMirrors(entries),
                CloudNotice=notice,
                CloudMirrorOnly=true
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

        static string SanitizeSingleLine(string value,int maxLength) {
            if(String.IsNullOrWhiteSpace(value))return "";
            var builder=new StringBuilder();
            foreach(char c in value.Trim()) {
                if(builder.Length>=maxLength)break;
                if(c=='\r'||c=='\n'||c=='\t'||Char.IsControl(c)) {
                    if(builder.Length>0&&builder[builder.Length-1]!=' ')builder.Append(' ');
                } else {
                    builder.Append(c);
                }
            }
            return builder.ToString().Trim();
        }

        static string SanitizeText(string value,int maxLength) {
            string notes=UpdateText.Notes(value);
            if(notes.Length>maxLength)return notes.Substring(0,maxLength);
            return notes.Trim();
        }
    }
}
