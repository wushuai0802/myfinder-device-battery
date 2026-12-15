using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;
using AtkBatteryTray;

// Compile this single suite under TEMP. Readers and configuration writes are fake.
static class TrayGroupsTests {
    static int checks,failures;
    static string output;
    const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    static void Check(bool value,string message){if(!value)throw new Exception(message);checks++;}
    static void Run(string name,Action action){try{action();Console.WriteLine("PASS "+name);}catch(Exception error){failures++;Console.Error.WriteLine("FAIL "+name+": "+(error.InnerException??error).Message);}}
    static void Contracts(){
        Check(typeof(AudioBindings).GetField("TrayGroups")!=null,"additional tray groups are persisted");
        Check(typeof(AudioBindings).GetField("TrayIconStyle")!=null,"global tray icon style is persisted");
    }
    static void SelectionContract(){Check(typeof(TrayContext).Assembly.GetType("AtkBatteryTray.TraySelection")!=null,"tray selection has a pure, independently testable entry point");}
    static void LifecycleContract(){Check(typeof(TrayContext).Assembly.GetType("AtkBatteryTray.TrayIconSet")!=null,"tray icon lifecycle accepts a fake icon factory");}
    static void DeviceStyleContract(){Check(typeof(TrayGlyph).GetMethod("RenderDevice")!=null,"device glyph and battery bar renderer exists");}
    static void PreferencesEntry(){
        DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,ReducedMotion=true});
        var owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("No device writes");});
        try {
            var rows=PopupPages.Build(owner,new PopupNavigation {Page=PopupPage.More,VisibleChoices=100},false);
            var row=rows.Find(delegate(PopupControl item){return item.Id==PopupPages.ControlCenterEntryId;});
            Check(row!=null&&row.Text=="打开控制中心","slim popup routes tray icon management to Control Center");
        }finally{owner.ExitThread();owner.Dispose();}
    }
    static AudioBindings Load(string fields){string path=Path.Combine(output,"tray-settings.json");File.WriteAllText(path,"{\"SchemaVersion\":1,\"Theme\":\"dark\",\"MouseAlias\":\"保留名字\",\"WarningThreshold\":15,\"TraySource\":\"keyboard\",\"TrayDeviceId\":\"legacy-pin\""+fields+"}");return DeviceSettings.LoadBindings(path);}
    static void Kept(AudioBindings pref){Check(pref.Theme=="dark"&&pref.MouseAlias=="保留名字"&&pref.WarningThreshold==15&&pref.TraySource=="keyboard"&&pref.TrayDeviceId=="legacy-pin","new field validation preserves unrelated and legacy first-group settings");}
    static void Configuration(){
        var old=Load("");Kept(old);Check(old.TrayGroups.Count==0&&old.TrayIconStyle=="number","old configuration means one numeric icon");
        var pref=Load(",\"TrayGroups\":[{\"Id\":\"g2\",\"Name\":\" A\\u0001B \",\"Source\":\"wrong\",\"DeviceId\":\"bad\\n\",\"Members\":[\"one\",\"one\",null,42,\"two\",\"bad\\n\"]},{\"Id\":\"g3\",\"Name\":\"123456789012345\",\"Source\":\"active\",\"Members\":[\"one\",\"three\"]},{\"Id\":\"g4\",\"Name\":\"\\u0001\",\"Members\":[\"four\"]},{\"Id\":\"g5\",\"Members\":[\"five\"]}],\"TrayIconStyle\":\"future\"");
        Kept(pref);Check(pref.TrayGroups.Count==3&&pref.TrayIconStyle=="number","excess groups and unknown style are handled locally");
        Check(pref.TrayGroups[0].Name=="AB"&&pref.TrayGroups[0].Source=="lowest"&&pref.TrayGroups[0].DeviceId==null,"control characters, invalid rule and invalid fixed ID are sanitized");
        Check(String.Join(",",pref.TrayGroups[0].Members.ToArray())=="one,two"&&String.Join(",",pref.TrayGroups[1].Members.ToArray())=="three","earlier groups own duplicate members");
        Check(pref.TrayGroups[1].Name.Length==12&&pref.TrayGroups[2].Name=="托盘图标 4","long and empty group names remain valid");
        foreach(string field in new[]{",\"TrayGroups\":true,\"TrayIconStyle\":{}",",\"TrayGroups\":[null,4,[],{\"Id\":4},{\"Id\":\"g1\"},{\"Id\":\"ok\",\"Name\":[],\"Source\":{},\"Members\":false,\"DeviceId\":[]},{\"Id\":\"ok\"},{\"Id\":\"later\",\"Members\":[\"valid\",{}]}],\"TrayIconStyle\":false"}){
            var malformed=Load(field);Kept(malformed);Check(malformed.TrayIconStyle=="number","wrong JSON style type defaults locally");
            if(malformed.TrayGroups.Count>0)Check(malformed.TrayGroups.Count==2&&malformed.TrayGroups[0].Members.Count==0&&malformed.TrayGroups[1].Members[0]=="valid","invalid groups and fields do not discard later valid groups");
        }
        var clone=pref.Clone();clone.TrayGroups[0].Members.Add("copy-only");Check(!pref.TrayGroups[0].Members.Contains("copy-only"),"group clones do not share member lists");
        for(int i=0;i<80;i++)pref.TrayGroups[0].Members.Add("member-"+i);
        pref.TrayIconStyle="device";pref.TrayGroupHintShown=true;string path=Path.Combine(output,"tray-roundtrip.json");DeviceSettings.SaveBindings(path,pref);var loaded=DeviceSettings.LoadBindings(path);Kept(loaded);
        Check(loaded.TrayGroups[0].Members.Count==64&&loaded.TrayIconStyle=="device"&&loaded.TrayGroupHintShown,"member cap, style and one-time hint survive a round trip");
        Check(File.ReadAllText(path).Contains("\"TraySource\":\"keyboard\"")&&File.ReadAllText(path).Contains("\"TrayDeviceId\":\"legacy-pin\""),"first group still writes downgrade-compatible legacy fields");
        var member=(DataMemberAttribute)Attribute.GetCustomAttribute(typeof(AudioBindings).GetField("TrayGroups"),typeof(DataMemberAttribute));Check(member.Order==22,"TrayGroups uses the next DataMember order");
    }
    static void GroupEditing(){
        var pref=new AudioBindings();var a=TrayConfiguration.Add(pref);var b=TrayConfiguration.Add(pref);var c=TrayConfiguration.Add(pref);
        Check(a.Name=="托盘图标 2"&&b.Name=="托盘图标 3"&&c.Name=="托盘图标 4","new groups have numbered default names");
        bool rejected=false;try{TrayConfiguration.Add(pref);}catch(InvalidOperationException){rejected=true;}Check(rejected&&pref.TrayGroups.Count==3,"at most four icons can be added");
        TrayConfiguration.Move(pref,"mouse",a.Id);a.DeviceId="mouse";TrayConfiguration.Move(pref,"mouse",b.Id);
        Check(a.Members.Count==0&&a.DeviceId==null&&b.Members.Contains("mouse")&&TrayConfiguration.Owner(pref,"mouse")==b.Id,"moving a device is exclusive and clears a stale pin in the old group");
        TrayConfiguration.Move(pref,"mouse",TrayConfiguration.FirstId);Check(b.Members.Count==0&&TrayConfiguration.Owner(pref,"mouse")==TrayConfiguration.FirstId,"removing a member returns it to the first group");
        TrayConfiguration.Rename(pref,b.Id," 名\n字\t123456789012345 ");Check(b.Name=="名字1234567890"&&b.Name.Length==12,"rename strips controls and enforces twelve characters");
        TrayConfiguration.Rename(pref,b.Id," \n ");Check(b.Name=="名字1234567890","empty rename retains a valid name");
        TrayConfiguration.Move(pref,"headset",b.Id);string stable=c.Id;TrayConfiguration.Remove(pref,b.Id);Check(TrayConfiguration.Owner(pref,"headset")==TrayConfiguration.FirstId&&c.Id==stable,"deleting a group returns its members without renumbering other IDs");
        var replacement=TrayConfiguration.Add(pref);Check(replacement.Id!=b.Id&&replacement.Id!=c.Id,"new IDs are not recycled after deletion");Check(replacement.Name=="托盘图标 3","replacement groups use an available default name without renaming survivors");
        for(int i=0;i<64;i++)TrayConfiguration.Move(pref,"full-"+i,a.Id);
        TrayConfiguration.Move(pref,"held",c.Id);rejected=false;try{TrayConfiguration.Move(pref,"held",a.Id);}catch(InvalidOperationException){rejected=true;}
        Check(rejected&&c.Members.Contains("held"),"a full target group cannot steal a device from its current group");
        rejected=false;try{TrayConfiguration.Remove(pref,TrayConfiguration.FirstId);}catch(InvalidOperationException){rejected=true;}Check(rejected,"the first group cannot be deleted");

        // Null-safety and bidi sanitization guards
        Check(TrayConfiguration.CleanName("A\u202EB\u2066C\u200F","fallback")=="ABC","CleanName strips Unicode bidi override/isolate characters");
        Check(TrayConfiguration.CleanName("\u202E\u0001",null)=="","CleanName tolerates null fallback");
        TrayConfiguration.Normalize(null);
        TrayConfiguration.ReadFields(null,null);
        var nullGroups=new AudioBindings {TrayGroups=null};
        Check(TrayConfiguration.Find(null,"g2")==null&&TrayConfiguration.Find(nullGroups,"g2")==null,"Find handles null pref and null TrayGroups");
        Check(TrayConfiguration.Owner(null,"mouse")==TrayConfiguration.FirstId&&TrayConfiguration.Owner(nullGroups,"mouse")==TrayConfiguration.FirstId,"Owner handles null pref and null TrayGroups");
        var sparse=new AudioBindings {TrayGroups=new List<TrayGroup>{null,new TrayGroup {Id="g2",Name="G2",Members=null}}};
        Check(TrayConfiguration.Find(sparse,"g2")!=null&&TrayConfiguration.Owner(sparse,"mouse")==TrayConfiguration.FirstId,"Find and Owner skip null group and null Members entries");
        TrayConfiguration.Move(sparse,"mouse","g2");
        Check(TrayConfiguration.Owner(sparse,"mouse")=="g2","Move initializes null Members list safely");
        var addedToNull=TrayConfiguration.Add(nullGroups);
        Check(addedToNull!=null&&nullGroups.TrayGroups.Count==1,"Add initializes null TrayGroups safely");
        bool nullAdd=false;try{TrayConfiguration.Add(null);}catch(ArgumentNullException){nullAdd=true;}Check(nullAdd,"Add rejects null pref");
        bool nullRename=false;try{TrayConfiguration.Rename(null,"g1","x");}catch(ArgumentNullException){nullRename=true;}Check(nullRename,"Rename rejects null pref");
        bool nullMove=false;try{TrayConfiguration.Move(null,"mouse","g1");}catch(ArgumentNullException){nullMove=true;}Check(nullMove,"Move rejects null pref");
        bool nullRemove=false;try{TrayConfiguration.Remove(null,"g2");}catch(ArgumentNullException){nullRemove=true;}Check(nullRemove,"Remove rejects null pref");
    }
    static WirelessCard Card(string id,string kind,int? percent,bool fresh=true){return new WirelessCard {Id=id,Name=id,Kind=kind,Battery=new BatteryView {Name=id,Percent=percent,Fresh=fresh},Device=new WirelessDevice {Id=id,Kind=kind,PhysicalId="physical-"+id,Online=true,ConnectionState="connected"}};}
    static void Selection(){
        var mouse=Card("mouse","mouse",80);var keyboard=Card("keyboard","keyboard",20);var headset=Card("headset","headset",46);var unknown=Card("unknown","device",null,false);var history=Card("history","mouse",1,false);
        var cards=new List<WirelessCard>{history,mouse,keyboard,headset,unknown};
        foreach(string source in new[]{"mouse","keyboard","headset","lowest","auto","active"}){
            var selected=TraySelection.Select(cards,source,null,null,false,null);
            Check(selected==(source=="keyboard"||source=="lowest"?keyboard:source=="headset"?headset:mouse),"legacy rule "+source+" keeps current-reading priority");
        }
        Check(TraySelection.Select(cards,"lowest","mouse",null,false,null)==mouse,"a fixed device with a current reading wins");
        Check(TraySelection.Select(cards,"lowest","history",null,false,null)==keyboard&&TraySelection.Select(cards,"lowest","absent",null,false,null)==keyboard,"stale and disconnected pins fall back to the rule");
        Check(TraySelection.Select(cards,"auto",null,null,false,"headset")==headset,"auto preserves a current previous device");
        Check(TraySelection.Select(cards,"active",null,"physical-mouse",false,"keyboard",true)==mouse,"an active mouse in the group wins");
        Check(TraySelection.Select(cards,"active",null,"other-group",false,"mouse",true)==keyboard,"an active mouse outside the group falls back to lowest");
        Check(TraySelection.Select(cards,"active",null,"physical-history",false,null,true)==keyboard,"a historical active mouse cannot replace a current reading in an extra group");
        Check(TraySelection.Select(cards,"active",null,"physical-history",false,null)==history,"legacy active selection behavior remains unchanged");
        var native=Card("native:mouse","mouse",90);native.NativeMouse=true;cards.Add(native);
        Check(TraySelection.Select(cards,"active",null,"native",true,null,true)==native,"native active mouse selection is supported");
        headset.Battery.Percent=20;Check(TraySelection.Select(cards,"lowest",null,null,false,"headset",true)==headset,"equal lowest values retain the previous device");
        Check(TraySelection.Select(new WirelessCard[0],"active",null,"mouse",false,"mouse",true)==null,"empty groups return no card");
        Check(TraySelection.Select(new[]{unknown,history},"lowest",null,null,false,null,true)==history,"historical readings beat absent readings when no current reading exists");
        Check(TraySelection.Select(new[]{keyboard},"mouse",null,null,false,null)==keyboard,"a missing legacy device type retains the existing fallback");
    }
    static void Tooltips(){
        var card=Card("device","mouse",46);card.Name="Logitech G Pro";var cards=new List<WirelessCard>{card};
        Check(TraySelection.Present(cards,card,"工作设备").Tooltip=="工作设备：Logitech G Pro 46%","multiple icons use group and device names");
        card.Name=new String('设',90)+"😀";var view=TraySelection.Present(cards,card,"托盘图标 2");
        Check(view.Tooltip.Length==63&&view.Tooltip.EndsWith("… 46%"),"only the device name is truncated at the 63-character limit");
        card.Name=new String('a',48)+"😀😀😀😀😀";view=TraySelection.Present(cards,card,"托盘图标 2");for(int i=0;i<view.Tooltip.Length;i++)if(Char.IsHighSurrogate(view.Tooltip[i]))Check(i+1<view.Tooltip.Length&&Char.IsLowSurrogate(view.Tooltip[++i]),"tooltip truncation preserves surrogate pairs");
        card.Name="鼠标";Check(TraySelection.Present(cards,card).Tooltip==card.Battery.TooltipFor(card.Name),"one-group tooltip format remains unchanged");
        view=TraySelection.Present(new List<WirelessCard>(),null,"游戏设备");Check(view.Battery.Percent==null&&view.Tooltip=="游戏设备：没有已连接的设备","empty icons remain present with the required message");
    }
    sealed class FakeIcon:ITrayIcon {
        internal int Disposals,Recreations;public bool Update(TrayView view,string style,bool dark,int size){return false;}public void Recreate(){Recreations++;}public void Dispose(){Disposals++;}
    }
    static void Lifecycle(){
        var first=new FakeIcon();var made=new Dictionary<string,FakeIcon>();int creations=0;
        var icons=new TrayIconSet(first,delegate(string id){creations++;var icon=new FakeIcon();made.Add(id,icon);return icon;});
        var a=new TrayGroup {Id="g2"};var b=new TrayGroup {Id="g3"};icons.Sync(new[]{a,b});var second=made[a.Id];var third=made[b.Id];
        a.Name="改名";icons.Sync(new[]{b,a});Check(creations==2&&icons.First==first&&icons.For(a.Id)==second&&icons.For(b.Id)==third,"renaming and reordering preserve all icon instances");
        icons.Sync(new[]{b});Check(second.Disposals==1&&third.Disposals==0&&first.Disposals==0,"removing a group disposes only its icon");
        icons.Sync(new[]{b,new TrayGroup {Id="g4"}});Check(creations==3&&icons.For(b.Id)==third,"adding a group creates only its icon");
        using(var window=new DeviceEventsWindow(delegate{},null,null,icons.RecreateAll)){
            var message=Message.Create(window.Handle,DeviceEventsWindow.TaskbarCreated,IntPtr.Zero,IntPtr.Zero);typeof(DeviceEventsWindow).GetMethod("WndProc",Private).Invoke(window,new object[]{message});
        }
        Check(first.Recreations==1&&third.Recreations==1&&made["g4"].Recreations==1&&second.Recreations==0,"Explorer's taskbar message re-adds every surviving icon");
        icons.Dispose();icons.Dispose();Check(first.Disposals==1&&third.Disposals==1&&made["g4"].Disposals==1,"exit disposes every icon exactly once");icons.RecreateAll();Check(first.Recreations==1,"disposed icons cannot reappear");
        // Null/unknown lookup and null First/factory safety
        var nullSafe=new TrayIconSet(null,delegate(string id){return null;});
        nullSafe.Sync(new[]{new TrayGroup {Id="g9"}});
        Check(nullSafe.For(null)==null&&nullSafe.For("unknown")==null&&nullSafe.For("g9")==null&&nullSafe.For(TrayConfiguration.FirstId)==null,"TrayIconSet.For handles null, absent, and null-factory IDs without throwing");
        nullSafe.RecreateAll();nullSafe.Dispose();
        using(var nullNative=new NativeTrayIcon(null,true)){nullNative.SetUserVisible(false);Check(!nullNative.Update(new TrayView {Tooltip="ok"},"number",true,16),"NativeTrayIcon guards null NotifyIcon cleanly");nullNative.Recreate();}
    }
    static object Field(object target,string name){return target.GetType().GetField(name,Private).GetValue(target);}
    static object Call(object target,string name,params object[] args){return target.GetType().GetMethod(name,Private|BindingFlags.Public).Invoke(target,args);}
    static WirelessDevice Device(string id,string kind="mouse"){return new WirelessDevice {Id=id,Name=id,Kind=kind,PhysicalId="physical-"+id,Percent=65,Online=true,Fresh=true,ConnectionState="connected",MeasurementState="current",ConfirmedAtUtc=DateTime.UtcNow.ToString("o")};}
    sealed class Fixture:IDisposable {
        internal readonly TrayContext Owner;internal readonly Details Popup;internal readonly PopupNavigation Nav;internal int Saves;
        internal Fixture(){
            DeviceSettings.UseTransientConfiguration(new AudioBindings {RememberReadings=false,ReducedMotion=true});
            Owner=new TrayContext(false,delegate(bool battery){return new MouseSnapshot();},delegate(int stage){throw new Exception("No device writes");},null,null,configurationWriter:delegate(AudioBindings pref){Saves++;DeviceSettings.UseTransientConfiguration(pref);});
            DateTime until=DateTime.UtcNow.AddSeconds(4);while(Owner.IsRefreshing&&DateTime.UtcNow<until){Application.DoEvents();Thread.Sleep(2);}Check(!Owner.IsRefreshing,"fake reader settles");
            ((System.Windows.Forms.Timer)Field(Owner,"refresh")).Stop();Owner.GenericReady=true;Owner.NativeMousePresent=false;Owner.WirelessDevices=new[]{Device("mouse"),Device("keyboard","keyboard"),Device("headset","headset")};
            Popup=new Details(Owner);typeof(TrayContext).GetField("details",Private).SetValue(Owner,Popup);Nav=(PopupNavigation)Field(Popup,"navigation");
        }
        internal List<PopupControl> Rows(){return (List<PopupControl>)Call(Popup,"ControlsForPage");}
        internal PopupControl Find(string action,string group=null,string device=null){
            for(int i=0;i<50;i++){var rows=Rows();var row=rows.Find(delegate(PopupControl item){return item.ActionKey==action&&(group==null||item.GroupKey==group)&&(device==null||item.DeviceKey==device);});if(row!=null)return row;var next=rows.Find(delegate(PopupControl item){return item.Id==8;});if(next==null)break;Click(next);}
            throw new Exception("missing action "+action+" "+device);
        }
        internal void Click(PopupControl row){Call(Popup,"PerformAction",row);}
        internal void Page(PopupPage page){Nav.Page=page;Nav.Offset=0;}
        public void Dispose(){Owner.ExitThread();Owner.Dispose();}
    }
    static void SettingsUi(){
        using(var f=new Fixture()){
            f.Page(PopupPage.More);f.Click(f.Rows().Find(delegate(PopupControl row){return row.Id==PopupPages.ControlCenterEntryId;}));
            Check(f.Owner.ControlCenterOpen&&f.Owner.ActiveControlCenter!=null,"More menu Control Center entry opens unified Control Center");
            f.Owner.ActiveControlCenter.SelectPage(ControlCenterPage.Placement);
            Check(f.Owner.ActiveControlCenter.CurrentPage==ControlCenterPage.Placement,"Control Center hosts multi-tray icon group management on Placement page");
            var pref=DeviceSettings.Current.Clone();
            var a=TrayConfiguration.Add(pref);var b=TrayConfiguration.Add(pref);TrayConfiguration.Add(pref);
            TrayConfiguration.Move(pref,"mouse",a.Id);
            Check(TrayConfiguration.Owner(pref,"mouse")==a.Id,"moving mouse into group A assigns exclusive ownership");
            TrayConfiguration.Move(pref,"mouse",b.Id);
            Check(!a.Members.Contains("mouse")&&b.Members.Contains("mouse"),"moving mouse into group B removes it from group A");
            TrayConfiguration.Move(pref,"mouse",TrayConfiguration.FirstId);
            Check(TrayConfiguration.Owner(pref,"mouse")==TrayConfiguration.FirstId,"returning mouse restores first-group ownership");
            pref.HiddenDeviceIds.Add("headset");TrayConfiguration.Move(pref,"headset",a.Id);a.DeviceId="headset";
            f.Owner.SavePreferences(pref);f.Owner.ConfigurationChanged(false);
            Check(TrayConfiguration.Find(DeviceSettings.Current,a.Id).DeviceId=="headset"&&DeviceSettings.Current.TrayDeviceId==null,"extra-group pin is independent from legacy first-group pin");
            pref=DeviceSettings.Current.Clone();TrayConfiguration.Remove(pref,a.Id);f.Owner.SavePreferences(pref);f.Owner.ConfigurationChanged(false);
            Check(TrayConfiguration.Owner(DeviceSettings.Current,"headset")==TrayConfiguration.FirstId,"deleting group A returns hidden member to first group");
            if(f.Owner.ActiveControlCenter!=null&&!f.Owner.ActiveControlCenter.IsDisposed)f.Owner.ActiveControlCenter.Close();
        }
    }
    static WirelessDevice[] Append(WirelessDevice[] values,WirelessDevice value){var list=new List<WirelessDevice>(values);list.Add(value);return list.ToArray();}
    static void Integration(){
        using(var f=new Fixture()){
            var first=(NotifyIcon)Field(f.Owner,"tray");var icons=(TrayIconSet)Field(f.Owner,"trayIcons");var original=icons.First;var pref=DeviceSettings.Current;var group=TrayConfiguration.Add(pref);group.Name="耳机组";TrayConfiguration.Move(pref,"headset",group.Id);pref.TraySource="lowest";pref.HiddenDeviceIds.Add("headset");DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);
            var extra=(NativeTrayIcon)icons.For(group.Id);var extraNotify=(NotifyIcon)Field(extra,"tray");Check(Field(f.Owner,"tray")==first&&icons.First==original,"the original NotifyIcon is preserved when groups are added");
            Check(extraNotify.Text=="耳机组：headset 65%"&&first.Text.StartsWith("托盘图标 1：")&&!first.Text.Contains("headset"),"group presentation includes hidden members and excludes them from the first group");
            Check(extraNotify.ContextMenuStrip==first.ContextMenuStrip&&!extraNotify.Visible&&!first.Visible,"all icons share the existing menu and test icons stay hidden");
            f.Owner.WirelessDevices=new WirelessDevice[0];f.Owner.ConfigurationChanged(false);Check(extraNotify.Text=="耳机组：没有已连接的设备"&&icons.For(group.Id)==extra,"an empty group keeps its icon and connection message");
            var status=f.Owner.BuildStatusJson();Check(!status.Contains("耳机组")&&!status.Contains("TrayGroups"),"extra groups do not leak into the MyDockFinder state schema");
            var click=new Point(Screen.PrimaryScreen.Bounds.Left+200,Screen.PrimaryScreen.Bounds.Top+12);f.Owner.CursorPosition=delegate{return click;};
            f.Popup.Dispose();NotifyClick(extraNotify,1);var panel=(Details)Field(f.Owner,"details");Check(panel!=null&&!panel.IsDisposed,"an additional icon opens the shared panel");
            Check(DeviceSettings.Current.LastTrayIconPosition.Point==click,"an additional tray icon records the same injected click position");
            NotifyClick(first,2);Check(panel.IsDisposed,"a double-click release on the first icon uses the same panel toggle");
            var menu=first.ContextMenuStrip;pref=DeviceSettings.Current;TrayConfiguration.Remove(pref,group.Id);DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);Check(first.ContextMenuStrip==menu&&!menu.IsDisposed&&icons.First==original,"removing a real extra NotifyIcon preserves the original icon and shared menu");
        }
    }
    static void HiddenCandidates(bool extraGroups){
        using(var f=new Fixture()){
            var hidden=Device("hidden");hidden.Percent=1;
            f.Owner.WirelessDevices=Append(f.Owner.WirelessDevices,hidden);
            var pref=DeviceSettings.Current;pref.HiddenDeviceIds.Add(hidden.Id);pref.TraySource="lowest";
            TrayGroup group=null;if(extraGroups){group=TrayConfiguration.Add(pref);TrayConfiguration.Move(pref,"headset",group.Id);}
            DeviceSettings.UseTransientConfiguration(pref);
            foreach(string source in new[]{"lowest","auto","active","mouse","keyboard","headset"}){
                var view=(TrayView)Call(f.Owner,"WirelessTray",source);
                Check(!view.Tooltip.Contains("hidden")&&view.Battery.Percent==65,"hidden device is excluded from first-group automatic rule "+source+" with extra groups="+extraGroups);
            }
            pref.TrayDeviceId=hidden.Id;DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);
            var first=(NotifyIcon)Field(f.Owner,"tray");
            Check(first.Text.Contains("hidden 1%"),"a first-group pin displays a hidden device with extra groups="+extraGroups);
            pref.TrayDeviceId=null;DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);
            Check(!first.Text.Contains("hidden"),"clearing the pin excludes the hidden device again with extra groups="+extraGroups);
            pref.HiddenDeviceIds.Add("mouse");pref.HiddenDeviceIds.Add("keyboard");pref.HiddenDeviceIds.Add("headset");DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);
            Check(((TrayView)Call(f.Owner,"WirelessTray","lowest")).Battery.Percent==null,"all hidden devices leave first-group automatic selection empty with extra groups="+extraGroups);
            pref.TrayDeviceId=hidden.Id;DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);
            Check(first.Text.Contains("hidden 1%"),"the pin remains visible when every device is hidden with extra groups="+extraGroups);
            if(group!=null){
                var icons=(TrayIconSet)Field(f.Owner,"trayIcons");var notify=(NotifyIcon)Field(icons.For(group.Id),"tray");
                Check(notify.Text.EndsWith("headset 65%"),"hidden members remain automatic candidates in an extra group");
                TrayConfiguration.Move(pref,hidden.Id,group.Id);group.DeviceId=hidden.Id;DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);
                Check(notify.Text.EndsWith("hidden 1%")&&!first.Text.Contains("hidden"),"an extra group owns its hidden pin even if the first group still pins it");
                foreach(string id in new[]{"mouse","keyboard"}){
                    var next=TrayConfiguration.Add(pref);TrayConfiguration.Move(pref,id,next.Id);DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);
                    Check(((NotifyIcon)Field(icons.For(next.Id),"tray")).Text.EndsWith(id+" 65%"),"hidden members also display in group "+pref.TrayGroups.Count);
                }
            }
        }
    }
    static void NotifyClick(NotifyIcon icon,int clicks){
        var down=Message.Create(IntPtr.Zero,0x400,IntPtr.Zero,new IntPtr(clicks==2?0x203:0x201));var up=Message.Create(IntPtr.Zero,0x400,IntPtr.Zero,new IntPtr(0x202));
        typeof(NotifyIcon).GetMethod("WmMouseDown",Private).Invoke(icon,new object[]{down,MouseButtons.Left,clicks});typeof(NotifyIcon).GetMethod("WmMouseUp",Private).Invoke(icon,new object[]{up,MouseButtons.Left});
    }
    static void ActiveGroupAndRename(){
        using(var f=new Fixture()){
            var pref=DeviceSettings.Current;pref.TraySource="lowest";var group=TrayConfiguration.Add(pref);group.Source="active";TrayConfiguration.Move(pref,"mouse",group.Id);TrayConfiguration.Move(pref,"keyboard",group.Id);
            f.Owner.WirelessDevices[1].Percent=5;f.Owner.WirelessDevices[0].PhysicalId="device-aaaaaaaaaaaaaaaaaaaaaaaa";DeviceSettings.UseTransientConfiguration(pref);f.Owner.ConfigurationChanged(false);var icons=(TrayIconSet)Field(f.Owner,"trayIcons");var extra=icons.For(group.Id);var notify=(NotifyIcon)Field(extra,"tray");
            Check(notify.Text.EndsWith("keyboard 5%"),"extra active group initially falls back to its lowest reading");
            f.Owner.HandleMouseActivity(new MouseActivitySource("device-aaaaaaaaaaaaaaaaaaaaaaaa",false,0x046D,0xC547));Check(notify.Text.EndsWith("mouse 65%"),"extra active icons refresh even when the first group's rule is not active");
            var updated=DeviceSettings.Current.Clone();TrayConfiguration.Rename(updated,group.Id,"  改名分组  ");f.Owner.SavePreferences(updated);f.Owner.ConfigurationChanged(false);
            Check(TrayConfiguration.Find(DeviceSettings.Current,group.Id).Name=="改名分组","rename saves a sanitized name through the injected writer");
            Check(icons.For(group.Id)==extra&&notify.Text.StartsWith("改名分组："),"renaming updates the tooltip without rebuilding the icon");
        }
    }
    static void SettingsRendering(){
        using(var f=new Fixture()){
            var pref=DeviceSettings.Current;var group=TrayConfiguration.Add(pref);group.Name="十二字符的托盘分组名称测试";TrayConfiguration.Add(pref);TrayConfiguration.Add(pref);TrayConfiguration.Move(pref,"mouse",group.Id);TrayConfiguration.Move(pref,"headset",group.Id);pref.HiddenDeviceIds.Add("headset");DeviceSettings.UseTransientConfiguration(pref);
            foreach(bool dark in new[]{false,true})foreach(var page in new[]{PopupPage.More,PopupPage.Audio}){
                var nav=new PopupNavigation {Page=page,VisibleChoices=7};var rows=PopupPages.Build(f.Owner,nav,false);var size=PopupPages.SizeFor(rows);var ids=new HashSet<int>();var keys=new HashSet<string>();
                foreach(var row in rows){Check(row.Rect.Left>=0&&row.Rect.Right<=size.Width&&row.Rect.Bottom<=size.Height-28,"slim popup rows fit within their panel");Check(keys.Add(row.StableKey),"slim popup rows have unique stable keys: "+page+" "+row.StableKey);if(row.Id>=0)Check(ids.Add(row.Id),"slim popup actions have unique focus IDs");}
                using(var image=new Bitmap(size.Width*2,size.Height*2,PixelFormat.Format32bppPArgb)){
                    using(var g=Graphics.FromImage(image)){g.Clear(Color.Transparent);g.ScaleTransform(2,2);PopupPages.Paint(g,f.Owner,nav,rows,dark,-1,-1,-1);}
                    image.Save(Path.Combine(output,"tray-settings-"+page+"-"+(dark?"dark":"light")+".png"),ImageFormat.Png);
                }
            }
        }
    }
    static void DeviceRendering(){
        VisualDesign.HighContrastOverride=false;
        foreach(int size in new[]{16,20,24,32})foreach(bool dark in new[]{false,true})foreach(string kind in new[]{"mouse","keyboard","headset","gamepad","device"}){
            foreach(int? percent in new int?[]{0,1,15,46,80,100,null})using(var bitmap=TrayGlyph.RenderDevice(percent,false,dark,false,size,kind)){
                Check(bitmap.Width==size&&bitmap.Height==size,"device icon has the requested native size");
                Check(bitmap.GetPixel(0,0).A==0&&bitmap.GetPixel(size-1,size-1).A==0,"glyphs preserve transparent corners");
                for(int x=0;x<size;x++)for(int z=0;z<size;z++)if(bitmap.GetPixel(x,z).A>24)Check(x>0&&x<size-1&&z>0&&z<size-1,"device strokes fit inside the canvas: "+size+" "+kind+" "+percent+" at "+x+","+z+" alpha "+bitmap.GetPixel(x,z).A);
            }
            using(var charge=TrayGlyph.RenderDevice(46,true,dark,false,size,kind))using(var normal=TrayGlyph.RenderDevice(46,false,dark,false,size,kind)){
                bool different=false;for(int x=size*3/4;x<size;x++)for(int y=0;y<size/2;y++)different|=charge.GetPixel(x,y)!=normal.GetPixel(x,y);Check(different,"charging renders the existing lightning marker");
            }
        }
    }
    static void BatteryBars(int size){
        int minimum=size==16?4:size==20?5:size==24?6:8;
        foreach(bool dark in new[]{false,true})foreach(string kind in new[]{"mouse","keyboard","headset","device"})using(var full=TrayGlyph.RenderDevice(100,false,dark,false,size,kind)){
            int top=size,bottom=-1,rows=0;
            for(int y=size-1;y>=(int)Math.Ceiling(size*.62);y--){
                if(full.GetPixel(size/2,y).A>150){if(bottom<0)bottom=y;top=y;rows++;}else if(bottom>=0)break;
            }
            Check(rows>=minimum,"battery bar height at "+size+"px is at least "+minimum+"px; got "+rows);
            Check(rows<=Math.Ceiling(size*.3),"battery bar stays in the lower portion of the icon");int middle=(top+bottom)/2;
            for(int value=0;value<=100;value++)using(var bitmap=TrayGlyph.RenderDevice(value,false,dark,false,size,kind)){
                int filled=0;for(int x=0;x<size;x++)if(bitmap.GetPixel(x,middle).A>150)filled++;
                float expected=value==0?0:Math.Max(1,(size-2)*value/100f);
                Check(Math.Abs(filled-expected)<=1,"proportional fill at "+size+"px / "+value+"%; expected "+expected+", got "+filled);
                Check(value==0?filled==0:filled>=1,"zero is empty and every positive reading has a visible pixel");
            }
            using(var empty=TrayGlyph.RenderDevice(null,false,dark,false,size,kind))using(var zero=TrayGlyph.RenderDevice(0,false,dark,false,size,kind))using(var stale=TrayGlyph.RenderDevice(46,false,dark,true,size,kind))using(var charge=TrayGlyph.RenderDevice(46,true,dark,false,size,kind))using(var normal=TrayGlyph.RenderDevice(46,false,dark,false,size,kind)){
                Check(empty.GetPixel(1,middle).A>24&&empty.GetPixel(size-2,middle).A>24&&empty.GetPixel(0,middle).A==0&&empty.GetPixel(size-1,middle).A==0,"track spans the width with a one-pixel margin");
                Color track=empty.GetPixel(size/2,middle);Check(track.A>24&&track.A<150&&Math.Abs(track.R-track.B)<35,"unknown reading has a visible translucent gray track");
                Check(full.GetPixel(1,top).A<full.GetPixel(size/2,top).A,"battery track and full fill have rounded corners");
                Color gray=stale.GetPixel(2,middle),expectedGray=TrayGlyph.LevelColor(null,dark);Check(Math.Abs(gray.R-expectedGray.R)<=4&&Math.Abs(gray.G-expectedGray.G)<=4&&Math.Abs(gray.B-expectedGray.B)<=4,"historical fill uses the existing gray");
                Color level=normal.GetPixel(2,middle),expectedLevel=TrayGlyph.LevelColor(46,dark);Check(Math.Abs(level.R-expectedLevel.R)<=4&&Math.Abs(level.G-expectedLevel.G)<=4&&Math.Abs(level.B-expectedLevel.B)<=4,"fresh fill uses the existing level color");
                for(int y=top;y<=bottom;y++)for(int x=0;x<size;x++){
                    Check(empty.GetPixel(x,y)==zero.GetPixel(x,y),"unknown and zero readings have the same empty track");
                    Check(charge.GetPixel(x,y)==normal.GetPixel(x,y),"charging marker never covers the bar");
                }
            }
        }
    }
    static void ApproximateTrayBadgePolish(){
        // #1139: approximate readings omit the tiny "~" prefix in 16-32px tray number badges so digits stay full-sized
        // and never resemble a minus sign ("-"), while tooltips still disclose approximation ("约80%").
        foreach(int size in new[]{16,20,24,32})foreach(int level in new[]{80,100}){
            using(var exact=TrayGlyph.Render(level,false,true,false,size,false))
            using(var approx=TrayGlyph.Render(level,false,true,false,size,true)){
                bool same=exact.Width==approx.Width&&exact.Height==approx.Height;
                for(int y=0;same&&y<exact.Height;y++)for(int x=0;same&&x<exact.Width;x++)if(exact.GetPixel(x,y)!=approx.GetPixel(x,y))same=false;
                Check(same,"approximate tray number glyph matches exact digit size without leading ~/- at "+size+"px ("+level+"%)");
            }
        }
        var approxCard=Card("approx","mouse",80);approxCard.Battery.Approximate=true;approxCard.Name="Logitech G";
        Check(TraySelection.Present(new List<WirelessCard>{approxCard},approxCard,"设备").Tooltip.Contains("约80%"),"tray tooltip still discloses approximate battery reading");
    }
    static void TrayIconStyleOptions(){
        // #1184: support rounded white-digit badge ("badge") and transparent minimal digits ("minimal") alongside "number" and "device".
        foreach(string style in new[]{"badge","minimal"}){
            string path=Path.Combine(output,"tray-style-"+style+".json");
            var pref=new AudioBindings {TrayIconStyle=style};
            DeviceSettings.SaveBindings(path,pref);
            var loaded=DeviceSettings.LoadBindings(path);
            Check(loaded.TrayIconStyle==style,"tray icon style "+style+" persists cleanly");
        }
        foreach(int size in new[]{16,20,24,32})foreach(bool dark in new[]{false,true}){
            using(var circle=TrayGlyph.RenderStyle("number",78,false,dark,false,size,"mouse"))
            using(var badge=TrayGlyph.RenderStyle("badge",78,false,dark,false,size,"mouse"))
            using(var minimal=TrayGlyph.RenderStyle("minimal",78,false,dark,false,size,"mouse"))
            using(var badgeCharge=TrayGlyph.RenderStyle("badge",42,true,dark,false,size,"mouse",false,UpdateBadge.Blue,dark))
            using(var minimalCharge=TrayGlyph.RenderStyle("minimal",15,true,dark,false,size,"mouse",false,UpdateBadge.Blue,dark)){
                Check(badge.GetPixel(0,0).A==0&&minimal.GetPixel(0,0).A==0,"corner stays transparent for new tray styles at "+size+"px");
                Check(minimal.GetPixel(1,1).A==0,"minimal style keeps background transparent");
                bool badgeDiffers=false,minimalDiffers=false;
                int badgeOpaque=0,minimalOpaque=0;
                for(int y=0;y<size;y++)for(int x=0;x<size;x++){
                    if(badge.GetPixel(x,y).A>20)badgeOpaque++;
                    if(minimal.GetPixel(x,y).A>20)minimalOpaque++;
                    if(badge.GetPixel(x,y)!=circle.GetPixel(x,y))badgeDiffers=true;
                    if(minimal.GetPixel(x,y)!=badge.GetPixel(x,y))minimalDiffers=true;
                }
                Check(badgeOpaque>size*size/2&&badgeDiffers,"rounded white-digit badge renders distinct filled badge at "+size+"px");
                Check(minimalOpaque>10&&minimalOpaque<badgeOpaque&&minimalDiffers,"minimal style renders transparent-background digits at "+size+"px");
                Check(badgeCharge.Width==size&&minimalCharge.Width==size,"charging + update badge variants render cleanly at "+size+"px");
            }
        }
        // #1368: 16x16 (100% DPI) numeric tray styles use pixel-aligned native glyphs with zero subpixel smear and clean inter-digit gap.
        using(var min64=TrayGlyph.RenderStyle("minimal",64,false,true,false,16,"mouse"))
        using(var num64=TrayGlyph.RenderStyle("number",64,false,true,false,16,"mouse"))
        using(var bdg64=TrayGlyph.RenderStyle("badge",64,false,true,false,16,"mouse"))
        using(var dev64=TrayGlyph.RenderStyle("device_number",64,false,true,false,16,"mouse")){
            int minBlurry=0,minSolid=0,minGapPixels=0,numGapDark=0,numLeftDark=0,numRightDark=0,bdgGapWhite=0,devGapWhite=0,devSolidWhite=0;
            for(int y=0;y<16;y++)for(int x=0;x<16;x++){
                Color mp=min64.GetPixel(x,y);
                if(mp.A>0&&mp.A<255)minBlurry++;
                if(mp.A==255)minSolid++;
                if((x==7||x==8)&&mp.A>0)minGapPixels++;
                Color np=num64.GetPixel(x,y);
                bool darkDigit=np.A==255&&np.R<30&&np.G<30&&np.B<30;
                if((x==7||x==8)&&darkDigit)numGapDark++;
                if(x>=2&&x<=6&&darkDigit)numLeftDark++;
                if(x>=9&&x<=13&&darkDigit)numRightDark++;
                Color bp=bdg64.GetPixel(x,y);
                if((x==7||x==8)&&bp.A==255&&bp.R==255&&bp.G==255&&bp.B==255)bdgGapWhite++;
                Color dp=dev64.GetPixel(x,y);
                if(x>=7&&y>=3&&y<=9){
                    bool coloredDigit=dp.A==255&&(dp.G>120||dp.R>120);
                    if(coloredDigit)devSolidWhite++;
                    if(x==11&&coloredDigit)devGapWhite++;
                }
            }
            Check(minBlurry==0&&minSolid>=40&&minGapPixels==0,"16px minimal '64' renders crisp full-alpha pixels with clean 2px inter-digit gap (#1368)");
            Check(numLeftDark>=14&&numRightDark>=14&&numGapDark==0,"16px number '64' keeps crisp separated digits inside circle (#1368)");
            Check(bdgGapWhite==0,"16px badge '64' preserves clean 2px inter-digit gap (#1368)");
            Check(devSolidWhite>=20&&devGapWhite==0,"16px side-by-side device_number '64' renders crisp separated colored digits (#1368)");
        }
        using(var f=new Fixture()){
            foreach(string style in new[]{"badge","minimal","device_number"}){
                var pref=DeviceSettings.Current.Clone();pref.TrayIconStyle=style;
                f.Owner.SavePreferences(pref);f.Owner.ConfigurationChanged(false);
                Check(DeviceSettings.Current.TrayIconStyle==style,"tray icon style saves and applies: "+style);
            }
        }
    }
    static void DeviceNumberComboAndPerGroupStyles(){
        // #1112: combo "device_number" style + per-group IconStyle override + tooltip safety.
        string path=Path.Combine(output,"tray-1112-roundtrip.json");
        var pref=new AudioBindings {TrayIconStyle="device_number"};
        var headsetGroup=TrayConfiguration.Add(pref);headsetGroup.Name="耳机组";headsetGroup.IconStyle="badge";
        var kbGroup=TrayConfiguration.Add(pref);kbGroup.Name="键盘组";kbGroup.IconStyle=null;
        DeviceSettings.SaveBindings(path,pref);
        string rawJson=File.ReadAllText(path);
        Check(rawJson.Contains("\"IconStyle\":\"badge\""),"explicit group IconStyle persists to JSON");
        var loaded=DeviceSettings.LoadBindings(path);
        Check(loaded.TrayIconStyle=="device_number","global device_number style survives round trip");
        Check(loaded.TrayGroups.Count==2&&loaded.TrayGroups[0].IconStyle=="badge"&&loaded.TrayGroups[1].IconStyle==null,"per-group IconStyle and null inheritance survive round trip");
        Check(TrayConfiguration.EffectiveGroupTrayIconStyle(loaded,loaded.TrayGroups[0])=="badge","group override beats global style");
        Check(TrayConfiguration.EffectiveGroupTrayIconStyle(loaded,loaded.TrayGroups[1])=="device_number","null group style inherits global style");

        // Malformed JSON IconStyle must degrade cleanly to null without dropping the group or legacy settings.
        var malformed=Load(",\"TrayGroups\":[{\"Id\":\"g2\",\"Name\":\"耳机\",\"IconStyle\":\"unknown_future\",\"Members\":[\"h1\"]},{\"Id\":\"g3\",\"Name\":\"键盘\",\"IconStyle\":123,\"Members\":[\"k1\"]}],\"TrayIconStyle\":\"device_number\"");
        Kept(malformed);
        Check(malformed.TrayIconStyle=="device_number"&&malformed.TrayGroups.Count==2&&malformed.TrayGroups[0].IconStyle==null&&malformed.TrayGroups[1].IconStyle==null,"invalid or non-string group IconStyle degrades cleanly to inherit");

        // Verify distinct top device silhouettes and bottom numeric pill across sizes and themes.
        VisualDesign.HighContrastOverride=false;
        foreach(int size in new[]{16,20,24,32})foreach(bool dark in new[]{false,true}){
            using(var mouse79=TrayGlyph.RenderStyle("device_number",79,false,dark,false,size,"mouse",false,null,dark))
            using(var headset79=TrayGlyph.RenderStyle("device_number",79,false,dark,false,size,"headset",false,null,dark))
            using(var keyboard79=TrayGlyph.RenderStyle("device_number",79,false,dark,false,size,"keyboard",false,null,dark))
            using(var gamepad79=TrayGlyph.RenderStyle("device_number",79,false,dark,false,size,"gamepad",false,null,dark))
            using(var mouse100=TrayGlyph.RenderStyle("device_number",100,false,dark,false,size,"mouse",false,null,dark))
            using(var badge79=TrayGlyph.RenderStyle("badge",79,false,dark,false,size,"mouse",false,null,dark))
            using(var device79=TrayGlyph.RenderStyle("device",79,false,dark,false,size,"mouse",false,null,dark))
            using(var chargeUpdate=TrayGlyph.RenderStyle("device_number",42,true,dark,false,size,"keyboard",false,UpdateBadge.Blue,dark)){
                Check(mouse79.Width==size&&mouse79.Height==size&&chargeUpdate.Width==size,"device_number renders exact native size "+size+"px");
                Check(mouse79.GetPixel(0,0).A==0&&mouse79.GetPixel(size-1,size-1).A==0,"device_number keeps transparent corners at "+size+"px");
                Check(chargeUpdate.GetPixel(size-2,1).A>200,"device_number preserves update badge dot when charging + update badge coexist at "+size+"px");
                int splitX=(int)Math.Floor(size*0.40);
                bool mouseVsHeadsetLeft=false,mouseVsKbLeft=false,mouseVsPadLeft=false,pct79Vs100Right=false,diffBadge=false,diffDevice=false;
                for(int y=0;y<size;y++)for(int x=0;x<size;x++){
                    Color m79=mouse79.GetPixel(x,y);
                    if(x<splitX){
                        if(m79!=headset79.GetPixel(x,y))mouseVsHeadsetLeft=true;
                        if(m79!=keyboard79.GetPixel(x,y))mouseVsKbLeft=true;
                        if(m79!=gamepad79.GetPixel(x,y))mouseVsPadLeft=true;
                    }else{
                        if(m79!=mouse100.GetPixel(x,y))pct79Vs100Right=true;
                    }
                    if(m79!=badge79.GetPixel(x,y))diffBadge=true;
                    if(m79!=device79.GetPixel(x,y))diffDevice=true;
                }
                Check(mouseVsHeadsetLeft&&mouseVsKbLeft&&mouseVsPadLeft,"left silhouette distinguishes mouse/headset/keyboard/gamepad at "+size+"px");
                Check(pct79Vs100Right,"right numeric + bar area reflects battery value change (79 vs 100) at "+size+"px");
                Check(diffBadge&&diffDevice,"device_number is visually distinct from badge and device styles at "+size+"px");
            }
        }

        // Render showcase sheet for visual pixel inspection across 16/20/24/32px dark & light taskbars.
        using(var sheet=new Bitmap(760,340,PixelFormat.Format32bppArgb)){
            using(var g=Graphics.FromImage(sheet)){
                g.Clear(Color.FromArgb(24,26,30));
                g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.Half;
                string[] kinds={"mouse","headset","keyboard","gamepad","device"};
                int?[] levels={79,100,42,15,null};
                bool[] charges={false,false,true,false,false};
                int[] sizes={16,20,24,32};
                using(var font=new Font("Segoe UI",11f,FontStyle.Regular,GraphicsUnit.Pixel))
                using(var darkBar=new SolidBrush(Color.FromArgb(28,30,36)))
                using(var lightBar=new SolidBrush(Color.FromArgb(240,242,246)))
                using(var white=new SolidBrush(Color.White))
                using(var ink=new SolidBrush(Color.FromArgb(24,28,34))){
                    for(int row=0;row<2;row++){
                        bool dark=row==0;
                        int baseY=14+row*160;
                        g.FillRectangle(dark?darkBar:lightBar,12,baseY,736,148);
                        g.DrawString(dark?"Dark Taskbar (1:1 + 3x zoom)":"Light Taskbar (1:1 + 3x zoom)",font,dark?white:ink,20,baseY+6);
                        for(int s=0;s<sizes.Length;s++){
                            int px=sizes[s];
                            int x0=20+s*182;
                            g.DrawString(px+"px",font,dark?white:ink,x0,baseY+24);
                            for(int k=0;k<kinds.Length;k++){
                                using(var bmp=TrayGlyph.RenderDeviceNumber(levels[k],charges[k],dark,false,px,kinds[k],false,k==0&&s==3?(Color?)UpdateBadge.Blue:null,dark)){
                                    g.DrawImage(bmp,x0+k*34,baseY+42,px,px);
                                    g.DrawImage(bmp,x0+k*34,baseY+82,32,32);
                                }
                            }
                        }
                    }
                }
            }
            string shot=Path.Combine(output,"tray-device-number-showcase.png");
            sheet.Save(shot,ImageFormat.Png);
            Check(File.Exists(shot)&&new FileInfo(shot).Length>2000,"rendered device_number visual showcase PNG");
        }

        // Popup navigation + live multi-icon style differentiation + tooltip 63-char guard.
        using(var f=new Fixture()){
            var p=DeviceSettings.Current;
            p.TrayIconStyle="badge";
            var grp=TrayConfiguration.Add(p);grp.Name="耳机组";
            TrayConfiguration.Move(p,"headset",grp.Id);
            DeviceSettings.UseTransientConfiguration(p);
            f.Owner.ConfigurationChanged(false);

            // Live multi-icon style differentiation: First ("badge") vs grp ("device_number").
            p=DeviceSettings.Current.Clone();
            TrayConfiguration.Find(p,grp.Id).IconStyle="device_number";
            f.Owner.SavePreferences(p);f.Owner.ConfigurationChanged(false);
            Check(TrayConfiguration.Find(DeviceSettings.Current,grp.Id).IconStyle=="device_number","per-group style persists device_number");

            var icons=(TrayIconSet)Field(f.Owner,"trayIcons");
            string firstKey=(string)Field(icons.First,"lastKey");
            string groupKey=(string)Field(icons.For(grp.Id),"lastKey");
            Check(firstKey.Contains("|badge|")&&groupKey.Contains("|device_number|"),"primary and extra tray icons render with independent styles");

            // Reset back to inherit (null).
            p=DeviceSettings.Current.Clone();
            TrayConfiguration.Find(p,grp.Id).IconStyle=null;
            f.Owner.SavePreferences(p);f.Owner.ConfigurationChanged(false);
            Check(TrayConfiguration.Find(DeviceSettings.Current,grp.Id).IconStyle==null,"selecting inherit clears per-group IconStyle");
            string groupKeyAfter=(string)Field(icons.For(grp.Id),"lastKey");
            Check(groupKeyAfter.Contains("|badge|"),"clearing per-group override immediately reverts extra icon to global style");
        }

        // Tooltip safety guard under extreme long group name + stale suffix + blank device name.
        var longCard=Card("blank-name","mouse",88,false);longCard.Name="   ";
        var safeTip=TraySelection.Present(new List<WirelessCard>{longCard},longCard,"十二字符的托盘分组名称测试");
        Check(safeTip.Tooltip.Length<=63&&safeTip.Tooltip.Contains("无线设备"),"blank device name falls back cleanly within 63-char tooltip limit");
    }
    static void TrayIconsNullSafetyTooltipClampAndDispose(){
        Check(TraySelection.Select(null,"auto",null,null,false,null)==null,"Select tolerates null candidates");
        var primary=Card("mouse-1","mouse",72);primary.Name="Logitech Mouse";
        var nullBattery=new WirelessCard {Id="kb-1",Name="Keyboard Without Battery",Kind="keyboard",Battery=null};
        var nullCandidatesView=TraySelection.Present(null,primary);
        Check(nullCandidatesView.Tooltip==primary.Battery.TooltipFor(primary.Name),"Present tolerates null candidates list");
        var mixedView=TraySelection.Present(new List<WirelessCard>{null,primary,nullBattery},primary);
        Check(mixedView.Tooltip.Length<=63&&mixedView.Tooltip.Contains("Logitech Mouse"),"Present skips null cards and falls back when a candidate has null Battery");
        var nullSelectedBatteryView=TraySelection.Present(new List<WirelessCard>{nullBattery},nullBattery,"默认分组");
        Check(nullSelectedBatteryView.Battery!=null&&nullSelectedBatteryView.Tooltip.Length<=63,"Present handles selected card with null Battery");
        using(var notify=new NotifyIcon()){
            var native=new NativeTrayIcon(notify,false);
            string overlong=new String('A',61)+"😀😀😀";
            Check(native.Update(new TrayView {Battery=new BatteryView {Name="M",Percent=55,Fresh=true},Tooltip=overlong,DeviceKind="mouse"},"number",true,16),"NativeTrayIcon updates cleanly with overlong surrogate tooltip");
            Check(notify.Text.Length<=63,"NativeTrayIcon clamps NotifyIcon.Text to 63 chars");
            for(int i=0;i<notify.Text.Length;i++)if(Char.IsHighSurrogate(notify.Text[i]))Check(i+1<notify.Text.Length&&Char.IsLowSurrogate(notify.Text[++i]),"NativeTrayIcon tooltip clamp preserves surrogate pairs");
            Check(!native.Update(null,"number",true,16),"NativeTrayIcon ignores null view");
            Check(native.Update(new TrayView {Battery=null,Tooltip=null,DeviceKind="device"},"number",true,16),"NativeTrayIcon tolerates null Battery and null Tooltip");
            Check(notify.Text=="","null tooltip maps to empty NotifyIcon.Text");
            native.Dispose();
            native.Dispose();
            native.SetUserVisible(false);
            native.Recreate();
            Check(!native.Update(new TrayView {Battery=new BatteryView {Name="M",Percent=90,Fresh=true},Tooltip="after dispose",DeviceKind="mouse"},"number",true,16),"disposed NativeTrayIcon is idempotent and ignores subsequent calls");
        }
        var first=new FakeIcon();int creations=0;
        var icons=new TrayIconSet(first,delegate(string id){creations++;return new FakeIcon();});
        icons.Sync(null);
        icons.Sync(new[]{null,new TrayGroup {Id=""},new TrayGroup {Id="g2"},new TrayGroup {Id="g2"}});
        Check(creations==1&&icons.For("g2")!=null,"TrayIconSet.Sync ignores null/empty/duplicate groups cleanly");
        icons.Sync(null);
        icons.Dispose();
    }
    [STAThread] static int Main(string[] args){
        output=args.Length>0?args[0]:Path.GetDirectoryName(Application.ExecutablePath);
        var previous=DeviceSettings.Current;
        try {
            Run("configuration contract",Contracts);Run("selection contract",SelectionContract);Run("lifecycle contract",LifecycleContract);Run("device style contract",DeviceStyleContract);Run("preferences entry",PreferencesEntry);
            Run("tolerant configuration and downgrade compatibility",Configuration);Run("exclusive group editing",GroupEditing);Run("pure selection rules",Selection);Run("group tooltip formatting",Tooltips);Run("incremental icon lifecycle and Explorer recovery",Lifecycle);Run("settings navigation and actions",SettingsUi);Run("tray integration",Integration);Run("hidden candidates without extra groups",delegate{HiddenCandidates(false);});Run("hidden candidates with extra groups",delegate{HiddenCandidates(true);});Run("extra-group activity and rename dialog",ActiveGroupAndRename);Run("settings bounds, identity and previews",SettingsRendering);Run("native-size device glyphs and bars",DeviceRendering);
            Run("approximate tray badge omits tiny tilde prefix (#1139)",ApproximateTrayBadgePolish);
            Run("tray icon style options badge & minimal (#1184)",TrayIconStyleOptions);
            Run("device+number combo style and per-group tray styles (#1112)",DeviceNumberComboAndPerGroupStyles);
            Run("tray icons null safety, tooltip clamp and dispose guards",TrayIconsNullSafetyTooltipClampAndDispose);
            Run("TrayIcons tooltip sanitization, empty-group clamp, and dispose fault isolation",TrayIconsSanitizationAndLifecycleHardening);
            Run("TrayGlyph taskbar theme consistency and 100% charging badge layout",TrayGlyphMixedThemeAndPixelShift);
            Run("DeviceSettings null guards, surrogate/bidi sanitization and atomic unread backup",DeviceSettingsHardeningGuards);
            foreach(int size in new[]{16,20,24,32}){int pixels=size;Run("battery bars at "+pixels+"px",delegate{BatteryBars(pixels);});}
            Console.WriteLine(checks+" checks, "+failures+" failures");return failures==0?0:1;
        }finally{VisualDesign.HighContrastOverride=null;DeviceSettings.UseTransientConfiguration(previous);}
    }
    static void DeviceSettingsHardeningGuards(){
        // 1. Null parameter guards across public/internal settings mutators
        bool nullSave=false;try{DeviceSettings.SaveConfiguration(null);}catch(ArgumentNullException){nullSave=true;}
        Check(nullSave,"SaveConfiguration rejects null settings");
        bool nullIfLoaded=false;try{DeviceSettings.SaveConfigurationIfLoaded(null);}catch(ArgumentNullException){nullIfLoaded=true;}
        Check(nullIfLoaded,"SaveConfigurationIfLoaded rejects null settings");
        bool nullTransient=false;try{DeviceSettings.UseTransientConfiguration(null);}catch(ArgumentNullException){nullTransient=true;}
        Check(nullTransient,"UseTransientConfiguration rejects null settings");
        bool nullHide=false;try{DeviceSettings.SetDeviceHidden(null,"dev-1",true);}catch(ArgumentNullException){nullHide=true;}
        Check(nullHide,"SetDeviceHidden rejects null settings");
        bool nullMove=false;try{DeviceSettings.MoveDevice(null,"dev-1",0,null);}catch(ArgumentNullException){nullMove=true;}
        Check(nullMove,"MoveDevice rejects null settings");
        var moveTarget=new AudioBindings {DeviceOrder=new List<string>{"dev-a","dev-b"}};
        DeviceSettings.MoveDevice(moveTarget,"dev-b",0,null);
        Check(moveTarget.DeviceOrder.Count==2&&moveTarget.DeviceOrder[0]=="dev-b","MoveDevice handles null currentOrder cleanly");

        // 2. Surrogate-safe truncation and control/Bidi sanitization in MonitorDeviceName, ManualMergedPairs, DismissedMergePromptKeys, DeviceAliases
        string dir=Path.Combine(output,"ds-hardening-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string settingsFile=Path.Combine(dir,"audio-settings.json");
        var pref=new AudioBindings();
        pref.DesktopWidget.MonitorDeviceName=new string('M',127)+"😀\u202eTAIL";
        pref.TaskbarOverlay.MonitorDeviceName=new string('T',127)+"😀\u2066TAIL";
        pref.ManualMergedPairs.Add(new DeviceMergePair {PrimaryId="dev-p1",SecondaryId="dev-s1",PrimaryName=new string('P',47)+"😀\r\n",SecondaryName="Name\u202eClean"});
        pref.DismissedMergePromptKeys.Add("pair\r\n\u202ekey");
        DeviceSettings.SaveBindings(settingsFile,pref);
        var loaded=DeviceSettings.LoadBindings(settingsFile);
        Check(loaded.DesktopWidget.MonitorDeviceName.Length<=128&&!loaded.DesktopWidget.MonitorDeviceName.Contains("\u202e"),"DesktopWidget.MonitorDeviceName strips Bidi and avoids surrogate split");
        Check(loaded.TaskbarOverlay.MonitorDeviceName.Length<=128&&!loaded.TaskbarOverlay.MonitorDeviceName.Contains("\u2066"),"TaskbarOverlay.MonitorDeviceName strips Bidi and avoids surrogate split");
        foreach(string s in new[]{loaded.DesktopWidget.MonitorDeviceName,loaded.TaskbarOverlay.MonitorDeviceName,loaded.ManualMergedPairs[0].PrimaryName}){
            for(int i=0;i<s.Length;i++)if(Char.IsHighSurrogate(s[i]))Check(i+1<s.Length&&Char.IsLowSurrogate(s[++i]),"CleanBoundedText never leaves an orphan high surrogate");
        }
        Check(!loaded.ManualMergedPairs[0].SecondaryName.Contains("\u202e")&&loaded.DismissedMergePromptKeys[0]=="pairkey","ManualMergedPairs and DismissedMergePromptKeys strip control and Bidi chars");

        var bidiAlias=new AudioBindings {MouseAlias="Mouse\u202eBad"};
        bool bidiAliasRejected=false;try{DeviceSettings.SaveBindings(settingsFile,bidiAlias);}catch(InvalidDataException){bidiAliasRejected=true;}
        Check(bidiAliasRejected,"CleanAlias rejects Unicode Bidi override characters");

        var badAliasKey=new AudioBindings();badAliasKey.DeviceAliases["bad\nkey"]="Mouse";
        bool badAliasKeyRejected=false;try{DeviceSettings.SaveBindings(settingsFile,badAliasKey);}catch(InvalidDataException){badAliasKeyRejected=true;}
        Check(badAliasKeyRejected,"Validate enforces ValidateDeviceId on DeviceAliases keys");

        // 3. PreserveUnreadSettingsFile creates atomic backup within 64KB and skips oversized files
        string corruptFile=Path.Combine(dir,"corrupt.json");
        File.WriteAllText(corruptFile,"{broken");
        DeviceSettings.PreserveUnreadSettingsFile(corruptFile);
        Check(File.Exists(corruptFile+".unread.bak")&&File.ReadAllText(corruptFile+".unread.bak")=="{broken","PreserveUnreadSettingsFile writes atomic unread backup");
        string hugeFile=Path.Combine(dir,"huge.json");
        File.WriteAllBytes(hugeFile,new byte[70000]);
        DeviceSettings.PreserveUnreadSettingsFile(hugeFile);
        Check(!File.Exists(hugeFile+".unread.bak"),"PreserveUnreadSettingsFile skips files exceeding 64KB cap");
    }
    sealed class ThrowingTrayIcon:ITrayIcon {
        internal bool ThrowOnDispose;
        internal int DisposeCount;
        public bool Update(TrayView view,string style,bool dark,int size){return false;}
        public void Recreate(){}
        public void Dispose(){DisposeCount++;if(ThrowOnDispose)throw new InvalidOperationException("simulated dispose error");}
    }
    static void TrayIconsSanitizationAndLifecycleHardening(){
        // 1. ClampTooltip & Present strip NUL, C0/C1 controls, Bidi overrides, and lone UTF-16 surrogates while preserving valid emoji & newlines
        string dirty="Mouse\0Hidden\u0007\u202E\u2066\uD800\uD83D\uDE80\uDC00\nLine2";
        string clamped=TraySelection.ClampTooltip(dirty);
        Check(clamped=="MouseHidden\uD83D\uDE80\nLine2","ClampTooltip strips NUL/C0/Bidi/lone surrogates while keeping emoji and newline");

        // 2. Unselected group tooltip is clamped to <= 63 chars even for very long group names
        string longGroup=new string('组',60)+"\u202E\0";
        var emptyView=TraySelection.Present(new List<WirelessCard>(),null,longGroup);
        Check(emptyView.Tooltip.Length<=63&&!emptyView.Tooltip.Contains("\0")&&!emptyView.Tooltip.Contains("\u202E"),"Present clamps and sanitizes empty-group tooltip to <= 63 chars");

        // 3. Single-line device name strips embedded newlines/NUL/Bidi before building tooltip
        var dirtyCard=new WirelessCard {Id="c1",Name="ATK\0\r\n\u202EMouse",Kind="mouse",Battery=new BatteryView {Percent=88,Fresh=true}};
        var dirtyView=TraySelection.Present(new List<WirelessCard>{dirtyCard},dirtyCard,"组\n名");
        Check(dirtyView.Tooltip.Length<=63&&!dirtyView.Tooltip.Contains("\n")&&!dirtyView.Tooltip.Contains("\0")&&!dirtyView.Tooltip.Contains("\u202E"),"Present strips embedded control/Bidi chars from group and device names");

        // 4. TrayIconSet.Sync and Dispose isolate throwing Dispose() so remaining icons are still disposed and removed
        var firstIcon=new ThrowingTrayIcon {ThrowOnDispose=true};
        var extra1=new ThrowingTrayIcon {ThrowOnDispose=true};
        var extra2=new ThrowingTrayIcon {ThrowOnDispose=false};
        var set=new TrayIconSet(firstIcon,delegate(string id){return id=="g2"?(ITrayIcon)extra1:extra2;});
        set.Sync(new[]{new TrayGroup {Id="g2"},new TrayGroup {Id="g3"}});
        bool syncThrew=false;
        try{set.Sync(new TrayGroup[0]);}catch(InvalidOperationException){syncThrew=true;}
        Check(syncThrew&&extra1.DisposeCount==1&&extra2.DisposeCount==1&&set.For("g2")==null&&set.For("g3")==null,"TrayIconSet.Sync disposes and removes all stale icons even if one Dispose throws");

        var extra3=new ThrowingTrayIcon {ThrowOnDispose=false};
        var set2=new TrayIconSet(firstIcon,delegate(string id){return extra3;});
        set2.Sync(new[]{new TrayGroup {Id="g4"}});
        bool disposeThrew=false;
        try{set2.Dispose();}catch(InvalidOperationException){disposeThrew=true;}
        Check(disposeThrew&&firstIcon.DisposeCount==1&&extra3.DisposeCount==1&&set2.For("g4")==null,"TrayIconSet.Dispose still disposes all extra icons and clears map if First.Dispose throws");
    }
    static void TrayGlyphMixedThemeAndPixelShift(){
        VisualDesign.HighContrastOverride=false;
        // 1. UpdateBadgeBackground("device", ...) honors taskbarDark rather than app dark flag
        Check(TrayGlyph.UpdateBadgeBackground("device",80,true,false,false)==TrayGlyph.LevelColor(80,false),"UpdateBadgeBackground device style uses taskbarDark=false on mixed dark app / light taskbar");
        Check(TrayGlyph.UpdateBadgeBackground("device",80,false,false,true)==TrayGlyph.LevelColor(80,true),"UpdateBadgeBackground device style uses taskbarDark=true on mixed light app / dark taskbar");

        // 2. RenderDevice follows taskbarDark when explicitly specified (mixed app dark / light taskbar)
        using(var mixed=TrayGlyph.RenderDevice(46,false,true,false,24,"mouse",null,false))
        using(var lightRef=TrayGlyph.RenderDevice(46,false,false,false,24,"mouse",null,false))
        using(var darkRef=TrayGlyph.RenderDevice(46,false,true,false,24,"mouse",null,true)){
            bool matchesLight=true,matchesDark=true;
            for(int y=0;y<24;y++)for(int x=0;x<24;x++){
                if(mixed.GetPixel(x,y)!=lightRef.GetPixel(x,y))matchesLight=false;
                if(mixed.GetPixel(x,y)!=darkRef.GetPixel(x,y))matchesDark=false;
            }
            Check(matchesLight&&!matchesDark,"RenderDevice honors taskbarDark=false even when app theme is dark");
        }

        // 3. 100% charging + updateBadge at 16px shifts digits right away from the left-side charging bolt
        using(var badgeNoCharge=TrayGlyph.RenderBadge(100,false,true,false,16,false,UpdateBadge.Blue,true))
        using(var badgeCharge=TrayGlyph.RenderBadge(100,true,true,false,16,false,UpdateBadge.Blue,true))
        using(var numCharge=TrayGlyph.Render(100,true,true,false,16,false,UpdateBadge.Blue,true)){
            Check(badgeCharge.Width==16&&numCharge.Width==16,"16px 100% charging + updateBadge renders cleanly");
            // With right shift (+1), x becomes 3, so col 14 is right edge of second '0' (while uncharged x=2 ends at col 13)
            int whiteArgb=Color.White.ToArgb();
            bool hasRightEdgeDigit=false;
            for(int y=6;y<=11;y++)if(badgeCharge.GetPixel(14,y).ToArgb()==whiteArgb)hasRightEdgeDigit=true;
            Check(hasRightEdgeDigit&&badgeNoCharge.GetPixel(14,7).ToArgb()!=whiteArgb,"100% charging + updateBadge shifts 16px pixel digits 1px right away from left bolt");
        }
    }
}
