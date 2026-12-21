using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using InspectionWidget;
using InspectionWidget.Config;

namespace InspectionWidget.Tests
{
    /// <summary>
    /// 真实 WinForms 控件回归；仅在 --windows-ui 且 Windows STA 线程执行。
    /// 默认纯逻辑入口不会把这些用例计为通过。
    /// </summary>
    public static class SettingsUiTests
    {
        public const int CaseCount = 24;

        public static void RunAll()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            TestRunner.Run("UI：设置窗五页与关键按钮/网格可创建", () =>
            {
                Console.WriteLine("[START] 设置窗五页与关键按钮/网格可创建");
                using (var env = new UiEnv())
                {
                    SettingsForm form = env.Form;
                    Assert.NotNull(env.Field(form, "_deviceEditor"));
                    Assert.NotNull(env.Field(form, "_credentialRowsPanel"));
                    Assert.NotNull(env.Field(form, "_feedbackLabel"));
                    Assert.NotNull(env.Field(form, "_applyButton"));
                    Assert.NotNull(env.Field(form, "_saveButton"));
                    var panels = (Array)env.Field(form, "_groupPanels");
                    Assert.Equal(5, panels.Length);
                    var buttons = (Array)env.Field(form, "_navButtons");
                    Assert.Equal(5, buttons.Length);
                    Assert.Equal("应用设置", ((Button)env.Field(form, "_applyButton")).AccessibleName);
                    Assert.Equal("保存设置并关闭", ((Button)env.Field(form, "_saveButton")).AccessibleName);
                    Assert.Equal("设备列表", ((DeviceEditorControl)env.Field(form, "_deviceEditor")).Grid.AccessibleName);
                }
            });

            TestRunner.Run("UI：新增空白设备行后应用失败，Saved 不触发且草稿保留", () =>
            {
                Console.WriteLine("[START] 新增空白设备行");
                using (var env = new UiEnv())
                {
                    Console.WriteLine("[STEP] UiEnv 已显示");
                    int saved = 0;
                    env.Form.Saved += delegate { saved++; };
                    var editor = (DeviceEditorControl)env.Field(env.Form, "_deviceEditor");
                    Console.WriteLine("[STEP] 准备调用 AddDevice");
                    env.Invoke(editor, "AddDevice");
                    Console.WriteLine("[STEP] AddDevice 返回");
                    Assert.Equal(3, ((SettingsDraft)env.Field(env.Form, "_draft")).Devices.Count);
                    Assert.Equal(3, editor.Grid.Rows.Count);
                    Assert.Equal("1", editor.Grid.Rows[0].HeaderCell.Value as string);
                    Assert.Equal("2", editor.Grid.Rows[1].HeaderCell.Value as string);
                    Assert.Equal("3", editor.Grid.Rows[2].HeaderCell.Value as string);

                    Console.WriteLine("[STEP] 准备调用 ApplyInternal");
                    bool applied = (bool)env.Invoke(env.Form, "ApplyInternal", false);
                    Console.WriteLine("[STEP] ApplyInternal 返回：" + applied);
                    Assert.False(applied, "不应应用成功，反馈：" + env.FeedbackText());
                    Assert.Equal(0, saved);
                    Assert.True(env.Config.Devices.Count >= 1);
                    Assert.True(((Label)env.Field(env.Form, "_feedbackLabel")).Text.Contains("第"));
                }
            });

            TestRunner.Run("UI：改名后直接应用，LastDevice 跟随且一次提交一次 Saved", () =>
            {
                Console.WriteLine("[START] 改名后直接应用");
                using (var env = new UiEnv())
                {
                    int saved = 0;
                    env.Form.Saved += delegate { saved++; };
                    var draft = (SettingsDraft)env.Field(env.Form, "_draft");
                    draft.LastDevice = "设备A";
                    var editor = (DeviceEditorControl)env.Field(env.Form, "_deviceEditor");
                    DataGridView grid = editor.Grid;
                    grid.CurrentCell = grid.Rows[0].Cells[0];
                    grid.BeginEdit(true);
                    Application.DoEvents();
                    var box = grid.EditingControl as TextBox;
                    Assert.NotNull(box, "应进入真实文本框编辑态");
                    box.Text = "新名";
                    grid.EndEdit();

                    bool applied = (bool)env.Invoke(env.Form, "ApplyInternal", false);
                    Assert.True(applied, "应用失败，反馈：" + env.FeedbackText());
                    Assert.Equal(1, saved);
                    Assert.Equal("新名", draft.Devices[0].Name);
                    Assert.Equal("新名", draft.LastDevice);
                    Assert.Equal("新名", env.Form.ResultConfig.Devices[0]);
                    Assert.Equal("新名", env.Form.ResultConfig.LastDevice);
                }
            });

