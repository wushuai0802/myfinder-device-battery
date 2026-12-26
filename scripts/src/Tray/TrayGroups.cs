using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Xml;

namespace AtkBattery {
    [DataContract]
    public sealed class TrayGroup {
        [DataMember(Order=0)] public string Id;
        [DataMember(Order=1)] public string Name;
        [DataMember(Order=2)] public string Source="lowest";
        [DataMember(Order=3,EmitDefaultValue=false)] public string DeviceId;
        [DataMember(Order=4)] public List<string> Members=new List<string>();
        [DataMember(Order=5,EmitDefaultValue=false)] public string IconStyle;
        public TrayGroup Clone(){return new TrayGroup {Id=Id,Name=Name,Source=Source,DeviceId=DeviceId,Members=Members==null?new List<string>():new List<string>(Members),IconStyle=IconStyle};}
    }
    internal static class TrayConfiguration {
        internal const string FirstId="g1",FirstName="托盘图标 1";
        internal const string HiddenIconHint="Windows 可能把新图标收进隐藏区，可在 设置 → 个性化 → 任务栏 → 其他系统托盘图标 中打开";
        static bool IsBidiControl(char c){return (c>='\u202A'&&c<='\u202E')||(c>='\u2066'&&c<='\u2069')||c=='\u061C'||c=='\u200E'||c=='\u200F'||c=='\u2028'||c=='\u2029';}
        internal static bool ValidId(string id){
            if(String.IsNullOrWhiteSpace(id)||id.Length>64||id!=id.Trim())return false;
            foreach(char c in id)if(Char.IsControl(c)||IsBidiControl(c)||Char.IsSurrogate(c))return false;return true;
        }
        static string CleanNameCore(string name){
            if(String.IsNullOrEmpty(name))return "";
            var clean=new StringBuilder(name.Length);
            for(int i=0;i<name.Length;i++){
                char c=name[i];
                if(Char.IsControl(c)||IsBidiControl(c))continue;
                if(Char.IsHighSurrogate(c)){
                    if(i+1<name.Length&&Char.IsLowSurrogate(name[i+1])){
                        clean.Append(c);
                        clean.Append(name[i+1]);
                        i++;
                    }
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                clean.Append(c);
            }
            string value=clean.ToString().Trim();
            if(value.Length>12)value=value.Substring(0,Char.IsHighSurrogate(value[11])?11:12);
            return value;
        }
        internal static string CleanName(string name,string fallback){
            string value=CleanNameCore(name);
            if(value.Length==0)return CleanNameCore(fallback);
            return value;
        }
        internal static readonly string[] TrayIconStyleKeys={"number","badge","minimal","device_number","device"};
        internal static readonly string[] TrayIconStyleNames={"圆形数字","圆角白字","纯数字","设备+数字","设备图标"};
        internal static readonly string[] GroupTrayIconStyleKeys={"","number","badge","minimal","device_number","device"};
        internal static readonly string[] GroupTrayIconStyleNames={"跟随全局","圆形数字","圆角白字","纯数字","设备+数字","设备图标"};
        internal static string NormalizeTrayIconStyle(string style){
            if(style=="device"||style=="badge"||style=="minimal"||style=="device_number")return style;
            return "number";
        }
        internal static string NormalizeGroupTrayIconStyle(string style){
            if(style=="number"||style=="device"||style=="badge"||style=="minimal"||style=="device_number")return style;
            return null;
        }
        internal static string EffectiveGroupTrayIconStyle(AudioBindings pref,TrayGroup group){
            string groupStyle=group==null?null:NormalizeGroupTrayIconStyle(group.IconStyle);
            return groupStyle??NormalizeTrayIconStyle(pref==null?null:pref.TrayIconStyle);
        }
        internal static string TrayIconStyleLabel(string style){
            switch(NormalizeTrayIconStyle(style)){
                case "badge": return "圆角白字";
                case "minimal": return "纯数字";
                case "device_number": return "设备+数字";
                case "device": return "设备图标";
                default: return "圆形数字";
            }
        }
        internal static string GroupTrayIconStyleLabel(string groupStyle,string globalStyle){
            string normalized=NormalizeGroupTrayIconStyle(groupStyle);
            return normalized==null?"跟随全局（"+TrayIconStyleLabel(globalStyle)+"）":TrayIconStyleLabel(normalized);
        }
        internal static void Normalize(AudioBindings pref){
            if(pref==null)return;
            pref.TrayIconStyle=NormalizeTrayIconStyle(pref.TrayIconStyle);
            if(String.IsNullOrWhiteSpace(pref.PrimaryTrayGroupName))pref.PrimaryTrayGroupName=null;
            else {
                string cleanPrimary=CleanName(pref.PrimaryTrayGroupName,FirstName);
                pref.PrimaryTrayGroupName=cleanPrimary==FirstName?null:cleanPrimary;
            }
            var groups=new List<TrayGroup>();var ids=new HashSet<string>(StringComparer.Ordinal);var members=new HashSet<string>(StringComparer.Ordinal);
            foreach(var group in pref.TrayGroups??new List<TrayGroup>()){
                if(groups.Count==3)break;
                if(group==null||!ValidId(group.Id)||group.Id==FirstId||!ids.Add(group.Id))continue;
                var next=group.Clone();next.Name=CleanName(next.Name,"托盘图标 "+(groups.Count+2));
                next.Source=next.Source=="active"?"active":"lowest";
                next.IconStyle=NormalizeGroupTrayIconStyle(next.IconStyle);
                next.Members.Clear();foreach(string id in group.Members??new List<string>()){
                    if(next.Members.Count==64)break;
                    if(ValidId(id)&&members.Add(id))next.Members.Add(id);
                }
                if(!ValidId(next.DeviceId)||!next.Members.Contains(next.DeviceId))next.DeviceId=null;
                groups.Add(next);
            }
            pref.TrayGroups=groups;
        }
        // Parse only the new fields independently. A wrong JSON type inside one group
        // must not make DataContractJsonSerializer discard unrelated legacy settings.
        internal static void ReadFields(XmlElement root,AudioBindings pref){
            if(pref==null)return;
            pref.TrayGroups=new List<TrayGroup>();
            if(root==null){Normalize(pref);return;}
            var groups=root["TrayGroups"];
            if(groups!=null&&groups.GetAttribute("type")=="array")foreach(XmlNode node in groups.ChildNodes){
                var item=node as XmlElement;if(item==null||item.GetAttribute("type")!="object")continue;
                var group=new TrayGroup {Id=ReadString(item["Id"]),Name=ReadString(item["Name"]),Source=ReadString(item["Source"]),DeviceId=ReadString(item["DeviceId"]),IconStyle=ReadString(item["IconStyle"])};
                var list=item["Members"];if(list!=null&&list.GetAttribute("type")=="array")foreach(XmlNode member in list.ChildNodes){string id=ReadString(member as XmlElement);if(id!=null)group.Members.Add(id);}
                pref.TrayGroups.Add(group);
            }
            pref.TrayIconStyle=ReadString(root["TrayIconStyle"]);
            pref.PrimaryTrayGroupName=ReadString(root["PrimaryTrayGroupName"]);
            var hint=root["TrayGroupHintShown"];pref.TrayGroupHintShown=hint!=null&&hint.GetAttribute("type")=="boolean"&&hint.InnerText=="true";
            if(root["FontSize"]!=null&&root["FontSize"].GetAttribute("type")!="string")while(root["FontSize"]!=null)root.RemoveChild(root["FontSize"]);
            foreach(string field in new[]{"TrayGroups","TrayIconStyle","TrayGroupHintShown","PrimaryTrayGroupName"})while(root[field]!=null)root.RemoveChild(root[field]);
            Normalize(pref);
        }
        static string ReadString(XmlElement node){return node!=null&&node.GetAttribute("type")=="string"?node.InnerText:null;}
        internal static TrayGroup Find(AudioBindings pref,string id){
            if(pref==null||pref.TrayGroups==null||String.IsNullOrEmpty(id))return null;
            return pref.TrayGroups.Find(delegate(TrayGroup group){return group!=null&&group.Id==id;});
        }
        internal static string PrimaryName(AudioBindings pref){
            if(pref==null||String.IsNullOrWhiteSpace(pref.PrimaryTrayGroupName))return FirstName;
            return CleanName(pref.PrimaryTrayGroupName,FirstName);
        }
        internal static string Name(AudioBindings pref,string id){
            if(id==FirstId)return PrimaryName(pref);
            var group=Find(pref,id);return group==null?PrimaryName(pref):CleanName(group.Name,PrimaryName(pref));
        }
        internal static string Owner(AudioBindings pref,string deviceId){
            if(pref==null||pref.TrayGroups==null||String.IsNullOrEmpty(deviceId))return FirstId;
            foreach(var group in pref.TrayGroups)if(group!=null&&group.Members!=null&&group.Members.Contains(deviceId))return group.Id;
            return FirstId;
        }
        internal static TrayGroup Add(AudioBindings pref){
            if(pref==null)throw new ArgumentNullException("pref");
            if(pref.TrayGroups==null)pref.TrayGroups=new List<TrayGroup>();
            if(pref.TrayGroups.Count>=3)throw new InvalidOperationException("最多显示 4 个托盘图标");
            int ordinal=pref.TrayGroups.Count+2;
            if(pref.TrayGroups.Exists(delegate(TrayGroup item){return item!=null&&item.Name=="托盘图标 "+ordinal;})){ordinal=2;while(pref.TrayGroups.Exists(delegate(TrayGroup item){return item!=null&&item.Name=="托盘图标 "+ordinal;}))ordinal++;}
            var group=new TrayGroup {Id="g"+Guid.NewGuid().ToString("N"),Name="托盘图标 "+ordinal};pref.TrayGroups.Add(group);return group;
        }
        internal static void Rename(AudioBindings pref,string id,string name){
            if(pref==null)throw new ArgumentNullException("pref");
            if(id==FirstId){
                string next=CleanName(name,PrimaryName(pref));
                pref.PrimaryTrayGroupName=next==FirstName?null:next;
                return;
            }
            var group=Find(pref,id);if(group==null)throw new InvalidOperationException("此图标不能改名");
            group.Name=CleanName(name,group.Name);
        }
        internal static void Move(AudioBindings pref,string deviceId,string groupId){
            if(pref==null)throw new ArgumentNullException("pref");
            if(!ValidId(deviceId))throw new InvalidDataException("Invalid device identifier");
            if(pref.TrayGroups==null)pref.TrayGroups=new List<TrayGroup>();
            var target=groupId==FirstId?null:Find(pref,groupId);if(groupId!=FirstId&&target==null)throw new InvalidOperationException("分组不存在");
            if(target!=null&&target.Members==null)target.Members=new List<string>();
            if(target!=null&&!target.Members.Contains(deviceId)&&target.Members.Count>=64)throw new InvalidOperationException("每组最多包含 64 台设备");
            foreach(var group in pref.TrayGroups)if(group!=null&&(groupId==FirstId||group.Id!=groupId)){if(group.Members!=null)group.Members.RemoveAll(delegate(string m){return m==deviceId;});if(group.DeviceId==deviceId)group.DeviceId=null;}
            if(target!=null&&!target.Members.Contains(deviceId))target.Members.Add(deviceId);
        }
        internal static void Remove(AudioBindings pref,string id){
            if(pref==null)throw new ArgumentNullException("pref");
            var group=Find(pref,id);if(group==null)throw new InvalidOperationException("此图标不能删除");
            pref.TrayGroups.Remove(group);
        }
    }
}
