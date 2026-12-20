using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AtkBattery;

namespace AtkBatteryTray {
    internal sealed partial class ControlCenterForm : Form {
        // ==================== PAGE 1: DEVICES ====================
        Control BuildDevicesPage() {
            var pref = DeviceSettings.Current;
            bool urgentSort = pref.DeviceSortMode == "urgent";
            bool overviewMode = !String.Equals(pref.DevicesOverviewLayout, "list", StringComparison.OrdinalIgnoreCase);
            var refreshBtn = CreateActionButton(Localization.T("devices.refresh_btn", "刷新电量"), delegate {
                owner.RefreshBattery(true);
                ShowNotice(Localization.T("devices.refresh_notice", "正在刷新全部设备电量…"));
            }, false, false, "refresh");

            var root = CreatePageRoot(
                Localization.T("devices.title", "设备"),
                Localization.T("devices.subtitle", "查看外设电量、续航趋势与快捷设置"),
                refreshBtn);

            if (!pref.OnboardingDismissed) {
                var onboardingCard = BuildOnboardingBanner();
                root.Controls.Add(onboardingCard);
                root.Controls.SetChildIndex(onboardingCard, 0);
                var obSpacer = CreateSpacer(12);
                root.Controls.Add(obSpacer);
                root.Controls.SetChildIndex(obSpacer, 0);
            }

            var activeStepAside = VendorStepAsideHelper.Collect(owner.GenericHealth);
            if (activeStepAside.Count > 0) {
                var stepCard = CreateCard(new Padding(14, 12, 14, 12));
                stepCard.Name = "VendorStepAsideBanner";
                stepCard.Dock = DockStyle.Top;
                string apps = VendorStepAsideHelper.JoinAppNames(activeStepAside);
                var stepTitle = new Label {
                    Name = "VendorStepAsideTitle",
                    Text = Localization.Format("devices.step_aside.title", "已自动避让正在运行的官方驱动（{0}）", apps),
                    Font = boldFont,
                    ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : ThemePalette.LevelColor(35, dark),
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    AutoSize = true
                };
                var stepSub = new Label {
                    Name = "VendorStepAsideDesc",
                    Text = Localization.T("devices.step_aside.desc", "为避免与官方驱动同时读写 USB 接口引发冲突，相关设备暂不读取电量；完全退出官方驱动（含系统托盘）后点「刷新电量」即可自动恢复。"),
                    Font = subFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    Padding = Sp(0, 4, 0, 0)
                };
                var stepActions = new FlowLayoutPanel {
                    Name = "VendorStepAsideActions",
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    Padding = Sp(0, 8, 0, 0),
                    Margin = Padding.Empty
                };
                var stepRefreshBtn = CreateActionButton(Localization.T("devices.refresh_btn", "刷新电量"), delegate {
                    owner.RefreshBattery(false);
                    ShowNotice(Localization.T("devices.refresh_notice", "正在刷新全部设备电量…"));
                }, false, false, "refresh");
                stepRefreshBtn.Name = "VendorStepAsideRefreshButton";
                stepActions.Controls.Add(stepRefreshBtn);
                stepCard.Controls.Add(stepActions);
                stepCard.Controls.Add(stepSub);
                stepCard.Controls.Add(stepTitle);
                root.Controls.Add(stepCard);
                root.Controls.SetChildIndex(stepCard, 0);
                var saSpacer = CreateSpacer(12);
                root.Controls.Add(saSpacer);
                root.Controls.SetChildIndex(saSpacer, 0);
            }

            var items = BuildDeviceItems();
            if (items.Count == 0) {
                var emptyCard = CreateCard(new Padding(24));
                emptyCard.Dock = DockStyle.Top;
                emptyCard.Controls.Add(new Label {
                    Text = "当前尚未检测到外设。连接无线接收器、蓝牙或有线设备后，点右上角“刷新电量”即可显示。",
                    Font = bodyFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    AutoSize = true
                });
                var emptyActions = new FlowLayoutPanel {
                    Name = "EmptyDevicesActions",
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    WrapContents = true,
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    Padding = Sp(0, 12, 0, 0)
                };
                var emptyExportBtn = CreateActionButton("导出适配资料", delegate {
                    owner.ExportAdaptationEvidenceFromHost(this, delegate(string msg) {
                        if (!IsDisposed) ShowNotice(msg);
                    }, ChooseAdaptationExportPath, AdaptationExportRunner);
                });
                emptyExportBtn.Name = "EmptyDevicesExportButton";
                emptyExportBtn.Enabled = !owner.IsAdaptationExportBusy;
                var emptyCompatBtn = CreateActionButton("查看兼容设备清单", delegate {
                    OpenDiagnosticLinkSafely("https://github.com/wushuai0802/myfinder-device-battery/blob/main/docs/compatibility.md");
                });
                emptyCompatBtn.Name = "EmptyDevicesCompatButton";
                emptyActions.Controls.Add(emptyExportBtn);
                emptyActions.Controls.Add(emptyCompatBtn);
                emptyCard.Controls.Add(emptyActions);
                root.Controls.Add(emptyCard);
                root.Controls.SetChildIndex(emptyCard, 0);
                return root;
            }

            var liveLayoutForMerge = WirelessLayout.Build(owner, 0, 100000, false);
            var dupSuggestion = DeviceMergeHelper.FindDuplicateOnlinePair(liveLayoutForMerge.All, pref);
            if (dupSuggestion != null) {
                var mergeBanner = CreateCard(new Padding(14, 10, 14, 10));
                mergeBanner.Name = "DuplicateMergeHintBanner";
                mergeBanner.Dock = DockStyle.Top;
                var mbTitle = new Label {
                    Text = "检测到两个同名在线连接（" + dupSuggestion.PrimaryName + " / " + dupSuggestion.SecondaryName + "）",
                    Font = boldFont,
                    ForeColor = palette.Foreground,
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    AutoSize = true
                };
                var mbSub = new Label {
                    Text = "如果它们是同一台外设的 2.4G 与蓝牙双连接，可合并为一张卡片共用提醒与电量历史（随时可右键解除）。",
                    Font = subFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    Dock = DockStyle.Top,
                    AutoSize = true,
                    Padding = Sp(0, 3, 0, 6)
                };
                var mbActions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, BackColor = palette.Card, Margin = Padding.Empty };
                var doMergeBtn = CreateActionButton("合并为同一设备", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        DeviceMergeHelper.MergeDevices(p, dupSuggestion.PrimaryId, dupSuggestion.SecondaryId, dupSuggestion.PrimaryName, dupSuggestion.SecondaryName);
                    })) {
                        ShowNotice("已合并双连接为同一设备卡片");
                    }
                }, true);
                doMergeBtn.Name = "AcceptDuplicateMergeButton";
                var skipMergeBtn = CreateActionButton("暂不合并", delegate {
                    UpdatePreference(delegate(AudioBindings p) {
                        DeviceMergeHelper.DismissPrompt(p, dupSuggestion.PromptKey);
                    });
                });
                var muteMergeBtn = CreateActionButton("不再提示", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        p.SuggestDuplicateMerge = false;
                    })) {
                        ShowNotice("已关闭同名双连接合并提示");
                    }
                });
                mbActions.Controls.Add(doMergeBtn);
                mbActions.Controls.Add(skipMergeBtn);
                mbActions.Controls.Add(muteMergeBtn);
                mergeBanner.Controls.Add(mbActions);
                mergeBanner.Controls.Add(mbSub);
                mergeBanner.Controls.Add(mbTitle);
                root.Controls.Add(mergeBanner);
                root.Controls.SetChildIndex(mergeBanner, 0);
                var mbSpacer = CreateSpacer(10);
                root.Controls.Add(mbSpacer);
                root.Controls.SetChildIndex(mbSpacer, 0);
            }

            var supportedAll = items.FindAll(delegate(ControlCenterDeviceItem it) { return it.Capability == DeviceBatteryCapability.Supported; });
            if (urgentSort && supportedAll.Count > 1) supportedAll = SortDevicesByUrgency(supportedAll);
            var visibleSupported = supportedAll.FindAll(delegate(ControlCenterDeviceItem it) { return !it.Hidden; });
            var hiddenSupported = supportedAll.FindAll(delegate(ControlCenterDeviceItem it) { return it.Hidden; });
            var displaySupported = showHiddenDevices ? supportedAll : visibleSupported;
            var audioCards = items.FindAll(delegate(ControlCenterDeviceItem it) { return it.IsAudioOnly; });
            var noBat = items.FindAll(delegate(ControlCenterDeviceItem it) { return it.Capability == DeviceBatteryCapability.NoBatteryPlaceholder && !it.IsAudioOnly; });
            var visibleNoBat = noBat.FindAll(delegate(ControlCenterDeviceItem it) { return !it.HiddenFromNoBatteryList; });
            var hiddenNoBat = noBat.FindAll(delegate(ControlCenterDeviceItem it) { return it.HiddenFromNoBatteryList; });
            var displayNoBat = showHiddenNoBatteryDevices ? noBat : visibleNoBat;

            var primaryItems = new List<ControlCenterDeviceItem>(displaySupported.Count + audioCards.Count);
            primaryItems.AddRange(displaySupported);
            primaryItems.AddRange(audioCards);
            var visibleItems = new List<ControlCenterDeviceItem>(primaryItems.Count + displayNoBat.Count);
            visibleItems.AddRange(primaryItems);
            visibleItems.AddRange(displayNoBat);

            ControlCenterDeviceItem inspectedNoBattery = null;
            if (overviewMode) {
                if (primaryItems.Count > 0) {
                    if (String.IsNullOrEmpty(selectedDeviceKey) || !primaryItems.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == selectedDeviceKey; })) {
                        selectedDeviceKey = primaryItems[0].Key;
                        userSelectedNoBattery = false;
                    }
                } else {
                    selectedDeviceKey = null;
                }
                if (!String.IsNullOrEmpty(inspectedNoBatteryKey)) {
                    inspectedNoBattery = displayNoBat.Find(delegate(ControlCenterDeviceItem it) { return it.Key == inspectedNoBatteryKey; });
                    if (inspectedNoBattery == null) inspectedNoBatteryKey = null;
                }
            } else {
                if (visibleItems.Count > 0) {
                    bool selectedIsNoBat = !String.IsNullOrEmpty(selectedDeviceKey)
                        && displayNoBat.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == selectedDeviceKey; });
                    if (String.IsNullOrEmpty(selectedDeviceKey)
                        || !visibleItems.Exists(delegate(ControlCenterDeviceItem it) { return it.Key == selectedDeviceKey; })
                        || (selectedIsNoBat && primaryItems.Count > 0 && !userSelectedNoBattery)) {
                        selectedDeviceKey = primaryItems.Count > 0 ? primaryItems[0].Key : visibleItems[0].Key;
                        userSelectedNoBattery = false;
                    }
                } else {
                    selectedDeviceKey = null;
                    userSelectedNoBattery = false;
                }
            }
            var selected = !String.IsNullOrEmpty(selectedDeviceKey)
                ? (overviewMode ? primaryItems : visibleItems).Find(delegate(ControlCenterDeviceItem it) { return it.Key == selectedDeviceKey; })
                : null;

            // Dedicated toolbar row cleanly separated from the page header (zero overlap at any width or DPI)
            int chargingCount = 0, lowCount = 0, onlineCount = 0;
            foreach (var it in displaySupported) {
                if (it.Battery != null && it.Battery.Fresh) {
                    onlineCount++;
                    if (it.Battery.Charging) chargingCount++;
                    else if (ThemePalette.IsLow(it.Battery, pref.EffectiveWarningThreshold(it.Key))) lowCount++;
                }
            }
            var summaryParts = new List<string> { displaySupported.Count + " 台设备" };
            if (chargingCount > 0) summaryParts.Add(chargingCount + " 台充电中");
            if (lowCount > 0) summaryParts.Add(lowCount + " 台低电量");
            else if (onlineCount > 0 && onlineCount < displaySupported.Count) summaryParts.Add(onlineCount + " 台在线");
            if (hiddenSupported.Count > 0 && !showHiddenDevices) summaryParts.Add("已隐藏 " + hiddenSupported.Count + " 台");

            Action<ControlCenterDeviceItem> toggleOverviewHidden = delegate(ControlCenterDeviceItem toggled) {
                if (toggled == null) return;
                bool nextHidden = !toggled.Hidden;
                string prevSelected = selectedDeviceKey;
                if (nextHidden && selectedDeviceKey == toggled.Key && !showHiddenDevices) selectedDeviceKey = null;
                bool isSyntheticGhost = toggled.Hidden && toggled.Card != null && toggled.Card.Device == null
                    && !toggled.IsNativeMouse && !toggled.IsNativeHeadset && !toggled.IsAudioOnly;
                string prevGhostImg = (!nextHidden && isSyntheticGhost)
                    ? CustomDeviceCardImageStore.ResolveCardImagePath(DeviceSettings.Current, toggled.Key)
                    : null;
                if (UpdatePreference(delegate(AudioBindings p) {
                    DeviceSettings.SetDeviceHidden(p, toggled.Key, nextHidden);
                    if (!nextHidden && isSyntheticGhost) {
                        string ghostPartner = DeviceMergeHelper.PartnerId(p, toggled.Key);
                        p.SetDeviceCustomCardImage(toggled.Key, null);
                        if (!String.IsNullOrEmpty(ghostPartner)) p.SetDeviceCustomCardImage(ghostPartner, null);
                    }
                })) {
                    if (!String.IsNullOrEmpty(prevGhostImg)) {
                        CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(prevGhostImg, DeviceSettings.Current);
                    }
                    if (nextHidden) ShowNotice("已隐藏「" + toggled.Name + "」，可随时点击「显示已隐藏」恢复");
                    else if (isSyntheticGhost) ShowNotice("已取消隐藏并移除离线记录「" + toggled.Name + "」");
                    else ShowNotice("已恢复显示「" + toggled.Name + "」");
                } else {
                    selectedDeviceKey = prevSelected;
                    RebuildCurrentPage();
                }
            };

            var toolbar = new Panel {
                Name = "DevicesToolbar",
                Dock = DockStyle.Top,
                Height = S(42),
                BackColor = palette.WindowBackground,
                Padding = Sp(0, 0, 0, 10)
            };
            var viewSeg = CreateSegmentedChoices(new[] {
                Localization.T("devices.view.grid", "总览卡片"),
                Localization.T("devices.view.list", "分栏详情")
            }, overviewMode ? 0 : 1, delegate(int idx) {
                if (!UpdatePreference(delegate(AudioBindings p) { p.DevicesOverviewLayout = idx == 0 ? "grid" : "list"; })) {
                    RebuildCurrentPage();
                }
            });
            viewSeg.Name = "DeviceViewModeSegments";
            viewSeg.Location = new Point(0, S(1));

            var sortSeg = CreateSegmentedChoices(new[] {
                Localization.T("devices.sort.manual", "手动顺序"),
                Localization.T("devices.sort.urgent", "最紧急优先")
            }, urgentSort ? 1 : 0, delegate(int idx) {
                if (!UpdatePreference(delegate(AudioBindings p) { p.DeviceSortMode = idx == 1 ? "urgent" : "manual"; })) {
                    RebuildCurrentPage();
                }
            });
            sortSeg.Name = "DeviceSortModeSegments";
            sortSeg.Location = new Point(viewSeg.Right + S(10), S(1));

            Label toggleHiddenDevBtn = null;
            if (hiddenSupported.Count > 0) {
                toggleHiddenDevBtn = CreateHiddenNoBatteryActionLink(
                    "ToggleHiddenDevicesButton",
                    showHiddenDevices
                        ? Localization.Format("devices.hidden.hide", "收起已隐藏 ({0})", hiddenSupported.Count)
                        : Localization.Format("devices.hidden.show", "显示已隐藏 ({0})", hiddenSupported.Count),
                    palette.WindowBackground,
                    delegate {
                        showHiddenDevices = !showHiddenDevices;
                        RebuildCurrentPage();
                    });
                toolbar.Controls.Add(toggleHiddenDevBtn);
            }

            var summaryLbl = new Label {
                Name = "DevicesSummaryLabel",
                Text = String.Join(" · ", summaryParts.ToArray()),
                Font = subFont,
                ForeColor = lowCount > 0 ? ThemePalette.LevelColor(10, dark) : secondary,
                BackColor = palette.WindowBackground,
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleRight
            };
            toolbar.Controls.Add(viewSeg);
            toolbar.Controls.Add(sortSeg);
            toolbar.Controls.Add(summaryLbl);
            Action layoutToolbar = delegate {
                int cw = toolbar.ClientSize.Width;
                if (cw <= 0) return;
                sortSeg.Location = new Point(viewSeg.Right + S(10), S(1));
                int leftEnd = sortSeg.Right + S(12);
                int sumW = Math.Max(summaryLbl.Width, summaryLbl.GetPreferredSize(Size.Empty).Width);
                if (toggleHiddenDevBtn != null) {
                    int togW = Math.Max(toggleHiddenDevBtn.Width, toggleHiddenDevBtn.GetPreferredSize(Size.Empty).Width);
                    bool fitsBoth = cw - leftEnd >= togW + S(12) + sumW;
                    bool fitsBtn = cw - leftEnd >= togW;
                    toggleHiddenDevBtn.Visible = fitsBtn;
                    summaryLbl.Visible = fitsBoth;
                    if (fitsBoth) {
                        summaryLbl.Location = new Point(cw - sumW, S(7));
                        toggleHiddenDevBtn.Location = new Point(Math.Max(leftEnd, summaryLbl.Left - S(12) - togW), S(7));
                    } else if (fitsBtn) {
                        toggleHiddenDevBtn.Location = new Point(cw - togW, S(7));
                    }
                } else {
                    bool fitsRight = cw - leftEnd >= sumW;
                    summaryLbl.Visible = fitsRight;
                    if (fitsRight) summaryLbl.Location = new Point(cw - sumW, S(7));
                }
            };
            toolbar.Resize += delegate { layoutToolbar(); };
            root.Controls.Add(toolbar);
            root.Controls.SetChildIndex(toolbar, 0);
            layoutToolbar();

            if (overviewMode) {
                if (displaySupported.Count > 0) {
                    var overviewWrap = new FlowLayoutPanel {
                        Name = "DevicesOverviewGrid",
                        Dock = DockStyle.Top,
                        AutoSize = false,
                        FlowDirection = FlowDirection.LeftToRight,
                        WrapContents = true,
                        BackColor = palette.WindowBackground,
                        Padding = Sp(0, 2, 0, 8),
                        Margin = Padding.Empty
                    };
                    var cards = new List<ControlCenterOverviewCard>();
                    DateTime nowUtc = owner.ClockNow;
                    foreach (var it in displaySupported) {
                        var spark = owner.GetDeviceHistory(it.Key, 24);
                        string eta = owner.EstimatedRemainingText(it.Key, it.Battery, false);
                        string muteLbl = owner.DeviceMuteLabel(it.Key);
                        int devThresh = pref.EffectiveWarningThreshold(it.Key);
                        var cardCtrl = new ControlCenterOverviewCard(it, palette, dark, uiScale, devThresh, eta, muteLbl, spark, nowUtc,
                            delegate(ControlCenterDeviceItem clicked) {
                                selectedDeviceKey = clicked.Key;
                                userSelectedNoBattery = false;
                                RebuildCurrentPage();
                            },
                            ShowDeviceContextMenu,
                            selected != null && it.Key == selected.Key,
                            toggleOverviewHidden,
                            delegate(ControlCenterDeviceItem droppedItem, string droppedPath) {
                                OpenCustomCardImageFlow(droppedItem, droppedPath, false);
                            },
                            null,
                            false,
                            null,
                            false,
                            !it.Hidden && !showHiddenDevices,
                            delegate(bool active) {
                                cardHideAnimating = active;
                                if (!active && deferredDataRefresh && !closing && !IsDisposed) {
                                    deferredDataRefresh = false;
                                    RefreshData();
                                }
                            });
                        cards.Add(cardCtrl);
                        overviewWrap.Controls.Add(cardCtrl);
                    }
                    bool inOverviewLayout = false;
                    Action layoutOverview = delegate {
                        if (inOverviewLayout || overviewWrap.IsDisposed || root.IsDisposed) return;
                        inOverviewLayout = true;
                        try {
                            int availW = overviewWrap.ClientSize.Width > 0
                                ? overviewWrap.ClientSize.Width
                                : Math.Max(S(240), root.ClientSize.Width - root.Padding.Horizontal);
                            int innerW = Math.Max(S(210), availW - overviewWrap.Padding.Horizontal);
                            int gap = S(12);
                            int minCardW = S(210);
                            int cols = Math.Max(1, Math.Min(4, (innerW + gap) / Math.Max(1, minCardW + gap)));
                            int cardW = Math.Max(minCardW, (innerW - (cols - 1) * gap) / cols);
                            int cardH = S(222);
                            overviewWrap.SuspendLayout();
                            try {
                                for (int i = 0; i < cards.Count; i++) {
                                    bool lastInRow = (i % cols) == (cols - 1);
                                    var desiredSize = new Size(cardW, cardH);
                                    if (cards[i].Size != desiredSize) cards[i].Size = desiredSize;
                                    var desiredMargin = new Padding(0, 0, lastInRow ? 0 : gap, gap);
                                    if (cards[i].Margin != desiredMargin) cards[i].Margin = desiredMargin;
                                }
                            } finally {
                                overviewWrap.ResumeLayout(true);
                            }
                            int rowsCount = Math.Max(1, (cards.Count + cols - 1) / cols);
                            int desiredH = overviewWrap.Padding.Vertical + rowsCount * (cardH + gap) + S(2);
                            if (overviewWrap.Height != desiredH) overviewWrap.Height = desiredH;
                        } finally {
                            inOverviewLayout = false;
                        }
                    };
                    overviewWrap.SizeChanged += delegate { layoutOverview(); };
                    root.Resize += delegate { layoutOverview(); };
                    root.Controls.Add(overviewWrap);
                    root.Controls.SetChildIndex(overviewWrap, 0);
                    layoutOverview();
                } else if (hiddenSupported.Count > 0) {
                    var hiddenHintCard = CreateCard(new Padding(16, 14, 16, 14));
                    hiddenHintCard.Name = "AllDevicesHiddenHintCard";
                    hiddenHintCard.Dock = DockStyle.Top;
                    var hiddenRow = new Panel { Dock = DockStyle.Top, Height = S(32), BackColor = palette.Card, Margin = Padding.Empty };
                    var hiddenLbl = new Label {
                        Text = "当前已隐藏 " + hiddenSupported.Count + " 台设备卡片",
                        Font = boldFont,
                        ForeColor = palette.Foreground,
                        BackColor = palette.Card,
                        AutoSize = true,
                        Location = new Point(0, S(5))
                    };
                    var showBtn = CreateActionButton("显示已隐藏", delegate {
                        showHiddenDevices = true;
                        RebuildCurrentPage();
                    });
                    showBtn.Name = "RevealHiddenDevicesCardButton";
                    hiddenRow.Controls.Add(hiddenLbl);
                    hiddenRow.Controls.Add(showBtn);
                    Action layoutHiddenRow = delegate {
                        int cw = hiddenRow.ClientSize.Width;
                        if (cw <= 0) return;
                        showBtn.Location = new Point(Math.Max(S(140), cw - showBtn.Width), Math.Max(0, (hiddenRow.Height - showBtn.Height) / 2));
                        hiddenLbl.MaximumSize = new Size(Math.Max(S(100), showBtn.Left - S(12)), S(24));
                    };
                    hiddenRow.Resize += delegate { layoutHiddenRow(); };
                    hiddenHintCard.Controls.Add(hiddenRow);
                    root.Controls.Add(hiddenHintCard);
                    root.Controls.SetChildIndex(hiddenHintCard, 0);
                    layoutHiddenRow();
                    var hiddenSpacer = CreateSpacer(10);
                    root.Controls.Add(hiddenSpacer);
                    root.Controls.SetChildIndex(hiddenSpacer, 0);
                }

                if (selected != null) {
                    var detailBelow = BuildDeviceDetailCard(selected);
                    detailBelow.Dock = DockStyle.Top;
                    root.Controls.Add(detailBelow);
                    root.Controls.SetChildIndex(detailBelow, 0);
                }

                if (audioCards.Count > 0 || noBat.Count > 0) {
                    var extraSpacer = CreateSpacer(12);
                    var extraCard = CreateCard(new Padding(14, 12, 14, 12));
                    extraCard.Name = "DevicesExtraCard";
                    extraCard.Dock = DockStyle.Top;
                    var extraItems = new List<ControlCenterDeviceItem>();
                    extraItems.AddRange(audioCards);
                    extraItems.AddRange(displayNoBat);

                    string hiddenSuffix = hiddenNoBat.Count > 0 && !showHiddenNoBatteryDevices ? (" · 已隐藏 " + hiddenNoBat.Count + " 台") : "";
                    string extraTitle = audioCards.Count > 0 && noBat.Count > 0
                        ? ("有线 / 音频与未读到电量的设备 (" + extraItems.Count + ")" + hiddenSuffix)
                        : (audioCards.Count > 0
                            ? "有线 / 音频卡片 (" + audioCards.Count + ")"
                            : (visibleNoBat.Count == 0 && !showHiddenNoBatteryDevices
                                ? "其他未读到电量的设备（已隐藏 " + hiddenNoBat.Count + " 台）"
                                : "其他未读到电量的设备 (" + displayNoBat.Count + ")" + hiddenSuffix));
                    var extraHeader = new Panel {
                        Name = "DevicesExtraHeader",
                        Dock = DockStyle.Top,
                        Height = S(26),
                        BackColor = palette.Card,
                        Margin = Padding.Empty,
                        Padding = Padding.Empty
                    };
                    var extraTitleLbl = new Label {
                        Text = extraTitle,
                        Font = subBoldFont,
                        ForeColor = secondary,
                        BackColor = palette.Card,
                        AutoSize = true,
                        AutoEllipsis = true,
                        Location = new Point(S(2), S(2))
                    };
                    var extraHintLbl = new Label {
                        Text = "点击查看详情",
                        Font = subFont,
                        ForeColor = Color.FromArgb(dark ? 145 : 165, secondary),
                        BackColor = palette.Card,
                        AutoSize = true
                    };
                    extraHeader.Controls.Add(extraTitleLbl);
                    extraHeader.Controls.Add(extraHintLbl);
                    Label toggleHiddenLbl = null;
                    Label restoreAllLbl = null;
                    if (hiddenNoBat.Count > 0) {
                        extraHintLbl.Visible = false;
                        toggleHiddenLbl = CreateHiddenNoBatteryActionLink(
                            "ToggleHiddenNoBatteryButton",
                            showHiddenNoBatteryDevices ? "收起已隐藏" : ("显示已隐藏 (" + hiddenNoBat.Count + ")"),
                            palette.Card,
                            delegate {
                                showHiddenNoBatteryDevices = !showHiddenNoBatteryDevices;
                                if (showHiddenNoBatteryDevices) showNoBatteryDevices = true;
                                RebuildCurrentPage();
                            });
                        restoreAllLbl = CreateHiddenNoBatteryActionLink(
                            "RestoreAllHiddenNoBatteryButton",
                            "全部恢复",
                            palette.Card,
                            delegate {
                                bool prevShowHidden = showHiddenNoBatteryDevices;
                                bool prevShowNoBat = showNoBatteryDevices;
                                showHiddenNoBatteryDevices = false;
                                showNoBatteryDevices = true;
                                if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.ClearHiddenNoBatteryDevices(p); })) {
                                    ShowNotice("已恢复全部隐藏的未读电量设备");
                                } else {
                                    showHiddenNoBatteryDevices = prevShowHidden;
                                    showNoBatteryDevices = prevShowNoBat;
                                    RebuildCurrentPage();
                                }
                            },
                            true);
                        extraHeader.Controls.Add(toggleHiddenLbl);
                        extraHeader.Controls.Add(restoreAllLbl);
                    }
                    Action layoutExtraHeader = delegate {
                        int cw = extraHeader.ClientSize.Width;
                        if (cw <= 0) return;
                        if (restoreAllLbl != null && toggleHiddenLbl != null) {
                            int rightEdge = cw - S(2);
                            int restoreW = Math.Max(restoreAllLbl.Width, restoreAllLbl.GetPreferredSize(Size.Empty).Width);
                            int toggleW = Math.Max(toggleHiddenLbl.Width, toggleHiddenLbl.GetPreferredSize(Size.Empty).Width);
                            restoreAllLbl.Location = new Point(Math.Max(S(140), rightEdge - restoreW), S(2));
                            toggleHiddenLbl.Location = new Point(Math.Max(S(80), restoreAllLbl.Left - S(12) - toggleW), S(2));
                            extraTitleLbl.MaximumSize = new Size(Math.Max(S(60), toggleHiddenLbl.Left - S(10)), S(22));
                        } else {
                            bool fits = cw - extraTitleLbl.Right >= extraHintLbl.Width + S(12);
                            extraHintLbl.Visible = fits;
                            if (fits) extraHintLbl.Location = new Point(cw - extraHintLbl.Width - S(2), S(2));
                        }
                    };
                    extraHeader.Resize += delegate { layoutExtraHeader(); };

                    var extraFlow = new FlowLayoutPanel {
                        Name = "DevicesExtraFlow",
                        Dock = DockStyle.Top,
                        AutoSize = false,
                        FlowDirection = FlowDirection.LeftToRight,
                        WrapContents = true,
                        BackColor = palette.Card,
                        Padding = Sp(0, 4, 0, 2),
                        Margin = Padding.Empty
                    };
                    var extraCtrls = new List<Control>();
                    Label allHiddenHint = null;
                    Action<ControlCenterDeviceItem> quickToggleNoBat = delegate(ControlCenterDeviceItem target) {
                        if (target == null || target.Unadapted == null || String.IsNullOrEmpty(target.NoBatteryHideKey)) return;
                        bool nextHidden = !target.HiddenFromNoBatteryList;
                        string prevInspected = inspectedNoBatteryKey;
                        if (nextHidden && inspectedNoBatteryKey == target.Key && !showHiddenNoBatteryDevices) inspectedNoBatteryKey = null;
                        if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetNoBatteryDeviceHidden(p, target.NoBatteryHideKey, nextHidden); })) {
                            ShowNotice(nextHidden ? ("已隐藏「" + target.Name + "」，可随时在未读电量设备区恢复") : ("已恢复显示「" + target.Name + "」"));
                        } else {
                            inspectedNoBatteryKey = prevInspected;
                            RebuildCurrentPage();
                        }
                    };
                    if (extraItems.Count > 0) {
                        foreach (var it in extraItems) {
                            bool chipActive = it.IsAudioOnly
                                ? (selected != null && it.Key == selected.Key)
                                : (inspectedNoBattery != null && it.Key == inspectedNoBattery.Key);
                            var chip = CreateCompactNoBatteryItem(it, chipActive, true, it.Unadapted != null ? quickToggleNoBat : null, true);
                            extraCtrls.Add(chip);
                            extraFlow.Controls.Add(chip);
                        }
                    } else if (hiddenNoBat.Count > 0) {
                        allHiddenHint = new Label {
                            Name = "AllNoBatteryHiddenHint",
                            Text = "已隐藏全部 " + hiddenNoBat.Count + " 台未读到电量的设备，点击右上角「显示已隐藏」或「全部恢复」可随时找回（不影响诊断资料导出）。",
                            Font = subFont,
                            ForeColor = secondary,
                            BackColor = palette.Card,
                            AutoSize = true,
                            Margin = Sp(2, 4, 2, 4)
                        };
                        extraFlow.Controls.Add(allHiddenHint);
                    }
                    Panel inlineDetailPanel = null;
                    Action<int> layoutInlineDetail = null;
                    if (inspectedNoBattery != null) {
                        var detailTarget = inspectedNoBattery;
                        inlineDetailPanel = new Panel {
                            Name = "NoBatteryInlineDetailPanel",
                            Dock = DockStyle.Top,
                            Height = S(78),
                            BackColor = palette.RaisedSurface,
                            Margin = Padding.Empty
                        };
                        inlineDetailPanel.Paint += delegate(object sender, PaintEventArgs e) {
                            var g = e.Graphics;
                            g.Clear(palette.Card);
                            var r = new RectangleF(0.5f, 0.5f, Math.Max(4f, inlineDetailPanel.Width - 1f), Math.Max(4f, inlineDetailPanel.Height - 1f));
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            CompactRenderer.Fill(g, r, palette.RaisedSurface, 8f);
                            using (var path = VisualDesign.RoundRect(r.X, r.Y, r.Width, r.Height, 8f))
                            using (var pen = new Pen(VisualDesign.HighContrast ? palette.Foreground : Color.FromArgb(dark ? 68 : 48, palette.Border), 1f)) {
                                g.DrawPath(pen, path);
                            }
                        };
                        var inName = new Label {
                            Text = detailTarget.Name,
                            Font = boldFont,
                            ForeColor = palette.Foreground,
                            BackColor = palette.RaisedSurface,
                            AutoSize = true,
                            AutoEllipsis = true
                        };
                        var inUsb = new ControlCenterBadge(detailTarget.Transport, palette, dark, subFont, ControlCenterBadgeTone.Muted, false, true, uiScale) {
                            SurfaceColor = palette.RaisedSurface
                        };
                        var inDesc = new Label {
                            Text = detailTarget.StateText + (String.IsNullOrEmpty(detailTarget.VerificationText) ? "" : (" · " + detailTarget.VerificationText)),
                            Font = subFont,
                            ForeColor = secondary,
                            BackColor = palette.RaisedSurface,
                            AutoSize = true
                        };
                        var inToggleLbl = new Label {
                            Text = "在未读电量列表中显示",
                            Font = subFont,
                            ForeColor = palette.Foreground,
                            BackColor = palette.RaisedSurface,
                            AutoSize = true
                        };
                        var inToggle = new ControlCenterToggle(palette, dark, uiScale) {
                            Name = "NoBatteryVisibilityToggle",
                            Checked = !detailTarget.HiddenFromNoBatteryList
                        };
                        inToggle.Toggled += delegate {
                            bool nextHidden = !inToggle.Checked;
                            string prevInspected = inspectedNoBatteryKey;
                            if (nextHidden && inspectedNoBatteryKey == detailTarget.Key && !showHiddenNoBatteryDevices) inspectedNoBatteryKey = null;
                            if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetNoBatteryDeviceHidden(p, detailTarget.NoBatteryHideKey, nextHidden); })) {
                                ShowNotice(nextHidden ? ("已隐藏「" + detailTarget.Name + "」，可随时在未读电量设备区恢复") : ("已恢复显示「" + detailTarget.Name + "」"));
                            } else {
                                inspectedNoBatteryKey = prevInspected;
                                RebuildCurrentPage();
                            }
                        };
                        var inFeedbackBtn = CreateActionButton("一键反馈", delegate { OpenDeviceQuickFeedback(detailTarget); });
                        inFeedbackBtn.Name = "DeviceQuickFeedbackButton";
                        var inCloseBtn = CreateActionButton("收起", delegate {
                            inspectedNoBatteryKey = null;
                            RebuildCurrentPage();
                        });
                        inCloseBtn.Name = "NoBatteryInlineCloseButton";
                        var inMoreBtn = CreateActionButton("", delegate {
                            ShowDeviceContextMenu(detailTarget, inlineDetailPanel, new Point(Math.Max(0, inlineDetailPanel.ClientSize.Width - S(160)), S(38)));
                        }, false, false, "more");
                        inMoreBtn.Name = "NoBatteryInlineMoreButton";
                        inMoreBtn.Size = ControlCenterTokens.Sz(28, 26, uiScale);

                        inlineDetailPanel.Controls.Add(inName);
                        inlineDetailPanel.Controls.Add(inUsb);
                        inlineDetailPanel.Controls.Add(inDesc);
                        inlineDetailPanel.Controls.Add(inToggleLbl);
                        inlineDetailPanel.Controls.Add(inToggle);
                        inlineDetailPanel.Controls.Add(inFeedbackBtn);
                        inlineDetailPanel.Controls.Add(inCloseBtn);
                        inlineDetailPanel.Controls.Add(inMoreBtn);

                        layoutInlineDetail = delegate(int availWidth) {
                            if (inlineDetailPanel == null || inlineDetailPanel.IsDisposed) return;
                            int pw = Math.Max(S(240), availWidth);
                            int padX = S(12), padY = S(10);
                            bool wide = pw >= S(720);
                            if (wide) {
                                int rightW = inMoreBtn.Width + S(6) + inCloseBtn.Width + S(8) + inFeedbackBtn.Width + S(10) + inToggle.Width + S(8) + inToggleLbl.PreferredWidth;
                                int leftMax = Math.Max(S(140), pw - padX * 2 - rightW - S(14));
                                inName.MaximumSize = new Size(Math.Max(S(80), leftMax - inUsb.Width - S(10)), S(22));
                                inName.Location = new Point(padX, padY);
                                inUsb.Location = new Point(inName.Right + S(8), padY - S(1));
                                int descMax = Math.Max(S(140), pw - padX * 2 - rightW - S(14));
                                inDesc.MaximumSize = new Size(descMax, S(48));
                                var descSz = inDesc.GetPreferredSize(new Size(descMax, 0));
                                inDesc.Location = new Point(padX, inName.Bottom + S(6));
                                int totalH = Math.Max(S(68), inDesc.Top + descSz.Height + padY + S(2));
                                if (inlineDetailPanel.Height != totalH) inlineDetailPanel.Height = totalH;
                                int midY = totalH / 2;
                                inMoreBtn.Location = new Point(pw - padX - inMoreBtn.Width, midY - inMoreBtn.Height / 2);
                                inCloseBtn.Location = new Point(inMoreBtn.Left - S(6) - inCloseBtn.Width, midY - inCloseBtn.Height / 2);
                                inFeedbackBtn.Location = new Point(inCloseBtn.Left - S(8) - inFeedbackBtn.Width, midY - inFeedbackBtn.Height / 2);
                                inToggle.Location = new Point(inFeedbackBtn.Left - S(10) - inToggle.Width, midY - inToggle.Height / 2);
                                inToggleLbl.Location = new Point(inToggle.Left - S(8) - inToggleLbl.PreferredWidth, midY - inToggleLbl.Height / 2);
                            } else {
                                inMoreBtn.Location = new Point(pw - padX - inMoreBtn.Width, padY - S(2));
                                inCloseBtn.Location = new Point(inMoreBtn.Left - S(6) - inCloseBtn.Width, padY - S(2));
                                int titleMax = Math.Max(S(80), inCloseBtn.Left - padX - S(8));
                                inName.MaximumSize = new Size(titleMax, S(22));
                                inName.Location = new Point(padX, padY);
                                inUsb.Location = new Point(padX, inName.Bottom + S(5));
                                int descMax = Math.Max(S(140), pw - padX * 2);
                                inDesc.MaximumSize = new Size(descMax, S(54));
                                var descSz = inDesc.GetPreferredSize(new Size(descMax, 0));
                                inDesc.Location = new Point(padX, inUsb.Bottom + S(5));
                                int rowY = inDesc.Top + descSz.Height + S(8);
                                inToggleLbl.Location = new Point(padX, rowY + S(3));
                                inToggle.Location = new Point(pw - padX - inToggle.Width, rowY);
                                int bottomEdge;
                                if (inToggle.Left - (inToggleLbl.Left + inToggleLbl.PreferredWidth) >= inFeedbackBtn.Width + S(16)) {
                                    inFeedbackBtn.Location = new Point(inToggle.Left - S(10) - inFeedbackBtn.Width, rowY + (inToggle.Height - inFeedbackBtn.Height) / 2);
                                    bottomEdge = Math.Max(rowY + inToggle.Height, inFeedbackBtn.Bottom);
                                } else {
                                    int rowY2 = rowY + inToggle.Height + S(8);
                                    inFeedbackBtn.Location = new Point(padX, rowY2);
                                    bottomEdge = inFeedbackBtn.Bottom;
                                }
                                int totalH = Math.Max(bottomEdge + padY, S(104));
                                if (inlineDetailPanel.Height != totalH) inlineDetailPanel.Height = totalH;
                            }
                            inlineDetailPanel.Invalidate();
                        };
                    }
                    bool inExtraLayout = false;
                    Action layoutExtra = delegate {
                        if (inExtraLayout || extraFlow.IsDisposed || extraCard.IsDisposed || root.IsDisposed) return;
                        inExtraLayout = true;
                        try {
                            int availW = extraFlow.ClientSize.Width > 0
                                ? extraFlow.ClientSize.Width
                                : Math.Max(S(200), root.ClientSize.Width - root.Padding.Horizontal - extraCard.Padding.Horizontal);
                            int innerW = Math.Max(1, availW - extraFlow.Padding.Horizontal);
                            if (extraCtrls.Count == 0 && allHiddenHint != null) {
                                int maxHintW = Math.Max(S(160), innerW - S(4));
                                allHiddenHint.MaximumSize = new Size(maxHintW, S(80));
                                var prefSz = allHiddenHint.GetPreferredSize(new Size(maxHintW, 0));
                                int desiredHintH = extraFlow.Padding.Vertical + Math.Max(S(22), prefSz.Height) + allHiddenHint.Margin.Vertical + S(4);
                                if (extraFlow.Height != desiredHintH) {
                                    extraFlow.Height = desiredHintH;
                                    extraCard.PerformLayout();
                                }
                                layoutExtraHeader();
                                return;
                            }
                            int gapX = S(10);
                            int gapY = S(8);
                            int minItemW = S(240);
                            int itemH = S(38);
                            int cols = Math.Max(1, Math.Min(3, (innerW + gapX) / Math.Max(1, minItemW + gapX)));
                            int itemW = cols == 1 ? innerW : Math.Max(1, (innerW - (cols - 1) * gapX) / cols);
                            int rowsCount = Math.Max(1, (extraCtrls.Count + cols - 1) / cols);
                            extraFlow.SuspendLayout();
                            try {
                                for (int i = 0; i < extraCtrls.Count; i++) {
                                    bool lastInRow = (i % cols) == (cols - 1);
                                    bool lastRow = (i / cols) == (rowsCount - 1);
                                    var desiredSize = new Size(itemW, itemH);
                                    if (extraCtrls[i].Size != desiredSize) extraCtrls[i].Size = desiredSize;
                                    var desiredMargin = new Padding(0, 0, lastInRow ? 0 : gapX, lastRow ? 0 : gapY);
                                    if (extraCtrls[i].Margin != desiredMargin) extraCtrls[i].Margin = desiredMargin;
                                }
                            } finally {
                                extraFlow.ResumeLayout(true);
                            }
                            int desiredH = extraFlow.Padding.Vertical + rowsCount * itemH + Math.Max(0, rowsCount - 1) * gapY + S(2);
                            if (extraFlow.Height != desiredH) {
                                extraFlow.Height = desiredH;
                            }
                            if (layoutInlineDetail != null) layoutInlineDetail(availW);
                            extraCard.PerformLayout();
                            layoutExtraHeader();
                        } finally {
                            inExtraLayout = false;
                        }
                    };
                    extraFlow.SizeChanged += delegate { layoutExtra(); };
                    extraCard.SizeChanged += delegate { layoutExtra(); };
                    root.Resize += delegate { layoutExtra(); };

                    if (inlineDetailPanel != null) {
                        extraCard.Controls.Add(inlineDetailPanel);
                        extraCard.Controls.Add(CreateSpacer(8, palette.Card));
                    }
                    extraCard.Controls.Add(extraFlow);
                    extraCard.Controls.Add(extraHeader);
                    root.Controls.Add(extraSpacer);
                    root.Controls.SetChildIndex(extraSpacer, 0);
                    root.Controls.Add(extraCard);
                    root.Controls.SetChildIndex(extraCard, 0);
                    layoutExtra();
                }
                return root;
            }

            var split = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1, AutoSize = true, BackColor = palette.WindowBackground, Margin = Padding.Empty };
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(300)));
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            split.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var left = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = palette.WindowBackground, Padding = Sp(0, 0, 12, 0) };

            if (displaySupported.Count > 0) {
                string groupTitle = (urgentSort ? "按紧急度排序" : "在线 / 已识别设备") + " (" + displaySupported.Count + ")";
                left.Controls.Add(CreateGroupHeading(groupTitle));
                foreach (var it in displaySupported) left.Controls.Add(CreateDeviceListButton(it, selected != null && it.Key == selected.Key));
            } else if (hiddenSupported.Count > 0) {
                left.Controls.Add(CreateGroupHeading("在线 / 已识别设备（已隐藏 " + hiddenSupported.Count + " 台）"));
            }
            if (hiddenSupported.Count > 0) {
                var splitHideRow = new Panel { Name = "SplitHiddenDevicesBar", Size = Sz(288, 22), BackColor = palette.WindowBackground, Margin = Sp(2, 0, 0, 4) };
                var splitHideLink = CreateHiddenNoBatteryActionLink(
                    "SplitToggleHiddenDevicesButton",
                    showHiddenDevices ? ("收起已隐藏 (" + hiddenSupported.Count + ")") : ("显示已隐藏 (" + hiddenSupported.Count + ")"),
                    palette.WindowBackground,
                    delegate {
                        showHiddenDevices = !showHiddenDevices;
                        RebuildCurrentPage();
                    });
                splitHideLink.Location = new Point(S(4), S(1));
                splitHideRow.Controls.Add(splitHideLink);
                left.Controls.Add(splitHideRow);
            }
            if (audioCards.Count > 0) {
                left.Controls.Add(CreateGroupHeading("有线 / 音频卡片 (" + audioCards.Count + ")"));
                foreach (var it in audioCards) left.Controls.Add(CreateCompactNoBatteryItem(it, selected != null && it.Key == selected.Key));
            }
            if (noBat.Count > 0) {
                if (selected != null && selected.Capability == DeviceBatteryCapability.NoBatteryPlaceholder && !selected.IsAudioOnly) showNoBatteryDevices = true;
                left.Controls.Add(CreateNoBatteryExpander(displayNoBat.Count, hiddenNoBat.Count, showNoBatteryDevices));
                if (showNoBatteryDevices) {
                    foreach (var it in displayNoBat) left.Controls.Add(CreateCompactNoBatteryItem(it, selected != null && it.Key == selected.Key));
                }
                if (hiddenNoBat.Count > 0 && (showNoBatteryDevices || displayNoBat.Count == 0)) {
                    var splitHiddenBar = new Panel {
                        Name = "SplitHiddenNoBatteryBar",
                        Width = S(278),
                        Height = S(24),
                        BackColor = palette.WindowBackground,
                        Margin = Sp(8, 2, 0, 2)
                    };
                    var toggleHiddenBtn = CreateHiddenNoBatteryActionLink(
                        "ToggleHiddenNoBatteryButton",
                        showHiddenNoBatteryDevices ? "收起已隐藏" : ("显示已隐藏 (" + hiddenNoBat.Count + ")"),
                        palette.WindowBackground,
                        delegate {
                            showHiddenNoBatteryDevices = !showHiddenNoBatteryDevices;
                            if (showHiddenNoBatteryDevices) showNoBatteryDevices = true;
                            RebuildCurrentPage();
                        });
                    toggleHiddenBtn.Location = new Point(0, S(2));
                    var restoreAllBtn = CreateHiddenNoBatteryActionLink(
                        "RestoreAllHiddenNoBatteryButton",
                        "全部恢复",
                        palette.WindowBackground,
                        delegate {
                            bool prevShowHidden = showHiddenNoBatteryDevices;
                            bool prevShowNoBat = showNoBatteryDevices;
                            showHiddenNoBatteryDevices = false;
                            showNoBatteryDevices = true;
                            if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.ClearHiddenNoBatteryDevices(p); })) {
                                ShowNotice("已恢复全部隐藏的未读电量设备");
                            } else {
                                showHiddenNoBatteryDevices = prevShowHidden;
                                showNoBatteryDevices = prevShowNoBat;
                                RebuildCurrentPage();
                            }
                        },
                        true);
                    splitHiddenBar.Controls.Add(toggleHiddenBtn);
                    splitHiddenBar.Controls.Add(restoreAllBtn);
                    int splitToggleW = Math.Max(toggleHiddenBtn.Width, toggleHiddenBtn.GetPreferredSize(Size.Empty).Width);
                    restoreAllBtn.Location = new Point(splitToggleW + S(14), S(2));
                    left.Controls.Add(splitHiddenBar);
                }
            }
            left.Controls.Add(new Label {
                Text = "右键设备行可快捷静音、固定托盘或复制摘要",
                Font = subFont,
                ForeColor = Color.FromArgb(dark ? 145 : 165, secondary),
                BackColor = palette.WindowBackground,
                AutoSize = true,
                MaximumSize = new Size(S(284), S(40)),
                Margin = Sp(6, 10, 0, 4)
            });

            Control right;
            if (selected != null) {
                right = BuildDeviceDetailCard(selected);
            } else {
                var emptyDetail = CreateCard(new Padding(16, 14, 16, 14));
                emptyDetail.Name = "AllDevicesHiddenDetailCard";
                emptyDetail.Controls.Add(new Label {
                    Text = "当前所有设备均已隐藏，可在左侧或上方点击「显示已隐藏」查看或恢复。",
                    Font = bodyFont,
                    ForeColor = secondary,
                    BackColor = palette.Card,
                    AutoSize = true,
                    MaximumSize = new Size(S(460), 0)
                });
                right = emptyDetail;
            }
            right.Dock = DockStyle.Top;

            split.Controls.Add(left, 0, 0);
            split.Controls.Add(right, 1, 0);
            root.Controls.Add(split);
            root.Controls.SetChildIndex(split, 0);
            return root;
        }

        Control BuildOnboardingBanner() {
            var card = CreateCard(new Padding(16, 14, 16, 14));
            card.Name = "OnboardingBannerCard";
            card.Dock = DockStyle.Top;

            var header = new Panel { Dock = DockStyle.Top, Height = S(32), BackColor = palette.Card, Margin = Padding.Empty };
            var title = new Label {
                Text = "欢迎使用 MyFinder 电量管家 · 3 步快速上手",
                Font = boldFont,
                ForeColor = palette.Foreground,
                BackColor = palette.Card,
                AutoSize = true,
                Location = new Point(0, S(4))
            };
            var dismissBtn = CreateActionButton("知道了", delegate {
                if (UpdatePreference(delegate(AudioBindings p) { p.OnboardingDismissed = true; })) {
                    ShowNotice("已收起新手引导，可随时在左侧各标签页调整体验");
                }
            });
            dismissBtn.Name = "DismissOnboardingButton";
            header.Controls.Add(title);
            header.Controls.Add(dismissBtn);
            Action layoutHdr = delegate {
                int cw = header.ClientSize.Width;
                if (cw <= 0) return;
                dismissBtn.Location = new Point(Math.Max(S(160), cw - dismissBtn.Width), Math.Max(0, (header.Height - dismissBtn.Height) / 2));
                title.MaximumSize = new Size(Math.Max(S(120), dismissBtn.Left - S(12)), S(24));
            };
            header.Resize += delegate { layoutHdr(); };
            layoutHdr();

            var stepsFlow = new FlowLayoutPanel {
                Name = "OnboardingStepsFlow",
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                BackColor = palette.Card,
                Padding = Sp(0, 8, 0, 2),
                Margin = Padding.Empty
            };
            var step1 = new Label {
                Text = "① 连接接收器/蓝牙即可自动查看实时电量与休眠状态",
                Font = subFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoSize = true,
                Margin = Sp(0, 4, 16, 4)
            };
            var step2Btn = CreateActionButton("② 开启任务栏/桌面常驻", delegate { SelectPage(ControlCenterPage.Placement); });
            step2Btn.Name = "OnboardingPlacementButton";
            step2Btn.Margin = Sp(0, 0, 8, 4);
            var step3Btn = CreateActionButton("③ 自定义低电/充满提醒", delegate { SelectPage(ControlCenterPage.Reminders); });
            step3Btn.Name = "OnboardingNotificationsButton";
            step3Btn.Margin = Sp(0, 0, 0, 4);
            stepsFlow.Controls.Add(step1);
            stepsFlow.Controls.Add(step2Btn);
            stepsFlow.Controls.Add(step3Btn);

            card.Controls.Add(stepsFlow);
            card.Controls.Add(header);
            return card;
        }

        Label CreateHiddenNoBatteryActionLink(string name, string text, Color hostBg, EventHandler onClick, bool mutedTone = false) {
            Color baseCol = VisualDesign.HighContrast
                ? SystemColors.HotTrack
                : (mutedTone ? secondary : palette.Accent);
            Color hoverCol = VisualDesign.HighContrast ? SystemColors.HotTrack : palette.Foreground;
            var lbl = new Label {
                Name = name,
                Text = text,
                Font = subFont,
                ForeColor = baseCol,
                BackColor = hostBg,
                AutoSize = true,
                Cursor = NativeCursors.Hand
            };
            lbl.MouseEnter += delegate { lbl.ForeColor = hoverCol; };
            lbl.MouseLeave += delegate { lbl.ForeColor = baseCol; };
            lbl.Click += onClick;
            return lbl;
        }

        Control CreateNoBatteryExpander(int visibleCount, int hiddenCount, bool expanded) {
            bool hoveredExp = false;
            float rowScale = uiScale;
            var hdr = new Panel {
                Width = S(286),
                Height = S(32),
                BackColor = palette.WindowBackground,
                Margin = Sp(0, 10, 0, 2),
                Cursor = NativeCursors.Hand
            };
            hdr.MouseEnter += delegate { hoveredExp = true; hdr.Invalidate(); };
            hdr.MouseLeave += delegate { hoveredExp = false; hdr.Invalidate(); };
            hdr.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                var st = g.Save();
                g.ScaleTransform(rowScale, rowScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = hdr.Width / rowScale, lh = hdr.Height / rowScale;
                    if (hoveredExp && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, new RectangleF(1f, 2f, lw - 2f, lh - 4f), Color.FromArgb(dark ? 12 : 10, palette.Foreground), 6f);
                    }
                    string arrow = expanded ? "▾" : "▸";
                    string hiddenPart = hiddenCount > 0 && !showHiddenNoBatteryDevices ? (" · 已隐藏 " + hiddenCount) : "";
                    CompactRenderer.DrawLabel(g, arrow + "  其他未读到电量的设备 (" + visibleCount + ")" + hiddenPart, new RectangleF(8, 0, lw - 16, lh), 12f, false, hoveredExp ? palette.Foreground : secondary, StringAlignment.Near);
                } finally { g.Restore(st); }
            };
            hdr.Click += delegate {
                showNoBatteryDevices = !showNoBatteryDevices;
                RebuildCurrentPage();
            };
            return hdr;
        }

        Control CreateCompactNoBatteryItem(ControlCenterDeviceItem item, bool isSelected, bool insideCard = false, Action<ControlCenterDeviceItem> onQuickToggleHide = null, bool inlineToggleMode = false) {
            bool hoveredRow = false;
            bool hoveredEye = false;
            bool swallowClick = false;
            bool fadingOut = false;
            float fadeElapsed = 0f;
            const float chipFadeDuration = 0.18f;
            object chipMotion = null;
            float rowScale = uiScale;
            Color hostBg = insideCard ? palette.Card : palette.WindowBackground;
            bool hasQuickEye = onQuickToggleHide != null && item.Unadapted != null && !String.IsNullOrEmpty(item.NoBatteryHideKey);
            var row = new Panel {
                Name = "CompactNoBatteryItem-" + item.Key,
                Width = S(278),
                Height = S(insideCard ? 38 : 34),
                BackColor = hostBg,
                Margin = Sp(0, 0, 0, 2),
                Cursor = NativeCursors.Hand
            };
            Func<float, float, RectangleF> quickEyeRect = delegate(float lw, float lh) {
                return new RectangleF(Math.Max(4f, lw - 29f), (lh - 24f) / 2f, 24f, 24f);
            };
            row.MouseEnter += delegate { hoveredRow = true; row.Invalidate(); };
            row.MouseLeave += delegate { hoveredRow = false; hoveredEye = false; row.Invalidate(); };
            row.MouseMove += delegate(object sender, MouseEventArgs e) {
                if (!hasQuickEye || fadingOut) return;
                var pt = new PointF(e.X / rowScale, e.Y / rowScale);
                bool nextEye = quickEyeRect(row.Width / rowScale, row.Height / rowScale).Contains(pt);
                if (nextEye != hoveredEye) {
                    hoveredEye = nextEye;
                    row.Invalidate();
                }
            };
            row.Disposed += delegate {
                if (chipMotion != null) { SharedMotionDriver.Unsubscribe(chipMotion); chipMotion = null; }
            };
            row.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(hostBg);
                var st = g.Save();
                if (fadingOut) {
                    float t = Math.Max(0f, Math.Min(1f, fadeElapsed / chipFadeDuration));
                    float inv = 1f - t;
                    float ease = 1f - inv * inv * inv;
                    float sc = 1f - 0.05f * ease;
                    g.TranslateTransform(row.Width * (1f - sc) / 2f, row.Height * (1f - sc) / 2f - 4f * ease * rowScale);
                    g.ScaleTransform(sc * rowScale, sc * rowScale);
                } else {
                    g.ScaleTransform(rowScale, rowScale);
                }
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = row.Width / rowScale, lh = row.Height / rowScale;
                    float radius = insideCard ? 8f : 6f;
                    var rect = new RectangleF(1f, 1f, Math.Max(4f, lw - 2f), Math.Max(4f, lh - 2f));
                    if (insideCard) {
                        if (isSelected) {
                            Color selFill = VisualDesign.HighContrast
                                ? SystemColors.Highlight
                                : ThemePalette.Blend(palette.Card, palette.Accent, dark ? 26 : 16);
                            Color selBorder = VisualDesign.HighContrast ? SystemColors.HighlightText : palette.Accent;
                            CompactRenderer.Fill(g, rect, selFill, radius);
                            using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                            using (var pen = new Pen(selBorder, 1f)) g.DrawPath(pen, path);
                            if (!VisualDesign.HighContrast) {
                                CompactRenderer.Fill(g, new RectangleF(rect.X, rect.Y + 8f, 3f, Math.Max(8f, rect.Height - 16f)), palette.Accent, 1.5f);
                            }
                        } else {
                            Color chipFill = VisualDesign.HighContrast
                                ? SystemColors.Window
                                : (hoveredRow
                                    ? ThemePalette.Blend(palette.Card, palette.Foreground, dark ? 16 : 10)
                                    : palette.RaisedSurface);
                            Color chipBorder = VisualDesign.HighContrast
                                ? palette.Foreground
                                : Color.FromArgb(hoveredRow ? (dark ? 78 : 62) : (dark ? 52 : 38), palette.Border);
                            CompactRenderer.Fill(g, rect, chipFill, radius);
                            using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                            using (var pen = new Pen(chipBorder, 1f)) g.DrawPath(pen, path);
                        }
                    } else if (isSelected) {
                        CompactRenderer.Fill(g, rect, palette.Card, radius);
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, radius))
                        using (var pen = new Pen(palette.Border, 1f)) g.DrawPath(pen, path);
                    } else if (hoveredRow && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, rect, Color.FromArgb(dark ? 12 : 10, palette.Foreground), radius);
                    }
                    bool hcSel = insideCard && isSelected && VisualDesign.HighContrast;
                    Color mutedCol = item.HiddenFromNoBatteryList && !VisualDesign.HighContrast ? Color.FromArgb(dark ? 150 : 165, secondary) : secondary;
                    Color iconCol = hcSel ? SystemColors.HighlightText : (isSelected ? palette.Accent : mutedCol);
                    Color nameCol = hcSel ? SystemColors.HighlightText : (isSelected ? palette.Foreground : mutedCol);
                    Color reasonCol = hcSel ? SystemColors.HighlightText : secondary;
                    float rightReserve = hasQuickEye ? 32f : 10f;
                    float reasonW = Math.Min(72f, Math.Max(0f, lw - 48f - (hasQuickEye ? 22f : 0f)));
                    float reasonX = lw - reasonW - rightReserve;
                    float nameW = Math.Max(0f, reasonX - 32f - 6f);
                    CompactRenderer.DrawDeviceIcon(g, item.Key, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF(12f, (lh - 14f) / 2f, 14f, 14f), iconCol, false);
                    if (nameW > 4f) CompactRenderer.DrawLabel(g, item.Name, new RectangleF(32f, 0f, nameW, lh), 12f, isSelected, nameCol, StringAlignment.Near);
                    if (reasonW > 4f) CompactRenderer.DrawLabel(g, item.NoBatteryReason ?? "无电量", new RectangleF(reasonX, 0f, reasonW, lh), 11.5f, false, reasonCol, StringAlignment.Far);
                    if (hasQuickEye) {
                        var eyeR = quickEyeRect(lw, lh);
                        bool eyeOff = item.HiddenFromNoBatteryList || fadingOut;
                        if (hoveredEye && !VisualDesign.HighContrast) {
                            CompactRenderer.Fill(g, eyeR, Color.FromArgb(dark ? 40 : 24, palette.Accent), 6f);
                        } else if (eyeOff && !VisualDesign.HighContrast) {
                            CompactRenderer.Fill(g, eyeR, Color.FromArgb(dark ? 32 : 20, palette.Accent), 6f);
                        }
                        Color eyeFg = hcSel
                            ? SystemColors.HighlightText
                            : (eyeOff || hoveredEye ? palette.Accent : Color.FromArgb(hoveredRow ? 225 : 120, secondary));
                        CompactRenderer.DrawSymbol(g, eyeOff ? "eye-off" : "eye", new RectangleF(eyeR.X + 4.5f, eyeR.Y + 4.5f, 15f, 15f), eyeFg);
                    }
                    if (fadingOut) {
                        float t = Math.Max(0f, Math.Min(1f, fadeElapsed / chipFadeDuration));
                        int washA = (int)Math.Round(215f * t);
                        CompactRenderer.Fill(g, rect, Color.FromArgb(washA, hostBg), radius);
                    }
                } finally { g.Restore(st); }
            };
            row.Click += delegate {
                if (swallowClick) { swallowClick = false; return; }
                if (fadingOut) return;
                if (inlineToggleMode && item.Unadapted != null) {
                    inspectedNoBatteryKey = inspectedNoBatteryKey == item.Key ? null : item.Key;
                    RebuildCurrentPage();
                } else if (item.Unadapted != null) {
                    userSelectedNoBattery = true;
                    if (selectedDeviceKey != item.Key) {
                        selectedDeviceKey = item.Key;
                        RebuildCurrentPage();
                    }
                } else if (selectedDeviceKey != item.Key) {
                    userSelectedNoBattery = false;
                    selectedDeviceKey = item.Key;
                    RebuildCurrentPage();
                }
            };
            row.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Right) {
                    ShowDeviceContextMenu(item, row, e.Location);
                    return;
                }
                if (e.Button == MouseButtons.Left && hasQuickEye && !fadingOut) {
                    var pt = new PointF(e.X / rowScale, e.Y / rowScale);
                    if (quickEyeRect(row.Width / rowScale, row.Height / rowScale).Contains(pt)) {
                        swallowClick = true;
                        var hostForm = row.FindForm();
                        bool canAnim = !item.HiddenFromNoBatteryList && SharedMotionDriver.MotionEnabled && row.IsHandleCreated && row.Visible && (hostForm == null || hostForm.Opacity > 0.01);
                        if (canAnim) {
                            fadingOut = true;
                            fadeElapsed = 0f;
                            row.Invalidate();
                            chipMotion = SharedMotionDriver.Subscribe(delegate(float dt) {
                                if (row.IsDisposed || row.Disposing) { chipMotion = null; return false; }
                                fadeElapsed += Math.Min(0.05f, Math.Max(0.001f, dt));
                                if (fadeElapsed >= chipFadeDuration) {
                                    chipMotion = null;
                                    try {
                                        row.BeginInvoke((MethodInvoker)delegate {
                                            if (!row.IsDisposed) onQuickToggleHide(item);
                                        });
                                    } catch (InvalidOperationException ex) {
                                        SafeDiagnostic.Transition("control_center", "chip_hide_invoke:" + ex.GetType().Name);
                                    }
                                    return false;
                                }
                                row.Invalidate();
                                return true;
                            });
                        } else {
                            onQuickToggleHide(item);
                        }
                    }
                }
            };
            return row;
        }

        Label CreateGroupHeading(string text) {
            return new Label {
                Text = text,
                Font = subBoldFont,
                ForeColor = secondary,
                BackColor = palette.WindowBackground,
                AutoSize = true,
                Margin = Sp(6, 6, 0, 6)
            };
        }

        Control CreateDeviceListButton(ControlCenterDeviceItem item, bool isSelected) {
            bool hoveredRow = false;
            float rowScale = uiScale;
            bool isFresh = item.Battery != null && item.Battery.Fresh;
            bool isCharging = isFresh && item.Battery.Charging;
            bool isOffline = item.Battery != null && !isFresh && item.Battery.Percent.HasValue;
            Color chargeCol = ThemePalette.LevelColor(100, dark);
            var row = new Panel {
                Width = S(286),
                Height = S(64),
                BackColor = palette.WindowBackground,
                Margin = Sp(0, 0, 0, 5),
                Cursor = NativeCursors.Hand
            };
            row.MouseEnter += delegate { hoveredRow = true; row.Invalidate(); };
            row.MouseLeave += delegate { hoveredRow = false; row.Invalidate(); };
            row.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.WindowBackground);
                var st = g.Save();
                g.ScaleTransform(rowScale, rowScale);
                try {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                    float lw = row.Width / rowScale, lh = row.Height / rowScale;
                    var rect = new RectangleF(1f, 1f, lw - 2f, lh - 2f);
                    if (isSelected) {
                        Color cardFill = isCharging && !VisualDesign.HighContrast
                            ? ThemePalette.Blend(palette.Card, chargeCol, dark ? 18 : 12)
                            : palette.Card;
                        CompactRenderer.Fill(g, rect, cardFill, 9f);
                        Color bCol = isCharging && !VisualDesign.HighContrast ? Color.FromArgb(dark ? 155 : 165, chargeCol) : palette.Border;
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 9f))
                        using (var pen = new Pen(bCol, 1f)) g.DrawPath(pen, path);
                        CompactRenderer.Fill(g, new RectangleF(1f, rect.Y + 14f, 3f, rect.Height - 28f), isCharging ? chargeCol : palette.Accent, 1.5f);
                    } else if (isCharging && !VisualDesign.HighContrast) {
                        Color chFill = hoveredRow ? ThemePalette.Blend(palette.Card, chargeCol, dark ? 24 : 18) : ThemePalette.Blend(palette.WindowBackground, chargeCol, dark ? 16 : 10);
                        CompactRenderer.Fill(g, rect, chFill, 9f);
                        using (var path = VisualDesign.RoundRect(rect.X, rect.Y, rect.Width, rect.Height, 9f))
                        using (var pen = new Pen(Color.FromArgb(dark ? 110 : 125, chargeCol), 1f)) g.DrawPath(pen, path);
                    } else if (hoveredRow && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, rect, Color.FromArgb(dark ? 14 : 12, palette.Foreground), 9f);
                    }

                    var tile = new RectangleF(12, 14, 36, 36);
                    bool showTileBox = dark || isSelected || hoveredRow || isCharging || VisualDesign.HighContrast;
                    if (showTileBox) {
                        Color tileFill = isCharging && !VisualDesign.HighContrast
                            ? ThemePalette.Blend(palette.RaisedSurface, chargeCol, dark ? 28 : 20)
                            : palette.RaisedSurface;
                        CompactRenderer.Fill(g, tile, tileFill, 8f);
                        if (!VisualDesign.HighContrast) {
                            Color tileBorder = isCharging ? Color.FromArgb(dark ? 95 : 110, chargeCol) : Color.FromArgb(dark ? 45 : 35, palette.Border);
                            using (var tp = VisualDesign.RoundRect(tile.X, tile.Y, tile.Width, tile.Height, 8f))
                            using (var tpen = new Pen(tileBorder, 1f)) g.DrawPath(tpen, tp);
                        }
                    }
                    Color symColor = isCharging
                        ? chargeCol
                        : (isFresh && ThemePalette.IsLow(item.Battery, DeviceSettings.Current.EffectiveWarningThreshold(item.Key))
                            ? ThemePalette.LevelColor(10, dark)
                            : (isOffline ? Color.FromArgb(165, secondary) : (isSelected ? palette.Foreground : ThemePalette.Blend(secondary, palette.Foreground, 110))));
                    CompactRenderer.DrawDeviceIcon(g, item.Key, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF(tile.X + 9, tile.Y + 9, 18, 18), symColor, isOffline);

                    Color nameCol = isOffline && !isSelected ? ThemePalette.Blend(palette.Foreground, secondary, 130) : palette.Foreground;
                    CompactRenderer.DrawLabel(g, item.Name, new RectangleF(58, 12, 148, 20), 13.5f, true, nameCol, StringAlignment.Near);
                    string muteLbl = owner.DeviceMuteLabel(item.Key);
                    string subText;
                    Color subCol = secondary;
                    if (!String.IsNullOrEmpty(muteLbl)) {
                        subText = "已静音 · " + item.Transport;
                    } else if (item.Hidden) {
                        subText = "已隐藏 · " + item.Transport;
                    } else if (isCharging) {
                        subText = item.Battery.ChargingLabel + " · " + item.Transport;
                        subCol = chargeCol;
                    } else if (isOffline) {
                        string ago = BatteryEstimate.FormatTimeAgo(item.LastReadingUtc, DateTime.UtcNow);
                        string offBase = item.Kind == "headset" ? "已关机" : "休眠/关机";
                        subText = !String.IsNullOrEmpty(ago) ? offBase + " · " + ago : offBase;
                    } else {
                        subText = item.Transport;
                    }
                    CompactRenderer.DrawLabel(g, subText, new RectangleF(58, 34, 148, 18), 11.5f, isCharging, subCol, StringAlignment.Near);

                    if (item.Capability == DeviceBatteryCapability.NoBatteryPlaceholder) {
                        CompactRenderer.DrawLabel(g, item.NoBatteryReason ?? "无电量", new RectangleF(206, 21, 68, 20), 12f, false, secondary, StringAlignment.Far);
                    } else if (item.Battery != null && item.Battery.Percent.HasValue) {
                        Color level = isCharging ? chargeCol : (isFresh ? ThemePalette.LevelColor(item.Battery.Percent, dark) : secondary);
                        string pctStr = item.Battery.Percent.Value + "%";
                        if (isCharging) {
                            float pctW = pctStr.Length >= 4 ? 42f : (pctStr.Length == 3 ? 34f : 26f);
                            CompactRenderer.DrawSymbol(g, "bolt", new RectangleF(274f - pctW - 11f, 16f, 10f, 11f), chargeCol);
                        }
                        CompactRenderer.DrawLabel(g, pctStr, new RectangleF(214, 11, 60, 22), 16f, true, level, StringAlignment.Far);
                        var bar = new RectangleF(214, 40, 60, 3.5f);
                        CompactRenderer.Fill(g, bar, palette.Track, 1.75f);
                        float fw = bar.Width * Math.Max(0, Math.Min(100, item.Battery.Percent.Value)) / 100f;
                        if (fw > 0) CompactRenderer.Fill(g, new RectangleF(bar.X, bar.Y, fw, bar.Height), level, 1.75f);
                    } else {
                        CompactRenderer.DrawLabel(g, "—", new RectangleF(206, 19, 68, 22), 16f, false, secondary, StringAlignment.Far);
                    }
                } finally { g.Restore(st); }
            };
            row.MouseUp += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Right) {
                    ShowDeviceContextMenu(item, row, e.Location);
                } else if (e.Button == MouseButtons.Left && selectedDeviceKey != item.Key) {
                    selectedDeviceKey = item.Key;
                    RebuildCurrentPage();
                }
            };
            return row;
        }

        static string SanitizeDeviceAlias(string raw, int maxChars) {
            if (String.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(Math.Min(raw.Length, maxChars));
            for (int i = 0; i < raw.Length; i++) {
                char ch = raw[i];
                if (ch < 0x20 || (ch >= 0x7F && ch <= 0x9F)
                    || ch == '\u200E' || ch == '\u200F' || ch == '\u061C'
                    || (ch >= '\u202A' && ch <= '\u202E')
                    || (ch >= '\u2066' && ch <= '\u2069')
                    || ch == '\u2028' || ch == '\u2029') {
                    continue;
                }
                if (Char.IsHighSurrogate(ch)) {
                    if (i + 1 < raw.Length && Char.IsLowSurrogate(raw[i + 1])) {
                        if (sb.Length + 2 > maxChars) break;
                        sb.Append(ch);
                        sb.Append(raw[++i]);
                    }
                    continue;
                }
                if (Char.IsLowSurrogate(ch)) continue;
                if (sb.Length + 1 > maxChars) break;
                sb.Append(ch);
            }
            return sb.ToString().Trim();
        }

        static string EscapeMenuMnemonic(string text) {
            return String.IsNullOrEmpty(text) ? "" : text.Replace("&", "&&");
        }

        string BuildDeviceQuickSummary(ControlCenterDeviceItem item) {
            if (item == null) return "";
            string pctStr = item.Battery != null && item.Battery.Percent.HasValue ? item.Battery.Percent.Value + "%" : "无读数";
            string etaStr = owner.EstimatedRemainingText(item.Key, item.Battery, false);
            return item.Name + " | " + item.Transport + " | " + pctStr + " | " + (item.StateText ?? "") + (String.IsNullOrEmpty(etaStr) ? "" : " | " + etaStr);
        }

        void OpenDeviceQuickFeedback(ControlCenterDeviceItem item) {
            if (item == null) return;
            string prefill = "设备：" + BuildDeviceQuickSummary(item) + "\r\n问题/补充说明：";
            owner.OpenFeedbackFromHost(
                this,
                item.Capability == DeviceBatteryCapability.NoBatteryPlaceholder,
                copyText ?? ControlCenterTokens.SafeCopyToClipboard,
                openLink ?? ControlCenterTokens.SafeOpenWebUrl,
                prefill);
        }

        void ShowDeviceContextMenu(ControlCenterDeviceItem item, Control anchor, Point location) {
            if (item == null || anchor == null || anchor.IsDisposed) return;
            ClearPickerMenu();

            var copyItem = new ToolStripMenuItem("复制设备信息");
            copyItem.Click += delegate {
                string summary = BuildDeviceQuickSummary(item);
                try {
                    if (copyText != null) copyText(summary);
                    else ControlCenterTokens.SafeCopyToClipboard(summary);
                    ShowNotice("已复制设备信息");
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("control_center", "dev_copy_err:" + ex.GetType().Name);
                    ShowNotice("复制失败，请稍后再试。");
                }
            };
            pickerMenu.Items.Add(copyItem);

            var quickFeedbackItem = new ToolStripMenuItem("一键反馈此设备");
            quickFeedbackItem.Click += delegate { OpenDeviceQuickFeedback(item); };
            pickerMenu.Items.Add(quickFeedbackItem);

            if (item.Capability == DeviceBatteryCapability.Supported) {
                pickerMenu.Items.Add(new ToolStripSeparator());
                string muteLbl = owner.DeviceMuteLabel(item.Key);
                if (!String.IsNullOrEmpty(muteLbl)) {
                    var unmuteItem = new ToolStripMenuItem("取消静音提醒（" + EscapeMenuMnemonic(muteLbl) + "）");
                    unmuteItem.Click += delegate {
                        if (DeviceSettings.Current.IsDeviceNotificationMuted(item.Key)) {
                            if (!UpdatePreference(delegate(AudioBindings p) { p.SetDeviceNotificationMuted(item.Key, false); })) return;
                            owner.UnmuteDeviceNotifications(item.Key);
                        } else {
                            owner.UnmuteDeviceNotifications(item.Key);
                            RebuildCurrentPage();
                        }
                        ShowNotice("已恢复「" + item.Name + "」的电量提醒");
                    };
                    pickerMenu.Items.Add(unmuteItem);
                } else {
                    var mute1h = new ToolStripMenuItem("静音提醒 1 小时");
                    mute1h.Click += delegate {
                        owner.MuteDeviceNotifications(item.Key, TimeSpan.FromHours(1));
                        ShowNotice("已静音「" + item.Name + "」提醒 1 小时");
                        RebuildCurrentPage();
                    };
                    var muteSess = new ToolStripMenuItem("本次会话静音提醒");
                    muteSess.Click += delegate {
                        owner.MuteDeviceNotifications(item.Key, null);
                        ShowNotice("本次运行期间不再提醒「" + item.Name + "」");
                        RebuildCurrentPage();
                    };
                    var mutePerm = new ToolStripMenuItem("永久静音此设备提醒");
                    mutePerm.Click += delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceNotificationMuted(item.Key, true); })) {
                            ShowNotice("已永久静音「" + item.Name + "」的电量提醒");
                        }
                    };
                    pickerMenu.Items.Add(mute1h);
                    pickerMenu.Items.Add(muteSess);
                    pickerMenu.Items.Add(mutePerm);
                }
            }

            if (item.Capability == DeviceBatteryCapability.Supported) {
                pickerMenu.Items.Add(new ToolStripSeparator());
                var prefNow = DeviceSettings.Current;
                bool isMergedPrimary;
                var existingPair = DeviceMergeHelper.FindPairFor(prefNow, item.Key, out isMergedPrimary);
                if (existingPair != null) {
                    string partnerLabel = isMergedPrimary
                        ? (String.IsNullOrWhiteSpace(existingPair.SecondaryName) ? existingPair.SecondaryId : existingPair.SecondaryName)
                        : (String.IsNullOrWhiteSpace(existingPair.PrimaryName) ? existingPair.PrimaryId : existingPair.PrimaryName);
                    var unmergeItem = new ToolStripMenuItem("解除双连接合并（" + EscapeMenuMnemonic(partnerLabel) + "）");
                    unmergeItem.Click += delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { DeviceMergeHelper.UnmergeDevice(p, item.Key); })) {
                            ShowNotice("已解除「" + item.Name + "」的双连接合并，历史曲线与卡片已分别恢复");
                        }
                    };
                    pickerMenu.Items.Add(unmergeItem);
                } else {
                    var mergeMenu = new ToolStripMenuItem("与另一连接合并");
                    var cands = owner.KnownMergeCandidates(item.Key);
                    if (cands.Count == 0) {
                        var noneItem = new ToolStripMenuItem("暂无可合并的其他连接") { Enabled = false };
                        mergeMenu.DropDownItems.Add(noneItem);
                    } else {
                        for (int ci = 0; ci < cands.Count; ci++) {
                            var cand = cands[ci];
                            string candLabel = cand.Name + "（" + cand.Transport + (cand.Online ? "" : " · 当前离线") + "）";
                            var mi = new ToolStripMenuItem(EscapeMenuMnemonic(candLabel));
                            mi.Click += delegate {
                                if (UpdatePreference(delegate(AudioBindings p) {
                                    DeviceMergeHelper.MergeDevices(p, item.Key, cand.DeviceId, item.Name, cand.Name);
                                })) {
                                    ShowNotice("已将「" + item.Name + "」与「" + cand.Name + "」合并为同一设备");
                                }
                            };
                            mergeMenu.DropDownItems.Add(mi);
                        }
                    }
                    pickerMenu.Items.Add(mergeMenu);
                }
            }

            pickerMenu.Items.Add(new ToolStripSeparator());
            string existingCustomIcon = DeviceSettings.Current.CustomIconForDevice(item.Key);
            var pickIconItem = new ToolStripMenuItem(Localization.T("menu.custom_icon.pick", "自定义图标 (.ico / .png)…"));
            pickIconItem.Click += delegate {
                using (var dlg = new OpenFileDialog()) {
                    dlg.Title = Localization.T("icon.dialog.title", "选择设备自定义图标（.ico 或 .png）");
                    dlg.Filter = Localization.T("icon.dialog.filter", "图标与图片 (*.ico;*.png)|*.ico;*.png");
                    dlg.CheckFileExists = true;
                    dlg.Multiselect = false;
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    if (closing || IsDisposed) return;
                    string managedPath, iconErr;
                    if (!CustomDeviceIconStore.ImportIconForDevice(item.Key, dlg.FileName, out managedPath, out iconErr)) {
                        ShowNotice(iconErr ?? Localization.T("icon.err.corrupt", "图标文件已损坏或格式无效"));
                        return;
                    }
                    string prevIcon = DeviceSettings.Current.CustomIconForDevice(item.Key);
                    if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceCustomIcon(item.Key, managedPath); })) {
                        if (!String.IsNullOrEmpty(prevIcon) && !String.Equals(prevIcon, managedPath, StringComparison.OrdinalIgnoreCase)) {
                            CustomDeviceIconStore.DeleteManagedIconIfUnreferenced(prevIcon, DeviceSettings.Current);
                        }
                        ShowNotice(Localization.Format("menu.custom_icon.applied", "已为「{0}」设置自定义图标", item.Name));
                    } else {
                        CustomDeviceIconStore.DeleteManagedIconIfUnreferenced(managedPath, DeviceSettings.Current);
                    }
                }
            };
            pickerMenu.Items.Add(pickIconItem);
            if (!String.IsNullOrEmpty(existingCustomIcon)) {
                var resetIconItem = new ToolStripMenuItem(Localization.T("menu.custom_icon.reset", "恢复默认图标"));
                resetIconItem.Click += delegate {
                    CustomDeviceIconStore.InvalidatePath(existingCustomIcon);
                    if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceCustomIcon(item.Key, null); })) {
                        CustomDeviceIconStore.DeleteManagedIconIfUnreferenced(existingCustomIcon, DeviceSettings.Current);
                        ShowNotice(Localization.Format("menu.custom_icon.reset_done", "已恢复「{0}」的默认图标", item.Name));
                    }
                };
                pickerMenu.Items.Add(resetIconItem);
            }

            string existingCardImage = CustomDeviceCardImageStore.ResolveCardImagePath(DeviceSettings.Current, item.Key);
            var pickCardImgItem = new ToolStripMenuItem(Localization.T("menu.custom_card_image.pick", "自定义设备图片…")) {
                Name = "ContextCustomCardImageItem"
            };
            pickCardImgItem.Click += delegate {
                OpenCustomCardImageFlow(item, null, false);
            };
            pickerMenu.Items.Add(pickCardImgItem);
            if (!String.IsNullOrEmpty(existingCardImage)) {
                var adjustCardImgItem = new ToolStripMenuItem(Localization.T("menu.custom_card_image.adjust", "调整图片显示方式…")) {
                    Name = "ContextAdjustCardImageItem"
                };
                adjustCardImgItem.Click += delegate {
                    OpenCustomCardImageFlow(item, null, true);
                };
                pickerMenu.Items.Add(adjustCardImgItem);

                var resetCardImgItem = new ToolStripMenuItem(Localization.T("menu.custom_card_image.reset", "恢复默认卡片图片")) {
                    Name = "ContextResetCardImageItem"
                };
                resetCardImgItem.Click += delegate {
                    ResetCustomCardImageForDevice(item);
                };
                pickerMenu.Items.Add(resetCardImgItem);
            }

            var officialPackItem = new ToolStripMenuItem(Localization.T("menu.custom_card_image.official_pack", "获取官方 180+ 透明素材包")) {
                Name = "ContextOfficialCardImagePackItem"
            };
            UpdateCloudMirrorMenu.Populate(
                officialPackItem.DropDownItems,
                OpenDiagnosticLinkSafely,
                CustomDeviceCardImageStore.OfficialCardImagePackMirrors,
                delegate(string code) {
                    CopySettingsTextSafely(
                        code,
                        Localization.Format("card_img.pack.extract_copied", "已复制素材库提取码（{0}），正在打开网盘…", code));
                });
            pickerMenu.Items.Add(officialPackItem);

            bool hasNoBatHide = item.Unadapted != null && !String.IsNullOrEmpty(item.NoBatteryHideKey);
            if (item.CanPinTray || item.CanHide || hasNoBatHide) pickerMenu.Items.Add(new ToolStripSeparator());
            if (item.CanPinTray) {
                var pinItem = new ToolStripMenuItem(item.PinnedTray
                    ? Localization.T("menu.tray_pin.unset", "取消固定为托盘图标")
                    : Localization.T("menu.tray_pin.set", "设为托盘主图标"));
                pinItem.Click += delegate {
                    if (UpdatePreference(delegate(AudioBindings p) { p.TrayDeviceId = item.PinnedTray ? null : item.Key; })) {
                        ShowNotice(item.PinnedTray
                            ? Localization.T("menu.tray_pin.unset_done", "已恢复自动选择托盘图标")
                            : Localization.Format("menu.tray_pin.set_done", "已将「{0}」设为托盘主图标", item.Name));
                    }
                };
                pickerMenu.Items.Add(pinItem);
            }
            if (item.CanHide) {
                bool isSyntheticGhost = item.Hidden && item.Card != null && item.Card.Device == null
                    && !item.IsNativeMouse && !item.IsNativeHeadset && !item.IsAudioOnly;
                var hideItem = new ToolStripMenuItem(isSyntheticGhost
                    ? Localization.T("menu.device_hide.remove_ghost", "取消隐藏并移除此离线记录")
                    : (item.Hidden
                        ? Localization.T("menu.device_hide.show", "恢复在主面板显示")
                        : Localization.T("menu.device_hide.hide", "在主面板隐藏")));
                hideItem.Click += delegate {
                    bool nextHidden = !item.Hidden;
                    string prevSelected = selectedDeviceKey;
                    if (nextHidden && selectedDeviceKey == item.Key && !showHiddenDevices) selectedDeviceKey = null;
                    string prevGhostImg = (!nextHidden && isSyntheticGhost)
                        ? CustomDeviceCardImageStore.ResolveCardImagePath(DeviceSettings.Current, item.Key)
                        : null;
                    if (UpdatePreference(delegate(AudioBindings p) {
                        if (item.Hidden) p.HiddenDeviceIds.Remove(item.Key);
                        else if (!p.HiddenDeviceIds.Contains(item.Key)) p.HiddenDeviceIds.Add(item.Key);
                        if (!nextHidden && isSyntheticGhost) {
                            string ghostPartner = DeviceMergeHelper.PartnerId(p, item.Key);
                            p.SetDeviceCustomCardImage(item.Key, null);
                            if (!String.IsNullOrEmpty(ghostPartner)) p.SetDeviceCustomCardImage(ghostPartner, null);
                        }
                    })) {
                        if (!String.IsNullOrEmpty(prevGhostImg)) {
                            CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(prevGhostImg, DeviceSettings.Current);
                        }
                        ShowNotice(nextHidden ? ("已隐藏「" + item.Name + "」，可随时点击「显示已隐藏」恢复") : (isSyntheticGhost ? ("已取消隐藏并移除离线记录「" + item.Name + "」") : ("已恢复显示「" + item.Name + "」")));
                    } else {
                        selectedDeviceKey = prevSelected;
                        RebuildCurrentPage();
                    }
                };
                pickerMenu.Items.Add(hideItem);
            }
            if (hasNoBatHide) {
                var hideNoBatItem = new ToolStripMenuItem(item.HiddenFromNoBatteryList ? "恢复在未读电量列表显示" : "在未读电量列表中隐藏") {
                    Name = "ContextHideNoBatteryItem"
                };
                hideNoBatItem.Click += delegate {
                    bool nextHidden = !item.HiddenFromNoBatteryList;
                    string prevSelected = selectedDeviceKey;
                    string prevInspected = inspectedNoBatteryKey;
                    if (nextHidden && !showHiddenNoBatteryDevices) {
                        if (selectedDeviceKey == item.Key) selectedDeviceKey = null;
                        if (inspectedNoBatteryKey == item.Key) inspectedNoBatteryKey = null;
                    }
                    if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetNoBatteryDeviceHidden(p, item.NoBatteryHideKey, nextHidden); })) {
                        ShowNotice(nextHidden ? ("已隐藏「" + item.Name + "」，可随时点击「显示已隐藏」恢复") : ("已恢复显示「" + item.Name + "」"));
                    } else {
                        selectedDeviceKey = prevSelected;
                        inspectedNoBatteryKey = prevInspected;
                        RebuildCurrentPage();
                    }
                };
                pickerMenu.Items.Add(hideNoBatItem);
            }

            ThemedContextMenu.Apply(pickerMenu);
            pickerMenu.Show(anchor, location);
        }

        Control BuildDeviceDetailCard(ControlCenterDeviceItem item) {
            var card = CreateCard(new Padding(16, 16, 16, 14));
            var pref = DeviceSettings.Current;
            int effectiveThresh = pref.EffectiveWarningThreshold(item.Key);
            bool isFresh = item.Battery != null && item.Battery.Fresh;
            bool isCharging = isFresh && item.Battery.Charging;
            bool isLow = isFresh && !isCharging && ThemePalette.IsLow(item.Battery, effectiveThresh);
            if (isCharging) card.AccentBorderColor = ThemePalette.LevelColor(100, dark);

            var allHistory = owner.GetDeviceHistory(item.Key, 168);
            var estimate = BatteryEstimate.Summarize(allHistory, item.Battery != null ? item.Battery.Percent : (int?)null, isCharging, pref.BatteryEstimateMode);
            string remText = estimate.EstimatedHoursLeft.HasValue ? BatteryEstimate.FormatSummaryRemaining(estimate) : null;

            var hero = new Panel { Dock = DockStyle.Top, Height = S(116), BackColor = palette.Card, Padding = Sp(8, 4, 8, 8) };
            var ring = new ControlCenterHeroRing(palette, dark, uiScale) { Location = new Point(S(8), S(6)) };
            ring.UpdateValue(palette, dark, item.Battery != null ? item.Battery.Percent : (int?)null, isFresh, isCharging, effectiveThresh);
            hero.Controls.Add(ring);

            var hName = new Label { Text = item.Name, Font = headingFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = true, Location = new Point(S(118), S(10)) };
            string kindCn = item.Kind == "mouse" ? "鼠标" : item.Kind == "headset" ? "耳机" : item.Kind == "speaker" ? "扬声器" : item.Kind == "keyboard" ? "键盘" : item.Kind == "gamepad" ? "手柄" : "外设";
            var hMeta = new Label { Text = kindCn + " · " + item.Transport, Font = subFont, ForeColor = secondary, BackColor = palette.Card, AutoSize = true, Location = new Point(S(118), S(38)) };

            var badgeRow = new FlowLayoutPanel {
                Location = new Point(S(118), S(64)),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            if (isCharging) {
                var chargeBadge = new ControlCenterBadge("⚡ " + item.Battery.ChargingLabel, palette, dark, subFont, ControlCenterBadgeTone.Positive, false, false, uiScale) {
                    Name = "DeviceChargingBadge",
                    Margin = Sp(0, 0, 6, 0),
                    SurfaceColor = palette.Card
                };
                badgeRow.Controls.Add(chargeBadge);
            }
            string stateLabel = item.StateText ?? "";
            if (isCharging && stateLabel.StartsWith("充电中 · ")) {
                stateLabel = "更新于 " + stateLabel.Substring("充电中 · ".Length);
            } else if (isCharging && stateLabel.StartsWith("已插线充电 · ")) {
                stateLabel = "更新于 " + stateLabel.Substring("已插线充电 · ".Length);
            }
            var badgeTone = isCharging ? ControlCenterBadgeTone.Muted : (isLow ? ControlCenterBadgeTone.Accent : isFresh ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted);
            if (!isCharging || (!String.IsNullOrEmpty(stateLabel) && stateLabel != "充电中" && stateLabel != "已插线充电")) {
                var stateBadge = new ControlCenterBadge(stateLabel, palette, dark, subFont, badgeTone, false, true, uiScale) {
                    Margin = Sp(0, 0, 6, 0),
                    SurfaceColor = palette.Card
                };
                badgeRow.Controls.Add(stateBadge);
            }
            if (!isCharging && isFresh && !String.IsNullOrEmpty(remText)) {
                var remBadge = new ControlCenterBadge(remText, palette, dark, subFont, ControlCenterBadgeTone.Muted, false, true, uiScale) {
                    Name = "DeviceRemainingBadge",
                    Margin = Padding.Empty,
                    SurfaceColor = palette.Card
                };
                badgeRow.Controls.Add(remBadge);
            }

            var heroMoreBtn = CreateActionButton("", delegate {
                ShowDeviceContextMenu(item, hero, new Point(Math.Max(0, hero.ClientSize.Width - S(160)), S(42)));
            }, false, false, "more");
            heroMoreBtn.Name = "DeviceHeroActionsButton";
            heroMoreBtn.Size = ControlCenterTokens.Sz(32, 28, uiScale);
            heroMoreBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            ControlCenterHeroImageShowcase heroShowcase = null;
            if (CustomDeviceCardImageStore.HasCustomCardImage(item.Key)) {
                bool dimmedHero = (!isFresh && item.Battery != null && item.Battery.Percent.HasValue) || item.Hidden;
                heroShowcase = new ControlCenterHeroImageShowcase(
                    item.Key,
                    palette,
                    dark,
                    uiScale,
                    isCharging,
                    dimmedHero,
                    delegate { OpenCustomCardImageFlow(item, null, true); },
                    delegate(string droppedPath) { OpenCustomCardImageFlow(item, droppedPath, false); });
                hero.Controls.Add(heroShowcase);
            }
            hero.Controls.Add(hName);
            hero.Controls.Add(hMeta);
            hero.Controls.Add(badgeRow);
            hero.Controls.Add(heroMoreBtn);
            Action layoutHero = delegate {
                int cw = hero.ClientSize.Width;
                if (cw <= 0) return;
                int bx = Math.Max(S(160), cw - heroMoreBtn.Width - S(4));
                heroMoreBtn.Location = new Point(bx, S(10));
                int textRight = bx;
                if (heroShowcase != null) {
                    bool showThumb = cw >= S(460);
                    heroShowcase.Visible = showThumb;
                    if (showThumb) {
                        int sx = Math.Max(S(260), bx - heroShowcase.Width - S(12));
                        heroShowcase.Location = new Point(sx, Math.Max(S(6), (hero.Height - heroShowcase.Height) / 2));
                        textRight = sx;
                    }
                }
                int maxHeaderW = Math.Max(S(110), textRight - S(124));
                hName.MaximumSize = new Size(maxHeaderW, S(28));
                hMeta.MaximumSize = new Size(maxHeaderW, S(20));
                badgeRow.MaximumSize = new Size(Math.Max(S(140), (heroShowcase != null && heroShowcase.Visible ? textRight : cw) - S(124)), S(48));
            };
            hero.Resize += delegate { layoutHero(); };
            layoutHero();

            var rows = new List<Control>();
            if (item.Buds != null && item.Buds.HasAnyReading) {
                rows.Add(CreateTwsBudsSection(item.Buds));
            }
            if (item.Capability == DeviceBatteryCapability.Supported) {
                rows.Add(CreateBatteryHistorySection(item, estimate, effectiveThresh));
            }
            if (item.CanRename) {
                var input = new ControlCenterTextBox(item.Name, palette, dark, subFont, 224, uiScale) { Name = "DeviceRenameTextBox" };
                input.Committed += delegate {
                    if (rebuilding || closing || IsDisposed) return;
                    string trimmed = SanitizeDeviceAlias(input.ValueText, 64);
                    if (trimmed == item.Name) {
                        if (deferredDataRefresh) RefreshData();
                        return;
                    }
                    if (UpdatePreference(delegate(AudioBindings p) {
                        if (item.IsNativeMouse) p.MouseAlias = String.IsNullOrEmpty(trimmed) ? null : trimmed;
                        else if (item.IsNativeHeadset) p.HeadsetAlias = String.IsNullOrEmpty(trimmed) ? null : trimmed;
                        else if (String.IsNullOrEmpty(trimmed)) p.DeviceAliases.Remove(item.Key);
                        else p.DeviceAliases[item.Key] = trimmed;
                    })) {
                        ShowNotice("显示名称已保存");
                    } else {
                        RebuildCurrentPage();
                    }
                };
                rows.Add(CreateSettingRow("显示名称", "留空恢复默认名", input, true, false, 110));
            }

            if (item.DpiStages != null && item.DpiStages.Length > 0) {
                string[] labels = new string[item.DpiStages.Length];
                for (int i = 0; i < item.DpiStages.Length; i++) labels[i] = item.DpiStages[i].ToString();
                ControlCenterSegments dpiCtrl = null;
                dpiCtrl = (ControlCenterSegments)CreateSegmentedChoices(labels, item.ActiveDpiIndex, delegate(int idx) {
                    if (!item.HasWritableDpi) {
                        if (dpiCtrl != null) dpiCtrl.SetSelectedIndex(item.ActiveDpiIndex);
                        ShowNotice("此设备当前为只读 DPI 或状态待确认");
                        return;
                    }
                    if (item.IsNativeMouse) owner.SelectDpiStage(idx, item.DpiTargetToken);
                    else owner.SelectWirelessDpi(item.Key, item.DpiTargetToken, item.DpiStages[idx]);
                    ShowNotice("已请求切换 DPI 至 " + item.DpiStages[idx]);
                });
                Control dpiRightCtrl = dpiCtrl;
                string livePrefix = item.CurrentDpi.HasValue ? ("当前 " + item.CurrentDpi.Value + " DPI · ") : "";
                string customSuffix = item.HasCustomDpiStages ? ("（已自定义 " + item.DpiStages.Length + " 档）") : "";
                string dpiHint = livePrefix + (item.CanEditDpiValue
                    ? "点击切档，支持自定义 1–6 个快捷档位或「改值」(" + item.DpiMin + "–" + item.DpiMax + ")" + customSuffix
                    : (item.HasWritableDpi ? "点击切换档位；可自定义展示档位数量" + customSuffix : "当前仅支持读取 DPI" + customSuffix));
                if (!item.IsNativeMouse) {
                    var wrap = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                    dpiCtrl.Margin = Padding.Empty;
                    wrap.Controls.Add(dpiCtrl);
                    var customBtn = CreateActionButton("自定义档位", delegate {
                        using (var dlg = new CustomDpiStagesDialog(item.Name, item.DpiStages, item.HardwareDpiStages ?? item.DpiStages, item.CanEditDpiValue, item.DpiMin, item.DpiMax, item.DpiStep)) {
                            if (dlg.ShowDialog(this) != DialogResult.OK) return;
                            if (closing || IsDisposed) return;
                            int[] nextStages = dlg.ResetRequested ? null : dlg.ResultStages;
                            if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceCustomDpiStages(item.Key, nextStages); })) {
                                ShowNotice(nextStages == null ? "已恢复设备默认 DPI 档位" : ("已保存 " + nextStages.Length + " 个自定义 DPI 档位"));
                            }
                        }
                    });
                    customBtn.Name = "CustomizeDpiStagesButton";
                    wrap.Controls.Add(customBtn);
                    if (item.CanEditDpiValue) {
                        var editBtn = CreateActionButton("改值", delegate {
                            CloseInlineDpiPopup();
                            var anchor = dpiCtrl.RectangleToScreen(dpiCtrl.ClientRectangle);
                            int curVal = item.CurrentDpi
                                ?? ((item.DpiStages != null && item.DpiStages.Length > 0)
                                    ? item.DpiStages[Math.Max(0, Math.Min(item.DpiStages.Length - 1, item.ActiveDpiIndex))]
                                    : item.DpiMin);
                            int hwIdx = item.HardwareDpiStages == null ? -1
                                : (!item.HasCustomDpiStages && item.ActiveDpiIndex >= 0 && item.ActiveDpiIndex < item.HardwareDpiStages.Length
                                    && item.HardwareDpiStages[item.ActiveDpiIndex] == curVal)
                                    ? item.ActiveDpiIndex
                                    : Array.IndexOf(item.HardwareDpiStages, curVal);
                            int? stageIdx = hwIdx >= 0 ? (int?)hwIdx : null;
                            var pop = new InlineDpiEditPopup(anchor, curVal, item.DpiMin, item.DpiMax, item.DpiStep, dark, uiScale, delegate(int val, bool snapped) {
                                if (closing || IsDisposed) return;
                                owner.EditWirelessDpiValue(item.Key, item.DpiTargetToken, val, stageIdx);
                                ShowNotice(snapped ? ("已对齐并请求设置 DPI 至 " + val) : ("已请求设置 DPI 至 " + val));
                            }, null);
                            activeInlineDpiPopup = pop;
                            pop.FormClosed += delegate { if (ReferenceEquals(activeInlineDpiPopup, pop)) activeInlineDpiPopup = null; };
                            pop.Show(this);
                        });
                        editBtn.Name = "EditCustomDpiButton";
                        wrap.Controls.Add(editBtn);
                    }
                    var syncDpiBtn = CreateActionButton("同步", delegate {
                        owner.RefreshWireless(item.Key);
                        ShowNotice("正在同步当前鼠标 DPI…");
                    });
                    syncDpiBtn.Name = "SyncMouseDpiButton";
                    wrap.Controls.Add(syncDpiBtn);
                    int maxCtrlH = 0;
                    for (int ci = 0; ci < wrap.Controls.Count; ci++) {
                        if (wrap.Controls[ci].Height > maxCtrlH) maxCtrlH = wrap.Controls[ci].Height;
                    }
                    for (int ci = 0; ci < wrap.Controls.Count; ci++) {
                        var c = wrap.Controls[ci];
                        int top = Math.Max(0, (maxCtrlH - c.Height) / 2);
                        int bottom = Math.Max(0, maxCtrlH - c.Height - top);
                        c.Margin = new Padding(ci == 0 ? 0 : S(6), top, 0, bottom);
                    }
                    dpiRightCtrl = wrap;
                }
                rows.Add(CreateSettingRow("DPI 档位", dpiHint, dpiRightCtrl, true, false, 96));
            }

            if (item.CanHide) {
                var showToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "DeviceShowInMainToggle", Checked = !item.Hidden };
                showToggle.Toggled += delegate {
                    bool nextHidden = !showToggle.Checked;
                    if (!UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetDeviceHidden(p, item.Key, nextHidden); })) {
                        RebuildCurrentPage();
                    }
                };
                string hideDesc = item.IsAudioOnly
                    ? "关闭后不在托盘弹出面板显示此有线/音源卡片，仍可在音源设置中控制"
                    : "关闭后不在托盘弹出面板展示，后台仍继续读取电量";
                rows.Add(CreateSettingRow("在主面板显示", hideDesc, showToggle, true));
            }
            if (item.Unadapted != null && !String.IsNullOrEmpty(item.NoBatteryHideKey)) {
                var noBatShowToggle = new ControlCenterToggle(palette, dark, uiScale) {
                    Name = "NoBatteryVisibilityToggle",
                    Checked = !item.HiddenFromNoBatteryList
                };
                noBatShowToggle.Toggled += delegate {
                    bool nextHidden = !noBatShowToggle.Checked;
                    string prevSelected = selectedDeviceKey;
                    if (nextHidden && selectedDeviceKey == item.Key && !showHiddenNoBatteryDevices) selectedDeviceKey = null;
                    if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetNoBatteryDeviceHidden(p, item.NoBatteryHideKey, nextHidden); })) {
                        ShowNotice(nextHidden ? ("已隐藏「" + item.Name + "」，可随时在未读电量设备区恢复") : ("已恢复显示「" + item.Name + "」"));
                    } else {
                        selectedDeviceKey = prevSelected;
                        RebuildCurrentPage();
                    }
                };
                rows.Add(CreateSettingRow("在未读电量列表中显示", "关闭后不在控制中心列表展示此设备（如音响、拓展坞），不影响诊断导出", noBatShowToggle, true));
            }

            if (item.Unadapted == null) {
                var layoutCards = WirelessLayout.Build(owner, 0, 100000, true).All;
                var currentOrder = new List<string>();
                foreach (var c in layoutCards) {
                    if (c != null && c.Id != "empty") currentOrder.Add(c.Id);
                }
                int orderIdx = currentOrder.IndexOf(item.Key);
                if (orderIdx >= 0 && currentOrder.Count > 1) {
                    var orderBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                    var topBtn = CreateActionButton("置顶", delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.MoveDevice(p, item.Key, 0, currentOrder); })) {
                            ShowNotice("已将「" + item.Name + "」置顶");
                        }
                    });
                    topBtn.Name = "DeviceMoveTopButton";
                    topBtn.Enabled = orderIdx > 0;
                    topBtn.Margin = Sp(0, 0, 6, 0);

                    var upBtn = CreateActionButton("上移", delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.MoveDevice(p, item.Key, orderIdx - 1, currentOrder); })) {
                            ShowNotice("已将「" + item.Name + "」上移一位");
                        }
                    });
                    upBtn.Name = "DeviceMoveUpButton";
                    upBtn.Enabled = orderIdx > 0;
                    upBtn.Margin = Sp(0, 0, 6, 0);

                    var downBtn = CreateActionButton("下移", delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.MoveDevice(p, item.Key, orderIdx + 1, currentOrder); })) {
                            ShowNotice("已将「" + item.Name + "」下移一位");
                        }
                    });
                    downBtn.Name = "DeviceMoveDownButton";
                    downBtn.Enabled = orderIdx < currentOrder.Count - 1;
                    downBtn.Margin = Padding.Empty;

                    orderBtns.Controls.Add(topBtn);
                    orderBtns.Controls.Add(upBtn);
                    orderBtns.Controls.Add(downBtn);
                    orderBtns.PerformLayout();
                    var ordPrefSize = orderBtns.GetPreferredSize(Size.Empty);
                    orderBtns.Size = new Size(Math.Max(S(140), ordPrefSize.Width + S(4)), Math.Max(S(ControlCenterTokens.ButtonHeight), ordPrefSize.Height));
                    var orderRow = CreateSettingRow("主面板排序", "当前第 " + (orderIdx + 1) + " / " + currentOrder.Count + " 位，决定托盘弹出面板中的显示顺序", orderBtns, true);
                    orderRow.Name = "DeviceOrderRow";
                    rows.Add(orderRow);
                }
            }

            if (item.CanPinTray) {
                var pinToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "DevicePinTrayToggle", Checked = item.PinnedTray };
                pinToggle.Toggled += delegate {
                    bool nextPin = pinToggle.Checked;
                    UpdatePreferenceInPlace(delegate(AudioBindings p) { p.TrayDeviceId = nextPin ? item.Key : null; });
                };
                rows.Add(CreateSettingRow("固定为托盘图标", "主托盘图标始终显示这台设备的电量", pinToggle, true));
            }

            if (item.Capability == DeviceBatteryCapability.Supported) {
                int overrideVal = 0;
                string normKey = AudioBindings.NormalizeDevicePreferenceKey(item.Key);
                bool hasOverride = normKey != null && pref.DeviceThresholds != null && pref.DeviceThresholds.TryGetValue(normKey, out overrideVal);
                int thSel = !hasOverride ? 0 : (overrideVal == 10 ? 1 : overrideVal == 15 ? 2 : overrideVal == 20 ? 3 : overrideVal == 30 ? 4 : 5);
                var devThSeg = CreateSegmentedChoices(new[] { "跟随全局", "10%", "15%", "20%", "30%", "40%" }, thSel, delegate(int idx) {
                    if (!UpdatePreference(delegate(AudioBindings p) {
                        p.SetDeviceWarningThreshold(item.Key, idx == 0 ? (int?)null : (idx == 1 ? 10 : idx == 2 ? 15 : idx == 3 ? 20 : idx == 4 ? 30 : 40));
                    })) {
                        RebuildCurrentPage();
                    }
                });
                devThSeg.Name = "DeviceThresholdSegments";
                string threshDesc = hasOverride ? "已单独覆盖阈值" : "跟随全局（" + pref.WarningThreshold + "%）";
                if (item.Battery != null && item.Battery.SystemProvided) {
                    threshDesc += " · Windows 系统缓存电量暂不触发低电弹窗以防误报";
                }
                rows.Add(CreateSettingRow("低电量提醒阈值", threshDesc, devThSeg, true, false, 110));

                string muteLbl = owner.DeviceMuteLabel(item.Key);
                Control muteCtrl;
                if (!String.IsNullOrEmpty(muteLbl)) {
                    var unmuteBtn = CreateActionButton("取消静音", delegate {
                        if (DeviceSettings.Current.IsDeviceNotificationMuted(item.Key)) {
                            if (!UpdatePreference(delegate(AudioBindings p) { p.SetDeviceNotificationMuted(item.Key, false); })) return;
                            owner.UnmuteDeviceNotifications(item.Key);
                        } else {
                            owner.UnmuteDeviceNotifications(item.Key);
                            RebuildCurrentPage();
                        }
                        ShowNotice("已恢复「" + item.Name + "」的电量提醒");
                    });
                    unmuteBtn.Name = "DeviceMuteButton";
                    muteCtrl = unmuteBtn;
                } else {
                    var muteBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                    var mute1hBtn = CreateActionButton("静音 1 小时", delegate {
                        owner.MuteDeviceNotifications(item.Key, TimeSpan.FromHours(1));
                        ShowNotice("已静音「" + item.Name + "」提醒 1 小时");
                        RebuildCurrentPage();
                    });
                    mute1hBtn.Name = "DeviceMuteButton";
                    mute1hBtn.Margin = Sp(0, 0, 6, 0);
                    var mutePermBtn = CreateActionButton("永久静音", delegate {
                        if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceNotificationMuted(item.Key, true); })) {
                            ShowNotice("已永久静音「" + item.Name + "」的电量提醒");
                        }
                    });
                    mutePermBtn.Name = "DevicePermanentMuteButton";
                    mutePermBtn.Margin = Padding.Empty;
                    muteBtns.Controls.Add(mute1hBtn);
                    muteBtns.Controls.Add(mutePermBtn);
                    muteCtrl = muteBtns;
                }
                rows.Add(CreateSettingRow("单设备静音提醒", !String.IsNullOrEmpty(muteLbl) ? muteLbl : "可临时静音 1 小时或永久屏蔽该设备的电量通知", muteCtrl, true));
            }

            string verText = item.VerificationText ?? "";
            var verBadge = new ControlCenterBadge(verText, palette, dark, subFont, verText.Contains("A 级") ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted, false, true, uiScale);
            rows.Add(CreateSettingRow("适配验证", "设备电量协议的实机校验等级", verBadge, true));

            if (item.Capability == DeviceBatteryCapability.NoBatteryPlaceholder) {
                var quickFbBtn = CreateActionButton("一键反馈此设备", delegate { OpenDeviceQuickFeedback(item); });
                quickFbBtn.Name = "DeviceQuickFeedbackButton";
                rows.Add(CreateSettingRow("一键反馈此设备", "自动带入该设备型号、连接信息与脱敏适配资料，无需手动复制", quickFbBtn, true));
            }

            if (item.Capability == DeviceBatteryCapability.Supported && item.Card != null && item.Card.Device != null && verText.Contains("C 级")) {
                var fbBtn = CreateActionButton("一键带资料反馈", delegate {
                    owner.OpenFeedbackFromHost(this, true, copyText ?? ControlCenterTokens.SafeCopyToClipboard, openLink ?? ControlCenterTokens.SafeOpenWebUrl);
                });
                fbBtn.Name = "CGradePositiveFeedbackButton";
                rows.Add(CreateSettingRow("实机校验反馈", "实机电量准不准、充电亮不亮？一键附带脱敏适配资料反馈，助力完善适配", fbBtn, true));
            }

            if (item.CanStopFamily) {
                var stopBtn = CreateActionButton("停止读取…", delegate {
                    var confirm = MessageBox.Show(this, "停止读取后将不再向「" + item.Name + "」发送查询。\n之后可随时在「设置 → 已停止读取的设备」中恢复。", "停止读取此设备", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                    if (confirm != DialogResult.OK) return;
                    owner.StopFamilyDevice(item.Key, item.Name, delegate(bool ok, string msg) {
                        if (!IsDisposed) { ShowNotice(msg); RebuildCurrentPage(); }
                    });
                }, true);
                rows.Add(CreateSettingRow("停止读取此设备", "不再向它发送查询，可在「设置」里随时恢复", stopBtn, true));
            }

            for (int i = rows.Count - 1; i >= 0; i--) card.Controls.Add(rows[i]);
            card.Controls.Add(hero);
            return card;
        }

        Control CreateTwsBudsSection(WirelessBudsInfo buds) {
            var panel = new TableLayoutPanel {
                Name = "TwsBudsTriplePanel",
                Dock = DockStyle.Top,
                ColumnCount = 3,
                RowCount = 1,
                Height = S(78),
                BackColor = palette.Card,
                Padding = Sp(0, 8, 0, 8),
                Margin = Padding.Empty
            };
            for (int c = 0; c < 3; c++) panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            Func<string, int?, bool, bool, Control> makeTile = delegate(string label, int? pct, bool chg, bool inCase) {
                var tile = new Panel { Dock = DockStyle.Fill, BackColor = palette.RaisedSurface, Margin = Sp(4, 0, 4, 0) };
                tile.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(palette.Card);
                    float sc = uiScale;
                    var st = g.Save();
                    g.ScaleTransform(sc, sc);
                    try {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        float lw = tile.Width / sc, lh = tile.Height / sc;
                        var rect = new RectangleF(0.5f, 0.5f, Math.Max(10f, lw - 1f), Math.Max(10f, lh - 1f));
                        CompactRenderer.Fill(g, rect, palette.RaisedSurface, 8f);
                        bool dimmed = !pct.HasValue || inCase;
                        Color fgCol = dimmed ? secondary : palette.Foreground;
                        Color accentCol = !pct.HasValue ? palette.Muted : (chg ? ThemePalette.LevelColor(100, dark) : (inCase ? secondary : ThemePalette.LevelColor(pct, dark)));
                        string stateTag = chg ? " ⚡充电" : (inCase ? " · 入盒" : (!pct.HasValue ? " · 离线" : ""));
                        CompactRenderer.DrawLabel(g, label + stateTag, new RectangleF(8f, 6f, lw - 16f, 16f), 11f, false, dimmed ? secondary : palette.Muted, StringAlignment.Near);
                        CompactRenderer.DrawLabel(g, pct.HasValue ? (pct.Value + "%") : "--", new RectangleF(8f, 22f, lw - 16f, 24f), 17f, true, fgCol, StringAlignment.Near);
                        var bar = new RectangleF(8f, lh - 10f, Math.Max(12f, lw - 16f), 3.5f);
                        CompactRenderer.Fill(g, bar, palette.Track, 1.75f);
                        if (pct.HasValue && pct.Value > 0) {
                            float fw = bar.Width * Math.Max(0, Math.Min(100, pct.Value)) / 100f;
                            if (fw > 1f) CompactRenderer.Fill(g, new RectangleF(bar.X, bar.Y, fw, bar.Height), accentCol, 1.75f);
                        }
                    } finally { g.Restore(st); }
                };
                return tile;
            };
            panel.Controls.Add(makeTile("左耳 L", buds.Left, buds.LeftCharging, buds.LeftInCase), 0, 0);
            panel.Controls.Add(makeTile("右耳 R", buds.Right, buds.RightCharging, buds.RightInCase), 1, 0);
            panel.Controls.Add(makeTile("充电盒", buds.Case, buds.CaseCharging, false), 2, 0);
            return panel;
        }

        Control CreateBatteryHistorySection(ControlCenterDeviceItem item, BatteryRuntimeSummary estimate, int warningThreshold) {
            float secScale = uiScale;
            var section = new Panel {
                Name = "DeviceBatteryHistorySection",
                Dock = DockStyle.Top,
                Height = S(200),
                BackColor = palette.Card,
                Padding = Sp(10, 12, 10, 8)
            };
            section.Paint += delegate(object sender, PaintEventArgs e) {
                var g = e.Graphics;
                g.Clear(palette.Card);
                var st = g.Save();
                g.ScaleTransform(secScale, secScale);
                try {
                    float lw = section.Width / secScale;
                    using (var pen = new Pen(VisualDesign.HighContrast ? palette.Border : Color.FromArgb(dark ? 62 : 78, palette.Border), 1)) {
                        g.DrawLine(pen, 10, 0, Math.Max(10, lw - 10), 0);
                    }
                } finally { g.Restore(st); }
            };

            DateTime nowUtc = owner.ClockNow;
            int windowHours = historyShowWeek ? 168 : 24;
            long windowMs = (long)windowHours * 3600L * 1000L;
            var pts = owner.GetDeviceHistory(item.Key, windowHours);
            bool isCharging = item.Battery != null && item.Battery.Fresh && item.Battery.Charging;
            int? curPct = item.Battery != null && item.Battery.Fresh ? item.Battery.Percent : (int?)null;
            Color lineCol = isCharging
                ? ThemePalette.LevelColor(100, dark)
                : (curPct.HasValue ? ThemePalette.LevelColor(curPct, dark) : palette.Accent);
            var chart = new ControlCenterHistoryChart(palette, dark, uiScale, pts, windowMs, nowUtc, lineCol, warningThreshold) { Dock = DockStyle.Top };

            var head = new Panel { Dock = DockStyle.Top, Height = S(32), BackColor = palette.Card };
            var titleLbl = new Label { Text = "电量趋势与续航", Font = boldFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = true, Location = new Point(0, S(5)) };
            var rangeSeg = CreateSegmentedChoices(new[] { "24 小时", "7 天" }, historyShowWeek ? 1 : 0, delegate(int idx) {
                historyShowWeek = idx == 1;
                int nextHours = historyShowWeek ? 168 : 24;
                DateTime refreshNow = owner.ClockNow;
                var nextPts = owner.GetDeviceHistory(item.Key, nextHours);
                chart.SetData(nextPts, nextHours, refreshNow, curPct, isCharging, warningThreshold);
            });
            rangeSeg.Name = "HistoryRangeSegments";
            rangeSeg.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            head.Controls.Add(titleLbl);
            head.Controls.Add(rangeSeg);
            Action placeHead = delegate {
                if (head.ClientSize.Width > 0) rangeSeg.Location = new Point(Math.Max(S(120), head.ClientSize.Width - rangeSeg.Width), S(1));
            };
            head.Resize += delegate { placeHead(); };
            placeHead();

            bool dailyEffective = estimate.EffectiveMode == BatteryEstimate.ModeDaily;
            string remPrefix = dailyEffective ? "日常续航：" : "连续续航：";
            string ratePrefix = dailyEffective ? "日均耗电：" : "耗电：";
            string remVal = isCharging ? "充电中" : BatteryEstimate.FormatSummaryRemaining(estimate);
            string rateVal = BatteryEstimate.FormatSummaryDrainRate(estimate);
            string chgVal = estimate.LastChargedUtc.HasValue ? BatteryEstimate.FormatTimeAgo(estimate.LastChargedUtc.Value, nowUtc) : "暂无";
            var statsLbl = new Label {
                Name = "DeviceBatteryHistoryStats",
                Dock = DockStyle.Top,
                Height = S(22),
                Text = remPrefix + remVal + "  ·  " + ratePrefix + rateVal + "  ·  上次充电：" + chgVal,
                Font = subFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };

            section.Controls.Add(statsLbl);
            section.Controls.Add(chart);
            section.Controls.Add(head);
            return section;
        }

        internal void OpenCustomCardImageFlow(ControlCenterDeviceItem item, string droppedSourcePath, bool adjustExisting) {
            if (item == null || closing || IsDisposed) return;
            var pref = DeviceSettings.Current;
            string partnerKey = DeviceMergeHelper.PartnerId(pref, item.Key);
            string existingPath = CustomDeviceCardImageStore.ResolveCardImagePath(pref, item.Key);
            string existingOwnerKey = !String.IsNullOrEmpty(pref.CustomCardImageForDevice(item.Key))
                ? item.Key
                : (!String.IsNullOrEmpty(partnerKey) && !String.IsNullOrEmpty(pref.CustomCardImageForDevice(partnerKey)) ? partnerKey : item.Key);

            string sourcePath = droppedSourcePath;
            bool isAdjust = adjustExisting && !String.IsNullOrEmpty(existingPath) && String.IsNullOrEmpty(sourcePath);
            if (!isAdjust && String.IsNullOrEmpty(sourcePath)) {
                using (var dlgFile = new OpenFileDialog()) {
                    dlgFile.Title = Localization.T("card_img.dialog.title", "选择设备卡片图片（.png / .jpg / .bmp）");
                    dlgFile.Filter = Localization.T("card_img.dialog.filter", "图片文件 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp");
                    dlgFile.CheckFileExists = true;
                    dlgFile.Multiselect = false;
                    if (dlgFile.ShowDialog(this) != DialogResult.OK) return;
                    if (closing || IsDisposed) return;
                    sourcePath = dlgFile.FileName;
                }
            }

            Bitmap initialBmp;
            bool initialTrans;
            string err;
            bool ok = isAdjust
                ? CustomDeviceCardImageStore.TryLoadManagedForPreview(existingPath, out initialBmp, out initialTrans, out err)
                : CustomDeviceCardImageStore.TryPreparePreview(sourcePath, out initialBmp, out initialTrans, out err);
            if (!ok || initialBmp == null) {
                if (initialBmp != null) initialBmp.Dispose();
                ShowNotice(err ?? Localization.T("card_img.err.corrupt", "图片文件已损坏或格式无效"));
                return;
            }

            string initialFit = isAdjust
                ? (CustomDeviceCardImageStore.ResolveCardImageFit(pref, item.Key) ?? (initialTrans ? "contain" : "cover"))
                : (initialTrans ? "contain" : "cover");

            using (var previewDlg = new CustomCardImagePreviewDialog(
                item,
                palette,
                dark,
                uiScale,
                pref.EffectiveWarningThreshold(item.Key),
                owner.EstimatedRemainingText(item.Key, item.Battery, false),
                owner.DeviceMuteLabel(item.Key),
                owner.GetDeviceHistory(item.Key, 24),
                owner.ClockNow,
                initialBmp,
                initialTrans,
                initialFit,
                true,
                null,
                !String.IsNullOrEmpty(existingPath),
                pref.ThemeStyle ?? "ocean",
                OpenDiagnosticLinkSafely)) {
                if (previewDlg.ShowDialog(this) != DialogResult.OK) return;
                if (closing || IsDisposed) return;
                if (previewDlg.ResetRequested) {
                    ResetCustomCardImageForDevice(item);
                    return;
                }
                ApplyCustomCardImageResult(item, previewDlg.PreparedBitmap, previewDlg.SelectedFit, !isAdjust || previewDlg.ImageChanged, existingOwnerKey);
            }
        }

        internal bool ResetCustomCardImageForDevice(ControlCenterDeviceItem item) {
            if (item == null) return false;
            string existingCardImage = CustomDeviceCardImageStore.ResolveCardImagePath(DeviceSettings.Current, item.Key);
            if (!String.IsNullOrEmpty(existingCardImage)) {
                CustomDeviceCardImageStore.InvalidatePath(existingCardImage);
            }
            if (!UpdatePreference(delegate(AudioBindings p) {
                string partnerKey = DeviceMergeHelper.PartnerId(p, item.Key);
                p.SetDeviceCustomCardImage(item.Key, null);
                if (!String.IsNullOrEmpty(partnerKey)) p.SetDeviceCustomCardImage(partnerKey, null);
            })) {
                return false;
            }
            if (!String.IsNullOrEmpty(existingCardImage)) {
                CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(existingCardImage, DeviceSettings.Current);
            }
            ShowNotice(Localization.Format("menu.custom_card_image.reset_done", "已恢复「{0}」的默认卡片样式", item.Name));
            return true;
        }

        internal bool ApplyCustomCardImageResult(ControlCenterDeviceItem item, Bitmap preparedBitmap, string selectedFit, bool importBitmap, string existingOwnerKey) {
            if (item == null) return false;
            var pref = DeviceSettings.Current;
            string partnerKey = DeviceMergeHelper.PartnerId(pref, item.Key);
            string prevImg = CustomDeviceCardImageStore.ResolveCardImagePath(pref, item.Key);
            if (importBitmap) {
                string managedPath, importErr;
                if (!CustomDeviceCardImageStore.ImportPreparedBitmapForDevice(item.Key, preparedBitmap, out managedPath, out importErr)) {
                    ShowNotice(importErr ?? Localization.T("card_img.err.read", "无法读取所选设备图片"));
                    return false;
                }
                if (UpdatePreference(delegate(AudioBindings p) {
                    if (!String.IsNullOrEmpty(partnerKey)) p.SetDeviceCustomCardImage(partnerKey, null);
                    p.SetDeviceCustomCardImage(item.Key, managedPath);
                    p.SetDeviceCustomCardImageFit(item.Key, selectedFit);
                })) {
                    if (!String.IsNullOrEmpty(prevImg) && !String.Equals(prevImg, managedPath, StringComparison.OrdinalIgnoreCase)) {
                        CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(prevImg, DeviceSettings.Current);
                    }
                    ShowNotice(Localization.Format("menu.custom_card_image.applied", "已为「{0}」设置自定义设备图片", item.Name));
                    return true;
                }
                CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(managedPath, DeviceSettings.Current);
                return false;
            }
            string targetOwner = !String.IsNullOrEmpty(existingOwnerKey) ? existingOwnerKey : item.Key;
            if (UpdatePreference(delegate(AudioBindings p) { p.SetDeviceCustomCardImageFit(targetOwner, selectedFit); })) {
                ShowNotice(Localization.Format("menu.custom_card_image.applied", "已为「{0}」设置自定义设备图片", item.Name));
                return true;
            }
            return false;
        }

    }
}