            TestRunner.Run("UI：设备改名输入后按 Esc 取消，草稿与保存仍为原名", () =>
            {
                Console.WriteLine("[START] 设备改名 Esc 取消");
                using (var env = new UiEnv())
                {
                    var draft = (SettingsDraft)env.Field(env.Form, "_draft");
                    draft.LastDevice = "设备A";
                    var editor = (DeviceEditorControl)env.Field(env.Form, "_deviceEditor");
                    DataGridView grid = editor.Grid;
                    grid.CurrentCell = grid.Rows[0].Cells[0];
                    grid.BeginEdit(true);
                    Application.DoEvents();
                    var box = grid.EditingControl as TextBox;
                    Assert.NotNull(box, "应进入真实文本框编辑态");

                    box.Text = "临时改名";
                    Assert.True(env.SendEscape(), "编辑态 Esc 应由设置窗处理");
                    Application.DoEvents();
                    Console.WriteLine("[STEP] 第一次取消：" + editor.LastCancelDiagnostic);
                    Assert.False(grid.IsCurrentCellInEditMode,
                        "Esc 后必须退出编辑态：" + editor.LastCancelDiagnostic);
                    Assert.Equal("设备A", draft.Devices[0].Name);
                    Assert.Equal("设备A", draft.LastDevice);
                    Assert.Equal("设备A", env.Load().Config.Devices[0]);

                    box = null;
                    grid.CurrentCell = grid.Rows[0].Cells[0];
                    grid.BeginEdit(true);
                    Application.DoEvents();
                    box = grid.EditingControl as TextBox;
                    Assert.NotNull(box, "非法输入前应能再次进入编辑态");
                    box.Text = "CON";
                    Assert.True(env.SendEscape(), "非法输入时 Esc 也应由设置窗处理");
                    Application.DoEvents();
                    Console.WriteLine("[STEP] 第二次取消：" + editor.LastCancelDiagnostic);
                    Assert.False(grid.IsCurrentCellInEditMode,
                        "非法输入 Esc 也应退出编辑态：" + editor.LastCancelDiagnostic);
                    Assert.Equal("设备A", draft.Devices[0].Name);
                    Assert.Equal("设备A", draft.LastDevice);
                    Assert.Equal("设备A", env.Load().Config.Devices[0]);

                    bool applied = (bool)env.Invoke(env.Form, "ApplyInternal", false);
                    Assert.True(applied, "应用失败，反馈：" + env.FeedbackText());
                    Assert.Equal("设备A", env.Load().Config.Devices[0]);
                }
            });

            TestRunner.Run("UI：重复名阻止应用，原草稿输入保留且磁盘不变", () =>
            {
                Console.WriteLine("[START] 重复名阻止应用");
                using (var env = new UiEnv())
                {
                    int saved = 0;
                    env.Form.Saved += delegate { saved++; };
                    var draft = (SettingsDraft)env.Field(env.Form, "_draft");
                    draft.Devices[0].Name = "设备B";
                    bool applied = (bool)env.Invoke(env.Form, "ApplyInternal", false);
                    Assert.False(applied, "不应应用成功，反馈：" + env.FeedbackText());
                    Assert.Equal(0, saved);
                    Assert.Equal("设备B", draft.Devices[0].Name);
                    Assert.Equal("设备A", env.Load().Config.Devices[0]);
                }
            });

            TestRunner.Run("UI：非法设备名阻止切页，不丢输入", () =>
            {
                Console.WriteLine("[START] 非法设备名阻止切页");
                using (var env = new UiEnv())
                {
                    var draft = (SettingsDraft)env.Field(env.Form, "_draft");
                    draft.Devices[0].Name = "CON";
                    env.Invoke(env.Form, "OnNavClicked", 1);
                    var panels = (Array)env.Field(env.Form, "_groupPanels");
                    Assert.True(((Control)panels.GetValue(0)).Visible);
                    Assert.False(((Control)panels.GetValue(1)).Visible);
                    Assert.Equal("CON", draft.Devices[0].Name);
                }
            });

            TestRunner.Run("UI：应用后继续修改再关闭，磁盘保留最后一次应用", () =>
            {
                Console.WriteLine("[START] 应用后继续修改再关闭");
                using (var env = new UiEnv())
                {
                    var draft = (SettingsDraft)env.Field(env.Form, "_draft");
                    bool first = (bool)env.Invoke(env.Form, "ApplyInternal", false);
                    Assert.True(first);
                    string savedRoot = env.Form.ResultConfig.RootPath;

                    draft.RootPath = "E:\\以后再说";
                    env.Invoke(env.Form, "MarkDirty");
                    env.CloseWithoutPrompt();
                    Assert.Equal(savedRoot, env.Load().Config.RootPath);
                }
            });

            TestRunner.Run("UI：凭据清除可撤销，NeedsReset 保留到提交结果", () =>
            {
                Console.WriteLine("[START] 凭据清除可撤销");
                using (var env = new UiEnv())
                {
                    var draft = (SettingsDraft)env.Field(env.Form, "_draft");
                    Assert.Equal(1, draft.Credentials.Count);
                    draft.Credentials[0].OriginalNeedsReset = true;
                    var rows = (IList)env.Field(env.Form, "_credentialRows");
                    object row = rows[0];
                    env.Invoke(env.Form, "ClearCredential", row);
                    Assert.True(draft.Credentials[0].Cleared);
                    Assert.True(draft.Credentials[0].OriginalNeedsReset);
                    env.Invoke(env.Form, "UndoClearCredential", row);
                    Assert.False(draft.Credentials[0].Cleared);

                    bool applied = (bool)env.Invoke(env.Form, "ApplyInternal", false);
                    Assert.True(applied, "应用失败，反馈：" + env.FeedbackText());
                    Assert.True(env.Form.ResultConfig.Credentials[0].NeedsReset);
                }
            });

