using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal static class TraySelection {
        internal static WirelessCard Select(IEnumerable<WirelessCard> candidates,string source,string fixedId,string activePhysicalId,bool activeNative,string previousId,bool groupRules=false){
            var available=new List<WirelessCard>();if(candidates!=null)foreach(var card in candidates)if(card!=null&&card.Battery!=null&&!card.AudioOnly&&card.Id!="empty")available.Add(card);
            WirelessCard selected=null;
            if(!String.IsNullOrEmpty(fixedId))selected=available.Find(delegate(WirelessCard card){return card.Id==fixedId&&card.Battery.Fresh&&card.Battery.Percent.HasValue;});
            bool fixedSelected=selected!=null;
            if(source=="active"){
                bool current=available.Exists(delegate(WirelessCard card){return card.Battery.Fresh&&card.Battery.Percent.HasValue;});
                if(selected==null&&activePhysicalId!=null)selected=available.Find(delegate(WirelessCard card){return card.Battery.Percent.HasValue&&(!groupRules||card.Battery.Fresh||!current)&&(activeNative?card.NativeMouse:card.Kind=="mouse"&&card.Device!=null&&card.Device.PhysicalId==activePhysicalId&&(card.Device.Online||card.Battery.Fresh)&&card.Device.ConnectionState!="disconnected");});
                if(selected!=null)fixedSelected=true;
                source=groupRules?"lowest":"auto";
            }
            if(selected==null&&source=="auto")selected=available.Find(delegate(WirelessCard card){return card.Id==previousId&&card.Battery.Fresh&&card.Battery.Percent.HasValue;});
            foreach(var card in available){
                if(fixedSelected||selected!=null&&source=="auto"&&selected.Id==previousId)break;
                if(source!="auto"&&source!="lowest"&&card.Kind!=source)continue;
                if(selected==null||card.Battery.Fresh&&!selected.Battery.Fresh||card.Battery.Fresh==selected.Battery.Fresh&&(source=="lowest"?card.Battery.Percent.HasValue&&(!selected.Battery.Percent.HasValue||card.Battery.Percent<selected.Battery.Percent):!selected.Battery.Percent.HasValue&&card.Battery.Percent.HasValue))selected=card;
            }
            if(source=="lowest"&&!fixedSelected&&selected!=null){var previous=available.Find(delegate(WirelessCard card){return card.Id==previousId&&card.Battery.Fresh==selected.Battery.Fresh&&card.Battery.Percent==selected.Battery.Percent;});if(previous!=null)selected=previous;}
            if(selected==null&&available.Count>0){selected=available[0];foreach(var card in available)if(card.Battery.Fresh&&card.Battery.Percent.HasValue){selected=card;break;}}
            return selected;
        }
        internal static TrayView Present(List<WirelessCard> candidates,WirelessCard selected,string groupName=null){
            var battery=selected==null||selected.Battery==null?new BatteryView {Name="无线设备"}:selected.Battery;
            string tooltip;
            if(groupName!=null){
                string safeGroup=SanitizeTooltipText(groupName,false);
                if(selected==null)tooltip=ClampTooltip(safeGroup+"：没有已连接的设备");
                else {
                    string rawName=SanitizeTooltipText(selected.Name,false);
                    string name=String.IsNullOrWhiteSpace(rawName)?"无线设备":rawName;
                    string prefix=safeGroup+"：",suffix=" "+(battery.Percent.HasValue?(battery.Approximate?"约":"")+battery.Percent+"%":"--")+(battery.Percent.HasValue&&!battery.Fresh?"（历史读数）":battery.Charging?" · "+battery.ChargingLabel:"");
                    int budget=63-prefix.Length-suffix.Length;
                    tooltip=ClampTooltip(budget>0?prefix+Fit(name,budget)+suffix:Fit(prefix+name+suffix,63));
                }
            }else {
                var ordered=new List<WirelessCard>();
                if(selected!=null)ordered.Add(selected);
                if(candidates!=null)foreach(var card in candidates){if(card!=null&&card!=selected)ordered.Add(card);}
                string primaryName=selected==null?null:SanitizeTooltipText(selected.Name,false);
                var text=new StringBuilder(selected==null?"无线设备":battery.TooltipFor(primaryName));bool extra=false;
                foreach(var card in ordered){if(card==selected)continue;var cardBattery=card.Battery??new BatteryView {Name="无线设备"};text.Append(extra?" | ":"\n").Append(cardBattery.TooltipFor(SanitizeTooltipText(card.Name,false)));extra=true;}
                tooltip=SanitizeTooltipText(text.ToString(),true);
                if(tooltip.Length>63)tooltip=BuildCompactTooltip(ordered);
                tooltip=ClampTooltip(tooltip);
            }
            return new TrayView {Battery=battery,Tooltip=tooltip,DeviceKind=selected==null?"device":selected.Kind};
        }
        static string BuildCompactTooltip(List<WirelessCard> ordered){
            if(ordered==null||ordered.Count==0)return "无线设备";
            var primary=ordered[0];
            string primaryFull=SanitizeTooltipText((primary.Battery??new BatteryView {Name="无线设备"}).TooltipFor(SanitizeTooltipText(primary.Name,false)),false);
            // Preserve the selected device's full qualifier when it fits comfortably on line 1,
            // and apply smart percentage-preserving budgeting to the remaining lines.
            if(ordered.Count>1&&primaryFull.Length<=32){
                int visibleExtras=Math.Min(ordered.Count-1,2);
                int hiddenExtras=(ordered.Count-1)-visibleExtras;
                string extraOverflow=hiddenExtras>0?"\n+"+hiddenExtras+"台":"";
                int extraBudget=63-primaryFull.Length-1-extraOverflow.Length; // 1 for '\n' after primary
                if(extraBudget>=10){
                    var extras=new List<WirelessCard>(visibleExtras);
                    for(int i=1;i<=visibleExtras;i++)extras.Add(ordered[i]);
                    string tail=FormatCompactList(extras,extraBudget);
                    string combined=primaryFull+"\n"+tail+extraOverflow;
                    if(combined.Length<=63)return combined;
                }
            }
            int visibleCount=Math.Min(ordered.Count,3);
            int hiddenCount=ordered.Count-visibleCount;
            string overflowSuffix=hiddenCount>0?"\n+"+hiddenCount+"台":"";
            var subset=new List<WirelessCard>(visibleCount);
            for(int i=0;i<visibleCount;i++)subset.Add(ordered[i]);
            string body=FormatCompactList(subset,63-overflowSuffix.Length);
            string result=body+overflowSuffix;
            return result.Length>63?Fit(result,63):result;
        }
        static string FormatCompactList(List<WirelessCard> items,int totalBudget){
            int count=items.Count;
            if(count==0)return "";
            int separatorBudget=Math.Max(0,count-1);
            var suffixes=new string[count];
            var names=new string[count];
            int totalSuffixLen=0;
            for(int i=0;i<count;i++){
                var card=items[i];
                var b=card.Battery??new BatteryView {Name="无线设备"};
                string pct=b.Percent.HasValue?(b.Approximate?"约":"")+b.Percent+"%":"--";
                string stateTag=b.Fresh&&b.Charging?" 充":(!b.Fresh&&b.Percent.HasValue?" 休":"");
                suffixes[i]=" "+pct+stateTag;
                names[i]=CompactDeviceName(card.Name);
                totalSuffixLen+=suffixes[i].Length;
            }
            int remainingNameBudget=Math.Max(count*2,totalBudget-separatorBudget-totalSuffixLen);
            var budgets=new int[count];
            int unallocated=remainingNameBudget;
            var needMore=new bool[count];
            int pending=count;
            for(int i=0;i<count;i++)needMore[i]=true;
            while(pending>0&&unallocated>0){
                int share=Math.Max(1,unallocated/pending);
                bool progressed=false;
                for(int i=0;i<count;i++){
                    if(!needMore[i])continue;
                    int want=names[i].Length-budgets[i];
                    int give=Math.Min(want,Math.Min(share,unallocated));
                    budgets[i]+=give;
                    unallocated-=give;
                    if(give>0)progressed=true;
                    if(budgets[i]>=names[i].Length){needMore[i]=false;pending--;}
                }
                if(!progressed)break;
            }
            var sb=new StringBuilder(Math.Max(16,totalBudget));
            for(int i=0;i<count;i++){
                if(i>0)sb.Append('\n');
                sb.Append(Fit(names[i],Math.Max(2,budgets[i]))).Append(suffixes[i]);
            }
            return sb.ToString();
        }
        static string CompactDeviceName(string raw){
            string clean=SanitizeTooltipText(raw,false);
            string s=String.IsNullOrWhiteSpace(clean)?"无线设备":clean.Trim();
            string[] noise={
                " Wireless Gaming Mouse"," Gaming Mouse"," Wireless Mouse",
                " Wireless Gaming Keyboard"," Gaming Keyboard"," Wireless Keyboard",
                " Wireless Gaming Headset"," Gaming Headset"," Wireless Headset",
                " 2.4G Dongle"," 2.4G Receiver"," Wireless Receiver"," 2.4GHz"
            };
            for(int i=0;i<noise.Length;i++){
                int idx=s.IndexOf(noise[i],StringComparison.OrdinalIgnoreCase);
                if(idx>=3){s=s.Remove(idx,noise[i].Length).Trim();}
            }
            return s.Length>0?s:"无线设备";
        }
        static bool IsBidiFormatChar(char c){
            return c=='\u061C'||c=='\u200E'||c=='\u200F'||(c>='\u202A'&&c<='\u202E')||(c>='\u2066'&&c<='\u2069');
        }
        internal static string SanitizeTooltipText(string value,bool allowNewline){
            if(String.IsNullOrEmpty(value))return "";
            var sb=new StringBuilder(value.Length);
            for(int i=0;i<value.Length;i++){
                char c=value[i];
                if(Char.IsHighSurrogate(c)){
                    if(i+1<value.Length&&Char.IsLowSurrogate(value[i+1])){sb.Append(c);sb.Append(value[++i]);}
                    continue;
                }
                if(Char.IsLowSurrogate(c))continue;
                if(IsBidiFormatChar(c))continue;
                if(Char.IsControl(c)){if(allowNewline&&c=='\n')sb.Append(c);continue;}
                sb.Append(c);
            }
            return sb.ToString();
        }
        internal static string ClampTooltip(string value){
            string clean=SanitizeTooltipText(value,true);
            if(String.IsNullOrEmpty(clean))return "";
            return clean.Length<=63?clean:Fit(clean,63);
        }
        static string Fit(string value,int length){
            if(length<=0)return "";
            string clean=SanitizeTooltipText(value??"无线设备",true);
            if(clean.Length<=length)return clean;
            int take=Math.Max(0,length-1);
            while(take>0&&Char.IsHighSurrogate(clean[take-1]))take--;
            return clean.Substring(0,take)+"…";
        }
    }
    internal static class TrayVisibilityPolicy {
        internal static bool HasClickableWidget(AudioBindings pref){
            return pref!=null&&pref.DesktopWidget!=null&&pref.DesktopWidget.Enabled&&!pref.DesktopWidget.ClickThrough;
        }
        internal static bool HasAlternativeSurface(AudioBindings pref){
            if(pref==null)return false;
            bool taskbar=pref.TaskbarOverlay!=null&&pref.TaskbarOverlay.Enabled;
            return HasClickableWidget(pref)||taskbar;
        }
        internal static bool IsTaskbarSafeToHideTray(string statusCode){
            return statusCode=="ready"||statusCode=="ready_avoided"||statusCode=="ready_crowded_stacked"||statusCode=="ready_crowded_compact"||statusCode=="fullscreen_hidden";
        }
        internal static bool ShouldShowTrayIcon(AudioBindings pref,string taskbarStatusCode){
            if(pref==null||!pref.HideTrayIcon)return true;
            if(HasClickableWidget(pref))return false;
            if(pref.TaskbarOverlay!=null&&pref.TaskbarOverlay.Enabled&&IsTaskbarSafeToHideTray(taskbarStatusCode))return false;
            // Fail-safe: keep primary tray icon visible whenever no clickable alternative surface is active
            // (including click-through desktop widget or degraded taskbar overlay).
            return true;
        }
    }
    internal interface ITrayIcon:IDisposable {
        bool Update(TrayView view,string style,bool dark,int size);
        void Recreate();
    }
    internal sealed class NativeTrayIcon:ITrayIcon {
        readonly NotifyIcon tray;readonly bool hostAllowed;
        bool userVisible=true,disposed;
        Icon icon;string lastKey,lastTooltip;
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DestroyIcon(IntPtr handle);
        internal bool UserVisible {get{return userVisible;}}
        internal NativeTrayIcon(NotifyIcon tray,bool visible){this.tray=tray;this.hostAllowed=visible;}
        internal void SetUserVisible(bool show){
            if(disposed||tray==null||userVisible==show)return;
            userVisible=show;
            tray.Visible=hostAllowed&&userVisible&&icon!=null;
        }
        public bool Update(TrayView view,string style,bool dark,int size){
            if(disposed||tray==null||view==null)return false;
            var battery=view.Battery??new BatteryView {Name="无线设备"};bool taskbarDark=BackdropColorSampler.ResolveTaskbarDarkForTray(Style.TaskbarDark);
            string displayKind=DeviceSettings.Current!=null?DeviceSettings.Current.ResolveDisplayKind(battery.Key,view.DeviceKind):view.DeviceKind;
            string key=battery.Key+"|"+style+"|"+displayKind+"|"+dark+"|"+size+"|"+view.UpdateBadge+"|"+(view.UpdateBadge?view.UpdateColor.ToArgb():0)+"|"+taskbarDark;bool changed=key!=lastKey;
            if(changed){
                bool updatedIcon=false;
                Color? badge=view.UpdateBadge?(Color?)view.UpdateColor:null;
                using(var bitmap=TrayGlyph.RenderStyle(style,battery.Percent,battery.Charging,dark,battery.Percent.HasValue&&!battery.Fresh,size,displayKind,battery.Approximate,badge,taskbarDark)){
                    if(bitmap!=null){
                        IntPtr handle=bitmap.GetHicon();
                        if(handle!=IntPtr.Zero){
                            Icon next;try{using(var raw=Icon.FromHandle(handle)){next=(Icon)raw.Clone();}}finally{DestroyIcon(handle);}
                            var old=icon;icon=next;
                            try{tray.Icon=icon;}
                            finally{if(old!=null)old.Dispose();}
                            updatedIcon=true;
                        }
                    }
                }
                if(updatedIcon)lastKey=key;
            }
            string safeTooltip=TraySelection.ClampTooltip(view.Tooltip);
            if(safeTooltip!=lastTooltip){tray.Text=safeTooltip;lastTooltip=safeTooltip;}
            tray.Visible=hostAllowed&&userVisible&&icon!=null;return changed;
        }
        public void Recreate(){if(disposed||tray==null)return;tray.Visible=false;tray.Visible=hostAllowed&&userVisible&&icon!=null;}
        public void Dispose(){
            if(disposed)return;
            disposed=true;
            try{if(tray!=null){tray.Visible=false;tray.Dispose();}}
            finally{if(icon!=null){icon.Dispose();icon=null;}}
        }
    }
    // Owns the original icon for its entire lifetime. Only changed IDs are created
    // or disposed; Explorer recovery re-adds each existing instance to the shell.
    internal sealed class TrayIconSet:IDisposable {
        internal readonly ITrayIcon First;
        readonly Func<string,ITrayIcon> factory;
        readonly Dictionary<string,ITrayIcon> extras=new Dictionary<string,ITrayIcon>(StringComparer.Ordinal);
        bool disposed,userVisible=true;
        internal TrayIconSet(ITrayIcon first,Func<string,ITrayIcon> create){First=first;factory=create;}
        internal void Sync(IEnumerable<TrayGroup> groups){
            if(disposed)return;var ids=new HashSet<string>(StringComparer.Ordinal);var valid=new List<TrayGroup>();
            if(groups!=null)foreach(var group in groups){if(group!=null&&!String.IsNullOrEmpty(group.Id)&&ids.Add(group.Id))valid.Add(group);}
            Exception firstError=null;
            foreach(string id in new List<string>(extras.Keys))if(!ids.Contains(id)){
                var stale=extras[id];extras.Remove(id);
                if(stale!=null){try{stale.Dispose();}catch(Exception ex){if(firstError==null)firstError=ex;}}
            }
            if(factory!=null){
                foreach(var group in valid)if(!extras.ContainsKey(group.Id)){
                    var created=factory(group.Id);
                    if(created==null)continue;
                    try{
                        var native=created as NativeTrayIcon;if(native!=null)native.SetUserVisible(userVisible);
                        extras.Add(group.Id,created);
                    }catch{
                        created.Dispose();
                        throw;
                    }
                }
            }
            if(firstError!=null)throw firstError;
        }
        internal void SetAllUserVisible(bool show){
            if(disposed)return;
            userVisible=show;
            var firstNative=First as NativeTrayIcon;if(firstNative!=null)firstNative.SetUserVisible(show);
            foreach(var icon in extras.Values){var native=icon as NativeTrayIcon;if(native!=null)native.SetUserVisible(show);}
        }
        internal ITrayIcon For(string id){if(id==TrayConfiguration.FirstId)return First;ITrayIcon icon;return id!=null&&extras.TryGetValue(id,out icon)?icon:null;}
        internal void RecreateAll(){if(disposed)return;if(First!=null)First.Recreate();foreach(var icon in extras.Values)if(icon!=null)icon.Recreate();}
        public void Dispose(){
            if(disposed)return;disposed=true;
            Exception firstError=null;
            try{
                if(First!=null){try{First.Dispose();}catch(Exception ex){if(firstError==null)firstError=ex;}}
                foreach(var icon in new List<ITrayIcon>(extras.Values))if(icon!=null){try{icon.Dispose();}catch(Exception ex){if(firstError==null)firstError=ex;}}
            }finally{extras.Clear();}
            if(firstError!=null)throw firstError;
        }
    }
}
