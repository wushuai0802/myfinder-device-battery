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
                ClearUsbLinkCache();
                owner.RefreshBattery(true);
                ShowNotice(Localization.T("devices.refresh_notice", "正在刷新全部设备电量…"));
            }, false, false, "refresh");

            var root = CreatePageRoot(
                Localization.T("devices.title", "设备"),
                Localization.T("devices.subtitle", "查看外设电量、续航趋势与快捷设置"),
                refreshBtn);
            WireInputHighlight(root);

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
                    ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : (dark ? ThemePalette.LevelColor(35, true) : Color.FromArgb(0xB4, 0x53, 0x09)),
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
            // Seamless upgrade inheritance: if a Showcase USB device is now online as an adapted battery device,
            // carry over its custom card photo and fit mode once so the user never loses their setup photo.
            TryInheritMatchedShowcaseImages(pref);
            if (items.Count == 0) {
                var emptyCard = CreateCard(new Padding(24));
                emptyCard.Dock = DockStyle.Top;
                emptyCard.Controls.Add(new Label {
                    Text = "当前尚未检测到外设。连接无线接收器、蓝牙或有线设备后，点右上角“刷新电量”即可显示；也可以点击下方「添加展示卡」打造你的设备墙。",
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
                var emptyAddShowcaseBtn = CreateActionButton("添加展示卡", delegate { OpenAddShowcaseDialog(); }, true, false, "plus");
                emptyAddShowcaseBtn.Name = "EmptyAddShowcaseButton";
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
                emptyActions.Controls.Add(emptyAddShowcaseBtn);
                emptyActions.Controls.Add(emptyExportBtn);
                emptyActions.Controls.Add(emptyCompatBtn);
                emptyCard.Controls.Add(emptyActions);
                root.Controls.Add(emptyCard);
                root.Controls.SetChildIndex(emptyCard, 0);
                return root;
            }

            var liveLayoutForMerge = WirelessLayout.Build(owner, 0, 100000, false);
            var mergeCandidatesOnly = liveLayoutForMerge.All.FindAll(delegate(WirelessCard c) {
                return c != null && !c.ShowcaseAudio && !AudioBindings.IsShowcaseDeviceKey(c.Id);
            });
            var dupSuggestion = DeviceMergeHelper.FindDuplicateDevicePair(mergeCandidatesOnly, pref);
            if (dupSuggestion != null) {
                var mergeBanner = CreateCard(new Padding(14, 10, 14, 10));
                mergeBanner.Name = "DuplicateMergeHintBanner";
                mergeBanner.Dock = DockStyle.Top;
                string mbHeadline = dupSuggestion.BothOnline
                    ? ("检测到两个同名在线连接（" + dupSuggestion.PrimaryName + " / " + dupSuggestion.SecondaryName + "）")
                    : ("检测到同一设备的双连接缓存（" + dupSuggestion.PrimaryName + " · 在线 / " + dupSuggestion.SecondaryName + " · 离线）");
                var mbTitle = new Label {
                    Text = mbHeadline,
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
            if (urgentSort && supportedAll.Count > 1) {
                var batteryPart = supportedAll.FindAll(delegate(ControlCenterDeviceItem it) { return !it.IsShowcase; });
                var showcasePart = supportedAll.FindAll(delegate(ControlCenterDeviceItem it) { return it.IsShowcase; });
                batteryPart = SortDevicesByUrgency(batteryPart);
                showcasePart = ApplyManualDeviceOrder(showcasePart, pref.DeviceOrder);
                supportedAll = new List<ControlCenterDeviceItem>(batteryPart.Count + showcasePart.Count);
                supportedAll.AddRange(batteryPart);
                supportedAll.AddRange(showcasePart);
            } else if (supportedAll.Count > 1) {
                supportedAll = ApplyManualDeviceOrder(supportedAll, pref.DeviceOrder);
            }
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
            int batteryCount = 0, showcaseCount = 0, chargingCount = 0, lowCount = 0, onlineCount = 0;
            foreach (var it in displaySupported) {
                if (it.IsShowcase) {
                    showcaseCount++;
                    continue;
                }
                batteryCount++;
                if (it.Battery != null && it.Battery.Fresh) {
                    onlineCount++;
                    if (it.Battery.Charging) chargingCount++;
                    else if (ThemePalette.IsLow(it.Battery, pref.EffectiveWarningThreshold(it.Key))) lowCount++;
                }
            }
            var summaryParts = new List<string>();
            if (batteryCount > 0) summaryParts.Add(batteryCount + " 台设备");
            if (showcaseCount > 0) summaryParts.Add(showcaseCount + " 张展示卡");
            if (batteryCount == 0 && showcaseCount == 0) summaryParts.Add("0 台设备");
            if (chargingCount > 0) summaryParts.Add(chargingCount + " 台充电中");
            if (lowCount > 0) summaryParts.Add(lowCount + " 台低电量");
            else if (onlineCount > 0 && onlineCount < batteryCount) summaryParts.Add(onlineCount + " 台在线");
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
                    if (toggled.IsShowcase) {
                        DeviceSettings.SetShowcaseDeviceHidden(p, toggled.Key, nextHidden);
                    } else {
                        DeviceSettings.SetDeviceHidden(p, toggled.Key, nextHidden);
                    }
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

            var toolbar = new BufferedPanel {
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

            var addShowcaseBtn = CreateActionButton(Localization.T("devices.showcase.add_btn", "添加展示卡"), delegate {
                OpenAddShowcaseDialog();
            }, false, false, "plus");
            addShowcaseBtn.Name = "AddShowcaseDeviceButton";
            addShowcaseBtn.Location = new Point(sortSeg.Right + S(10), S(1));

            var posterBtn = CreateActionButton("桌搭海报", delegate {
                OpenDeskSetupPosterDialog(displaySupported);
            }, false, false, "sparkles");
            posterBtn.Name = "DeskSetupPosterButton";
            posterBtn.Location = new Point(addShowcaseBtn.Right + S(8), S(1));

            var matchPackBtn = CreateActionButton("素材包匹配", delegate {
                OpenCardImageBatchMatchFlow();
            });
            matchPackBtn.Name = "BatchMatchCardImagesButton";
            matchPackBtn.Location = new Point(posterBtn.Right + S(8), S(1));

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
            toolbar.Controls.Add(addShowcaseBtn);
            toolbar.Controls.Add(posterBtn);
            toolbar.Controls.Add(matchPackBtn);
            toolbar.Controls.Add(summaryLbl);
            Action layoutToolbar = delegate {
                int cw = toolbar.ClientSize.Width;
                if (cw <= 0) return;
                int maxBtnH = Math.Max(viewSeg.Height, Math.Max(sortSeg.Height, Math.Max(addShowcaseBtn.Height, Math.Max(posterBtn.Height, matchPackBtn.Height))));
                int minBarH = Math.Max(S(42), maxBtnH + S(10));
                if (toolbar.Height != minBarH) toolbar.Height = minBarH;
                int rowH = Math.Max(maxBtnH, toolbar.Height - S(10));
                viewSeg.Location = new Point(0, Math.Max(0, (rowH - viewSeg.Height) / 2));
                sortSeg.Location = new Point(viewSeg.Right + S(10), Math.Max(0, (rowH - sortSeg.Height) / 2));
                addShowcaseBtn.Location = new Point(sortSeg.Right + S(10), Math.Max(0, (rowH - addShowcaseBtn.Height) / 2));
                int sumW = Math.Max(summaryLbl.Width, summaryLbl.GetPreferredSize(Size.Empty).Width);
                int reservedRight = toggleHiddenDevBtn != null
                    ? (Math.Max(toggleHiddenDevBtn.Width, toggleHiddenDevBtn.GetPreferredSize(Size.Empty).Width) + S(12))
                    : 0;
                int availForLeftOptional = Math.Max(0, cw - reservedRight);
                bool showPosterBtn = availForLeftOptional >= addShowcaseBtn.Right + S(8) + posterBtn.Width;
                posterBtn.Visible = showPosterBtn;
                posterBtn.Location = new Point(addShowcaseBtn.Right + S(8), Math.Max(0, (rowH - posterBtn.Height) / 2));
                int afterPoster = showPosterBtn ? posterBtn.Right : addShowcaseBtn.Right;
                bool showMatchBtn = showPosterBtn && availForLeftOptional >= afterPoster + S(8) + matchPackBtn.Width;
                matchPackBtn.Visible = showMatchBtn;
                matchPackBtn.Location = new Point(afterPoster + S(8), Math.Max(0, (rowH - matchPackBtn.Height) / 2));
                int leftEnd = (showMatchBtn ? matchPackBtn.Right : afterPoster) + S(12);
                int sumY = Math.Max(0, (rowH - summaryLbl.Height) / 2);
                if (toggleHiddenDevBtn != null) {
                    int togW = Math.Max(toggleHiddenDevBtn.Width, toggleHiddenDevBtn.GetPreferredSize(Size.Empty).Width);
                    int togY = Math.Max(0, (rowH - toggleHiddenDevBtn.Height) / 2);
                    bool fitsBoth = cw - leftEnd >= togW + S(12) + sumW;
                    bool fitsBtn = cw - leftEnd >= togW;
                    toggleHiddenDevBtn.Visible = fitsBtn;
                    summaryLbl.Visible = fitsBoth;
                    if (fitsBoth) {
                        summaryLbl.Location = new Point(cw - sumW, sumY);
                        toggleHiddenDevBtn.Location = new Point(Math.Max(leftEnd, summaryLbl.Left - S(12) - togW), togY);
                    } else if (fitsBtn) {
                        toggleHiddenDevBtn.Location = new Point(cw - togW, togY);
                    }
                } else {
                    bool fitsRight = cw - leftEnd >= sumW;
                    summaryLbl.Visible = fitsRight;
                    if (fitsRight) summaryLbl.Location = new Point(cw - sumW, sumY);
                }
                toolbar.Invalidate(true);
            };
            toolbar.Resize += delegate { layoutToolbar(); };
            root.Controls.Add(toolbar);
            root.Controls.SetChildIndex(toolbar, 0);
            layoutToolbar();

            if (overviewMode) {
                if (displaySupported.Count > 0) {
                    var overviewWrap = new BufferedPanel {
                        Name = "DevicesOverviewGrid",
                        Dock = DockStyle.Top,
                        AutoSize = false,
                        BackColor = palette.WindowBackground,
                        Padding = Sp(0, 2, 0, 8),
                        Margin = Padding.Empty
                    };
                    var cards = new List<ControlCenterOverviewCard>();
                    var cardSlots = new List<KeyValuePair<SpringChannel, SpringChannel>>();
                    var slotSeeded = new List<bool>();
                    var dragSpring = new SpringParams(340f, 0.86f, 0.35f, 0.5f);
                    var dropSlotX = new SpringChannel(0f, dragSpring);
                    var dropSlotY = new SpringChannel(0f, dragSpring);
                    object dragAnimHandle = null;
                    int gridCols = 1;
                    int gridCardW = S(210);
                    int gridCardH = S(228);
                    int gridGap = S(12);
                    int padLeftWrap = overviewWrap.Padding.Left;
                    int padTopWrap = overviewWrap.Padding.Top;

                    // Pointer-capture card drag-reorder state (never uses OLE DoDragDrop so FileDrop photo import stays 100% conflict-free)
                    ControlCenterOverviewCard draggedCard = null;
                    int dragOriginIdx = -1;
                    DragCardPreviewWindow dragPreview = null;
                    int dragTargetSlot = -1;
                    bool dropSlotVisible = false;

                    Func<int, Rectangle> slotRectAt = delegate(int slotIdx) {
                        int safe = Math.Max(0, slotIdx);
                        int row = safe / Math.Max(1, gridCols);
                        int col = safe % Math.Max(1, gridCols);
                        return new Rectangle(padLeftWrap + col * (gridCardW + gridGap), padTopWrap + row * (gridCardH + gridGap), gridCardW, gridCardH);
                    };

                    Action stopDragAnim = delegate {
                        if (dragAnimHandle != null) {
                            SharedMotionDriver.Unsubscribe(dragAnimHandle);
                            dragAnimHandle = null;
                        }
                    };

                    Action ensureDragAnim = delegate {
                        if (dragAnimHandle != null || overviewWrap.IsDisposed) return;
                        dragAnimHandle = SharedMotionDriver.Subscribe(delegate(float dt) {
                            if (IsDisposed || Disposing || closing || overviewWrap.IsDisposed) {
                                dragAnimHandle = null;
                                return false;
                            }
                            bool alive = dropSlotX.Step(dt) | dropSlotY.Step(dt);
                            for (int i = 0; i < cards.Count; i++) {
                                var c = cards[i];
                                if (c == null || c.IsDisposed || c == draggedCard) continue;
                                var sp = cardSlots[i];
                                bool sx = sp.Key.Step(dt);
                                bool sy = sp.Value.Step(dt);
                                if (sx || sy) {
                                    var nextLoc = new Point((int)Math.Round(sp.Key.Value), (int)Math.Round(sp.Value.Value));
                                    if (c.Location != nextLoc) c.Location = nextLoc;
                                    alive = true;
                                }
                            }
                            if (dropSlotVisible) overviewWrap.Invalidate();
                            if (!alive) dragAnimHandle = null;
                            return alive;
                        });
                    };

                    Action<int> applyDisplacement = delegate(int targetSlot) {
                        bool anim = SharedMotionDriver.MotionEnabled && overviewWrap.IsHandleCreated && overviewWrap.Visible;
                        int visIdx = 0;
                        for (int i = 0; i < cards.Count; i++) {
                            if (i == dragOriginIdx) continue;
                            int destSlot = visIdx < targetSlot ? visIdx : (visIdx + 1);
                            visIdx++;
                            var r = slotRectAt(destSlot);
                            var sp = cardSlots[i];
                            if (!slotSeeded[i]) {
                                sp.Key.Snap(cards[i].Left);
                                sp.Value.Snap(cards[i].Top);
                                slotSeeded[i] = true;
                            }
                            if (anim) {
                                sp.Key.SetTarget(r.X, true);
                                sp.Value.SetTarget(r.Y, true);
                            } else {
                                sp.Key.Snap(r.X);
                                sp.Value.Snap(r.Y);
                                cards[i].Location = r.Location;
                            }
                        }
                        var tr = slotRectAt(targetSlot);
                        if (anim) {
                            dropSlotX.SetTarget(tr.X, true);
                            dropSlotY.SetTarget(tr.Y, true);
                            ensureDragAnim();
                        } else {
                            dropSlotX.Snap(tr.X);
                            dropSlotY.Snap(tr.Y);
                        }
                        overviewWrap.Invalidate();
                    };

                    Action cleanupDrag = delegate {
                        cardDragActive = false;
                        cancelActiveCardDrag = null;
                        stopDragAnim();
                        dropSlotVisible = false;
                        if (draggedCard != null) {
                            if (!draggedCard.IsDisposed) {
                                draggedCard.IsDragSource = false;
                                draggedCard.Visible = true;
                            }
                            draggedCard = null;
                        }
                        for (int i = 0; i < cards.Count; i++) {
                            if (cards[i] == null || cards[i].IsDisposed) continue;
                            var r = slotRectAt(i);
                            cardSlots[i].Key.Snap(r.X);
                            cardSlots[i].Value.Snap(r.Y);
                            slotSeeded[i] = true;
                            if (cards[i].Bounds != r) cards[i].Bounds = r;
                        }
                        if (dragPreview != null) {
                            try { dragPreview.Close(); } catch (Exception ex) { SafeDiagnostic.Transition("drag_sort", "close_preview:" + ex.GetType().Name); }
                            try { dragPreview.Dispose(); } catch (Exception ex) { SafeDiagnostic.Transition("drag_sort", "dispose_preview:" + ex.GetType().Name); }
                            dragPreview = null;
                        }
                        dragOriginIdx = -1;
                        dragTargetSlot = -1;
                        if (!overviewWrap.IsDisposed) {
                            overviewWrap.Capture = false;
                            overviewWrap.Invalidate();
                        }
                    };

                    Func<Point, int> computeTargetSlot = delegate(Point gridPt) {
                        if (cards.Count <= 1) return 0;
                        int stepX = Math.Max(1, gridCardW + gridGap);
                        int stepY = Math.Max(1, gridCardH + gridGap);
                        int rowsTotal = Math.Max(1, (cards.Count + gridCols - 1) / gridCols);
                        int relX = Math.Max(0, gridPt.X - padLeftWrap);
                        int relY = Math.Max(0, gridPt.Y - padTopWrap);
                        int col = Math.Max(0, Math.Min(gridCols - 1, relX / stepX));
                        int row = Math.Max(0, Math.Min(rowsTotal - 1, relY / stepY));
                        int candidate = Math.Max(0, Math.Min(cards.Count - 1, row * gridCols + col));
                        if (dragTargetSlot >= 0 && candidate != dragTargetSlot) {
                            // Subtle deadzone prevents rapid oscillation right on card boundaries
                            var candRect = slotRectAt(candidate);
                            int hx = Math.Min(S(14), gridCardW / 8);
                            int hy = Math.Min(S(14), gridCardH / 8);
                            if (gridPt.X >= candRect.Left - hx && gridPt.X <= candRect.Right + hx &&
                                gridPt.Y >= candRect.Top - hy && gridPt.Y <= candRect.Bottom + hy) {
                                int dx = Math.Abs(gridPt.X - (candRect.Left + candRect.Width / 2));
                                int dy = Math.Abs(gridPt.Y - (candRect.Top + candRect.Height / 2));
                                var curRect = slotRectAt(dragTargetSlot);
                                int cdx = Math.Abs(gridPt.X - (curRect.Left + curRect.Width / 2));
                                int cdy = Math.Abs(gridPt.Y - (curRect.Top + curRect.Height / 2));
                                if (dx + dy > cdx + cdy - S(16)) return dragTargetSlot;
                            }
                        }
                        return candidate;
                    };

                    overviewWrap.Paint += delegate(object sender, PaintEventArgs e) {
                        if (!dropSlotVisible || draggedCard == null) return;
                        var g = e.Graphics;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        var sr = new RectangleF(dropSlotX.Value + 2f, dropSlotY.Value + 2f, Math.Max(S(40), gridCardW - 4f), Math.Max(S(40), gridCardH - 4f));
                        Color accentCol = VisualDesign.HighContrast ? SystemColors.Highlight : palette.Accent;
                        Color slotFill = VisualDesign.HighContrast ? SystemColors.Window : Color.FromArgb(dark ? 24 : 15, accentCol);
                        CompactRenderer.Fill(g, sr, slotFill, S(12));
                        using (var path = VisualDesign.RoundRect(sr.X, sr.Y, sr.Width, sr.Height, S(12)))
                        using (var pen = new Pen(Color.FromArgb(dark ? 150 : 120, accentCol), Math.Max(1.2f, 1.4f * uiScale)) { DashPattern = new[] { 5f, 4f } }) {
                            g.DrawPath(pen, path);
                        }
                        using (CompactRenderer.BeginControlTextSurface(g)) {
                            Color hintCol = VisualDesign.HighContrast ? SystemColors.WindowText : Color.FromArgb(dark ? 190 : 170, accentCol);
                            CompactRenderer.DrawLabel(g, "松开放置到此处", sr, 12f * uiScale, false, hintCol, StringAlignment.Center);
                        }
                    };
                    overviewWrap.MouseMove += delegate(object sender, MouseEventArgs e) {
                        if (draggedCard == null) return;
                        Point screenPt = overviewWrap.PointToScreen(e.Location);
                        if (dragPreview != null && !dragPreview.IsDisposed) dragPreview.MoveTo(screenPt);
                        int nextSlot = computeTargetSlot(e.Location);
                        if (nextSlot != dragTargetSlot) {
                            dragTargetSlot = nextSlot;
                            applyDisplacement(nextSlot);
                        }
                    };
                    overviewWrap.MouseUp += delegate(object sender, MouseEventArgs e) {
                        if (draggedCard == null) return;
                        string draggedKey = draggedCard.Name.StartsWith("OverviewCard-", StringComparison.Ordinal)
                            ? draggedCard.Name.Substring("OverviewCard-".Length)
                            : null;
                        int originIdx = dragOriginIdx;
                        int slot = dragTargetSlot;
                        cleanupDrag();
                        if (e.Button != MouseButtons.Left || String.IsNullOrEmpty(draggedKey) || originIdx < 0 || slot < 0 || cards.Count < 2) {
                            if (deferredDataRefresh && !closing && !IsDisposed) RefreshData();
                            return;
                        }
                        var visibleKeys = new List<string>(cards.Count);
                        for (int i = 0; i < displaySupported.Count; i++) visibleKeys.Add(displaySupported[i].Key);
                        int insertSlot = slot > originIdx ? (slot + 1) : slot;
                        bool wasUrgent = String.Equals(DeviceSettings.Current.DeviceSortMode, "urgent", StringComparison.OrdinalIgnoreCase);
                        var nextOrder = ReorderDeviceKeys(visibleKeys, DeviceSettings.Current.DeviceOrder, draggedKey, insertSlot);
                        bool orderChanged = !AreKeyListsEqual(visibleKeys, nextOrder.FindAll(delegate(string k) { return visibleKeys.Contains(k); }));
                        if (!orderChanged && !wasUrgent) return;
                        if (UpdatePreference(delegate(AudioBindings p) {
                            p.DeviceOrder = nextOrder;
                            p.DeviceSortMode = "manual";
                        })) {
                            ShowNotice(wasUrgent ? "已按拖拽顺序切换为手动排序" : "已调整设备卡片顺序", ControlCenterToastTone.Success);
                        }
                    };
                    overviewWrap.MouseCaptureChanged += delegate {
                        if (draggedCard != null) {
                            cleanupDrag();
                            if (deferredDataRefresh && !closing && !IsDisposed) RefreshData();
                        }
                    };
                    overviewWrap.KeyDown += delegate(object sender, KeyEventArgs e) {
                        if (e.KeyCode == Keys.Escape && draggedCard != null) {
                            e.Handled = true;
                            cleanupDrag();
                            if (deferredDataRefresh && !closing && !IsDisposed) RefreshData();
                        }
                    };
                    overviewWrap.Disposed += delegate { cleanupDrag(); };

                    DateTime nowUtc = owner.ClockNow;
                    foreach (var it in displaySupported) {
                        var spark = it.IsShowcase ? null : owner.GetDeviceHistory(it.Key, 24);
                        string eta = it.IsShowcase ? null : owner.EstimatedRemainingText(it.Key, it.Battery, false);
                        string muteLbl = it.IsShowcase ? null : owner.DeviceMuteLabel(it.Key);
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
                        cardCtrl.AudioPrimaryClicked += delegate(ControlCenterDeviceItem scItem) {
                            TriggerShowcasePrimaryAudio(scItem);
                        };
                        cardCtrl.AudioSecondaryClicked += delegate(ControlCenterDeviceItem scItem) {
                            TriggerShowcaseMicMute(scItem);
                        };
                        if (displaySupported.Count >= 2) {
                            var capturedCard = cardCtrl;
                            cardCtrl.DragSortStarted += delegate(object sender, MouseEventArgs e) {
                                if (draggedCard != null || closing || IsDisposed || overviewWrap.IsDisposed) return;
                                int idxFound = cards.IndexOf(capturedCard);
                                if (idxFound < 0) return;
                                cardDragActive = true;
                                cancelActiveCardDrag = delegate {
                                    cleanupDrag();
                                    if (deferredDataRefresh && !closing && !IsDisposed) RefreshData();
                                };
                                draggedCard = capturedCard;
                                dragOriginIdx = idxFound;
                                dragTargetSlot = idxFound;
                                try {
                                    dragPreview = new DragCardPreviewWindow(capturedCard, e.Location);
                                    dragPreview.ShowAt(capturedCard.PointToScreen(e.Location));
                                } catch (Exception ex) {
                                    SafeDiagnostic.Transition("drag_sort", "create_preview:" + ex.GetType().Name);
                                    dragPreview = null;
                                }
                                var originRect = slotRectAt(idxFound);
                                dropSlotX.Snap(originRect.X);
                                dropSlotY.Snap(originRect.Y);
                                dropSlotVisible = true;
                                capturedCard.IsDragSource = true;
                                capturedCard.Visible = false;
                                applyDisplacement(idxFound);
                                overviewWrap.Capture = true;
                                overviewWrap.Invalidate();
                            };
                        }
                        cards.Add(cardCtrl);
                        cardSlots.Add(new KeyValuePair<SpringChannel, SpringChannel>(new SpringChannel(0f, dragSpring), new SpringChannel(0f, dragSpring)));
                        slotSeeded.Add(false);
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
                            gridGap = S(12);
                            int minCardW = S(210);
                            gridCols = Math.Max(1, Math.Min(4, (innerW + gridGap) / Math.Max(1, minCardW + gridGap)));
                            gridCardW = Math.Max(minCardW, (innerW - (gridCols - 1) * gridGap) / gridCols);
                            gridCardH = S(228);
                            padLeftWrap = overviewWrap.Padding.Left;
                            padTopWrap = overviewWrap.Padding.Top;
                            overviewWrap.SuspendLayout();
                            try {
                                for (int i = 0; i < cards.Count; i++) {
                                    var r = slotRectAt(i);
                                    if (draggedCard == null) {
                                        if (cards[i].Bounds != r) cards[i].Bounds = r;
                                        cardSlots[i].Key.Snap(r.X);
                                        cardSlots[i].Value.Snap(r.Y);
                                        slotSeeded[i] = true;
                                    } else {
                                        if (cards[i].Size != r.Size) cards[i].Size = r.Size;
                                    }
                                }
                            } finally {
                                overviewWrap.ResumeLayout(false);
                            }
                            int rowsCount = Math.Max(1, (cards.Count + gridCols - 1) / gridCols);
                            int desiredH = overviewWrap.Padding.Vertical + rowsCount * gridCardH + Math.Max(0, rowsCount - 1) * gridGap + S(4);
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
                        var alreadyShowcase = detailTarget.Unadapted != null
                            ? DeviceSettings.FindShowcaseByVidPid(pref, detailTarget.Unadapted.VendorId, detailTarget.Unadapted.ProductId)
                            : null;
                        var inAddWallBtn = CreateActionButton(alreadyShowcase != null ? "已在设备墙" : "加入设备墙", delegate {
                            if (detailTarget.Unadapted != null) AddUnadaptedToShowcase(detailTarget.Unadapted);
                        }, alreadyShowcase == null, false, alreadyShowcase == null ? "plus" : "check");
                        inAddWallBtn.Name = "AddToShowcaseButton";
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
                        inlineDetailPanel.Controls.Add(inAddWallBtn);
                        inlineDetailPanel.Controls.Add(inFeedbackBtn);
                        inlineDetailPanel.Controls.Add(inCloseBtn);
                        inlineDetailPanel.Controls.Add(inMoreBtn);

                        layoutInlineDetail = delegate(int availWidth) {
                            if (inlineDetailPanel == null || inlineDetailPanel.IsDisposed) return;
                            int pw = Math.Max(S(240), availWidth);
                            int padX = S(12), padY = S(10);
                            bool wide = pw >= S(820);
                            if (wide) {
                                int rightW = inMoreBtn.Width + S(6) + inCloseBtn.Width + S(8) + inFeedbackBtn.Width + S(8) + inAddWallBtn.Width + S(10) + inToggle.Width + S(8) + inToggleLbl.PreferredWidth;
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
                                inAddWallBtn.Location = new Point(inFeedbackBtn.Left - S(8) - inAddWallBtn.Width, midY - inAddWallBtn.Height / 2);
                                inToggle.Location = new Point(inAddWallBtn.Left - S(10) - inToggle.Width, midY - inToggle.Height / 2);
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
                                int rowY2 = rowY + inToggle.Height + S(8);
                                inAddWallBtn.Location = new Point(padX, rowY2);
                                inFeedbackBtn.Location = new Point(inAddWallBtn.Right + S(8), rowY2);
                                int bottomEdge = Math.Max(inAddWallBtn.Bottom, inFeedbackBtn.Bottom);
                                int totalH = Math.Max(bottomEdge + padY, S(108));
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
                Text = "欢迎使用 MyFinder · 3 步快速打造外设电量中心",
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
                Text = "① 连接接收器/蓝牙即可自动显电，拖入透明素材图或一键匹配打造专属设备墙",
                Font = subFont,
                ForeColor = secondary,
                BackColor = palette.Card,
                AutoSize = true,
                Margin = Sp(0, 4, 16, 4)
            };
            var step2Btn = CreateActionButton("② 开启任务栏/桌面常驻", delegate { SelectPage(ControlCenterPage.Placement); });
            step2Btn.Name = "OnboardingPlacementButton";
            step2Btn.Margin = Sp(0, 0, 8, 4);
            var step3Btn = CreateActionButton("③ 设置低电/护电池提醒", delegate { SelectPage(ControlCenterPage.Reminders); });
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
                    using (CompactRenderer.BeginControlTextSurface(g)) {
                    float lw = hdr.Width / rowScale, lh = hdr.Height / rowScale;
                    if (hoveredExp && !VisualDesign.HighContrast) {
                        CompactRenderer.Fill(g, new RectangleF(1f, 2f, lw - 2f, lh - 4f), Color.FromArgb(dark ? 12 : 10, palette.Foreground), 6f);
                    }
                    string arrow = expanded ? "▾" : "▸";
                    string hiddenPart = hiddenCount > 0 && !showHiddenNoBatteryDevices ? (" · 已隐藏 " + hiddenCount) : "";
                    CompactRenderer.DrawLabel(g, arrow + "  其他未读到电量的设备 (" + visibleCount + ")" + hiddenPart, new RectangleF(8, 0, lw - 16, lh), 12f, false, hoveredExp ? palette.Foreground : secondary, StringAlignment.Near);
                    }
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
                    ControlCenterTokens.DrawDeviceIcon(g, item.Key, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF(9f, (lh - 20f) / 2f, 20f, 20f), iconCol, false);
                    using (fadingOut ? CompactRenderer.BeginOffscreenAlphaText() : CompactRenderer.BeginControlTextSurface(g)) {
                        if (nameW > 4f) CompactRenderer.DrawLabel(g, item.Name, new RectangleF(32f, 0f, nameW, lh), 12f, isSelected, nameCol, StringAlignment.Near);
                        if (reasonW > 4f) CompactRenderer.DrawLabel(g, item.NoBatteryReason ?? "无电量", new RectangleF(reasonX, 0f, reasonW, lh), 12f, false, reasonCol, StringAlignment.Far);
                    }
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
            var row = new DeviceListRow {
                Name = "DeviceListRow-" + item.Key,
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
                    using (CompactRenderer.BeginControlTextSurface(g)) {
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
                    float rowPulseA = row.EffectivePulseAlpha();
                    Color rowPulseCol = InputPulseVisuals.AccentColor(dark);
                    bool showTileBox = dark || isSelected || hoveredRow || isCharging || rowPulseA > 0.01f || VisualDesign.HighContrast;
                    if (showTileBox) {
                        Color tileFill = isCharging && !VisualDesign.HighContrast
                            ? ThemePalette.Blend(palette.RaisedSurface, chargeCol, dark ? 28 : 20)
                            : palette.RaisedSurface;
                        if (rowPulseA > 0.01f && !VisualDesign.HighContrast && !isCharging) {
                            tileFill = ThemePalette.Blend(tileFill, rowPulseCol, (int)Math.Round((dark ? 28f : 18f) * rowPulseA));
                        }
                        CompactRenderer.Fill(g, tile, tileFill, 8f);
                        if (!VisualDesign.HighContrast) {
                            Color tileBorder = isCharging ? Color.FromArgb(dark ? 95 : 110, chargeCol) : Color.FromArgb(dark ? 45 : 35, palette.Border);
                            using (var tp = VisualDesign.RoundRect(tile.X, tile.Y, tile.Width, tile.Height, 8f))
                            using (var tpen = new Pen(tileBorder, 1f)) g.DrawPath(tpen, tp);
                        }
                        if (rowPulseA > 0.01f) {
                            if (VisualDesign.HighContrast) {
                                using (var tp = VisualDesign.RoundRect(tile.X, tile.Y, tile.Width, tile.Height, 8f))
                                using (var tpen = new Pen(SystemColors.Highlight, 1.5f)) g.DrawPath(tpen, tp);
                            } else {
                                int pBrdA = (int)Math.Round((dark ? 210f : 185f) * rowPulseA);
                                if (pBrdA > 0) {
                                    var er = new RectangleF(tile.X + 0.6f, tile.Y + 0.6f, tile.Width - 1.2f, tile.Height - 1.2f);
                                    using (var tp = VisualDesign.RoundRect(er.X, er.Y, er.Width, er.Height, 7.4f))
                                    using (var tpen = new Pen(Color.FromArgb(pBrdA, rowPulseCol), 1.2f)) g.DrawPath(tpen, tp);
                                }
                            }
                        }
                    }
                    Color symColor = isCharging
                        ? chargeCol
                        : (isFresh && ThemePalette.IsLow(item.Battery, DeviceSettings.Current.EffectiveWarningThreshold(item.Key))
                            ? ThemePalette.LevelColor(10, dark)
                            : (isOffline ? Color.FromArgb(165, secondary) : (isSelected ? palette.Foreground : ThemePalette.Blend(secondary, palette.Foreground, 110))));
                    if (rowPulseA > 0.5f && !isCharging && !VisualDesign.HighContrast) {
                        symColor = SharedMotionDriver.LerpColor(symColor, rowPulseCol, (rowPulseA - 0.5f) * 1.1f);
                    }
                    bool drewListPhoto = false;
                    if (CustomDeviceCardImageStore.HasCustomCardImage(item.Key)) {
                        var thumbRect = new RectangleF(tile.X + 2f, tile.Y + 2f, tile.Width - 4f, tile.Height - 4f);
                        drewListPhoto = CustomDeviceCardImageStore.TryDrawCompactThumbnail(g, item.Key, thumbRect, isOffline, false);
                    }
                    if (!drewListPhoto) {
                        ControlCenterTokens.DrawDeviceIcon(g, item.Key, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF(tile.X + 9, tile.Y + 9, 18, 18), symColor, isOffline);
                    }
                    if (rowPulseA > 0.01f) {
                        InputPulseVisuals.DrawJewel(g, tile.Right - 1.5f, tile.Top + 1.5f, 2.6f, rowPulseCol, rowPulseA, dark);
                    }

                    Color nameCol = isOffline && !isSelected ? ThemePalette.Blend(palette.Foreground, secondary, 130) : palette.Foreground;
                    CompactRenderer.DrawLabel(g, item.Name, new RectangleF(58, 12, 148, 20), 13f, true, nameCol, StringAlignment.Near);
                    string muteLbl = owner.DeviceMuteLabel(item.Key);
                    string subText;
                    Color subCol = secondary;
                    if (item.IsShowcase) {
                        subText = item.Hidden ? "已隐藏 · 展示卡" : (!String.IsNullOrEmpty(item.StateText) ? item.StateText : item.Transport);
                        if (item.AudioMicMuted == true) subCol = ThemePalette.LevelColor(10, dark);
                    } else if (!String.IsNullOrEmpty(muteLbl)) {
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
                    var subRect = new RectangleF(58, 34, 148, 18);
                    if (rowPulseA > 0.01f && !isCharging) {
                        string actText = InputPulseVisuals.LabelForKind(row.CurrentPulseKind);
                        Color actCol = InputPulseVisuals.TextColor(dark);
                        if (rowPulseA >= 0.99f) {
                            CompactRenderer.DrawLabel(g, actText, subRect, 12f, true, actCol, StringAlignment.Near);
                        } else {
                            var prevHint = g.TextRenderingHint;
                            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                            try {
                                using (CompactRenderer.BeginOffscreenAlphaText()) {
                                    int baseA = Math.Max(0, Math.Min(255, (int)Math.Round(subCol.A * (1f - rowPulseA))));
                                    int actA = Math.Max(0, Math.Min(255, (int)Math.Round(255f * rowPulseA)));
                                    if (baseA > 4) CompactRenderer.DrawLabel(g, subText, subRect, 12f, false, Color.FromArgb(baseA, subCol), StringAlignment.Near);
                                    if (actA > 4) CompactRenderer.DrawLabel(g, actText, subRect, 12f, true, Color.FromArgb(actA, actCol), StringAlignment.Near);
                                }
                            } finally {
                                g.TextRenderingHint = prevHint;
                            }
                        }
                    } else {
                        CompactRenderer.DrawLabel(g, subText, subRect, 12f, isCharging, subCol, StringAlignment.Near);
                    }

                    if (item.Capability == DeviceBatteryCapability.NoBatteryPlaceholder) {
                        CompactRenderer.DrawLabel(g, item.NoBatteryReason ?? "无电量", new RectangleF(206, 21, 68, 20), 12f, false, secondary, StringAlignment.Far);
                    } else if (item.IsShowcase) {
                        Color scCol = item.AudioMicMuted == true ? ThemePalette.LevelColor(10, dark)
                            : ((item.AudioIsDefaultOutput || item.AudioIsDefaultInput) ? palette.Accent : secondary);
                        string scTag = item.AudioMicMuted == true ? "已静音"
                            : (item.AudioIsDefaultOutput ? "默认输出" : (item.AudioIsDefaultInput ? "默认麦" : "展示卡"));
                        CompactRenderer.DrawLabel(g, scTag, new RectangleF(202, 21, 72, 20), 12f, item.AudioIsDefaultOutput || item.AudioIsDefaultInput || item.AudioMicMuted == true, scCol, StringAlignment.Far);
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
            if (item.IsShowcase) {
                return item.Name + " | " + item.Transport + " | " + (item.StateText ?? "设备墙展示");
            }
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
            var inaccurateItem = FamilyInaccurateMenu.Create(item, owner, this,
                delegate(string msg, ControlCenterToastTone tone) { if (!IsDisposed) ShowNotice(msg, tone); },
                delegate { if (!IsDisposed) RebuildCurrentPage(); });
            if (inaccurateItem != null) pickerMenu.Items.Add(inaccurateItem);

            if (item.IsShowcase && item.ShowcaseEntry != null && item.ShowcaseEntry.HasAudioCapability) {
                pickerMenu.Items.Add(new ToolStripSeparator());
                string role = ShowcaseDeviceEntry.NormalizeAudioRole(item.AudioRole);
                if (role == "output" || role == "combo") {
                    var setOutItem = new ToolStripMenuItem(item.AudioIsDefaultOutput ? "当前默认输出" : "设为默认输出") {
                        Name = "ContextShowcaseSetOutputItem",
                        Enabled = item.AudioOutputAvailable && !item.AudioIsDefaultOutput,
                        Checked = item.AudioIsDefaultOutput
                    };
                    setOutItem.Click += delegate { TriggerShowcasePrimaryAudio(item); };
                    pickerMenu.Items.Add(setOutItem);
                } else {
                    var setInItem = new ToolStripMenuItem(item.AudioIsDefaultInput ? "当前默认麦克风" : "设为默认麦克风") {
                        Name = "ContextShowcaseSetInputItem",
                        Enabled = item.AudioInputAvailable && !item.AudioIsDefaultInput,
                        Checked = item.AudioIsDefaultInput
                    };
                    setInItem.Click += delegate { TriggerShowcasePrimaryAudio(item); };
                    pickerMenu.Items.Add(setInItem);
                }
                if (role == "input" || (role == "combo" && !String.IsNullOrWhiteSpace(item.AudioInputEndpointId))) {
                    bool muted = item.AudioMicMuted == true;
                    var muteMicItem = new ToolStripMenuItem(muted ? "取消麦克风静音" : "麦克风静音") {
                        Name = "ContextShowcaseMicMuteItem",
                        Enabled = item.AudioInputAvailable && item.AudioMicMuted.HasValue,
                        Checked = muted
                    };
                    muteMicItem.Click += delegate { TriggerShowcaseMicMute(item); };
                    pickerMenu.Items.Add(muteMicItem);
                }
            }

            if (item.Capability == DeviceBatteryCapability.Supported && !item.IsShowcase) {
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

            if (item.Capability == DeviceBatteryCapability.Supported && !item.IsShowcase) {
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

            var kindOverrideMenu = new ToolStripMenuItem(Localization.T("menu.device_kind.title", "设备图标类型")) {
                Name = "ContextDeviceKindOverrideMenu"
            };
            string currentKindOverride = DeviceSettings.Current.ResolveDisplayKind(item.Key, null);
            string[] kindVals = { "", "mouse", "keyboard", "headset", "earbuds", "speaker", "gamepad" };
            string[] kindLabels = {
                Localization.T("menu.device_kind.auto", "自动识别"),
                Localization.T("menu.device_kind.mouse", "鼠标"),
                Localization.T("menu.device_kind.keyboard", "键盘"),
                Localization.T("menu.device_kind.headset", "头戴耳机"),
                Localization.T("menu.device_kind.earbuds", "蓝牙耳塞"),
                Localization.T("menu.device_kind.speaker", "音箱"),
                Localization.T("menu.device_kind.gamepad", "手柄"),
            };
            for (int ki = 0; ki < kindVals.Length; ki++) {
                string kv = kindVals[ki];
                string kl = kindLabels[ki];
                bool isChecked = String.IsNullOrEmpty(kv) ? String.IsNullOrEmpty(currentKindOverride) : String.Equals(currentKindOverride, kv, StringComparison.OrdinalIgnoreCase);
                var kindItem = new ToolStripMenuItem(kl) { Checked = isChecked };
                kindItem.Click += delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        p.SetDeviceKindOverride(item.Key, kv);
                        string partner = DeviceMergeHelper.PartnerId(p, item.Key);
                        if (!String.IsNullOrEmpty(partner) && String.IsNullOrEmpty(kv)) p.SetDeviceKindOverride(partner, null);
                    })) {
                        ShowNotice(String.IsNullOrEmpty(kv)
                            ? Localization.Format("menu.device_kind.reset_done", "已恢复「{0}」为自动识别图标类型", item.Name)
                            : Localization.Format("menu.device_kind.applied", "已将「{0}」的图标类型设为「{1}」", item.Name, kl));
                    }
                };
                kindOverrideMenu.DropDownItems.Add(kindItem);
            }
            pickerMenu.Items.Add(kindOverrideMenu);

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

                var exportCardImgItem = new ToolStripMenuItem(Localization.T("menu.custom_card_image.export", "导出此设备图片…")) {
                    Name = "ContextExportCardImageItem"
                };
                exportCardImgItem.Click += delegate {
                    using (var sfd = new SaveFileDialog {
                        Title = Localization.T("menu.custom_card_image.export_title", "导出设备图片"),
                        Filter = "PNG 图片 (*.png)|*.png",
                        FileName = UserAssetPackArchive.BuildSuggestedDeviceImageFileName(item.Name, item.Key)
                    }) {
                        if (sfd.ShowDialog(this) != DialogResult.OK) return;
                        string expErr;
                        if (UserAssetPackArchive.ExportSingleCardImage(existingCardImage, sfd.FileName, out expErr)) {
                            ShowNotice(Localization.Format("menu.custom_card_image.export_done", "已导出「{0}」的设备图片", item.Name));
                        } else {
                            ShowNotice(expErr ?? "导出设备图片失败");
                        }
                    }
                };
                pickerMenu.Items.Add(exportCardImgItem);

                var revealCardImgItem = new ToolStripMenuItem(Localization.T("menu.custom_card_image.reveal", "在文件夹中定位图片")) {
                    Name = "ContextRevealCardImageItem"
                };
                revealCardImgItem.Click += delegate {
                    string revErr;
                    if (!UserAssetPackArchive.RevealManagedCardImage(existingCardImage, out revErr)) {
                        ShowNotice(revErr ?? "无法定位图片文件");
                    }
                };
                pickerMenu.Items.Add(revealCardImgItem);

                var resetCardImgItem = new ToolStripMenuItem(Localization.T("menu.custom_card_image.reset", "恢复默认卡片图片")) {
                    Name = "ContextResetCardImageItem"
                };
                resetCardImgItem.Click += delegate {
                    ResetCustomCardImageForDevice(item);
                };
                pickerMenu.Items.Add(resetCardImgItem);
            }

            var officialPackItem = new ToolStripMenuItem(Localization.Format("menu.custom_card_image.official_pack", "获取官方 {0} 外设素材包", CustomDeviceCardImageStore.OfficialCardImagePackCount)) {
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
                        bool isSyntheticGhost = !item.IsShowcase && item.Hidden && item.Card != null && item.Card.Device == null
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
                                if (item.IsShowcase) {
                                    DeviceSettings.SetShowcaseDeviceHidden(p, item.Key, nextHidden);
                                } else {
                                    if (item.Hidden) p.HiddenDeviceIds.Remove(item.Key);
                                    else if (!p.HiddenDeviceIds.Contains(item.Key)) p.HiddenDeviceIds.Add(item.Key);
                                }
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
                    if (item.IsShowcase) {
                        var rmShowcase = new ToolStripMenuItem("从设备墙移除") { Name = "ContextRemoveShowcaseItem" };
                        rmShowcase.Click += delegate { RemoveShowcaseCard(item); };
                        pickerMenu.Items.Add(rmShowcase);
                    }
                    if (item.Unadapted != null) {
                        var existingSc = DeviceSettings.FindShowcaseByVidPid(DeviceSettings.Current, item.Unadapted.VendorId, item.Unadapted.ProductId);
                        var addSc = new ToolStripMenuItem(existingSc != null ? "在设备墙中定位" : "加入设备墙") { Name = "ContextAddShowcaseItem" };
                        addSc.Click += delegate { AddUnadaptedToShowcase(item.Unadapted); };
                        pickerMenu.Items.Add(addSc);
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

            ThemedDropdownHelper.ShowSharedToggleMenu(anchor, pickerMenu, location, "device_picker_menu");
        }

        Control BuildDeviceDetailCard(ControlCenterDeviceItem item) {
            if (item != null && item.IsShowcase) return BuildShowcaseDetailCard(item);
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

            var hero = new BufferedPanel { Dock = DockStyle.Top, Height = S(116), BackColor = palette.Card, Padding = Sp(8, 4, 8, 8) };
            bool hasCustomHeroImg = CustomDeviceCardImageStore.HasCustomCardImage(item.Key);
            var ring = new ControlCenterHeroRing(palette, dark, uiScale) { Location = new Point(S(8), S(6)) };
            ring.UpdateValue(palette, dark, item.Battery != null ? item.Battery.Percent : (int?)null, isFresh, isCharging, effectiveThresh);
            hero.Controls.Add(ring);

            int textStartX = hasCustomHeroImg ? S(138) : S(118);
            var hName = new Label { Text = item.Name, Font = headingFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Location = new Point(textStartX, S(12)), Size = new Size(S(200), S(28)) };
            string kindCn = item.Kind == "mouse" ? Localization.T("devices.kind.mouse", "鼠标")
                : item.Kind == "headset" ? Localization.T("devices.kind.headset", "耳机")
                : item.Kind == "earbuds" ? Localization.T("devices.kind.earbuds", "真无线耳机")
                : item.Kind == "mic" ? Localization.T("devices.kind.mic", "麦克风")
                : item.Kind == "speaker" ? Localization.T("devices.kind.speaker", "扬声器")
                : item.Kind == "keyboard" ? Localization.T("devices.kind.keyboard", "键盘")
                : item.Kind == "gamepad" ? Localization.T("devices.kind.gamepad", "手柄")
                : Localization.T("devices.kind.other", "外设");
            var hMeta = new Label { Text = kindCn + " · " + item.Transport, Font = subFont, ForeColor = secondary, BackColor = palette.Card, AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Location = new Point(textStartX, S(40)), Size = new Size(S(200), S(20)) };

            var badgeRow = new BufferedFlowLayoutPanel {
                Location = new Point(textStartX, S(66)),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = palette.Card,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            if (isCharging) {
                var chargeBadge = new ControlCenterBadge(item.Battery.ChargingLabel, palette, dark, subFont, ControlCenterBadgeTone.Positive, false, false, uiScale) {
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
            if (hasCustomHeroImg) {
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
                heroShowcase.Size = ControlCenterTokens.Sz(116, 88, uiScale);
                heroShowcase.Location = new Point(S(8), S(10));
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
                    // Unified hero alignment: real device photo anchors left (116x88) just like Showcase cards; hide duplicate right ring in narrow split view (<540px).
                    heroShowcase.Visible = true;
                    heroShowcase.Location = new Point(S(8), S(10));
                    bool showRightRing = cw >= S(540);
                    ring.Visible = showRightRing;
                    if (showRightRing) {
                        int rx = Math.Max(S(280), bx - ring.Width - S(12));
                        textRight = rx;
                    }
                } else {
                    ring.Visible = true;
                    ring.Location = new Point(S(8), S(6));
                }
                int maxHeaderW = Math.Max(S(110), textRight - textStartX - S(8));
                hName.Size = new Size(maxHeaderW, S(28));
                hMeta.Size = new Size(maxHeaderW, S(20));
                int maxBadgeW = Math.Max(S(140), (ring.Visible && heroShowcase != null ? textRight : cw - S(12)) - textStartX);
                badgeRow.MaximumSize = new Size(maxBadgeW, 0);
                int badgePrefH = badgeRow.Controls.Count > 0 ? badgeRow.GetPreferredSize(new Size(maxBadgeW, 0)).Height : S(22);
                int neededHeroH = Math.Max(S(116), badgeRow.Top + badgePrefH + S(12));
                if (hero.Height != neededHeroH) {
                    hero.Height = neededHeroH;
                }
                if (heroShowcase != null && ring.Visible) {
                    int rx = Math.Max(S(280), bx - ring.Width - S(12));
                    ring.Location = new Point(rx, Math.Max(S(6), (hero.Height - ring.Height) / 2));
                }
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
                    else owner.SelectWirelessDpi(item.Key, item.DpiTargetToken, item.DpiStages[idx], idx);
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
                            }, null, TopMost);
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

            var liveDevice = item.Card != null ? item.Card.Device : null;
            if (liveDevice != null) {
                var smartCard = BuildSmartControlsCard(liveDevice);
                if (smartCard != null) {
                    rows.Add(CreateSpacer(8, palette.Card));
                    rows.Add(smartCard);
                    rows.Add(CreateSpacer(8, palette.Card));
                }
                var usbRow = BuildUsbLinkRow(liveDevice);
                if (usbRow != null) rows.Add(usbRow);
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
            // Structured tiers, never the (translated) badge text: A-grade = native ATK cards or a
            // generic device reporting level "A"; C-grade = a non-probe generic device below B.
            var verDevice = item.Card != null ? item.Card.Device : null;
            bool verifiedGradeA = item.IsNativeMouse || item.IsNativeHeadset
                || verDevice != null && !verDevice.FamilyProbe && verDevice.VerificationLevel == "A";
            bool pendingGradeC = verDevice != null && !verDevice.FamilyProbe
                && verDevice.VerificationLevel != "A" && verDevice.VerificationLevel != "B";
            var verBadge = new ControlCenterBadge(verText, palette, dark, subFont, verifiedGradeA ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted, false, true, uiScale);
            rows.Add(CreateSettingRow(Localization.T("devices.verification.title", "适配验证"), Localization.T("devices.verification.desc", "设备电量协议的实机校验等级"), verBadge, true));

            if (item.Capability == DeviceBatteryCapability.NoBatteryPlaceholder) {
                var quickFbBtn = CreateActionButton(Localization.T("devices.quick_feedback.title", "一键反馈此设备"), delegate { OpenDeviceQuickFeedback(item); });
                quickFbBtn.Name = "DeviceQuickFeedbackButton";
                rows.Add(CreateSettingRow(Localization.T("devices.quick_feedback.title", "一键反馈此设备"), Localization.T("devices.quick_feedback.desc", "自动带入该设备型号、连接信息与脱敏适配资料，无需手动复制"), quickFbBtn, true));
            }

            if (item.Capability == DeviceBatteryCapability.Supported && item.Card != null && item.Card.Device != null && pendingGradeC) {
                var fbBtn = CreateActionButton(Localization.T("devices.cgrade_feedback.btn", "一键带资料反馈"), delegate {
                    owner.OpenFeedbackFromHost(this, true, copyText ?? ControlCenterTokens.SafeCopyToClipboard, openLink ?? ControlCenterTokens.SafeOpenWebUrl);
                });
                fbBtn.Name = "CGradePositiveFeedbackButton";
                rows.Add(CreateSettingRow(Localization.T("devices.cgrade_feedback.title", "实机校验反馈"), Localization.T("devices.cgrade_feedback.desc", "实机电量准不准、充电亮不亮？一键附带脱敏适配资料反馈，助力完善适配"), fbBtn, true));
            }

            if (item.CanStopFamily) {
                var stopBtn = CreateActionButton(Localization.T("devices.stop_read.btn", "停止读取…"), delegate {
                    var confirm = MessageBox.Show(this, Localization.Format("devices.stop_read.confirm", "停止读取后将不再向「{0}」发送查询。\n之后可随时在「设置 → 已停止读取的设备」中恢复。", item.Name), Localization.T("devices.stop_read.title", "停止读取此设备"), MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                    if (confirm != DialogResult.OK) return;
                    owner.StopFamilyDevice(item.Key, item.Name, delegate(bool ok, string msg) {
                        if (!IsDisposed) { ShowNotice(msg); RebuildCurrentPage(); }
                    });
                }, true);
                rows.Add(CreateSettingRow(Localization.T("devices.stop_read.title", "停止读取此设备"), Localization.T("devices.stop_read.desc", "不再向它发送查询，可在「设置」里随时恢复"), stopBtn, true));
            }

            for (int i = rows.Count - 1; i >= 0; i--) card.Controls.Add(rows[i]);
            card.Controls.Add(hero);
            return card;
        }

        // ==================== Smart hardware controls ====================
        Label webYieldLabel;
        string webYieldLabelDevice;

        // Eco, yield and pending states are not part of the data signature, so these changes rebuild directly.
        internal void RefreshSmartControls() {
            if (IsDisposed || Disposing || closing || rebuilding) return;
            if (currentPage != ControlCenterPage.Devices && currentPage != ControlCenterPage.Scenes) return;
            if (cardHideAnimating || ShouldDeferDataRefresh()) {
                lastDataSignature = null;
                deferredDataRefresh = true;
                EnsureDeferredRefreshPoll();
                return;
            }
            RebuildCurrentPage();
        }

        static string WebYieldText(int seconds) {
            return Localization.Format("controls.web.countdown", "已为网页驱动临时让路 · 剩余 {0} 秒", seconds);
        }

        internal void UpdateWebYieldCountdown() {
            if (IsDisposed || Disposing || closing || webYieldLabel == null || webYieldLabel.IsDisposed) return;
            int left = owner.GetWebYieldRemainingSeconds(webYieldLabelDevice);
            if (left > 0) webYieldLabel.Text = WebYieldText(left);
        }

        FlowLayoutPanel CreateControlStrip(params Control[] controls) {
            var strip = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
            int height = 0;
            foreach (var c in controls) height = Math.Max(height, c.Height);
            for (int i = 0; i < controls.Length; i++) {
                int top = Math.Max(0, (height - controls[i].Height) / 2);
                controls[i].Margin = new Padding(i == 0 ? 0 : S(6), top, 0, Math.Max(0, height - controls[i].Height - top));
                strip.Controls.Add(controls[i]);
            }
            return strip;
        }

        // Segments that ask for one device value and fall back to the confirmed one when the request is not accepted.
        Control CreateControlSegments(string name, string[] labels, object[] values, object current, bool enabled, WirelessDevice device, string op) {
            int selected = Array.IndexOf(values, current);
            string id = device.Id, token = device.Controls.TargetToken;
            ControlCenterSegments segments = null;
            segments = (ControlCenterSegments)CreateSegmentedChoices(labels, selected, delegate(int idx) {
                if (!owner.SetDeviceControl(id, token, op, values[idx]) && !segments.IsDisposed) segments.SetSelectedIndex(selected);
            });
            segments.Name = name;
            segments.Enabled = enabled;
            return segments;
        }

        internal static int[] BacklightChoices(int max, int? current) {
            var levels = new SortedSet<int> { 0 };
            if (max <= 10) for (int i = 1; i <= max; i++) levels.Add(i);
            else for (int i = 1; i <= 4; i++) levels.Add(max * i / 4);
            if (current.HasValue && current.Value >= 0 && current.Value <= max) levels.Add(current.Value);
            var list = new int[levels.Count];
            levels.CopyTo(list);
            return list;
        }

        // Null when the device offers nothing here, so an empty card never appears.
        Control BuildSmartControlsCard(WirelessDevice device) {
            var controls = device.Controls;
            if (controls == null || !controls.Supported) return null;
            string id = device.Id, token = controls.TargetToken;
            bool settling = owner.ControlsSettling(id), usable = owner.CanControlDevice(id, token);
            var rows = new List<Control>();

            if (controls.PollingRatesHz != null && controls.CurrentPollingHz.HasValue && (controls.CanSetPollingRate || settling)) {
                var labels = new string[controls.PollingRatesHz.Length];
                var values = new object[labels.Length];
                for (int i = 0; i < labels.Length; i++) {
                    labels[i] = controls.PollingRatesHz[i].ToString();
                    values[i] = controls.PollingRatesHz[i];
                }
                string hint = controls.CurrentPollingHz >= 2000
                    ? Localization.T("controls.polling.high_hint", "单位 Hz；2000 Hz 以上更跟手，但耗电明显更快")
                    : Localization.T("controls.polling.hint", "单位 Hz；日常使用 1000 Hz 已足够，也更省电");
                var row = CreateSettingRow(Localization.T("controls.polling.title", "回报率"), hint,
                    CreateControlSegments("SmartPollingSegments", labels, values, controls.CurrentPollingHz.Value, usable && controls.CanSetPollingRate, device, WirelessControls.SetPollingRate), rows.Count > 0, false, 96);
                row.Name = "SmartPollingRow";
                rows.Add(row);
            }

            if (controls.OnboardMode != null) {
                bool onboard = controls.OnboardMode == "onboard";
                var badge = new ControlCenterBadge(onboard ? Localization.T("controls.onboard.badge_on", "板载内存（断电保留）") : Localization.T("controls.onboard.badge_host", "驱动托管（休眠易还原）"),
                    palette, dark, subFont, onboard ? ControlCenterBadgeTone.Positive : ControlCenterBadgeTone.Muted, false, false, uiScale) { Name = "SmartOnboardBadge" };
                string hint = onboard
                    ? Localization.T("controls.onboard.hint_on", "设置保存在设备里，换电脑或休眠后仍然有效")
                    : Localization.T("controls.onboard.hint_host", "设置由电脑上的软件维持，设备休眠或断电后可能还原");
                Control right = badge;
                if (controls.CanSwitchOnboardMode || settling) {
                    bool blocked = !onboard && controls.OnboardPreflightOk != true;
                    if (blocked) hint = TrayContext.DeviceControlMessage(String.IsNullOrEmpty(controls.OnboardPreflightReason) ? "onboard_unknown" : controls.OnboardPreflightReason);
                    var modeBtn = CreateActionButton(onboard ? Localization.T("controls.onboard.to_host", "切回驱动托管") : Localization.T("controls.onboard.enable", "开启板载并固化"), delegate {
                        if (onboard) owner.SetDeviceControl(id, token, WirelessControls.SetOnboardMode, "host");
                        else owner.EnableOnboardMemory(id, token);
                    });
                    modeBtn.Name = "SmartOnboardButton";
                    modeBtn.Enabled = usable && controls.CanSwitchOnboardMode && !blocked;
                    modeBtn.AccessibleDescription = hint;
                    right = CreateControlStrip(badge, modeBtn);
                }
                var row = CreateSettingRow(Localization.T("controls.onboard.title", "板载内存"), hint, right, rows.Count > 0);
                row.Name = "SmartOnboardRow";
                rows.Add(row);
            }

            // A stored profile can only be picked while the device runs from its own memory.
            if (controls.ProfileSlotCount > 1 && controls.OnboardMode != "host" && (controls.CanSwitchProfileSlot || settling)) {
                var slots = new List<Control>();
                for (int n = 1; n <= controls.ProfileSlotCount.Value; n++) {
                    int slot = n;
                    var slotBtn = CreateActionButton(slot.ToString(), delegate { owner.SetDeviceControl(id, token, WirelessControls.SetProfileSlot, slot); }, false, controls.ActiveProfileSlot == slot);
                    slotBtn.Name = "SmartProfileSlot-" + slot;
                    slotBtn.AccessibleName = Localization.Format("controls.slot.name", "配置槽 {0}", slot);
                    slotBtn.Enabled = usable && controls.CanSwitchProfileSlot && controls.SlotEnabled(slot);
                    slots.Add(slotBtn);
                }
                var row = CreateSettingRow(Localization.T("controls.slot.title", "板载配置槽"), Localization.T("controls.slot.hint", "切换设备里保存的整套配置；灰色表示该槽未启用"), CreateControlStrip(slots.ToArray()), rows.Count > 0);
                row.Name = "SmartProfileRow";
                rows.Add(row);
            }

            if (controls.KeyLayoutMode != null && (controls.CanSwitchKeyLayout || settling)) {
                var row = CreateSettingRow(Localization.T("controls.layout.title", "键盘布局"), Localization.T("controls.layout.hint", "切换 Win 与 Mac 的功能键位置"),
                    CreateControlSegments("SmartKeyLayoutSegments", new[] { "Win", "Mac" }, new object[] { "win", "mac" }, controls.KeyLayoutMode, usable && controls.CanSwitchKeyLayout, device, WirelessControls.SetKeyLayout), rows.Count > 0);
                row.Name = "SmartKeyLayoutRow";
                rows.Add(row);
            }

            if (controls.MaxBacklightLevel.HasValue && controls.BacklightLevel.HasValue && (controls.CanSetBacklight || settling)) {
                int[] levels = BacklightChoices(controls.MaxBacklightLevel.Value, controls.BacklightLevel);
                var labels = new string[levels.Length];
                var values = new object[levels.Length];
                for (int i = 0; i < levels.Length; i++) {
                    labels[i] = levels[i] == 0 ? Localization.T("controls.backlight.off", "关闭") : levels[i].ToString();
                    values[i] = levels[i];
                }
                var row = CreateSettingRow(Localization.T("controls.backlight.title", "键盘背光"), Localization.T("controls.backlight.hint", "亮度越低越省电"),
                    CreateControlSegments("SmartBacklightSegments", labels, values, controls.BacklightLevel.Value, usable && controls.CanSetBacklight, device, WirelessControls.SetBacklight), rows.Count > 0);
                row.Name = "SmartBacklightRow";
                rows.Add(row);
            }

            var pref = DeviceSettings.Current;
            bool inEco = owner.IsDeviceInEco(id);
            if (inEco || TrayContext.EcoOffers(device, pref)) {
                var ecoBtn = CreateActionButton(inEco ? Localization.T("controls.eco.restore", "恢复原性能档") : Localization.T("controls.eco.apply", "一键省电"), delegate {
                    if (inEco) {
                        if (!owner.RestoreFromEcoForDevice(id)) ShowNotice(Localization.T("controls.eco.restore_later", "设备暂时没有响应，下次连接后会自动恢复"));
                    } else if (!owner.TriggerEcoForDevice(id)) {
                        ShowNotice(TrayContext.DeviceControlMessage("stale_target"));
                    }
                }, false, !inEco);
                ecoBtn.Name = "SmartEcoButton";
                ecoBtn.Enabled = !owner.IsControlPending(id) && owner.GetWebYieldRemainingSeconds(id) == 0;
                var row = CreateSettingRow(inEco ? Localization.T("controls.eco.active_title", "正在省电运行") : Localization.T("controls.eco.offer_title", "电量偏低"),
                    inEco ? Localization.T("controls.eco.active_hint", "已临时降低回报率或关闭背光，可随时恢复") : Localization.T("controls.eco.offer_hint", "降低回报率并关闭背光，让设备多用一会儿"),
                    ecoBtn, rows.Count > 0);
                row.Name = "SmartEcoRow";
                rows.Add(row);
            }

            string url = WirelessControls.SafeWebDriverUrl(controls.WebDriverUrl);
            int yieldLeft = owner.GetWebYieldRemainingSeconds(id);
            if (yieldLeft > 0) {
                var resumeBtn = CreateActionButton(Localization.T("controls.web.resume", "已完成配置 · 立即恢复监控"), delegate { owner.ResumeDeviceFromWebDriver(id); }, false, true);
                resumeBtn.Name = "SmartWebResumeButton";
                var row = CreateSettingRow(WebYieldText(yieldLeft), Localization.T("controls.web.paused_hint", "这段时间不读取该设备，避免与网页争用；到时自动恢复"), resumeBtn, rows.Count > 0);
                row.Name = "SmartWebYieldBanner";
                webYieldLabel = row.Controls[0] as Label;
                webYieldLabelDevice = id;
                rows.Add(row);
            } else if (url != null) {
                var webBtn = CreateActionButton(Localization.T("controls.web.open", "打开免驱网页配置（让路 90 秒）↗"), delegate {
                    var open = openLink ?? ControlCenterTokens.SafeOpenWebUrl;
                    // Polling stops first; the page opens once the receiver is no longer being read.
                    if (!owner.PauseDeviceForWebDriver(id, 90, delegate { open(url); })) ShowNotice(TrayContext.DeviceControlMessage("stale_target"));
                });
                webBtn.Name = "SmartWebDriverButton";
                string label = String.IsNullOrEmpty(controls.WebDriverLabel) ? new Uri(url).Host : controls.WebDriverLabel;
                var row = CreateSettingRow(Localization.T("controls.web.title", "网页驱动"), Localization.Format("controls.web.hint", "用 {0} 在浏览器里调整更多设置，无需安装驱动", label), webBtn, rows.Count > 0);
                row.Name = "SmartWebDriverRow";
                rows.Add(row);
            }

            if (rows.Count == 0) return null;
            string failure = owner.DeviceControlFailure(id);
            if (failure != null) {
                rows.Insert(0, new Label { Name = "SmartControlFailure", Text = failure, Font = subFont, ForeColor = VisualDesign.HighContrast ? SystemColors.WindowText : ThemePalette.LevelColor(35, dark), BackColor = palette.Card, Dock = DockStyle.Top, AutoSize = true, Padding = Sp(10, 6, 10, 2) });
            }
            var card = CreateCard(new Padding(2, 2, 2, 2));
            card.Name = "DeviceSmartControlsCard";
            card.Dock = DockStyle.Top;
            for (int i = rows.Count - 1; i >= 0; i--) card.Controls.Add(rows[i]);
            return card;
        }

        // ==================== USB receiver link ====================
        // Read once when a device is selected and again after a manual refresh; never on a timer.
        readonly Dictionary<string, UsbLinkSnapshot> usbLinks = new Dictionary<string, UsbLinkSnapshot>(StringComparer.Ordinal);
        readonly HashSet<string> usbLinksInFlight = new HashSet<string>(StringComparer.Ordinal);
        string usbLinkSelection;
        int usbLinkEpoch;

        void ClearUsbLinkCache() {
            usbLinkEpoch++;
            usbLinks.Clear();
            usbLinksInFlight.Clear();
        }

        // The engine reports cables and receivers with the same transport, so only positive evidence counts.
        internal static bool IsUsbReceiver(WirelessDevice device, UsbLinkSnapshot link) {
            if (device == null || WirelessLayout.IsExplicitWiredDevice(device)) return false;
            foreach (string source in new[] { link == null ? null : link.Description, device.Transport == "USB / 2.4G" ? null : device.Transport }) {
                string text = (source ?? "").ToLowerInvariant();
                if (text.Contains("receiver") || text.Contains("dongle") || text.Contains("2.4g") || text.Contains("wireless") || text.Contains("lightspeed")) return true;
            }
            return false;
        }

        static int? PollingTargetHz(WirelessControls controls, UsbLinkSnapshot link) {
            if (controls == null) return null;
            int? target = controls.CurrentPollingHz;
            // On a slow port the device may not even offer its high rates right now, so its supported maximum counts too.
            if ((link.Speed == UsbLinkSpeed.Full || link.Speed == UsbLinkSpeed.Low) && controls.PollingRatesHz != null)
                foreach (int hz in controls.PollingRatesHz) if (!target.HasValue || hz > target.Value) target = hz;
            return target;
        }

        Control BuildUsbLinkRow(WirelessDevice device) {
            string physical = device.PhysicalId;
            if (owner.UsbLinkReader == null || !device.Online || device.Provider == "bluetooth" || device.Transport == "Bluetooth" || !GenericBatteryWorker.IsValidDeviceId(physical)) return null;
            if (usbLinkSelection != physical) {
                usbLinkSelection = physical;
                usbLinkEpoch++;
                usbLinks.Remove(physical);
                usbLinksInFlight.Remove(physical);
            }
            UsbLinkSnapshot link;
            if (!usbLinks.TryGetValue(physical, out link)) { QueueUsbLinkRead(physical); return null; }
            var health = UsbLinkInspector.EvaluateLinkHealth(link, PollingTargetHz(device.Controls, link), IsUsbReceiver(device, link));
            if (!health.HasData) return null;
            var chip = new ControlCenterBadge(health.Summary, palette, dark, subFont, health.Bottleneck || link.HubDepth >= 1 ? ControlCenterBadgeTone.Accent : ControlCenterBadgeTone.Positive, false, false, uiScale) { Name = "UsbLinkChip" };
            var row = CreateSettingRow(Localization.T("controls.usb.title", "USB 连接"), health.Warning ?? health.Notice ?? Localization.T("controls.usb.ok", "当前接口满足这台设备的需要"), chip, true);
            row.Name = "UsbLinkRow";
            return row;
        }

        void QueueUsbLinkRead(string physical) {
            if (String.IsNullOrEmpty(physical) || usbLinksInFlight.Contains(physical)) return;
            var read = owner.UsbLinkReader;
            if (read == null) return;
            int requestEpoch = usbLinkEpoch;
            usbLinksInFlight.Add(physical);
            usbLinks[physical] = UsbLinkSnapshot.Empty;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate {
                UsbLinkSnapshot link = UsbLinkSnapshot.Empty;
                try {
                    link = read(physical) ?? UsbLinkSnapshot.Empty;
                } catch (Exception ex) {
                    SafeDiagnostic.Transition("usb_link", "read:" + ex.GetType().Name);
                }
                if (IsDisposed || !IsHandleCreated) return;
                try {
                    BeginInvoke((MethodInvoker)delegate {
                        if (requestEpoch == usbLinkEpoch) {
                            usbLinksInFlight.Remove(physical);
                        }
                        if (IsDisposed || Disposing || closing || requestEpoch != usbLinkEpoch || usbLinkSelection != physical) return;
                        if (!link.HasData) return;
                        usbLinks[physical] = link;
                        if (currentPage == ControlCenterPage.Devices) RefreshSmartControls();
                    });
                } catch (InvalidOperationException ex) { SafeDiagnostic.Transition("usb_link", "dispatch:" + ex.GetType().Name); }
            });
        }

        // ==================== "Move to highlight" ====================
        internal const int InputPulseMilliseconds = 1500;
        ForegroundInputHighlight inputHighlight;
        bool inputHighlightWired, inputHighlightForeground;
        Timer inputPulseTimer;
        readonly Dictionary<Control, DateTime> inputPulses = new Dictionary<Control, DateTime>();
        internal bool InputHighlightActive { get { return inputHighlight != null; } }

        void WireInputHighlight(Control page) {
            if (owner.RawInputRegistry == null) return;
            page.Disposed += delegate { SyncInputHighlight(); };
            if (!inputHighlightWired) {
                inputHighlightWired = true;
                inputHighlightForeground = Form.ActiveForm == this;
                Activated += delegate { SetInputHighlightForeground(true); };
                Deactivate += delegate { SetInputHighlightForeground(false); };
                FormClosing += delegate { StopInputHighlight(); };
                HandleDestroyed += delegate { StopInputHighlight(); };
                Disposed += delegate { StopInputHighlight(); if (inputPulseTimer != null) { inputPulseTimer.Dispose(); inputPulseTimer = null; } };
            }
            SyncInputHighlight();
        }

        internal void SetInputHighlightForeground(bool foreground) {
            inputHighlightForeground = foreground;
            SyncInputHighlight();
        }

        void SyncInputHighlight() {
            bool wanted = inputHighlightForeground && currentPage == ControlCenterPage.Devices && !closing && !IsDisposed && !Disposing && IsHandleCreated;
            if (!wanted) { StopInputHighlight(); return; }
            if (inputHighlight != null) return;
            var next = new ForegroundInputHighlight(owner.RawInputRegistry, OnForegroundInput, delegate(Action action) {
                if (IsDisposed || Disposing || !IsHandleCreated) return;
                BeginInvoke(action);
            });
            if (next.Start(Handle)) inputHighlight = next;
            else next.Dispose();
        }

        void StopInputHighlight() {
            var current = inputHighlight;
            inputHighlight = null;
            if (current != null) current.Dispose();
        }

        void OnForegroundInput(MouseActivitySource source) {
            // SelectPage changes the page before the old one is disposed.
            if (currentPage != ControlCenterPage.Devices) StopInputHighlight();
            if (source == null || closing || IsDisposed) return;
            // The tray listener gets nothing while its registration is on loan, so pass the activity on.
            if (inputHighlight != null && inputHighlight.DisplacedListener) owner.HandleMouseActivity(source);
            if (inputHighlight != null) PulseInputSource(source);
        }

        internal static List<string> MatchInputDevices(MouseActivitySource source, IEnumerable<WirelessDevice> devices) {
            var exact = new List<string>();
            var sameModel = new List<string>();
            if (source == null) return exact;
            string srcKind = InputPulseVisuals.NormalizeKind(source.Kind);
            if (source.IsNativeAtk) {
                if (String.Equals(srcKind, "mouse", StringComparison.OrdinalIgnoreCase)) exact.Add("native:mouse");
                return exact;
            }
            if (devices == null) return exact;
            foreach (var d in devices) {
                if (d == null || String.IsNullOrEmpty(d.Id)) continue;
                if (!String.Equals(d.Kind, srcKind, StringComparison.OrdinalIgnoreCase)) continue;
                if (!String.IsNullOrEmpty(source.PhysicalId) && d.PhysicalId == source.PhysicalId) {
                    exact.Add(d.Id);
                } else if (String.IsNullOrEmpty(d.PhysicalId) && d.VendorId == source.VendorId && d.ProductId == source.ProductId) {
                    sameModel.Add(d.Id);
                }
            }
            return exact.Count > 0 ? exact : sameModel;
        }

        internal void PulseInputSource(MouseActivitySource source) {
            if (source == null || currentPage != ControlCenterPage.Devices || pageHost == null || pageHost.IsDisposed) return;
            DateTime until = DateTime.UtcNow.AddMilliseconds(InputPulseMilliseconds);
            string kind = InputPulseVisuals.NormalizeKind(source.Kind);
            foreach (string id in MatchInputDevices(source, owner.WirelessDevices)) {
                foreach (string prefix in new[] { "OverviewCard-", "DeviceListRow-" }) {
                    foreach (var card in pageHost.Controls.Find(prefix + id, true)) {
                        if (card == null || card.IsDisposed) continue;
                        var ov = card as ControlCenterOverviewCard;
                        if (ov != null) {
                            ov.SetInputPulse(until, kind);
                            inputPulses[ov] = until;
                            continue;
                        }
                        var lr = card as DeviceListRow;
                        if (lr != null) {
                            lr.SetInputPulse(until, kind);
                            inputPulses[lr] = until;
                        }
                    }
                }
            }
            if (inputPulses.Count == 0) return;
            if (inputPulseTimer == null) {
                inputPulseTimer = new Timer { Interval = 100 };
                inputPulseTimer.Tick += delegate { ExpireInputPulses(DateTime.UtcNow); };
            }
            inputPulseTimer.Start();
        }

        internal void ExpireInputPulses(DateTime now) {
            foreach (var card in new List<Control>(inputPulses.Keys)) {
                if (card == null || card.IsDisposed) {
                    inputPulses.Remove(card);
                    continue;
                }
                if (inputPulses[card] > now) continue;
                inputPulses.Remove(card);
                var ov = card as ControlCenterOverviewCard;
                if (ov != null) ov.ExpireInputPulse(now);
                else {
                    var lr = card as DeviceListRow;
                    if (lr != null) lr.ExpireInputPulse(now);
                }
            }
            if (inputPulses.Count == 0 && inputPulseTimer != null) inputPulseTimer.Stop();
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
                        string stateTag = chg
                            ? (" " + Localization.T("devices.tws.charging_tag", "充电"))
                            : (inCase
                                ? Localization.T("devices.tws.in_case_tag", " · 入盒")
                                : (!pct.HasValue ? Localization.T("devices.tws.offline_tag", " · 离线") : ""));
                        using (CompactRenderer.BeginControlTextSurface(g)) {
                            CompactRenderer.DrawLabel(g, label + stateTag, new RectangleF(8f, 6f, lw - 16f, 16f), 11f, false, dimmed ? secondary : palette.Muted, StringAlignment.Near);
                            CompactRenderer.DrawLabel(g, pct.HasValue ? (pct.Value + "%") : "--", new RectangleF(8f, 22f, lw - 16f, 24f), 17f, true, fgCol, StringAlignment.Near);
                        }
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
            panel.Controls.Add(makeTile(Localization.T("devices.tws.left", "左耳 L"), buds.Left, buds.LeftCharging, buds.LeftInCase), 0, 0);
            panel.Controls.Add(makeTile(Localization.T("devices.tws.right", "右耳 R"), buds.Right, buds.RightCharging, buds.RightInCase), 1, 0);
            panel.Controls.Add(makeTile(Localization.T("devices.tws.case", "充电盒"), buds.Case, buds.CaseCharging, false), 2, 0);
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
            var reportBtn = CreateActionButton(BatteryEstimate.ReportTitle, delegate {
                OpenBatteryHealthReportDialog();
            });
            reportBtn.Name = "BatteryHealthReportButton";
            reportBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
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
            head.Controls.Add(reportBtn);
            head.Controls.Add(rangeSeg);
            Action placeHead = delegate {
                if (head.ClientSize.Width > 0) {
                    rangeSeg.Location = new Point(Math.Max(S(180), head.ClientSize.Width - rangeSeg.Width), S(1));
                    reportBtn.Location = new Point(Math.Max(S(120), rangeSeg.Left - reportBtn.Width - S(8)), S(1));
                }
            };
            head.Resize += delegate { placeHead(); };
            placeHead();

            bool dailyEffective = estimate.EffectiveMode == BatteryEstimate.ModeDaily;
            string remPrefix = dailyEffective ? "预计剩余（日常）：" : "连续续航：";
            string ratePrefix = dailyEffective ? "日均耗电：" : "耗电：";
            string remVal = isCharging ? "充电中" : BatteryEstimate.FormatSummaryRemaining(estimate);
            if (dailyEffective && !isCharging && estimate.DrainPerDay.HasValue && estimate.DrainPerDay.Value >= 0.5 && curPct.HasValue && curPct.Value >= 10 && curPct.Value < 95 && estimate.EstimatedHoursLeft.HasValue && estimate.EstimatedHoursLeft.Value > 0) {
                double fullDays = Math.Round((estimate.EstimatedHoursLeft.Value * 100.0 / curPct.Value) / 24.0, 1);
                if (fullDays >= 0.5 && fullDays <= 365.0) {
                    remVal = remVal + "（满电约 " + fullDays.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " 天）";
                }
            }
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

        internal static List<ControlCenterDeviceItem> ApplyManualDeviceOrder(List<ControlCenterDeviceItem> items, IList<string> persistedOrder) {
            if (items == null || items.Count <= 1 || persistedOrder == null || persistedOrder.Count == 0) return items ?? new List<ControlCenterDeviceItem>();
            var ordered = new List<ControlCenterDeviceItem>(items.Count);
            var used = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < persistedOrder.Count; i++) {
                string key = persistedOrder[i];
                var found = items.Find(delegate(ControlCenterDeviceItem it) { return it != null && String.Equals(it.Key, key, StringComparison.Ordinal); });
                if (found != null && used.Add(found.Key)) ordered.Add(found);
            }
            for (int i = 0; i < items.Count; i++) {
                var it = items[i];
                if (it != null && used.Add(it.Key)) ordered.Add(it);
            }
            return ordered;
        }

        internal static List<string> ReorderDeviceKeys(IList<string> currentVisibleKeys, IList<string> persistedOrder, string draggedKey, int targetSlotIndex) {
            var result = new List<string>();
            if (String.IsNullOrEmpty(draggedKey)) {
                if (persistedOrder != null) result.AddRange(persistedOrder);
                return result;
            }
            var visible = new List<string>();
            if (currentVisibleKeys != null) {
                var seenVis = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < currentVisibleKeys.Count; i++) {
                    string k = currentVisibleKeys[i];
                    if (!String.IsNullOrEmpty(k) && seenVis.Add(k)) visible.Add(k);
                }
            }
            int oldIdx = visible.IndexOf(draggedKey);
            if (oldIdx < 0) {
                if (persistedOrder != null) result.AddRange(persistedOrder);
                return result;
            }
            int clampedSlot = Math.Max(0, Math.Min(visible.Count, targetSlotIndex));
            int insertIdx = clampedSlot > oldIdx ? clampedSlot - 1 : clampedSlot;
            visible.RemoveAt(oldIdx);
            visible.Insert(Math.Max(0, Math.Min(visible.Count, insertIdx)), draggedKey);

            // Preserve non-visible persisted keys (e.g., hidden/offline devices) in their relative tail order
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < visible.Count; i++) {
                if (seen.Add(visible[i])) result.Add(visible[i]);
            }
            if (persistedOrder != null) {
                for (int i = 0; i < persistedOrder.Count; i++) {
                    string k = persistedOrder[i];
                    if (!String.IsNullOrEmpty(k) && seen.Add(k)) result.Add(k);
                }
            }
            return result;
        }

        static bool AreKeyListsEqual(IList<string> a, IList<string> b) {
            if (a == null && b == null) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) {
                if (!String.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }

        void TryInheritMatchedShowcaseImages(AudioBindings pref) {
            if (pref == null || pref.ShowcaseDevices == null || pref.ShowcaseDevices.Count == 0) return;
            var copies = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < pref.ShowcaseDevices.Count; i++) {
                var sd = pref.ShowcaseDevices[i];
                if (sd == null || String.IsNullOrEmpty(sd.Id)) continue;
                string targetKey = WirelessLayout.FindMatchedActiveDeviceForShowcase(sd, owner, pref);
                if (String.IsNullOrEmpty(targetKey)) continue;
                if (!String.IsNullOrEmpty(pref.CustomCardImageForDevice(targetKey))) continue;
                string srcImg = pref.CustomCardImageForDevice(sd.Id);
                if (!String.IsNullOrEmpty(srcImg)) copies.Add(new KeyValuePair<string, string>(sd.Id, targetKey));
            }
            if (copies.Count == 0) return;
            UpdatePreferenceInPlace(delegate(AudioBindings p) {
                for (int i = 0; i < copies.Count; i++) {
                    string src = copies[i].Key;
                    string dst = copies[i].Value;
                    if (!String.IsNullOrEmpty(p.CustomCardImageForDevice(dst))) continue;
                    string img = p.CustomCardImageForDevice(src);
                    string fit = p.CustomCardImageFitForDevice(src);
                    if (!String.IsNullOrEmpty(img)) p.SetDeviceCustomCardImage(dst, img);
                    if (!String.IsNullOrEmpty(fit)) p.SetDeviceCustomCardImageFit(dst, fit);
                }
            });
        }

        internal void AddUnadaptedToShowcase(UnadaptedDevice u) {
            if (u == null) return;
            var pref = DeviceSettings.Current;
            var existing = DeviceSettings.FindShowcaseByVidPid(pref, u.VendorId, u.ProductId);
            if (existing != null) {
                selectedDeviceKey = existing.Id;
                userSelectedNoBattery = false;
                if (existing.Hidden) showHiddenDevices = true;
                RebuildCurrentPage();
                ShowNotice("「" + existing.Name + "」已在设备墙中", ControlCenterToastTone.Info);
                return;
            }
            string cleanName = UnadaptedDevice.CleanProduct(u.Product);
            if (String.IsNullOrEmpty(cleanName)) cleanName = String.Format("USB 设备 ({0:X4}:{1:X4})", u.VendorId, u.ProductId);
            string kind = ShowcaseDeviceEntry.NormalizeKind(u.InferredKind);
            string key = DeviceSettings.BuildUsbShowcaseKey(u.VendorId, u.ProductId, u.Product);
            var entry = new ShowcaseDeviceEntry {
                Id = key,
                Name = cleanName,
                Kind = kind,
                Subtitle = "USB 有线 · 设备墙展示",
                TransportLabel = "USB 有线",
                VendorId = u.VendorId,
                ProductId = u.ProductId,
                AudioRole = "none",
                ShowInTrayPanel = false,
                Hidden = false
            };
            if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.UpsertShowcaseDevice(p, entry, true); })) {
                selectedDeviceKey = entry.Id;
                userSelectedNoBattery = false;
                inspectedNoBatteryKey = null;
                RebuildCurrentPage();
                ShowNotice("已加入设备墙（仅用于展示，不入电量面板），支持直接拖入设备图片", ControlCenterToastTone.Success);
            }
        }

        void OpenAddShowcaseDialog() {
            if (closing || IsDisposed) return;
            using (var dlg = new AddShowcaseDeviceDialog(palette, dark, uiScale, owner.Audio, DeviceSettings.Current)) {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (closing || IsDisposed) return;
                var entries = dlg.ResultEntries != null && dlg.ResultEntries.Count > 0
                    ? dlg.ResultEntries
                    : (dlg.ResultEntry != null ? new List<ShowcaseDeviceEntry> { dlg.ResultEntry } : new List<ShowcaseDeviceEntry>());
                if (entries.Count == 0) return;
                bool pickImg = dlg.PickImageAfterAdd;
                if (UpdatePreference(delegate(AudioBindings p) {
                    for (int i = 0; i < entries.Count; i++) {
                        DeviceSettings.UpsertShowcaseDevice(p, entries[i], true);
                    }
                })) {
                    selectedDeviceKey = entries[0].Id;
                    userSelectedNoBattery = false;
                    if (pickImg) {
                        var createdItem = BuildDeviceItems().Find(delegate(ControlCenterDeviceItem it) { return it.Key == entries[0].Id; });
                        if (createdItem != null) OpenCustomCardImageFlow(createdItem, null, false);
                    } else if (entries.Count > 1) {
                        ShowNotice("已批量添加 " + entries.Count + " 台硬件到设备墙", ControlCenterToastTone.Success);
                    } else {
                        ShowNotice("已添加展示卡「" + entries[0].Name + "」，可直接拖入设备图片", ControlCenterToastTone.Success);
                    }
                }
            }
        }

        void RemoveShowcaseCard(ControlCenterDeviceItem item) {
            if (item == null || !item.IsShowcase) return;
            string prevImg = CustomDeviceCardImageStore.ResolveCardImagePath(DeviceSettings.Current, item.Key);
            if (selectedDeviceKey == item.Key) selectedDeviceKey = null;
            if (UpdatePreference(delegate(AudioBindings p) { DeviceSettings.RemoveShowcaseDevice(p, item.Key); })) {
                if (!String.IsNullOrEmpty(prevImg)) {
                    CustomDeviceCardImageStore.DeleteManagedCardImageIfUnreferenced(prevImg, DeviceSettings.Current);
                }
                ShowNotice("已从设备墙移除「" + item.Name + "」", ControlCenterToastTone.Success);
            }
        }

        void TriggerShowcasePrimaryAudio(ControlCenterDeviceItem scItem) {
            if (scItem == null || String.IsNullOrWhiteSpace(scItem.AudioRole)) return;
            string role = ShowcaseDeviceEntry.NormalizeAudioRole(scItem.AudioRole);
            if (role == "output" || role == "combo") {
                if (!scItem.AudioOutputAvailable || String.IsNullOrWhiteSpace(scItem.AudioOutputEndpointId)) {
                    ShowNotice("输出设备当前未连接", ControlCenterToastTone.Warning);
                    return;
                }
                owner.SelectAudioOutputById(scItem.AudioOutputEndpointId);
                ShowNotice("正在切换默认输出至「" + scItem.Name + "」…", ControlCenterToastTone.Info);
            } else if (role == "input") {
                if (!scItem.AudioInputAvailable || String.IsNullOrWhiteSpace(scItem.AudioInputEndpointId)) {
                    ShowNotice("麦克风当前未连接", ControlCenterToastTone.Warning);
                    return;
                }
                owner.SelectAudioInput(scItem.AudioInputEndpointId);
                ShowNotice("正在切换默认麦克风至「" + scItem.Name + "」…", ControlCenterToastTone.Info);
            }
        }

        void TriggerShowcaseMicMute(ControlCenterDeviceItem scItem) {
            if (scItem == null || String.IsNullOrWhiteSpace(scItem.AudioInputEndpointId)) return;
            if (!scItem.AudioInputAvailable || !scItem.AudioMicMuted.HasValue) {
                ShowNotice("当前无法读取该麦克风静音状态", ControlCenterToastTone.Warning);
                return;
            }
            bool nextMute = !scItem.AudioMicMuted.Value;
            owner.ToggleAudioEndpointMute(scItem.AudioInputEndpointId, nextMute);
            ShowNotice(nextMute ? "已请求静音麦克风…" : "已请求取消麦克风静音…", ControlCenterToastTone.Info);
        }

        Control BuildShowcaseDetailCard(ControlCenterDeviceItem item) {
            var card = CreateCard(new Padding(16, 16, 16, 14));
            card.Name = "ShowcaseDetailCard";
            var pref = DeviceSettings.Current;
            var entry = item.ShowcaseEntry ?? DeviceSettings.FindShowcaseDevice(pref, item.Key);
            if (entry == null) return card;

            var hero = new BufferedPanel { Dock = DockStyle.Top, Height = S(116), BackColor = palette.Card, Padding = Sp(8, 4, 8, 8) };
            bool hasImg = CustomDeviceCardImageStore.HasCustomCardImage(item.Key);
            Control thumbControl = null;
            if (hasImg) {
                var showcaseThumb = new ControlCenterHeroImageShowcase(
                    item.Key, palette, dark, uiScale, false, item.Hidden,
                    delegate { OpenCustomCardImageFlow(item, null, true); },
                    delegate(string droppedPath) { OpenCustomCardImageFlow(item, droppedPath, false); });
                showcaseThumb.Size = ControlCenterTokens.Sz(116, 88, uiScale);
                showcaseThumb.Location = new Point(S(8), S(10));
                hero.Controls.Add(showcaseThumb);
                thumbControl = showcaseThumb;
            } else {
                var iconBox = new Panel { Size = Sz(116, 88), Location = new Point(S(8), S(10)), BackColor = palette.Card };
                iconBox.Paint += delegate(object sender, PaintEventArgs e) {
                    var g = e.Graphics;
                    g.Clear(palette.Card);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    var pr = new RectangleF(2f, 2f, iconBox.Width - 4f, iconBox.Height - 4f);
                    Color tone = item.AudioMicMuted == true ? ThemePalette.LevelColor(10, dark) : palette.Accent;
                    CompactRenderer.Fill(g, pr, Color.FromArgb(dark ? 34 : 22, tone), 14f);
                    using (var p = VisualDesign.RoundRect(pr.X, pr.Y, pr.Width, pr.Height, 14f))
                    using (var pen = new Pen(Color.FromArgb(dark ? 88 : 64, tone), 1f)) g.DrawPath(pen, p);
                    float isz = S(34);
                    CompactRenderer.DrawSymbol(g, ControlCenterTokens.SymbolForKind(item.Kind), new RectangleF((iconBox.Width - isz) / 2f, (iconBox.Height - isz) / 2f, isz, isz), palette.Foreground);
                };
                hero.Controls.Add(iconBox);
                thumbControl = iconBox;
            }

            int textX = thumbControl.Right + S(14);
            var hName = new Label { Text = item.Name, Font = headingFont, ForeColor = palette.Foreground, BackColor = palette.Card, AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Location = new Point(textX, S(12)), Size = new Size(S(200), S(26)) };
            var hSub = new Label { Text = item.StateText ?? Localization.T("showcase.default_subtitle", "桌面展示"), Font = subFont, ForeColor = secondary, BackColor = palette.Card, AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Location = new Point(textX, S(40)), Size = new Size(S(200), S(20)) };
            var pickImgBtn = CreateActionButton(hasImg ? Localization.T("showcase.change_image_btn", "更换展示图") : Localization.T("showcase.set_image_btn", "设置展示图"), delegate { OpenCustomCardImageFlow(item, null, false); }, false, false, "sparkles");
            pickImgBtn.Name = "ShowcasePickImageButton";
            pickImgBtn.Location = new Point(textX, S(68));
            var removeBtn = CreateActionButton(Localization.T("showcase.remove_btn", "从设备墙移除"), delegate { RemoveShowcaseCard(item); }, false, true);
            removeBtn.Name = "RemoveShowcaseButton";
            removeBtn.Location = new Point(pickImgBtn.Right + S(8), S(68));
            var moreBtn = CreateActionButton("", delegate { ShowDeviceContextMenu(item, hero, new Point(Math.Max(0, hero.ClientSize.Width - S(160)), S(42))); }, false, false, "more");
            moreBtn.Size = ControlCenterTokens.Sz(32, 28, uiScale);
            hero.Controls.Add(hName);
            hero.Controls.Add(hSub);
            hero.Controls.Add(pickImgBtn);
            hero.Controls.Add(removeBtn);
            hero.Controls.Add(moreBtn);
            Action layoutHero = delegate {
                int cw = hero.ClientSize.Width;
                if (cw <= 0) return;
                thumbControl.Size = ControlCenterTokens.Sz(116, 88, uiScale);
                thumbControl.Location = new Point(S(8), S(10));
                int tx = thumbControl.Right + S(14);
                moreBtn.Location = new Point(Math.Max(tx + S(60), cw - moreBtn.Width - S(4)), S(12));
                int maxTitleW = Math.Max(S(100), moreBtn.Left - tx - S(10));
                hName.Bounds = new Rectangle(tx, S(12), maxTitleW, S(26));
                hSub.Bounds = new Rectangle(tx, S(40), maxTitleW, S(20));
                pickImgBtn.Location = new Point(tx, S(68));
                if (pickImgBtn.Right + S(8) + removeBtn.Width > cw - S(8)) {
                    removeBtn.Location = new Point(tx, pickImgBtn.Bottom + S(6));
                } else {
                    removeBtn.Location = new Point(pickImgBtn.Right + S(8), S(68));
                }
                int neededH = Math.Max(S(116), removeBtn.Bottom + S(10));
                if (hero.Height != neededH) hero.Height = neededH;
            };
            hero.Resize += delegate { layoutHero(); };
            layoutHero();

            var rows = new List<Control>();
            // Rename
            var nameInput = new ControlCenterTextBox(item.Name, palette, dark, subFont, 224, uiScale) { Name = "DeviceRenameTextBox" };
            nameInput.Committed += delegate {
                if (rebuilding || closing || IsDisposed) return;
                string trimmed = DeviceSettings.CleanBoundedText(nameInput.ValueText, 48);
                if (String.IsNullOrEmpty(trimmed) || trimmed == item.Name) return;
                if (UpdatePreference(delegate(AudioBindings p) {
                    var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                    if (target != null) target.Name = trimmed;
                })) ShowNotice("展示卡名称已保存", ControlCenterToastTone.Success);
            };
            rows.Add(CreateSettingRow("显示名称", "展示卡标题", nameInput, true, false, 110));

            // Subtitle
            var subInput = new ControlCenterTextBox(entry.Subtitle ?? "", palette, dark, subFont, 224, uiScale) { Name = "ShowcaseSubtitleTextBox" };
            subInput.Committed += delegate {
                if (rebuilding || closing || IsDisposed) return;
                string trimmed = DeviceSettings.CleanBoundedText(subInput.ValueText, 64);
                if (trimmed == entry.Subtitle) return;
                if (UpdatePreference(delegate(AudioBindings p) {
                    var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                    if (target != null) target.Subtitle = trimmed;
                })) ShowNotice("展示副标题已保存", ControlCenterToastTone.Success);
            };
            rows.Add(CreateSettingRow("展示副标题", "纯展示卡下方的自定义短句（如“USB 有线”“客制化”）", subInput, true, false, 110));

            // Kind selector (dark-themed picker button + ThemedContextMenu; no native white ComboBox)
            string[] kindCodes = ShowcaseKindCatalog.AllCodes;
            string[] kindLabels = ShowcaseKindCatalog.AllLabels;
            int kSel = Array.IndexOf(kindCodes, ShowcaseDeviceEntry.NormalizeKind(entry.Kind));
            if (kSel < 0) kSel = kindCodes.Length - 1;
            ControlCenterButton kindBtn = null;
            kindBtn = new ControlCenterButton(kindLabels[kSel] + " ▾", palette, dark, subFont, ControlCenterButtonVariant.Secondary, null, uiScale) {
                Name = "ShowcaseKindCombo",
                Size = Sz(184, ControlCenterTokens.ButtonHeight)
            };
            kindBtn.Click += delegate {
                if (rebuilding || closing || IsDisposed) return;
                Screen scr = Screen.FromControl(this) ?? Screen.PrimaryScreen;
                int maxMenuH = scr != null ? Math.Max(420, scr.WorkingArea.Height - S(64)) : 640;
                var menu = new ContextMenuStrip { MaximumSize = new Size(Math.Max(240, S(260)), maxMenuH) };
                for (int ki = 0; ki < kindLabels.Length; ki++) {
                    int idx = ki;
                    var mi = new ToolStripMenuItem(kindLabels[ki]) { Checked = idx == kSel };
                    mi.Click += delegate {
                        string nextKind = kindCodes[idx];
                        if (nextKind == entry.Kind) return;
                        UpdatePreference(delegate(AudioBindings p) {
                            var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                            if (target != null) target.Kind = nextKind;
                        });
                    };
                    menu.Items.Add(mi);
                }
                ThemedContextMenu.Apply(menu);
                ThemedDropdownHelper.ShowToggleMenu(this, kindBtn, menu, "showcase_kind_menu");
            };
            rows.Add(CreateSettingRow("设备品类图标", "无自定义图片时显示的矢量图标类型", kindBtn, true));

            // Audio quick-control actions (if linked)
            if (entry.HasAudioCapability) {
                var actFlow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty };
                string role = ShowcaseDeviceEntry.NormalizeAudioRole(entry.AudioRole);
                if (role == "output" || role == "combo") {
                    var outBtn = CreateActionButton(item.AudioIsDefaultOutput ? "当前默认输出" : "设为默认输出", delegate { TriggerShowcasePrimaryAudio(item); }, item.AudioIsDefaultOutput, false, "speaker");
                    outBtn.Enabled = item.AudioOutputAvailable;
                    outBtn.Margin = Sp(0, 0, 8, 0);
                    actFlow.Controls.Add(outBtn);
                } else {
                    var inBtn = CreateActionButton(item.AudioIsDefaultInput ? "当前默认麦克风" : "设为默认麦克风", delegate { TriggerShowcasePrimaryAudio(item); }, item.AudioIsDefaultInput, false, "mic");
                    inBtn.Enabled = item.AudioInputAvailable;
                    inBtn.Margin = Sp(0, 0, 8, 0);
                    actFlow.Controls.Add(inBtn);
                }
                if (role == "input" || (role == "combo" && !String.IsNullOrWhiteSpace(entry.InputEndpointId))) {
                    bool muted = item.AudioMicMuted == true;
                    var micBtn = CreateActionButton(muted ? "取消静音" : "麦克风静音", delegate { TriggerShowcaseMicMute(item); }, false, muted, muted ? "mic-off" : "mic");
                    micBtn.Enabled = item.AudioInputAvailable && item.AudioMicMuted.HasValue;
                    actFlow.Controls.Add(micBtn);
                }
                rows.Add(CreateSettingRow("音频快捷控制", item.StateText, actFlow, true));
            }

            // Tray popup sync is now available for ALL showcase cards (audio & non-audio display cards).
            var trayToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "ShowcaseSyncTrayToggle", Checked = entry.ShowInTrayPanel };
            trayToggle.Toggled += delegate {
                bool nextShow = trayToggle.Checked;
                UpdatePreferenceInPlace(delegate(AudioBindings p) {
                    var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                    if (target != null) target.ShowInTrayPanel = nextShow;
                }, delegate {
                    entry.ShowInTrayPanel = nextShow;
                    ShowNotice(nextShow ? "已同步到托盘主面板（绝不进入任务栏电量或小组件）" : "已取消托盘主面板同步", ControlCenterToastTone.Success);
                });
            };
            rows.Add(CreateSettingRow("同步显示到托盘主面板", "默认关闭；开启后在环形/电量条/网格三种布局均展示该卡（支持铭牌、快捷动作与声波律动；绝不进入任务栏电量）", trayToggle, true));

            // Fun Showcase Playground (A: quick action, C: collector tag/specs/companion days, D: ambient glow & supporter finishes)
            var activeSupporter = SupporterBadgeVerifier.ResolveActive(pref);
            string curActType = ShowcaseDeviceEntry.NormalizeActionType(entry.ActionType);
            string[] actCodes = { "none", "photo", "url", "scene" };
            string[] actLabels = { "打开设备详情", "查看高清铭牌", "打开网页/驱动", "切换联动场景" };
            int curActIdx = Math.Max(0, Array.IndexOf(actCodes, curActType));
            ControlCenterButton actTypeBtn = null;
            actTypeBtn = new ControlCenterButton(actLabels[curActIdx] + " ▾", palette, dark, subFont, ControlCenterButtonVariant.Secondary, null, uiScale) {
                Name = "ShowcaseActionTypeCombo",
                Size = Sz(168, ControlCenterTokens.ButtonHeight)
            };
            actTypeBtn.Click += delegate {
                if (rebuilding || closing || IsDisposed) return;
                var menu = new ContextMenuStrip();
                for (int ai = 0; ai < actCodes.Length; ai++) {
                    string aCode = actCodes[ai];
                    var mi = new ToolStripMenuItem(actLabels[ai]) { Checked = aCode == curActType };
                    mi.Click += delegate {
                        UpdatePreference(delegate(AudioBindings p) {
                            var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                            if (target == null) return;
                            target.ActionType = aCode;
                            if (aCode == "scene" && String.IsNullOrWhiteSpace(target.ActionTarget)) {
                                if (p.SceneAutomation == null) p.SceneAutomation = new SceneAutomationSettings();
                                p.SceneAutomation.EnsurePresets();
                                if (p.SceneAutomation.Presets.Count > 0) target.ActionTarget = p.SceneAutomation.Presets[0].Id;
                            } else if (aCode != "url" && aCode != "scene") {
                                target.ActionTarget = null;
                            }
                        });
                    };
                    menu.Items.Add(mi);
                }
                ThemedContextMenu.Apply(menu);
                ThemedDropdownHelper.ShowToggleMenu(this, actTypeBtn, menu, "showcase_act_menu");
            };
            rows.Add(CreateSettingRow("点击卡片动作", "设置托盘面板中点击该展示卡时执行的趣味快捷动作（无硬件写入）", actTypeBtn, true));

            if (curActType == "url") {
                var urlBox = new ControlCenterTextBox(entry.ActionTarget ?? "", palette, dark, subFont, 210, uiScale) { Name = "ShowcaseActionUrlInput" };
                urlBox.InnerBox.Leave += delegate {
                    string val = (urlBox.ValueText ?? "").Trim();
                    if (val.Length > 0 && !ShowcaseDeviceEntry.IsSafeActionUrl(val)) {
                        ShowNotice("请输入以 https:// 或 http:// 开头的有效链接");
                        return;
                    }
                    if (!String.Equals(val, entry.ActionTarget ?? "", StringComparison.Ordinal)) {
                        UpdatePreference(delegate(AudioBindings p) {
                            var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                            if (target != null) target.ActionTarget = val.Length == 0 ? null : val;
                        });
                    }
                };
                rows.Add(CreateSettingRow("驱动/网页链接", "填写官网驱动、网页驱动或社区链接（仅支持 http/https）", urlBox, true));
            } else if (curActType == "scene") {
                var scCfg = (pref.SceneAutomation ?? new SceneAutomationSettings()).Clone();
                scCfg.EnsurePresets();
                string curSceneId = entry.ActionTarget ?? "";
                var matchedRule = scCfg.Presets.Find(delegate(ScenePresetRule r) { return r != null && String.Equals(r.Id, curSceneId, StringComparison.OrdinalIgnoreCase); });
                string scBtnLabel = matchedRule != null ? matchedRule.Name : (scCfg.Presets.Count > 0 ? scCfg.Presets[0].Name : "选择场景");
                ControlCenterButton sceneBtn = null;
                sceneBtn = new ControlCenterButton(scBtnLabel + " ▾", palette, dark, subFont, ControlCenterButtonVariant.Secondary, null, uiScale) {
                    Name = "ShowcaseActionSceneCombo",
                    Size = Sz(168, ControlCenterTokens.ButtonHeight)
                };
                sceneBtn.Click += delegate {
                    if (rebuilding || closing || IsDisposed) return;
                    var menu = new ContextMenuStrip();
                    for (int si = 0; si < scCfg.Presets.Count; si++) {
                        var r = scCfg.Presets[si];
                        if (r == null) continue;
                        string rid = r.Id;
                        var mi = new ToolStripMenuItem(EscapeMenuMnemonic(r.Name)) { Checked = String.Equals(rid, curSceneId, StringComparison.OrdinalIgnoreCase) };
                        mi.Click += delegate {
                            UpdatePreference(delegate(AudioBindings p) {
                                var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                                if (target != null) target.ActionTarget = rid;
                            });
                        };
                        menu.Items.Add(mi);
                    }
                    ThemedContextMenu.Apply(menu);
                    ThemedDropdownHelper.ShowToggleMenu(this, sceneBtn, menu, "showcase_scene_menu");
                };
                rows.Add(CreateSettingRow("绑定场景预设", "点卡即可一键切换/退出对应游戏、会议或专注场景", sceneBtn, true));
            }

            var tagBox = new ControlCenterTextBox(entry.BadgeTag ?? "", palette, dark, subFont, 160, uiScale) { Name = "ShowcaseBadgeTagInput" };
            tagBox.InnerBox.Leave += delegate {
                string clean = DeviceSettings.CleanBoundedText(tagBox.ValueText, 16);
                if (!String.Equals(clean ?? "", entry.BadgeTag ?? "", StringComparison.Ordinal)) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) {
                        var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                        if (target != null) target.BadgeTag = clean;
                    }, delegate { entry.BadgeTag = clean; ShowNotice("个性铭牌短签已保存", ControlCenterToastTone.Success); });
                }
            };
            rows.Add(CreateSettingRow("个性铭牌短签", "最多 16 字，如“磁轴 · 8K”“客制化铝坨坨”，同步展示在卡片与海报", tagBox, true));

            var specsBox = new ControlCenterTextBox(entry.SpecsText ?? "", palette, dark, subFont, 210, uiScale) { Name = "ShowcaseSpecsInput" };
            specsBox.InnerBox.Leave += delegate {
                string clean = DeviceSettings.CleanBoundedText(specsBox.ValueText, 64);
                if (!String.Equals(clean ?? "", entry.SpecsText ?? "", StringComparison.Ordinal)) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) {
                        var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                        if (target != null) target.SpecsText = clean;
                    }, delegate { entry.SpecsText = clean; ShowNotice("参数档案备注已保存", ControlCenterToastTone.Success); });
                }
            };
            rows.Add(CreateSettingRow("参数档案备注", "最多 64 字，如“佳达隆磁玉轴 · 49g · 三模”，悬停铭牌与大图可见", specsBox, true));

            var acqBox = new ControlCenterTextBox(entry.AcquiredDate ?? "", palette, dark, subFont, 140, uiScale) { Name = "ShowcaseAcquiredDateInput" };
            acqBox.InnerBox.Leave += delegate {
                string raw = (acqBox.ValueText ?? "").Trim();
                if (raw.Length > 0 && ShowcaseDeviceEntry.CleanIsoDate(raw) == null) {
                    ShowNotice("入手日期请使用 yyyy-MM-dd 格式（如 2026-08-18）");
                    return;
                }
                string clean = ShowcaseDeviceEntry.CleanIsoDate(raw);
                if (!String.Equals(clean ?? "", entry.AcquiredDate ?? "", StringComparison.Ordinal)) {
                    UpdatePreferenceInPlace(delegate(AudioBindings p) {
                        var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                        if (target != null) target.AcquiredDate = clean;
                    }, delegate { entry.AcquiredDate = clean; ShowNotice("入手日期已保存", ControlCenterToastTone.Success); });
                }
            };
            string daysSub = entry.FormatCompanionDays(DateTime.Now);
            rows.Add(CreateSettingRow("入手日期", (String.IsNullOrEmpty(daysSub) ? "格式 yyyy-MM-dd，纯本地计算陪伴天数" : ("当前" + daysSub + " · 格式 yyyy-MM-dd")), acqBox, true));

            string curAmb = ShowcaseDeviceEntry.NormalizeAmbientStyle(entry.AmbientStyle);
            string[] ambCodes = { "none", "subtle", "gold", "aurora", "obsidian", "sakura", "cyber" };
            string[] ambLabels = { "无", "柔光", "曜金", "极光", "黑曜", "樱霞", "赛博" };
            var ambFlow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, BackColor = palette.Card, Margin = Padding.Empty };
            var ambBtns = new List<ControlCenterButton>();
            for (int mi = 0; mi < ambCodes.Length; mi++) {
                string aCode = ambCodes[mi];
                string aLabel = ambLabels[mi];
                bool isPaid = ShowcaseDeviceEntry.IsSupporterOnlyAmbientStyle(aCode);
                var ambBtn = CreateActionButton(aLabel, null, curAmb == aCode, false,
                    isPaid && activeSupporter == null ? "lock" : null);
                ambBtn.Click += delegate {
                    if (isPaid && activeSupporter == null) {
                        if (SupporterTrialManager.IsTrialActive || SupporterTrialManager.CanStartTodayTrial) {
                            string msg;
                            if (SupporterTrialManager.TryStartTrial(aCode, out msg)) {
                                curAmb = aCode;
                                UpdatePreferenceInPlace(delegate(AudioBindings p) {
                                    var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                                    if (target != null) target.AmbientStyle = aCode;
                                }, delegate {
                                    entry.AmbientStyle = aCode;
                                    for (int j = 0; j < ambBtns.Count; j++) ambBtns[j].SetVariant(ambCodes[j] == curAmb ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary);
                                    var matchCards = pageHost != null ? pageHost.Controls.Find("OverviewCard-" + item.Key, true) : null;
                                    if (matchCards != null) {
                                        for (int ci = 0; ci < matchCards.Length; ci++) {
                                            var oc = matchCards[ci] as ControlCenterOverviewCard;
                                            if (oc != null) oc.RefreshShowcaseAmbient(aCode);
                                        }
                                    }
                                    ShowNotice(msg, ControlCenterToastTone.Success);
                                });
                                return;
                            }
                            ShowNotice(msg, ControlCenterToastTone.Info);
                            OpenSupporterHonorDialog();
                            return;
                        }
                        ShowNotice("今日 5 分钟典藏流光体验已使用，赞赏即可永久使用全部 5 款卡片流光质感", ControlCenterToastTone.Info);
                        OpenSupporterHonorDialog();
                        return;
                    }
                    curAmb = aCode;
                    UpdatePreferenceInPlace(delegate(AudioBindings p) {
                        var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                        if (target != null) target.AmbientStyle = aCode;
                    }, delegate {
                        entry.AmbientStyle = aCode;
                        for (int j = 0; j < ambBtns.Count; j++) ambBtns[j].SetVariant(ambCodes[j] == curAmb ? ControlCenterButtonVariant.Primary : ControlCenterButtonVariant.Secondary);
                        var matchCards = pageHost != null ? pageHost.Controls.Find("OverviewCard-" + item.Key, true) : null;
                        if (matchCards != null) {
                            for (int ci = 0; ci < matchCards.Length; ci++) {
                                var oc = matchCards[ci] as ControlCenterOverviewCard;
                                if (oc != null) oc.RefreshShowcaseAmbient(aCode);
                            }
                        }
                        ShowNotice("已切换卡片流光：" + aLabel, ControlCenterToastTone.Success);
                    });
                };
                ambBtn.Margin = Sp(0, 0, 4, 4);
                ambBtns.Add(ambBtn);
                ambFlow.Controls.Add(ambBtn);
            }
            string ambSub = activeSupporter != null
                ? "已激活支持者权益，可自由切换全部 7 款卡片流光质感"
                : (SupporterTrialManager.IsTrialActive
                    ? ("典藏体验中（剩余 " + SupporterTrialManager.RemainingSeconds + " 秒），体验期内可任意切换全部 5 款典藏质感")
                    : (SupporterTrialManager.CanStartTodayTrial
                        ? "「无 / 柔光」免费使用；每日可点击任意典藏质感免费体验 5 分钟（赞赏永久解锁）"
                        : "今日 5 分钟典藏体验已用完，明日刷新；赞赏可永久解锁全部质感与荣誉徽章"));
            rows.Add(CreateSettingRow("卡片氛围流光", ambSub, ambFlow, true));

            // Re-bind audio endpoint selector (dark-themed picker button + ThemedContextMenu; preserves offline state clearly)
            var bindLabels = new List<string>();
            var bindTargets = new List<KeyValuePair<string, string>>(); // (role, endpointId)
            bool isComboEntry = String.Equals(entry.AudioRole, "combo", StringComparison.OrdinalIgnoreCase);
            bool hasBoundEndpoint = !String.IsNullOrWhiteSpace(entry.OutputEndpointId) || !String.IsNullOrWhiteSpace(entry.InputEndpointId);
            if (isComboEntry) {
                bindLabels.Add("双端点组合（输出 + 麦克风）");
                bindTargets.Add(new KeyValuePair<string, string>("__keep_combo__", null));
            }
            bindLabels.Add("不绑定音频（纯展示）");
            bindTargets.Add(new KeyValuePair<string, string>("none", null));
            int selBindIdx = 0;
            bool matchedLive = isComboEntry;
            if (owner.Audio != null && owner.Audio.Devices != null) {
                for (int i = 0; i < owner.Audio.Devices.Length; i++) {
                    var ad = owner.Audio.Devices[i];
                    if (ad == null || String.IsNullOrWhiteSpace(ad.Id)) continue;
                    string rKey = ad.Flow == 0 ? "output" : "input";
                    string prefix = ad.Flow == 0 ? "输出 · " : "麦克风 · ";
                    bindLabels.Add(prefix + (ad.Name ?? ad.Id));
                    bindTargets.Add(new KeyValuePair<string, string>(rKey, ad.Id));
                    if (!isComboEntry &&
                        ((rKey == "output" && AudioControl.SameId(entry.OutputEndpointId, ad.Id)) ||
                         (rKey == "input" && AudioControl.SameId(entry.InputEndpointId, ad.Id) && entry.AudioRole == "input"))) {
                        selBindIdx = bindTargets.Count - 1;
                        matchedLive = true;
                    }
                }
            }
            string currentAudioBtnLabel = (!isComboEntry && hasBoundEndpoint && !matchedLive)
                ? "已绑定（当前离线）"
                : SafeEllipsis(bindLabels[Math.Max(0, Math.Min(bindLabels.Count - 1, selBindIdx))], 18);
            ControlCenterButton audioBindBtn = null;
            audioBindBtn = new ControlCenterButton(currentAudioBtnLabel + " ▾", palette, dark, subFont, ControlCenterButtonVariant.Secondary, null, uiScale) {
                Name = "ShowcaseDetailAudioCombo",
                Size = Sz(224, ControlCenterTokens.ButtonHeight)
            };
            audioBindBtn.Click += delegate {
                if (rebuilding || closing || IsDisposed) return;
                var menu = new ContextMenuStrip();
                for (int bi = 0; bi < bindLabels.Count; bi++) {
                    int idx = bi;
                    var pick = bindTargets[bi];
                    bool isChecked = matchedLive ? (bi == selBindIdx) : (pick.Key == "none" && !hasBoundEndpoint);
                    var mi = new ToolStripMenuItem(EscapeMenuMnemonic(bindLabels[bi])) { Checked = isChecked };
                    mi.Click += delegate {
                        if (pick.Key == "__keep_combo__") return;
                        UpdatePreference(delegate(AudioBindings p) {
                            var target = DeviceSettings.FindShowcaseDevice(p, item.Key);
                            if (target == null) return;
                            target.AudioRole = pick.Key;
                            target.OutputEndpointId = pick.Key == "output" ? pick.Value : null;
                            target.InputEndpointId = pick.Key == "input" ? pick.Value : null;
                        });
                    };
                    menu.Items.Add(mi);
                }
                ThemedContextMenu.Apply(menu);
                ThemedDropdownHelper.ShowToggleMenu(this, audioBindBtn, menu, "showcase_audio_menu");
            };
            rows.Add(CreateSettingRow("绑定音频端点", "可随时为展示卡关联独立麦克风、音箱或耳机端点", audioBindBtn, true));

            // Order buttons (keeps split-details view and keyboard navigation able to reorder showcase cards)
            var allSupportedForOrder = BuildDeviceItems().FindAll(delegate(ControlCenterDeviceItem it) { return it.Capability == DeviceBatteryCapability.Supported; });
            allSupportedForOrder = ApplyManualDeviceOrder(allSupportedForOrder, pref.DeviceOrder);
            var currentOrder = new List<string>(allSupportedForOrder.Count);
            for (int oi = 0; oi < allSupportedForOrder.Count; oi++) currentOrder.Add(allSupportedForOrder[oi].Key);
            int orderIdx = currentOrder.IndexOf(item.Key);
            if (orderIdx >= 0 && currentOrder.Count > 1) {
                var orderBtns = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, BackColor = palette.Card, Margin = Padding.Empty, Padding = Padding.Empty };
                var topBtn = CreateActionButton("置顶", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        DeviceSettings.MoveDevice(p, item.Key, 0, currentOrder);
                        p.DeviceSortMode = "manual";
                    })) {
                        ShowNotice("已将「" + item.Name + "」置顶", ControlCenterToastTone.Success);
                    }
                });
                topBtn.Name = "DeviceMoveTopButton";
                topBtn.Enabled = orderIdx > 0;
                topBtn.Margin = Sp(0, 0, 6, 0);

                var upBtn = CreateActionButton("上移", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        DeviceSettings.MoveDevice(p, item.Key, orderIdx - 1, currentOrder);
                        p.DeviceSortMode = "manual";
                    })) {
                        ShowNotice("已将「" + item.Name + "」上移一位", ControlCenterToastTone.Success);
                    }
                });
                upBtn.Name = "DeviceMoveUpButton";
                upBtn.Enabled = orderIdx > 0;
                upBtn.Margin = Sp(0, 0, 6, 0);

                var downBtn = CreateActionButton("下移", delegate {
                    if (UpdatePreference(delegate(AudioBindings p) {
                        DeviceSettings.MoveDevice(p, item.Key, orderIdx + 1, currentOrder);
                        p.DeviceSortMode = "manual";
                    })) {
                        ShowNotice("已将「" + item.Name + "」下移一位", ControlCenterToastTone.Success);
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
                var orderRow = CreateSettingRow("设备墙排序", "当前第 " + (orderIdx + 1) + " / " + currentOrder.Count + " 位（总览视图也支持直接拖拽排序）", orderBtns, true);
                orderRow.Name = "DeviceOrderRow";
                rows.Add(orderRow);
            }

            // Visibility toggle
            var showToggle = new ControlCenterToggle(palette, dark, uiScale) { Name = "DeviceShowInMainToggle", Checked = !item.Hidden };
            showToggle.Toggled += delegate {
                bool nextHidden = !showToggle.Checked;
                if (!UpdatePreference(delegate(AudioBindings p) { DeviceSettings.SetShowcaseDeviceHidden(p, item.Key, nextHidden); })) {
                    RebuildCurrentPage();
                }
            };
            rows.Add(CreateSettingRow("在设备墙显示", "关闭后临时隐藏此展示卡，可随时点击「显示已隐藏」恢复", showToggle, true));

            for (int i = rows.Count - 1; i >= 0; i--) card.Controls.Add(rows[i]);
            card.Controls.Add(hero);
            return card;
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
                ThemePalette.ActiveStyle(),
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
                    ShowNotice(Localization.Format("menu.custom_card_image.applied", "已将「{0}」图片存入个人素材库（升级软件不丢失，可在卡片右键菜单导出或定位）", item.Name));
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

        void OpenDeskSetupPosterDialog(IList<ControlCenterDeviceItem> displayItems) {
            var pref = DeviceSettings.Current;
            var posterItems = new List<DeskSetupPosterItem>();
            if (displayItems != null) {
                for (int i = 0; i < displayItems.Count && posterItems.Count < 12; i++) {
                    var it = displayItems[i];
                    if (it == null || it.Hidden) continue;
                    bool online = it.Battery != null && it.Battery.Fresh;
                    bool charging = online && it.Battery.Charging;
                    string eta = null;
                    if (!it.IsShowcase && online && !charging) {
                        var hist = owner.GetDeviceHistory(it.Key, 168);
                        var est = BatteryEstimate.Summarize(hist, it.Battery.Percent, false, pref.BatteryEstimateMode);
                        if (est.EstimatedHoursLeft.HasValue) eta = BatteryEstimate.FormatSummaryRemaining(est);
                    }
                    var scEntry = it.IsShowcase ? DeviceSettings.FindShowcaseDevice(pref, it.Key) : null;
                    posterItems.Add(new DeskSetupPosterItem {
                        Key = it.Key,
                        Name = it.Name,
                        Kind = it.Kind,
                        Percent = it.Battery != null ? it.Battery.Percent : (int?)null,
                        Charging = charging,
                        Online = online,
                        IsShowcase = it.IsShowcase,
                        StatusLine = it.StateText,
                        EtaLine = eta,
                        BadgeTag = scEntry != null ? scEntry.BadgeTag : null,
                        SpecsText = scEntry != null ? scEntry.SpecsText : null,
                        CompanionText = scEntry != null ? scEntry.FormatCompanionDays(DateTime.Now) : null,
                        AmbientStyle = scEntry != null ? scEntry.AmbientStyle : null,
                        CustomImagePath = CustomDeviceCardImageStore.ResolveCardImagePath(pref, it.Key),
                        CustomImageFit = CustomDeviceCardImageStore.ResolveCardImageFit(pref, it.Key)
                    });
                }
            }
            var badge = SupporterBadgeVerifier.ResolveActive(pref);
            using (var dlg = new DeskSetupPosterDialog(palette, dark, posterItems, badge, delegate {
                if (!closing && !IsDisposed) OpenSupportSection();
            })) {
                dlg.ShowDialog(this);
            }
        }

        void OpenBatteryHealthReportDialog() {
            var all = BuildDeviceItems();
            var inputs = new List<DeviceHealthInput>();
            for (int i = 0; i < all.Count; i++) {
                var it = all[i];
                if (it == null || it.IsShowcase || it.IsAudioOnly || it.Capability != DeviceBatteryCapability.Supported) continue;
                inputs.Add(new DeviceHealthInput {
                    DeviceId = it.Key,
                    Name = it.Name,
                    Kind = it.Kind,
                    CurrentPercent = it.Battery != null ? it.Battery.Percent : (int?)null,
                    Charging = it.Battery != null && it.Battery.Fresh && it.Battery.Charging,
                    Online = it.Battery != null && it.Battery.Fresh
                });
            }
            using (var dlg = new BatteryHealthReportDialog(palette, dark, inputs, owner.BatteryHistory, owner.DailySummary)) {
                dlg.ShowDialog(this);
            }
        }

    }
    internal interface IRawInputRegistry {
        MouseActivityNative.Registration[] Registered();
        bool Register(MouseActivityNative.Registration[] items);
    }

    internal sealed class RawInputRegistry : IRawInputRegistry {
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern uint GetRegisteredRawInputDevices([Out] MouseActivityNative.Registration[] devices, ref uint count, uint size);
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool RegisterRawInputDevices([In] MouseActivityNative.Registration[] devices, uint count, uint size);
        static readonly uint ItemSize = (uint)Marshal.SizeOf(typeof(MouseActivityNative.Registration));

        // Null when the table cannot be read; the caller must then leave it alone.
        public MouseActivityNative.Registration[] Registered() {
            uint count = 0;
            if (GetRegisteredRawInputDevices(null, ref count, ItemSize) == UInt32.MaxValue) return null;
            if (count == 0) return new MouseActivityNative.Registration[0];
            var items = new MouseActivityNative.Registration[count];
            uint read = GetRegisteredRawInputDevices(items, ref count, ItemSize);
            if (read == UInt32.MaxValue) return null;
            Array.Resize(ref items, (int)read);
            return items;
        }
        public bool Register(MouseActivityNative.Registration[] items) { return RegisterRawInputDevices(items, (uint)items.Length, ItemSize); }
    }

    // Windows keeps one Raw Input registration per usage for the whole process, and the tray listener already owns
    // mouse and keyboard. This borrows both and puts the previous registrations back; a plain RIDEV_REMOVE is sent
    // only for a usage nobody had registered. Windows does not report RIDEV_DEVNOTIFY when the table is read, so a
    // background registration gets it back explicitly: without it the tray listener would miss hotplug changes.
    internal sealed class RawInputLoan {
        readonly IRawInputRegistry registry;
        readonly Dictionary<ushort, MouseActivityNative.Registration> prior = new Dictionary<ushort, MouseActivityNative.Registration>();
        IntPtr target;
        internal RawInputLoan(IRawInputRegistry registry) { this.registry = registry; }
        internal bool Active { get { return target != IntPtr.Zero; } }
        internal bool DisplacedPrior { get { return Active && prior.Count > 0; } }
        static bool Ours(MouseActivityNative.Registration item) { return item.UsagePage == 1 && (item.Usage == 2 || item.Usage == 6); }

        internal bool Acquire(IntPtr window) {
            if (Active || window == IntPtr.Zero) return false;
            var existing = registry.Registered();
            if (existing == null) return false;
            prior.Clear();
            foreach (var item in existing) {
                if (!Ours(item) || item.Target == window) continue;
                var saved = item;
                if ((saved.Flags & MouseActivityNative.InputSink) != 0) saved.Flags |= MouseActivityNative.DeviceNotify;
                prior[item.Usage] = saved;
            }
            target = window;
            if (registry.Register(new[] { Entry(2, 0, window), Entry(6, 0, window) })) return true;
            Release();
            return false;
        }

        internal void Release() {
            if (!Active) return;
            IntPtr mine = target;
            target = IntPtr.Zero;
            var current = registry.Registered();
            foreach (ushort usage in new ushort[] { 2, 6 }) {
                // Someone else took the usage over, or removed it, in the meantime: their state wins.
                if (current != null && !Array.Exists(current, delegate(MouseActivityNative.Registration item) { return Ours(item) && item.Usage == usage && item.Target == mine; })) continue;
                MouseActivityNative.Registration previous;
                if (prior.TryGetValue(usage, out previous) && registry.Register(new[] { previous })) continue;
                if (prior.ContainsKey(usage)) SafeDiagnostic.Transition("input_highlight", "restore_failed:" + usage);
                if (!registry.Register(new[] { Entry(usage, MouseActivityNative.Remove, IntPtr.Zero) })) SafeDiagnostic.Transition("input_highlight", "remove_failed:" + usage);
            }
            prior.Clear();
        }

        static MouseActivityNative.Registration Entry(ushort usage, uint flags, IntPtr window) {
            return new MouseActivityNative.Registration { UsagePage = 1, Usage = usage, Flags = flags, Target = window };
        }
    }

    // Foreground only (dwFlags 0). MouseActivityListener does the reading: it takes the packet header and the device
    // name, never keys, buttons or movement. It gets no window here, so it does not register anything itself.
    internal sealed class ForegroundInputHighlight : IDisposable {
        sealed class InputWindow : NativeWindow {
            readonly ForegroundInputHighlight host;
            internal InputWindow(ForegroundInputHighlight host) { this.host = host; }
            void Forward(ref Message m) { base.WndProc(ref m); }
            protected override void WndProc(ref Message m) {
                if (m.Msg == MouseActivityListener.InputMessage && host.listener != null) host.listener.ProcessWindowMessage(ref m, Forward);
                else base.WndProc(ref m);
            }
        }
        readonly RawInputLoan loan;
        readonly Action<MouseActivitySource> callback;
        readonly Action<Action> dispatch;
        MouseActivityListener listener;
        InputWindow window;

        internal ForegroundInputHighlight(IRawInputRegistry registry, Action<MouseActivitySource> callback, Action<Action> dispatch) {
            loan = new RawInputLoan(registry);
            this.callback = callback;
            this.dispatch = dispatch;
        }
        internal bool DisplacedListener { get { return loan.DisplacedPrior; } }

        internal bool Start(IntPtr parent) {
            window = new InputWindow(this);
            window.CreateHandle(new CreateParams { Caption = "MyFinder Input Highlight", Parent = parent, Style = 0x40000000 });   // hidden WS_CHILD
            listener = new MouseActivityListener(callback, dispatch, new MouseActivityNative(true), delegate { return System.Diagnostics.Stopwatch.GetTimestamp() / Math.Max(1, System.Diagnostics.Stopwatch.Frequency / 1000); },
                delegate(Action work) { System.Threading.ThreadPool.QueueUserWorkItem(delegate { work(); }); }, IntPtr.Zero, true);
            return loan.Acquire(window.Handle);
        }

        public void Dispose() {
            loan.Release();
            if (listener != null) { listener.Dispose(); listener = null; }
            if (window != null) { window.DestroyHandle(); window = null; }
        }
    }
}