            TestRunner.Run("UI：导入前校验保留当前凭据明文输入", () =>
            {
                Console.WriteLine("[START] 导入前校验保留凭据输入");
                using (var env = new UiEnv())
                {
                    var rows = (IList)env.Field(env.Form, "_credentialRows");
                    object row = rows[0];
                    TextBox name = (TextBox)env.Field(row, "NameBox");
                    TextBox secret = (TextBox)env.Field(row, "SecretBox");
                    name.Text = "临时改名";
                    secret.Text = "当前明文";
                    bool valid = (bool)env.Invoke(env.Form, "ValidateCredentialInputsForImport");
                    Assert.True(valid);
                    Assert.Equal("临时改名", name.Text);
                    Assert.Equal("当前明文", secret.Text);
                    Assert.True(object.ReferenceEquals(row,
                        ((IList)env.Field(env.Form, "_credentialRows"))[0]));
                }
            });

            TestRunner.Run("UI：设置窗口按 200% 初始化缩放且布局已应用", () =>
            {
                Console.WriteLine("[START] 200% 初始化缩放");
                using (var env = new UiEnv(200))
                {
                    Assert.Equal(2.0,
                        (double)env.Field(env.Form, "_uiScaleFactor"));
                    Assert.True((bool)env.Field(env.Form, "_layoutScaleApplied"));
                    var editor = (DeviceEditorControl)env.Field(env.Form, "_deviceEditor");
                    Assert.True(editor.Grid.Columns[0].Width >= 1200,
                        "设备名称列应随 200% 档位放大");
                }
            });

            TestRunner.Run("UI：设置窗与导入预览不叠加系统 DPI 自动缩放", () =>
            {
                Console.WriteLine("[START] 系统 DPI 不叠加");
                using (var env = new UiEnv(150, 1.5))
                {
                    Assert.Equal(AutoScaleMode.None, env.Form.AutoScaleMode);
                    Assert.Equal(2.25, (double)env.Field(env.Form, "_uiScaleFactor"));
                    ConfigImportDocument document;
                    string error;
                    Assert.True(ConfigJsonReader.TryParse(
                        "{\"Format\":\"InspectionWidget.Settings\",\"Version\":1,"
                        + "\"CredentialMode\":\"Excluded\",\"Config\":{\"Devices\":[]}}",
                        out document, out error), error);
                    using (var preview = new ConfigTransferForm(
                        document,
                        env.Config,
                        new FakeProtector(),
                        2.25))
                    {
                        Assert.Equal(AutoScaleMode.None, preview.AutoScaleMode);
                        var changes = (TextBox)env.Field(preview, "_deviceChangeBox");
                        Assert.Equal("设备变化预览", changes.AccessibleName);
                        Assert.True(changes.ReadOnly);
                        Assert.True(changes.Multiline);
                        Assert.Equal(ScrollBars.Vertical, changes.ScrollBars);
                    }
                }
            });

            TestRunner.Run("UI：凭据列表滚动后上移与删除行位置与滚动偏移对齐且不漂移", () =>
            {
                Console.WriteLine("[START] 凭据列表 AutoScroll 位置对齐");
                using (var env = new UiEnv())
                {
                    env.Invoke(env.Form, "OnNavClicked", 1);
                    for (int i = 0; i < 8; i++)
                        env.Invoke(env.Form, "AddCredential");

                    var panel = (Panel)env.Field(env.Form, "_credentialRowsPanel");
                    var rows = (IList)env.Field(env.Form, "_credentialRows");
                    Assert.True(rows.Count >= 8);
                    panel.PerformLayout();
                    panel.AutoScrollPosition = new Point(0, 140);
                    Application.DoEvents();
                    int scrollYBefore = panel.AutoScrollPosition.Y;
                    Assert.True(scrollYBefore < 0, "应出现垂直滚动偏移");

                    env.Invoke(env.Form, "MoveCredential", rows[4], -1);
                    Application.DoEvents();
                    int scrollYAfterMove = panel.AutoScrollPosition.Y;
                    Assert.True(scrollYAfterMove < 0);
                    Control firstAfterMove = (Control)env.Field(rows[0], "Panel");
                    Control secondAfterMove = (Control)env.Field(rows[1], "Panel");
                    Assert.Equal(scrollYAfterMove, firstAfterMove.Top);
                    int step = secondAfterMove.Top - firstAfterMove.Top;
                    Assert.True(step > firstAfterMove.Height);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        Control p = (Control)env.Field(rows[i], "Panel");
                        Assert.Equal(scrollYAfterMove + i * step, p.Top);
                    }

                    while (rows.Count > 1)
                        env.Invoke(env.Form, "DeleteCredential", rows[rows.Count - 1]);
                    Application.DoEvents();
                    Assert.Equal(0, panel.AutoScrollPosition.Y);
                    Assert.Equal(0, ((Control)env.Field(rows[0], "Panel")).Top);
                }
            });

