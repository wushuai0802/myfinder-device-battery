using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AtkBattery {
    internal sealed class StoppedFamilyDevice {
        internal string MemoryKey;
        internal string DisplayName;
    }

    // Per-device "this reading is wrong (stop experimental matching)" switch.
    // Persistence reuses RecordDisable: the engine's per-unit "disabled" flag in
    // family-memory.json, keyed by memoryKey, restorable from Settings. Text is
    // inline (Localization.T fallbacks) so Localization.cs is untouched.
    internal enum FamilyInaccurateAction { Hidden, Busy, Confirm }

    internal static class FamilyInaccurateSwitch {
        internal const string MenuKey="menu.family_inaccurate";
        internal const string MenuZh="此设备读数不准（停用实验性匹配）…"; // hygiene:allow-cjk (Localization.T fallback)
        internal const string BusyKey="menu.family_inaccurate.busy";
        internal const string BusyZh="另一项读取设置正在处理（busy），请稍后再试；本设备暂未停用"; // hygiene:allow-cjk (Localization.T fallback)
        internal const string ConfirmTitleKey="menu.family_inaccurate.title";
        internal const string ConfirmTitleZh="停用此设备的实验性匹配"; // hygiene:allow-cjk (Localization.T fallback)
        internal const string ConfirmKey="menu.family_inaccurate.confirm";
        internal const string ConfirmZh="将不再向「{0}」发送实验性电量查询，卡片会移除，以免显示错误电量。\n之后可随时在「设置 → 已停止读取的设备」中恢复。"; // hygiene:allow-cjk (Localization.T fallback)

        internal static FamilyInaccurateAction Decide(bool canStopFamily,bool familyOpBusy){
            if(!canStopFamily)return FamilyInaccurateAction.Hidden;
            return familyOpBusy?FamilyInaccurateAction.Busy:FamilyInaccurateAction.Confirm;
        }

        internal static string ConfirmText(string template,string displayName){
            string name=FamilyMemoryJson.CleanDisplayName(displayName)??FamilyMemoryJson.DefaultDisplayName;
            return (String.IsNullOrEmpty(template)?ConfirmZh:template).Replace("{0}",name);
        }
    }

    internal static class FamilyMemoryJson {
        internal const int MaxEntries=256;
        internal const int MaxFileBytes=262144;
        internal const int MaxCorruptBackupBytes=4*1024*1024;
        internal const int MaxDisplayNameLength=32;
        internal const string DefaultDisplayName="未命名设备";
        static readonly Regex MemoryKeyPattern=new Regex(@"\A[a-z0-9_-]{1,48}\|unit-[a-f0-9]{24}\z",RegexOptions.CultureInvariant);
        static readonly UTF8Encoding Utf8NoBom=new UTF8Encoding(false,true);

        internal static bool IsValidMemoryKey(string key){
            return !String.IsNullOrEmpty(key)&&MemoryKeyPattern.IsMatch(key);
        }

        static bool IsBidiOrFormatControl(char c){
            return c==0x061C||c==0x200E||c==0x200F||(c>=0x202A&&c<=0x202E)||(c>=0x2066&&c<=0x2069);
        }

        internal static string CleanDisplayName(string value){
            if(String.IsNullOrWhiteSpace(value))return null;
            string trimmed=value.Trim();
            var cleaned=new StringBuilder();
            for(int i=0;i<trimmed.Length;i++){
                char c=trimmed[i];
                if(Char.IsHighSurrogate(c)){
                    if(i+1<trimmed.Length&&Char.IsLowSurrogate(trimmed[i+1])){
                        if(cleaned.Length+2>MaxDisplayNameLength)break;
                        cleaned.Append(c);
                        cleaned.Append(trimmed[++i]);
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c)||Char.IsControl(c)||IsBidiOrFormatControl(c))continue;
                if(cleaned.Length>=MaxDisplayNameLength)break;
                cleaned.Append(c);
            }
            string text=cleaned.ToString().Trim();
            if(text.Length>0&&Char.IsHighSurrogate(text[text.Length-1]))text=text.Substring(0,text.Length-1).Trim();
            return text.Length==0?null:text;
        }

        internal static object ParseBytes(byte[] raw){
            if(raw==null||raw.Length==0||raw.Length>MaxFileBytes)throw new InvalidDataException("family_memory_size");
            int start=raw.Length>=3&&raw[0]==0xEF&&raw[1]==0xBB&&raw[2]==0xBF?3:0;
            if(start>0){
                var trimmed=new byte[raw.Length-start];
                Buffer.BlockCopy(raw,start,trimmed,0,trimmed.Length);
                raw=trimmed;
            }
            return PackJson.Parse(raw);
        }

        internal static object ParseText(string json){
            if(String.IsNullOrEmpty(json))throw new InvalidDataException("family_memory_empty");
            byte[] raw;
            try{raw=Utf8NoBom.GetBytes(json);}
            catch(EncoderFallbackException){throw new InvalidDataException("family_memory_encoding");}
            return ParseBytes(raw);
        }

        internal static Dictionary<string,Dictionary<string,object>> ParseMemoryMapObject(object value){
            var map=PackJson.Object(value);
            if(map.Count>MaxEntries)throw new InvalidDataException("family_memory_limit");
            var result=new Dictionary<string,Dictionary<string,object>>(StringComparer.Ordinal);
            foreach(var pair in map){
                if(!IsValidMemoryKey(pair.Key))throw new InvalidDataException("family_memory_key");
                var entry=PackJson.Object(pair.Value);
                result[pair.Key]=CloneEntry(entry);
            }
            return result;
        }

        internal static Dictionary<string,Dictionary<string,object>> ParseMemoryMapJson(string json){
            return ParseMemoryMapObject(ParseText(json));
        }

        internal static Dictionary<string,object> CloneEntry(Dictionary<string,object> entry){
            var copy=new Dictionary<string,object>(StringComparer.Ordinal);
            if(entry!=null)foreach(var pair in entry)copy[pair.Key]=CloneValue(pair.Value);
            return copy;
        }

        static object CloneValue(object value){
            var dict=value as Dictionary<string,object>;
            if(dict!=null){
                var copy=new Dictionary<string,object>(StringComparer.Ordinal);
                foreach(var pair in dict)copy[pair.Key]=CloneValue(pair.Value);
                return copy;
            }
            var list=value as List<object>;
            if(list!=null){
                var copy=new List<object>(list.Count);
                foreach(object item in list)copy.Add(CloneValue(item));
                return copy;
            }
            var number=value as PackJson.Number;
            if(number!=null)return new PackJson.Number {Text=number.Text};
            return value;
        }

        internal static bool EntryDisabled(Dictionary<string,object> entry){
            object disabled;
            return entry!=null&&entry.TryGetValue("disabled",out disabled)&&disabled is bool&&(bool)disabled;
        }

        internal static string SerializeMemoryMap(Dictionary<string,Dictionary<string,object>> map){
            var raw=new Dictionary<string,object>(StringComparer.Ordinal);
            if(map!=null)foreach(var pair in map)raw[pair.Key]=pair.Value;
            return Serialize(raw);
        }

        internal static string SerializeEnvelope(Dictionary<string,Dictionary<string,object>> memory,Dictionary<string,string> stoppedNames){
            var memoryObj=new Dictionary<string,object>(StringComparer.Ordinal);
            if(memory!=null)foreach(var pair in memory)memoryObj[pair.Key]=pair.Value;
            var namesObj=new Dictionary<string,object>(StringComparer.Ordinal);
            if(stoppedNames!=null)foreach(var pair in stoppedNames)namesObj[pair.Key]=pair.Value;
            var root=new Dictionary<string,object>(StringComparer.Ordinal){
                {"schema",new PackJson.Number {Text="1"}},
                {"familyMemory",memoryObj},
                {"stoppedNames",namesObj}
            };
            return Serialize(root);
        }

        internal static string Serialize(object value){
            var builder=new StringBuilder();
            WriteValue(builder,value);
            return builder.ToString();
        }

        static void WriteValue(StringBuilder builder,object value){
            if(value==null){builder.Append("null");return;}
            if(value is bool){builder.Append((bool)value?"true":"false");return;}
            var text=value as string;
            if(text!=null){WriteString(builder,text);return;}
            var number=value as PackJson.Number;
            if(number!=null){builder.Append(number.Text);return;}
            if(value is int||value is long){builder.Append(Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture));return;}
            var dict=value as Dictionary<string,object>;
            if(dict!=null){
                builder.Append('{');
                var keys=new List<string>(dict.Keys);
                keys.Sort(StringComparer.Ordinal);
                for(int i=0;i<keys.Count;i++){
                    if(i>0)builder.Append(',');
                    WriteString(builder,keys[i]);
                    builder.Append(':');
                    WriteValue(builder,dict[keys[i]]);
                }
                builder.Append('}');
                return;
            }
            var list=value as List<object>;
            if(list!=null){
                builder.Append('[');
                for(int i=0;i<list.Count;i++){
                    if(i>0)builder.Append(',');
                    WriteValue(builder,list[i]);
                }
                builder.Append(']');
                return;
            }
            throw new InvalidDataException("family_memory_unsupported_type");
        }

        internal static void WriteString(StringBuilder builder,string value){
            if(builder==null)return;
            builder.Append('"');
            if(value!=null)for(int i=0;i<value.Length;i++){
                char c=value[i];
                if(Char.IsHighSurrogate(c)){
                    if(i+1<value.Length&&Char.IsLowSurrogate(value[i+1])){builder.Append(c);builder.Append(value[++i]);}
                    else builder.Append('\uFFFD');
                    continue;
                }
                if(Char.IsLowSurrogate(c)){builder.Append('\uFFFD');continue;}
                switch(c){
                    case '"':builder.Append("\\\"");break;
                    case '\\':builder.Append("\\\\");break;
                    case '\b':builder.Append("\\b");break;
                    case '\f':builder.Append("\\f");break;
                    case '\n':builder.Append("\\n");break;
                    case '\r':builder.Append("\\r");break;
                    case '\t':builder.Append("\\t");break;
                    default:
                        if(c<0x20||c==0x7f){builder.Append("\\u");builder.Append(((int)c).ToString("x4",System.Globalization.CultureInfo.InvariantCulture));}
                        else builder.Append(c);
                        break;
                }
            }
            builder.Append('"');
        }

        internal static string ExtractTopLevelField(string json,string fieldName){
            if(String.IsNullOrEmpty(json)||String.IsNullOrEmpty(fieldName))return null;
            int i=0,n=json.Length;
            SkipWs(json,ref i);
            if(i>=n||json[i]!='{')return null;
            i++;
            SkipWs(json,ref i);
            if(i<n&&json[i]=='}')return null;
            while(i<n){
                SkipWs(json,ref i);
                if(i>=n||json[i]!='"')return null;
                string key=ReadJsonString(json,ref i);
                if(key==null)return null;
                SkipWs(json,ref i);
                if(i>=n||json[i]!=':')return null;
                i++;
                SkipWs(json,ref i);
                int start=i;
                if(!SkipJsonValue(json,ref i))return null;
                if(String.Equals(key,fieldName,StringComparison.Ordinal)){
                    string slice=json.Substring(start,i-start);
                    return slice=="null"?null:slice;
                }
                SkipWs(json,ref i);
                if(i<n&&json[i]==','){i++;continue;}
                if(i<n&&json[i]=='}')return null;
                return null;
            }
            return null;
        }

        static void SkipWs(string s,ref int i){
            while(i<s.Length&&(s[i]==' '||s[i]=='\t'||s[i]=='\r'||s[i]=='\n'))i++;
        }

        static string ReadJsonString(string s,ref int i){
            if(i>=s.Length||s[i]!='"')return null;
            i++;
            var sb=new StringBuilder();
            while(i<s.Length){
                char c=s[i++];
                if(c=='"')return sb.ToString();
                if(c<32)return null;
                if(c!='\\'){sb.Append(c);continue;}
                if(i>=s.Length)return null;
                char esc=s[i++];
                switch(esc){
                    case '"':case '\\':case '/':sb.Append(esc);break;
                    case 'b':sb.Append('\b');break;
                    case 'f':sb.Append('\f');break;
                    case 'n':sb.Append('\n');break;
                    case 'r':sb.Append('\r');break;
                    case 't':sb.Append('\t');break;
                    case 'u':
                        int code;
                        if(i+4>s.Length||!Int32.TryParse(s.Substring(i,4),System.Globalization.NumberStyles.AllowHexSpecifier,System.Globalization.CultureInfo.InvariantCulture,out code))return null;
                        sb.Append((char)code);
                        i+=4;
                        break;
                    default:return null;
                }
            }
            return null;
        }

        static bool SkipJsonValue(string s,ref int i){
            if(i>=s.Length)return false;
            char c=s[i];
            if(c=='"')return ReadJsonString(s,ref i)!=null;
            if(c=='{'||c=='['){
                int depth=0;
                while(i<s.Length){
                    char ch=s[i];
                    if(ch=='"'){if(ReadJsonString(s,ref i)==null)return false;continue;}
                    if(ch=='{'||ch=='[')depth++;
                    else if(ch=='}'||ch==']'){depth--;if(depth==0){i++;return true;}}
                    i++;
                }
                return false;
            }
            while(i<s.Length){
                char ch=s[i];
                if(ch==','||ch=='}'||ch==']'||ch==' '||ch=='\t'||ch=='\r'||ch=='\n')return true;
                i++;
            }
            return true;
        }
    }

    internal sealed class FamilyMemoryStore {
        readonly object gate=new object();
        readonly string path;
        Dictionary<string,Dictionary<string,object>> familyMemory=new Dictionary<string,Dictionary<string,object>>(StringComparer.Ordinal);
        Dictionary<string,string> stoppedNames=new Dictionary<string,string>(StringComparer.Ordinal);
        string canonicalMemoryJson="{}";
        string canonicalEnvelopeJson="{\"familyMemory\":{},\"schema\":1,\"stoppedNames\":{}}";

        internal FamilyMemoryStore():this(Path.Combine(DeviceSettings.DataDirectory,"family-memory.json")){}

        internal FamilyMemoryStore(string filePath){
            path=String.IsNullOrWhiteSpace(filePath)?null:filePath;
            Load();
        }

        internal string FilePath {get{return path;}}

        internal bool HasEntries {get{lock(gate)return familyMemory.Count>0;}}

        internal int StoppedCount {get{lock(gate){
            int count=0;
            foreach(var pair in familyMemory)if(FamilyMemoryJson.EntryDisabled(pair.Value))count++;
            return count;
        }}}

        internal string GetFamilyMemoryJson(){
            lock(gate)return canonicalMemoryJson;
        }

        internal List<StoppedFamilyDevice> GetStoppedDevices(){
            lock(gate){
                var list=new List<StoppedFamilyDevice>();
                foreach(var pair in familyMemory){
                    if(!FamilyMemoryJson.EntryDisabled(pair.Value))continue;
                    string name;
                    stoppedNames.TryGetValue(pair.Key,out name);
                    list.Add(new StoppedFamilyDevice {
                        MemoryKey=pair.Key,
                        DisplayName=String.IsNullOrWhiteSpace(name)?FamilyMemoryJson.DefaultDisplayName:name
                    });
                }
                list.Sort(delegate(StoppedFamilyDevice a,StoppedFamilyDevice b){
                    int cmp=StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName,b.DisplayName);
                    return cmp!=0?cmp:StringComparer.Ordinal.Compare(a.MemoryKey,b.MemoryKey);
                });
                return list;
            }
        }

        internal void Reload(){Load();}

        internal static bool HasReparsePointInPath(string target){
            if(String.IsNullOrWhiteSpace(target))return false;
            string full;
            try{full=Path.GetFullPath(target);}
            catch(Exception ex){SafeDiagnostic.Transition("family_memory","path_norm:"+ex.GetType().Name);return true;}
            // Check only the target leaf itself (not ancestor directories) so users who moved
            // AppData behind an NTFS junction can still load and save family memory.
            try{
                FileAttributes attrs=File.GetAttributes(full);
                return (attrs&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(full);
            }catch(FileNotFoundException){return false;}
            catch(DirectoryNotFoundException){return false;}
            catch(Exception ex){SafeDiagnostic.Transition("family_memory","path_attrs:"+ex.GetType().Name);return true;}
        }

        static bool IsReparseOrDirectory(string target){
            if(String.IsNullOrWhiteSpace(target))return false;
            try{
                string full=Path.GetFullPath(target);
                FileAttributes attrs=File.GetAttributes(full);
                return (attrs&FileAttributes.Directory)!=0||((attrs&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(full));
            }catch(FileNotFoundException){return false;}
            catch(DirectoryNotFoundException){return false;}
            catch(Exception ex){SafeDiagnostic.Transition("family_memory","path_attrs:"+ex.GetType().Name);return true;}
        }

        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile,StringBuilder lpszFilePath,uint cchFilePath,uint dwFlags);

        static bool TryVerifyOpenedLocalHandle(SafeFileHandle handle){
            if(handle==null||handle.IsInvalid)return false;
            try{
                int cap=512;
                var sb=new StringBuilder(cap);
                uint len=GetFinalPathNameByHandleW(handle,sb,(uint)sb.Capacity,0);
                if(len==0)return true;
                if(len>=cap){
                    if(len>4096)return true;
                    sb=new StringBuilder((int)len+2);
                    len=GetFinalPathNameByHandleW(handle,sb,(uint)sb.Capacity,0);
                    if(len==0||len>=sb.Capacity)return true;
                }
                string finalPath=sb.ToString(0,(int)len);
                if(finalPath.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase))return !HasReparsePointInPath(@"\\"+finalPath.Substring(8));
                if(finalPath.StartsWith(@"\\",StringComparison.Ordinal)&&!finalPath.StartsWith(@"\\?\",StringComparison.Ordinal))return !HasReparsePointInPath(finalPath);
                string normalized=finalPath.StartsWith(@"\\?\",StringComparison.Ordinal)?finalPath.Substring(4):finalPath;
                if(normalized.Length<3||normalized[1]!=':'||normalized[2]!='\\')return true;
                if(HasReparsePointInPath(normalized))return false;
                return true;
            }catch(Exception ex){
                SafeDiagnostic.Transition("family_memory","handle_verify:"+ex.GetType().Name);
                return true;
            }
        }

        static byte[] ReadBoundedBytes(string target,int maxBytes){
            if(IsReparseOrDirectory(target))throw new InvalidDataException("family_memory_reparse");
            var info=new FileInfo(target);
            if((info.Attributes&FileAttributes.Directory)!=0||((info.Attributes&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(target)))throw new InvalidDataException("family_memory_reparse");
            if(info.Length<=0||info.Length>maxBytes)throw new InvalidDataException("family_memory_oversize");
            using(var stream=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var ms=new MemoryStream((int)Math.Min(Math.Max(info.Length,256),maxBytes))){
                if(!TryVerifyOpenedLocalHandle(stream.SafeFileHandle))throw new InvalidDataException("family_memory_reparse");
                byte[] buffer=new byte[4096];
                int read;
                while((read=stream.Read(buffer,0,buffer.Length))>0){
                    if(ms.Length+read>maxBytes)throw new InvalidDataException("family_memory_oversize");
                    ms.Write(buffer,0,read);
                }
                if(ms.Length==0)throw new InvalidDataException("family_memory_empty");
                return ms.ToArray();
            }
        }

        void Load(){
            lock(gate){
                if(path==null||!File.Exists(path)){ResetEmptyLocked();return;}
                try{
                    byte[] raw=ReadBoundedBytes(path,FamilyMemoryJson.MaxFileBytes);
                    var root=PackJson.Object(FamilyMemoryJson.ParseBytes(raw));
                    object schemaObj;
                    if(!root.TryGetValue("schema",out schemaObj)||PackJson.Integer(schemaObj)!=1)throw new InvalidDataException("family_memory_schema");
                    object memObj;
                    if(!root.TryGetValue("familyMemory",out memObj))throw new InvalidDataException("family_memory_missing");
                    var parsedMemory=FamilyMemoryJson.ParseMemoryMapObject(memObj);
                    var parsedNames=new Dictionary<string,string>(StringComparer.Ordinal);
                    object namesObj;
                    if(root.TryGetValue("stoppedNames",out namesObj)&&namesObj!=null){
                        var rawNames=PackJson.Object(namesObj);
                        foreach(var pair in rawNames){
                            string rawName=pair.Value as string;
                            string cleaned=FamilyMemoryJson.CleanDisplayName(rawName);
                            if(cleaned!=null)parsedNames[pair.Key]=cleaned;
                        }
                    }
                    PruneNames(parsedMemory,parsedNames);
                    familyMemory=parsedMemory;
                    stoppedNames=parsedNames;
                    UpdateCanonicalsLocked();
                }catch(Exception error){
                    if(error is IOException||error is UnauthorizedAccessException||error is InvalidDataException){
                        BackupCorruptOnceLocked();
                        ResetEmptyLocked();
                        SafeDiagnostic.Transition("family_memory","corrupt_reset");
                    }else throw;
                }
            }
        }

        void ResetEmptyLocked(){
            familyMemory=new Dictionary<string,Dictionary<string,object>>(StringComparer.Ordinal);
            stoppedNames=new Dictionary<string,string>(StringComparer.Ordinal);
            UpdateCanonicalsLocked();
        }

        void BackupCorruptOnceLocked(){
            if(path==null)return;
            string backup=path+".corrupt";
            try{
                if(!File.Exists(path)||File.Exists(backup))return;
                if(HasReparsePointInPath(path)||IsReparseOrDirectory(backup)){
                    SafeDiagnostic.Transition("family_memory","skip_corrupt_backup");
                    return;
                }
                var info=new FileInfo(path);
                if((info.Attributes&FileAttributes.Directory)!=0||((info.Attributes&FileAttributes.ReparsePoint)!=0&&!AdaptationEvidence.IsCloudPlaceholderReparsePoint(path))||info.Length>FamilyMemoryJson.MaxCorruptBackupBytes){
                    SafeDiagnostic.Transition("family_memory","skip_corrupt_backup");
                    return;
                }
                bool created=false;
                bool copied=false;
                try{
                    using(var src=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
                        if(!TryVerifyOpenedLocalHandle(src.SafeFileHandle)){SafeDiagnostic.Transition("family_memory","skip_corrupt_backup");return;}
                        using(var dst=new FileStream(backup,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                            created=true;
                            if(!TryVerifyOpenedLocalHandle(dst.SafeFileHandle)){SafeDiagnostic.Transition("family_memory","skip_corrupt_backup");return;}
                            byte[] buffer=new byte[8192];
                            long total=0;
                            int read;
                            while((read=src.Read(buffer,0,buffer.Length))>0){
                                total+=read;
                                if(total>FamilyMemoryJson.MaxCorruptBackupBytes){SafeDiagnostic.Transition("family_memory","skip_corrupt_backup");return;}
                                dst.Write(buffer,0,read);
                            }
                            dst.Flush(true);
                            copied=true;
                        }
                    }
                }finally{
                    if(created&&!copied){
                        try{if(!HasReparsePointInPath(backup)&&File.Exists(backup))File.Delete(backup);}
                        catch(IOException ex){SafeDiagnostic.Transition("family_memory","backup_cleanup:"+ex.GetType().Name);}
                        catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("family_memory","backup_cleanup:"+ex.GetType().Name);}
                    }
                }
            }catch(IOException ex){SafeDiagnostic.Transition("family_memory","load:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("family_memory","load:"+ex.GetType().Name);}
        }

        static void PruneNames(Dictionary<string,Dictionary<string,object>> memory,Dictionary<string,string> names){
            foreach(string key in new List<string>(names.Keys)){
                Dictionary<string,object> entry;
                string cleaned=FamilyMemoryJson.CleanDisplayName(names[key]);
                if(!memory.TryGetValue(key,out entry)||!FamilyMemoryJson.EntryDisabled(entry)||cleaned==null)names.Remove(key);
                else names[key]=cleaned;
            }
        }

        void UpdateCanonicalsLocked(){
            canonicalMemoryJson=FamilyMemoryJson.SerializeMemoryMap(familyMemory);
            canonicalEnvelopeJson=FamilyMemoryJson.SerializeEnvelope(familyMemory,stoppedNames);
        }

        internal bool MergeFromSnapshot(string snapshotMemoryJson){
            if(String.IsNullOrEmpty(snapshotMemoryJson))return false;
            Dictionary<string,Dictionary<string,object>> parsed;
            try{parsed=FamilyMemoryJson.ParseMemoryMapJson(snapshotMemoryJson);}
            catch(InvalidDataException){return false;}
            lock(gate){
                var prevMemory=familyMemory;
                var prevNames=stoppedNames;
                var prevMemJson=canonicalMemoryJson;
                var prevEnvJson=canonicalEnvelopeJson;
                var nextNames=new Dictionary<string,string>(stoppedNames,StringComparer.Ordinal);
                PruneNames(parsed,nextNames);
                string nextEnvJson=FamilyMemoryJson.SerializeEnvelope(parsed,nextNames);
                if(String.Equals(nextEnvJson,canonicalEnvelopeJson,StringComparison.Ordinal))return false;
                try{
                    familyMemory=parsed;
                    stoppedNames=nextNames;
                    UpdateCanonicalsLocked();
                    SaveLocked();
                    return true;
                }catch(IOException){
                    familyMemory=prevMemory;stoppedNames=prevNames;canonicalMemoryJson=prevMemJson;canonicalEnvelopeJson=prevEnvJson;
                    SafeDiagnostic.Transition("family_memory","save_failed");
                    return false;
                }catch(UnauthorizedAccessException){
                    familyMemory=prevMemory;stoppedNames=prevNames;canonicalMemoryJson=prevMemJson;canonicalEnvelopeJson=prevEnvJson;
                    SafeDiagnostic.Transition("family_memory","save_failed");
                    return false;
                }catch(InvalidDataException){
                    familyMemory=prevMemory;stoppedNames=prevNames;canonicalMemoryJson=prevMemJson;canonicalEnvelopeJson=prevEnvJson;
                    return false;
                }
            }
        }

        internal void RecordDisable(string engineMemoryJson,string memoryKey,string displayName){
            if(!FamilyMemoryJson.IsValidMemoryKey(memoryKey))throw new InvalidDataException("family_memory_key");
            lock(gate){
                var prevMemory=familyMemory;
                var prevNames=stoppedNames;
                var prevMemJson=canonicalMemoryJson;
                var prevEnvJson=canonicalEnvelopeJson;
                try{
                    var nextMemory=String.IsNullOrEmpty(engineMemoryJson)?CloneMemoryMap(familyMemory):FamilyMemoryJson.ParseMemoryMapJson(engineMemoryJson);
                    Dictionary<string,object> entry;
                    if(!nextMemory.TryGetValue(memoryKey,out entry)){
                        if(nextMemory.Count>=FamilyMemoryJson.MaxEntries)throw new InvalidDataException("family_memory_limit");
                        entry=new Dictionary<string,object>(StringComparer.Ordinal){{"working",null},{"rounds",new PackJson.Number {Text="0"}},{"retired",new List<object>()},{"silentPolls",new PackJson.Number {Text="0"}},{"relearned",false},{"disabled",true}};
                        nextMemory[memoryKey]=entry;
                    }else{
                        entry["disabled"]=true;
                    }
                    var nextNames=new Dictionary<string,string>(stoppedNames,StringComparer.Ordinal);
                    string cleaned=FamilyMemoryJson.CleanDisplayName(displayName);
                    if(cleaned!=null)nextNames[memoryKey]=cleaned;else nextNames.Remove(memoryKey);
                    PruneNames(nextMemory,nextNames);
                    familyMemory=nextMemory;
                    stoppedNames=nextNames;
                    UpdateCanonicalsLocked();
                    SaveLocked();
                }catch{
                    familyMemory=prevMemory;stoppedNames=prevNames;canonicalMemoryJson=prevMemJson;canonicalEnvelopeJson=prevEnvJson;
                    throw;
                }
            }
        }

        internal void RecordEnable(string engineMemoryJson,string memoryKey){
            if(!FamilyMemoryJson.IsValidMemoryKey(memoryKey))throw new InvalidDataException("family_memory_key");
            lock(gate){
                var prevMemory=familyMemory;
                var prevNames=stoppedNames;
                var prevMemJson=canonicalMemoryJson;
                var prevEnvJson=canonicalEnvelopeJson;
                try{
                    var nextMemory=String.IsNullOrEmpty(engineMemoryJson)?CloneMemoryMap(familyMemory):FamilyMemoryJson.ParseMemoryMapJson(engineMemoryJson);
                    Dictionary<string,object> entry;
                    if(nextMemory.TryGetValue(memoryKey,out entry))entry["disabled"]=false;
                    var nextNames=new Dictionary<string,string>(stoppedNames,StringComparer.Ordinal);
                    nextNames.Remove(memoryKey);
                    PruneNames(nextMemory,nextNames);
                    familyMemory=nextMemory;
                    stoppedNames=nextNames;
                    UpdateCanonicalsLocked();
                    SaveLocked();
                }catch{
                    familyMemory=prevMemory;stoppedNames=prevNames;canonicalMemoryJson=prevMemJson;canonicalEnvelopeJson=prevEnvJson;
                    throw;
                }
            }
        }

        static Dictionary<string,Dictionary<string,object>> CloneMemoryMap(Dictionary<string,Dictionary<string,object>> source){
            var copy=new Dictionary<string,Dictionary<string,object>>(StringComparer.Ordinal);
            foreach(var pair in source)copy[pair.Key]=FamilyMemoryJson.CloneEntry(pair.Value);
            return copy;
        }

        void SaveLocked(){
            byte[] bytes=new UTF8Encoding(false).GetBytes(canonicalEnvelopeJson);
            if(bytes.Length>FamilyMemoryJson.MaxFileBytes)throw new InvalidDataException("family_memory_size");
            if(path==null)return;
            string fullPath=Path.GetFullPath(path);
            if(IsReparseOrDirectory(fullPath))throw new InvalidDataException("family_memory_reparse");
            string directory=Path.GetDirectoryName(fullPath);
            string stagingDir=!String.IsNullOrEmpty(directory)?directory:Path.GetPathRoot(fullPath);
            if(String.IsNullOrEmpty(stagingDir))throw new InvalidDataException("family_memory_storage");
            if(!String.IsNullOrEmpty(directory))Directory.CreateDirectory(directory);
            if(IsReparseOrDirectory(fullPath))throw new InvalidDataException("family_memory_reparse");
            string temporary=Path.Combine(stagingDir,".family-memory-"+Guid.NewGuid().ToString("N")+".tmp");
            try{
                using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    if(!TryVerifyOpenedLocalHandle(stream.SafeFileHandle))throw new InvalidDataException("family_memory_reparse");
                    stream.Write(bytes,0,bytes.Length);
                    stream.Flush(true);
                }
                if(IsReparseOrDirectory(fullPath))throw new InvalidDataException("family_memory_reparse");
                AtomicText.ReplaceFile(temporary,fullPath);
            }finally{
                try{if(!HasReparsePointInPath(temporary)&&File.Exists(temporary))File.Delete(temporary);}catch(IOException ex){SafeDiagnostic.Transition("family_memory","cleanup:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("family_memory","cleanup:"+ex.GetType().Name);}
            }
        }
    }
}
