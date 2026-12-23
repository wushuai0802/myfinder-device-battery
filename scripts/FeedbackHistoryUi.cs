using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed class MyFeedbackDialog:ThemedDialog {
        readonly FeedbackReplies replies;readonly FeedbackReport report;readonly Action<string> open;readonly Func<string,bool> confirm;readonly Action<string> activateSupporter;readonly Action<string,string> activateSupporterLease;readonly Action<string,string,string,string,string,string> activateSupporterDetails;
        const string EmptyText="还没有在程序里提交过反馈。通过浏览器提交的反馈不会出现在这里。";
        readonly RecordList records;readonly TextBox comments=new TextBox();readonly Label status,emptyRecords,warning;readonly ThemedSection listCard;
        readonly ToolTip recordTip=new ToolTip();
        readonly ThemedButton refresh,web,supplement,delete,activateBadgeBtn;string detectedSupporterToken;bool canClaimVault,autoRefreshPending;readonly object pendingGate=new object();CancellationTokenSource pending;bool busy,loading;
        readonly object reloadGate=new object();bool watching,reloadRequested,reloadQueued;int reloadGeneration;
        internal MyFeedbackDialog(FeedbackReplies service,FeedbackReport snapshot,bool dark,Action<string> openLink=null,long selected=0,Func<string,bool> confirmation=null,Action<string> activateSupporterToken=null,Action<string,string> activateSupporterWithLease=null,Action<string,string,string,string,string,string> activateSupporterWithDetails=null,bool autoRefreshOnOpen=false):base(dark){
            if(service==null||service.Store==null)throw new ArgumentNullException("service");
            replies=service;report=snapshot;open=openLink??OpenSafeExternalUrl;activateSupporter=activateSupporterToken;activateSupporterLease=activateSupporterWithLease;activateSupporterDetails=activateSupporterWithDetails;autoRefreshPending=autoRefreshOnOpen;
            confirm=confirmation??delegate(string question){return ThemedMessage.Show(this,"删除本地记录",question,MessageBoxButtons.YesNo,MessageBoxDefaultButton.Button2)==DialogResult.Yes;};
            Text="我的反馈";ClientSize=new Size(600,580);ShowInTaskbar=false;FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;MinimizeBox=false;
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=7,Margin=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for(int i=0;i<7;i++)layout.RowStyles.Add(new RowStyle(i==4?SizeType.Percent:SizeType.AutoSize,i==4?100:0));
            var title=Caption("我的反馈",true);title.Name="FeedbackHistoryTitle";title.Dock=DockStyle.Fill;layout.Controls.Add(title,0,0);
            var notice=Caption("在程序里提交的反馈和维护者回复均在此查看，补充资料将直接送达维护者。",false,true);
            notice.Name="FeedbackHistoryNotice";notice.Dock=DockStyle.Fill;notice.Margin=new Padding(0,0,0,12);layout.Controls.Add(notice,0,1);
            warning=Caption(replies.Store.LoadWarning);warning.Name="FeedbackHistoryWarning";warning.Dock=DockStyle.Fill;
            warning.Margin=new Padding(0,0,0,12);warning.Visible=warning.Text.Length>0;layout.Controls.Add(warning,0,2);
            listCard=new ThemedSection(Theme) {Dock=DockStyle.Fill};records=new RecordList(Theme,recordTip);
            records.Name="FeedbackRecords";records.AccessibleName="我的反馈列表";records.Dock=DockStyle.Fill;records.IntegralHeight=false;records.HorizontalScrollbar=false;
            records.BackColor=Theme.Card;records.ForeColor=Theme.Foreground;records.BorderStyle=BorderStyle.None;records.DisplayMember="Text";
            DialogScrollbars.Track(records,Theme);
            records.SelectedIndexChanged+=delegate{if(!loading)SelectRecord();};listCard.Controls.Add(records);
            emptyRecords=Caption(EmptyText,false,true);emptyRecords.Name="FeedbackHistoryEmpty";emptyRecords.Dock=DockStyle.Fill;emptyRecords.TextAlign=ContentAlignment.MiddleLeft;
            listCard.Controls.Add(emptyRecords);layout.Controls.Add(listCard,0,3);
            comments.Name="FeedbackComments";comments.AccessibleName="反馈回复";comments.ReadOnly=true;comments.Multiline=true;comments.WordWrap=true;comments.ScrollBars=ScrollBars.Vertical;
            var commentCard=new ThemedTextBox(Theme,comments) {Dock=DockStyle.Fill};layout.Controls.Add(commentCard,0,4);
            status=Caption("",false,true);status.Name="FeedbackHistoryStatus";status.Dock=DockStyle.Fill;layout.Controls.Add(status,0,5);
            var buttons=new FlowLayoutPanel {WrapContents=true,FlowDirection=FlowDirection.RightToLeft,Margin=Padding.Empty};
            var close=Button("CloseFeedbackHistory","关闭",delegate{Close();});close.DialogResult=DialogResult.Cancel;
            refresh=Button("RefreshFeedbackReplies","刷新",RefreshReplies);web=Button("OpenFeedbackWeb","在网页查看",OpenWeb);web.Visible=false;web.Enabled=false;
            supplement=Button("SupplementFeedback","补充资料",Supplement,ThemedButtonKind.Primary);delete=Button("DeleteFeedbackRecord","删除本地记录",Delete,ThemedButtonKind.Text);
            activateBadgeBtn=Button("ActivateSupporterFromReply","一键激活支持者勋章",ActivateDetectedSupporterToken,ThemedButtonKind.Primary);
            activateBadgeBtn.Visible=false;activateBadgeBtn.Enabled=false;
            delete.Margin=new Padding(0,0,16,0);buttons.Controls.AddRange(new Control[]{close,refresh,web,activateBadgeBtn,supplement});
            var buttonBar=new HistoryButtonBar(delete,buttons) {Dock=DockStyle.Fill,Margin=Padding.Empty};layout.Controls.Add(buttonBar,0,6);Controls.Add(layout);CancelButton=close;
            ConfigureLayout(layout,buttonBar,delegate(int width){return title.GetPreferredSize(new Size(width,0)).Height+title.Margin.Vertical+notice.GetPreferredSize(new Size(width,0)).Height+notice.Margin.Vertical+(warning.Text.Length==0?0:warning.GetPreferredSize(new Size(width,0)).Height+warning.Margin.Vertical)+listCard.Height+listCard.Margin.Vertical+commentCard.Padding.Vertical+commentCard.Margin.Vertical+5*comments.Font.Height+status.GetPreferredSize(new Size(width,0)).Height+status.Margin.Vertical;});
            StartPosition=FormStartPosition.CenterParent;records.FontChanged+=delegate{SizeRecords();};records.ClientSizeChanged+=delegate{SizeRecords();};
            Shown+=delegate{if(autoRefreshPending){autoRefreshPending=false;TriggerAutoRefresh();}};
            FormClosing+=delegate{CancelPending();};FormClosed+=delegate{StopWatching();};
            lock(reloadGate)watching=true;
            replies.Store.Changed+=StoreChanged;
            try{Reload(selected);}catch{StopWatching();Dispose();throw;}
        }
        internal static bool IsSafeExternalUrl(string url,out Uri parsed){
            parsed=null;
            if(String.IsNullOrWhiteSpace(url))return false;
            Uri uri;
            if(!Uri.TryCreate(url,UriKind.Absolute,out uri))return false;
            if(uri.Scheme!=Uri.UriSchemeHttp&&uri.Scheme!=Uri.UriSchemeHttps)return false;
            parsed=uri;
            return true;
        }
        static void OpenSafeExternalUrl(string url){
            Uri uri;
            if(!IsSafeExternalUrl(url,out uri))return;
            using(var process=Process.Start(new ProcessStartInfo(uri.AbsoluteUri) {UseShellExecute=true})){}
        }
        void StoreChanged(object sender,EventArgs e){
            lock(reloadGate){if(!watching)return;reloadRequested=true;}
            QueueStoreReload();
        }
        void QueueStoreReload(){
            int generation;
            lock(reloadGate){
                if(!watching||!reloadRequested||reloadQueued||!IsHandleCreated)return;
                reloadQueued=true;generation=reloadGeneration;
            }
            try{BeginInvoke((MethodInvoker)delegate{
                lock(reloadGate){
                    if(!watching||generation!=reloadGeneration)return;
                    reloadQueued=false;if(!reloadRequested)return;reloadRequested=false;
                }
                if(!IsDisposed&&!Disposing)Reload();
            });}catch(InvalidOperationException){
                lock(reloadGate)if(generation==reloadGeneration)reloadQueued=false;
            }
        }
        protected override void OnHandleCreated(EventArgs e){
            base.OnHandleCreated(e);
            lock(reloadGate)if(watching)reloadRequested=true;
            QueueStoreReload();
        }
        protected override void OnHandleDestroyed(EventArgs e){
            lock(reloadGate){reloadGeneration++;reloadQueued=false;if(watching)reloadRequested=true;}
            base.OnHandleDestroyed(e);
        }
        void StopWatching(){
            lock(reloadGate){
                if(!watching)return;
                watching=false;reloadRequested=false;reloadQueued=false;reloadGeneration++;
            }
            replies.Store.Changed-=StoreChanged;
        }
        sealed class Entry {internal FeedbackRecord Record;public string Text {get{return Record.ListText;}}}
        // Measure the wrapping actions at their actual remaining width. An autosized
        // percent column instead measures them at its minimum width and leaves empty rows.
        sealed class HistoryButtonBar:Panel {
            readonly ThemedButton removal;readonly FlowLayoutPanel actions;bool arranging;
            internal HistoryButtonBar(ThemedButton removal,FlowLayoutPanel actions){this.removal=removal;this.actions=actions;Controls.Add(removal);Controls.Add(actions);AutoSize=true;AutoSizeMode=AutoSizeMode.GrowAndShrink;}
            public override Size GetPreferredSize(Size proposedSize){
                if(removal==null||actions==null)return base.GetPreferredSize(proposedSize);
                var left=removal.GetPreferredSize(Size.Empty);int gap=left.Width+removal.Margin.Horizontal;
                var right=actions.GetPreferredSize(new Size(Math.Max(1,(proposedSize.Width>0?proposedSize.Width:Width)-gap),0));
                return new Size(gap+right.Width,Math.Max(left.Height+removal.Margin.Vertical,right.Height));
            }
            protected override void OnLayout(LayoutEventArgs e){
                base.OnLayout(e);if(removal==null||actions==null||arranging)return;arranging=true;
                try{
                    var left=removal.GetPreferredSize(Size.Empty);int gap=left.Width+removal.Margin.Horizontal;
                    removal.Bounds=new Rectangle(removal.Margin.Left,removal.Margin.Top,left.Width,left.Height);
                    actions.Bounds=new Rectangle(gap,0,Math.Max(1,ClientSize.Width-gap),ClientSize.Height);
                }finally{arranging=false;}
            }
        }
        sealed class RecordList:ListBox {
            readonly DialogTheme theme;
            readonly ToolTip tip;
            int hoverIndex=-1;
            internal string ActiveHoverTooltip {get;private set;}
            internal RecordList(DialogTheme theme,ToolTip tip){this.theme=theme;this.tip=tip;DrawMode=DrawMode.OwnerDrawFixed;}
            int TextAvailableWidth(){return Math.Max(1,ClientSize.Width-(int)Math.Round(28*DialogDpi.Scale(this)));}
            protected override void OnDrawItem(DrawItemEventArgs e){
                using(var brush=new SolidBrush(theme.Card))e.Graphics.FillRectangle(brush,e.Bounds);
                if(e.Index<0||e.Index>=Items.Count)return;
                float scale=DialogDpi.Scale(this);bool selected=(e.State&DrawItemState.Selected)!=0;
                var row=new RectangleF(e.Bounds.X+2*scale,e.Bounds.Y+2*scale,Math.Max(1,e.Bounds.Width-4*scale),Math.Max(1,e.Bounds.Height-4*scale));
                var state=e.Graphics.Save();e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
                if(selected)CompactRenderer.Fill(e.Graphics,row,theme.HighContrast?theme.Selected:theme.Interaction(theme.Card,false),VisualDesign.SelectionRadius*scale);
                var entry=(Entry)Items[e.Index];
                if(entry.Record.Unread>0)using(var brush=new SolidBrush(theme.Accent))e.Graphics.FillEllipse(brush,e.Bounds.X+8*scale,e.Bounds.Y+(e.Bounds.Height-5*scale)/2,5*scale,5*scale);
                var text=new Rectangle(e.Bounds.X+(int)Math.Round(20*scale),e.Bounds.Y,Math.Max(1,e.Bounds.Width-(int)Math.Round(28*scale)),e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics,GetItemText(Items[e.Index]),Font,text,selected&&theme.HighContrast?theme.SelectedForeground:theme.Foreground,TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding);
                if(Focused&&ShowFocusCues&&(e.State&DrawItemState.Focus)!=0)CompactRenderer.FocusRing(e.Graphics,row,theme.Accent,VisualDesign.SelectionRadius*scale,scale);
                e.Graphics.Restore(state);
            }
            internal void UpdateHoverAt(Point location){
                int idx=IndexFromPoint(location);
                if(idx<0||idx>=Items.Count)idx=-1;
                Cursor=idx>=0?NativeCursors.Hand:Cursors.Default;
                if(idx==hoverIndex)return;
                hoverIndex=idx;
                string nextTip=null;
                if(idx>=0){
                    string full=GetItemText(Items[idx]);
                    int measured=TextRenderer.MeasureText(full,Font,Size.Empty,TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding).Width;
                    if(measured>TextAvailableWidth())nextTip=full;
                }
                ActiveHoverTooltip=nextTip;
                if(tip!=null&&!IsDisposed)tip.SetToolTip(this,nextTip);
            }
            internal void ClearHover(){
                bool had=hoverIndex!=-1||ActiveHoverTooltip!=null;
                hoverIndex=-1;
                ActiveHoverTooltip=null;
                Cursor=Cursors.Default;
                if(had&&tip!=null&&!IsDisposed)tip.SetToolTip(this,null);
            }
            void RefreshHoverFromCursor(){
                if(!IsHandleCreated||IsDisposed)return;
                var pt=PointToClient(Cursor.Position);
                if(ClientRectangle.Contains(pt))UpdateHoverAt(pt);
                else ClearHover();
            }
            protected override void OnMouseMove(MouseEventArgs e){UpdateHoverAt(e.Location);base.OnMouseMove(e);}
            protected override void OnMouseLeave(EventArgs e){ClearHover();base.OnMouseLeave(e);}
            protected override void OnSizeChanged(EventArgs e){ClearHover();base.OnSizeChanged(e);}
            protected override void OnFontChanged(EventArgs e){ClearHover();base.OnFontChanged(e);}
            protected override void WndProc(ref Message m){
                base.WndProc(ref m);
                if(m.Msg==0x0115||m.Msg==0x020A)RefreshHoverFromCursor();
            }
            protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
            protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
            protected override void OnChangeUICues(UICuesEventArgs e){base.OnChangeUICues(e);Invalidate();}
        }
        void SizeRecords(){
            records.ItemHeight=(int)Math.Ceiling(records.Font.Height*1.8);
            records.HorizontalExtent=0;
            int height=Math.Max(2,Math.Min(6,records.Items.Count))*records.ItemHeight;
            if(records.Items.Count==0)height=Math.Max(height,emptyRecords.GetPreferredSize(new Size(Math.Max(1,records.ClientSize.Width),0)).Height);
            listCard.Height=height+listCard.Padding.Vertical;
        }
        ThemedButton Button(string name,string text,Action action,ThemedButtonKind kind=ThemedButtonKind.Secondary){var button=new ThemedButton(Theme,kind) {Name=name,Text=text,AutoSize=true};button.Click+=delegate{action();};return button;}
        FeedbackRecord Selected {get{var entry=records.SelectedItem as Entry;return entry==null?null:replies.Store.Find(entry.Record.Number);}}
        internal void Reload(long selected=0){
            var current=Selected;if(selected==0&&current!=null)selected=current.Number;
            loading=true;records.ClearHover();records.BeginUpdate();
            try{
                records.Items.Clear();
                var saved=replies.Store.Snapshot().Records;saved.Sort(delegate(FeedbackRecord a,FeedbackRecord b){return b.CreatedAt.CompareTo(a.CreatedAt);});
                int index=-1;foreach(var record in saved)if(record.Number>0){if(record.Number==selected)index=records.Items.Count;records.Items.Add(new Entry {Record=record});}
                records.SelectedIndex=index>=0?index:records.Items.Count>0?0:-1;
            }finally{records.EndUpdate();loading=false;}
            emptyRecords.Visible=records.Items.Count==0;if(emptyRecords.Visible)emptyRecords.BringToFront();SizeRecords();SelectRecord();
        }
        void SelectRecord(){
            var record=Selected;comments.Text=record==null?EmptyText:FeedbackText.Comments(record);
            if(record!=null&&record.Unread>0)try{
                replies.Store.MarkRead(record.Number);var entry=records.SelectedItem as Entry;var saved=replies.Store.Find(record.Number);
                if(entry!=null&&saved!=null&&entry.Record.Number==record.Number)entry.Record=saved;
                records.Invalidate();
            }catch(Exception){status.Text="未能保存已读状态，请稍后重试。";}
            Buttons();
        }
        void Buttons(){
            var record=Selected;refresh.Enabled=!busy&&records.Items.Count>0;web.Enabled=false;web.Visible=false;delete.Enabled=!busy&&record!=null;supplement.Enabled=!busy&&record!=null&&record.MaySupplement;
            detectedSupporterToken=null;
            canClaimVault=false;
            if((activateSupporter!=null||activateSupporterLease!=null||activateSupporterDetails!=null)&&record!=null){
                string foundToken;SupporterBadgeInfo parsedBadge;
                if(SupporterBadgeVerifier.TryExtractValidToken(comments.Text,out foundToken,out parsedBadge)){
                    string curTok=DeviceSettings.Current.SupporterToken;
                    if(!String.Equals(curTok,foundToken,StringComparison.Ordinal)){
                        detectedSupporterToken=foundToken;
                    }
                } else if(record.ReplyKey!=null&&record.Number>0&&!String.IsNullOrEmpty(comments.Text)
                    &&(comments.Text.Contains("私密领取")||comments.Text.Contains("一键领取")||comments.Text.Contains("已核对你的赞赏记录")||comments.Text.Contains("感谢码已隐藏"))) {
                    canClaimVault=true;
                }
            }
            bool isUpgrade=FeedbackStore.IsSupporterUpgradeRecord(record);
            activateBadgeBtn.Text=canClaimVault?(isUpgrade?"一键领取并激活新档位":"一键领取并激活支持者勋章"):"一键激活支持者勋章";
            activateBadgeBtn.Visible=!String.IsNullOrEmpty(detectedSupporterToken)||canClaimVault;
            activateBadgeBtn.Enabled=!busy&&(!String.IsNullOrEmpty(detectedSupporterToken)||canClaimVault);
            if(canClaimVault&&!busy&&(String.IsNullOrEmpty(status.Text)||status.Text=="已刷新。"||status.Text=="正在获取最新处理进度…")){
                status.Text=isUpgrade?"升档已审核通过！点击右下角蓝色按钮即可一键启用新档位。":"已审核通过！点击右下角蓝色按钮即可一键领取激活。";
            }
        }
        internal void TriggerAutoRefresh(){
            if(IsDisposed||Disposing||busy||records.Items.Count==0)return;
            RefreshReplies("正在获取最新处理进度…");
        }
        void ActivateDetectedSupporterToken(){
            if((activateSupporter==null&&activateSupporterLease==null&&activateSupporterDetails==null)||busy)return;
            if(canClaimVault&&String.IsNullOrEmpty(detectedSupporterToken)) {
                var sel=Selected;
                if(sel==null||sel.Number<=0||String.IsNullOrEmpty(sel.ReplyKey))return;
                long issueNum=sel.Number;
                string rk=sel.ReplyKey;
                bool isUpgradeClaim=FeedbackStore.IsSupporterUpgradeRecord(sel);
                busy=true;
                Buttons();
                status.Text="正在凭本机凭证私密领取感谢码…";
                ThreadPool.QueueUserWorkItem(delegate {
                    var fetched=SupporterClaimVaultClient.FetchToken(issueNum,rk);
                    if(fetched==null||!fetched.Success||String.IsNullOrEmpty(fetched.Token)) {
                        PostUi(delegate {
                            busy=false;
                            status.Text=fetched!=null?fetched.Message:"私密领取失败，请稍后重试。";
                            Buttons();
                        });
                        return;
                    }
                    SupporterBadgeInfo parsedVault;string verifyErr;
                    if(!SupporterBadgeVerifier.TryVerify(fetched.Token,out parsedVault,out verifyErr)) {
                        PostUi(delegate {
                            busy=false;
                            status.Text=verifyErr??"领取到的感谢码校验未通过。";
                            Buttons();
                        });
                        return;
                    }
                    string cleanTok=SupporterBadgeVerifier.NormalizeTokenInput(fetched.Token);
                    if(!parsedVault.RequiresDeviceActivation) {
                        PostUi(delegate {
                            busy=false;
                            if(activateSupporterDetails!=null)activateSupporterDetails(cleanTok,null,fetched.Offline2faTag,fetched.Offline2faSecret,fetched.Offline2faGroupId,fetched.Offline2faGroupName);
                            else if(activateSupporterLease!=null)activateSupporterLease(cleanTok,null);
                            else activateSupporter(cleanTok);
                            status.Text=isUpgradeClaim?"新档位已激活！如需刷新 VIP 群头衔，去「支持项目 → VIP QQ 群」重新获取口令后在群里发 /同步名片。":"已私密领取并激活支持者勋章！";
                            Buttons();
                        });
                        return;
                    }
                    SupporterActivationResult actRes=SupporterActivationClient.Activate(cleanTok);
                    PostUi(delegate {
                        busy=false;
                        if(actRes!=null&&actRes.Success) {
                            string tag=SupporterOffline2fa.IsValidCredential(actRes.Offline2faTag,actRes.Offline2faSecret)?actRes.Offline2faTag:fetched.Offline2faTag;
                            string sec=SupporterOffline2fa.IsValidCredential(actRes.Offline2faTag,actRes.Offline2faSecret)?actRes.Offline2faSecret:fetched.Offline2faSecret;
                            string gid=!String.IsNullOrEmpty(actRes.Offline2faGroupId)?actRes.Offline2faGroupId:fetched.Offline2faGroupId;
                            string gname=!String.IsNullOrEmpty(actRes.Offline2faGroupName)?actRes.Offline2faGroupName:fetched.Offline2faGroupName;
                            if(activateSupporterDetails!=null)activateSupporterDetails(cleanTok,actRes.Lease,tag,sec,gid,gname);
                            else if(activateSupporterLease!=null)activateSupporterLease(cleanTok,actRes.Lease);
                            else activateSupporter(cleanTok);
                            status.Text=isUpgradeClaim?"新档位已激活！如需刷新 VIP 群头衔，去「支持项目 → VIP QQ 群」重新获取口令后在群里发 /同步名片。":actRes.Message;
                        } else {
                            if(actRes!=null&&actRes.ErrorCode=="revoked") {
                                var cur=DeviceSettings.Current;
                                if(cur!=null&&String.Equals(SupporterBadgeVerifier.NormalizeTokenInput(cur.SupporterToken),cleanTok,StringComparison.Ordinal)) {
                                    var next=cur.Clone();
                                    ControlCenterForm.ClearOffline2fa(next);
                                    try { DeviceSettings.SaveConfiguration(next); } catch(Exception ex) { SafeDiagnostic.Transition("feedback_history","clear_2fa:"+ex.GetType().Name); }
                                }
                            }
                            status.Text=actRes!=null?actRes.Message:"激活失败，请稍后重试。";
                        }
                        Buttons();
                    });
                });
                return;
            }
            string tok=detectedSupporterToken;
            if(String.IsNullOrEmpty(tok))return;
            SupporterBadgeInfo parsed;string err;
            if(!SupporterBadgeVerifier.TryVerify(tok,out parsed,out err)){
                status.Text=err??"感谢码校验未通过。";
                return;
            }
            if(!parsed.RequiresDeviceActivation){
                if(activateSupporterDetails!=null)activateSupporterDetails(tok,null,null,null,null,null);
                else if(activateSupporterLease!=null)activateSupporterLease(tok,null);
                else activateSupporter(tok);
                status.Text="已成功激活支持者勋章！";
                Buttons();
                return;
            }
            busy=true;
            Buttons();
            status.Text="正在联网绑定本机设备名额…";
            ThreadPool.QueueUserWorkItem(delegate{
                SupporterActivationResult res=SupporterActivationClient.Activate(tok);
                PostUi(delegate{
                    busy=false;
                    if(res!=null&&res.Success){
                        if(activateSupporterDetails!=null)activateSupporterDetails(tok,res.Lease,res.Offline2faTag,res.Offline2faSecret,res.Offline2faGroupId,res.Offline2faGroupName);
                        else if(activateSupporterLease!=null)activateSupporterLease(tok,res.Lease);
                        else activateSupporter(tok);
                        status.Text=res.Message;
                    }else{
                        if(res!=null&&res.ErrorCode=="revoked") {
                            var cur=DeviceSettings.Current;
                            if(cur!=null&&String.Equals(SupporterBadgeVerifier.NormalizeTokenInput(cur.SupporterToken),tok,StringComparison.Ordinal)) {
                                var next=cur.Clone();
                                ControlCenterForm.ClearOffline2fa(next);
                                try { DeviceSettings.SaveConfiguration(next); } catch(Exception ex) { SafeDiagnostic.Transition("feedback_history","clear_2fa:"+ex.GetType().Name); }
                            }
                        }
                        status.Text=res!=null?res.Message:"激活失败，请稍后重试。";
                    }
                    Buttons();
                });
            });
        }
        void OpenWeb(){return;}
        void Delete(){var record=Selected;if(record==null||busy||!confirm("仅删除此电脑上的反馈记录和补充凭证，不会撤销已提交给维护者的记录。确定删除吗？"))return;
            try{replies.Store.Delete(record.Number);status.Text="本地记录已删除。";Reload();}catch(Exception){status.Text="无法删除本地记录，请稍后重试。";}
        }
        void Supplement(){var record=Selected;if(record==null||!record.MaySupplement||busy)return;using(var dialog=new FeedbackSupplementDialog(replies,record.Number,report,Theme.Dark))dialog.ShowDialog(this);Reload(record.Number);}
        void PostUi(Action action){
            if(IsDisposed||Disposing||!IsHandleCreated)return;
            try{BeginInvoke((MethodInvoker)delegate{if(!IsDisposed&&!Disposing)action();});}
            catch(InvalidOperationException ex){SafeDiagnostic.Transition("feedback_ui","poll_invoke:"+ex.GetType().Name);}
        }
        void RefreshReplies(){
            RefreshReplies("正在检查回复…");
        }
        void RefreshReplies(string pendingText){
            if(busy)return;busy=true;Buttons();status.Text=pendingText;
            CancellationTokenSource cancellation=null;bool queued=false;
            try{
                cancellation=new CancellationTokenSource();
                lock(pendingGate)pending=cancellation;
                var token=cancellation.Token;
                ThreadPool.QueueUserWorkItem(delegate{
                    try{
                        var result=replies.Poll(false,null,token);
                        if(!token.IsCancellationRequested){
                            string msg=result!=null?result.Message:"检查回复失败，请稍后重试。";
                            PostUi(delegate{busy=false;if(!token.IsCancellationRequested){status.Text=msg;Reload();}else Buttons();});
                        }else{
                            PostUi(delegate{busy=false;Buttons();});
                        }
                    }catch(OperationCanceledException){
                        SafeDiagnostic.Transition("feedback_ui","poll_canceled");
                        PostUi(delegate{busy=false;Buttons();});
                    }catch(Exception ex){
                        SafeDiagnostic.Transition("feedback_ui","poll_failed:"+ex.GetType().Name);
                        PostUi(delegate{busy=false;if(!token.IsCancellationRequested)status.Text="检查回复失败，请稍后重试。";Buttons();});
                    }finally{
                        lock(pendingGate){if(pending==cancellation)pending=null;}
                        cancellation.Dispose();
                    }
                });
                queued=true;
            }finally{
                if(!queued){
                    if(cancellation!=null){lock(pendingGate){if(pending==cancellation)pending=null;}cancellation.Dispose();}
                    busy=false;
                    if(!IsDisposed&&!Disposing)Buttons();
                }
            }
        }
        void CancelPending(){
            CancellationTokenSource current;
            lock(pendingGate)current=pending;
            if(current!=null)try{current.Cancel();}catch(ObjectDisposedException){SafeDiagnostic.Transition("feedback_ui","cancel_disposed");}
        }
        protected override void Dispose(bool disposing){if(disposing){StopWatching();CancelPending();}base.Dispose(disposing);if(disposing)recordTip.Dispose();}
    }
    internal sealed class FeedbackSupplementDialog:ThemedDialog {
        readonly FeedbackReplies replies;readonly long number;readonly FeedbackReport report;
        readonly Func<int,IList<string>,string> adaptationCollector;
        readonly TextBox description=new TextBox();readonly CheckBox diagnostics,adaptationEvidence;readonly LinkLabel preview,previewAdaptation;readonly Label remaining,status;readonly ThemedButton submit;
        readonly FeedbackImageStrip imageStrip;
        readonly object pendingGate=new object();
        CancellationTokenSource pending;bool busy,success,adaptationCollected;
        string cachedAdaptationJson;
        internal FeedbackSupplementDialog(FeedbackReplies service,long issue,FeedbackReport snapshot,bool dark,Func<int,IList<string>,string> collectAdaptationEvidence=null):base(dark){
            if(service==null||service.Store==null)throw new ArgumentNullException("service");
            replies=service;number=issue;report=snapshot;adaptationCollector=collectAdaptationEvidence??AdaptationEvidence.CollectCompactForReport;
            Text="补充资料 · #"+number;ClientSize=new Size(540,520);ShowInTaskbar=false;AllowDrop=true;
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=6,Margin=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for(int i=0;i<6;i++)layout.RowStyles.Add(new RowStyle(i==0?SizeType.Percent:SizeType.AutoSize,i==0?100:0));
            var content=new ThemedSection(Theme) {Dock=DockStyle.Fill};var contentLayout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Margin=Padding.Empty};contentLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            contentLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));contentLayout.RowStyles.Add(new RowStyle(SizeType.Percent,100));contentLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            contentLayout.Controls.Add(Caption("描述（必填，5–2000 字）",false,false,true),0,0);
            description.Name="SupplementDescription";description.AccessibleName="补充描述";description.Multiline=true;description.AcceptsReturn=true;description.TextChanged+=delegate{ValidateInput();};
            var textCard=new ThemedTextBox(Theme,description) {Dock=DockStyle.Fill};contentLayout.Controls.Add(textCard,0,1);
            remaining=Caption("",false,true);remaining.Name="SupplementRemaining";contentLayout.Controls.Add(remaining,0,2);content.Controls.Add(contentLayout);layout.Controls.Add(content,0,0);
            var diagnosticCard=new ThemedSection(Theme) {Name="SupplementDiagnosticsCard",Dock=DockStyle.Fill,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink};
            var diagnosticRows=new TableLayoutPanel {Dock=DockStyle.Top,AutoSize=true,ColumnCount=1,RowCount=2,Margin=Padding.Empty};
            diagnosticRows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            diagnosticRows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            diagnosticRows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var row=new FlowLayoutPanel {Dock=DockStyle.Top,AutoSize=true,WrapContents=true,Margin=Padding.Empty};
            diagnostics=new ThemedSwitch(Theme) {Name="IncludeDiagnostics",Text="附带诊断信息（推荐）",Checked=true,Margin=new Padding(0,0,12,0)};
            preview=new ThemedLinkLabel {Name="ViewDiagnostics",Text="查看内容",AutoSize=true,LinkColor=Theme.Accent,BackColor=Theme.Card,Margin=new Padding(0,4,0,3)};
            preview.LinkClicked+=delegate{var record=replies.Store.Find(number);string text=record!=null&&record.Pending!=null?record.Pending.Diagnostics??"未附带诊断信息。":(report!=null?(report.FullText??""):"未附带诊断信息。");using(var dialog=FeedbackForm.CreateDiagnosticsDialog(Theme.Dark,text))dialog.ShowDialog(this);};
            row.Controls.AddRange(new Control[]{diagnostics,preview});
            var initialRecord=replies.Store.Find(number);
            var adaptRow=new FlowLayoutPanel {Dock=DockStyle.Top,AutoSize=true,WrapContents=true,Margin=new Padding(0,4,0,0)};
            adaptationEvidence=new ThemedSwitch(Theme) {Name="IncludeAdaptationEvidence",Text="附带外设适配资料（已脱敏，不含序列号）",Checked=diagnostics.Checked,Margin=new Padding(0,0,12,0)};
            diagnostics.CheckedChanged+=delegate{if(!diagnostics.Checked&&adaptationEvidence.Checked)adaptationEvidence.Checked=false;};
            previewAdaptation=new ThemedLinkLabel {Name="ViewAdaptationEvidence",Text="查看/重检",AutoSize=true,LinkColor=Theme.Accent,BackColor=Theme.Card,Margin=new Padding(0,4,0,3)};
            previewAdaptation.LinkClicked+=delegate{ShowAdaptationEvidence();};
            adaptRow.Controls.AddRange(new Control[]{adaptationEvidence,previewAdaptation});
            diagnosticRows.Controls.Add(row,0,0);diagnosticRows.Controls.Add(adaptRow,0,1);
            diagnosticCard.Controls.Add(diagnosticRows);layout.Controls.Add(diagnosticCard,0,1);
            imageStrip=new FeedbackImageStrip(Theme) {Font=remaining.Font};
            var imagesCard=new SupplementImageSection(Theme,imageStrip) {Name="SupplementImagesCard",Dock=DockStyle.Fill};
            layout.Controls.Add(imagesCard,0,2);
            imageStrip.ImagesChanged+=delegate{PerformLayout();};
            imageStrip.StatusMessage+=delegate(string message){if(!busy)status.Text=message;};
            DragEnter+=delegate(object s,DragEventArgs e){
                if(imageStrip.Enabled&&e.Data!=null&&e.Data.GetDataPresent(DataFormats.FileDrop))e.Effect=DragDropEffects.Copy;
                else e.Effect=DragDropEffects.None;
            };
            DragDrop+=delegate(object s,DragEventArgs e){
                if(!imageStrip.Enabled||e.Data==null||!e.Data.GetDataPresent(DataFormats.FileDrop))return;
                var files=e.Data.GetData(DataFormats.FileDrop) as string[];
                string err;
                imageStrip.TryAddFiles(files,out err);
            };
            var warning=Caption("补充内容将发送给维护者用于排查，请勿填写密码、账号等个人信息。",false,true);warning.Name="SupplementNotice";warning.Dock=DockStyle.Fill;layout.Controls.Add(warning,0,3);
            status=Caption("",false,true);status.Name="SupplementStatus";status.Dock=DockStyle.Fill;layout.Controls.Add(status,0,4);
            var buttons=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true,WrapContents=true,FlowDirection=FlowDirection.RightToLeft,Margin=Padding.Empty};
            submit=new ThemedButton(Theme,ThemedButtonKind.Primary) {Name="SubmitSupplement",Text="提交",AutoSize=true};submit.Click+=delegate{Submit();};
            var cancel=new ThemedButton(Theme) {Text="关闭",AutoSize=true,DialogResult=DialogResult.Cancel};buttons.Controls.AddRange(new Control[]{submit,cancel});layout.Controls.Add(buttons,0,5);Controls.Add(layout);AcceptButton=submit;CancelButton=cancel;
            ConfigureLayout(layout,buttons,delegate(int width){
                int textWidth=Math.Max(1,width-content.Padding.Horizontal);
                int minimum=content.Padding.Vertical;
                foreach(Control child in contentLayout.Controls){
                    minimum+=child.Margin.Vertical;
                    minimum+=child is ThemedTextBox?3*description.Font.Height+child.Padding.Vertical+4:child.GetPreferredSize(new Size(textWidth,0)).Height;
                }
                return minimum+content.Margin.Vertical
                    +diagnosticCard.GetPreferredSize(new Size(width,0)).Height+diagnosticCard.Margin.Vertical
                    +imagesCard.GetPreferredSize(new Size(width,0)).Height+imagesCard.Margin.Vertical
                    +warning.GetPreferredSize(new Size(width,0)).Height+warning.Margin.Vertical
                    +status.GetPreferredSize(new Size(width,0)).Height+status.Margin.Vertical+20;
            });
            FormClosing+=delegate{CancelPending();};RestorePending();
        }
        protected override bool ProcessCmdKey(ref Message msg,Keys keyData){
            if(keyData==(Keys.Control|Keys.V)&&imageStrip.Enabled){
                if(FeedbackClipboardHelper.TryPasteInto(imageStrip))return true;
            }
            return base.ProcessCmdKey(ref msg,keyData);
        }
        sealed class SupplementImageSection:ThemedSection {
            readonly FeedbackImageStrip strip;
            internal SupplementImageSection(DialogTheme theme,FeedbackImageStrip strip):base(theme){
                this.strip=strip;strip.Dock=DockStyle.Fill;Controls.Add(strip);AutoSizeMode=AutoSizeMode.GrowAndShrink;AutoSize=true;
            }
            public override Size GetPreferredSize(Size proposedSize){
                if(strip==null)return base.GetPreferredSize(proposedSize);
                int width=proposedSize.Width>0?proposedSize.Width:Width;
                int innerWidth=Math.Max(1,width-Padding.Horizontal);
                return new Size(width,strip.GetPreferredSize(new Size(innerWidth,0)).Height+Padding.Vertical);
            }
        }
        void RestorePending(){
            var record=replies.Store.Find(number);
            if(record!=null&&record.Pending!=null){
                description.Text=record.Pending.Description;
                diagnostics.Checked=record.Pending.Diagnostics!=null;
                adaptationEvidence.Checked=record.Pending.Diagnostics!=null&&record.Pending.Diagnostics.IndexOf(AdaptationEvidence.SectionHeader,StringComparison.Ordinal)>=0;
                status.Text="有待确认的补充，重试将使用原内容。";
            }
            ValidateInput();
        }
        void ShowAdaptationEvidence(){
            var record=replies.Store.Find(number);
            string text;
            if(record!=null&&record.Pending!=null){
                text=record.Pending.Diagnostics??"未附带外设接口适配资料。";
            }else{
                string reportText=report!=null?report.FullText:null;
                IList<string> unadapted=report!=null?report.UnadaptedVidPids:null;
                int budget=AdaptationEvidence.ComputeEmbeddedBudget(diagnostics.Checked?reportText:null);
                string raw=budget>=AdaptationEvidence.MinEmbeddedChars?adaptationCollector(budget,unadapted):null;
                cachedAdaptationJson=budget>=AdaptationEvidence.MinEmbeddedChars?AdaptationEvidence.BoundCompactJson(raw,budget):null;
                adaptationCollected=true;
                text=String.IsNullOrEmpty(cachedAdaptationJson)?AdaptationEvidence.UnavailableNote:AdaptationEvidence.SectionHeader+"\r\n"+cachedAdaptationJson;
            }
            using(var dialog=FeedbackForm.CreateDiagnosticsDialog(Theme.Dark,text,"外设接口适配资料（已脱敏）"))dialog.ShowDialog(this);
        }
        void ValidateInput(){
            if(submit==null||remaining==null)return;int length=description.Text.Trim().Length;
            remaining.Text=length<5?"还需输入 "+(5-length)+" 字；还可输入 "+(2000-length)+" 字":length>2000?"已超出 "+(length-2000)+" 字（最多 2000 字）":"还可输入 "+(2000-length)+" 字";
            var record=replies.Store.Find(number);bool saved=record!=null&&record.Pending!=null;
            description.ReadOnly=busy||saved||success;diagnostics.Enabled=!busy&&!saved&&!success;preview.Enabled=!busy;
            adaptationEvidence.Enabled=!busy&&!saved&&!success;previewAdaptation.Enabled=!busy;
            if(imageStrip!=null)imageStrip.Enabled=!busy&&!saved&&!success;
            submit.Text=success?"关闭":saved?"重试确认":"提交";submit.Enabled=!busy&&(success||record!=null&&record.MaySupplement&&(saved||FeedbackInput.Valid(record.Category,description.Text)));
        }
        void PostUi(Action action){
            if(IsDisposed||Disposing||!IsHandleCreated)return;
            try{BeginInvoke((MethodInvoker)delegate{if(!IsDisposed&&!Disposing)action();});}
            catch(InvalidOperationException ex){SafeDiagnostic.Transition("feedback_ui","supplement_invoke:"+ex.GetType().Name);}
        }
        internal static void DisposeAttachments(IList<FeedbackImageAttachment> attachments){
            if(attachments==null)return;
            for(int i=0;i<attachments.Count;i++){
                var item=attachments[i];
                if(item==null)continue;
                try{item.Dispose();}
                catch(Exception ex){SafeDiagnostic.Transition("feedback_ui","supplement_image_dispose:"+ex.GetType().Name);}
            }
        }
        void Submit(){
            if(success){Close();return;}if(busy||!submit.Enabled)return;
            string text=description.Text;
            bool includeBase=diagnostics.Checked,includeAdapt=adaptationEvidence.Checked;
            string preCollectedAdapt=includeAdapt&&adaptationCollected?cachedAdaptationJson:null;
            bool needsCollectAdapt=includeAdapt&&!adaptationCollected;
            string reportText=report!=null?report.FullText:null;
            IList<string> unadapted=report!=null?report.UnadaptedVidPids:null;
            IList<FeedbackImageAttachment> attachedImages=null;
            CancellationTokenSource cancellation=null;bool queued=false;
            try{
                attachedImages=imageStrip.CloneAttachments();
                busy=true;ValidateInput();status.Text=attachedImages.Count>0?"正在上传图片并提交…":"正在提交…";
                cancellation=new CancellationTokenSource();
                lock(pendingGate)pending=cancellation;
                var token=cancellation.Token;
                var imagesForWorker=attachedImages;
                ThreadPool.QueueUserWorkItem(delegate{
                try{
                    string adaptJson=preCollectedAdapt;
                    if(needsCollectAdapt){
                        int budget=AdaptationEvidence.ComputeEmbeddedBudget(includeBase?reportText:null);
                        string raw=budget>=AdaptationEvidence.MinEmbeddedChars?adaptationCollector(budget,unadapted):null;
                        adaptJson=budget>=AdaptationEvidence.MinEmbeddedChars?AdaptationEvidence.BoundCompactJson(raw,budget):null;
                    }
                    string diagnosticText=AdaptationEvidence.CombineDiagnostics(reportText,includeBase,adaptJson,includeAdapt);
                    var result=replies.Supplement(number,text,diagnosticText,token,imagesForWorker);
                    if(!token.IsCancellationRequested){
                        bool succeeded=result!=null&&result.Kind==SupplementKind.Success;
                        string msg=result!=null?result.Message:"提交失败，请稍后重试。";
                        PostUi(delegate{busy=false;if(!token.IsCancellationRequested){if(needsCollectAdapt){cachedAdaptationJson=adaptJson;adaptationCollected=true;}success=succeeded;status.Text=msg;}ValidateInput();});
                    }else{
                        PostUi(delegate{busy=false;ValidateInput();});
                    }
                }catch(OperationCanceledException){
                    SafeDiagnostic.Transition("feedback_ui","supplement_canceled");
                    PostUi(delegate{busy=false;ValidateInput();});
                }catch(Exception ex){
                    SafeDiagnostic.Transition("feedback_ui","supplement_failed:"+ex.GetType().Name);
                    PostUi(delegate{busy=false;if(!token.IsCancellationRequested)status.Text="提交失败，请稍后重试。";ValidateInput();});
                }finally{
                    DisposeAttachments(imagesForWorker);
                    lock(pendingGate){if(pending==cancellation)pending=null;}
                    cancellation.Dispose();
                }
            });
            queued=true;
            }finally{
                if(!queued){
                    DisposeAttachments(attachedImages);
                    if(cancellation!=null){lock(pendingGate){if(pending==cancellation)pending=null;}cancellation.Dispose();}
                    busy=false;
                    if(!IsDisposed&&!Disposing)ValidateInput();
                }
            }
        }
        void CancelPending(){
            CancellationTokenSource current;
            lock(pendingGate)current=pending;
            if(current!=null)try{current.Cancel();}catch(ObjectDisposedException){SafeDiagnostic.Transition("feedback_ui","supplement_cancel_disposed");}
        }
        protected override void Dispose(bool disposing){if(disposing)CancelPending();base.Dispose(disposing);}
    }
    internal sealed class FeedbackReplyController:IDisposable {
        readonly FeedbackReplies replies;readonly Control dispatch;readonly Action<FeedbackBalloon> notify;
        readonly System.Threading.Timer timer;readonly object gate=new object();CancellationTokenSource pending;bool disposed;
        internal FeedbackReplyController(FeedbackReplies service,Control control,Action<FeedbackBalloon> balloon){
            if(service==null)throw new ArgumentNullException("service");
            if(control==null)throw new ArgumentNullException("control");
            if(balloon==null)throw new ArgumentNullException("balloon");
            replies=service;dispatch=control;notify=balloon;replies.BalloonReady+=OnBalloon;
            timer=new System.Threading.Timer(delegate{Check();},null,60000,60000);
        }
        void OnBalloon(FeedbackBalloon balloon){
            if(balloon==null)return;
            lock(gate){if(disposed)return;}
            if(dispatch.IsDisposed||!dispatch.IsHandleCreated)return;
            try{dispatch.BeginInvoke((MethodInvoker)delegate{
                bool active;lock(gate)active=!disposed;
                if(active)notify(balloon);
            });}catch(InvalidOperationException ex){SafeDiagnostic.Transition("feedback_ui","balloon_invoke:"+ex.GetType().Name);}
        }
        void Check(){
            CancellationTokenSource cancel=null;
            try{
                lock(gate){
                    var settings=DeviceSettings.Current;
                    if(disposed||pending!=null||settings==null||!settings.CheckFeedbackReplies||DeviceSettings.UsingDefaults)return;
                    cancel=new CancellationTokenSource();pending=cancel;
                }
                replies.Poll(true,null,cancel.Token);
            }catch(OperationCanceledException){SafeDiagnostic.Transition("feedback_ui","bg_poll_canceled");}
            catch(Exception ex){SafeDiagnostic.Transition("feedback_ui","bg_poll_failed:"+ex.GetType().Name);}
            finally{
                if(cancel!=null){
                    lock(gate){if(pending==cancel)pending=null;}
                    cancel.Dispose();
                }
            }
        }
        internal void ConfigurationChanged(){
            CancellationTokenSource toCancel=null;
            lock(gate){
                var settings=DeviceSettings.Current;
                if((settings==null||!settings.CheckFeedbackReplies||DeviceSettings.UsingDefaults)&&pending!=null)toCancel=pending;
            }
            if(toCancel!=null)try{toCancel.Cancel();}catch(ObjectDisposedException){SafeDiagnostic.Transition("feedback_ui","bg_cancel_disposed");}
        }
        public void Dispose(){
            CancellationTokenSource toCancel=null;
            lock(gate){
                if(disposed)return;
                disposed=true;
                toCancel=pending;
            }
            timer.Dispose();
            replies.BalloonReady-=OnBalloon;
            if(toCancel!=null)try{toCancel.Cancel();}catch(ObjectDisposedException){SafeDiagnostic.Transition("feedback_ui","bg_dispose_cancel_disposed");}
        }
    }
    internal enum TrayBalloonKind {LowBattery,Update,Feedback}
    internal sealed class TrayBalloonRoute {
        internal TrayBalloonKind Kind;internal long Number;
        internal void Set(TrayBalloonKind kind,long number=0){Kind=kind;Number=number;}
        internal void Click(Action update,Action lowBattery,Action<long> feedback){var kind=Kind;long number=Number;Set(TrayBalloonKind.LowBattery);if(kind==TrayBalloonKind.Update){if(update!=null)update();}else if(kind==TrayBalloonKind.Feedback){if(feedback!=null)feedback(number);}else{if(lowBattery!=null)lowBattery();}}
    }
}