            TestRunner.Run("UI：快捷链接滚动后上移与删除行位置对齐且缩减时钳制滚动", () =>
            {
                Console.WriteLine("[START] 快捷链接 AutoScroll 位置对齐");
                using (var env = new UiEnv())
                {
                    env.Invoke(env.Form, "OnNavClicked", 2);
                    for (int i = 0; i < 10; i++)
                        env.Invoke(env.Form, "AddLink");

                    var panel = (Panel)env.Field(env.Form, "_linkRowsPanel");
                    var rows = (IList)env.Field(env.Form, "_linkRows");
                    Assert.True(rows.Count >= 10);
                    panel.PerformLayout();
                    panel.AutoScrollPosition = new Point(0, 120);
                    Application.DoEvents();
                    int scrollYBefore = panel.AutoScrollPosition.Y;
                    Assert.True(scrollYBefore < 0, "快捷链接应出现垂直滚动偏移");

                    env.Invoke(env.Form, "MoveLink", rows[5], -1);
                    Application.DoEvents();
                    int scrollYAfterMove = panel.AutoScrollPosition.Y;
                    Assert.True(scrollYAfterMove < 0);
                    Control firstAfterMove = (Control)env.Field(rows[0], "Panel");
                    Control secondAfterMove = (Control)env.Field(rows[1], "Panel");
                    Assert.Equal(scrollYAfterMove, firstAfterMove.Top);
                    int step = secondAfterMove.Top - firstAfterMove.Top;
                    Assert.True(step > firstAfterMove.Height);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        Control p = (Control)env.Field(rows[i], "Panel");
                        Assert.Equal(scrollYAfterMove + i * step, p.Top);
                    }

                    while (rows.Count > 1)
                        env.Invoke(env.Form, "DeleteLink", rows[rows.Count - 1]);
                    Application.DoEvents();
                    Assert.Equal(0, panel.AutoScrollPosition.Y);
                    Assert.Equal(0, ((Control)env.Field(rows[0], "Panel")).Top);
                }
            });

            TestRunner.Run("UI：设置窗与导入预览窗使用现代分组卡（无 GroupBox）且色板一致", () =>
            {
                Console.WriteLine("[START] 设置窗与导入预览窗无 GroupBox 与色板检查");
                using (var env = new UiEnv())
                {
                    Assert.Equal(UiTheme.PageBackColor, env.Form.BackColor);
                    AssertNoGroupBoxRecursive(env.Form);

                    var editor = (DeviceEditorControl)env.Field(env.Form, "_deviceEditor");
                    Assert.Equal(UiTheme.CardBackColor, editor.Grid.BackgroundColor);

                    env.Form.Size = env.Form.MinimumSize;
                    for (int i = 0; i < 5; i++)
                    {
                        env.Invoke(env.Form, "OnNavClicked", i);
                        Application.DoEvents();
                    }

                    var importedCfg = AppConfig.CreateDefault();
                    importedCfg.Devices = new List<string> { "核心A", "核心B", "核心C" };
                    var doc = new ConfigImportDocument
                    {
                        SourcePath = "C:\\temp\\sample.json",
                        Kind = ConfigSourceKind.Exchange,
                        CredentialMode = "none",
                        Config = importedCfg
                    };
                    using (var transfer = new ConfigTransferForm(doc, env.Config, new FakeProtector(), 1.0))
                    {
                        transfer.ShowInTaskbar = false;
                        transfer.Show();
                        Application.DoEvents();
                        Assert.Equal(UiTheme.PageBackColor, transfer.BackColor);
                        AssertNoGroupBoxRecursive(transfer);

                        transfer.Size = transfer.MinimumSize;
                        Application.DoEvents();
                        var previewBox = (TextBox)env.Field(transfer, "_deviceChangeBox");
                        Assert.True(previewBox.Right <= previewBox.Parent.ClientSize.Width,
                            "导入预览设备框不应溢出卡片右边界");
                    }
                }
            });

            TestRunner.Run("UI：设置窗底栏应用、保存并关闭、取消按钮在不同缩放与最小尺寸下完整可见", () =>
            {
                Console.WriteLine("[START] 设置窗底栏按钮可见性与边界检查");
                int[] scales = { 100, 150, 200 };
                for (int i = 0; i < scales.Length; i++)
                {
                    using (var env = new UiEnv(scales[i]))
                    {
                        AssertBottomButtonsVisible(env);
                        env.Form.Size = env.Form.MinimumSize;
                        Application.DoEvents();
                        AssertBottomButtonsVisible(env);
                    }
                }
            });

            TestRunner.Run("UI：快捷链接与凭据表头可见且动态新增行高按缩放生效、子控件不裁切", () =>
            {
                Console.WriteLine("[START] 快捷链接与凭据动态行缩放布局检查");
                using (var env = new UiEnv(150))
                {
                    env.Invoke(env.Form, "OnNavClicked", 2);
                    Application.DoEvents();
                    var linkHeader = (Control)env.Field(env.Form, "_linkHeader");
                    Assert.True(linkHeader.Visible && linkHeader.Height > 0, "快捷链接表头应可见");

                    env.Invoke(env.Form, "AddLink");
                    Application.DoEvents();
                    var linkRows = (IList)env.Field(env.Form, "_linkRows");
                    Assert.Equal(1, linkRows.Count);
                    object lRow = linkRows[0];
                    var lPanel = (Control)env.Field(lRow, "Panel");
                    Assert.True(lPanel.Height >= 66, "150% 缩放下快捷链接行高应同步放大：" + lPanel.Height);
                    AssertChildInside(lPanel, (Control)env.Field(lRow, "EnabledBox"), "Link.EnabledBox");
                    AssertChildInside(lPanel, (Control)env.Field(lRow, "TitleBox"), "Link.TitleBox");
                    AssertChildInside(lPanel, (Control)env.Field(lRow, "UrlBox"), "Link.UrlBox");
                    AssertChildInside(lPanel, (Control)env.Field(lRow, "UpButton"), "Link.UpButton");
                    AssertChildInside(lPanel, (Control)env.Field(lRow, "DownButton"), "Link.DownButton");
                    AssertChildInside(lPanel, (Control)env.Field(lRow, "DeleteButton"), "Link.DeleteButton");

                    env.Invoke(env.Form, "OnNavClicked", 1);
                    Application.DoEvents();
                    var credHeader = (Control)env.Field(env.Form, "_credentialHeader");
                    Assert.True(credHeader.Visible && credHeader.Height > 0, "凭据表头应可见");

                    env.Invoke(env.Form, "AddCredential");
                    Application.DoEvents();
                    var credRows = (IList)env.Field(env.Form, "_credentialRows");
                    object cRow = credRows[credRows.Count - 1];
                    var cPanel = (Control)env.Field(cRow, "Panel");
                    Assert.True(cPanel.Height >= 66, "150% 缩放下凭据行高应同步放大：" + cPanel.Height);
                    AssertChildInside(cPanel, (Control)env.Field(cRow, "NameBox"), "Credential.NameBox");
                    AssertChildInside(cPanel, (Control)env.Field(cRow, "SecretBox"), "Credential.SecretBox");
                    AssertChildInside(cPanel, (Control)env.Field(cRow, "DeleteButton"), "Credential.DeleteButton");
                }
            });

            TestRunner.Run("UI：存储与显示页面缩小时无横向溢出、缩放下拉框保持正常宽度且可垂直滚动", () =>
            {
                Console.WriteLine("[START] 存储与显示垂直滚动与缩放下拉框宽度检查");
                using (var env = new UiEnv(150))
                {
                    env.Invoke(env.Form, "OnNavClicked", 3);
                    Application.DoEvents();
                    var scaleCombo = (ComboBox)env.Field(env.Form, "_uiScaleComboBox");
                    Assert.True(scaleCombo.Width >= 140, "界面缩放下拉框不应被压扁：" + scaleCombo.Width);

                    var storagePage = (InspectionWidget.Presentation.Settings.StoragePage)env.Field(env.Form, "_storagePage");
                    Assert.NotNull(storagePage);
                    Assert.True(storagePage.AutoScroll, "扁平 StoragePage 应开启 AutoScroll");
                    for (int i = 0; i < storagePage.Controls.Count; i++)
                    {
                        Control child = storagePage.Controls[i];
                        if (!child.Visible) continue;
                        Assert.True(child.Right <= storagePage.ClientSize.Width + 2,
                            "存储页控件宽不应超出页面客户区宽：" + child.Name + " " + child.Right + " > " + storagePage.ClientSize.Width);
                    }

                    env.Form.Size = env.Form.MinimumSize;
                    Application.DoEvents();
                    Assert.True(storagePage.AutoScroll, "存储页应开启 AutoScroll");
                    Assert.True(storagePage.VerticalScroll.Visible || storagePage.AutoScrollMinSize.Height > storagePage.ClientSize.Height,
                        "缩小时存储页应能触发垂直滚动");
                }
            });

            TestRunner.Run("UI：配置备份与存储长文本及长路径自动换行且不溢出右边界", () =>
            {
                Console.WriteLine("[START] 长文本自动换行与右边界检查");
                using (var env = new UiEnv())
                {
                    var draft = (SettingsDraft)env.Field(env.Form, "_draft");
                    draft.RootPath = "C:\\工作\\02 运维\\03 巡检与审计\\2026\\2026.11\\超长目录名_用于验证自动换行不会横向溢出卡片右边界";
                    env.Form.Size = env.Form.MinimumSize;

                    env.Invoke(env.Form, "OnNavClicked", 3);
                    Application.DoEvents();
                    var planCheck = (Control)env.Field(env.Form, "_planModeCheckBox");
                    var hideTrue = (Control)env.Field(env.Form, "_hideVisitedTrueRadio");
                    var autoClear = (Control)env.Field(env.Form, "_autoClearCheckBox");
                    Assert.True(planCheck.Right <= planCheck.Parent.ClientSize.Width,
                        "计划复选框不应溢出：" + planCheck.Bounds + " vs " + planCheck.Parent.ClientSize);
                    Assert.True(hideTrue.Right <= hideTrue.Parent.ClientSize.Width,
                        "隐藏已点过单选框不应溢出：" + hideTrue.Bounds + " vs " + hideTrue.Parent.ClientSize);
                    Assert.True(autoClear.Right <= autoClear.Parent.ClientSize.Width,
                        "清空剪贴板复选框不应溢出：" + autoClear.Bounds + " vs " + autoClear.Parent.ClientSize);

                    env.Invoke(env.Form, "OnNavClicked", 4);
                    Application.DoEvents();
                    var aboutRoot = (Label)env.Field(env.Form, "_aboutRootPathLabel");
                    Assert.True(aboutRoot.Right <= aboutRoot.Parent.ClientSize.Width,
                        "关于根目录应换行不溢出：" + aboutRoot.Bounds + " vs " + aboutRoot.Parent.ClientSize);
                }
            });

            TestRunner.Run("UI：v1.2.2 配置预览换行、关于版本标签及 HotkeyTextBox 输入限制检查", () =>
            {
                Console.WriteLine("[START] v1.2.2 SettingsForm 与 ConfigTransferForm 回归检查");
                using (var env = new UiEnv())
                {
                    env.Invoke(env.Form, "OnNavClicked", 1);
                    env.Invoke(env.Form, "AddCredential");
                    Application.DoEvents();
                    var credRows = (IList)env.Field(env.Form, "_credentialRows");
                    var hotkeyBox = (TextBox)env.Field(credRows[credRows.Count - 1], "HotkeyBox");
                    Assert.Equal(ImeMode.Disable, hotkeyBox.ImeMode);
                    Assert.False(hotkeyBox.ShortcutsEnabled);

                    env.Invoke(env.Form, "OnNavClicked", 4);
                    Application.DoEvents();
                    var transferPage = ((Panel[])env.Field(env.Form, "_groupPanels"))[4];
                    Assert.True(FindLabelWithText(transferPage, "巡检助手 v2.0.0"),
                        "关于卡片应显示巡检助手 v2.0.0");

                    ConfigImportDocument doc;
                    string err;
                    Assert.True(ConfigJsonReader.TryParse(
                        "{\"Format\":\"InspectionWidget.Settings\",\"Version\":1,"
                        + "\"CredentialMode\":\"Excluded\",\"Config\":{\"Devices\":[]}}",
                        out doc, out err), err);
                    using (var preview = new ConfigTransferForm(doc, env.Config, new FakeProtector(), 1.0))
                    {
                        var changes = (TextBox)env.Field(preview, "_deviceChangeBox");
                        Assert.Equal(ScrollBars.Vertical, changes.ScrollBars);
                        Assert.True(changes.WordWrap, "ConfigTransferForm._deviceChangeBox 应开启 WordWrap");
                    }
                }
            });

            TestRunner.Run("UI：存储与显示页按需懒加载且扁平化零嵌套 TableLayoutPanel", () =>
            {
                using (var env = new UiEnv())
                {
                    // 打开设置窗时 StoragePage 尚未构造
                    Assert.Null(env.Field(env.Form, "_storagePage"));
                    env.Invoke(env.Form, "OnNavClicked", 3);
                    Application.DoEvents();
                    var storagePage = (Control)env.Field(env.Form, "_storagePage");
                    Assert.NotNull(storagePage);
                    AssertNoTableLayoutRecursive(storagePage);

                    var changeBtn = (Button)env.Field(storagePage, "ChangeRootButton");
                    var selectBtn = (Button)env.Field(storagePage, "UsbSelectButton");
                    var clearBtn = (Button)env.Field(storagePage, "UsbClearButton");
                    Assert.True(changeBtn.Height >= 32, "更改按钮最小高 >= 32");
                    Assert.True(selectBtn.Height >= 32, "选择按钮最小高 >= 32");
                    Assert.True(clearBtn.Height >= 32, "清除按钮最小高 >= 32");
                    AssertBottomButtonsVisible(env);
                }
            });

            TestRunner.Run("UI：离开设备页无未提交改动时不重复校验，切页顺滑", () =>
            {
                using (var env = new UiEnv())
                {
                    var editor = (DeviceEditorControl)env.Field(env.Form, "_deviceEditor");
                    Assert.False(editor.NeedsCommit, "初始状态无未提交编辑");
                    env.Invoke(env.Form, "OnNavClicked", 3);
                    Application.DoEvents();
                    var panels = (Panel[])env.Field(env.Form, "_groupPanels");
                    Assert.True(panels[3].Visible);
                    Assert.False(panels[0].Visible);
                }
            });

            TestRunner.Run("UI：设备关联选择器支持绑定/解绑并实时提示失效绑定", () =>
            {
                using (var env = new UiEnv())
                {
                    var draft = (SettingsDraft)env.Field(env.Form, "_draft");
                    draft.QuickLinks.Add(new QuickLinkEntry { Id = "ql-ui-1", Title = "网管", Url = "https://nms.example.com", Enabled = true });
                    draft.Credentials.Add(new CredentialDraft { Id = "cr-ui-1", Title = "值班账号", OriginalSecret = "enc" });
                    env.Invoke(env.Form, "RefreshBindingSelector");

                    var linkCombo = (ComboBox)env.Field(env.Form, "_bindingLinkCombo");
                    var credCombo = (ComboBox)env.Field(env.Form, "_bindingCredCombo");
                    var clearBtn = (Button)env.Field(env.Form, "_bindingClearButton");
                    var warnLbl = (Label)env.Field(env.Form, "_bindingWarningLabel");
                    Assert.True(linkCombo.Items.Count >= 2);
                    Assert.True(credCombo.Items.Count >= 2);
                    Assert.True(clearBtn.Height >= 32);

                    linkCombo.SelectedIndex = linkCombo.Items.Count - 1;
                    credCombo.SelectedIndex = credCombo.Items.Count - 1;
                    Application.DoEvents();
                    Assert.Equal(1, draft.DeviceBindings.Count);
                    Assert.Equal("ql-ui-1", draft.DeviceBindings[0].LinkedQuickLinkId);
                    Assert.Equal("cr-ui-1", draft.DeviceBindings[0].LinkedCredentialId);

                    // 模拟被删链接 → 必须出现失效绑定警告
                    draft.QuickLinks.Clear();
                    env.Invoke(env.Form, "RefreshBindingSelector");
                    Assert.True(warnLbl.Visible && warnLbl.Text.Contains("失效绑定"), "应显示失效绑定提示");

                    clearBtn.PerformClick();
                    Application.DoEvents();
                    Assert.Equal(0, draft.DeviceBindings.Count);
                    Assert.False(warnLbl.Visible);
                }
            });

            TestRunner.Run("UI：存储与显示页显式提供隐私模式与减少动效开关并往返保存", () =>
            {
                using (var env = new UiEnv())
                {
                    env.Invoke(env.Form, "OnNavClicked", 3);
                    Application.DoEvents();
                    var storagePage = (InspectionWidget.Presentation.Settings.StoragePage)env.Field(env.Form, "_storagePage");
                    Assert.NotNull(storagePage.PrivacyModeCheckBox);
                    Assert.NotNull(storagePage.ReduceMotionCheckBox);
                    storagePage.PrivacyModeCheckBox.Checked = true;
                    storagePage.ReduceMotionCheckBox.Checked = true;
                    Application.DoEvents();

                    bool applied = (bool)env.Invoke(env.Form, "ApplyInternal", false);
                    Assert.True(applied, env.FeedbackText());
                    AppConfig saved = env.Load().Config;
                    Assert.True(saved.PrivacyMode);
                    Assert.True(saved.ReduceMotion);
                }
            });

            TestRunner.Run("UI：异步应用设置（FreezeSnapshot 后台落盘）不阻塞 UI 消息泵且完成后刷新", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "iw_slow_ui_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    var paths = new ConfigPaths { AuthoritativePath = Path.Combine(dir, "config.json"), IsFallback = false };
                    var cfg = AppConfig.CreateDefault();
                    var store = new ConfigStore(paths, delegate(string d)
                    {
                        System.Threading.Thread.Sleep(2000);
                        return true;
                    });
                    store.Save(cfg);
                    using (var form = new SettingsForm(cfg, store, new FakeProtector(), 1.0))
                    {
                        form.Show();
                        Application.DoEvents();
                        bool completed = false;
                        form.ApplyCompleted += delegate { completed = true; };
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        form.BeginApplyAsync(false);
                        long callMs = sw.ElapsedMilliseconds;
                        Assert.True(callMs < 250, "BeginApplyAsync 应立即返回不阻塞 UI 线程，实际耗时 " + callMs + "ms");
                        Assert.True(form.IsApplying);

                        int pumps = 0;
                        while (!completed && sw.ElapsedMilliseconds < 5000)
                        {
                            Application.DoEvents();
                            pumps++;
                            System.Threading.Thread.Sleep(15);
                        }
                        Assert.True(completed, "异步保存应在超时前完成");
                        Assert.True(pumps > 5, "保存期间 UI 消息泵应持续响应");
                        Assert.False(form.IsApplying);
                    }
                }
                finally
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
            });
        }

        private static void AssertNoTableLayoutRecursive(Control root)
        {
            if (root == null) return;
            Assert.False(root is TableLayoutPanel, "扁平 StoragePage 不应包含嵌套 TableLayoutPanel");
            for (int i = 0; i < root.Controls.Count; i++)
                AssertNoTableLayoutRecursive(root.Controls[i]);
        }

        private static bool FindLabelWithText(Control root, string text)
        {
            if (root == null) return false;
            var label = root as Label;
            if (label != null && string.Equals(label.Text, text, StringComparison.Ordinal))
                return true;
            foreach (Control child in root.Controls)
            {
                if (FindLabelWithText(child, text))
                    return true;
            }
            return false;
        }

        private static void AssertBottomButtonsVisible(UiEnv env)
        {
            var apply = (Button)env.Field(env.Form, "_applyButton");
            var save = (Button)env.Field(env.Form, "_saveButton");
            var cancel = (Control)env.Form.CancelButton;
            Rectangle client = env.Form.ClientRectangle;
            Rectangle applyRect = GetBoundsInForm(env.Form, apply);
            Rectangle saveRect = GetBoundsInForm(env.Form, save);
            Rectangle cancelRect = GetBoundsInForm(env.Form, cancel);

            Assert.True(apply.Visible && save.Visible && cancel.Visible, "底栏按钮应全部可见");
            Assert.True(client.Contains(applyRect), "应用按钮超出窗体边界：" + applyRect + " vs " + client);
            Assert.True(client.Contains(saveRect), "保存并关闭按钮超出窗体边界：" + saveRect + " vs " + client);
            Assert.True(client.Contains(cancelRect), "取消按钮超出窗体边界：" + cancelRect + " vs " + client);
            Assert.True(applyRect.Right <= saveRect.Left && saveRect.Right <= cancelRect.Left,
                "底栏按钮不应重叠：" + applyRect + ", " + saveRect + ", " + cancelRect);
        }

        private static Rectangle GetBoundsInForm(Form form, Control ctrl)
        {
            Rectangle screenRect = ctrl.Parent.RectangleToScreen(ctrl.Bounds);
            return form.RectangleToClient(screenRect);
        }

        private static void AssertChildInside(Control parent, Control child, string name)
        {
            Assert.True(child.Visible, name + " 应可见");
            Assert.True(child.Width > 0 && child.Height > 0, name + " 尺寸应大于 0：" + child.Size);
            Assert.True(child.Left >= 0 && child.Top >= 0, name + " 位置不应为负：" + child.Bounds);
            Assert.True(child.Right <= parent.ClientSize.Width,
                name + " 右边界溢出：" + child.Right + " > " + parent.ClientSize.Width);
            Assert.True(child.Bottom <= parent.ClientSize.Height,
                name + " 下边界溢出：" + child.Bottom + " > " + parent.ClientSize.Height);
        }

        private static void AssertNoGroupBoxRecursive(Control root)
        {
            if (root == null) return;
            Assert.False(root is GroupBox, "不应再使用传统 GroupBox：" + root.Text);
            for (int i = 0; i < root.Controls.Count; i++)
                AssertNoGroupBoxRecursive(root.Controls[i]);
        }

        private sealed class UiEnv : IDisposable
        {
            private readonly string _dir;
            private readonly ConfigStore _store;
            public AppConfig Config { get; private set; }
            public SettingsForm Form { get; private set; }

            public UiEnv(int scalePercent = 100, double systemDpiScale = 1.0)
            {
                _dir = Path.Combine(Path.GetTempPath(),
                    "iw-ui-tests-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_dir);
                _store = new ConfigStore(new ConfigPaths
                {
                    AuthoritativePath = Path.Combine(_dir, "config.json"),
                    IsFallback = false
                }, delegate { return true; });
                Config = AppConfig.CreateDefault();
                Config.Devices.Clear();
                Config.Devices.Add("设备A");
                Config.Devices.Add("设备B");
                Config.RootPath = "D:\\shots";
                Config.UiScalePercent = scalePercent;
                Config.Credentials.Add(new CredentialEntry
                {
                    Title = "凭据A",
                    EncryptedSecret = "QUJD"
                });
                Assert.True(_store.Save(Config).Saved);
                _store.Load();
                Form = new SettingsForm(Config, _store, new FakeProtector(), systemDpiScale);
                Form.ShowInTaskbar = false;
                Form.StartPosition = FormStartPosition.Manual;
                Form.Location = new Point(0, 0);
                Form.Show();
                Application.DoEvents();
            }

            public object Field(object target, string name)
            {
                FieldInfo field = target.GetType().GetField(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null) throw new AssertException("找不到字段：" + name);
                return field.GetValue(target);
            }

            public object Invoke(object target, string name, params object[] args)
            {
                MethodInfo method = target.GetType().GetMethod(name,
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (method == null) throw new AssertException("找不到方法：" + name);
                return method.Invoke(target, args);
            }

            public LoadResult Load()
            {
                return new ConfigStore(new ConfigPaths
                {
                    AuthoritativePath = Path.Combine(_dir, "config.json"),
                    IsFallback = false
                }, delegate { return true; }).Load();
            }

            public string FeedbackText()
            {
                Label label = (Label)Field(Form, "_feedbackLabel");
                return label == null ? "(无反馈标签)" : label.Text;
            }

            public bool SendEscape()
            {
                var message = new Message
                {
                    Msg = 0x0100,
                    WParam = (IntPtr)Keys.Escape
                };
                MethodInfo method = typeof(SettingsForm).GetMethod("ProcessCmdKey",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (method == null) throw new AssertException("找不到 ProcessCmdKey");
                return (bool)method.Invoke(Form, new object[] { message, Keys.Escape });
            }

            public void CloseWithoutPrompt()
            {
                FieldInfo flag = Form.GetType().GetField("_closingAfterSave",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                flag.SetValue(Form, true);
                Form.Close();
            }

            public void Dispose()
            {
                if (Form != null && !Form.IsDisposed)
                {
                    CloseWithoutPrompt();
                    Form.Dispose();
                }
                try
                {
                    if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
                }
                catch
                {
                }
            }
        }
    }
}
