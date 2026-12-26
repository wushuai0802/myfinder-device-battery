using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal static class UpdateCloudMirrorMenu {
        static readonly object Gate=new object();
        static Control activeAnchor,lastClosedAnchor;
        static ContextMenuStrip activeMenu;
        static long lastClosedMs=-10000;
        static long NowMs(){return Stopwatch.GetTimestamp()*1000L/Math.Max(1L,Stopwatch.Frequency);}
        internal static void CopyExtractCodeSafely(string extractCode){
            if(String.IsNullOrEmpty(extractCode))return;
            try{
                Clipboard.SetText(extractCode);
            }catch(Exception ex){
                SafeDiagnostic.Transition("updates","cloud_mirror_clipboard_failed:"+ex.GetType().Name);
            }
        }
        static ToolStripMenuItem BuildMenuItem(CloudMirrorLink mirror,Action<string> openUrl,Action<string> copyText){
            var menuItem=new ToolStripMenuItem(mirror.MenuLabel) {Name="CloudMirror_"+mirror.Id,Tag=mirror.Url};
            menuItem.Click+=delegate{
                if(!String.IsNullOrEmpty(mirror.ExtractCode)){
                    if(copyText!=null)copyText(mirror.ExtractCode);
                    else CopyExtractCodeSafely(mirror.ExtractCode);
                }
                if(openUrl!=null)openUrl(mirror.Url);
            };
            return menuItem;
        }
        internal static void Populate(ToolStripItemCollection items,Action<string> openUrl,CloudMirrorLink[] mirrors=null,Action<string> copyText=null){
            if(items==null)return;
            CloudMirrorLink[] list=UpdateCloudMirrors.Resolve(mirrors);
            foreach(var item in list){
                items.Add(BuildMenuItem(item,openUrl,copyText));
            }
        }
        internal static ContextMenuStrip Create(Action<string> openUrl,CloudMirrorLink[] mirrors=null,Action<string> copyText=null){
            var menu=new ContextMenuStrip();
            ThemedContextMenu.Apply(menu);
            Populate(menu.Items,openUrl,mirrors,copyText);
            return menu;
        }
        internal static void Show(Control anchor,Action<string> openUrl,CloudMirrorLink[] mirrors=null,Action<string> copyText=null){
            if(anchor==null||anchor.IsDisposed)return;
            ContextMenuStrip prevToClose=null;
            lock(Gate){
                if(activeMenu!=null&&!activeMenu.IsDisposed&&activeMenu.Visible&&ReferenceEquals(activeAnchor,anchor)){
                    prevToClose=activeMenu;
                }else if(ReferenceEquals(lastClosedAnchor,anchor)&&(NowMs()-lastClosedMs)<=240){
                    lastClosedAnchor=null;
                    return;
                }
            }
            if(prevToClose!=null){
                try{prevToClose.Close();}catch(Exception ex){SafeDiagnostic.Transition("updates","cloud_mirror_toggle_close:"+ex.GetType().Name);}
                return;
            }
            var menu=Create(openUrl,mirrors,copyText);
            lock(Gate){activeAnchor=anchor;activeMenu=menu;}
            menu.Closed+=delegate{
                lock(Gate){
                    if(ReferenceEquals(activeMenu,menu)){
                        activeMenu=null;activeAnchor=null;
                        lastClosedAnchor=anchor;lastClosedMs=NowMs();
                    }
                }
                if(!menu.IsDisposed){
                    try{if(anchor.IsHandleCreated&&!anchor.IsDisposed)anchor.BeginInvoke((MethodInvoker)delegate{if(!menu.IsDisposed)menu.Dispose();});else menu.Dispose();}
                    catch(InvalidOperationException){if(!menu.IsDisposed)menu.Dispose();SafeDiagnostic.Transition("updates","cloud_mirror_menu_dispose");}
                }
            };
            menu.Show(anchor,new Point(0,anchor.Height));
        }
    }
    internal sealed class UpdateDialog:ThemedDialog {
        internal readonly string Version;
        readonly ThemedButton install,skip,cancel,changeLocation,cloudMirrors,primaryMirrorButton,pickLocalZip,coffeeUpgradeHook;
        readonly FlowLayoutPanel mirrorButtonsPanel;
        readonly Label status;readonly ThemedProgress progress;readonly ThemedSection statusArea;
        readonly ThemedSection versionCard,locationCard,localZipCard;readonly Label title,current,next,sponsorBanner,summaryTitle,summaryText,locationTitle,locationPath,localZipTitle,localZipHint,preserveAssetsLabel;readonly FlowLayoutPanel versions;
        readonly ToolTip tips=new ToolTip();
        readonly string currentInstallDirectory,defaultStatusText,supporterFinishPrefix;
        readonly bool isStableInstall,portableInstallMode,isCloudMirrorMode,isSponsorDirectMode,showCoffeeHook;
        readonly SupporterBadgeInfo activeSponsorBadge;
        readonly Func<string,string> pickDirectory;
        readonly Func<string,string> validateDirectory;
        readonly Action<string> openLink;
        readonly Action<string> writeClipboard;
        readonly CloudMirrorLink[] mirrorLinks;
        bool downloading,handedOff,progressShown,cloudMirrorsShown,confettiLaunched;
        int statusTextHeight;
        internal string SelectedInstallDirectory {get;private set;}
        internal bool CloudMirrorsVisible {get{return cloudMirrorsShown;}}
        internal bool IsCloudMirrorMode {get{return isCloudMirrorMode;}}
        internal bool IsSponsorDirectMode {get{return isSponsorDirectMode;}}
        internal bool HasCoffeeUpgradeHook {get{return showCoffeeHook&&coffeeUpgradeHook!=null;}}
        internal event Action InstallRequested,SkipRequested,CancelRequested,SupportRequested;
        internal event Action<string> InstallDirectoryChanged,LocalZipRequested;
        internal UpdateDialog(UpdateRelease release,bool stable):this(release,stable,false,null,null,null,null,false,null,false,null,null){}
        internal UpdateDialog(UpdateRelease release,bool stable,bool cached):this(release,stable,cached,null,null,null,null,false,null,false,null,null){}
        internal UpdateDialog(UpdateRelease release,bool stable,bool cached,string currentInstallDir,string targetInstallDir,Func<string,string> directoryPicker,Func<string,string> directoryValidator,bool allowPortableInstall=false,Action<string> linkOpener=null,bool cloudMirrorMode=false,Action<string> clipboardWriter=null,SupporterBadgeInfo sponsorDirectBadge=null){
            if(release==null)throw new ArgumentNullException("release");
            Version=release.Version??"";
            activeSponsorBadge=sponsorDirectBadge;
            isSponsorDirectMode=sponsorDirectBadge!=null&&sponsorDirectBadge.CanDirectUpdate&&!cloudMirrorMode&&release.SponsorDirectAvailable;
            isCloudMirrorMode=cloudMirrorMode||(release.CloudMirrorOnly&&!isSponsorDirectMode);
            showCoffeeHook=!isSponsorDirectMode&&!(sponsorDirectBadge!=null&&sponsorDirectBadge.CanDirectUpdate)&&(isCloudMirrorMode||release.SponsorDirectAvailable);
            isStableInstall=stable;
            portableInstallMode=!stable&&allowPortableInstall&&!isCloudMirrorMode;
            currentInstallDirectory=currentInstallDir;
            SelectedInstallDirectory=!String.IsNullOrWhiteSpace(targetInstallDir)?targetInstallDir:currentInstallDir;
            pickDirectory=directoryPicker;
            validateDirectory=directoryValidator;
            openLink=linkOpener;
            writeClipboard=clipboardWriter;
            mirrorLinks=UpdateCloudMirrors.Resolve(release!=null?release.CloudMirrors:null);
            bool canInstall=!isCloudMirrorMode&&(stable||portableInstallMode);
            bool showLocation=canInstall&&!String.IsNullOrWhiteSpace(SelectedInstallDirectory);
            string[] summaryItems=(release!=null&&release.Highlights!=null&&release.Highlights.Length>0)
                ?release.Highlights
                :ExtractFriendlySummary(release!=null?release.Body:"");
            bool showSummary=summaryItems.Length>0;
            bool showSponsorBanner=isSponsorDirectMode&&activeSponsorBadge!=null;
            Text="MyFinder 设备电量 · 软件更新";StartPosition=FormStartPosition.CenterScreen;ShowInTaskbar=true;
            FormBorderStyle=FormBorderStyle.Sizable;
            AllowDrop=true;
            // ThemedDialog scales these 96-DPI logical dimensions and pixel fonts together.
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            MaximumSize=Size.Empty;
            bool showLocalZipCard=isCloudMirrorMode;
            ClientSize=new Size(isCloudMirrorMode?520:480,showLocation?(isSponsorDirectMode?488:460):isCloudMirrorMode?536:404);
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=(showLocation?5:4)+(showLocalZipCard?1:0),Margin=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if(showLocation)layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            if(showLocalZipCard)layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            int rowIndex=0;
            versionCard=new ThemedSection(Theme) {Name="VersionCard",Dock=DockStyle.Fill,Height=54};
            int versionRowCount=2+(showSponsorBanner?1:0)+(showSummary?2:0);
            var versionLayout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=versionRowCount,Margin=Padding.Empty};
            versionLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for(int r=0;r<versionRowCount;r++)versionLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            bool beta=release.Prerelease||UpdateVersion.Parse(release.Version).IsBeta;
            title=Caption(cached?(beta?"已缓存测试版":"已缓存版本"):(beta?"发现新测试版":"发现新版本"),true);title.Name="UpdateTitle";title.Margin=Padding.Empty;versionLayout.Controls.Add(title,0,0);
            versions=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true,WrapContents=false,Margin=new Padding(0,4,0,0)};
            current=Caption("当前 "+AppRuntime.Version+" → ");current.Margin=Padding.Empty;
            next=Caption(release.Version);next.Name="NewVersion";next.ForeColor=Theme.Accent;next.Margin=Padding.Empty;
            versions.Controls.AddRange(new Control[]{current,next});versionLayout.Controls.Add(versions,0,1);
            int versionRow=2;
            if(showSponsorBanner){
                string honorText=activeSponsorBadge.IsFounder
                    ?("✦ 核心赞助者「"+activeSponsorBadge.Nickname+"」 · 尊享高速直连更新通道")
                    :("☕ 咖啡支持者「"+activeSponsorBadge.Nickname+"」 · 一键直连更新通道已解锁");
                sponsorBanner=Caption(honorText,true);
                sponsorBanner.Name="SponsorDirectBanner";
                sponsorBanner.Dock=DockStyle.Fill;
                sponsorBanner.Margin=new Padding(0,6,0,0);
                sponsorBanner.ForeColor=Theme.HighContrast?Theme.Accent:(activeSponsorBadge.IsFounder?Color.FromArgb(Theme.Dark?251:146,Theme.Dark?191:88,Theme.Dark?36:6):activeSponsorBadge.AccentColor(Theme.Dark));
                versionLayout.Controls.Add(sponsorBanner,0,versionRow++);
            }
            if(showSummary){
                summaryTitle=Caption("本次更新重点",false,false,true);summaryTitle.Name="UpdateSummaryTitle";summaryTitle.Margin=new Padding(0,10,0,0);
                var summaryBullets=new string[summaryItems.Length];
                for(int i=0;i<summaryItems.Length;i++)summaryBullets[i]="• "+summaryItems[i];
                summaryText=Caption(String.Join(Environment.NewLine,summaryBullets),false,false);
                summaryText.Name="UpdateSummary";summaryText.Dock=DockStyle.Fill;summaryText.Margin=new Padding(0,4,0,0);
                versionLayout.Controls.Add(summaryTitle,0,versionRow++);versionLayout.Controls.Add(summaryText,0,versionRow++);
            }
            versionCard.Controls.Add(versionLayout);layout.Controls.Add(versionCard,0,rowIndex++);
            if(showLocation){
                locationCard=new ThemedSection(Theme) {Name="InstallLocationCard",Dock=DockStyle.Fill,Height=48};
                var locLayout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=2,RowCount=2,Margin=Padding.Empty};
                locLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
                locLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                locLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                locLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                locationTitle=Caption("安装位置",true);locationTitle.Name="InstallLocationTitle";locationTitle.Margin=Padding.Empty;
                locationPath=Caption(SelectedInstallDirectory,false,true);locationPath.Name="InstallLocationPath";locationPath.AutoSize=false;locationPath.AutoEllipsis=true;locationPath.Dock=DockStyle.Fill;locationPath.Margin=new Padding(0,3,8,0);
                changeLocation=new ThemedButton(Theme,ThemedButtonKind.Secondary) {Name="ChangeInstallLocation",Text="更改…",AutoSize=true,Margin=new Padding(8,0,0,0),TabIndex=4};
                changeLocation.Anchor=AnchorStyles.Right;
                locLayout.Controls.Add(locationTitle,0,0);locLayout.Controls.Add(locationPath,0,1);
                locLayout.Controls.Add(changeLocation,1,0);locLayout.SetRowSpan(changeLocation,2);
                locationCard.Controls.Add(locLayout);
                layout.Controls.Add(locationCard,0,rowIndex++);
                changeLocation.Click+=delegate{ChooseInstallDirectory();};
            }
            var notes=new ThemedReleaseNotes(Theme) {Name="ReleaseNotes",AccessibleName="发布说明",Text=Notes(release.Body),TabStop=true,Dock=DockStyle.Fill};
            var section=new ThemedTextBox(Theme,notes) {Name="ReleaseNotesCard",Dock=DockStyle.Fill};layout.Controls.Add(section,0,rowIndex++);
            if(showLocalZipCard){
                localZipCard=new ThemedSection(Theme) {Name="LocalZipCard",Dock=DockStyle.Fill,Height=82};
                var zipLayout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=2,RowCount=showCoffeeHook?4:3,Margin=Padding.Empty};
                zipLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
                zipLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                for(int zr=0;zr<(showCoffeeHook?4:3);zr++)zipLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                localZipTitle=Caption(Localization.T("update.local_zip.title","从本地安装包更新"),true);
                localZipTitle.Name="LocalZipTitle";localZipTitle.Margin=Padding.Empty;
                localZipHint=Caption(Localization.T("update.local_zip.hint","拖入从网盘下载的 .zip 安装包，或点击选择文件；自动检查安装包安全性并更新"),false,true);
                localZipHint.Name="LocalZipHint";localZipHint.Dock=DockStyle.Fill;localZipHint.Margin=new Padding(0,3,8,0);
                pickLocalZip=new ThemedButton(Theme,ThemedButtonKind.Secondary) {Name="PickLocalZipButton",Text=Localization.T("update.local_zip.pick_btn","选择本地 .zip…"),AutoSize=true,Margin=new Padding(8,0,0,0),TabIndex=6};
                pickLocalZip.Anchor=AnchorStyles.Right;
                pickLocalZip.Click+=delegate{ChooseLocalZipFile();};
                preserveAssetsLabel=Caption(Localization.T("update.preserve_assets","✓ 自动保留全部自定义设备真机图、电量历史、个人设置与支持者勋章"),false,false);
                preserveAssetsLabel.Name="UpdatePreserveAssetsLabel";
                preserveAssetsLabel.Dock=DockStyle.Fill;
                preserveAssetsLabel.Margin=new Padding(0,5,0,0);
                preserveAssetsLabel.ForeColor=Theme.HighContrast?Theme.Accent:Color.FromArgb(Theme.Dark?110:21,Theme.Dark?231:128,Theme.Dark?183:61);
                zipLayout.Controls.Add(localZipTitle,0,0);
                zipLayout.Controls.Add(localZipHint,0,1);
                zipLayout.Controls.Add(pickLocalZip,1,0);
                zipLayout.SetRowSpan(pickLocalZip,2);
                zipLayout.Controls.Add(preserveAssetsLabel,0,2);
                zipLayout.SetColumnSpan(preserveAssetsLabel,2);
                if(showCoffeeHook){
                    var hookRow=new FlowLayoutPanel {Name="CoffeeUpgradeHookRow",Dock=DockStyle.Fill,AutoSize=true,WrapContents=true,Margin=new Padding(0,5,0,0),Padding=Padding.Empty};
                    coffeeUpgradeHook=new ThemedButton(Theme,ThemedButtonKind.Text) {Name="CoffeeUpgradeHookButton",Text=Localization.T("update.coffee_hook_btn","☕ 咖啡支持者解锁一键直连"),AutoSize=true,Margin=new Padding(0,0,8,0),TabIndex=7};
                    var hookDesc=Caption(Localization.T("update.coffee_hook","免手动下网盘 · 程序内一键高速直连更新"),false,true);
                    hookDesc.Name="CoffeeUpgradeHookDesc";
                    hookDesc.Margin=new Padding(0,5,0,0);
                    coffeeUpgradeHook.Click+=delegate{if(SupportRequested!=null)SupportRequested();};
                    hookRow.Controls.Add(coffeeUpgradeHook);
                    hookRow.Controls.Add(hookDesc);
                    zipLayout.Controls.Add(hookRow,0,3);
                    zipLayout.SetColumnSpan(hookRow,2);
                }
                localZipCard.Controls.Add(zipLayout);
                layout.Controls.Add(localZipCard,0,rowIndex++);
            }
            DragEnter+=delegate(object s,DragEventArgs e){
                if(!downloading&&!handedOff&&e.Data!=null&&e.Data.GetDataPresent(DataFormats.FileDrop)){
                    var files=e.Data.GetData(DataFormats.FileDrop) as string[];
                    if(files!=null&&files.Length>0&&!String.IsNullOrWhiteSpace(files[0])&&(files[0].EndsWith(".zip",StringComparison.OrdinalIgnoreCase)||System.IO.Directory.Exists(files[0]))){
                        e.Effect=DragDropEffects.Copy;
                        return;
                    }
                }
                e.Effect=DragDropEffects.None;
            };
            DragDrop+=delegate(object s,DragEventArgs e){
                if(downloading||handedOff||e.Data==null||!e.Data.GetDataPresent(DataFormats.FileDrop))return;
                var files=e.Data.GetData(DataFormats.FileDrop) as string[];
                if(files!=null&&files.Length>0)SubmitLocalZipPath(files[0]);
            };
            if(isCloudMirrorMode){
                string cloudNotice=release!=null?release.CloudNotice:"";
                defaultStatusText=!String.IsNullOrWhiteSpace(cloudNotice)
                    ?cloudNotice
                    :Localization.T("update.status.mirror","请任选下方网盘下载完整文件夹。覆盖安装请运行「一键安装自启.bat」；绿色便携请运行「MyFinder Device Battery.exe」。");
                supporterFinishPrefix="";
                cloudMirrorsShown=true;
            }else if(isSponsorDirectMode&&activeSponsorBadge!=null){
                defaultStatusText=activeSponsorBadge.IsFounder
                    ?(portableInstallMode?Localization.T("update.status.direct_founder_portable","尊享直连通道已就绪：点击后高速下载，自动检查安装包安全性并安装到上方目录。"):Localization.T("update.status.direct_founder","尊享直连通道已就绪：点击后高速下载，自动检查安装包安全性并更新。"))
                    :(portableInstallMode?Localization.T("update.status.direct_coffee_portable","专属直连通道已就绪：点击后高速下载，自动检查安装包安全性并安装到上方目录。"):Localization.T("update.status.direct_coffee","专属直连通道已就绪：点击后高速下载，自动检查安装包安全性并更新。"));
                supporterFinishPrefix=activeSponsorBadge.IsFounder
                    ?("✦ 致敬核心赞助者「"+activeSponsorBadge.Nickname+"」的鼎力支持！")
                    :("☕ 感谢咖啡支持者「"+activeSponsorBadge.Nickname+"」请的一杯咖啡！");
                cloudMirrorsShown=true;
            }else{
                defaultStatusText=cached?"这是已缓存的官方发布版本；下载时仍会重新校验签名和附件。":portableInstallMode?"绿色模式：将下载并检查安装包，安装到上方目录后重启（不强制开启自启，原解压目录不会删除）。":stable&&beta?"测试版含待实机验证的功能，不想试用可跳过此版本。":stable?"点击更新后下载，签名与文件校验通过后安装。":"绿色模式：请打开发布页面下载安装。";
                supporterFinishPrefix="";
            }
            status=Caption(ReadyStatusText(),false,true);
            status.Name="UpdateStatus";status.AutoSize=false;status.Dock=DockStyle.Fill;status.Margin=Padding.Empty;
            status.TextChanged+=delegate{RefitStatus();};
            statusArea=new ThemedSection(Theme) {Name="UpdateStatusCard",Dock=DockStyle.Fill};
            progress=new ThemedProgress(Theme) {Name="UpdateProgress",Dock=DockStyle.Bottom,Visible=false};
            statusArea.Controls.Add(status);statusArea.Controls.Add(progress);layout.Controls.Add(statusArea,0,rowIndex++);
            skip=new ThemedButton(Theme,ThemedButtonKind.Text) {Name="SkipUpdate",Text="跳过此版本",AutoSize=true,Margin=Padding.Empty,TabIndex=4};
            cancel=new ThemedButton(Theme,ThemedButtonKind.Secondary) {Name="LaterUpdate",Text="稍后",AutoSize=true,TabIndex=3};
            Control buttonsContainer;
            if(isCloudMirrorMode){
                var footer=new TableLayoutPanel {Dock=DockStyle.Fill,AutoSize=true,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
                footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
                footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                mirrorButtonsPanel=new FlowLayoutPanel {Name="CloudMirrorsRow",Dock=DockStyle.Fill,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,WrapContents=true,FlowDirection=FlowDirection.LeftToRight,Margin=new Padding(0,0,0,8),Padding=Padding.Empty};
                for(int i=0;i<mirrorLinks.Length;i++){
                    var mirrorButton=CreateMirrorButton(mirrorLinks[i],i);
                    mirrorButtonsPanel.Controls.Add(mirrorButton);
                    if(primaryMirrorButton==null)primaryMirrorButton=mirrorButton;
                }
                var actionRow=new TableLayoutPanel {Dock=DockStyle.Fill,AutoSize=true,ColumnCount=2,RowCount=1,Margin=Padding.Empty};
                actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
                actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                skip.Anchor=AnchorStyles.Left;
                cancel.Anchor=AnchorStyles.Right;
                actionRow.Controls.Add(skip,0,0);
                actionRow.Controls.Add(cancel,1,0);
                footer.Controls.Add(mirrorButtonsPanel,0,0);
                footer.Controls.Add(actionRow,0,1);
                buttonsContainer=footer;
            }else{
                string primaryText;
                if(isSponsorDirectMode&&activeSponsorBadge!=null){
                    primaryText=activeSponsorBadge.IsFounder
                        ?(stable?"✦ 尊享一键更新":portableInstallMode?"✦ 尊享下载并安装":"打开发布页面")
                        :(stable?"☕ 一键直连更新":portableInstallMode?"☕ 直连下载并安装":"打开发布页面");
                }else{
                    primaryText=stable?"更新并重启":portableInstallMode?"下载并安装":"打开发布页面";
                }
                install=new ThemedButton(Theme,ThemedButtonKind.Primary) {Name="InstallUpdate",Text=primaryText,AutoSize=true,TabIndex=1};
                cloudMirrors=new ThemedButton(Theme,ThemedButtonKind.Secondary) {Name="CloudMirrorDownload",Text="网盘下载",AutoSize=true,Visible=isSponsorDirectMode,Enabled=isSponsorDirectMode,Margin=new Padding(0,0,8,0),TabIndex=5};
                var buttons=new TableLayoutPanel {Dock=DockStyle.Fill,AutoSize=true,ColumnCount=4,RowCount=1,Margin=Padding.Empty};
                buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                skip.Anchor=AnchorStyles.Left;buttons.Controls.Add(skip,0,0);buttons.Controls.Add(cloudMirrors,1,0);buttons.Controls.Add(cancel,2,0);buttons.Controls.Add(install,3,0);
                buttonsContainer=buttons;
                install.Click+=delegate{
                    if(!confettiLaunched&&isSponsorDirectMode&&(isStableInstall||portableInstallMode)){
                        confettiLaunched=true;
                        SupporterConfettiOverlay.LaunchFromControl(this,install,activeSponsorBadge!=null&&activeSponsorBadge.IsFounder?SupporterConfettiStyle.Founder:SupporterConfettiStyle.Coffee);
                    }
                    if(InstallRequested!=null)InstallRequested();
                };
                cloudMirrors.Click+=delegate{UpdateCloudMirrorMenu.Show(cloudMirrors,OpenMirrorUrl,mirrorLinks,writeClipboard);};
            }
            layout.Controls.Add(buttonsContainer,0,rowIndex);Controls.Add(layout);
            if(isCloudMirrorMode){AcceptButton=primaryMirrorButton??cancel;CancelButton=cancel;ActiveControl=primaryMirrorButton??cancel;}
            else{AcceptButton=install;CancelButton=cancel;ActiveControl=install;}
            if(showLocation)RefreshLocationUi();
            Func<int,int> surrounding=delegate(int width){SizeStatus(width);return versionCard.Height+versionCard.Margin.Vertical+(locationCard!=null?locationCard.Height+locationCard.Margin.Vertical:0)+(localZipCard!=null?localZipCard.Height+localZipCard.Margin.Vertical:0)+statusArea.Height+statusArea.Margin.Vertical+section.Padding.Vertical+section.Margin.Vertical;};
            ConfigureLayout(layout,buttonsContainer,delegate(int width){return surrounding(width)+2*notes.LineHeight+4;},delegate(int width){return surrounding(width)+notes.PreferredNotesHeight(width-section.Padding.Horizontal);});
            notes.TextChanged+=delegate{FitToWorkingArea(false);};
            Shown+=delegate{notes.Select(0,0);FocusAction(handedOff?null:downloading?cancel:isCloudMirrorMode?(primaryMirrorButton??cancel):install);};
            skip.Click+=delegate{if(SkipRequested!=null)SkipRequested();};
            cancel.Click+=delegate{if(downloading){if(CancelRequested!=null)CancelRequested();status.Text="正在取消…";FocusAction(null);cancel.Enabled=false;}else Close();};
            FormClosing+=delegate(object sender,FormClosingEventArgs e){if(downloading&&!handedOff){e.Cancel=true;if(CancelRequested!=null)CancelRequested();status.Text="正在取消…";}};
        }
        bool IsMigratingLocation(){return isStableInstall&&!String.IsNullOrWhiteSpace(currentInstallDirectory)&&!String.IsNullOrWhiteSpace(SelectedInstallDirectory)&&!UpdateInstallPaths.IsSameDirectory(currentInstallDirectory,SelectedInstallDirectory);}
        string ReadyStatusText(){return IsMigratingLocation()?"更新并重启后将迁移至所选目录，并清理旧目录程序文件。":defaultStatusText;}
        void RefreshLocationUi(){
            if(locationPath==null)return;
            locationTitle.Text=portableInstallMode?"安装位置（安装后支持一键更新，不强制自启）":IsMigratingLocation()?"安装位置（更新后迁移至此目录）":"安装位置";
            locationPath.Text=SelectedInstallDirectory??"";
            tips.SetToolTip(locationPath,SelectedInstallDirectory??"");
        }
        void ChooseInstallDirectory(){
            if(downloading||handedOff)return;
            string chosen=null;
            if(pickDirectory!=null){chosen=pickDirectory(SelectedInstallDirectory);}
            else{
                using(var browser=new FolderBrowserDialog {Description="选择更新后的安装目录（请选择空目录或新建独立文件夹）",ShowNewFolderButton=true}){
                    string initial=SelectedInstallDirectory;
                    if(!String.IsNullOrWhiteSpace(initial)&&Directory.Exists(initial))browser.SelectedPath=initial;
                    else if(!String.IsNullOrWhiteSpace(currentInstallDirectory)&&Directory.Exists(currentInstallDirectory))browser.SelectedPath=currentInstallDirectory;
                    if(browser.ShowDialog(this)==DialogResult.OK)chosen=browser.SelectedPath;
                }
            }
            if(String.IsNullOrWhiteSpace(chosen))return;
            if(validateDirectory!=null){
                string error=validateDirectory(chosen);
                if(!String.IsNullOrEmpty(error)){status.ForeColor=Theme.Error;status.Text=error;return;}
            }
            string normalized=UpdateInstallPaths.Normalize(chosen)??chosen.Trim();
            SelectedInstallDirectory=normalized;
            RefreshLocationUi();
            status.ForeColor=Theme.Muted;
            status.Text=ReadyStatusText();
            if(InstallDirectoryChanged!=null)InstallDirectoryChanged(normalized);
        }
        internal static string SafeTruncate(string text,int maxLength){
            if(String.IsNullOrEmpty(text)||maxLength<=0)return "";
            if(text.Length<=maxLength)return text;
            int length=maxLength;
            if(length>0&&Char.IsHighSurrogate(text[length-1]))length--;
            return length<=0?"":text.Substring(0,length);
        }
        static bool IsBidiOrSeparator(char c){
            return c=='\u061C'||c=='\u200E'||c=='\u200F'||c=='\u2028'||c=='\u2029'||(c>='\u202A'&&c<='\u202E')||(c>='\u2066'&&c<='\u2069');
        }
        internal static bool TryParseSafeHttpsUri(string url,out Uri uri){
            uri=null;
            if(String.IsNullOrWhiteSpace(url))return false;
            string trimmed=url.Trim();
            if(trimmed.Length==0||trimmed.Length>2048)return false;
            for(int i=0;i<trimmed.Length;i++){
                char c=trimmed[i];
                if(Char.IsControl(c)||Char.IsWhiteSpace(c)||c=='\\'||IsBidiOrSeparator(c))return false;
            }
            Uri parsed;
            if(!Uri.TryCreate(trimmed,UriKind.Absolute,out parsed))return false;
            if(!String.Equals(parsed.Scheme,Uri.UriSchemeHttps,StringComparison.OrdinalIgnoreCase))return false;
            if(String.IsNullOrEmpty(parsed.Host)||parsed.UserInfo.Length!=0)return false;
            uri=parsed;
            return true;
        }
        internal static bool IsSafeHttpsUrl(string url){
            Uri unused;
            return TryParseSafeHttpsUri(url,out unused);
        }
        internal static string[] ExtractFriendlySummary(string releaseNotes,int maxLines=3){
            if(maxLines<=0||String.IsNullOrWhiteSpace(releaseNotes))return new string[0];
            var lines=UpdateText.Notes(releaseNotes).Replace("\r\n","\n").Replace('\r','\n').Split('\n');
            var result=new List<string>();
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool inCodeBlock=false;
            for(int i=0;i<lines.Length&&result.Count<maxLines;i++){
                string trimmed=lines[i].Trim();
                if(trimmed.StartsWith("```",StringComparison.Ordinal)||trimmed.StartsWith("~~~",StringComparison.Ordinal)){inCodeBlock=!inCodeBlock;continue;}
                if(inCodeBlock||trimmed.Length==0)continue;
                if(trimmed.StartsWith("<!--",StringComparison.Ordinal)||Regex.IsMatch(trimmed,@"\A[-*_]{3,}\z"))continue;
                if(Regex.IsMatch(trimmed,@"\A\|(?:\s*:?-{2,}:?\s*\|)+\z"))continue;
                string afterHash=trimmed.TrimStart('#');
                if(afterHash.Length<trimmed.Length&&(afterHash.Length==0||afterHash[0]==' '||afterHash[0]=='\t'))continue;
                if(trimmed.IndexOf("SHA-256",StringComparison.OrdinalIgnoreCase)>=0||trimmed.IndexOf("SHA256",StringComparison.OrdinalIgnoreCase)>=0||Regex.IsMatch(trimmed,@"\b[0-9a-fA-F]{64}\b"))continue;
                string clean=Regex.Replace(trimmed,@"\A(?:>\s*)+","");
                clean=Regex.Replace(clean,@"\A(?:[-*+•]\s+|\d+\.\s+)","");
                clean=Regex.Replace(clean,@"\[([^\]]+)\]\([^)\r\n]+\)","$1");
                clean=clean.Replace("**","").Replace("__","").Replace("`","");
                clean=Regex.Replace(clean,@"\s{2,}"," ").Trim();
                if(clean.Length<2||Regex.IsMatch(clean,@"\Ahttps?://\S+\z",RegexOptions.IgnoreCase))continue;
                if(clean.Length>90)clean=SafeTruncate(clean,89).TrimEnd()+"…";
                if(seen.Add(clean))result.Add(clean);
            }
            return result.ToArray();
        }
        // The notes box is plain text: show GitHub's Markdown headings, bold and code marks as
        // readable text instead of raw symbols.
        internal static string Notes(string text){
            var lines=UpdateText.Notes(text).Replace("\r\n","\n").Replace('\r','\n').Split('\n');
            for(int i=0;i<lines.Length;i++){
                string line=lines[i].Replace("**","").Replace("`","");
                string heading=line.TrimStart('#');
                if(heading.Length<line.Length&&heading.StartsWith(" ",StringComparison.Ordinal))line="【"+heading.Trim()+"】";
                else{int indent=line.Length-line.TrimStart(' ').Length;if(line.Substring(indent).StartsWith("- ",StringComparison.Ordinal))line=line.Substring(0,indent)+"• "+line.Substring(indent+2);}
                lines[i]=line;
            }
            return String.Join(Environment.NewLine,lines);
        }
        void SizeStatus(int width){
            float scale=DialogDpi.Scale(this);
            int versionHeight=versionCard.Padding.Vertical+title.PreferredHeight+versions.Margin.Vertical+Math.Max(current.PreferredHeight,next.PreferredHeight);
            if(sponsorBanner!=null){
                int bannerWidth=Math.Max(1,width);
                versionHeight+=sponsorBanner.Margin.Vertical+sponsorBanner.GetPreferredSize(new Size(bannerWidth,0)).Height;
            }
            if(summaryTitle!=null&&summaryText!=null){
                int summaryWidth=Math.Max(1,width);
                versionHeight+=summaryTitle.Margin.Vertical+summaryTitle.PreferredHeight+summaryText.Margin.Vertical+summaryText.GetPreferredSize(new Size(summaryWidth,0)).Height;
            }
            versionCard.Height=Math.Max((int)Math.Round(54*scale),versionHeight);
            if(locationCard!=null){
                int textHeight=locationTitle.PreferredHeight+locationPath.Margin.Vertical+locationPath.Font.Height;
                locationCard.Height=Math.Max((int)Math.Round(48*scale),locationCard.Padding.Vertical+Math.Max(textHeight,changeLocation.Height));
            }
            if(localZipCard!=null){
                int zipWidth=Math.Max(1,width-localZipCard.Padding.Horizontal);
                int btnW=pickLocalZip!=null?pickLocalZip.PreferredSize.Width+pickLocalZip.Margin.Horizontal:0;
                int hintW=Math.Max(120,zipWidth-btnW);
                int topBlock=Math.Max(
                    localZipTitle.PreferredHeight+localZipHint.Margin.Vertical+localZipHint.GetPreferredSize(new Size(hintW,0)).Height,
                    pickLocalZip!=null?pickLocalZip.PreferredSize.Height:0);
                int preserveH=preserveAssetsLabel.Margin.Vertical+preserveAssetsLabel.GetPreferredSize(new Size(zipWidth,0)).Height;
                int hookH=coffeeUpgradeHook!=null?(coffeeUpgradeHook.PreferredSize.Height+(int)Math.Round(10*scale)):0;
                localZipCard.Height=Math.Max((int)Math.Round(76*scale),localZipCard.Padding.Vertical+topBlock+preserveH+hookH+(int)Math.Round(6*scale));
            }
            int gap=progressShown?(int)Math.Round(12*scale):0;
            status.Padding=new Padding(0,0,0,gap);
            statusTextHeight=StatusTextHeight(width);
            statusArea.Height=statusArea.Padding.Vertical+statusTextHeight+(progressShown?progress.Height+gap:0);
        }
        int StatusTextHeight(int width){
            int single=status.Font.Height;
            if(String.IsNullOrEmpty(status.Text))return single;
            var flags=TextFormatFlags.WordBreak|TextFormatFlags.TextBoxControl|TextFormatFlags.NoPrefix;
            int available=Math.Max(1,width-statusArea.Padding.Horizontal-status.Margin.Horizontal);
            int measured=TextRenderer.MeasureText(status.Text,status.Font,new Size(available,Int32.MaxValue),flags).Height;
            return measured<single*3/2?single:measured;
        }
        // Progress text changes many times per second: resize only when it wraps onto a different number of lines.
        void RefitStatus(){
            if(IsDisposed||Disposing||statusArea==null||progress==null)return;
            int width=Math.Max(1,ClientSize.Width-Padding.Horizontal);
            if(StatusTextHeight(width)==statusTextHeight)return;
            SizeStatus(width);FitToWorkingArea(false);
        }
        void ShowProgress(bool visible){progressShown=visible;progress.Visible=visible;SizeStatus(Math.Max(1,ClientSize.Width-Padding.Horizontal));FitToWorkingArea(false);}
        void FocusAction(Control action){
            ActiveControl=action!=null&&action.Enabled?action:null;
            if(!ContainsFocus)return;
            if(ActiveControl!=null)ActiveControl.Focus();else Focus();
        }
        void OpenMirrorUrl(string url){
            if(String.IsNullOrWhiteSpace(url))return;
            try{
                if(openLink!=null){
                    openLink(url);
                    return;
                }
                Uri uri;
                if(!TryParseSafeHttpsUri(url,out uri)||!UpdateManifestV2Validator.IsAllowedMirrorUri(uri)){
                    throw new InvalidOperationException("Mirror URL is not an allowed https mirror.");
                }
                using(var proc=Process.Start(new ProcessStartInfo(uri.AbsoluteUri) {UseShellExecute=true})){}
            }catch(Exception ex){
                SafeDiagnostic.Transition("updates","cloud_mirror_open_failed:"+ex.GetType().Name);
                if(!IsDisposed){
                    status.ForeColor=Theme.Error;
                    status.Text="无法打开网盘链接，请稍后再试。";
                }
            }
        }
        ThemedButton CreateMirrorButton(CloudMirrorLink entry,int index){
            bool isPrimary=(index==0);
            string buttonText=isPrimary?(entry.MenuLabel+"（推荐）"):entry.MenuLabel;
            var mirrorButton=new ThemedButton(Theme,isPrimary?ThemedButtonKind.Primary:ThemedButtonKind.Secondary) {
                Name="CloudMirrorButton_"+entry.Id,
                Text=buttonText,
                AutoSize=true,
                Margin=new Padding(0,0,8,6),
                TabIndex=index+1
            };
            mirrorButton.Click+=delegate{OpenMirrorEntry(entry);};
            return mirrorButton;
        }
        internal bool OpenMirrorEntry(CloudMirrorLink mirror){
            if(mirror==null||IsDisposed)return false;
            if(!String.IsNullOrEmpty(mirror.ExtractCode)){
                if(writeClipboard!=null)writeClipboard(mirror.ExtractCode);
                else UpdateCloudMirrorMenu.CopyExtractCodeSafely(mirror.ExtractCode);
                status.ForeColor=Theme.Muted;
                status.Text="已复制"+mirror.Name+"提取码（"+mirror.ExtractCode+"），正在打开浏览器…";
                tips.SetToolTip(status,status.Text);
            }else{
                status.ForeColor=Theme.Muted;
                status.Text="正在打开"+mirror.Name+"，请下载完整新版文件夹。";
                tips.SetToolTip(status,status.Text);
            }
            OpenMirrorUrl(mirror.Url);
            return true;
        }
        internal bool OpenCloudMirror(string id){
            CloudMirrorLink mirror=null;
            if(mirrorLinks!=null){
                for(int i=0;i<mirrorLinks.Length;i++)if(String.Equals(mirrorLinks[i].Id,id,StringComparison.OrdinalIgnoreCase)){mirror=mirrorLinks[i];break;}
            }
            if(mirror==null)mirror=UpdateCloudMirrors.Find(id);
            return OpenMirrorEntry(mirror);
        }
        void ChooseLocalZipFile(){
            if(downloading||handedOff)return;
            using(var dialog=new OpenFileDialog {
                Title=Localization.T("update.local_zip.dialog_title","选择官方发行 .zip 安装包"),
                Filter=Localization.T("update.local_zip.dialog_filter","发行压缩包 (*.zip)|*.zip"),
                CheckFileExists=true,
                Multiselect=false,
                RestoreDirectory=true
            }){
                if(dialog.ShowDialog(this)==DialogResult.OK){
                    SubmitLocalZipPath(dialog.FileName);
                }
            }
        }
        internal void SubmitLocalZipPath(string path){
            if(IsDisposed||downloading||handedOff)return;
            string trimmed=path==null?"":path.Trim();
            if(String.IsNullOrWhiteSpace(trimmed)||(!trimmed.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)&&!System.IO.Directory.Exists(trimmed))){
                status.ForeColor=Theme.Error;
                status.Text=Localization.T("update.local_zip.err_ext","请拖入或选择 .zip 格式的官方发行压缩包。");
                tips.SetToolTip(status,status.Text);
                return;
            }
            if(LocalZipRequested!=null)LocalZipRequested(trimmed);
        }
        internal void BeginSkip(){if(IsDisposed)return;skip.Enabled=false;}
        internal void VerifyingLocalZip(){if(IsDisposed)return;downloading=true;handedOff=false;cancel.Enabled=true;FocusAction(cancel);if(install!=null)install.Enabled=false;if(pickLocalZip!=null)pickLocalZip.Enabled=false;if(coffeeUpgradeHook!=null)coffeeUpgradeHook.Enabled=false;skip.Enabled=false;if(cloudMirrors!=null){cloudMirrors.Visible=false;cloudMirrors.Enabled=false;}if(changeLocation!=null)changeLocation.Enabled=false;status.ForeColor=Theme.Muted;status.Text=Localization.T("update.local_zip.verifying","正在检查本地安装包的安全性…");tips.SetToolTip(status,status.Text);ShowProgress(true);progress.Value=0;progress.Indeterminate=true;}
        internal void HandoffLocalZip(){if(IsDisposed)return;handedOff=true;cloudMirrorsShown=false;FocusAction(null);cancel.Enabled=false;if(pickLocalZip!=null)pickLocalZip.Enabled=false;if(coffeeUpgradeHook!=null)coffeeUpgradeHook.Enabled=false;if(cloudMirrors!=null){cloudMirrors.Visible=false;cloudMirrors.Enabled=false;}if(changeLocation!=null)changeLocation.Enabled=false;ShowProgress(true);progress.Indeterminate=false;progress.Value=100;status.ForeColor=Theme.Muted;status.Text=Localization.T("update.local_zip.handoff","安装包检查通过，正在退出并升级…");}
        internal void Downloading(){if(IsDisposed)return;downloading=true;handedOff=false;cloudMirrorsShown=false;cancel.Enabled=true;FocusAction(cancel);if(install!=null)install.Enabled=false;if(pickLocalZip!=null)pickLocalZip.Enabled=false;if(coffeeUpgradeHook!=null)coffeeUpgradeHook.Enabled=false;skip.Enabled=false;if(cloudMirrors!=null){cloudMirrors.Visible=false;cloudMirrors.Enabled=false;}if(changeLocation!=null)changeLocation.Enabled=false;status.ForeColor=Theme.Muted;status.Text=isSponsorDirectMode&&!String.IsNullOrEmpty(supporterFinishPrefix)?(supporterFinishPrefix+" 正在通过专属直连通道下载并检查安装包…"):"正在下载和校验…";tips.SetToolTip(status,status.Text);ShowProgress(true);progress.Value=0;progress.Indeterminate=true;}
        internal void StatusNotice(string text){if(IsDisposed||String.IsNullOrEmpty(text))return;status.ForeColor=Theme.Muted;status.Text=text;tips.SetToolTip(status,text);}
        internal void Progress(long bytes,long total){
            if(IsDisposed)return;int percent=total>0?(int)Math.Max(0,Math.Min(100,bytes*100.0/total)):0;
            status.Text="已下载 "+(Math.Max(0,bytes)/1048576.0).ToString("F1",CultureInfo.InvariantCulture)+" MB"+(total>0?" / "+(total/1048576.0).ToString("F1",CultureInfo.InvariantCulture)+" MB（"+percent.ToString(CultureInfo.InvariantCulture)+"%）":"");
            progress.Indeterminate=total<=0;progress.Value=percent;
        }
        static string FormatDownloadSpeed(long bytesPerSecond){
            if(bytesPerSecond<=0)return "";
            if(bytesPerSecond>=1048576L)return (bytesPerSecond/1048576.0).ToString("F1",CultureInfo.InvariantCulture)+" MB/s";
            if(bytesPerSecond>=1024L)return (bytesPerSecond/1024L).ToString(CultureInfo.InvariantCulture)+" KB/s";
            return bytesPerSecond.ToString(CultureInfo.InvariantCulture)+" B/s";
        }
        internal void Progress(long bytes,long total,long bytesPerSecond,int activeStreams){
            if(IsDisposed)return;int percent=total>0?(int)Math.Max(0,Math.Min(100,bytes*100.0/total)):0;
            string text="已下载 "+(Math.Max(0,bytes)/1048576.0).ToString("F1",CultureInfo.InvariantCulture)+" MB"+(total>0?" / "+(total/1048576.0).ToString("F1",CultureInfo.InvariantCulture)+" MB（"+percent.ToString(CultureInfo.InvariantCulture)+"%）":"");
            if(total<=0||bytes<total){
                if(activeStreams>1)text+=" · "+activeStreams.ToString(CultureInfo.InvariantCulture)+" 路";
                string speed=FormatDownloadSpeed(bytesPerSecond);
                if(!String.IsNullOrEmpty(speed))text+=" · "+speed;
            }
            status.Text=text;
            progress.Indeterminate=total<=0;progress.Value=percent;
        }
        internal void Finished(string text,bool showCloudMirrors=false,bool hasPartialResume=false){if(IsDisposed)return;text=text??"";downloading=false;handedOff=false;bool keepMirrors=isCloudMirrorMode||isSponsorDirectMode||showCloudMirrors;cloudMirrorsShown=keepMirrors;status.Text=text;tips.SetToolTip(status,text);status.ForeColor=text.StartsWith("已取消",StringComparison.Ordinal)||text.StartsWith("下载仍在本地等待",StringComparison.Ordinal)?Theme.Muted:Theme.Error;if(install!=null){install.Enabled=true;if(hasPartialResume)install.Text="从断点继续重试";}if(pickLocalZip!=null)pickLocalZip.Enabled=true;if(coffeeUpgradeHook!=null)coffeeUpgradeHook.Enabled=true;skip.Enabled=true;cancel.Enabled=true;if(cloudMirrors!=null){cloudMirrors.Visible=keepMirrors;cloudMirrors.Enabled=keepMirrors;}if(changeLocation!=null)changeLocation.Enabled=true;progress.Indeterminate=false;progress.Value=0;ShowProgress(false);FocusAction(isCloudMirrorMode?(Control)(primaryMirrorButton??cancel):(showCloudMirrors&&!hasPartialResume?(Control)cloudMirrors:install));}
        internal void Handoff(){if(IsDisposed)return;handedOff=true;cloudMirrorsShown=false;FocusAction(null);cancel.Enabled=false;if(pickLocalZip!=null)pickLocalZip.Enabled=false;if(coffeeUpgradeHook!=null)coffeeUpgradeHook.Enabled=false;if(cloudMirrors!=null){cloudMirrors.Visible=false;cloudMirrors.Enabled=false;}if(changeLocation!=null)changeLocation.Enabled=false;ShowProgress(true);progress.Indeterminate=false;progress.Value=100;status.ForeColor=Theme.Muted;status.Text=portableInstallMode?"签名与文件校验通过，正在退出并安装到所选目录…":IsMigratingLocation()?"签名与文件校验通过，正在退出并迁移安装…":"签名与文件校验通过，正在退出并安装…";}
        internal void Shutdown(){if(IsDisposed)return;handedOff=true;downloading=false;Close();}
        protected override void Dispose(bool disposing){if(disposing)tips.Dispose();base.Dispose(disposing);}
    }
    [DataContract] internal sealed class UpdateResult {
        [DataMember(Name="schema")] public int Schema {get;set;}
        [DataMember(Name="status")] public string Status {get;set;}
        [DataMember(Name="version")] public string Version {get;set;}
        [DataMember(Name="reason")] public string Reason {get;set;}
        [DataMember(Name="timeUtc")] public string TimeUtc {get;set;}
        [DataMember(Name="notified")] public bool Notified {get;set;}
    }
    internal sealed class UpdateController:IDisposable {
        readonly Control dispatch;readonly Action changed;readonly Action<string,string,bool> balloon;
        readonly UpdateProcess installer;readonly IUpdateTransport http;readonly string data,executable;
        readonly DateTime started=DateTime.UtcNow;readonly object gate=new object();
        readonly System.Threading.Timer timer;
        volatile UpdateChecker checker;bool? betaChoice;UpdateRelease available;UpdateDialog dialog;bool availableCached;
        CancellationTokenSource checkCancel,downloadCancel;volatile bool automaticInFlight;bool downloadCommitted;
        volatile bool disposed;int checking,installing,skipping;
        string status="尚未检查";
        bool useCloudManifest=true;
        internal bool UseCloudManifest {get{return useCloudManifest;} set{useCloudManifest=value;if(checker!=null)checker.PreferCloudManifest=value;}}
        internal string ManifestPublicKeyOverride {get;set;}
        internal Action OpenSupportPage {get;set;}
        internal CloudMirrorLink[] CloudMirrors {get{return checker==null?UpdateCloudMirrors.All:checker.ActiveMirrors;}}
        internal string LastFailure {get;private set;}
        internal string CurrentInstallDirectory {get{return installer.InstallDirectory;}}
        internal bool IsStableInstalledQuick {get{return UpdateProcess.HasMatchingStableReceipt(executable,data);}}
        internal bool TryValidateInstallDirectory(string candidate,out string normalized,out string error){
            return TryValidateInstallDirectory(candidate,out normalized,out error,false);
        }
        internal bool TryValidateInstallDirectory(string candidate,out string normalized,out string error,bool portableInstall){
            if(!UpdateInstallPaths.TryValidateTarget(candidate,installer.InstallDirectory,data,out normalized,out error,true))return false;
            if(portableInstall&&UpdateInstallPaths.IsSameDirectory(normalized,installer.InstallDirectory)){
                normalized=null;
                error="绿色模式不能原地覆盖当前解压目录，请选择其他空目录（如默认固定目录）。";
                return false;
            }
            return true;
        }
        static bool CatalogWaitCode(string code){return code=="update_waiting_catalog"||code=="update_http_403"||code=="update_http_429";}
        internal string Status {get{return StatusAt(DateTime.UtcNow);}}
        internal string StatusAt(DateTime now){
            if(checking!=0)return "正在检查更新…";
            if(checker!=null){
                var wait=checker.Backoff(UpdateBackoffScope.Catalog,now);string code=checker.ErrorCode;
                if(CatalogWaitCode(code)||wait.Waiting(now))return CheckStatus(available,now);
                if(!automaticInFlight&&(code=="update_timeout"||code=="update_network_failed"))
                    return CheckStatus(available,now)+(available==null?"":"；已缓存版本 "+available.Version);
            }
            return available!=null?(availableCached?"已缓存版本 ":"有新版本 ")+available.Version:!DeviceSettings.Current.AutoCheckUpdates?"自动检查已关闭":status;
        }
        internal bool Available {get{return available!=null;}}
        internal string Version {get{return available==null?null:available.Version;}}
        internal bool ShouldOfferCloudMirrors {get{return useCloudManifest||UpdateCloudMirrors.IsGitHubCheckFailure(Status)||!String.IsNullOrEmpty(LastFailure);}}
        internal static bool ShouldOfferCloudMirrorsForError(Exception error){
            if(error==null||error is OperationCanceledException)return false;
            if(error is UpdateHttpFailure)return true;
            var cause=error.GetBaseException();
            if(error is TimeoutException||cause is TimeoutException)return true;
            var web=error as WebException??cause as WebException;
            if(web!=null)return web.Status!=WebExceptionStatus.RequestCanceled;
            if(cause is SocketException)return true;
            var io=error as IOException;
            if(io!=null&&!UpdateDownload.IsLocalFileIoError(io))return true;
            if(error is InvalidDataException&&error.Message=="Truncated update download.")return true;
            return false;
        }
        static bool IncludeBetaPreference(){bool defaults;var pref=DeviceSettings.ReadSnapshot(out defaults);return !defaults&&pref.IncludeBetaUpdates;}
        internal bool BadgeVisible {get{bool defaults;var pref=DeviceSettings.ReadSnapshot(out defaults);return !defaults&&Available&&checker!=null&&checker.BadgeVisible(pref.ShowUpdateBadge,pref.AutoCheckUpdates);}}
        internal UpdateController(Control control,Action refresh,Action<string,string,bool> notify,IUpdateTransport transport=null,string dataDirectory=null,string executablePath=null,bool runTimer=true){
            dispatch=control;changed=refresh;balloon=notify;data=dataDirectory??DeviceSettings.DataDirectory;executable=executablePath??Application.ExecutablePath;betaChoice=IncludeBetaPreference();
            installer=new UpdateProcess(executable,data);http=transport??new UpdateHttp(AppRuntime.Version);
            timer=new System.Threading.Timer(delegate{Check(true);},null,Timeout.Infinite,Timeout.Infinite);
            if(runTimer)timer.Change(0,60000);
        }
        void Post(Action action){
            if(disposed||dispatch==null||dispatch.IsDisposed)return;
            try{dispatch.BeginInvoke((MethodInvoker)delegate{if(!disposed)action();});}
            catch(ObjectDisposedException ex){SafeDiagnostic.Transition("update_ui","post:"+ex.GetType().Name);}
            catch(InvalidOperationException ex){SafeDiagnostic.Transition("update_ui","post:"+ex.GetType().Name);}
        }
        void Initialize(){
            if(checker!=null)return;
            checker=new UpdateChecker(http,Path.Combine(data,"update-state.json"),AppRuntime.Version,started) {
                IncludeBeta=IncludeBetaPreference,
                PreferCloudManifest=useCloudManifest,
                ManifestPublicKeyOverride=ManifestPublicKeyOverride
            };
            var cached=checker.CachedRelease;if(cached!=null)Post(delegate{available=cached;availableCached=true;changed();});
            try{UpdateDownload.CleanStale(Path.Combine(data,"updates"),DateTime.UtcNow);}catch(Exception){SafeDiagnostic.Transition("updates","update_cleanup_failed");}
            string path=Path.Combine(data,"update-result.json");
            try{
                if(!File.Exists(path))return;var result=UpdateJson.ReadFile<UpdateResult>(path,16384);
                if(result==null||result.Schema!=1||result.Status!="failed")return;
                string failure=InstallFailure(UpdateText.Notes(result.Reason));if(failure.Length>1500)failure=UpdateDialog.SafeTruncate(failure,1500);
                bool notify=!result.Notified;result.Notified=true;AtomicText.Write(path,UpdateJson.Text(result));
                Post(delegate{LastFailure=failure;changed();if(notify)balloon("上次更新失败",failure,false);});
            }catch(Exception){SafeDiagnostic.Transition("updates","update_result_read_failed");}
        }
        internal void Check(bool automatic){
            if(disposed||Interlocked.CompareExchange(ref checking,1,0)!=0)return;
            var cancellation=new CancellationTokenSource();lock(gate){checkCancel=cancellation;automaticInFlight=automatic;}
            if(!automatic)Post(delegate{status="正在检查更新…";changed();});
            ThreadPool.QueueUserWorkItem(delegate{
                try{
                    Initialize();if(disposed)return;
                    bool defaults;var pref=DeviceSettings.ReadSnapshot(out defaults);
                    bool enabled=!defaults&&pref.AutoCheckUpdates;
                    var release=checker.Check(automatic,enabled,DateTime.UtcNow,cancellation.Token);
                    if(checker.ErrorCode!=null&&checker.ErrorCode!="update_waiting_catalog")SafeDiagnostic.Transition("updates",checker.ErrorCode);
                    if(release!=null){
                        bool notify=checker.MarkNotified(release.Version);
                        Post(delegate{available=checker.CachedRelease;availableCached=false;if(available==null){if(!automatic)status="未发现新版本";changed();return;}status="有新版本 "+available.Version;changed();if(automatic){if(notify&&available!=null)balloon("MyFinder 设备电量更新",status,true);}else ShowAvailable(true);});
                    }else Post(delegate{var cached=checker.CachedRelease;if(automatic&&available==cached)return;available=cached;availableCached=cached!=null;
                        // Countdown text is computed live by Status, never kept as a fallback after ErrorCode changes.
                        if(!automatic)status=CatalogWaitCode(checker.ErrorCode)?"上次检查未完成，已可手动重试":CheckStatus(cached,DateTime.UtcNow);changed();});
                }catch(Exception){SafeDiagnostic.Transition("updates","update_check_failed");if(!automatic)Post(delegate{status="检查未完成，详情已记入诊断";changed();});}
                finally{lock(gate){if(checkCancel==cancellation)checkCancel=null;}cancellation.Dispose();Interlocked.Exchange(ref checking,0);Post(changed);}
            });
        }
        internal void ConfigurationChanged(){lock(gate){if(!DeviceSettings.Current.AutoCheckUpdates&&automaticInFlight&&checkCancel!=null)checkCancel.Cancel();}var current=checker;bool betas=IncludeBetaPreference();
            if(current!=null){current.PreferCloudManifest=useCloudManifest;available=current.CachedRelease;if(betaChoice.HasValue&&betaChoice.Value!=betas){current.ForgetLastCheck();betaChoice=betas;Check(true);}}betaChoice=betas;changed();}
        internal void Open(){if(available!=null)ShowAvailable(true);else Check(false);}
        void Viewed(UpdateDialog form,bool userInitiated){
            if(!userInitiated||form.IsDisposed||!form.Visible)return;
            string version=form.Version;
            ThreadPool.QueueUserWorkItem(delegate{try{checker.MarkSeen(version,true);Post(changed);}catch(Exception){SafeDiagnostic.Transition("updates","update_seen_write_failed");}});
        }
        SupporterBadgeInfo ResolveDirectUpdateSupporter(out string normalizedToken){
            normalizedToken=null;
            bool defaults;
            var pref=DeviceSettings.ReadSnapshot(out defaults);
            if(defaults||pref==null||String.IsNullOrWhiteSpace(pref.SupporterToken))return null;
            var badge=SupporterBadgeVerifier.ResolveActive(pref);
            if(badge==null||!badge.CanDirectUpdate)return null;
            string clean=SupporterBadgeVerifier.NormalizeTokenInput(pref.SupporterToken);
            if(String.IsNullOrEmpty(clean))return null;
            normalizedToken=clean;
            return badge;
        }
        void HandleSkipRequested(UpdateRelease release,UpdateDialog form){
            if(disposed||release==null||form==null||form.IsDisposed)return;
            if(Interlocked.CompareExchange(ref skipping,1,0)!=0)return;
            form.BeginSkip();
            ThreadPool.QueueUserWorkItem(delegate{
                bool succeeded=false;
                try{
                    if(checker==null)Initialize();
                    checker.Skip(release.Version);
                    succeeded=true;
                }catch(Exception ex){
                    SafeDiagnostic.Transition("updates","skip_save_failed:"+ex.GetType().Name);
                }finally{
                    Interlocked.Exchange(ref skipping,0);
                }
                if(succeeded){
                    Post(delegate{
                        if(available!=null&&available.Version==release.Version)available=null;
                        status="已跳过 "+release.Version;
                        changed();
                        if(!form.IsDisposed)form.Close();
                    });
                }else{
                    Post(delegate{
                        if(!form.IsDisposed)form.Finished("无法保存跳过记录，请稍后再试。");
                    });
                }
            });
        }
        void WireDialogExtras(UpdateDialog form){
            if(form==null)return;
            form.LocalZipRequested+=delegate(string zipPath){BeginLocalZipInstall(zipPath,form);};
            form.SupportRequested+=delegate{
                if(OpenSupportPage!=null)OpenSupportPage();
            };
        }
        internal void OpenLocalZipUpgrade(){
            if(dialog!=null&&!dialog.IsDisposed){DialogVisibility.RestoreAndActivate(dialog);return;}
            var placeholder=available??new UpdateRelease {
                Tag="v"+AppRuntime.Version,
                Body=Localization.T("update.local_zip.hint","拖入从网盘下载的 .zip 安装包，或点击选择文件；自动检查安装包安全性并更新"),
                CloudMirrorOnly=true,
                SponsorDirectAvailable=true,
                CloudMirrors=CloudMirrors
            };
            string directToken;
            var form=new UpdateDialog(placeholder,true,availableCached,null,null,null,null,false,null,true,null,ResolveDirectUpdateSupporter(out directToken));
            dialog=form;
            if(available!=null){form.SkipRequested+=delegate{HandleSkipRequested(available,form);};}
            else{form.BeginSkip();}
            form.CancelRequested+=delegate{lock(gate){if(downloadCancel!=null&&!downloadCommitted)downloadCancel.Cancel();}};
            WireDialogExtras(form);
            form.Show();
        }
        void ShowCloudMirrorsDialog(UpdateRelease release,bool userInitiated){
            string directToken;
            var form=new UpdateDialog(release,true,availableCached,null,null,null,null,false,null,true,null,ResolveDirectUpdateSupporter(out directToken));dialog=form;
            form.SkipRequested+=delegate{HandleSkipRequested(release,form);};
            form.CancelRequested+=delegate{lock(gate){if(downloadCancel!=null&&!downloadCommitted)downloadCancel.Cancel();}};
            WireDialogExtras(form);
            form.Show();Viewed(form,userInitiated);
        }
        void ShowAvailable(bool userInitiated){
            if(dialog!=null&&!dialog.IsDisposed){DialogVisibility.RestoreAndActivate(dialog);Viewed(dialog,userInitiated);return;}var release=available;if(release==null)return;
            string sponsorToken;
            SupporterBadgeInfo sponsorBadge=ResolveDirectUpdateSupporter(out sponsorToken);
            bool useSponsorDirect=release.SponsorDirectAvailable&&sponsorBadge!=null&&sponsorBadge.CanDirectUpdate;
            if(!useSponsorDirect&&(useCloudManifest||release.CloudMirrorOnly)){
                ShowCloudMirrorsDialog(release,userInitiated);
                return;
            }
            ThreadPool.QueueUserWorkItem(delegate{
                bool stable=false;try{stable=installer.IsStable(CancellationToken.None);}catch(Exception){SafeDiagnostic.Transition("updates","update_install_probe_failed");}
                bool installed=stable;
                Post(delegate{
                    if(dialog!=null&&!dialog.IsDisposed){DialogVisibility.RestoreAndActivate(dialog);Viewed(dialog,userInitiated);return;}
                    if(available==null||available.Version!=release.Version)return;
                    bool canPortable=!installed&&installer.CanInstallPortable;
                    if(useSponsorDirect&&!installed&&!canPortable){
                        ShowCloudMirrorsDialog(release,userInitiated);
                        return;
                    }
                    string initialTarget=installed?installer.InstallDirectory:(canPortable?installer.DefaultPortableInstallTarget():null);
                    if(installed||canPortable){
                        string savedTarget=DeviceSettings.Current.UpdateInstallDirectory;
                        if(!String.IsNullOrWhiteSpace(savedTarget)){
                            string validTarget,unusedError;
                            if(installed&&UpdateInstallPaths.IsSameDirectory(savedTarget,installer.InstallDirectory)){
                                try{var clean=DeviceSettings.Current;clean.UpdateInstallDirectory=null;DeviceSettings.SaveConfigurationIfLoaded(clean);}catch(Exception ex){SafeDiagnostic.Transition("updates","update_dir_reset_failed:"+ex.GetType().Name);}
                            }else if(UpdateInstallPaths.TryValidateTarget(savedTarget,installer.InstallDirectory,data,out validTarget,out unusedError,false)&&(!canPortable||!UpdateInstallPaths.IsSameDirectory(validTarget,installer.InstallDirectory))){
                                initialTarget=validTarget;
                            }
                        }
                    }
                    var form=new UpdateDialog(release,installed,availableCached,installed?installer.InstallDirectory:null,(installed||canPortable)?initialTarget:null,null,delegate(string candidate){
                        string normalized,err;
                        return TryValidateInstallDirectory(candidate,out normalized,out err,canPortable)?null:err;
                    },canPortable,null,false,null,useSponsorDirect?sponsorBadge:null);dialog=form;
                    form.InstallDirectoryChanged+=delegate(string nextDir){
                        try{
                            var next=DeviceSettings.Current;
                            next.UpdateInstallDirectory=(installed&&UpdateInstallPaths.IsSameDirectory(nextDir,installer.InstallDirectory))?null:nextDir;
                            DeviceSettings.SaveConfiguration(next);
                            changed();
                        }catch(Exception ex){SafeDiagnostic.Transition("updates","update_dir_save_failed:"+ex.GetType().Name);}
                    };
                    form.SkipRequested+=delegate{HandleSkipRequested(release,form);};
                    form.InstallRequested+=delegate{
                        if(!installed&&!canPortable){
                            Uri pageUri;
                            if(!UpdateDialog.TryParseSafeHttpsUri(release.PageUrl,out pageUri)){form.Finished("无法打开 GitHub 发布页面，可点击「网盘下载」获取。",true);return;}
                            try{using(var proc=Process.Start(new ProcessStartInfo(pageUri.AbsoluteUri) {UseShellExecute=true})){}if(!form.IsDisposed)form.Close();}
                            catch(Exception){if(!form.IsDisposed)form.Finished("无法打开 GitHub 发布页面，可点击「网盘下载」获取。",true);}
                            return;
                        }
                        BeginInstallWithToken(release,form,canPortable,useSponsorDirect?sponsorToken:null);
                    };
                    form.CancelRequested+=delegate{lock(gate){if(downloadCancel!=null&&!downloadCommitted)downloadCancel.Cancel();}};
                    WireDialogExtras(form);
                    form.Show();Viewed(form,userInitiated);
                });
            });
        }
        static string Remaining(UpdateBackoffInfo wait,DateTime now){TimeSpan left=wait.UntilUtc-now;if(left.TotalSeconds<60)return "不到1分钟";if(left.TotalHours<1)return ((int)Math.Ceiling(left.TotalMinutes)).ToString(CultureInfo.InvariantCulture)+"分钟";return ((int)Math.Ceiling(left.TotalHours)).ToString(CultureInfo.InvariantCulture)+"小时";}
        string CheckStatus(UpdateRelease cached,DateTime now){
            var wait=checker.Backoff(UpdateBackoffScope.Catalog,now);string code=checker.ErrorCode;
            string sourceLabel=useCloudManifest?"更新服务":"GitHub";
            if(!wait.Waiting(now)){
                if(CatalogWaitCode(code))return (code=="update_http_403"&&wait.Source!="server"?"上次访问被拒绝，无法确认限流；":"")+"已可手动重试"+(cached==null?"":"；已缓存版本 "+cached.Version);
                if(code=="update_manifest_invalid")return "更新清单签名校验失败，建议点击「网盘下载」获取新版";
                if(code=="update_timeout")return "检查更新超时，可手动重试";
                if(code=="update_network_failed")return "连接 "+sourceLabel+" 失败，可手动重试";
                return code==null?"未发现新版本":"检查未完成，详情已记入诊断";
            }
            if(wait.Source=="legacy")return "沿用旧记录等待检查（来源未知），剩余 "+Remaining(wait,now)+(cached==null?"":"；已缓存版本 "+cached.Version);
            if(code=="update_waiting_catalog")return (wait.Source=="server"?(sourceLabel+" 限流等待中，剩余 "):"本地等待检查，剩余 ")+Remaining(wait,now)+(cached==null?"":"；已缓存版本 "+cached.Version);
            if(code=="update_http_403"&&wait.Source!="server")return "访问被拒绝，无法确认限流；本地等待 "+Remaining(wait,now)+(cached==null?"":"；已缓存版本 "+cached.Version);
            if((code=="update_http_403"||code=="update_http_429")&&wait.Source=="server")return "刚收到服务端限流，请在 "+Remaining(wait,now)+" 后重试"+(cached==null?"":"；已缓存版本 "+cached.Version);
            if(code=="update_http_429")return "刚收到服务端限流，已本地等待 "+Remaining(wait,now)+(cached==null?"":"；已缓存版本 "+cached.Version);
            if(wait.Waiting(now))return (wait.Source=="server"?(sourceLabel+" 限流等待中，剩余 "):"本地等待检查，剩余 ")+Remaining(wait,now)+(cached==null?"":"；已缓存版本 "+cached.Version);
            return code==null?"未发现新版本":"检查未完成，详情已记入诊断";
        }
        static string DownloadWait(UpdateBackoffInfo wait,DateTime now){return "下载仍在本地等待，剩余 "+Remaining(wait,now)+"；不会重复请求附件。";}
        static string DownloadFailure(UpdateHttpFailure error,UpdateBackoffInfo wait,DateTime now){
            if(error.Status==403&&wait.Source!="server")return "访问被拒绝，无法确认限流；下载已本地等待 "+Remaining(wait,now)+"。";
            if((error.Status==403||error.Status==429)&&wait.Source=="server")return "刚收到服务端限流，下载请在 "+Remaining(wait,now)+" 后重试。";
            if(error.Status==429)return "服务端限制下载，已本地等待 "+Remaining(wait,now)+"。";
            return SafeDiagnostic.Clean(error.Message);
        }
        static string SponsorDownloadFailure(UpdateHttpFailure error,UpdateBackoffInfo wait,DateTime now){
            if(error.Status==401)return "感谢码未能通过直连通道校验，请在「诊断与反馈」重新确认感谢码。";
            if(error.Status==403)return "当前感谢码暂未开通直连、已停用或本机未完成设备绑定（咖啡支持者 ¥9.90 及以上可解锁，请在「诊断与反馈」确认绑定状态）。";
            return DownloadFailure(error,wait,now);
        }
        static string FileFailure(uint code){
            switch(code){
                case 0x80070020:
                case 0x80070021: return "更新文件正被占用。请退出 MyFinder，关闭占用该文件的程序后重试。";
                case 0x80070005: return "Windows 拒绝访问更新文件。请检查相关目录权限和安全软件的拦截记录后重试。";
                default: return null;
            }
        }
        static string InstallFailure(string reason){
            var code=Regex.Match(reason,@"\AAn installed payload file is in use or not writable\. Close the application before updating\. File: [^\r\n]*?\. Windows error: 0x([0-9A-Fa-f]{8})\.");
            if(!code.Success)return reason;
            string message=FileFailure(UInt32.Parse(code.Groups[1].Value,NumberStyles.HexNumber,CultureInfo.InvariantCulture));
            if(message==null)return reason;
            int recovery=reason.IndexOf(" Recovery restart failed:",code.Index+code.Length,StringComparison.Ordinal);
            return recovery<0?message:message+reason.Substring(recovery);
        }
        static string AttachmentFailure(Exception error){
            var cause=error.GetBaseException();
            var network=error as WebException??cause as WebException;
            var socket=cause as SocketException;
            if(error is TimeoutException||cause is TimeoutException||(network!=null&&network.Status==WebExceptionStatus.Timeout)
                ||(socket!=null&&socket.SocketErrorCode==SocketError.TimedOut))
                return "下载更新附件超时。请检查网络后重试。";
            if((network!=null&&network.Response==null&&network.Status!=WebExceptionStatus.RequestCanceled)||socket!=null)
                return "无法连接 GitHub 下载更新附件。请检查网络后重试。";
            if(error is InvalidDataException&&error.Message=="Truncated update download.")return "更新附件下载不完整。请重新下载。";
            if(error is UnauthorizedAccessException||cause is UnauthorizedAccessException)return FileFailure(0x80070005);
            return FileFailure(unchecked((uint)error.HResult))??FileFailure(unchecked((uint)cause.HResult))??SafeDiagnostic.Clean(error.Message);
        }
        static string SponsorAttachmentFailure(Exception error){
            string message=AttachmentFailure(error);
            if(message=="无法连接 GitHub 下载更新附件。请检查网络后重试。")return "无法连接专属直连更新服务。请检查网络后重试。";
            return message;
        }
        void BeginLocalZipInstall(string zipPath,UpdateDialog form){
            if(String.IsNullOrWhiteSpace(zipPath)||form==null||form.IsDisposed)return;
            if(Interlocked.CompareExchange(ref installing,1,0)!=0)return;
            var cancellation=new CancellationTokenSource();
            lock(gate){downloadCancel=cancellation;downloadCommitted=false;}
            form.VerifyingLocalZip();
            ThreadPool.QueueUserWorkItem(delegate{
                string finishedMessage=null;bool shouldFinish=false;
                try{
                    cancellation.Token.ThrowIfCancellationRequested();
                    bool stable=installer.IsStable(cancellation.Token);
                    bool portableInstall=!stable;
                    if(portableInstall&&!installer.CanInstallPortable){
                        throw new InvalidOperationException(Localization.T("tray.pin_install.unavailable","当前便携目录缺少安装脚本或程序文件不完整，无法执行固定安装。"));
                    }
                    string requestedTarget=!String.IsNullOrWhiteSpace(form.SelectedInstallDirectory)
                        ?form.SelectedInstallDirectory
                        :(portableInstall?installer.DefaultPortableInstallTarget():installer.InstallDirectory);
                    string targetDirectory,targetErr;
                    if(!TryValidateInstallDirectory(requestedTarget,out targetDirectory,out targetErr,portableInstall))throw new InvalidDataException(targetErr);
                    var download=new UpdateDownload(http,installer,AppRuntime.Version,targetDirectory,Path.Combine(data,"updates")) {
                        AllowBeta=true,
                        AllowPortableInstall=portableInstall
                    };
                    download.InstallLocalZip(zipPath,cancellation.Token,null,delegate{
                        if(disposed||dispatch==null||dispatch.IsDisposed||!dispatch.IsHandleCreated)throw new OperationCanceledException();
                        try{
                            dispatch.Invoke((MethodInvoker)delegate{
                                lock(gate){
                                    cancellation.Token.ThrowIfCancellationRequested();
                                    if(disposed||form.IsDisposed)throw new OperationCanceledException();
                                    downloadCommitted=true;
                                    form.HandoffLocalZip();
                                }
                                try{DeviceSettings.FlushLoadedConfiguration();}catch(Exception){SafeDiagnostic.Transition("updates","pre_local_zip_settings_flush_failed");}
                            });
                        }catch(ObjectDisposedException){throw new OperationCanceledException();}
                        catch(InvalidOperationException){if(disposed||dispatch.IsDisposed||!dispatch.IsHandleCreated)throw new OperationCanceledException();throw;}
                    });
                    installer.RequestExit();
                }catch(OperationCanceledException){
                    finishedMessage="已取消更新。";
                    shouldFinish=true;
                }catch(Exception error){
                    if(cancellation.IsCancellationRequested){
                        finishedMessage="已取消更新。";
                        shouldFinish=true;
                        return;
                    }
                    SafeDiagnostic.Transition("updates","local_zip_install_failed:"+error.GetType().Name);
                    string msg=error.Message??"";
                    if(msg.StartsWith("Local update downgrade refused:",StringComparison.OrdinalIgnoreCase)){
                        string detail=msg.Substring("Local update downgrade refused:".Length).Trim();
                        string[] parts=detail.Split(new[]{"<="},StringSplitOptions.None);
                        string pickedVer=parts.Length>0?parts[0].Trim():"?";
                        finishedMessage=Localization.Format("update.local_zip.err_downgrade","所选安装包版本（{0}）不高于当前版本（{1}），无需升级。",pickedVer,AppRuntime.Version);
                    }else if(msg.IndexOf("signature",StringComparison.OrdinalIgnoreCase)>=0){
                        finishedMessage=Localization.T("update.local_zip.err_sig","安装包安全检查未通过：请确认压缩包来自官方渠道，并保留同目录签名文件（SHA256SUMS.txt + .sig 或 package-manifest.json.sig）。");
                    }else{
                        finishedMessage=Localization.Format("update.local_zip.err_generic","本地安装包校验失败：{0}",SafeDiagnostic.Clean(msg));
                    }
                    shouldFinish=true;
                }finally{
                    lock(gate){if(downloadCancel==cancellation)downloadCancel=null;}
                    cancellation.Dispose();
                    Interlocked.Exchange(ref installing,0);
                    if(shouldFinish){
                        string msg=finishedMessage;
                        Post(delegate{if(!form.IsDisposed)form.Finished(msg,true,false);});
                    }
                }
            });
        }
        void BeginInstall(UpdateRelease release,UpdateDialog form,bool portableInstall=false){
            BeginInstallWithToken(release,form,portableInstall,null);
        }
        void BeginInstallWithToken(UpdateRelease release,UpdateDialog form,bool portableInstall,string supporterToken){
            if(Interlocked.CompareExchange(ref installing,1,0)!=0)return;
            string requestedTarget=String.IsNullOrWhiteSpace(form.SelectedInstallDirectory)?(portableInstall?installer.DefaultPortableInstallTarget():installer.InstallDirectory):form.SelectedInstallDirectory;
            var cancellation=new CancellationTokenSource();lock(gate){downloadCancel=cancellation;downloadCommitted=false;}form.Downloading();
            ThreadPool.QueueUserWorkItem(delegate{
                string finishedMessage=null;bool finishedOfferMirrors=false;bool shouldFinish=false;bool hasPartial=false;
                try{
                    cancellation.Token.ThrowIfCancellationRequested();DateTime checkTime=DateTime.UtcNow;var wait=checker.Backoff(UpdateBackoffScope.Asset,checkTime);if(wait.Waiting(checkTime)){finishedMessage=DownloadWait(wait,DateTime.UtcNow)+" 也可点击「网盘下载」获取。";finishedOfferMirrors=true;shouldFinish=true;return;}
                    string targetDirectory,targetErr;
                    if(!TryValidateInstallDirectory(requestedTarget,out targetDirectory,out targetErr,portableInstall))throw new InvalidDataException(targetErr);
                    var download=new UpdateDownload(http,installer,AppRuntime.Version,targetDirectory,Path.Combine(data,"updates")) {AllowBeta=IncludeBetaPreference(),AllowPortableInstall=portableInstall,SupporterToken=release.SponsorDirectAvailable?supporterToken:null,GhProxies=release.GhProxies!=null&&release.GhProxies.Length>0?release.GhProxies:checker.ActiveGhProxies};
                    download.StatusNotice=delegate(string notice){Post(delegate{if(!form.IsDisposed)form.StatusNotice(notice);});};
                    long lastProgress=0;
                    download.TelemetryProgress=delegate(UpdateTransferTelemetry tel){long now=Stopwatch.GetTimestamp();if(now-lastProgress<Stopwatch.Frequency*15/100&&(tel.Total<=0||tel.Bytes<tel.Total))return;lastProgress=now;Post(delegate{if(!form.IsDisposed)form.Progress(tel.Bytes,tel.Total,tel.BytesPerSecond,tel.ActiveStreams);});};
                    download.Install(release,cancellation.Token,null,delegate{
                        if(disposed||dispatch==null||dispatch.IsDisposed||!dispatch.IsHandleCreated)throw new OperationCanceledException();
                        // Finish cancellation on the UI thread before starting the auxiliary process.
                        try{
                            dispatch.Invoke((MethodInvoker)delegate{lock(gate){cancellation.Token.ThrowIfCancellationRequested();if(disposed||form.IsDisposed)throw new OperationCanceledException();downloadCommitted=true;form.Handoff();}try{DeviceSettings.FlushLoadedConfiguration();}catch(Exception){SafeDiagnostic.Transition("updates","pre_update_settings_flush_failed");}});
                        }catch(ObjectDisposedException){throw new OperationCanceledException();}
                        catch(InvalidOperationException){if(disposed||dispatch.IsDisposed||!dispatch.IsHandleCreated)throw new OperationCanceledException();throw;}
                    });
                    checker.Complete(UpdateBackoffScope.Asset);
                    installer.RequestExit();
                }catch(OperationCanceledException){finishedMessage="已取消更新。";shouldFinish=true;}
                catch(Exception error){
                    if(cancellation.IsCancellationRequested){finishedMessage="已取消更新。";shouldFinish=true;return;}
                    hasPartial=UpdateDownload.HasPartialDownload(Path.Combine(data,"updates"),release.Version);
                    var rate=error as UpdateHttpFailure;string message;
                    if(rate!=null){
                        bool isEdgeTransient=rate.Status==500||rate.Status==502||rate.Status==504||(rate.Status>=520&&rate.Status<=524);
                        if(!isEdgeTransient&&!(release.SponsorDirectAvailable&&(rate.Status==401||rate.Status==403))){
                            try{checker.Defer(rate,DateTime.UtcNow,UpdateBackoffScope.Asset);}catch(Exception){SafeDiagnostic.Transition("updates","update_defer_failed");}
                        }
                        var assetWait=checker.Backoff(UpdateBackoffScope.Asset,DateTime.UtcNow);
                        message=release.SponsorDirectAvailable?SponsorDownloadFailure(rate,assetWait,DateTime.UtcNow):DownloadFailure(rate,assetWait,DateTime.UtcNow);
                    }else message=release.SponsorDirectAvailable?SponsorAttachmentFailure(error):AttachmentFailure(error);
                    bool offerMirrors=ShouldOfferCloudMirrorsForError(error);
                    SafeDiagnostic.Transition("updates","update_install_failed: "+(rate==null?error.Message:message));
                    string partialHint=hasPartial?" 已保留已下载分片，可点击「从断点继续重试」或切换「网盘下载」。":(offerMirrors?" 可点击「网盘下载」获取安装包。":"");
                    finishedMessage="更新未完成："+message+partialHint;
                    finishedOfferMirrors=offerMirrors;
                    shouldFinish=true;
                }finally{
                    lock(gate){if(downloadCancel==cancellation)downloadCancel=null;}
                    cancellation.Dispose();
                    Interlocked.Exchange(ref installing,0);
                    if(shouldFinish){
                        string msg=finishedMessage;bool mirrors=finishedOfferMirrors;bool partial=hasPartial;
                        Post(delegate{if(!form.IsDisposed)form.Finished(msg,mirrors,partial);});
                    }
                }
            });
        }
        public void Dispose(){disposed=true;timer.Dispose();lock(gate){if(checkCancel!=null)checkCancel.Cancel();if(downloadCancel!=null&&!downloadCommitted)downloadCancel.Cancel();}if(dialog!=null&&!dialog.IsDisposed)dialog.Shutdown();}
    }
}
