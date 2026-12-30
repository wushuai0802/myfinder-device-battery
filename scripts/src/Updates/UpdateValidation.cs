using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AtkBattery {
    // Shared by the application, offline validation harness and local signing tool.
    // The production download path always supplies this constant, never settings or environment data.
    internal static class UpdateTrust {
        internal const string PublicKeyXml = @"<RSAKeyValue><Modulus>5Rp+cdwPDCkEarIn8skfCaDyZ/wpPWKgeWyLNTDWrd3kkpOW9rcsLWrvyYObwQ8NNfnsGlqMYsc6BzOb6ZnUxTkDbwZAn+6QB9MEh8PrkG9PL4ZbcSco4dmr2hi9D5EurnIHpDCQd+75u4yMiMd93VprToE7w/sSOXXmHk602ny5TXtLdNTIWSRMT9RAZ5hxwFnRekflG1fmrxXyuO72gzRy7XVvNrHRa/TwrDVGMxg1djpYs7OFtZXTX6dszekah5OSg9d4or1fUK8ll71xBFTswiD4JQ/3tQ3y66MIjoKJM9KQp41Q4+WiXgKCnWe1vpZiM/IJlMB2agdjSmYfQoxBiWuL2dc0PAJrAeyuLBq348NnBw3ik7J7h9MbFMHsHG5oFyAZR10X+GPzsSAvLSiPvaNn3bnYE9NhKm6FMGJjRS1ecsQ+YUhRBatMjSwRDtbkGFmnadynp0GV5r2lyjZXeaF7PeLAXotPwUrXMriIj+1W4BhPVoe4X9M+BKqZ</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";
        internal const string PrimaryKeyId="primary";
        internal const string BackupKeyId="backup";
        // 离线 RSA-3072 备用公钥（仅公钥 XML）。留空表示尚未启用；由协调者在合并时离线生成密钥对后填入，私钥永不入库。
        internal const string BackupPublicKeyXml=@"<RSAKeyValue><Modulus>t9dXjNIT/YSQRnxptjtj2ZwpLFchEv4ArZRjhcd/4JSsTCLZtfxlgPoYYdbdtPYYI0OUwJ5oybNN4tSLWPOFgEKhaGHPIF0l2PeRORXzgFXkMBUFnQ7ZFqXFAB4kc0c+k8PrPTWCAQ0aClwUa5vpAOYEeYGn2QkURIa0TZwg2IrKrisH8AHdU0M+w1iGO0Dfdjfc6Qw+MhIBFap58yyYfawNvMU+I0+SK5jQfcSBLHlnNTO+4q3+nKNT0wAODWZcKVD6NNaXbKuLo4dQIMIExRVcmrniPvaZ9NDtixrEO3VVc5iuqvruCmxGyMmRm+d5LKuN2i0vz+R6CB79RnVcfrZk02SjbCSqap6Q4qB9nzw0/M5gNjYqs50aAQwVf2qlp3YY+EYXJ/NG3t1rkKBwjAAYy1QqncON4i6ZVyCBk21iLKmqHQw9DhHeQ20T2/EBhQLBqdluuUO+mV7YFgoA1voz+OPvmE0s1n08jj2xibGy//I4YQl0URwtnUxvmYgR</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";
        internal static bool HasBackupKey {get{return !String.IsNullOrWhiteSpace(BackupPublicKeyXml);}}
        // 仅当调用方使用内置主公钥时才回退到内置备用公钥；测试/自定义公钥永远不会意外接受内置备用密钥签名。
        internal static string ResolveBackupFor(string primaryPublicKey){
            if(!HasBackupKey||!String.Equals(primaryPublicKey,PublicKeyXml,StringComparison.Ordinal))return null;
            return BackupPublicKeyXml;
        }
        internal const string AppId="myfinder-device-battery";
        internal const string Repository="https://github.com/wushuai0802/myfinder-device-battery";
        internal const string ApiUrl="https://api.github.com/repos/wushuai0802/myfinder-device-battery/releases";
        internal const string PrimaryOrigin="https://fb.ugnas.cc";
        internal const string PagesOrigin="https://myfinder-fb.pages.dev";
        internal const string MirrorManifestUrl=PrimaryOrigin+"/update/v2/latest.json";
        internal const string MirrorManifestSigUrl=PrimaryOrigin+"/update/v2/latest.json.sig";
        internal const string MirrorManifestSignedUrl=PrimaryOrigin+"/update/v2/latest.signed.json";
        internal const string MirrorManifestPagesUrl=PagesOrigin+"/update/v2/latest.json";
        internal const string MirrorManifestSigPagesUrl=PagesOrigin+"/update/v2/latest.json.sig";
        internal const string MirrorManifestSignedPagesUrl=PagesOrigin+"/update/v2/latest.signed.json";
        internal const string SponsorDownloadPrefix=PrimaryOrigin+"/update/v2/sponsor/";
        internal const string SponsorDownloadPagesPrefix=PagesOrigin+"/update/v2/sponsor/";
        internal static readonly string[] AllowedSponsorOrigins={PrimaryOrigin,PagesOrigin};
        internal static readonly string[] AllowedSponsorPrefixes={SponsorDownloadPrefix,SponsorDownloadPagesPrefix};
        // Zero-GitHub-assets policy: no built-in public gh-proxy mirrors (kept as an empty list so
        // legacy manifest parsing of gh_proxies still validates, but nothing is ever downloaded from them).
        internal static readonly string[] DefaultGhProxyPrefixes=new string[0];
        internal const int MaxGhProxies=10;
        internal const string SupporterActivateUrl=PrimaryOrigin+"/supporter/v1/activate";
        internal const string SupporterDeactivateUrl=PrimaryOrigin+"/supporter/v1/deactivate";
        internal const string SupporterQqJoinCodeUrl=PrimaryOrigin+"/supporter/v1/qq-join-code";
        internal const string SupporterClaimVaultFetchUrl=PrimaryOrigin+"/supporter/v1/claim-vault/fetch";
        internal static string[] ResolveSupporterFailoverUrls(string url){
            if(!String.IsNullOrEmpty(url)&&url.StartsWith(PrimaryOrigin+"/",StringComparison.OrdinalIgnoreCase)){
                return new[]{url,PagesOrigin+url.Substring(PrimaryOrigin.Length)};
            }
            return new[]{url};
        }
        internal static string NormalizeGhProxyPrefix(string raw){
            if(String.IsNullOrWhiteSpace(raw))return null;
            string s=raw.Trim();
            if(s.Length>128||s.IndexOf('\\')>=0||s.IndexOf("..",StringComparison.Ordinal)>=0||s.IndexOf('%')>=0)return null;
            if(!s.EndsWith("/",StringComparison.Ordinal))s+="/";
            Uri uri;
            if(!Uri.TryCreate(s,UriKind.Absolute,out uri)||uri.Scheme!=Uri.UriSchemeHttps||!uri.IsDefaultPort||uri.UserInfo.Length!=0||uri.Query.Length!=0||uri.Fragment.Length!=0)return null;
            if(uri.AbsolutePath!="/")return null;
            string host=uri.IdnHost;
            if(String.IsNullOrWhiteSpace(host)||host.IndexOf('.')<0)return null;
            if(String.Equals(host,"fb.ugnas.cc",StringComparison.OrdinalIgnoreCase)||String.Equals(host,"myfinder-fb.pages.dev",StringComparison.OrdinalIgnoreCase))return null;
            System.Net.IPAddress parsedIp;
            if(String.Equals(host,"localhost",StringComparison.OrdinalIgnoreCase)||System.Net.IPAddress.TryParse(host,out parsedIp))return null;
            return "https://"+host.ToLowerInvariant()+"/";
        }
        internal static string SponsorAssetPagesUrl(string version,string fileName){
            var parsed=UpdateVersion.Parse(version);
            if(String.IsNullOrWhiteSpace(fileName)||fileName=="."||fileName==".."||fileName.IndexOf('/')>=0||fileName.IndexOf('\\')>=0)throw new InvalidDataException("Invalid sponsor asset name.");
            return SponsorDownloadPagesPrefix+Uri.EscapeDataString(parsed.ToString())+"/"+Uri.EscapeDataString(fileName);
        }
        internal const string SupporterTokenHeader="X-MyFinder-Supporter";
        internal const string SupporterDeviceHeader="X-MyFinder-Device";
        internal const long MaxDownloadBytes=100L*1024*1024;
        internal const long MaxExpandedBytes=512L*1024*1024;
        internal static string ZipName(string version){return "myfinder-device-battery-v"+UpdateVersion.Parse(version)+"-windows-x64.zip";}
        internal static string SponsorAssetUrl(string version,string fileName){
            var parsed=UpdateVersion.Parse(version);
            if(String.IsNullOrWhiteSpace(fileName)||fileName=="."||fileName==".."||fileName.IndexOf('/')>=0||fileName.IndexOf('\\')>=0)throw new InvalidDataException("Invalid sponsor asset name.");
            return SponsorDownloadPrefix+Uri.EscapeDataString(parsed.ToString())+"/"+Uri.EscapeDataString(fileName);
        }
        internal static string ResolvePublicKey(string keyId){
            if(String.IsNullOrWhiteSpace(keyId)||String.Equals(keyId,PrimaryKeyId,StringComparison.OrdinalIgnoreCase))return PublicKeyXml;
            if(String.Equals(keyId,BackupKeyId,StringComparison.OrdinalIgnoreCase)&&HasBackupKey)return BackupPublicKeyXml;
            return null;
        }
    }

    internal sealed class UpdateVersion:IComparable<UpdateVersion> {
        readonly int major,minor,patch;readonly int? beta;readonly string text;
        internal bool IsBeta {get{return beta.HasValue;}}
        UpdateVersion(string value,int a,int b,int c,int? d){text=value;major=a;minor=b;patch=c;beta=d;}
        internal static bool TryParse(string value,out UpdateVersion version){
            version=null;if(value==null||value.Length>80)return false;
            var match=Regex.Match(value,@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-beta\.(0|[1-9][0-9]*))?\z",RegexOptions.CultureInvariant);
            int a,b,c,d=0;
            if(!match.Success||!Int32.TryParse(match.Groups[1].Value,out a)||!Int32.TryParse(match.Groups[2].Value,out b)||!Int32.TryParse(match.Groups[3].Value,out c)||match.Groups[4].Success&&!Int32.TryParse(match.Groups[4].Value,out d))return false;
            version=new UpdateVersion(value,a,b,c,match.Groups[4].Success?(int?)d:null);return true;
        }
        internal static UpdateVersion Parse(string value){UpdateVersion result;if(!TryParse(value,out result))throw new InvalidDataException("Unrecognized update version.");return result;}
        public int CompareTo(UpdateVersion other){if(other==null)return 1;int c=major.CompareTo(other.major);if(c!=0)return c;c=minor.CompareTo(other.minor);if(c!=0)return c;c=patch.CompareTo(other.patch);if(c!=0)return c;if(!beta.HasValue)return other.beta.HasValue?1:0;if(!other.beta.HasValue)return -1;return beta.Value.CompareTo(other.beta.Value);}
        public override string ToString(){return text;}
    }

    [DataContract] internal sealed class CloudMirrorLink {
        [DataMember(Name="id")] public string Id {get;set;}
        [DataMember(Name="name")] public string Name {get;set;}
        [DataMember(Name="url")] public string Url {get;set;}
        [DataMember(Name="extract_code",EmitDefaultValue=false)] public string ExtractCode {get;set;}
        internal CloudMirrorLink(){}
        internal CloudMirrorLink(string id,string name,string url,string extractCode=null){Id=id;Name=name;Url=url;ExtractCode=extractCode;}
        internal string MenuLabel {get{return String.IsNullOrEmpty(ExtractCode)?Name:Name+"（提取码 "+ExtractCode+"）";}}
    }
    [DataContract] internal sealed class UpdateAsset {
        [DataMember(Name="name")] public string Name {get;set;}
        [DataMember(Name="browser_download_url")] public string Url {get;set;}
        [DataMember(Name="size")] public long Size {get;set;}
    }
    [DataContract] internal sealed class UpdateRelease {
        [DataMember(Name="tag_name")] public string Tag {get;set;}
        [DataMember(Name="draft")] public bool Draft {get;set;}
        [DataMember(Name="prerelease")] public bool Prerelease {get;set;}
        [DataMember(Name="body")] public string Body {get;set;}
        [DataMember(Name="assets")] public UpdateAsset[] Assets {get;set;}
        [DataMember(Name="cloud_mirrors",EmitDefaultValue=false)] public CloudMirrorLink[] CloudMirrors {get;set;}
        [DataMember(Name="cloud_notice",EmitDefaultValue=false)] public string CloudNotice {get;set;}
        [DataMember(Name="highlights",EmitDefaultValue=false)] public string[] Highlights {get;set;}
        [DataMember(Name="cloud_mirror_only",EmitDefaultValue=false)] public bool CloudMirrorOnly {get;set;}
        [DataMember(Name="sponsor_direct",EmitDefaultValue=false)] public bool SponsorDirectAvailable {get;set;}
        [DataMember(Name="gh_proxies",EmitDefaultValue=false)] public string[] GhProxies {get;set;}
        [DataMember(Name="rollout_percent",EmitDefaultValue=false)] public int? RolloutPercent {get;set;}
        [DataMember(Name="urgent",EmitDefaultValue=false)] public bool Urgent {get;set;}
        [DataMember(Name="urgent_reason",EmitDefaultValue=false)] public string UrgentReason {get;set;}
        internal string Version {get{return Tag!=null&&Tag.StartsWith("v",StringComparison.Ordinal)?Tag.Substring(1):Tag;}}
        internal string PageUrl {get{UpdateVersion.Parse(Version);return UpdateTrust.Repository+"/releases/tag/"+Uri.EscapeDataString(Tag);}}
    }
    internal static class UpdateRolloutPolicy {
        internal static string GenerateSalt(){
            byte[] bytes=new byte[16];
            using(var rng=new RNGCryptoServiceProvider())rng.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();
        }
        internal static bool IsValidSalt(string salt){
            return !String.IsNullOrWhiteSpace(salt)&&Regex.IsMatch(salt.Trim(),@"\A[0-9a-fA-F]{16,128}\z",RegexOptions.CultureInvariant);
        }
        internal static int ComputeBucket(string salt,string targetVersion){
            if(!IsValidSalt(salt))throw new InvalidDataException("Invalid rollout salt.");
            UpdateVersion parsed=UpdateVersion.Parse(targetVersion);
            byte[] input=Encoding.UTF8.GetBytes(salt.Trim().ToLowerInvariant()+"|"+parsed.ToString());
            using(var sha=SHA256.Create()){
                byte[] hash=sha.ComputeHash(input);
                uint value=((uint)hash[0]<<24)|((uint)hash[1]<<16)|((uint)hash[2]<<8)|hash[3];
                return (int)(value%100u);
            }
        }
        internal static bool IsVersionRevoked(string version,string[] revokedVersions){
            if(revokedVersions==null||revokedVersions.Length==0)return false;
            UpdateVersion target;
            if(!UpdateVersion.TryParse(version,out target))return false;
            for(int i=0;i<revokedVersions.Length;i++){
                UpdateVersion rev;
                if(UpdateVersion.TryParse(revokedVersions[i],out rev)&&target.CompareTo(rev)==0)return true;
            }
            return false;
        }
        internal static bool TryGetUrgentReason(string currentVersion,string minSafeVersion,string[] revokedVersions,out string reason){
            reason=null;
            UpdateVersion cur;
            if(!UpdateVersion.TryParse(currentVersion,out cur))return false;
            if(IsVersionRevoked(currentVersion,revokedVersions)){
                reason="revoked";
                return true;
            }
            UpdateVersion minSafe;
            if(!String.IsNullOrWhiteSpace(minSafeVersion)&&UpdateVersion.TryParse(minSafeVersion,out minSafe)&&cur.CompareTo(minSafe)<0){
                reason="min_safe_version";
                return true;
            }
            return false;
        }
        internal static bool IsEligibleForRollout(UpdateRelease release,string rolloutSalt,bool urgent){
            if(release==null)return false;
            int pct=release.RolloutPercent??100;
            // 0% is a hard brake on the target release even for urgent upgrades.
            if(pct<=0)return false;
            if(pct>=100)return true;
            // Revoked or below-min-safe clients bypass canary staging to reach a healthy release.
            if(urgent)return true;
            if(!IsValidSalt(rolloutSalt))return false;
            return ComputeBucket(rolloutSalt,release.Version)<pct;
        }
    }
    internal static class UpdateCatalog {
        // includeBeta is the user's "提醒测试版更新" choice; null keeps the installed channel
        // (betas only for beta installs).
        internal static UpdateRelease Select(IEnumerable<UpdateRelease> releases,string current,string skipped,bool? includeBeta=null){
            string unusedHeld;int? unusedPct;
            return Select(releases,current,skipped,includeBeta,null,null,null,out unusedHeld,out unusedPct);
        }
        internal static UpdateRelease Select(IEnumerable<UpdateRelease> releases,string current,string skipped,bool? includeBeta,string rolloutSalt,string minSafeVersion,string[] revokedVersions,out string heldVersion,out int? heldPercent){
            heldVersion=null;heldPercent=null;
            UpdateVersion installed;if(!UpdateVersion.TryParse(current,out installed))return null;
            string urgentReason;
            bool urgent=UpdateRolloutPolicy.TryGetUrgentReason(current,minSafeVersion,revokedVersions,out urgentReason);
            UpdateRelease best=null;UpdateVersion bestVersion=installed;UpdateVersion heldParsed=null;bool betas=includeBeta??installed.IsBeta;
            foreach(var item in releases??new UpdateRelease[0]){
                UpdateVersion candidate;if(item==null||item.Draft||!UpdateVersion.TryParse(item.Version,out candidate)||!betas&&(item.Prerelease||candidate.IsBeta)||candidate.CompareTo(bestVersion)<=0)continue;
                if(UpdateRolloutPolicy.IsVersionRevoked(item.Version,revokedVersions))continue;
                if(!urgent&&item.Version==skipped)continue;
                if(!UpdateRolloutPolicy.IsEligibleForRollout(item,rolloutSalt,urgent)){
                    if(heldParsed==null||candidate.CompareTo(heldParsed)>0){
                        heldParsed=candidate;
                        heldVersion=item.Version;
                        heldPercent=item.RolloutPercent;
                    }
                    continue;
                }
                best=item;bestVersion=candidate;
            }
            if(best==null)return null;
            string targetReason=urgent?urgentReason:null;
            if(best.Urgent==urgent&&String.Equals(best.UrgentReason,targetReason,StringComparison.Ordinal))return best;
            return new UpdateRelease {
                Tag=best.Tag,
                Draft=best.Draft,
                Prerelease=best.Prerelease,
                Body=best.Body,
                Assets=best.Assets,
                CloudMirrors=best.CloudMirrors,
                CloudNotice=best.CloudNotice,
                Highlights=best.Highlights,
                CloudMirrorOnly=best.CloudMirrorOnly,
                SponsorDirectAvailable=best.SponsorDirectAvailable,
                GhProxies=best.GhProxies,
                RolloutPercent=best.RolloutPercent,
                Urgent=urgent,
                UrgentReason=targetReason
            };
        }
        internal static Dictionary<string,UpdateAsset> ValidateAssets(UpdateRelease release,string version){
            if(release==null||release.Draft||release.Version!=version)throw new InvalidDataException("Release identity mismatch.");
            UpdateVersion.Parse(version);var result=new Dictionary<string,UpdateAsset>(StringComparer.Ordinal);
            foreach(string name in new[]{UpdateTrust.ZipName(version),"SHA256SUMS.txt","SHA256SUMS.txt.sig"}){
                var matches=(release.Assets??new UpdateAsset[0]).Where(a=>a!=null&&a.Name==name).ToArray();
                if(matches.Length!=1)throw new InvalidDataException("A required signed release attachment is missing or duplicated.");
                var asset=matches[0];
                string expected=release.SponsorDirectAvailable
                    ?UpdateTrust.SponsorAssetUrl(version,name)
                    :UpdateTrust.Repository+"/releases/download/"+Uri.EscapeDataString(release.Tag)+"/"+Uri.EscapeDataString(name);
                Uri uri;if(asset.Size<1||asset.Size>UpdateTrust.MaxDownloadBytes||!Uri.TryCreate(asset.Url,UriKind.Absolute,out uri)||uri.AbsoluteUri!=expected||asset.Url!=expected)throw new InvalidDataException("Release attachment does not belong to this repository.");
                result.Add(name,asset);
            }return result;
        }
    }
    internal static class UpdateText {
        internal const int MaxNotesLength=12000;
        static bool IsBidiFormatChar(char c){return c=='\u200e'||c=='\u200f'||c=='\u061c'||(c>='\u202a'&&c<='\u202e')||(c>='\u2066'&&c<='\u2069');}
        internal static string Notes(string value){
            if(String.IsNullOrEmpty(value))return "";
            var text=new StringBuilder(Math.Min(value.Length,MaxNotesLength));
            for(int i=0;i<value.Length;i++){
                char c=value[i];
                if(IsBidiFormatChar(c))continue;
                if(c=='\u2028'||c=='\u2029'){
                    if(text.Length>=MaxNotesLength)break;
                    text.Append('\n');
                    continue;
                }
                if(Char.IsHighSurrogate(c)){
                    if(i+1<value.Length&&Char.IsLowSurrogate(value[i+1])){
                        if(text.Length+2>MaxNotesLength)break;
                        text.Append(c);text.Append(value[i+1]);i++;
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                if(c=='\r'||c=='\n'||c=='\t'||!Char.IsControl(c)){
                    if(text.Length>=MaxNotesLength)break;
                    text.Append(c);
                }
            }
            return text.ToString();
        }
    }
    internal static class UpdateJson {
        internal static T Read<T>(byte[] value,bool dictionary=false){
            if(value==null||value.Length==0)throw new InvalidDataException("Update JSON payload is empty.");
            int start=value.Length>=3&&value[0]==0xEF&&value[1]==0xBB&&value[2]==0xBF?3:0;
            using(var stream=new MemoryStream(value,start,value.Length-start,false))return (T)new DataContractJsonSerializer(typeof(T),new DataContractJsonSerializerSettings {UseSimpleDictionaryFormat=dictionary}).ReadObject(stream);
        }
        internal static byte[] ReadBytes(string path,int limit){
            if(limit<0)throw new ArgumentOutOfRangeException("limit");
            UpdatePaths.NoLinks(path);
            using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))using(var output=new MemoryStream()){
                if(input.Length>limit)throw new InvalidDataException("Update metadata exceeds its limit.");byte[] buffer=new byte[8192];int count;
                while((count=input.Read(buffer,0,buffer.Length))!=0){if(output.Length+count>limit)throw new InvalidDataException("Update metadata exceeds its limit.");output.Write(buffer,0,count);}return output.ToArray();
            }
        }
        internal static T ReadFile<T>(string path,int limit){return Read<T>(ReadBytes(path,limit));}
        internal static string Text<T>(T value){using(var stream=new MemoryStream()){new DataContractJsonSerializer(typeof(T)).WriteObject(stream,value);return Encoding.UTF8.GetString(stream.ToArray());}}
    }
    [DataContract] internal sealed class UpdateReleaseIdentity {
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="appId")] public string AppId {get;set;}
        [DataMember(Name="version")] public string Version {get;set;}
        [DataMember(Name="configSchema")] public int ConfigSchema {get;set;}
        [DataMember(Name="engineSchema")] public int EngineSchema {get;set;}
    }
    [DataContract] internal sealed class UpdateManifest {
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="appId")] public string AppId {get;set;}
        [DataMember(Name="version")] public string Version {get;set;}
        [DataMember(Name="configSchema")] public int ConfigSchema {get;set;}
        [DataMember(Name="engineSchema")] public int EngineSchema {get;set;}
        [DataMember(Name="files")] public UpdateManifestFile[] Files {get;set;}
    }
    [DataContract] internal sealed class UpdateManifestFile {
        [DataMember(Name="path")] public string Path {get;set;}
        [DataMember(Name="length")] public long Length {get;set;}
        [DataMember(Name="sha256")] public string Sha256 {get;set;}
    }
    internal static class UpdatePaths {
        internal static void NoLinks(string path){
            for(string part=Path.GetFullPath(path);!String.IsNullOrEmpty(part);part=Path.GetDirectoryName(part)){
                FileAttributes attributes;
                try{attributes=File.GetAttributes(part);}
                catch(FileNotFoundException){continue;}
                catch(DirectoryNotFoundException){continue;}
                if((attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked update paths are not supported.");
            }
        }
        internal static string Resolve(string root,string relative){
            if(String.IsNullOrWhiteSpace(relative)||relative.Length>240||relative.Contains("\\")||Regex.IsMatch(relative,@"[:*?""<>|\x00-\x1f]")||relative.StartsWith("/",StringComparison.Ordinal))throw new InvalidDataException("Unsafe update path.");
            foreach(string segment in relative.Split('/'))if(segment.Length==0||segment=="."||segment==".."||segment.EndsWith(".",StringComparison.Ordinal)||segment.EndsWith(" ",StringComparison.Ordinal)||Regex.IsMatch(segment,@"\A(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|\z)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))throw new InvalidDataException("Unsafe update path segment.");
            string full=Path.GetFullPath(Path.Combine(root,relative.Replace('/',Path.DirectorySeparatorChar)));
            if(!full.StartsWith(Path.GetFullPath(root).TrimEnd('\\','/')+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Update path escapes its directory.");
            NoLinks(full);return full;
        }
        internal static void DeleteTree(string path){
            NoLinks(path);if(!Directory.Exists(path))return;
            foreach(string file in Directory.GetFiles(path)){NoLinks(file);File.Delete(file);}
            foreach(string directory in Directory.GetDirectories(path))DeleteTree(directory);
            Directory.Delete(path);
        }
    }

    // This entry point is also used with ephemeral test keys. Production callers always use PublicKeyXml.
    internal static class UpdatePackageVerifier {
        internal static readonly string[] RequiredFiles={"release.json","LICENSE","THIRD_PARTY_NOTICES.md","outputs/AtkMouseBattery.exe","scripts/Manifest.Common.ps1","scripts/Install.Common.ps1","scripts/Install-Startup.ps1","scripts/Uninstall-Startup.ps1","engine/server.py","engine/runtime/python.exe"};
        internal static void VerifySignature(byte[] sums,byte[] signature,string publicKey){
            VerifySignature(sums,signature,publicKey,UpdateTrust.ResolveBackupFor(publicKey));
        }
        // 主公钥验签失败时，若提供了非空且不同的备用公钥，则以同一签名格式（RSA PKCS#1 v1.5 + SHA-256）再验一次。
        internal static void VerifySignature(byte[] sums,byte[] signature,string publicKey,string backupPublicKey){
            // Package manifests permit 2 MiB; checksum callers retain their smaller limit.
            if(sums==null||sums.Length==0||sums.Length>2097152||signature==null||signature.Length==0||signature.Length>16384)throw new InvalidDataException("Release signature is missing or invalid.");
            if(String.IsNullOrWhiteSpace(publicKey))throw new InvalidDataException("Release signing public key is missing.");
            if(VerifyWithKey(sums,signature,publicKey))return;
            if(!String.IsNullOrWhiteSpace(backupPublicKey)&&!String.Equals(backupPublicKey,publicKey,StringComparison.Ordinal)){
                bool backupOk;
                try{backupOk=VerifyWithKey(sums,signature,backupPublicKey);}
                catch(CryptographicException ex){SafeDiagnostic.Transition("update_validation","backup_key_invalid:"+ex.GetType().Name);backupOk=false;}
                if(backupOk){SafeDiagnostic.Transition("update_validation","backup_key_verified");return;}
            }
            throw new InvalidDataException("Release signature verification failed.");
        }
        static bool VerifyWithKey(byte[] data,byte[] signature,string publicKey){
            using(var rsa=new RSACryptoServiceProvider()){
                rsa.PersistKeyInCsp=false;rsa.FromXmlString(publicKey);
                return rsa.VerifyData(data,CryptoConfig.MapNameToOID("SHA256"),signature);
            }
        }
        internal static string ExpectedHash(byte[] sums,string name){
            string value=new UTF8Encoding(false,true).GetString(sums);string result=null;
            foreach(string line in value.Split('\n')){
                string clean=line.TrimEnd('\r');if(clean.Length==0)continue;
                var match=Regex.Match(clean,@"\A([a-fA-F0-9]{64})  ([^\r\n]+)\z",RegexOptions.CultureInvariant);
                if(!match.Success)throw new InvalidDataException("Malformed signed checksums.");
                if(match.Groups[2].Value==name){if(result!=null)throw new InvalidDataException("Duplicate signed checksum.");result=match.Groups[1].Value;}
            }
            if(result==null)throw new InvalidDataException("The exact package filename is absent from signed checksums.");return result;
        }
        internal static string HashFile(string file){using(var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))using(var hash=SHA256.Create())return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-","").ToLowerInvariant();}
        internal static void VerifyAndExtract(string zipPath,byte[] sums,byte[] signature,string publicKey,string directory,string version,CancellationToken token,string backupPublicKey=null){
            if(sums==null||sums.Length>262144)throw new InvalidDataException("Release checksums are missing or too large.");
            VerifySignature(sums,signature,publicKey,backupPublicKey??UpdateTrust.ResolveBackupFor(publicKey));string name=UpdateTrust.ZipName(version);
            if(Path.GetFileName(zipPath)!=name)throw new InvalidDataException("The archive filename is not exact.");
            string expected=ExpectedHash(sums,name);UpdatePaths.NoLinks(zipPath);
            // Hash and unzip the same open handle. Another process cannot replace/write this ZIP
            // between authentication and extraction on Windows.
            using(var input=new FileStream(zipPath,FileMode.Open,FileAccess.Read,FileShare.Read)){
                if(input.Length<1||input.Length>UpdateTrust.MaxDownloadBytes)throw new InvalidDataException("Invalid update archive size.");
                using(var hash=SHA256.Create())if(!BitConverter.ToString(hash.ComputeHash(input)).Replace("-","").Equals(expected,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Signed package SHA256 mismatch.");
                token.ThrowIfCancellationRequested();input.Position=0;
                // v2.3+: online ZIPs stay clean by default (v2.0.x clients reject any extra entry), but an
                // offline-signed ZIP may carry a root package-manifest.json.sig. Accept it only when it verifies
                // against the archived manifest with the same trusted key; a tampered or foreign .sig is fatal.
                byte[] embeddedManifest=ReadVerifiedEmbeddedManifest(input,publicKey,backupPublicKey??UpdateTrust.ResolveBackupFor(publicKey),token);
                input.Position=0;
                if(embeddedManifest!=null)ExtractAndValidateStream(input,directory,version,token,allowManifestSignature:true,preverifiedManifestBytes:embeddedManifest);
                else ExtractAndValidateStream(input,directory,version,token);
            }
        }
        // Returns the verified manifest bytes when the archive root carries package-manifest.json.sig, or null for a clean ZIP.
        static byte[] ReadVerifiedEmbeddedManifest(Stream input,string publicKey,string backupPublicKey,CancellationToken token){
            using(var inspect=new ZipArchive(input,ZipArchiveMode.Read,true)){
                if(inspect.Entries.Count==0||inspect.Entries.Count>10000)throw new InvalidDataException("Invalid archive entry count.");
                ZipArchiveEntry manifestEntry=null,signatureEntry=null;
                foreach(var entry in inspect.Entries){
                    token.ThrowIfCancellationRequested();
                    if(entry.FullName.IndexOf('\\')>=0)throw new InvalidDataException("Archive entry path contains backslash.");string norm=entry.FullName;
                    if(norm.Equals("package-manifest.json",StringComparison.OrdinalIgnoreCase)){
                        if(manifestEntry!=null)throw new InvalidDataException("Duplicate package-manifest.json in archive.");
                        manifestEntry=entry;
                    }else if(norm.Equals("package-manifest.json.sig",StringComparison.OrdinalIgnoreCase)){
                        if(signatureEntry!=null)throw new InvalidDataException("Duplicate package-manifest.json.sig in archive.");
                        signatureEntry=entry;
                    }
                }
                if(signatureEntry==null)return null;
                if(manifestEntry==null)throw new InvalidDataException("Embedded manifest signature has no package manifest.");
                byte[] manifestBytes=ReadZipEntryBounded(manifestEntry,2097152);
                try{VerifySignature(manifestBytes,ReadZipEntryBounded(signatureEntry,16384),publicKey,backupPublicKey);}
                catch(CryptographicException){throw new InvalidDataException("Embedded package manifest signature verification failed.");}
                return manifestBytes;
            }
        }
        internal static void ExtractAndValidate(string zipPath,string directory,string version,CancellationToken token){
            using(var input=new FileStream(zipPath,FileMode.Open,FileAccess.Read,FileShare.Read))ExtractAndValidateStream(input,directory,version,token);
        }
        internal enum LocalZipSignatureKind {ChecksumFile,EmbeddedManifest,SiblingManifest}
        internal sealed class LocalZipVerification {
            internal string Version;
            internal string ZipSha256;
            internal LocalZipSignatureKind SignatureKind;
            internal byte[] ChecksumsBytes;
            internal byte[] SignatureBytes;
            internal bool EmbeddedManifestSignature;
        }
        static byte[] ReadZipEntryBounded(ZipArchiveEntry entry,int limit){
            if(entry==null||entry.Length<=0||entry.Length>limit)throw new InvalidDataException("Archive metadata entry exceeds limit.");
            using(var src=entry.Open())using(var ms=new MemoryStream()){
                byte[] buf=new byte[8192];int n;
                while((n=src.Read(buf,0,buf.Length))!=0){
                    if(ms.Length+n>limit)throw new InvalidDataException("Archive metadata entry exceeds limit.");
                    ms.Write(buf,0,n);
                }
                if(ms.Length!=entry.Length)throw new InvalidDataException("Truncated archive metadata entry.");
                return ms.ToArray();
            }
        }
        internal static LocalZipVerification VerifyAndExtractLocalZip(string zipPath,string directory,string publicKey,CancellationToken token,string backupPublicKey=null,string explicitSignaturePath=null){
            if(String.IsNullOrWhiteSpace(zipPath))throw new InvalidDataException("Local update archive path is missing.");
            if(!zipPath.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Local update package must be a .zip file.");
            string fullZip=Path.GetFullPath(zipPath);
            UpdatePaths.NoLinks(fullZip);
            if(!File.Exists(fullZip))throw new FileNotFoundException("Local update archive was not found.",fullZip);
            string resolvedKey=String.IsNullOrWhiteSpace(publicKey)?UpdateTrust.PublicKeyXml:publicKey;
            string resolvedBackup=backupPublicKey??UpdateTrust.ResolveBackupFor(resolvedKey);
            string zipDir=Path.GetDirectoryName(fullZip)??"";
            // Lock and read from the exact same open handle for hashing, metadata inspection, and extraction.
            using(var input=new FileStream(fullZip,FileMode.Open,FileAccess.Read,FileShare.Read)){
                if(input.Length<1||input.Length>UpdateTrust.MaxDownloadBytes)throw new InvalidDataException("Invalid local update archive size.");
                string actualZipHash;
                using(var sha=SHA256.Create()){
                    actualZipHash=BitConverter.ToString(sha.ComputeHash(input)).Replace("-","").ToLowerInvariant();
                }
                token.ThrowIfCancellationRequested();
                input.Position=0;
                string detectedVersion;
                string wrapperPrefix="";
                byte[] manifestBytes=null;
                byte[] embeddedManifestSig=null;
                using(var inspect=new ZipArchive(input,ZipArchiveMode.Read,true)){
                    if(inspect.Entries.Count==0||inspect.Entries.Count>10000)throw new InvalidDataException("Invalid archive entry count.");
                    // Detect a single safe top-level wrapper folder (common when netdisks package a folder as .zip).
                    bool hasRootManifest=false;
                    var topSegments=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach(var entry in inspect.Entries){
                        if(entry.FullName.IndexOf('\\')>=0)throw new InvalidDataException("Archive entry path contains backslash.");string norm=entry.FullName;
                        if(norm.Equals("package-manifest.json",StringComparison.OrdinalIgnoreCase)||norm.Equals("release.json",StringComparison.OrdinalIgnoreCase)){
                            hasRootManifest=true;
                        }
                        int slash=norm.IndexOf('/');
                        if(slash>0)topSegments.Add(norm.Substring(0,slash));
                        else if(slash<0)topSegments.Add("");
                    }
                    if(!hasRootManifest&&topSegments.Count==1){
                        foreach(var seg in topSegments){
                            if(seg.Length>0&&seg!="."&&seg!=".."&&seg.IndexOf(':')<0)wrapperPrefix=seg+"/";
                        }
                    }
                    ZipArchiveEntry releaseEntry=null,manifestEntry=null,manifestSigEntry=null;
                    foreach(var entry in inspect.Entries){
                        token.ThrowIfCancellationRequested();
                        if(entry.FullName.IndexOf('\\')>=0)throw new InvalidDataException("Archive entry path contains backslash.");string norm=entry.FullName;
                        if(wrapperPrefix.Length>0){
                            if(!norm.StartsWith(wrapperPrefix,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Archive contains entries outside wrapper folder.");
                            norm=norm.Substring(wrapperPrefix.Length);
                        }
                        if(norm.Length==0||norm.EndsWith("/",StringComparison.Ordinal))continue;
                        if(norm.Equals("release.json",StringComparison.OrdinalIgnoreCase)){
                            if(releaseEntry!=null)throw new InvalidDataException("Duplicate release.json in archive.");
                            releaseEntry=entry;
                        }else if(norm.Equals("package-manifest.json",StringComparison.OrdinalIgnoreCase)){
                            if(manifestEntry!=null)throw new InvalidDataException("Duplicate package-manifest.json in archive.");
                            manifestEntry=entry;
                        }else if(norm.Equals("package-manifest.json.sig",StringComparison.OrdinalIgnoreCase)){
                            if(manifestSigEntry!=null)throw new InvalidDataException("Duplicate package-manifest.json.sig in archive.");
                            manifestSigEntry=entry;
                        }
                    }
                    if(releaseEntry==null||manifestEntry==null)throw new InvalidDataException("Local archive is missing release.json or package-manifest.json.");
                    var releaseMeta=UpdateJson.Read<UpdateReleaseIdentity>(ReadZipEntryBounded(releaseEntry,65536));
                    if(releaseMeta==null||releaseMeta.Schema!=1||releaseMeta.AppId!=UpdateTrust.AppId)throw new InvalidDataException("Local archive release identity is invalid.");
                    UpdateVersion.Parse(releaseMeta.Version);
                    detectedVersion=releaseMeta.Version;
                    manifestBytes=ReadZipEntryBounded(manifestEntry,2097152);
                    if(manifestSigEntry!=null)embeddedManifestSig=ReadZipEntryBounded(manifestSigEntry,16384);
                }

                // Offline RSA signature verification (primary key + Wave 1 BackupPublicKeyXml fallback):
                // 1) Explicit external signature (used by CLI re-verification),
                // 2) Embedded package-manifest.json.sig inside the ZIP,
                // 3) Companion SHA256SUMS.txt + SHA256SUMS.txt.sig beside the ZIP,
                // 4) Companion package-manifest.json.sig beside the ZIP.
                LocalZipSignatureKind sigKind=LocalZipSignatureKind.EmbeddedManifest;
                byte[] verifiedSums=null;
                byte[] verifiedSig=null;
                bool signatureVerified=false;
                Exception lastSigError=null;

                if(!String.IsNullOrWhiteSpace(explicitSignaturePath)){
                    string fullSig=Path.GetFullPath(explicitSignaturePath);
                    UpdatePaths.NoLinks(fullSig);
                    byte[] extSig=UpdateJson.ReadBytes(fullSig,16384);
                    VerifySignature(manifestBytes,extSig,resolvedKey,resolvedBackup);
                    sigKind=LocalZipSignatureKind.SiblingManifest;
                    verifiedSig=extSig;
                    signatureVerified=true;
                }
                if(!signatureVerified&&embeddedManifestSig!=null){
                    try{
                        VerifySignature(manifestBytes,embeddedManifestSig,resolvedKey,resolvedBackup);
                        sigKind=LocalZipSignatureKind.EmbeddedManifest;
                        verifiedSig=embeddedManifestSig;
                        signatureVerified=true;
                    }catch(Exception ex){lastSigError=ex;}
                }
                if(!signatureVerified&&!String.IsNullOrEmpty(zipDir)){
                    string sumsPath=Path.Combine(zipDir,"SHA256SUMS.txt");
                    string sumsSigPath=Path.Combine(zipDir,"SHA256SUMS.txt.sig");
                    if(File.Exists(sumsPath)&&File.Exists(sumsSigPath)){
                        try{
                            byte[] sumsBytes=UpdateJson.ReadBytes(sumsPath,262144);
                            byte[] sigBytes=UpdateJson.ReadBytes(sumsSigPath,16384);
                            VerifySignature(sumsBytes,sigBytes,resolvedKey,resolvedBackup);
                            string expectedName=UpdateTrust.ZipName(detectedVersion);
                            string expectedHash=ExpectedHash(sumsBytes,expectedName);
                            if(!actualZipHash.Equals(expectedHash,StringComparison.OrdinalIgnoreCase)){
                                throw new InvalidDataException("Local archive SHA-256 does not match signed SHA256SUMS.txt.");
                            }
                            sigKind=LocalZipSignatureKind.ChecksumFile;
                            verifiedSums=sumsBytes;
                            verifiedSig=sigBytes;
                            signatureVerified=true;
                        }catch(Exception ex){lastSigError=ex;}
                    }
                }
                if(!signatureVerified&&!String.IsNullOrEmpty(zipDir)){
                    string siblingManifestSigPath=Path.Combine(zipDir,"package-manifest.json.sig");
                    if(File.Exists(siblingManifestSigPath)){
                        try{
                            byte[] sigBytes=UpdateJson.ReadBytes(siblingManifestSigPath,16384);
                            VerifySignature(manifestBytes,sigBytes,resolvedKey,resolvedBackup);
                            sigKind=LocalZipSignatureKind.SiblingManifest;
                            verifiedSig=sigBytes;
                            signatureVerified=true;
                        }catch(Exception ex){lastSigError=ex;}
                    }
                }
                if(!signatureVerified){
                    throw new InvalidDataException("Local archive offline signature verification failed.",lastSigError);
                }

                token.ThrowIfCancellationRequested();
                input.Position=0;
                ExtractAndValidateStream(input,directory,detectedVersion,token,allowManifestSignature:embeddedManifestSig!=null,preverifiedManifestBytes:manifestBytes,stripWrapperPrefix:wrapperPrefix);
                return new LocalZipVerification {
                    Version=detectedVersion,
                    ZipSha256=actualZipHash,
                    SignatureKind=sigKind,
                    ChecksumsBytes=verifiedSums,
                    SignatureBytes=verifiedSig,
                    EmbeddedManifestSignature=embeddedManifestSig!=null
                };
            }
        }
        internal static LocalZipVerification VerifyAndCopyUnpackedDirectory(string sourceDirectory,string destinationDirectory,string publicKeyXml,CancellationToken token,string backupPublicKeyXml=null){
            if(String.IsNullOrWhiteSpace(sourceDirectory))throw new InvalidDataException("Unpacked update folder path is missing.");
            string fullSrc=Path.GetFullPath(sourceDirectory);
            UpdatePaths.NoLinks(fullSrc);
            if(!Directory.Exists(fullSrc))throw new DirectoryNotFoundException("Unpacked update folder was not found.");
            string releasePath=UpdatePaths.Resolve(fullSrc,"release.json");
            var releaseMeta=UpdateJson.ReadFile<UpdateReleaseIdentity>(releasePath,65536);
            if(releaseMeta==null||releaseMeta.Schema!=1||releaseMeta.AppId!=UpdateTrust.AppId)throw new InvalidDataException("Unpacked update release identity is invalid.");
            UpdateVersion.Parse(releaseMeta.Version);
            string sigPath=UpdatePaths.Resolve(fullSrc,"package-manifest.json.sig");
            if(!File.Exists(sigPath))throw new InvalidDataException("Unpacked update folder is missing package-manifest.json.sig.");
            string resolvedKey=publicKeyXml??UpdateTrust.PublicKeyXml;
            string resolvedBackup=backupPublicKeyXml??UpdateTrust.ResolveBackupFor(resolvedKey);
            VerifyUnpackedDirectory(fullSrc,releaseMeta.Version,sigPath,token,resolvedKey,resolvedBackup);
            string manifestPath=UpdatePaths.Resolve(fullSrc,"package-manifest.json");
            byte[] manifestBytes=UpdateJson.ReadBytes(manifestPath,2097152);
            byte[] sigBytes=UpdateJson.ReadBytes(sigPath,16384);
            var manifest=UpdateJson.Read<UpdateManifest>(manifestBytes);
            string fullDst=Path.GetFullPath(destinationDirectory);
            UpdatePaths.NoLinks(fullDst);
            if(Directory.Exists(fullDst)||File.Exists(fullDst))throw new InvalidDataException("Staging requires a fresh directory.");
            Directory.CreateDirectory(fullDst);
            try{
                File.Copy(manifestPath,UpdatePaths.Resolve(fullDst,"package-manifest.json"),false);
                File.Copy(sigPath,UpdatePaths.Resolve(fullDst,"package-manifest.json.sig"),false);
                long total=0;
                foreach(var entry in manifest.Files){
                    token.ThrowIfCancellationRequested();
                    if(entry==null)throw new InvalidDataException("Invalid manifest entry.");
                    string srcFile=UpdatePaths.Resolve(fullSrc,entry.Path);
                    string dstFile=UpdatePaths.Resolve(fullDst,entry.Path);
                    UpdatePaths.NoLinks(srcFile);
                    string parent=Path.GetDirectoryName(dstFile);
                    if(!Directory.Exists(parent))Directory.CreateDirectory(parent);
                    File.Copy(srcFile,dstFile,false);
                    total+=entry.Length;
                    if(total>UpdateTrust.MaxExpandedBytes)throw new InvalidDataException("Unpacked update exceeds maximum allowed size.");
                }
                ValidateDirectory(fullDst,releaseMeta.Version,token,allowManifestSignature:true,preverifiedManifestBytes:manifestBytes);
                return new LocalZipVerification {
                    Version=releaseMeta.Version,
                    ZipSha256="",
                    SignatureKind=LocalZipSignatureKind.SiblingManifest,
                    ChecksumsBytes=null,
                    SignatureBytes=sigBytes,
                    EmbeddedManifestSignature=true
                };
            }catch{
                try{UpdatePaths.DeleteTree(fullDst);}catch(Exception ex){SafeDiagnostic.Transition("update_validation","cleanup_unpacked:"+ex.GetType().Name);}
                throw;
            }
        }
        internal static int RunCliVerifyLocalZip(string[] args){
            try{
                if(args==null||(args.Length!=4&&args.Length!=5)||args[0]!="--verify-local-zip")return 1;
                string zipPath=Path.GetFullPath(args[1]);
                string expectedVersion=args[2];
                string destination=Path.GetFullPath(args[3]);
                string explicitSig=args.Length==5&&!String.IsNullOrWhiteSpace(args[4])?Path.GetFullPath(args[4]):null;
                UpdateVersion.Parse(expectedVersion);
                var result=VerifyAndExtractLocalZip(zipPath,destination,UpdateTrust.PublicKeyXml,CancellationToken.None,null,explicitSig);
                return String.Equals(result.Version,expectedVersion,StringComparison.Ordinal)?0:1;
            }catch(Exception){return 1;}
        }
        static void ExtractAndValidateStream(Stream input,string directory,string version,CancellationToken token,bool allowManifestSignature=false,byte[] preverifiedManifestBytes=null,string stripWrapperPrefix=""){
            if(String.IsNullOrWhiteSpace(directory))throw new InvalidDataException("Extraction directory is missing.");
            directory=Path.GetFullPath(directory);
            UpdateVersion.Parse(version);UpdatePaths.NoLinks(directory);if(Directory.Exists(directory)||File.Exists(directory))throw new InvalidDataException("Extraction requires a fresh directory.");
            try {
                using(var zip=new ZipArchive(input,ZipArchiveMode.Read,true)){
                    if(zip.Entries.Count==0||zip.Entries.Count>10000)throw new InvalidDataException("Invalid archive entry count.");
                    var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long expanded=0;
                    // Inspect the entire archive before writing the first entry.
                    foreach(var entry in zip.Entries){
                        token.ThrowIfCancellationRequested();
                        if(entry.FullName.IndexOf('\\')>=0)throw new InvalidDataException("Archive entry path contains backslash.");string norm=entry.FullName;
                        if(!String.IsNullOrEmpty(stripWrapperPrefix)){
                            if(!norm.StartsWith(stripWrapperPrefix,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Archive entry outside wrapper folder.");
                            norm=norm.Substring(stripWrapperPrefix.Length);
                            if(norm.Length==0||norm=="/")continue;
                        }
                        bool dir=norm.EndsWith("/",StringComparison.Ordinal);string relative=dir?norm.Substring(0,norm.Length-1):norm;
                        UpdatePaths.Resolve(directory,relative);int type=(entry.ExternalAttributes>>16)&0xF000;
                        if(!paths.Add(relative)||(entry.ExternalAttributes&0x400)!=0||type!=0&&type!=(dir?0x4000:0x8000)||dir&&entry.Length!=0)throw new InvalidDataException("Linked, special or duplicate ZIP entry.");
                        if(entry.Length<0||entry.Length>UpdateTrust.MaxExpandedBytes-expanded)throw new InvalidDataException("Expanded update exceeds its limit.");expanded+=entry.Length;
                    }
                    Directory.CreateDirectory(directory);
                    foreach(var entry in zip.Entries){
                        token.ThrowIfCancellationRequested();
                        if(entry.FullName.IndexOf('\\')>=0)throw new InvalidDataException("Archive entry path contains backslash.");string norm=entry.FullName;
                        if(!String.IsNullOrEmpty(stripWrapperPrefix)){
                            norm=norm.Substring(stripWrapperPrefix.Length);
                            if(norm.Length==0||norm=="/")continue;
                        }
                        bool dir=norm.EndsWith("/",StringComparison.Ordinal);string file=UpdatePaths.Resolve(directory,dir?norm.Substring(0,norm.Length-1):norm);
                        if(dir){Directory.CreateDirectory(file);continue;}Directory.CreateDirectory(Path.GetDirectoryName(file));
                        using(var source=entry.Open())using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                            byte[] buffer=new byte[65536];long total=0;int count;
                            while((count=source.Read(buffer,0,buffer.Length))!=0){token.ThrowIfCancellationRequested();total+=count;if(total>entry.Length)throw new InvalidDataException("Archive entry length mismatch.");output.Write(buffer,0,count);}if(total!=entry.Length)throw new InvalidDataException("Truncated archive entry.");
                        }
                    }
                }
                ValidateDirectory(directory,version,token,allowManifestSignature:allowManifestSignature,preverifiedManifestBytes:preverifiedManifestBytes);
            }catch{
                try{UpdatePaths.DeleteTree(directory);}
                catch(Exception cleanupError){SafeDiagnostic.Transition("update_validation","cleanup_extract:"+cleanupError.GetType().Name);}
                throw;
            }
        }
        static bool BytesEqual(byte[] a,byte[] b){
            if(a==null||b==null||a.Length!=b.Length)return false;
            int diff=0;
            for(int i=0;i<a.Length;i++)diff|=a[i]^b[i];
            return diff==0;
        }
        static void CollectFilesNoLinks(string root,string current,List<string> files){
            UpdatePaths.NoLinks(current);
            foreach(string file in Directory.GetFiles(current)){UpdatePaths.NoLinks(file);files.Add(file);}
            foreach(string dir in Directory.GetDirectories(current))CollectFilesNoLinks(root,dir,files);
        }
        internal static void VerifyUnpackedDirectory(string unpackedDirectory,string expectedVersion,string signaturePath,CancellationToken token,string publicKeyXml=null,string backupPublicKeyXml=null){
            token.ThrowIfCancellationRequested();UpdateVersion.Parse(expectedVersion);
            unpackedDirectory=Path.GetFullPath(unpackedDirectory);UpdatePaths.NoLinks(unpackedDirectory);
            if(!Directory.Exists(unpackedDirectory))throw new DirectoryNotFoundException("Unpacked package directory is missing.");
            string manifestPath=UpdatePaths.Resolve(unpackedDirectory,"package-manifest.json");
            string rootSignaturePath=UpdatePaths.Resolve(unpackedDirectory,"package-manifest.json.sig");
            string activeSignaturePath=String.IsNullOrWhiteSpace(signaturePath)?rootSignaturePath:Path.GetFullPath(signaturePath);
            UpdatePaths.NoLinks(manifestPath);UpdatePaths.NoLinks(rootSignaturePath);UpdatePaths.NoLinks(activeSignaturePath);
            byte[] manifestBytes=UpdateJson.ReadBytes(manifestPath,2097152),sigBytes=UpdateJson.ReadBytes(activeSignaturePath,16384);
            string resolvedKey=publicKeyXml??UpdateTrust.PublicKeyXml;
            string resolvedBackup=backupPublicKeyXml??UpdateTrust.ResolveBackupFor(resolvedKey);
            VerifySignature(manifestBytes,sigBytes,resolvedKey,resolvedBackup);
            if(!String.Equals(activeSignaturePath,rootSignaturePath,StringComparison.OrdinalIgnoreCase)){
                if(!File.Exists(rootSignaturePath))throw new InvalidDataException("Package manifest signature is missing.");
                byte[] rootSigBytes=UpdateJson.ReadBytes(rootSignaturePath,16384);
                VerifySignature(manifestBytes,rootSigBytes,resolvedKey,resolvedBackup);
                if(!BytesEqual(sigBytes,rootSigBytes))throw new InvalidDataException("Root package manifest signature does not match external signature.");
            }
            token.ThrowIfCancellationRequested();
            ValidateDirectory(unpackedDirectory,expectedVersion,token,allowManifestSignature:true,preverifiedManifestBytes:manifestBytes);
        }
        internal static int RunCliVerifyUnpacked(string[] args){
            try {
                if(args==null||(args.Length!=3&&args.Length!=4)||args[0]!="--verify-unpacked-package")return 1;
                string version=args[2];UpdateVersion.Parse(version);
                VerifyUnpackedDirectory(Path.GetFullPath(args[1]),version,args.Length==4?Path.GetFullPath(args[3]):null,CancellationToken.None);
                return 0;
            }catch(Exception){return 1;}
        }
        internal static void ValidateDirectory(string directory,string version,CancellationToken token,bool allowManifestSignature=false,byte[] preverifiedManifestBytes=null){
            if(String.IsNullOrWhiteSpace(directory))throw new InvalidDataException("Update directory is missing.");
            directory=Path.GetFullPath(directory);
            var release=UpdateJson.ReadFile<UpdateReleaseIdentity>(UpdatePaths.Resolve(directory,"release.json"),65536);
            var manifest=preverifiedManifestBytes!=null?UpdateJson.Read<UpdateManifest>(preverifiedManifestBytes):UpdateJson.ReadFile<UpdateManifest>(UpdatePaths.Resolve(directory,"package-manifest.json"),2097152);
            if(release==null||manifest==null||release.Schema!=1||release.AppId!=UpdateTrust.AppId||release.Version!=version||release.ConfigSchema!=1||release.EngineSchema!=1&&release.EngineSchema!=2||manifest.Schema!=1||manifest.AppId!=UpdateTrust.AppId||manifest.Version!=version||manifest.ConfigSchema!=release.ConfigSchema||manifest.EngineSchema!=release.EngineSchema||manifest.Files==null||manifest.Files.Length==0||manifest.Files.Length>5000)throw new InvalidDataException("Update package identity, version or schema mismatch.");
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in manifest.Files){
                token.ThrowIfCancellationRequested();if(entry==null)throw new InvalidDataException("Invalid manifest entry.");string file=UpdatePaths.Resolve(directory,entry.Path);
                if(!seen.Add(entry.Path)||entry.Path.Equals("package-manifest.json",StringComparison.OrdinalIgnoreCase)||entry.Path.Equals("package-manifest.json.sig",StringComparison.OrdinalIgnoreCase)||entry.Path.Equals(".myfinder-device-battery-install.json",StringComparison.OrdinalIgnoreCase)||entry.Length<0||!Regex.IsMatch(entry.Sha256??"",@"\A[a-fA-F0-9]{64}\z")||!File.Exists(file)||new FileInfo(file).Length!=entry.Length||!HashFile(file).Equals(entry.Sha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Update package file is missing or changed.");
            }
            foreach(string file in RequiredFiles)if(!seen.Contains(file))throw new InvalidDataException("Required installer payload is absent.");
            if(allowManifestSignature){
                string signature=UpdatePaths.Resolve(directory,"package-manifest.json.sig");
                if(!File.Exists(signature))throw new InvalidDataException("Package manifest signature is missing.");
                seen.Add("package-manifest.json.sig");
            }
            // Unlike a manual installation, the signed update must not carry unlisted executables/scripts.
            seen.Add("package-manifest.json");
            var diskFiles=new List<string>();
            CollectFilesNoLinks(directory,directory,diskFiles);
            string normRoot=directory.TrimEnd('\\','/');
            string normPrefix=normRoot+Path.DirectorySeparatorChar;
            foreach(string file in diskFiles){
                if(file.Length<=normPrefix.Length||!file.StartsWith(normPrefix,StringComparison.OrdinalIgnoreCase)||!seen.Contains(file.Substring(normPrefix.Length).Replace('\\','/')))throw new InvalidDataException("Unlisted update payload.");
            }
        }
    }

    internal static class UpdateInstallPaths {
        internal static string Normalize(string path) {
            if(String.IsNullOrWhiteSpace(path))return null;
            string trimmed=path.Trim();
            if(trimmed.Length>=2&&((trimmed[0]=='"'&&trimmed[trimmed.Length-1]=='"')||(trimmed[0]=='\''&&trimmed[trimmed.Length-1]=='\'')))trimmed=trimmed.Substring(1,trimmed.Length-2).Trim();
            if(trimmed.Length==0||trimmed.Length>240)return null;
            foreach(char c in trimmed)if(Char.IsControl(c))return null;
            if(trimmed.StartsWith(@"\\",StringComparison.Ordinal)||!Regex.IsMatch(trimmed,@"\A[A-Za-z]:[\\/]"))return null;
            try { return Path.GetFullPath(trimmed).TrimEnd('\\','/'); }
            catch(Exception) { return null; }
        }
        internal static bool IsSameDirectory(string first,string second) {
            string a=Normalize(first),b=Normalize(second);
            return a!=null&&b!=null&&String.Equals(a,b,StringComparison.OrdinalIgnoreCase);
        }
        internal static bool IsNested(string first,string second) {
            string a=Normalize(first),b=Normalize(second);
            if(a==null||b==null)return false;
            if(String.Equals(a,b,StringComparison.OrdinalIgnoreCase))return true;
            string sep=Path.DirectorySeparatorChar.ToString();
            return a.StartsWith(b+sep,StringComparison.OrdinalIgnoreCase)||b.StartsWith(a+sep,StringComparison.OrdinalIgnoreCase);
        }
        internal static bool HasReparseAncestor(string fullPath,Func<string,FileAttributes> getAttributes=null) {
            if(String.IsNullOrWhiteSpace(fullPath))return true;
            var reader=getAttributes??File.GetAttributes;
            string root=(Path.GetPathRoot(fullPath)??"").TrimEnd('\\','/');
            for(string cursor=fullPath.TrimEnd('\\','/');!String.IsNullOrEmpty(cursor)&&!String.Equals(cursor,root,StringComparison.OrdinalIgnoreCase);) {
                string parent=Path.GetDirectoryName(cursor);
                string next=String.IsNullOrEmpty(parent)||String.Equals(parent,cursor,StringComparison.OrdinalIgnoreCase)?null:parent.TrimEnd('\\','/');
                FileAttributes attributes;
                try { attributes=reader(cursor); }
                catch(FileNotFoundException) { cursor=next; continue; }
                catch(DirectoryNotFoundException) { cursor=next; continue; }
                catch(UnauthorizedAccessException ex) { SafeDiagnostic.Transition("update_validation","reparse_attr_err:"+ex.GetType().Name); return true; }
                catch(IOException ex) { SafeDiagnostic.Transition("update_validation","reparse_attr_err:"+ex.GetType().Name); return true; }
                if((attributes&FileAttributes.ReparsePoint)!=0)return true;
                cursor=next;
            }
            return false;
        }
        static bool HasValidOwnershipMarker(string directory) {
            string marker=Path.Combine(directory,".myfinder-device-battery-install.json");
            if(!File.Exists(marker))return false;
            try {
                if((File.GetAttributes(marker)&FileAttributes.ReparsePoint)!=0)return false;
                var properties=UpdateJson.Read<Dictionary<string,object>>(UpdateJson.ReadBytes(marker,2097152),true);
                string appId=null,location=null;int schema=0;
                foreach(var pair in properties) {
                    if(pair.Key.Equals("AppId",StringComparison.OrdinalIgnoreCase))appId=pair.Value as string;
                    else if(pair.Key.Equals("InstallDirectory",StringComparison.OrdinalIgnoreCase))location=pair.Value as string;
                    else if(pair.Key.Equals("Schema",StringComparison.OrdinalIgnoreCase)&&pair.Value!=null)Int32.TryParse(Convert.ToString(pair.Value,CultureInfo.InvariantCulture),NumberStyles.Integer,CultureInfo.InvariantCulture,out schema);
                }
                return String.Equals(appId,UpdateTrust.AppId,StringComparison.Ordinal)&&(schema==1||schema==2)&&IsSameDirectory(location,directory);
            } catch(Exception) { return false; }
        }
        static bool CheckWritable(string fullPath,out string error) {
            error=null;
            string probeDir=fullPath;
            while(!Directory.Exists(probeDir)) {
                if(File.Exists(probeDir)){error="目标路径的父路径不是文件夹，请选择有效目录。";return false;}
                string parent=Path.GetDirectoryName(probeDir);
                if(String.IsNullOrEmpty(parent)||String.Equals(parent,probeDir,StringComparison.OrdinalIgnoreCase)){error="目标磁盘或上级目录不存在。";return false;}
                probeDir=parent;
            }
            if(HasReparseAncestor(probeDir)){error="不支持包含符号链接或目录联接的路径。";return false;}
            string probe=Path.Combine(probeDir,".myfinder-write-probe-"+Guid.NewGuid().ToString("N")+".tmp");
            try {
                using(new FileStream(probe,FileMode.CreateNew,FileAccess.Write,FileShare.None)){}
                return true;
            } catch(Exception) {
                error="当前用户对该目录没有写入权限，请选择其他可写目录（勿选需管理员权限的目录）。";
                return false;
            } finally {
                try { if(File.Exists(probe))File.Delete(probe); } catch(Exception ex) { SafeDiagnostic.Transition("update_validation","cleanup_probe:"+ex.GetType().Name); }
            }
        }
        internal static bool TryValidateTarget(string candidate,string currentInstallDirectory,string dataDirectory,out string normalized,out string error,bool checkWritable=true) {
            normalized=null;error=null;
            if(String.IsNullOrWhiteSpace(candidate)){error="安装路径不能为空。";return false;}
            string full=Normalize(candidate);
            if(full==null){error="请选择本地磁盘上的绝对路径（不支持相对路径、网络路径或过长路径）。";return false;}
            string driveRoot=Path.GetPathRoot(full);
            try {
                var drive=new DriveInfo(driveRoot);
                if(drive.DriveType!=DriveType.Fixed){error="请选择本地固定磁盘上的目录（不支持网络盘或只读介质）。";return false;}
            } catch(Exception) { error="目标磁盘不可访问，请选择本地固定磁盘上的目录。";return false; }
            string[] forbidden={
                driveRoot,dataDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };
            foreach(string item in forbidden) {
                if(!String.IsNullOrWhiteSpace(item)&&String.Equals(full,item.TrimEnd('\\','/'),StringComparison.OrdinalIgnoreCase)) {
                    error="不能直接选择磁盘根目录、系统目录或程序数据目录，请新建独立子文件夹。";
                    return false;
                }
            }
            if(!String.IsNullOrWhiteSpace(dataDirectory)&&IsNested(full,dataDirectory)) {
                error="安装目录不能与程序数据目录相同或互相包含。";
                return false;
            }
            string currentFull=Normalize(currentInstallDirectory);
            if(currentFull!=null&&!String.Equals(full,currentFull,StringComparison.OrdinalIgnoreCase)&&IsNested(full,currentFull)) {
                error="新安装目录不能位于当前安装目录内部或包含当前安装目录。";
                return false;
            }
            if(HasReparseAncestor(full)){error="不支持包含符号链接或目录联接的路径。";return false;}
            if(File.Exists(full)){error="目标路径已被同名文件占用，请选择文件夹。";return false;}
            try { UpdatePaths.Resolve(full,"outputs/AtkMouseBattery.exe"); }
            catch(Exception) { error="目标路径包含无效目录名或受限符号链接，请重新选择。";return false; }
            if(Directory.Exists(full)) {
                bool hasEntries;
                try { hasEntries=Directory.EnumerateFileSystemEntries(full).Any(); }
                catch(Exception) { error="无法读取目标目录内容，请检查目录权限。";return false; }
                if(hasEntries&&!HasValidOwnershipMarker(full)) {
                    error="目标目录已有其他文件，请新建或选择一个空目录。";
                    return false;
                }
            }
            if(checkWritable&&!CheckWritable(full,out error))return false;
            normalized=full;
            return true;
        }
        internal static string ValidateTargetOrThrow(string candidate,string currentInstallDirectory,string dataDirectory,bool checkWritable=true) {
            string normalized,error;
            if(!TryValidateTarget(candidate,currentInstallDirectory,dataDirectory,out normalized,out error,checkWritable))throw new InvalidDataException(error);
            return normalized;
        }
    }
}
