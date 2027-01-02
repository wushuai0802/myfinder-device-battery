using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace AtkBattery {
    [DataContract] internal sealed class SavedReadings {
        [DataMember] public int? MousePercent;
        [DataMember(EmitDefaultValue=false)] public DateTime MouseTime;
        [DataMember] public int? HeadsetPercent;
        [DataMember(EmitDefaultValue=false)] public DateTime HeadsetTime;
    }
    internal static class ReadingCache {
        internal const int MaxWirelessCacheBytes = 131072;
        internal const int MaxNativeCacheBytes = 16384;
        static readonly object nativeCacheGate = new object();
        static readonly object wirelessCacheGate = new object();
        static string lastKey;

        static DateTime ToUtcTime(DateTime time) {
            return time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time;
        }

        internal static bool HasReparsePointInPath(string path) {
            if (String.IsNullOrWhiteSpace(path)) return false;
            string full;
            try {
                full = Path.GetFullPath(path);
            } catch (Exception ex) {
                SafeDiagnostic.Transition("reading_cache", "path_norm:" + ex.GetType().Name);
                return true;
            }
            // Check only the target leaf itself (not ancestor directories) so users who moved
            // AppData behind an NTFS junction keep cached readings, drafts, and logs working.
            try {
                FileAttributes attrs = File.GetAttributes(full);
                return (attrs & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(full);
            } catch (FileNotFoundException) {
                return false;
            } catch (DirectoryNotFoundException) {
                return false;
            } catch (Exception ex) {
                SafeDiagnostic.Transition("reading_cache", "path_attrs:" + ex.GetType().Name);
                return true;
            }
        }

        static bool IsReparseOrDirectory(string path) {
            if (String.IsNullOrWhiteSpace(path)) return false;
            if (HasReparsePointInPath(path)) return true;
            try {
                FileAttributes attrs = File.GetAttributes(path);
                return (attrs & FileAttributes.Directory) != 0
                    || ((attrs & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(path));
            } catch (FileNotFoundException) {
                return false;
            } catch (DirectoryNotFoundException) {
                return false;
            }
        }

        static byte[] ReadBoundedBytes(string path, int maxBytes) {
            if (String.IsNullOrWhiteSpace(path)) return null;
            string fullPath = Path.GetFullPath(path);
            if (IsReparseOrDirectory(fullPath)) {
                throw new InvalidDataException("reading_cache_reparse");
            }
            if (!File.Exists(fullPath)) return null;
            var info = new FileInfo(fullPath);
            if ((info.Attributes & FileAttributes.Directory) != 0
                || ((info.Attributes & FileAttributes.ReparsePoint) != 0 && !AdaptationEvidence.IsCloudPlaceholderReparsePoint(fullPath))) {
                throw new InvalidDataException("reading_cache_reparse");
            }
            if (info.Length <= 0 || info.Length > maxBytes) return null;
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var ms = new MemoryStream((int)Math.Min(Math.Max(info.Length, 256), maxBytes))) {
                byte[] buffer = new byte[4096];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
                    if (ms.Length + read > maxBytes) return null;
                    ms.Write(buffer, 0, read);
                }
                if (IsReparseOrDirectory(fullPath)) {
                    throw new InvalidDataException("reading_cache_reparse");
                }
                return ms.Length == 0 ? null : ms.ToArray();
            }
        }

        static List<WirelessDevice> CollectValidWireless(IEnumerable<WirelessDevice> devices) {
            var saved = new List<WirelessDevice>();
            if (devices != null) {
                foreach (var device in devices) {
                    if (device != null && Valid(device.Percent, device.ConfirmedTime) && saved.Count < 64) {
                        saved.Add(device);
                    }
                }
            }
            return saved;
        }

        internal static string EncodeWireless(IEnumerable<WirelessDevice> devices){
            var saved=CollectValidWireless(devices);
            using(var output=new MemoryStream()){new DataContractJsonSerializer(typeof(WirelessSnapshot)).WriteObject(output,new WirelessSnapshot {Schema=2,Complete=true,Devices=saved.ToArray()});return System.Text.Encoding.UTF8.GetString(output.ToArray());}
        }
        internal static string WirelessCacheSignature(IEnumerable<WirelessDevice> devices){
            var saved=CollectValidWireless(devices);
            saved.Sort(delegate(WirelessDevice a,WirelessDevice b){return StringComparer.Ordinal.Compare(a.Id,b.Id);});
            var sb=new System.Text.StringBuilder();
            for(int i=0;i<saved.Count;i++){
                var d=saved[i];
                sb.Append(d.Id).Append('|').Append(d.Name).Append('|').Append(d.Kind).Append('|').Append(d.Provider)
                    .Append('|').Append(d.PhysicalId).Append('|').Append(d.VendorId).Append('|').Append(d.ProductId)
                    .Append('|').Append(d.Percent).Append('|').Append(d.Approximate).Append('|').Append(d.Unconfirmed)
                    .Append('|').Append(d.Transport).Append('|').Append(d.ModelSource)
                    .Append('|').Append(d.Buds!=null?d.Buds.Key:"").Append('\n');
            }
            return sb.ToString();
        }
        internal static string NativeCacheSignature(BatteryReading mouse,HeadsetReading headset){
            int? mp=mouse!=null&&Valid(mouse.Percent,mouse.TimestampUtc)?(int?)mouse.Percent:null;
            int? hp=headset!=null&&Valid(headset.Percent,headset.BatteryTimestampUtc)?(int?)headset.Percent:null;
            return mp+"|"+hp;
        }
        internal static string EncodeNative(BatteryReading mouse,HeadsetReading headset){
            var value=new SavedReadings();if(mouse!=null&&Valid(mouse.Percent,mouse.TimestampUtc)){value.MousePercent=mouse.Percent;value.MouseTime=ToUtcTime(mouse.TimestampUtc);}if(headset!=null&&Valid(headset.Percent,headset.BatteryTimestampUtc)){value.HeadsetPercent=headset.Percent;value.HeadsetTime=ToUtcTime(headset.BatteryTimestampUtc);}
            using(var output=new MemoryStream()){new DataContractJsonSerializer(typeof(SavedReadings)).WriteObject(output,value);return System.Text.Encoding.UTF8.GetString(output.ToArray());}
        }
        static bool IsAllZeroBytes(byte[] raw) {
            if(raw==null||raw.Length==0)return false;
            for(int i=0;i<raw.Length;i++)if(raw[i]!=0)return false;
            return true;
        }
        static void TryDeleteCorruptCache(string path,string reason) {
            try {
                if(String.IsNullOrWhiteSpace(path))return;
                string fullPath=Path.GetFullPath(path);
                if(!File.Exists(fullPath)||IsReparseOrDirectory(fullPath))return;
                File.Delete(fullPath);
                SafeDiagnostic.Transition("reading_cache","purged_corrupt:"+reason);
            }catch(IOException ex){SafeDiagnostic.Transition("reading_cache","purge_err:"+ex.GetType().Name);}
            catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("reading_cache","purge_err:"+ex.GetType().Name);}
            catch(ArgumentException ex){SafeDiagnostic.Transition("reading_cache","purge_err:"+ex.GetType().Name);}
        }
        internal static WirelessDevice[] LoadWireless(string path) {
            try {
                byte[] raw=ReadBoundedBytes(path,MaxWirelessCacheBytes);
                if(raw!=null){
                    if(IsAllZeroBytes(raw)){TryDeleteCorruptCache(path,"wireless_zeroed");return new WirelessDevice[0];}
                    int offset=raw.Length>=3&&raw[0]==0xEF&&raw[1]==0xBB&&raw[2]==0xBF?3:0;
                    string text=System.Text.Encoding.UTF8.GetString(raw,offset,raw.Length-offset);
                    var snapshot=GenericBatteryWorker.Parse(text);
                    if(snapshot!=null&&String.IsNullOrEmpty(snapshot.Error)&&snapshot.Devices!=null){
                        var loaded=new List<WirelessDevice>(snapshot.Devices.Length);
                        foreach(var device in snapshot.Devices){
                            if(device==null)continue;
                            device.Fresh=false;device.Online=false;device.Charging=null;
                            loaded.Add(device);
                        }
                        return loaded.ToArray();
                    }
                    if(snapshot!=null&&!String.IsNullOrEmpty(snapshot.Error)){
                        SafeDiagnostic.Transition("reading_cache","load_wireless:parse_error");
                        TryDeleteCorruptCache(path,"wireless_parse_error");
                    }
                }
            }
            catch(IOException ex){SafeDiagnostic.Transition("reading_cache","load_wireless:"+ex.GetType().Name);}
            catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("reading_cache","load_wireless:"+ex.GetType().Name);}
            catch(SerializationException ex){SafeDiagnostic.Transition("reading_cache","load_wireless:"+ex.GetType().Name);TryDeleteCorruptCache(path,"wireless_ser");}
            catch(System.Xml.XmlException ex){SafeDiagnostic.Transition("reading_cache","load_wireless:"+ex.GetType().Name);TryDeleteCorruptCache(path,"wireless_xml");}
            catch(FormatException ex){SafeDiagnostic.Transition("reading_cache","load_wireless:"+ex.GetType().Name);TryDeleteCorruptCache(path,"wireless_fmt");}
            catch(ArgumentException ex){SafeDiagnostic.Transition("reading_cache","load_wireless:"+ex.GetType().Name);}
            catch(InvalidDataException ex){SafeDiagnostic.Transition("reading_cache","load_wireless:"+ex.GetType().Name);TryDeleteCorruptCache(path,"wireless_data");}
            catch(NotSupportedException ex){SafeDiagnostic.Transition("reading_cache","load_wireless:"+ex.GetType().Name);}
            return new WirelessDevice[0];
        }
        internal static void SaveWireless(string path,IEnumerable<WirelessDevice> devices) {
            if(String.IsNullOrWhiteSpace(path))return;
            var saved=CollectValidWireless(devices);
            lock(wirelessCacheGate) {
                string temporary=null;
                try {
                    string fullPath=Path.GetFullPath(path);
                    if(IsReparseOrDirectory(fullPath)){SafeDiagnostic.Transition("reading_cache","save_wireless_reparse");return;}
                    string dir=Path.GetDirectoryName(fullPath);
                    if(!String.IsNullOrEmpty(dir))Directory.CreateDirectory(dir);
                    if(IsReparseOrDirectory(fullPath)){SafeDiagnostic.Transition("reading_cache","save_wireless_reparse");return;}
                    temporary=fullPath+"."+Guid.NewGuid().ToString("N")+".tmp";
                    using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                        new DataContractJsonSerializer(typeof(WirelessSnapshot)).WriteObject(output,new WirelessSnapshot {Schema=1,Devices=saved.ToArray()});
                        output.Flush(true);
                    }
                    if(IsReparseOrDirectory(fullPath)){SafeDiagnostic.Transition("reading_cache","save_wireless_reparse");return;}
                    AtomicText.ReplaceFile(temporary,fullPath);
                }
                catch(IOException ex){SafeDiagnostic.Transition("reading_cache","save_wireless:"+ex.GetType().Name);}
                catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("reading_cache","save_wireless:"+ex.GetType().Name);}
                catch(SerializationException ex){SafeDiagnostic.Transition("reading_cache","save_wireless:"+ex.GetType().Name);}
                catch(ArgumentException ex){SafeDiagnostic.Transition("reading_cache","save_wireless:"+ex.GetType().Name);}
                catch(InvalidDataException ex){SafeDiagnostic.Transition("reading_cache","save_wireless:"+ex.GetType().Name);}
                catch(NotSupportedException ex){SafeDiagnostic.Transition("reading_cache","save_wireless:"+ex.GetType().Name);}
                finally{try{if(temporary!=null&&File.Exists(temporary))File.Delete(temporary);}catch(IOException ex){SafeDiagnostic.Transition("reading_cache","cleanup_wireless:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("reading_cache","cleanup_wireless:"+ex.GetType().Name);}}
            }
        }
        static bool Valid(int? percent,DateTime time) {
            if(time==DateTime.MinValue)return false;
            var age=DateTime.UtcNow-ToUtcTime(time);
            return percent>=0&&percent<=100&&age.TotalSeconds>=-5&&age.TotalDays<=7;
        }
        internal static void Load(string path,out BatteryReading mouse,out HeadsetReading headset) {
            mouse=null;headset=null;
            try {
                byte[] raw=ReadBoundedBytes(path,MaxNativeCacheBytes);
                if(raw==null)return;
                if(IsAllZeroBytes(raw)){TryDeleteCorruptCache(path,"native_zeroed");return;}
                int offset=raw.Length>=3&&raw[0]==0xEF&&raw[1]==0xBB&&raw[2]==0xBF?3:0;
                SavedReadings value;
                using(var stream=new MemoryStream(raw,offset,raw.Length-offset,false))value=(SavedReadings)new DataContractJsonSerializer(typeof(SavedReadings)).ReadObject(stream);
                if(value==null)return;
                if(Valid(value.MousePercent,value.MouseTime))mouse=new BatteryReading {Percent=value.MousePercent.Value,TimestampUtc=ToUtcTime(value.MouseTime)};
                // Saved headset data is only merged after a new radio-connected response.
                if(Valid(value.HeadsetPercent,value.HeadsetTime))headset=new HeadsetReading {Connected=true,Percent=value.HeadsetPercent,BatteryTimestampUtc=ToUtcTime(value.HeadsetTime)};
            }catch(IOException ex){SafeDiagnostic.Transition("reading_cache","load_native:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("reading_cache","load_native:"+ex.GetType().Name);}catch(SerializationException ex){SafeDiagnostic.Transition("reading_cache","load_native:"+ex.GetType().Name);TryDeleteCorruptCache(path,"native_ser");}catch(System.Xml.XmlException ex){SafeDiagnostic.Transition("reading_cache","load_native:"+ex.GetType().Name);TryDeleteCorruptCache(path,"native_xml");}catch(FormatException ex){SafeDiagnostic.Transition("reading_cache","load_native:"+ex.GetType().Name);TryDeleteCorruptCache(path,"native_fmt");}catch(ArgumentException ex){SafeDiagnostic.Transition("reading_cache","load_native:"+ex.GetType().Name);}catch(InvalidDataException ex){SafeDiagnostic.Transition("reading_cache","load_native:"+ex.GetType().Name);TryDeleteCorruptCache(path,"native_data");}catch(NotSupportedException ex){SafeDiagnostic.Transition("reading_cache","load_native:"+ex.GetType().Name);}
        }
        internal static void Save(string path,BatteryReading mouse,HeadsetReading headset) {
            if(String.IsNullOrWhiteSpace(path))return;
            var value=new SavedReadings();
            if(mouse!=null&&Valid(mouse.Percent,mouse.TimestampUtc)){value.MousePercent=mouse.Percent;value.MouseTime=ToUtcTime(mouse.TimestampUtc);}
            if(headset!=null&&Valid(headset.Percent,headset.BatteryTimestampUtc)){value.HeadsetPercent=headset.Percent;value.HeadsetTime=ToUtcTime(headset.BatteryTimestampUtc);}
            lock(nativeCacheGate) {
                string temp=null;
                try {
                    string fullPath=Path.GetFullPath(path);
                    if(IsReparseOrDirectory(fullPath)){SafeDiagnostic.Transition("reading_cache","save_native_reparse");return;}
                    string key=fullPath+"|"+value.MousePercent+"|"+value.MouseTime.Ticks+"|"+value.HeadsetPercent+"|"+value.HeadsetTime.Ticks;
                    if(key==lastKey&&File.Exists(fullPath))return;
                    string dir=Path.GetDirectoryName(fullPath);
                    if(!String.IsNullOrEmpty(dir))Directory.CreateDirectory(dir);
                    if(IsReparseOrDirectory(fullPath)){SafeDiagnostic.Transition("reading_cache","save_native_reparse");return;}
                    temp=fullPath+"."+Guid.NewGuid().ToString("N")+".tmp";
                    using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                        new DataContractJsonSerializer(typeof(SavedReadings)).WriteObject(stream,value);
                        stream.Flush(true);
                    }
                    if(IsReparseOrDirectory(fullPath)){SafeDiagnostic.Transition("reading_cache","save_native_reparse");return;}
                    AtomicText.ReplaceFile(temp,fullPath);
                    lastKey=key;
                }catch(IOException ex){SafeDiagnostic.Transition("reading_cache","save_native:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("reading_cache","save_native:"+ex.GetType().Name);}catch(SerializationException ex){SafeDiagnostic.Transition("reading_cache","save_native:"+ex.GetType().Name);}catch(ArgumentException ex){SafeDiagnostic.Transition("reading_cache","save_native:"+ex.GetType().Name);}catch(InvalidDataException ex){SafeDiagnostic.Transition("reading_cache","save_native:"+ex.GetType().Name);}catch(NotSupportedException ex){SafeDiagnostic.Transition("reading_cache","save_native:"+ex.GetType().Name);}
                finally{try{if(temp!=null&&File.Exists(temp))File.Delete(temp);}catch(IOException ex){SafeDiagnostic.Transition("reading_cache","cleanup_native:"+ex.GetType().Name);}catch(UnauthorizedAccessException ex){SafeDiagnostic.Transition("reading_cache","cleanup_native:"+ex.GetType().Name);}}
            }
        }
    }
}
