using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using InspectionWidget.Capture;
using InspectionWidget.Config;
using InspectionWidget.Planning;
using InspectionWidget.Presentation.Controls;
using InspectionWidget.Presentation.Layout;
using InspectionWidget.Storage;
using StorageSaveResult = InspectionWidget.Storage.SaveResult;

namespace InspectionWidget.Tests
{
    public static class MainFormUiTests
    {
        public const int CaseCount = 23;

        private sealed class StepClock : IClock
        {
            public DateTime Now { get; set; }
        }

        private sealed class FakeWindowPickHooks : IWindowPickHooks
        {
            private int _nextSessionId;
            public int StartCallCount { get; private set; }
            public int UpdateBoundsCallCount { get; private set; }
            public int StopCallCount { get; private set; }
            public bool Disposed { get; private set; }
            public Rectangle CurrentSelfBounds { get; private set; }

            public event Action<Point, int> ExternalClick
            {
                add { }
                remove { }
            }

            private Action _cancelRequested;

            public event Action CancelRequested
            {
                add { _cancelRequested += value; }
                remove { _cancelRequested -= value; }
            }

            public void RaiseCancelRequested()
            {
                Action handler = _cancelRequested;
                if (handler != null)
                    handler();
            }

            public event Action TimeoutElapsed
            {
                add { }
                remove { }
            }

            public int Start(Rectangle selfBounds)
            {
                StartCallCount++;
                CurrentSelfBounds = selfBounds;
                return ++_nextSessionId;
            }

            public bool UpdateSelfBounds(Rectangle selfBounds)
            {
                UpdateBoundsCallCount++;
                CurrentSelfBounds = selfBounds;
                return true;
            }

            public void Stop()
            {
                StopCallCount++;
            }

            public void Dispose()
            {
                Disposed = true;
            }
        }

        private sealed class TestMainForm : MainForm
        {
            private readonly Func<double> _dpiProvider;

            public TestMainForm(
                ConfigStore store,
                InspectionProgressStore progressStore,
                IClock clock,
                IWindowPickHooks hooks,
                InspectionFolderNavigator navigator,
                Func<double> dpiProvider)
                : base(store, progressStore, clock, hooks, navigator)
            {
                _dpiProvider = dpiProvider ?? (() => 1.0);
            }

            protected override double GetSystemDpiScale()
            {
                return _dpiProvider != null ? _dpiProvider() : 1.0;
            }

            public void TriggerRecreateHandle()
            {
                RecreateHandle();
            }
        }

        private sealed class MainEnv : IDisposable
        {
            public readonly string TempDir;
            public readonly string ConfigPath;
            public readonly string ProgressPath;
            public readonly StepClock Clock;
            public readonly FakeWindowPickHooks Hooks;
            public readonly ConfigStore Store;
            public readonly InspectionProgressStore ProgressStore;
            public double SystemDpi = 1.0;
            public TestMainForm Form;

            public MainEnv(AppConfig seedConfig = null, string rawProgressJson = null, DateTime? now = null)
            {
                TempDir = Path.Combine(Path.GetTempPath(), "iw-main-ui-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(TempDir);
                ConfigPath = Path.Combine(TempDir, "config.json");
                ProgressPath = Path.Combine(TempDir, "progress.json");
                string shotsDir = Path.Combine(TempDir, "Shots");
                Directory.CreateDirectory(shotsDir);

                AppConfig cfg = seedConfig ?? BuildDefaultConfig(shotsDir);
                if (string.IsNullOrEmpty(cfg.RootPath))
                    cfg.RootPath = shotsDir;
                Store = new ConfigStore(
                    new ConfigPaths { AuthoritativePath = ConfigPath, IsFallback = false },
                    delegate { return true; });
                var saveRes = Store.Save(cfg);
                if (!saveRes.Saved)
                    throw new InvalidOperationException("保存测试配置失败：" + saveRes.Error);

                if (rawProgressJson != null)
                    File.WriteAllText(ProgressPath, rawProgressJson);

                Clock = new StepClock { Now = now ?? new DateTime(2026, 11, 14, 9, 30, 0) };
                Hooks = new FakeWindowPickHooks();
                ProgressStore = new InspectionProgressStore(ProgressPath);
                var navigator = new InspectionFolderNavigator(delegate { return true; }, delegate { });
                Form = new TestMainForm(Store, ProgressStore, Clock, Hooks, navigator, () => SystemDpi);
            }

            public static AppConfig BuildDefaultConfig(string shotsDir = null)
            {
                AppConfig cfg = AppConfig.CreateDefault();
                cfg.RootPath = shotsDir ?? "D:\\Shots";
                cfg.UiScalePercent = 100;
                cfg.PlanModeEnabled = true;
                cfg.HideVisitedDevices = false;
                cfg.Devices = new List<string> { "核心A", "核心B", "汇聚C" };
                cfg.QuickLinks = new List<QuickLinkEntry>
                {
                    new QuickLinkEntry { Title = "监控门户", Url = "https://monitor.example.com" },
                    new QuickLinkEntry { Title = "工单台", Url = "https://ticket.example.com" }
                };
                cfg.Credentials = new List<CredentialEntry>
                {
                    new CredentialEntry { Title = "运维账号", EncryptedSecret = string.Empty }
                };
                return cfg;
            }

            public void Dispose()
            {
                if (Form != null && !Form.IsDisposed)
                    Form.Dispose();
                try
                {
                    if (Directory.Exists(TempDir))
                        Directory.Delete(TempDir, true);
                }
                catch
                {
                }
            }
        }

        private static object CreateCaptureRequest(
            string deviceId,
            string device,
            string rootPath,
            DateTime date,
            string roundId,
            int requestId,
            string folderPattern,
            InspectionPlanToken planToken,
            CaptureTxOperationType opType,
            string targetCaptureId,
            int expectedRevision,
            CaptureRecord targetRecordSnapshot)
        {
            Type reqType = typeof(MainForm).GetNestedType("CaptureRequest", BindingFlags.NonPublic);
            ConstructorInfo ctor = reqType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)[0];
            return ctor.Invoke(new object[]
            {
                deviceId,
                device,
                rootPath,
                date,
                roundId,
                requestId,
                folderPattern,
                planToken,
                opType,
                targetCaptureId,
                expectedRevision,
                targetRecordSnapshot
            });
        }

        private static object Field(object target, string name)
        {
            Type type = target.GetType();
            while (type != null)
            {
                FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (field != null)
                    return field.GetValue(target);
                type = type.BaseType;
            }
            throw new MissingFieldException(target.GetType().FullName, name);
        }

        private static void SetField(object target, string name, object value)
        {
            Type type = target.GetType();
            while (type != null)
            {
                FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (field != null)
                {
                    field.SetValue(target, value);
                    return;
                }
                type = type.BaseType;
            }
            throw new MissingFieldException(target.GetType().FullName, name);
        }

        private static object Invoke(object target, string name, params object[] args)
        {
            Type type = target.GetType();
            while (type != null)
            {
                MethodInfo method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (method != null)
                    return method.Invoke(target, args);
                type = type.BaseType;
            }
            throw new MissingMethodException(target.GetType().FullName, name);
        }

        private static void CollectControls(Control root, List<Control> results)
        {
            if (root == null) return;
            results.Add(root);
            foreach (Control child in root.Controls)
                CollectControls(child, results);
        }

        private static void AssertAllFontsAlive(Control root)
        {
            var all = new List<Control>();
            CollectControls(root, all);
            Assert.True(all.Count > 5);
            foreach (Control ctrl in all)
            {
                Assert.NotNull(ctrl.Font, "控件缺少 Font：" + ctrl.GetType().Name + " / " + ctrl.Text);
                Size measured = TextRenderer.MeasureText("巡检A1", ctrl.Font);
                Assert.True(measured.Height > 0 && measured.Width > 0, "字体已失效或被释放");
            }
        }

        public static void RunAll()
        {
            TestRunner.Run("UI-Main：OnHandleCreated 系统 DPI 从 1.0 变为 2.0 时重算面板并无已释放 Font", () =>
            {
                using (var env = new MainEnv())
                {
                    int widthAt100 = env.Form.ClientSize.Width;
                    double appliedBefore = (double)Field(env.Form, "_appliedScaleFactor");
                    Assert.Equal(1.0, appliedBefore);
                    Assert.Equal(PanelLayout.ScaledSchemeBPanelWidth(1.0), widthAt100);

                    env.Form.Show();
                    Application.DoEvents();
                    Assert.True(env.Form.IsHandleCreated);

                    env.SystemDpi = 2.0;
                    env.Form.TriggerRecreateHandle();
                    Application.DoEvents();

                    double appliedAfter = (double)Field(env.Form, "_appliedScaleFactor");
                    Assert.Equal(2.0, appliedAfter);
                    Assert.True(env.Form.ClientSize.Width > widthAt100, "200% DPI 下主面板宽度应扩大");
                    AssertAllFontsAlive(env.Form);

                    var planCard200 = (Panel)Field(env.Form, "_planCardPanel");
                    var planAction200 = (Panel)Field(env.Form, "_planActionPanel");
                    Assert.True(planCard200.Height >= planAction200.Bottom + 16,
                        "200% DPI 下计划卡底部操作区不应被裁切或缺少留白：cardHeight=" + planCard200.Height + ", actionBottom=" + planAction200.Bottom);
                }
            });

            TestRunner.Run("UI-Main：主面板 _scrollHost 滚动后折叠区块仍保持子控件偏移一致且缩减时钳制", () =>
            {
                AppConfig cfg = MainEnv.BuildDefaultConfig();
                cfg.Devices = new List<string>();
                for (int i = 1; i <= 36; i++)
                    cfg.Devices.Add("核心设备-" + i.ToString("00"));
                for (int i = 1; i <= 8; i++)
                    cfg.Credentials.Add(new CredentialEntry { Title = "凭据-" + i, EncryptedSecret = string.Empty });
                for (int i = 1; i <= 6; i++)
                    cfg.QuickLinks.Add(new QuickLinkEntry { Title = "链接-" + i, Url = "https://example.com/" + i });

                using (var env = new MainEnv(cfg))
                {
                    env.Form.Show();
                    Application.DoEvents();

                    var scrollHost = (Panel)Field(env.Form, "_scrollHost");
                    var quickHeader = (Panel)Field(env.Form, "_quickLinkHeaderPanel");
                    Assert.True(scrollHost.AutoScrollMinSize.Height > scrollHost.ClientSize.Height,
                        "超长列表应触发 _scrollHost 垂直滚动");

                    int logicalQuickTop = quickHeader.Top;
                    scrollHost.AutoScrollPosition = new Point(0, 140);
                    Application.DoEvents();
                    int scrollYBefore = scrollHost.AutoScrollPosition.Y;
                    Assert.True(scrollYBefore < 0);
                    Assert.Equal(logicalQuickTop + scrollYBefore, quickHeader.Top);

                    // 折叠设备区减少逻辑高度，验证子控件位置对齐与工作区钳制
                    Invoke(env.Form, "OnDeviceHeaderClicked", null, EventArgs.Empty);
                    Application.DoEvents();
                    int scrollYAfter = scrollHost.AutoScrollPosition.Y;
                    Assert.True(scrollYAfter <= 0);
                    Assert.Equal(logicalQuickTop + scrollYAfter, quickHeader.Top);

                    Rectangle work = Screen.FromControl(env.Form).WorkingArea;
                    Assert.True(env.Form.Bottom <= work.Bottom);
                    Assert.True(env.Form.Top >= work.Top);
                }
            });

            TestRunner.Run("UI-Main：Waiting 态折叠区块或切换计划开关同步更新钩子 SelfBounds", () =>
            {
                using (var env = new MainEnv())
                {
                    env.Form.Show();
                    Application.DoEvents();

                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    Assert.Equal(1, env.Hooks.StartCallCount);
                    Assert.Equal(env.Form.Bounds, env.Hooks.CurrentSelfBounds);

                    int beforeUpdates = env.Hooks.UpdateBoundsCallCount;
                    int heightExpanded = env.Form.Bounds.Height;
                    Invoke(env.Form, "OnCredentialHeaderClicked", null, EventArgs.Empty);
                    Application.DoEvents();
                    Assert.True(env.Hooks.UpdateBoundsCallCount > beforeUpdates);
                    Assert.Equal(env.Form.Bounds, env.Hooks.CurrentSelfBounds);

                    int beforePlanUpdates = env.Hooks.UpdateBoundsCallCount;
                    Invoke(env.Form, "OnPlanToggleClicked", null, EventArgs.Empty);
                    Application.DoEvents();
                    Assert.True(env.Hooks.UpdateBoundsCallCount > beforePlanUpdates);
                    Assert.True(env.Form.Bounds.Height < heightExpanded, "折叠凭据与关闭计划后窗口高度应减小：" + env.Form.Bounds.Height + " vs " + heightExpanded);
                    Assert.Equal(env.Form.Bounds, env.Hooks.CurrentSelfBounds);
                }
            });

            TestRunner.Run("UI-Main：Waiting 态再次点击当前设备取消选窗并替换提示文案", () =>
            {
                using (var env = new MainEnv())
                {
                    env.Form.Show();
                    Application.DoEvents();

                    var sm = (PanelStateMachine)Field(env.Form, "_stateMachine");
                    var feedback = (Label)Field(env.Form, "_feedbackLabel");
                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    Assert.Equal(PanelState.Waiting, sm.State);
                    Assert.True(feedback.Text.Contains("请点目标窗口"));

                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    Assert.Equal(PanelState.Idle, sm.State);
                    Assert.True(env.Hooks.StopCallCount >= 1);
                    Assert.Equal("已取消选窗", feedback.Text);
                    Assert.Null(Field(env.Form, "_waitingPlanToken"));
                }
            });

            TestRunner.Run("UI-Main：损坏 progress 持续显示恢复按钮；保存失败先登记 _pendingImage 再回 Idle", () =>
            {
                using (var env = new MainEnv(rawProgressJson: "{broken-json"))
                {
                    env.Form.Show();
                    Application.DoEvents();

                    var recoveryBtn = (Button)Field(env.Form, "_planRecoveryButton");
                    var feedback = (Label)Field(env.Form, "_feedbackLabel");
                    var session = (InspectionSessionController)Field(env.Form, "_session");
                    Assert.True(session.IsProgressProtected);
                    Assert.True(recoveryBtn.Visible);
                    Assert.Equal("恢复进度", recoveryBtn.Text);
                    Assert.True(feedback.Text.Length > 0);
                }

                AppConfig cfg = MainEnv.BuildDefaultConfig();
                cfg.Devices = new List<string> { "核心A" };
                using (var env = new MainEnv(cfg))
                {
                    var sm = (PanelStateMachine)Field(env.Form, "_stateMachine");
                    var session = (InspectionSessionController)Field(env.Form, "_session");

                    // 窗口不可见（托盘隐藏态）即使完成也不应认领 CompletionPromptShown
                    Assert.False(env.Form.Visible);
                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    Assert.True(sm.BeginCapture());
                    var waitingToken = (InspectionPlanToken)Field(env.Form, "_waitingPlanToken");
                    SetField(env.Form, "_saveInFlight", true);
                    int gen = (int)Field(env.Form, "_pendingGeneration");

                    object req = CreateCaptureRequest(
                        "dev-core-a",
                        "核心A",
                        cfg.RootPath,
                        env.Clock.Now,
                        "r-test",
                        sm.CurrentRequestId,
                        cfg.FolderNamePattern,
                        waitingToken,
                        CaptureTxOperationType.NewCapture,
                        null,
                        0,
                        null);

                    var failedBmp = new Bitmap(8, 8);
                    Invoke(env.Form, "OnSaveCompleted",
                        new StorageSaveResult { Saved = false, Error = "磁盘已满" },
                        failedBmp,
                        req,
                        true,
                        gen);

                    Assert.Equal(PanelState.Idle, sm.State);
                    Assert.False((bool)Field(env.Form, "_saveInFlight"));
                    Assert.True(object.ReferenceEquals(failedBmp, Field(env.Form, "_pendingImage")),
                        "保存失败时应先登记 _pendingImage 再切回 Idle");
                    Assert.False(session.Plan.CompletionPrompted,
                        "主面板不可见时不得认领当日完成弹窗");
                }
            });

            TestRunner.Run("UI-Main：跨午夜 Waiting 期间保留待刷新，回到 Idle 时同步重建新日列表", () =>
            {
                using (var env = new MainEnv())
                {
                    env.Form.Show();
                    Application.DoEvents();

                    var sm = (PanelStateMachine)Field(env.Form, "_stateMachine");
                    var session = (InspectionSessionController)Field(env.Form, "_session");
                    var dateLabel = (Label)Field(env.Form, "_dateLabel");
                    var progressLabel = (Label)Field(env.Form, "_planProgressLabel");
                    var countLabel = (Label)Field(env.Form, "_planCountLabel");

                    string saveErr;
                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    var token = (InspectionPlanToken)Field(env.Form, "_waitingPlanToken");
                    Assert.True(sm.BeginCapture());
                    Assert.True(sm.CompleteCapture());
                    Assert.True(session.RecordSaveSucceeded("核心A", Path.Combine(env.TempDir, "Shots", "核心A.png"), token, out saveErr));
                    Invoke(env.Form, "OnStateChanged");
                    Invoke(env.Form, "RebuildPlanCard");
                    Invoke(env.Form, "RebuildDeviceButtons");
                    Assert.Equal("已点过", progressLabel.Text);
                    Assert.Equal("1 / 3", countLabel.Text);

                    // 选中下一台进入 Waiting，跨午夜时更新时间显示，保留待刷新标志而不破坏当前等待上下文
                    Invoke(env.Form, "OnDeviceRowActivated", "核心B");
                    Assert.Equal(PanelState.Waiting, sm.State);
                    Assert.Equal("1 / 3", countLabel.Text);
                    env.Clock.Now = new DateTime(2026, 11, 15, 0, 5, 0);
                    Invoke(env.Form, "OnDayRolloverTick", null, EventArgs.Empty);
                    Assert.Equal("2026年11月15日 星期日", dateLabel.Text);
                    Assert.True((bool)Field(env.Form, "_pendingDayRolloverRefresh"));
                    Assert.Equal("1 / 3", countLabel.Text);

                    // 右键取消选窗回 Idle，自动同步重绘新日 0 / 3 列表
                    env.Hooks.RaiseCancelRequested();
                    Assert.False((bool)Field(env.Form, "_pendingDayRolloverRefresh"));
                    Assert.Equal(new DateTime(2026, 11, 15), (DateTime)Field(env.Form, "_uiRenderedPlanDate"));
                    Assert.Equal("0 / 3", countLabel.Text);
                    Assert.Equal(0, session.Plan.VisitedCount);
                }
            });

            TestRunner.Run("UI：复制凭据高亮按钮、副标题倒计时递减，清空或跳过后复位样式", () =>
            {
                Console.WriteLine("[START] 复制凭据高亮与倒计时复位");
                AppConfig cfg = MainEnv.BuildDefaultConfig();
                var protector = new FakeProtector();
                cfg.Credentials[0].EncryptedSecret = protector.Protect("s3cr3t-pass");
                cfg.AutoClearClipboard = true;

                using (var env = new MainEnv(cfg))
                {
                    env.Form.Show();
                    Application.DoEvents();

                    var gateway = new FakeClipboardGateway();
                    SetField(env.Form, "_protector", protector);
                    SetField(env.Form, "_clipboardGateway", gateway);
                    Invoke(env.Form, "RebuildClipboardGuard");

                    var credControls = (IList)Field(env.Form, "_credentialControls");
                    Button credBtn = null;
                    foreach (Control c in credControls)
                    {
                        var b = c as Button;
                        if (b != null)
                        {
                            credBtn = b;
                            break;
                        }
                    }
                    Assert.NotNull(credBtn);

                    var subLabel = (Label)Field(env.Form, "_credentialSubLabel");
                    Assert.Equal(string.Empty, subLabel.Text);

                    Invoke(env.Form, "OnCredentialButtonClicked", credBtn, EventArgs.Empty);
                    Assert.Equal("s3cr3t-pass", gateway.LastWrittenText);
                    Assert.Equal("运维账号", (string)Field(env.Form, "_copiedCredentialTitle"));
                    Assert.Equal(30, (int)Field(env.Form, "_credentialCountdownSeconds"));
                    Assert.Equal(UiTheme.AccentSoftColor, credBtn.BackColor);
                    Assert.Equal(UiTheme.AccentColor, credBtn.ForeColor);
                    Assert.Equal("已复制，30 秒后清空", subLabel.Text);

                    Invoke(env.Form, "OnCredentialCountdownTick", null, EventArgs.Empty);
                    Assert.Equal(29, (int)Field(env.Form, "_credentialCountdownSeconds"));
                    Assert.Equal("已复制，29 秒后清空", subLabel.Text);

                    Invoke(env.Form, "OnClipboardCleared");
                    Assert.Null((string)Field(env.Form, "_copiedCredentialTitle"));
                    Assert.Equal(0, (int)Field(env.Form, "_credentialCountdownSeconds"));
                    Assert.Equal(UiTheme.EffectiveCardBack.ToArgb(), credBtn.BackColor.ToArgb());
                    Assert.Equal(string.Empty, subLabel.Text);

                    Invoke(env.Form, "OnCredentialButtonClicked", credBtn, EventArgs.Empty);
                    Assert.Equal("运维账号", (string)Field(env.Form, "_copiedCredentialTitle"));
                    Invoke(env.Form, "OnClipboardClearSkipped");
                    Assert.Null((string)Field(env.Form, "_copiedCredentialTitle"));
                    Assert.Equal(0, (int)Field(env.Form, "_credentialCountdownSeconds"));
                    Assert.Equal(UiTheme.EffectiveCardBack.ToArgb(), credBtn.BackColor.ToArgb());
                }
            });

            TestRunner.Run("UI：内置弹窗（进度恢复、重置确认、完成提示）在 200% 缩放下字体与尺寸放大", () =>
            {
                Console.WriteLine("[START] 内置弹窗缩放");
                try
                {
                    UiTheme.UseFontScale(2.0);
                    using (var recovery = new ProgressRecoveryDialog("D:\\progress.json", "坏文件"))
                    using (var reset = new ResetRoundConfirmDialog())
                    using (var complete = new CompletionPromptDialog(false, true, null))
                    {
                        Form[] dialogs = { recovery, reset, complete };
                        for (int i = 0; i < dialogs.Length; i++)
                        {
                            Form dlg = dialogs[i];
                            int baseWidth = dlg.ClientSize.Width;
                            UiTheme.ScaleLayout(dlg, 2.0);
                            Assert.True(dlg.Font.Size >= 20f);
                            Assert.Equal(baseWidth * 2, dlg.ClientSize.Width);
                        }
                    }
                }
                finally
                {
                    UiTheme.UseFontScale(1.0);
                }
            });

            TestRunner.Run("UI-Main：暖石色板、矢量图标无尾随符号、计划卡不裁切、Waiting 琥珀态与 SideMargin 对齐", () =>
            {
                AppConfig cfg = MainEnv.BuildDefaultConfig();
                cfg.PlanModeEnabled = true;
                cfg.HideVisitedDevices = true;

                using (var env = new MainEnv(cfg))
                {
                    env.Form.Show();
                    Application.DoEvents();

                    Assert.Equal(UiTheme.PageBackColor, env.Form.BackColor);

                    var openBtn = (Button)Field(env.Form, "_openFolderButton");
                    Assert.Equal("打开巡检文件夹", openBtn.Text);
                    Assert.Equal(UiTheme.AccentColor, openBtn.BackColor);

                    var titleLabel = (Label)Field(env.Form, "_titleLabel");
                    var planCard = (Panel)Field(env.Form, "_planCardPanel");
                    var planActionPanel = (Panel)Field(env.Form, "_planActionPanel");
                    Assert.Equal(titleLabel.Left, planCard.Left);
                    Assert.True(planCard.Height >= planActionPanel.Bottom + 8,
                        "计划卡底部操作区不应被裁切或缺少留白：cardHeight=" + planCard.Height + ", actionBottom=" + planActionPanel.Bottom);

                    var credArrow = (Label)Field(env.Form, "_credentialArrowLabel");
                    var devArrow = (Label)Field(env.Form, "_deviceArrowLabel");
                    Assert.Equal(string.Empty, credArrow.Text);
                    Assert.Equal(string.Empty, devArrow.Text);

                    var rows = (IList)Field(env.Form, "_deviceRows");
                    Assert.Equal(3, rows.Count);
                    var initialPanel = (Panel)Field(rows[0], "Panel");
                    Assert.True(initialPanel.TabStop);

                    // 开启 HideVisitedDevices 时激活核心A进入 Waiting，核心A 仍保持可见并展示 Waiting 琥珀色强调，且计数不变；
                    // 右键取消选窗后保持未点且不改变未点设备数；只有保存成功后才标记“已点过”并隐藏。
                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    Application.DoEvents();
                    var sm = (PanelStateMachine)Field(env.Form, "_stateMachine");
                    var session = (InspectionSessionController)Field(env.Form, "_session");
                    var waitingRows = (IList)Field(env.Form, "_deviceRows");
                    Assert.Equal(3, waitingRows.Count);
                    Assert.Equal(0, session.Plan.VisitedCount);
                    object waitingRow = waitingRows[0];
                    var waitingPanel = (Panel)Field(waitingRow, "Panel");
                    var waitingName = (Label)Field(waitingRow, "NameLabel");
                    var waitingStatus = (Label)Field(waitingRow, "StatusLabel");
                    Assert.False(waitingPanel.IsDisposed);
                    Assert.Equal("核心A", (string)Field(waitingRow, "Device"));
                    Assert.Equal(UiTheme.WarningSoftColor, waitingPanel.BackColor);
                    Assert.Equal("等待选窗", waitingStatus.Text);
                    Assert.Equal(UiTheme.WarningColor, waitingStatus.ForeColor);
                    Assert.Equal(UiTheme.WarningColor, waitingName.ForeColor);

                    // 右键/Esc 取消选窗回到 Idle，验证计数仍为 0 且状态回到“待截图”
                    env.Hooks.RaiseCancelRequested();
                    Application.DoEvents();
                    Assert.Equal(PanelState.Idle, sm.State);
                    Assert.Equal(0, session.Plan.VisitedCount);
                    var rowsAfterCancel = (IList)Field(env.Form, "_deviceRows");
                    Assert.Equal(3, rowsAfterCancel.Count);
                    Assert.Equal("待截图", ((Label)Field(rowsAfterCancel[0], "StatusLabel")).Text);

                    // 完整截图并保存成功后隐藏核心A，展开“查看已点过”验证“已点过”和浅绿背景
                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    var token = (InspectionPlanToken)Field(env.Form, "_waitingPlanToken");
                    Assert.True(sm.BeginCapture());
                    object req = CreateCaptureRequest(
                        "dev-core-a",
                        "核心A",
                        cfg.RootPath,
                        env.Clock.Now,
                        "r-test",
                        sm.CurrentRequestId,
                        cfg.FolderNamePattern,
                        token,
                        CaptureTxOperationType.NewCapture,
                        null,
                        0,
                        null);
                    string saveDir = Path.Combine(env.TempDir, "Shots", "巡检-2026-11-14");
                    Directory.CreateDirectory(saveDir);
                    string saveFile = Path.Combine(saveDir, "核心A.png");
                    File.WriteAllText(saveFile, "img");
                    using (var okBmp = new Bitmap(8, 8))
                    {
                        Invoke(env.Form, "OnSaveCompleted",
                            new StorageSaveResult { Saved = true, FullPath = saveFile },
                            okBmp,
                            req,
                            true,
                            (int)Field(env.Form, "_pendingGeneration"));
                    }
                    Application.DoEvents();
                    Assert.Equal(1, session.Plan.VisitedCount);
                    Assert.Equal(2, ((IList)Field(env.Form, "_deviceRows")).Count);

                    Invoke(env.Form, "OnToggleShowVisitedClicked", null, EventArgs.Empty);
                    Application.DoEvents();
                    var rowsAfter = (IList)Field(env.Form, "_deviceRows");
                    Assert.Equal(3, rowsAfter.Count);
                    object visitedRow = rowsAfter[0];
                    var visitedPanel = (Panel)Field(visitedRow, "Panel");
                    var visitedStatus = (Label)Field(visitedRow, "StatusLabel");
                    Assert.False(visitedPanel.IsDisposed);
                    Assert.Equal("已点过", visitedStatus.Text);
                    Assert.Equal(UiTheme.SuccessColor, visitedStatus.ForeColor);
                    Assert.Equal(UiTheme.VisitedBackColor, visitedPanel.BackColor);
                }
            });

            TestRunner.Run("UI-Main：最后一台进入 Waiting 后右键取消不计入已点过且不触发完成弹窗", () =>
            {
                AppConfig cfg = MainEnv.BuildDefaultConfig();
                cfg.PlanModeEnabled = true;
                cfg.HideVisitedDevices = true;
                cfg.Devices = new List<string> { "核心A" };

                using (var env = new MainEnv(cfg))
                {
                    env.Form.Show();
                    Application.DoEvents();

                    var sm = (PanelStateMachine)Field(env.Form, "_stateMachine");
                    var session = (InspectionSessionController)Field(env.Form, "_session");
                    var countLabel = (Label)Field(env.Form, "_planCountLabel");
                    var feedback = (Label)Field(env.Form, "_feedbackLabel");

                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    Assert.Equal(PanelState.Waiting, sm.State);
                    Assert.Equal("0 / 1", countLabel.Text);

                    env.Hooks.RaiseCancelRequested();
                    Application.DoEvents();

                    Assert.Equal(PanelState.Idle, sm.State);
                    Assert.Equal(0, session.Plan.VisitedCount);
                    Assert.Equal("0 / 1", countLabel.Text);
                    Assert.False(session.Plan.CompletionPrompted);
                    Assert.Equal("已取消选窗", feedback.Text);
                    Assert.Equal(1, ((IList)Field(env.Form, "_deviceRows")).Count);
                }
            });

            TestRunner.Run("UI-Main：设备区显示待点台数、复用未变设备行、方向键切换焦点及高亮框安全隐藏", () =>
            {
                AppConfig cfg = MainEnv.BuildDefaultConfig();
                cfg.PlanModeEnabled = true;
                cfg.HideVisitedDevices = false;
                cfg.Devices = new List<string> { "核心A", "核心B" };

                using (var env = new MainEnv(cfg))
                {
                    env.Form.Show();
                    Application.DoEvents();

                    var deviceSub = (Label)Field(env.Form, "_deviceSubLabel");
                    Assert.Equal("待点 2 台", deviceSub.Text);

                    var rowsBefore = (IList)Field(env.Form, "_deviceRows");
                    var firstPanelBefore = (Panel)Field(rowsBefore[0], "Panel");
                    var secondPanelBefore = (Panel)Field(rowsBefore[1], "Panel");

                    // 方向键上下切换焦点
                    firstPanelBefore.Focus();
                    Invoke(env.Form, "FocusAdjacentDeviceRow", "核心A", 1);
                    Assert.True(object.ReferenceEquals(env.Form.ActiveControl, secondPanelBefore),
                        "方向键下移后应将表单 ActiveControl 切至下一台设备");

                    // 标记核心A后重建：名单未变时直接复用既有行控件而不释放重建
                    var sm = (PanelStateMachine)Field(env.Form, "_stateMachine");
                    var session = (InspectionSessionController)Field(env.Form, "_session");
                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    var token = (InspectionPlanToken)Field(env.Form, "_waitingPlanToken");
                    Assert.True(sm.BeginCapture());
                    Assert.True(sm.CompleteCapture());
                    string err;
                    Assert.True(session.RecordSaveSucceeded("核心A", Path.Combine(env.TempDir, "Shots", "核心A.png"), token, out err));
                    Invoke(env.Form, "OnStateChanged");
                    Invoke(env.Form, "RebuildDeviceButtons");
                    Application.DoEvents();

                    var rowsAfter = (IList)Field(env.Form, "_deviceRows");
                    Assert.True(object.ReferenceEquals(firstPanelBefore, Field(rowsAfter[0], "Panel")),
                        "设备名单未变化时应复用既有设备行控件");
                    Assert.False(firstPanelBefore.IsDisposed);
                    Assert.Equal("待点 1 台", deviceSub.Text);

                    // 验证 TargetHighlightOverlay 镂空显示与退出隐藏安全无异常
                    using (var overlay = new TargetHighlightOverlay())
                    {
                        overlay.ShowTarget(new Rectangle(20, 20, 300, 200), 3);
                        Assert.True(overlay.Visible);
                        Assert.NotNull(overlay.Region);
                        overlay.HideOverlay();
                        Assert.False(overlay.Visible);
                    }
                }
            });

            TestRunner.Run("UI-Main：内置弹窗启用 AutoScroll 与 AutoSize 正文标签；高亮层支持 WS_EX_LAYERED 并安全切换", () =>
            {
                using (var recovery = new ProgressRecoveryDialog("D:\\progress.json", "坏文件"))
                {
                    Panel card = FindAutoScrollCard(recovery);
                    Assert.NotNull(card);
                    Assert.True(card.AutoScroll);
                    bool foundAutoSizeLabel = false;
                    foreach (Control child in card.Controls)
                    {
                        var lbl = child as Label;
                        if (lbl != null && lbl.AutoSize)
                        {
                            foundAutoSizeLabel = true;
                            break;
                        }
                    }
                    Assert.True(foundAutoSizeLabel);
                }

                using (var overlay = new TargetHighlightOverlay())
                {
                    PropertyInfo cpProp = typeof(Control).GetProperty("CreateParams",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    var cp = (CreateParams)cpProp.GetValue(overlay, null);
                    Assert.True((cp.ExStyle & 0x00080000) != 0, "Overlay 应包含 WS_EX_LAYERED");
                    overlay.ShowTarget(new Rectangle(10, 10, 200, 120), 3);
                    overlay.ShowTarget(new Rectangle(30, 30, 240, 150), 3);
                    Assert.True(overlay.Visible);
                    overlay.HideOverlay();
                    Assert.False(overlay.Visible);
                }
            });

            TestRunner.Run("UI-Main：模态或操作前调 CancelWaitingIfActive 立即退出 Waiting 并清空等待令牌", () =>
            {
                AppConfig cfg = MainEnv.BuildDefaultConfig();
                cfg.PlanModeEnabled = true;
                using (var env = new MainEnv(cfg))
                {
                    env.Form.Show();
                    Application.DoEvents();

                    var sm = (PanelStateMachine)Field(env.Form, "_stateMachine");
                    Invoke(env.Form, "OnDeviceRowActivated", "核心A");
                    Assert.Equal(PanelState.Waiting, sm.State);
                    int stopsBefore = env.Hooks.StopCallCount;

                    Invoke(env.Form, "CancelWaitingIfActive");
                    Assert.Equal(PanelState.Idle, sm.State);
                    Assert.Equal(stopsBefore + 1, env.Hooks.StopCallCount);
                    Assert.Null(Field(env.Form, "_waitingPlanToken"));
                }
            });

            TestRunner.Run("UI-Main：计划卡片双按钮与恢复键在 100%/150%/200% DPI 均零裁切", () =>
            {
                double[] dpis = { 1.0, 1.5, 2.0 };
                for (int i = 0; i < dpis.Length; i++)
                {
                    AppConfig cfg = MainEnv.BuildDefaultConfig();
                    cfg.PlanModeEnabled = true;
                    cfg.HideVisitedDevices = true;
                    using (var env = new MainEnv(cfg, "{bad json"))
                    {
                        env.SystemDpi = dpis[i];
                        env.Form.Show();
                        Application.DoEvents();
                        Invoke(env.Form, "ApplyScaleAndRebuild", true, true);
                        Application.DoEvents();

                        var showBtn = (Button)Field(env.Form, "_showVisitedButton");
                        var resetBtn = (Button)Field(env.Form, "_resetRoundButton");
                        var recBtn = (Button)Field(env.Form, "_planRecoveryButton");
                        var toggleBtn = (CheckBox)Field(env.Form, "_planToggleButton");
                        var metrics = WindowMetrics.FromDpi(dpis[i] * 96.0, 100);
                        string reason;

                        Assert.True(showBtn.Height >= metrics.CompactButtonHeight, "查看已点过高度不足");
                        Assert.True(resetBtn.Height >= metrics.CompactButtonHeight, "重置本轮高度不足");
                        Assert.True(recBtn.Height >= metrics.CompactButtonHeight, "恢复进度高度不足");
                        Assert.True(TextMetrics.CheckNoClip("查看已点过", showBtn.Font, showBtn.Size, metrics.ButtonPaddingX, metrics.ButtonPaddingY, 1, out reason), reason);
                        Assert.True(TextMetrics.CheckNoClip("只看未点过", showBtn.Font, showBtn.Size, metrics.ButtonPaddingX, metrics.ButtonPaddingY, 1, out reason), reason);
                        Assert.True(TextMetrics.CheckNoClip("重置本轮", resetBtn.Font, resetBtn.Size, metrics.ButtonPaddingX, metrics.ButtonPaddingY, 1, out reason), reason);
                        Assert.True(TextMetrics.CheckNoClip("恢复进度", recBtn.Font, recBtn.Size, metrics.ButtonPaddingX, metrics.ButtonPaddingY, 1, out reason), reason);
                        Assert.True(TextMetrics.CheckNoClip("已开启", toggleBtn.Font, toggleBtn.Size, metrics.ButtonPaddingX, metrics.ButtonPaddingY, 1, out reason), reason);
                    }
                }
            });

            TestRunner.Run("UI-Main：8 秒即时回看条支持隐私模式隐藏缩略图且收起释放", () =>
            {
                using (var env = new MainEnv())
                {
                    env.Form.Show();
                    Application.DoEvents();
                    var strip = (ReviewStrip)Field(env.Form, "_reviewStrip");
                    Assert.NotNull(strip);
                    strip.ShowCapture("核心A", "dummy.png", "cap-r3", 1, false, new Bitmap(32, 32));
                    Assert.True(strip.Visible);
                    // 确定性 8 秒倒计时验证（4s 仍可见，满 8s 自动收起）
                    strip.AdvanceCountdown(4000);
                    Assert.True(strip.Visible);
                    env.Form.PrivacyMode = true;
                    Assert.True(strip.PrivacyMode);
                    strip.AdvanceCountdown(4000);
                    var animSw = System.Diagnostics.Stopwatch.StartNew();
                    while (strip.Visible && animSw.ElapsedMilliseconds < 600)
                    {
                        Application.DoEvents();
                        System.Threading.Thread.Sleep(15);
                    }
                    Assert.False(strip.Visible);
                }
            });

            TestRunner.Run("UI-Main：面板焦点 Ctrl+Z 触发最近设备重截且提示原图保留", () =>
            {
                using (var env = new MainEnv())
                {
                    env.Form.Show();
                    Application.DoEvents();
                    FieldInfo lastDev = typeof(MainForm).GetField("_lastSavedDevice", BindingFlags.Instance | BindingFlags.NonPublic);
                    FieldInfo lastDate = typeof(MainForm).GetField("_lastSavedDate", BindingFlags.Instance | BindingFlags.NonPublic);
                    FieldInfo lastCapId = typeof(MainForm).GetField("_lastSavedCaptureId", BindingFlags.Instance | BindingFlags.NonPublic);
                    FieldInfo lastRev = typeof(MainForm).GetField("_lastSavedRevision", BindingFlags.Instance | BindingFlags.NonPublic);
                    var coord = (CaptureCoordinator)Field(env.Form, "_coordinator");
                    var seeded = new CaptureRecord
                    {
                        CaptureId = "cap-ctrlz-1",
                        DeviceId = "dev-core-a",
                        DeviceName = "核心A",
                        RelativePath = "2026-11-14/核心A.png",
                        Revision = 2,
                        Status = CaptureRecordStatus.Active,
                        Ownership = CaptureOwnershipKind.Owned
                    };
                    coord.LoadRecords(new[] { seeded }, 2);

                    lastDev.SetValue(env.Form, "核心A");
                    lastDate.SetValue(env.Form, env.Clock.Now.Date);
                    // 缺少 CaptureId 时必须拒绝无 ID 回退路径键
                    lastCapId.SetValue(env.Form, null);
                    var msg = new Message { Msg = 0x0100, WParam = (IntPtr)Keys.Z };
                    MethodInfo cmd = typeof(MainForm).GetMethod("ProcessCmdKey", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.False((bool)cmd.Invoke(env.Form, new object[] { msg, Keys.Control | Keys.Z }), "无 CaptureId 时 Ctrl+Z 必须拒绝");

                    lastCapId.SetValue(env.Form, "cap-ctrlz-1");
                    lastRev.SetValue(env.Form, 2);
                    bool handled = (bool)cmd.Invoke(env.Form, new object[] { msg, Keys.Control | Keys.Z });
                    Assert.True(handled);
                    var sm = (PanelStateMachine)Field(env.Form, "_stateMachine");
                    Assert.Equal(PanelState.Waiting, sm.State);
                    Assert.Equal("核心A", sm.CurrentDevice);

                    // Esc 必须优先取消 Waiting，不被可见的旧回看条吞掉
                    var strip = (ReviewStrip)Field(env.Form, "_reviewStrip");
                    strip.ShowCapture("核心A", "dummy.png", "cap-ctrlz-1", 2, false, null);
                    var escMsg = new Message { Msg = 0x0100, WParam = (IntPtr)Keys.Escape };
                    Assert.True((bool)cmd.Invoke(env.Form, new object[] { escMsg, Keys.Escape }));
                    Assert.Equal(PanelState.Idle, sm.State);
                    strip.Dismiss();

                    // 跨日必须失效
                    lastDate.SetValue(env.Form, env.Clock.Now.Date.AddDays(-1));
                    bool staleHandled = (bool)cmd.Invoke(env.Form, new object[] { msg, Keys.Control | Keys.Z });
                    Assert.False(staleHandled, "跨日后 Ctrl+Z 应失效");
                }
            });

            TestRunner.Run("UI-Main：主窗未 Show 前调用 LayoutPlanCardInner 仍按业务状态定位恢复键", () =>
            {
                AppConfig cfg = MainEnv.BuildDefaultConfig();
                cfg.PlanModeEnabled = true;
                cfg.HideVisitedDevices = true;
                using (var env = new MainEnv(cfg, "{corrupt"))
                {
                    // 刻意不调用 Form.Show()，模拟父容器未显示场景
                    Assert.False(env.Form.Visible);
                    Invoke(env.Form, "RebuildPlanCard");
                    Invoke(env.Form, "LayoutPlanCardInner", 324);
                    var recBtn = (Button)Field(env.Form, "_planRecoveryButton");
                    var showBtn = (Button)Field(env.Form, "_showVisitedButton");
                    Assert.True(recBtn.Width >= 72 && recBtn.Height >= 28, "未显示父窗时恢复键尺寸仍须正确：" + recBtn.Size);
                    Assert.True(showBtn.Width >= 82 && showBtn.Height >= 28, "未显示父窗时查看已点过尺寸仍须正确：" + showBtn.Size);
                }
            });

            TestRunner.Run("UI-Main：当前焦点任务区与打包今日截图入口可见且按钮不裁切", () =>
            {
                AppConfig cfg = MainEnv.BuildDefaultConfig();
                cfg.PlanModeEnabled = true;
                cfg.Devices = new List<string> { "核心A", "汇聚B", "接入C" };
                using (var env = new MainEnv(cfg, null))
                {
                    env.Form.Show();
                    Application.DoEvents();
                    var focusCard = (Panel)Field(env.Form, "_focusCardPanel");
                    var zipBtn = (Button)Field(env.Form, "_exportZipButton");
                    var usbBtn = (Button)Field(env.Form, "_usbSyncButton");
                    var capBtn = (Button)Field(env.Form, "_focusCaptureButton");
                    Assert.True(focusCard.Visible, "计划模式下当前焦点任务卡应可见");
                    Assert.True(zipBtn.Visible && zipBtn.Height >= 28, "打包今日截图按钮应可见且高度>=28");
                    Assert.True(usbBtn.Visible && usbBtn.Height >= 28, "从U盘同步按钮应可见且高度>=28");
                    Assert.True(capBtn.Visible && capBtn.Height >= 32, "开始截屏主按钮应可见且高度>=32");
                    Assert.False(zipBtn.Bounds.IntersectsWith(usbBtn.Bounds), "同步与打包按钮不得重叠");
                }
            });

            TestRunner.Run("UI-Main：长中文标题单列切换后区高与实际排版总高一致且不重叠", () =>
            {
                int[] counts = { 2, 3, 5 };
                for (int c = 0; c < counts.Length; c++)
                {
                    AppConfig cfg = MainEnv.BuildDefaultConfig();
                    cfg.PlanModeEnabled = true;
                    cfg.QuickLinks = new List<QuickLinkEntry>();
                    for (int i = 0; i < counts[c]; i++)
                    {
                        cfg.QuickLinks.Add(new QuickLinkEntry
                        {
                            Id = "lnk-" + i,
                            Title = "超长数据中心核心监控平台入口名称第" + (i + 1) + "号",
                            Url = "https://mon" + i + ".example.com",
                            Enabled = true
                        });
                    }
                    using (var env = new MainEnv(cfg, null))
                    {
                        env.Form.Show();
                        Application.DoEvents();
                        var host = (Panel)Field(env.Form, "_quickLinkZonePanel");
                        var planCard = (Panel)Field(env.Form, "_planCardPanel");
                        int maxBottom = 0;
                        foreach (Control child in host.Controls)
                            maxBottom = Math.Max(maxBottom, child.Bottom);
                        Assert.True(host.Height >= maxBottom, "单列切换后区高(" + host.Height + ")不得小于按钮底边(" + maxBottom + ") count=" + counts[c]);
                        Assert.True(planCard.Top >= host.Bottom, "计划卡顶边不得与快捷链接区重叠 count=" + counts[c]);
                    }
                }
            });

            TestRunner.Run("UI-Main：WithdrawConfirmDialog 严格核对文件名才启用确认按钮", () =>
            {
                using (var dlg = new WithdrawConfirmDialog("核心A", "核心A.png"))
                {
                    dlg.Show();
                    Application.DoEvents();
                    var confirmBtn = (Button)Field(dlg, "_confirmButton");
                    var box = (TextBox)Field(dlg, "_confirmBox");
                    Assert.False(confirmBtn.Enabled);
                    box.Text = "错误.png";
                    Application.DoEvents();
                    Assert.False(confirmBtn.Enabled);
                    box.Text = "核心A.png";
                    Application.DoEvents();
                    Assert.True(confirmBtn.Enabled);
                }
            });

            TestRunner.Run("UI-Main：R5_ZipDialog200PercentScale_NoOverlap", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "iw-r5-zipdlg-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(dir);
                try
                {
                    UiTheme.UseFontScale(2.0);
                    string outZip = Path.Combine(dir, "out.zip");
                    using (var dlg = new DailyZipPreviewDialog(dir, new List<CaptureRecord>(), null, null, new DateTime(2026, 12, 21), outZip, 2.0))
                    {
                        Size beforeClient = dlg.ClientSize;
                        var browseBtn = (Button)Field(dlg, "_browseButton");
                        var pathBox = (TextBox)Field(dlg, "_outputPathBox");
                        var detailsBox = (TextBox)Field(dlg, "_detailsBox");
                        Size beforeBrowse = browseBtn.Size;

                        Assert.True(dlg is ISelfScaledLayout, "DailyZipPreviewDialog 必须实现 ISelfScaledLayout 防止重复缩放！");
                        UiTheme.ScaleLayout(dlg, 2.0);
                        // 在 Show() 前校验（避免受 CI 1024x768 虚拟桌面 WM_GETMINMAXINFO 钳制影响）
                        Assert.Equal(beforeClient.Width, dlg.ClientSize.Width);
                        Assert.Equal(beforeClient.Height, dlg.ClientSize.Height);
                        Assert.Equal(beforeBrowse.Width, browseBtn.Width);
                        Assert.Equal(beforeBrowse.Height, browseBtn.Height);

                        dlg.Show();
                        Application.DoEvents();

                        Assert.Equal(beforeBrowse.Width, browseBtn.Width);
                        Assert.Equal(beforeBrowse.Height, browseBtn.Height);
                        Assert.False(browseBtn.Bounds.IntersectsWith(detailsBox.Bounds), "200% DPI 下浏览按钮绝不得与明细框重叠！");
                        Assert.False(browseBtn.Bounds.IntersectsWith(pathBox.Bounds), "200% DPI 下浏览按钮绝不得与路径框重叠！");
                        Assert.True(browseBtn.Bottom < detailsBox.Top, "200% DPI 下浏览按钮下沿必须严小于明细框顶沿！");
                        Assert.True(browseBtn.Right <= detailsBox.Right, "200% DPI 下浏览按钮右沿不得超出明细框右沿！");
                    }
                }
                finally
                {
                    UiTheme.UseFontScale(1.0);
                    try { Directory.Delete(dir, true); } catch { }
                }
            });

            TestRunner.Run("UI-Main：R5_FirstRunSelectRoot_RebindsRealMainFormAndNoDefaultLeak", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "iw-r5-firstrun-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                string cfgDir = Path.Combine(dir, "cfg");
                string chosenRoot = Path.Combine(dir, "shots-real");
                Directory.CreateDirectory(cfgDir);
                Directory.CreateDirectory(chosenRoot);
                try
                {
                    string cfgPath = Path.Combine(cfgDir, "config.json");
                    string progPath = Path.Combine(cfgDir, "progress.json");
                    var store = new ConfigStore(new ConfigPaths { AuthoritativePath = cfgPath, IsFallback = false }, delegate { return true; });
                    var cfg = AppConfig.CreateDefault();
                    cfg.RootPath = null;
                    cfg.Devices = new List<string> { "A" };
                    Assert.True(store.Save(cfg).Saved);
                    var clock = new StepClock { Now = new DateTime(2026, 12, 21, 14, 0, 0) };
                    var pStore = new InspectionProgressStore(progPath);
                    var nav = new InspectionFolderNavigator(delegate { return true; }, delegate { });
                    string defaultLedger = Path.Combine(cfgDir, "roots", "default", "ownership.ledger.dat");

                    using (var form = new TestMainForm(store, pStore, clock, new FakeWindowPickHooks(), nav, () => 1.0))
                    {
                        Assert.False(File.Exists(defaultLedger), "未选根前不得向 roots/default 写入账本。");
                        string fb;
                        bool isWarn;
                        Assert.True(form.ApplyFirstRunSelectedRoot(chosenRoot, out fb, out isWarn), fb);
                        Assert.False(isWarn);

                        var ver = (OwnedFileVerifier)Field(form, "_ownedVerifier");
                        string expectedIso = CaptureDirectoryLock.BuildIsolatedMetadataDir(cfgDir, chosenRoot);
                        Assert.True(ver.LedgerPath.StartsWith(expectedIso, StringComparison.OrdinalIgnoreCase),
                            "首次选根后必须重建至真实根目录隔离目录，实际=" + ver.LedgerPath);
                        Assert.False(File.Exists(defaultLedger));
                    }
                }
                finally
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
            });

            TestRunner.Run("UI-Main：R5_SwitchRootRebind_RunsRecoveryAndFreezesCrashEntry", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "iw-r5-switch-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                string cfgDir = Path.Combine(dir, "cfg");
                string rootX = Path.Combine(dir, "root-x");
                string rootY = Path.Combine(dir, "root-y");
                Directory.CreateDirectory(cfgDir);
                Directory.CreateDirectory(rootX);
                Directory.CreateDirectory(rootY);
                try
                {
                    var clock = new StepClock { Now = new DateTime(2026, 12, 21, 15, 0, 0) };
                    string cfgPath = Path.Combine(cfgDir, "config.json");
                    string progPath = Path.Combine(cfgDir, "progress.json");
                    var store = new ConfigStore(new ConfigPaths { AuthoritativePath = cfgPath, IsFallback = false }, delegate { return true; });
                    var pStore = new InspectionProgressStore(progPath);
                    var cfgY = AppConfig.CreateDefault();
                    cfgY.RootPath = rootY;
                    cfgY.Devices = new List<string> { "A" };
                    Assert.True(store.Save(cfgY).Saved);

                    // 在根 X 预先制造未恢复的 ProgressCommitted 事务
                    string isoX = CaptureDirectoryLock.BuildIsolatedMetadataDir(cfgDir, rootX);
                    Directory.CreateDirectory(isoX);
                    string relA = "2026-12-21/A.png";
                    string fullA = Path.Combine(rootX, "2026-12-21", "A.png");
                    Directory.CreateDirectory(Path.GetDirectoryName(fullA));
                    using (var bmp = new Bitmap(16, 16))
                    {
                        bmp.Save(fullA, System.Drawing.Imaging.ImageFormat.Png);
                    }
                    string shaA = OwnedFileVerifier.ComputeSha256Hex(fullA);
                    var journal = new CaptureTransactionJournal(Path.Combine(isoX, "capture-tx.journal.json"), new AtomicConfigWriter(), PlatformFileIdentityInspector.Instance);
                    string jErr;
                    Assert.True(journal.TryUpsert(new CaptureTxJournalEntry
                    {
                        TxId = "tx-crash-x",
                        OperationType = CaptureTxOperationType.NewCapture,
                        CaptureId = "cap-crash-x",
                        DeviceId = "dev-a",
                        DateKey = "2026-12-21",
                        RootPath = rootX,
                        RelativePath = relA,
                        Sha256Hex = shaA,
                        LengthBytes = new FileInfo(fullA).Length,
                        Phase = CaptureTxPhase.ProgressCommitted,
                        UpdatedUtc = clock.Now.ToUniversalTime()
                    }, out jErr), jErr);

                    var nav = new InspectionFolderNavigator(delegate { return true; }, delegate { });
                    using (var form = new TestMainForm(store, pStore, clock, new FakeWindowPickHooks(), nav, () => 1.0))
                    {
                        MethodInfo rebind = typeof(MainForm).GetMethod(
                            "RebindCaptureServicesForRoot",
                            BindingFlags.Instance | BindingFlags.NonPublic,
                            null,
                            new[] { typeof(string), typeof(bool), typeof(bool) },
                            null);
                        Assert.NotNull(rebind);
                        var warnings = (List<string>)rebind.Invoke(form, new object[] { rootX, true, true });
                        Assert.True(warnings != null && warnings.Count > 0, "切回未恢复崩溃根 X 必须触发恢复并产生冻结告警。");
                        var coord = (CaptureCoordinator)Field(form, "_coordinator");
                        var frozenRec = coord.FindByCaptureId("cap-crash-x");
                        Assert.NotNull(frozenRec);
                        Assert.Equal(CaptureRecordStatus.NeedsReview, frozenRec.Status);
                    }
                }
                finally
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
            });
        }

        private static Panel FindAutoScrollCard(Control root)
        {
            if (root == null) return null;
            var p = root as Panel;
            if (p != null && p.AutoScroll) return p;
            foreach (Control child in root.Controls)
            {
                Panel hit = FindAutoScrollCard(child);
                if (hit != null) return hit;
            }
            return null;
        }
    }
}
