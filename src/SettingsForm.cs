using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using InspectionWidget.Capture;
using InspectionWidget.Config;
using InspectionWidget.Credentials;
using InspectionWidget.Native;
using InspectionWidget.Presentation.Layout;
using InspectionWidget.Presentation.Settings;
using InspectionWidget.Presentation.Visual;

namespace InspectionWidget
{
    /// <summary>
    /// 设置窗口：设备 / 凭据 / 快捷链接 / 存储与显示 / 配置备份（含关于信息）。
    /// 所有编辑先进入 SettingsDraft；应用与保存并关闭复用同一提交入口。
    /// Saved 只在成功落盘后触发一次，MainForm 立即刷新运行态。
    /// </summary>
    public class SettingsForm : Form
    {
        private const int GroupDevices = 0;
        private const int GroupCredentials = 1;
        private const int GroupLinks = 2;
        private const int GroupStorage = 3;
        private const int GroupTransfer = 4;

        private readonly ConfigStore _store;
        private readonly ICredentialProtector _protector;
        private readonly SettingsDraft _draft;
        private double _uiScaleFactor;
        private AppConfig _savedConfig;
        private bool _dirty;
        private bool _loading;
        private bool _stale;
        private bool _closingAfterSave;
        private bool _layoutScaleApplied;
        private bool _updatingPageLayout;
        private bool _layingOutCredentialRows;
        private bool _layingOutLinkRows;
        private int _currentGroup;
        private int _applyGeneration;
        private volatile bool _isApplying;
        private volatile bool _disposedOrClosing;
        private readonly AnimationScheduler _animations = new AnimationScheduler();

        public bool IsApplying
        {
            get { return _isApplying; }
        }

        public event EventHandler ApplyCompleted;

        public AppConfig ResultConfig { get; private set; }
        public IReadOnlyList<DeviceRenameRecord> LastAppliedDeviceRenames { get; private set; }
        public bool LastAppliedImportDeviceReplace { get; private set; }
        public event EventHandler Saved;

        private readonly Button[] _navButtons = new Button[5];
        private readonly Panel[] _groupPanels = new Panel[5];
        private readonly Dictionary<Panel, PageMeta> _pageMetas = new Dictionary<Panel, PageMeta>();
        private Panel _navAccent;
        private Panel _contentHost;
        private Label _feedbackLabel;
        private ToolTip _feedbackToolTip;
        private Button _applyButton;
        private Button _saveButton;

        private DeviceEditorControl _deviceEditor;
        private Panel _bindingCard;
        private Label _bindingDeviceLabel;
        private ComboBox _bindingLinkCombo;
        private ComboBox _bindingCredCombo;
        private Button _bindingClearButton;
        private Label _bindingWarningLabel;
        private bool _updatingBindingUi;
        private Panel _credentialRowsPanel;
        private TableLayoutPanel _credentialHeader;
        private readonly List<CredentialRow> _credentialRows = new List<CredentialRow>();
        private Button _addCredentialButton;
        private Label _credentialCountLabel;

        private Panel _linkRowsPanel;
        private TableLayoutPanel _linkHeader;
        private readonly List<LinkRow> _linkRows = new List<LinkRow>();
        private Button _addLinkButton;
        private Label _linkCountLabel;
        private Label _linkEmptyLabel;

        private bool _rootStatusVisible;
        private StoragePage _storagePage;
        private SettingsPresenter _presenter;
        private TextBox _rootPathTextBox;
        private Label _rootStatusLabel;
        private TextBox _usbRootPathTextBox;
        private TextBox _folderPatternTextBox;
        private TextBox _folderPreviewTextBox;
        private CheckBox _autoClearCheckBox;
        private ComboBox _uiScaleComboBox;
        private RadioButton _modeAutoRadio;
        private RadioButton _modePrintWindowRadio;
        private RadioButton _modeBitBltRadio;
        private CheckBox _planModeCheckBox;
        private RadioButton _hideVisitedTrueRadio;
        private RadioButton _hideVisitedFalseRadio;
        private Label _configPathLabel;
        private Label _exportSourceLabel;
        private Label _importDetailLabel;
        private Label _aboutConfigPathLabel;
        private Label _aboutRootPathLabel;
        private Icon _ownedAppIcon;

        private sealed class BufferedPanel : Panel
        {
            public BufferedPanel()
            {
                DoubleBuffered = true;
            }
        }

        private sealed class BufferedTableLayoutPanel : TableLayoutPanel
        {
            public BufferedTableLayoutPanel()
            {
                DoubleBuffered = true;
            }
        }

        private sealed class HotkeyTextBox : TextBox
        {
            public event Action<string> HotkeyCaptured;
            public event Action<string> HotkeyRejected;

            public HotkeyTextBox()
            {
                ReadOnly = true;
                ImeMode = ImeMode.Disable;
                ShortcutsEnabled = false;
                Cursor = Cursors.Hand;
                BackColor = UiTheme.CardBackColor;
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                Keys keyCode = keyData & Keys.KeyCode;
                Keys mods = keyData & Keys.Modifiers;

                if (keyCode == Keys.ProcessKey)
                    return true;

                if ((mods == Keys.None && (keyCode == Keys.Tab || keyCode == Keys.Escape))
                    || (mods == Keys.Shift && keyCode == Keys.Tab)
                    || (mods == Keys.Alt && keyCode == Keys.F4))
                    return base.ProcessCmdKey(ref msg, keyData);

                if (mods == Keys.None && (keyCode == Keys.Back || keyCode == Keys.Delete))
                {
                    if (!string.IsNullOrEmpty(Text))
                    {
                        Text = string.Empty;
                        if (HotkeyCaptured != null)
                            HotkeyCaptured(string.Empty);
                    }
                    return true;
                }

                if (keyCode == Keys.ControlKey || keyCode == Keys.LControlKey || keyCode == Keys.RControlKey
                    || keyCode == Keys.Menu || keyCode == Keys.LMenu || keyCode == Keys.RMenu
                    || keyCode == Keys.ShiftKey || keyCode == Keys.LShiftKey || keyCode == Keys.RShiftKey
                    || keyCode == Keys.LWin || keyCode == Keys.RWin)
                {
                    return true;
                }

                bool winDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0
                    || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0;
                string canonical;
                string error;
                if (HotkeySpec.TryFromKeyEvent(keyData, winDown, out canonical, out error))
                {
                    if (!string.Equals(Text, canonical, StringComparison.Ordinal))
                    {
                        Text = canonical;
                        if (HotkeyCaptured != null)
                            HotkeyCaptured(canonical);
                    }
                }
                else if (HotkeyRejected != null && !string.IsNullOrEmpty(error))
                {
                    HotkeyRejected(error);
                }
                return true;
            }
        }

        private sealed class PageMeta
        {
            public TableLayoutPanel Layout;
            public Label Title;
            public Label Desc;
            public Action<int, int> UpdateContent;
            public int LastWidth = -1;
            public int LastHeight = -1;
        }

        private sealed class LinkRow
        {
            public QuickLinkEntry Draft;
            public TableLayoutPanel Panel;
            public CheckBox EnabledBox;
            public TextBox TitleBox;
            public TextBox UrlBox;
            public Button UpButton;
            public Button DownButton;
            public Button DeleteButton;
        }

        private sealed class CredentialRow
        {
            public CredentialDraft Draft;
            public TableLayoutPanel Panel;
            public TextBox NameBox;
            public TextBox SecretBox;
            public HotkeyTextBox HotkeyBox;
            public Label StatusLabel;
            public Button ClearButton;
            public Button UndoButton;
            public Button DeleteButton;
            public Button UpButton;
            public Button DownButton;
        }

        public SettingsForm(AppConfig config, ConfigStore store, ICredentialProtector protector,
            double systemDpiScale = 1.0)
        {
            if (store == null) throw new ArgumentNullException("store");
            if (protector == null) throw new ArgumentNullException("protector");
            if (systemDpiScale <= 0 || double.IsNaN(systemDpiScale)
                || double.IsInfinity(systemDpiScale))
                throw new ArgumentOutOfRangeException("systemDpiScale");
            _store = store;
            _protector = protector;
            _savedConfig = AppConfigCloner.Clone(config);
            _draft = SettingsDraft.FromConfig(config, store.CurrentRevision);
            // 与主面板同一口径：应用档位 × 系统 DPI，且只由手动布局乘一次。
            _uiScaleFactor = UiScale.Factor(_draft.UiScalePercent) * systemDpiScale;
            UiTheme.UseFontScale(_uiScaleFactor);

            Text = "巡检助手设置";
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            MaximizeBox = true;
            ShowInTaskbar = false;
            BackColor = UiTheme.EffectivePageBack;
            Font = UiTheme.BodyFont;
            // 应用档位与系统 DPI 已合并进 _uiScaleFactor，由 UiTheme.ScaleLayout
            // 统一处理；关闭 WinForms 自动 DPI 缩放，避免再乘一次造成二次缩放。
            // 仅通过 OnDpiChanged 重写接收动态 DPI 变更，避免重复订阅双重放大。
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(840, 680);
            MinimumSize = new Size(620, 460);
            KeyPreview = true;
            _ownedAppIcon = AppIcon.Load();
            if (_ownedAppIcon != null) Icon = _ownedAppIcon;

            _feedbackToolTip = new ToolTip();
            LastAppliedDeviceRenames = new List<DeviceRenameRecord>();
            BuildLayout();
            SyncAllControls();
            SetGroup(GroupDevices);
            UiTheme.ScaleLayout(this, _uiScaleFactor);
            _layoutScaleApplied = true;
            UpdateAllPageLayouts();
            LayoutCredentialRows();
            LayoutLinkRows();
            _dirty = false;
            UpdateTitle();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Form owner = Owner;
            Rectangle work = owner != null ? Screen.FromControl(owner).WorkingArea : Screen.PrimaryScreen.WorkingArea;
            int availableWidth = Math.Max(320, work.Width - 16);
            int availableHeight = Math.Max(240, work.Height - 16);
            int minimumWidth = Math.Min(MinimumSize.Width, availableWidth);
            int minimumHeight = Math.Min(MinimumSize.Height, availableHeight);
            MinimumSize = new Size(minimumWidth, minimumHeight);
            int width = Math.Max(minimumWidth, Math.Min(Width, availableWidth));
            int height = Math.Max(minimumHeight, Math.Min(Height, availableHeight));
            Size = new Size(width, height);
            Location = PanelLayout.CenterInWorkingArea(work, Size);
            UpdateAllPageLayouts();
        }

        /// <summary>注入运行时已知稳定 DeviceId（如来自 InspectionPlan/progress.json），首次添加绑定时直接沿用。</summary>
        public void SeedKnownDeviceIds(IDictionary<string, string> knownIds)
        {
            if (_draft != null && knownIds != null)
                _draft.SeedKnownDeviceIds(knownIds);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            UpdatePageLayout(_groupPanels[_currentGroup]);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // P1-03：异步保存期间禁止关闭窗口，防止丢改动或竞态覆盖
            if (_isApplying)
            {
                e.Cancel = true;
                ShowFeedbackInternal("正在保存设置，请稍候…", UiTheme.SecondaryTextColor);
                return;
            }
            bool pendingDeviceEdit = _deviceEditor != null
                && _deviceEditor.Grid.IsCurrentCellInEditMode;
            if (!_closingAfterSave && (_dirty || pendingDeviceEdit))
            {
                using (var dialog = new DiscardChangesDialog())
                {
                    UiTheme.ScaleLayout(dialog, _uiScaleFactor);
                    if (dialog.ShowDialog(this) != DialogResult.Yes)
                    {
                        e.Cancel = true;
                        return;
                    }
                    if (pendingDeviceEdit && !_deviceEditor.CancelCurrentEdit())
                    {
                        ShowError(GroupDevices, _deviceEditor.LastCancelDiagnostic,
                            _deviceEditor.Grid);
                        e.Cancel = true;
                        return;
                    }
                }
            }
            _disposedOrClosing = true;
            e.Cancel = false;
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_feedbackToolTip != null)
            {
                _feedbackToolTip.Dispose();
                _feedbackToolTip = null;
            }
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                for (int i = 0; i < _credentialRows.Count; i++)
                    DisposeCredentialRow(_credentialRows[i]);
                _credentialRows.Clear();
                if (_feedbackToolTip != null)
                {
                    _feedbackToolTip.Dispose();
                    _feedbackToolTip = null;
                }
                if (_ownedAppIcon != null)
                {
                    Icon = null;
                    _ownedAppIcon.Dispose();
                    _ownedAppIcon = null;
                }
                _animations.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            if (e.DeviceDpiOld > 0 && e.DeviceDpiNew > 0 && e.DeviceDpiOld != e.DeviceDpiNew)
            {
                double ratio = e.DeviceDpiNew / (double)e.DeviceDpiOld;
                _uiScaleFactor *= ratio;
                UiTheme.UseFontScale(_uiScaleFactor);
                UiTheme.ScaleLayout(this, ratio);
                if (_storagePage != null && !_storagePage.IsDisposed)
                    _storagePage.UpdateMetrics(WindowMetrics.FromScale(_uiScaleFactor));
                for (int i = 0; i < _groupPanels.Length; i++)
                    InvalidatePageLayout(_groupPanels[i]);
                UpdateAllPageLayouts();
                LayoutCredentialRows();
                LayoutLinkRows();
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && _deviceEditor != null
                && _deviceEditor.Grid.IsCurrentCellInEditMode)
            {
                if (!_deviceEditor.CancelCurrentEdit())
                    ShowError(GroupDevices, _deviceEditor.LastCancelDiagnostic,
                        _deviceEditor.Grid);
                else
                    ClearFeedback();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void BuildLayout()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0),
                BackColor = UiTheme.PageBackColor
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62f));

            var body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                BackColor = UiTheme.PageBackColor
            };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 148f));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            var navPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                BackColor = UiTheme.SurfaceColor,
                Padding = new Padding(0, 0, 1, 0)
            };
            navPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Panel)sender;
                using (var pen = new Pen(UiTheme.BorderColor, 1f))
                {
                    e.Graphics.DrawLine(pen, p.Width - 1, 0, p.Width - 1, p.Height);
                }
            };
            string[] navTexts = { "设备", "凭据", "快捷链接", "存储与显示", "配置备份" };
            VectorIconKind[] navIcons =
            {
                VectorIconKind.Camera,
                VectorIconKind.Key,
                VectorIconKind.Link,
                VectorIconKind.Folder,
                VectorIconKind.Zip
            };
            for (int i = 0; i < navTexts.Length; i++)
            {
                int index = i;
                VectorIconKind iconKind = navIcons[i];
                var button = new Button
                {
                    Text = navTexts[i],
                    Dock = DockStyle.None,
                    Width = 147,
                    Height = 42,
                    Location = new Point(0, 12 + i * 42),
                    Font = UiTheme.BodyFont,
                    ForeColor = UiTheme.EffectivePrimaryText,
                    BackColor = UiTheme.IsHighContrast() ? UiTheme.EffectiveCardBack : UiTheme.SurfaceColor,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Padding = new Padding(34, 0, 0, 0),
                    FlatStyle = FlatStyle.Flat,
                    Cursor = Cursors.Hand,
                    TabIndex = i
                };
                button.FlatAppearance.BorderSize = 0;
                button.FlatAppearance.MouseOverBackColor = UiTheme.NavHoverBackColor;
                button.Paint += delegate(object sender, PaintEventArgs pe)
                {
                    var btn = (Button)sender;
                    int iconSize = Math.Max(14, (int)Math.Round(15 * _uiScaleFactor));
                    var rect = new Rectangle((int)Math.Round(12 * _uiScaleFactor), (btn.Height - iconSize) / 2, iconSize, iconSize);
                    Color ic = index == _currentGroup ? UiTheme.EffectiveAccent : UiTheme.EffectiveSecondaryText;
                    VectorIcons.Draw(pe.Graphics, iconKind, rect, ic, 1.5f);
                };
                button.Click += delegate { OnNavClicked(index); };
                _navButtons[i] = button;
                navPanel.Controls.Add(button);
            }
            navPanel.SizeChanged += delegate
            {
                int btnWidth = Math.Max(1, navPanel.ClientSize.Width - Math.Max(1, navPanel.Padding.Right));
                for (int i = 0; i < _navButtons.Length; i++)
                {
                    if (_navButtons[i] != null)
                        _navButtons[i].Width = btnWidth;
                }
            };
            _navAccent = new Panel
            {
                BackColor = UiTheme.AccentColor,
                Width = 3,
                Height = 42,
                Location = new Point(0, 12)
            };
            navPanel.Controls.Add(_navAccent);
            _navAccent.BringToFront();
            body.Controls.Add(navPanel, 0, 0);

            _contentHost = new BufferedPanel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                BackColor = UiTheme.PageBackColor
            };
            body.Controls.Add(_contentHost, 1, 0);

            _presenter = new SettingsPresenter(_groupPanels.Length, delegate(int idx)
            {
                if (idx == GroupStorage && _storagePage == null)
                {
                    PopulateStoragePage(_groupPanels[GroupStorage]);
                    SyncStorageControls();
                    RefreshRootStatus();
                    return true;
                }
                return true;
            });
            _groupPanels[GroupDevices] = BuildDevicesPage();
            _presenter.MarkPageBuilt(GroupDevices);
            _groupPanels[GroupCredentials] = BuildCredentialsPage();
            _presenter.MarkPageBuilt(GroupCredentials);
            _groupPanels[GroupLinks] = BuildLinksPage();
            _presenter.MarkPageBuilt(GroupLinks);
            _groupPanels[GroupStorage] = CreateLazyStorageHost();
            _groupPanels[GroupTransfer] = BuildTransferPage();
            _presenter.MarkPageBuilt(GroupTransfer);
            for (int i = 0; i < _groupPanels.Length; i++)
                _contentHost.Controls.Add(_groupPanels[i]);

            root.Controls.Add(body, 0, 0);

            var bottom = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                Padding = new Padding(14, 10, 14, 10),
                BackColor = UiTheme.CardBackColor
            };
            bottom.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Control)sender;
                using (var pen = new Pen(UiTheme.BorderColor, 1f))
                {
                    e.Graphics.DrawLine(pen, 0, 0, p.Width, 0);
                }
            };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            _feedbackLabel = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = false,
                AutoEllipsis = true,
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.SecondaryTextColor,
                BackColor = UiTheme.CardBackColor,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false
            };
            bottom.Controls.Add(_feedbackLabel, 0, 0);

            var actions = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = UiTheme.CardBackColor,
                Padding = new Padding(0, 2, 0, 0)
            };
            _applyButton = UiTheme.SecondaryButton("应用");
            _applyButton.Width = 84;
            _applyButton.AccessibleName = "应用设置";
            _applyButton.Click += delegate { BeginApplyAsync(false); };
            _saveButton = UiTheme.PrimaryButton("保存并关闭");
            _saveButton.Width = 112;
            _saveButton.AccessibleName = "保存设置并关闭";
            _saveButton.Click += delegate { BeginApplyAsync(true); };
            var cancelButton = UiTheme.SecondaryButton("取消");
            cancelButton.Width = 84;
            cancelButton.Margin = new Padding(0);
            cancelButton.AccessibleName = "取消设置";
            cancelButton.Click += delegate { Close(); };
            actions.Controls.Add(_applyButton);
            actions.Controls.Add(_saveButton);
            actions.Controls.Add(cancelButton);
            bottom.Controls.Add(actions, 1, 0);
            CancelButton = cancelButton;
            AcceptButton = _saveButton;

            root.Controls.Add(bottom, 0, 1);
            Controls.Add(root);
        }

        private Panel NewPage(string titleText, string description)
        {
            var page = new BufferedPanel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                AutoScroll = true,
                AutoScrollMargin = new Size(0, 12),
                BackColor = UiTheme.PageBackColor,
                Visible = false
            };
            var layout = new BufferedTableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                Margin = new Padding(0),
                Padding = new Padding(22, 18, 22, 18),
                BackColor = UiTheme.PageBackColor
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            bool hasDesc = !string.IsNullOrWhiteSpace(description);
            var title = new Label
            {
                Text = titleText,
                Font = UiTheme.TitleFont,
                ForeColor = UiTheme.PrimaryTextColor,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, hasDesc ? 4 : 12)
            };
            layout.Controls.Add(title);
            Label desc = null;
            if (hasDesc)
            {
                desc = new Label
                {
                    Text = description,
                    Font = UiTheme.SmallFont,
                    ForeColor = UiTheme.WeakTextColor,
                    AutoSize = true,
                    MaximumSize = new Size(420, 0),
                    Margin = new Padding(0, 0, 0, 14)
                };
                layout.Controls.Add(desc);
            }
            page.Controls.Add(layout);
            page.Tag = layout;
            var meta = new PageMeta
            {
                Layout = layout,
                Title = title,
                Desc = desc
            };
            _pageMetas[page] = meta;
            page.SizeChanged += delegate
            {
                if (_layoutScaleApplied && page.Visible)
                    UpdatePageLayout(page);
            };
            return page;
        }

        private static TableLayoutPanel PageLayout(Panel page)
        {
            return (TableLayoutPanel)page.Tag;
        }

        private void UpdateAllPageLayouts()
        {
            for (int i = 0; i < _groupPanels.Length; i++)
                UpdatePageLayout(_groupPanels[i], true);
        }

        private void InvalidatePageLayout(Panel page)
        {
            PageMeta meta;
            if (page != null && _pageMetas.TryGetValue(page, out meta))
            {
                meta.LastWidth = -1;
                meta.LastHeight = -1;
            }
        }

        private void UpdatePageLayout(Panel page)
        {
            UpdatePageLayout(page, false);
        }

        private void UpdatePageLayout(Panel page, bool force)
        {
            if (page == null || _updatingPageLayout || !_layoutScaleApplied)
                return;
            PageMeta meta;
            if (!_pageMetas.TryGetValue(page, out meta) || meta.Layout == null)
                return;
            int w = page.ClientSize.Width;
            int h = page.ClientSize.Height;
            if (w <= 0)
                return;
            if (!force && meta.LastWidth == w && meta.LastHeight == h)
                return;

            _updatingPageLayout = true;
            meta.Layout.SuspendLayout();
            try
            {
                int scrollReserve = page.VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth;
                int layoutMaxWidth = Math.Max(L(220), w - scrollReserve);
                if (meta.Layout.MaximumSize.Width != layoutMaxWidth)
                    meta.Layout.MaximumSize = new Size(layoutMaxWidth, 0);

                int contentWidth = Math.Max(L(180), layoutMaxWidth - meta.Layout.Padding.Horizontal);
                SetWrappedWidth(meta.Title, contentWidth);
                if (meta.Desc != null)
                    SetWrappedWidth(meta.Desc, contentWidth);

                if (meta.UpdateContent != null)
                {
                    int headerUsed = meta.Layout.Padding.Vertical
                        + (meta.Title != null ? meta.Title.Height + meta.Title.Margin.Vertical : 0)
                        + (meta.Desc != null ? meta.Desc.Height + meta.Desc.Margin.Vertical : 0);
                    int remainingHeight = Math.Max(L(220), h - headerUsed);
                    meta.UpdateContent(contentWidth, remainingHeight);
                }
                if (page.Visible)
                {
                    meta.LastWidth = w;
                    meta.LastHeight = h;
                }
            }
            finally
            {
                meta.Layout.ResumeLayout(true);
                _updatingPageLayout = false;
            }
            if (page == _groupPanels[GroupCredentials])
                LayoutCredentialRows();
            else if (page == _groupPanels[GroupLinks])
                LayoutLinkRows();
        }

        private void SetWrappedWidth(Control control, int containerInnerWidth)
        {
            if (control == null)
                return;
            int maxWidth = Math.Max(L(80), containerInnerWidth - control.Margin.Horizontal);
            if (control.MaximumSize.Width != maxWidth)
                control.MaximumSize = new Size(maxWidth, 0);
        }

        private sealed class BindingChoiceItem
        {
            public string Id;
            public string DisplayText;
            public override string ToString() { return DisplayText; }
        }

        private Panel BuildDevicesPage()
        {
            Panel page = NewPage("设备", null);
            _deviceEditor = new DeviceEditorControl(_draft)
            {
                Height = 260,
                Dock = DockStyle.Top
            };
            _deviceEditor.DraftChanged += delegate
            {
                MarkDirty();
                ClearFeedback();
                RefreshBindingSelector();
            };
            _deviceEditor.ValidationFailed += delegate(string error)
            {
                ShowError(GroupDevices, error, _deviceEditor.Grid);
            };
            _deviceEditor.Grid.SelectionChanged += delegate { RefreshBindingSelector(); };

            // 设备-网址-凭据关联配置卡（P0-03）
            var bindingTable = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                BackColor = UiTheme.CardBackColor,
                Margin = new Padding(0)
            };
            bindingTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            bindingTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            bindingTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _bindingDeviceLabel = new Label
            {
                Text = "当前设备：未选中",
                Font = UiTheme.SmallBoldFont,
                ForeColor = UiTheme.PrimaryTextColor,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            bindingTable.Controls.Add(_bindingDeviceLabel, 0, 0);
            bindingTable.SetColumnSpan(_bindingDeviceLabel, 3);

            var linkLbl = new Label
            {
                Text = "关联快捷网址",
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.SecondaryTextColor,
                AutoSize = true,
                Margin = new Padding(0, 0, 8, 2)
            };
            var credLbl = new Label
            {
                Text = "关联凭据",
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.SecondaryTextColor,
                AutoSize = true,
                Margin = new Padding(8, 0, 8, 2)
            };
            bindingTable.Controls.Add(linkLbl, 0, 1);
            bindingTable.Controls.Add(credLbl, 1, 1);

            _bindingLinkCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = UiTheme.BodyFont,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 8, 4),
                AccessibleName = "当前设备关联快捷网址"
            };
            _bindingCredCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = UiTheme.BodyFont,
                Dock = DockStyle.Fill,
                Margin = new Padding(8, 0, 8, 4),
                AccessibleName = "当前设备关联凭据"
            };
            _bindingClearButton = UiTheme.SecondaryButton("解绑");
            _bindingClearButton.Width = 68;
            _bindingClearButton.Height = 32;
            _bindingClearButton.Margin = new Padding(8, 0, 0, 4);
            _bindingClearButton.AccessibleName = "解除当前设备关联";
            _bindingClearButton.Click += delegate
            {
                string dev = GetSelectedDeviceName();
                if (string.IsNullOrWhiteSpace(dev)) return;
                _draft.SetBinding(dev, null, null);
                MarkDirty();
                RefreshBindingSelector();
            };
            _bindingLinkCombo.SelectedIndexChanged += delegate { OnBindingSelectionChanged(); };
            _bindingCredCombo.SelectedIndexChanged += delegate { OnBindingSelectionChanged(); };

            bindingTable.Controls.Add(_bindingLinkCombo, 0, 2);
            bindingTable.Controls.Add(_bindingCredCombo, 1, 2);
            bindingTable.Controls.Add(_bindingClearButton, 2, 2);

            _bindingWarningLabel = new Label
            {
                Text = string.Empty,
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.ErrorColor,
                AutoSize = true,
                Visible = false,
                Margin = new Padding(0, 4, 0, 0)
            };
            bindingTable.Controls.Add(_bindingWarningLabel, 0, 3);
            bindingTable.SetColumnSpan(_bindingWarningLabel, 3);

            _bindingCard = UiTheme.CreateSectionCard("设备关联配置（连续巡检焦点区使用）", bindingTable);
            _bindingCard.Margin = new Padding(0, 10, 0, 0);

            PageLayout(page).Controls.Add(_deviceEditor);
            PageLayout(page).Controls.Add(_bindingCard);
            _pageMetas[page].UpdateContent = delegate(int contentWidth, int remainingHeight)
            {
                int bindH = _bindingCard != null ? _bindingCard.Height + L(12) : L(140);
                int targetHeight = Math.Max(L(200), remainingHeight - bindH);
                if (_deviceEditor.Height != targetHeight)
                    _deviceEditor.Height = targetHeight;
            };
            RefreshBindingSelector();
            return page;
        }

        private string GetSelectedDeviceName()
        {
            if (_deviceEditor == null || _deviceEditor.Grid == null || _deviceEditor.Grid.CurrentRow == null)
                return null;
            int idx = _deviceEditor.Grid.CurrentRow.Index;
            if (idx < 0 || idx >= _draft.Devices.Count)
                return null;
            string name = _draft.Devices[idx] != null ? _draft.Devices[idx].Name : null;
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }

        private void OnBindingSelectionChanged()
        {
            if (_updatingBindingUi || _loading) return;
            string dev = GetSelectedDeviceName();
            if (string.IsNullOrWhiteSpace(dev)) return;
            var linkItem = _bindingLinkCombo.SelectedItem as BindingChoiceItem;
            var credItem = _bindingCredCombo.SelectedItem as BindingChoiceItem;
            _draft.SetBinding(dev, linkItem != null ? linkItem.Id : null, credItem != null ? credItem.Id : null);
            MarkDirty();
            RefreshBindingWarnings(dev);
        }

        private void RefreshBindingSelector()
        {
            if (_bindingLinkCombo == null || _bindingCredCombo == null || _bindingDeviceLabel == null)
                return;
            _updatingBindingUi = true;
            try
            {
                for (int i = 0; i < _draft.QuickLinks.Count; i++)
                {
                    if (_draft.QuickLinks[i] != null && string.IsNullOrWhiteSpace(_draft.QuickLinks[i].Id))
                        _draft.QuickLinks[i].Id = "lnk-" + Guid.NewGuid().ToString("N").Substring(0, 12);
                }
                for (int i = 0; i < _draft.Credentials.Count; i++)
                {
                    if (_draft.Credentials[i] != null && string.IsNullOrWhiteSpace(_draft.Credentials[i].Id))
                        _draft.Credentials[i].Id = "crd-" + Guid.NewGuid().ToString("N").Substring(0, 12);
                }

                string dev = GetSelectedDeviceName();
                bool hasDev = !string.IsNullOrWhiteSpace(dev);
                _bindingDeviceLabel.Text = hasDev ? "当前设备：" + dev : "当前设备：请在上方列表选中一台设备";
                _bindingLinkCombo.Enabled = hasDev;
                _bindingCredCombo.Enabled = hasDev;
                _bindingClearButton.Enabled = hasDev;

                _bindingLinkCombo.Items.Clear();
                _bindingLinkCombo.Items.Add(new BindingChoiceItem { Id = null, DisplayText = "（无关联网址）" });
                for (int i = 0; i < _draft.QuickLinks.Count; i++)
                {
                    QuickLinkEntry link = _draft.QuickLinks[i];
                    if (link == null) continue;
                    string text = string.IsNullOrWhiteSpace(link.Title) ? "(未命名链接)" : link.Title.Trim();
                    if (!link.Enabled) text += " [已禁用]";
                    _bindingLinkCombo.Items.Add(new BindingChoiceItem { Id = link.Id, DisplayText = text });
                }

                _bindingCredCombo.Items.Clear();
                _bindingCredCombo.Items.Add(new BindingChoiceItem { Id = null, DisplayText = "（无关联凭据）" });
                for (int i = 0; i < _draft.Credentials.Count; i++)
                {
                    CredentialDraft cred = _draft.Credentials[i];
                    if (cred == null) continue;
                    string text = string.IsNullOrWhiteSpace(cred.Title) ? "(未命名凭据)" : cred.Title.Trim();
                    if (cred.Cleared || cred.OriginalNeedsReset) text += " [需重设]";
                    _bindingCredCombo.Items.Add(new BindingChoiceItem { Id = cred.Id, DisplayText = text });
                }

                _bindingLinkCombo.SelectedIndex = 0;
                _bindingCredCombo.SelectedIndex = 0;
                if (hasDev)
                {
                    DeviceBindingEntry binding = null;
                    for (int i = 0; i < _draft.DeviceBindings.Count; i++)
                    {
                        DeviceBindingEntry b = _draft.DeviceBindings[i];
                        if (b != null && string.Equals(b.DeviceName, dev, StringComparison.OrdinalIgnoreCase))
                        {
                            binding = b;
                            break;
                        }
                    }
                    if (binding != null)
                    {
                        if (!string.IsNullOrEmpty(binding.LinkedQuickLinkId))
                        {
                            for (int i = 1; i < _bindingLinkCombo.Items.Count; i++)
                            {
                                var it = (BindingChoiceItem)_bindingLinkCombo.Items[i];
                                if (string.Equals(it.Id, binding.LinkedQuickLinkId, StringComparison.Ordinal))
                                {
                                    _bindingLinkCombo.SelectedIndex = i;
                                    break;
                                }
                            }
                        }
                        if (!string.IsNullOrEmpty(binding.LinkedCredentialId))
                        {
                            for (int i = 1; i < _bindingCredCombo.Items.Count; i++)
                            {
                                var it = (BindingChoiceItem)_bindingCredCombo.Items[i];
                                if (string.Equals(it.Id, binding.LinkedCredentialId, StringComparison.Ordinal))
                                {
                                    _bindingCredCombo.SelectedIndex = i;
                                    break;
                                }
                            }
                        }
                    }
                }
                RefreshBindingWarnings(dev);
            }
            finally
            {
                _updatingBindingUi = false;
            }
        }

        private void RefreshBindingWarnings(string dev)
        {
            if (_bindingWarningLabel == null) return;
            var warnings = new List<string>();
            if (!string.IsNullOrWhiteSpace(dev))
            {
                for (int i = 0; i < _draft.DeviceBindings.Count; i++)
                {
                    DeviceBindingEntry b = _draft.DeviceBindings[i];
                    if (b == null || !string.Equals(b.DeviceName, dev, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.IsNullOrEmpty(b.LinkedQuickLinkId))
                    {
                        bool found = false;
                        for (int j = 0; j < _draft.QuickLinks.Count; j++)
                        {
                            if (_draft.QuickLinks[j] != null && string.Equals(_draft.QuickLinks[j].Id, b.LinkedQuickLinkId, StringComparison.Ordinal))
                            {
                                found = true;
                                if (!_draft.QuickLinks[j].Enabled)
                                    warnings.Add("所关联快捷网址已禁用。");
                                break;
                            }
                        }
                        if (!found) warnings.Add("失效绑定：关联的快捷网址已被删除，请重新选择或解绑。");
                    }
                    if (!string.IsNullOrEmpty(b.LinkedCredentialId))
                    {
                        bool found = false;
                        for (int j = 0; j < _draft.Credentials.Count; j++)
                        {
                            if (_draft.Credentials[j] != null && string.Equals(_draft.Credentials[j].Id, b.LinkedCredentialId, StringComparison.Ordinal))
                            {
                                found = true;
                                if (_draft.Credentials[j].Cleared || _draft.Credentials[j].OriginalNeedsReset)
                                    warnings.Add("所关联凭据需重设密文。");
                                break;
                            }
                        }
                        if (!found) warnings.Add("失效绑定：关联的凭据已被删除，请重新选择或解绑。");
                    }
                }
            }
            if (warnings.Count > 0)
            {
                _bindingWarningLabel.Text = string.Join(" ", warnings.ToArray());
                _bindingWarningLabel.Visible = true;
            }
            else
            {
                _bindingWarningLabel.Text = string.Empty;
                _bindingWarningLabel.Visible = false;
            }
        }

        private Panel BuildCredentialsPage()
        {
            Panel page = NewPage("凭据", null);
            var layout = PageLayout(page);

            var top = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 8)
            };
            _addCredentialButton = UiTheme.PrimaryButton("添加凭据");
            _addCredentialButton.Width = 100;
            _addCredentialButton.Click += delegate { AddCredential(); };
            _credentialCountLabel = new Label
            {
                AutoSize = true,
                Font = UiTheme.BodyFont,
                ForeColor = UiTheme.SecondaryTextColor,
                Padding = new Padding(4, 9, 0, 0)
            };
            top.Controls.Add(_addCredentialButton);
            top.Controls.Add(_credentialCountLabel);
            layout.Controls.Add(top);

            _credentialHeader = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 30,
                ColumnCount = 9,
                RowCount = 1,
                Padding = new Padding(8, 0, 8, 0),
                Margin = new Padding(0, 0, 0, 4),
                BackColor = UiTheme.SurfaceColor
            };
            _credentialHeader.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            _credentialHeader.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Control)sender;
                if (p.Width <= 1 || p.Height <= 1) return;
                using (var pen = new Pen(UiTheme.BorderColor, 1f))
                {
                    e.Graphics.DrawLine(pen, 0, p.Height - 1, p.Width, p.Height - 1);
                }
            };
            string[] headers = { "名称", "内容", "快捷键", "状态", "清除", "撤销", "删除", "上移", "下移" };
            int[] widths = { 104, 100, 104, 72, 44, 44, 44, 30, 30 };
            for (int i = 0; i < 9; i++)
            {
                if (i == 3) _credentialHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                else _credentialHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, widths[i]));
                _credentialHeader.Controls.Add(new Label
                {
                    Text = headers[i],
                    Font = UiTheme.SmallBoldFont,
                    ForeColor = UiTheme.SecondaryTextColor,
                    BackColor = UiTheme.SurfaceColor,
                    Dock = DockStyle.Fill,
                    TextAlign = i >= 4 ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft
                }, i, 0);
            }
            layout.Controls.Add(_credentialHeader);

            _credentialRowsPanel = new BufferedPanel
            {
                Height = 340,
                Dock = DockStyle.Top,
                AutoScroll = true,
                BackColor = UiTheme.PageBackColor
            };
            _credentialRowsPanel.Resize += delegate
            {
                if (!_loading && _layoutScaleApplied)
                    LayoutCredentialRows();
            };
            _credentialRowsPanel.ClientSizeChanged += delegate
            {
                if (!_loading && _layoutScaleApplied)
                    LayoutCredentialRows();
            };
            layout.Controls.Add(_credentialRowsPanel);
            _pageMetas[page].UpdateContent = delegate(int contentWidth, int remainingHeight)
            {
                top.MaximumSize = new Size(contentWidth, 0);
                int used = top.Height + top.Margin.Vertical + _credentialHeader.Height + _credentialHeader.Margin.Vertical;
                int targetHeight = Math.Max(L(220), Math.Min(L(400), remainingHeight - used));
                if (_credentialRowsPanel.Height != targetHeight)
                    _credentialRowsPanel.Height = targetHeight;
                LayoutCredentialRows();
            };
            return page;
        }

        private Panel BuildLinksPage()
        {
            Panel page = NewPage("快捷链接", null);
            var layout = PageLayout(page);

            var top = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 8)
            };
            _addLinkButton = UiTheme.PrimaryButton("添加链接");
            _addLinkButton.Width = 100;
            _addLinkButton.AccessibleName = "添加快捷链接";
            _addLinkButton.Click += delegate { AddLink(); };
            _linkCountLabel = new Label
            {
                AutoSize = true,
                Font = UiTheme.BodyFont,
                ForeColor = UiTheme.SecondaryTextColor,
                Padding = new Padding(4, 9, 0, 0)
            };
            top.Controls.Add(_addLinkButton);
            top.Controls.Add(_linkCountLabel);
            layout.Controls.Add(top);

            _linkHeader = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 30,
                ColumnCount = 6,
                RowCount = 1,
                Padding = new Padding(8, 0, 8, 0),
                Margin = new Padding(0, 0, 0, 4),
                BackColor = UiTheme.SurfaceColor
            };
            _linkHeader.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            _linkHeader.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Control)sender;
                if (p.Width <= 1 || p.Height <= 1) return;
                using (var pen = new Pen(UiTheme.BorderColor, 1f))
                {
                    e.Graphics.DrawLine(pen, 0, p.Height - 1, p.Width, p.Height - 1);
                }
            };
            string[] headers = { "启用", "名称", "网址", "上移", "下移", "删除" };
            int[] widths = { 46, 136, 180, 34, 34, 54 };
            for (int i = 0; i < 6; i++)
            {
                if (i == 2) _linkHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
                else _linkHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, widths[i]));
                _linkHeader.Controls.Add(new Label
                {
                    Text = headers[i],
                    Font = UiTheme.SmallBoldFont,
                    ForeColor = UiTheme.SecondaryTextColor,
                    BackColor = UiTheme.SurfaceColor,
                    Dock = DockStyle.Fill,
                    TextAlign = (i == 0 || i >= 3) ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft
                }, i, 0);
            }
            layout.Controls.Add(_linkHeader);

            _linkRowsPanel = new BufferedPanel
            {
                Height = 340,
                Dock = DockStyle.Top,
                AutoScroll = true,
                BackColor = UiTheme.PageBackColor
            };
            _linkRowsPanel.Resize += delegate
            {
                if (!_loading && _layoutScaleApplied)
                    LayoutLinkRows();
            };
            _linkRowsPanel.ClientSizeChanged += delegate
            {
                if (!_loading && _layoutScaleApplied)
                    LayoutLinkRows();
            };
            _linkEmptyLabel = new Label
            {
                Text = "暂无快捷链接，点击「添加链接」新增。",
                AutoSize = true,
                Font = UiTheme.BodyFont,
                ForeColor = UiTheme.WeakTextColor,
                Padding = new Padding(8, 12, 8, 12),
                Location = new Point(0, 4),
                Visible = false
            };
            layout.Controls.Add(_linkRowsPanel);
            _pageMetas[page].UpdateContent = delegate(int contentWidth, int remainingHeight)
            {
                top.MaximumSize = new Size(contentWidth, 0);
                int used = top.Height + top.Margin.Vertical + _linkHeader.Height + _linkHeader.Margin.Vertical;
                int targetHeight = Math.Max(L(220), Math.Min(L(400), remainingHeight - used));
                if (_linkRowsPanel.Height != targetHeight)
                    _linkRowsPanel.Height = targetHeight;
                if (_linkEmptyLabel != null)
                    _linkEmptyLabel.MaximumSize = new Size(Math.Max(L(180), contentWidth - L(16)), 0);
                LayoutLinkRows();
            };
            return page;
        }

        private Panel CreateLazyStorageHost()
        {
            var host = new BufferedPanel
            {
                Dock = DockStyle.Fill,
                Visible = false,
                BackColor = UiTheme.PageBackColor,
                AccessibleName = "存储与显示"
            };
            _pageMetas[host] = new PageMeta();
            return host;
        }

        private void EnsureStoragePageBuilt()
        {
            if (_presenter != null)
                _presenter.EnsurePageBuilt(GroupStorage);
            else if (_storagePage == null)
                PopulateStoragePage(_groupPanels[GroupStorage]);
        }

        private void PopulateStoragePage(Panel host)
        {
            if (_storagePage != null || host == null)
                return;
            var metrics = WindowMetrics.FromScale(_uiScaleFactor);
            var page = new StoragePage(metrics, _feedbackToolTip);
            page.ChangeRootRequested += ChangeRootPath;
            page.ChangeUsbRootRequested += ChangeUsbRootPath;
            page.ClearUsbRootRequested += ClearUsbRootPath;
            page.FolderPatternEdited += delegate(string text)
            {
                if (_loading) return;
                _draft.FolderPattern = text;
                MarkDirty();
                ClearFeedback();
            };
            page.AutoClearChanged += delegate(bool value)
            {
                if (_loading) return;
                _draft.AutoClearClipboard = value;
                MarkDirty();
            };
            page.PrivacyModeChanged += delegate(bool value)
            {
                if (_loading) return;
                _draft.PrivacyMode = value;
                MarkDirty();
            };
            page.ReduceMotionChanged += delegate(bool value)
            {
                if (_loading) return;
                _draft.ReduceMotion = value;
                _animations.ReduceMotion = VectorIcons.ShouldReduceMotion(value);
                MarkDirty();
            };
            page.UiScaleIndexChanged += delegate(int index)
            {
                if (_loading) return;
                _draft.UiScalePercent = UiScale.PercentForIndex(index);
                MarkDirty();
            };
            page.PlanModeChanged += delegate(bool value)
            {
                if (_loading) return;
                _draft.PlanModeEnabled = value;
                MarkDirty();
            };
            page.HideVisitedChanged += delegate(bool value)
            {
                if (_loading) return;
                _draft.HideVisitedDevices = value;
                MarkDirty();
            };
            page.CaptureModeChanged += delegate(CaptureMode mode)
            {
                if (_loading) return;
                SetCaptureMode(mode);
            };

            _storagePage = page;
            _rootPathTextBox = page.RootPathTextBox;
            _rootStatusLabel = page.RootStatusLabel;
            _usbRootPathTextBox = page.UsbRootPathTextBox;
            _folderPatternTextBox = page.FolderPatternTextBox;
            _folderPreviewTextBox = page.FolderPreviewTextBox;
            _autoClearCheckBox = page.AutoClearCheckBox;
            _uiScaleComboBox = page.UiScaleComboBox;
            _planModeCheckBox = page.PlanModeCheckBox;
            _hideVisitedTrueRadio = page.HideVisitedTrueRadio;
            _hideVisitedFalseRadio = page.HideVisitedFalseRadio;
            _modeAutoRadio = page.ModeAutoRadio;
            _modePrintWindowRadio = page.ModePrintWindowRadio;
            _modeBitBltRadio = page.ModeBitBltRadio;

            host.SuspendLayout();
            try
            {
                host.Controls.Add(page);
            }
            finally
            {
                host.ResumeLayout(true);
            }
            page.PerformFlatLayout(true);
        }

        private Panel BuildStoragePage()
        {
            Panel host = CreateLazyStorageHost();
            PopulateStoragePage(host);
            return host;
        }

        private Panel BuildTransferPage()
        {
            Panel page = NewPage("配置备份", null);
            var layout = PageLayout(page);

            FlowLayoutPanel transferStack;
            Panel transferCard = UiTheme.CreateSectionCard("导入与导出", out transferStack);

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = UiTheme.CardBackColor,
                Margin = new Padding(0, 0, 0, 4)
            };
            var importButton = UiTheme.PrimaryButton("导入配置…");
            importButton.Width = 114;
            importButton.AccessibleName = "导入外部配置";
            importButton.Click += delegate { ImportConfig(); };
            var exportButton = UiTheme.SecondaryButton("导出普通配置…");
            exportButton.Width = 132;
            exportButton.AccessibleName = "导出不包含凭据的普通配置";
            exportButton.Click += delegate { ExportConfig(false); };
            var backupButton = UiTheme.SecondaryButton("导出完整备份…");
            backupButton.Width = 132;
            backupButton.AccessibleName = "导出包含凭据密文的完整备份";
            backupButton.Click += delegate { ExportConfig(true); };
            buttons.Controls.Add(importButton);
            buttons.Controls.Add(exportButton);
            buttons.Controls.Add(backupButton);
            transferStack.Controls.Add(buttons);

            _exportSourceLabel = new Label
            {
                Text = string.Empty,
                AutoSize = true,
                MaximumSize = new Size(380, 0),
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.SecondaryTextColor,
                BackColor = UiTheme.CardBackColor,
                Margin = new Padding(0, 6, 0, 0),
                Visible = false
            };
            transferStack.Controls.Add(_exportSourceLabel);

            _importDetailLabel = new Label
            {
                Text = string.Empty,
                AutoSize = true,
                MaximumSize = new Size(380, 0),
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.SecondaryTextColor,
                BackColor = UiTheme.CardBackColor,
                Margin = new Padding(0, 4, 0, 0),
                Visible = false
            };
            transferStack.Controls.Add(_importDetailLabel);
            layout.Controls.Add(transferCard);

            var aboutCard = new Panel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Top,
                BackColor = UiTheme.CardBackColor,
                Padding = new Padding(17, 12, 14, 12),
                Margin = new Padding(0, 0, 0, 12)
            };
            aboutCard.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Panel)sender;
                if (p.Width <= 2 || p.Height <= 2) return;
                using (var pen = new Pen(UiTheme.BorderColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
                int barW = Math.Max(3, p.Padding.Left / 5);
                using (var brush = new SolidBrush(UiTheme.AccentColor))
                {
                    e.Graphics.FillRectangle(brush, 0, 0, barW, p.Height);
                }
            };
            var aboutFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                Margin = new Padding(0),
                BackColor = UiTheme.CardBackColor
            };
            var aboutTitle = new Label
            {
                Text = "关于巡检助手",
                Font = UiTheme.BodyBoldFont,
                ForeColor = UiTheme.PrimaryTextColor,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            var aboutVersion = new Label
            {
                Text = "巡检助手 v2.0.0",
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.SecondaryTextColor,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            _aboutConfigPathLabel = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(380, 0),
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.SecondaryTextColor,
                Margin = new Padding(0, 0, 0, 3)
            };
            _aboutRootPathLabel = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(380, 0),
                Font = UiTheme.SmallFont,
                ForeColor = UiTheme.SecondaryTextColor,
                Margin = new Padding(0, 0, 0, 6)
            };
            var repo = new LinkLabel
            {
                Text = "https://github.com/weizehan1/inspection-widget",
                Font = UiTheme.SmallFont,
                LinkColor = UiTheme.AccentColor,
                ActiveLinkColor = UiTheme.AccentHoverColor,
                VisitedLinkColor = UiTheme.AccentColor,
                Margin = new Padding(0),
                AutoSize = true
            };
            repo.LinkClicked += delegate
            {
                try { Process.Start("https://github.com/weizehan1/inspection-widget"); }
                catch { }
            };
            _configPathLabel = _aboutConfigPathLabel;
            aboutFlow.Controls.Add(aboutTitle);
            aboutFlow.Controls.Add(aboutVersion);
            aboutFlow.Controls.Add(_aboutConfigPathLabel);
            aboutFlow.Controls.Add(_aboutRootPathLabel);
            aboutFlow.Controls.Add(repo);
            aboutCard.Controls.Add(aboutFlow);
            layout.Controls.Add(aboutCard);

            _pageMetas[page].UpdateContent = delegate(int contentWidth, int remainingHeight)
            {
                SetWrappedWidth(transferCard, contentWidth);
                int transferInner = Math.Max(L(160), contentWidth - transferCard.Padding.Horizontal);
                SetWrappedWidth(transferStack, transferInner);
                SetWrappedWidth(buttons, transferInner);
                SetWrappedWidth(_exportSourceLabel, transferInner);
                SetWrappedWidth(_importDetailLabel, transferInner);

                SetWrappedWidth(aboutCard, contentWidth);
                int aboutInner = Math.Max(L(160), contentWidth - aboutCard.Padding.Horizontal);
                SetWrappedWidth(aboutFlow, aboutInner);
                SetWrappedWidth(_aboutConfigPathLabel, aboutInner);
                SetWrappedWidth(_aboutRootPathLabel, aboutInner);
            };
            return page;
        }

        private static void AddSettingRow(TableLayoutPanel table, string label, Control control)
        {
            int row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var caption = new Label
            {
                Text = label,
                Font = UiTheme.BodyFont,
                ForeColor = UiTheme.SecondaryTextColor,
                AutoSize = true,
                Padding = new Padding(0, 8, 0, 8)
            };
            control.Margin = new Padding(0, 6, 0, 6);
            table.Controls.Add(caption, 0, row);
            table.Controls.Add(control, 1, row);
        }

        private static void AddSettingFullRow(TableLayoutPanel table, Control control)
        {
            int row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            control.Margin = new Padding(0, 4, 0, 8);
            table.Controls.Add(control, 0, row);
            table.SetColumnSpan(control, 2);
        }

        private void OnNavClicked(int index)
        {
            if (index == _currentGroup)
                return;
            // 仅在离开设备页且存在未提交编辑或版本号变化时才触发提交
            if (_currentGroup == GroupDevices && _deviceEditor != null && _deviceEditor.NeedsCommit)
            {
                if (!CommitDeviceOperation())
                    return;
            }
            SetGroup(index);
        }

        private void SetGroup(int index)
        {
            int prev = _currentGroup;
            if (index == GroupStorage)
                EnsureStoragePageBuilt();
            if (_presenter != null && prev >= 0 && prev < _groupPanels.Length && _groupPanels[prev] != null)
            {
                var prevScroll = prev == GroupStorage ? (ScrollableControl)_storagePage : _groupPanels[prev];
                if (prevScroll != null)
                    _presenter.SaveScrollY(prev, -prevScroll.AutoScrollPosition.Y);
            }

            _currentGroup = index;
            if (prev >= 0 && prev < _groupPanels.Length && prev != index)
            {
                if (_groupPanels[prev].Visible)
                    _groupPanels[prev].Visible = false;
                _navButtons[prev].Font = UiTheme.BodyFont;
                _navButtons[prev].ForeColor = UiTheme.EffectivePrimaryText;
                _navButtons[prev].BackColor = UiTheme.IsHighContrast() ? UiTheme.EffectiveCardBack : UiTheme.SurfaceColor;
                _navButtons[prev].Invalidate();
            }
            if (!_groupPanels[index].Visible)
                _groupPanels[index].Visible = true;
            _navButtons[index].Font = UiTheme.BodyBoldFont;
            _navButtons[index].ForeColor = UiTheme.EffectiveAccent;
            _navButtons[index].BackColor = UiTheme.IsHighContrast() ? UiTheme.EffectivePageBack : UiTheme.SelectedNavBackColor;
            _navButtons[index].Invalidate();

            int targetTop = _navButtons[index].Top;
            int startTop = _navAccent.Top;
            _animations.ReduceMotion = VectorIcons.ShouldReduceMotion(_draft != null && _draft.ReduceMotion);
            _animations.Animate(
                "nav-accent",
                startTop,
                targetTop,
                AnimationScheduler.NavSlideMs,
                delegate(double y)
                {
                    if (_navAccent != null && !_navAccent.IsDisposed)
                        _navAccent.Location = new Point(0, (int)Math.Round(y));
                });
            _navAccent.BringToFront();
            if (index == GroupDevices)
                RefreshBindingSelector();
            if (index == GroupTransfer)
                RefreshAboutLabels();
            if (index == GroupStorage && _storagePage != null)
            {
                _storagePage.PerformFlatLayout(false);
                int sy = _presenter != null ? _presenter.GetScrollY(GroupStorage) : 0;
                if (sy > 0)
                    _storagePage.AutoScrollPosition = new Point(0, sy);
            }
            else
            {
                UpdatePageLayout(_groupPanels[index]);
            }
        }

        private bool CommitDeviceOperation()
        {
            string error;
            if (_deviceEditor != null && !_deviceEditor.CommitEdit(out error))
            {
                ShowError(GroupDevices, error, _deviceEditor.Grid);
                return false;
            }
            return true;
        }

        private void SyncAllControls()
        {
            _loading = true;
            try
            {
                if (_deviceEditor != null)
                    _deviceEditor.Refresh();
                RebuildCredentialRows();
                RebuildLinkRows();
                RefreshBindingSelector();
                SyncStorageControls();
                RefreshAboutLabels();
                RefreshRootStatus();
                RefreshFolderPreview();
            }
            finally
            {
                _loading = false;
            }
        }

        private void SyncStorageControls()
        {
            if (_storagePage == null) return;
            bool visible;
            string statusText;
            Color statusColor;
            ComputeRootStatus(out visible, out statusText, out statusColor);
            _rootStatusVisible = visible;
            _storagePage.SyncFromDraft(_draft, visible, statusText, statusColor);
        }

        private void ComputeRootStatus(out bool visible, out string text, out Color color)
        {
            if (string.IsNullOrEmpty(_draft.RootPath))
            {
                text = "尚未设置保存目录";
                color = UiTheme.ErrorColor;
                visible = true;
            }
            else if (!string.Equals(_draft.RootPath, _savedConfig.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                text = "已更改，应用后生效";
                color = UiTheme.SecondaryTextColor;
                visible = true;
            }
            else
            {
                text = string.Empty;
                color = UiTheme.WeakTextColor;
                visible = false;
            }
        }

        private void RefreshRootStatus()
        {
            if (_storagePage == null)
                return;
            bool visible;
            string text;
            Color color;
            ComputeRootStatus(out visible, out text, out color);
            _rootStatusVisible = visible;
            _storagePage.SetRootStatus(visible, text, color);
            if (_feedbackToolTip != null && _rootPathTextBox != null)
                _feedbackToolTip.SetToolTip(_rootPathTextBox, _rootPathTextBox.Text);
        }

        private void RefreshFolderPreview()
        {
            if (_storagePage == null)
                return;
            string pattern = _folderPatternTextBox == null ? _draft.FolderPattern : _folderPatternTextBox.Text;
            _storagePage.SchedulePreviewRefresh(_draft.RootPath, pattern);
        }

        private void ChangeRootPath()
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择截图保存根目录";
                dialog.ShowNewFolderButton = true;
                if (!string.IsNullOrEmpty(_draft.RootPath))
                    dialog.SelectedPath = _draft.RootPath;
                if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dialog.SelectedPath))
                {
                    if (!string.Equals(_draft.RootPath, dialog.SelectedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _draft.RootPath = dialog.SelectedPath;
                        _rootPathTextBox.Text = dialog.SelectedPath;
                        MarkDirty();
                        RefreshRootStatus();
                        RefreshFolderPreview();
                        UpdatePageLayout(_groupPanels[_currentGroup], true);
                    }
                    ClearFeedback();
                }
            }
        }

        private void ChangeUsbRootPath()
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择 U盘巡检根目录";
                dialog.ShowNewFolderButton = false;
                if (!string.IsNullOrEmpty(_draft.UsbSyncRootPath))
                    dialog.SelectedPath = _draft.UsbSyncRootPath;
                if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dialog.SelectedPath))
                {
                    if (!string.Equals(_draft.UsbSyncRootPath, dialog.SelectedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _draft.UsbSyncRootPath = dialog.SelectedPath;
                        if (_usbRootPathTextBox != null)
                        {
                            _usbRootPathTextBox.Text = dialog.SelectedPath;
                            if (_feedbackToolTip != null)
                                _feedbackToolTip.SetToolTip(_usbRootPathTextBox, dialog.SelectedPath);
                        }
                        MarkDirty();
                    }
                    ClearFeedback();
                }
            }
        }

        private void ClearUsbRootPath()
        {
            if (string.IsNullOrEmpty(_draft.UsbSyncRootPath))
                return;
            _draft.UsbSyncRootPath = null;
            if (_usbRootPathTextBox != null)
            {
                _usbRootPathTextBox.Text = string.Empty;
                if (_feedbackToolTip != null)
                    _feedbackToolTip.SetToolTip(_usbRootPathTextBox, string.Empty);
            }
            MarkDirty();
            ClearFeedback();
        }

        private void SetCaptureMode(CaptureMode mode)
        {
            _draft.CaptureMode = mode;
            MarkDirty();
        }

        private void RebuildCredentialRows()
        {
            foreach (CredentialRow row in _credentialRows)
                DisposeCredentialRow(row);
            _credentialRows.Clear();
            if (_credentialRowsPanel != null)
                _credentialRowsPanel.Controls.Clear();

            for (int i = 0; i < _draft.Credentials.Count; i++)
            {
                CredentialRow row = CreateCredentialRow(_draft.Credentials[i]);
                _credentialRows.Add(row);
                _credentialRowsPanel.Controls.Add(row.Panel);
            }
            LayoutCredentialRows();
            UpdateCredentialAddState();
            InvalidatePageLayout(_groupPanels[GroupCredentials]);
        }

        private CredentialRow CreateCredentialRow(CredentialDraft draft)
        {
            var row = new CredentialRow { Draft = draft };
            row.Panel = new TableLayoutPanel
            {
                Height = 48,
                ColumnCount = 9,
                RowCount = 1,
                Margin = new Padding(0, 0, 0, 6),
                Padding = new Padding(8, 4, 8, 4),
                BackColor = UiTheme.CardBackColor
            };
            row.Panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            row.Panel.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Control)sender;
                if (p.Width <= 1 || p.Height <= 1) return;
                using (var pen = new Pen(UiTheme.BorderSoftColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            int[] widths = { 104, 100, 104, 72, 44, 44, 44, 30, 30 };
            for (int i = 0; i < 9; i++)
            {
                row.Panel.ColumnStyles.Add(i == 3
                    ? new ColumnStyle(SizeType.Percent, 100f)
                    : new ColumnStyle(SizeType.Absolute, widths[i]));
            }

            row.NameBox = new TextBox
            {
                Text = draft.Title ?? string.Empty,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 0, 6, 0),
                Font = UiTheme.BodyFont,
                AccessibleName = "凭据名称"
            };
            NativeMethods.SetCueBanner(row.NameBox, "例如：运维账号");
            row.NameBox.TextChanged += delegate
            {
                draft.Title = row.NameBox.Text;
                if (!_loading) MarkDirty();
                RefreshRowStatus(row);
            };
            row.SecretBox = new TextBox
            {
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 0, 6, 0),
                Font = UiTheme.BodyFont,
                PasswordChar = '●',
                Enabled = !draft.Cleared,
                AccessibleName = "凭据新内容"
            };
            NativeMethods.SetCueBanner(row.SecretBox, draft.IsNew ? "输入密码" : "留空不改");
            row.SecretBox.TextChanged += delegate
            {
                if (!_loading) MarkDirty();
                RefreshRowStatus(row);
            };
            row.HotkeyBox = new HotkeyTextBox
            {
                Text = draft.Hotkey ?? string.Empty,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 0, 6, 0),
                Font = UiTheme.SmallFont,
                AccessibleName = "凭据快捷键"
            };
            NativeMethods.SetCueBanner(row.HotkeyBox, "按键绑定");
            row.HotkeyBox.HotkeyCaptured += delegate(string hk)
            {
                draft.Hotkey = string.IsNullOrEmpty(hk) ? null : hk;
                if (!_loading) MarkDirty();
                ClearFeedback();
            };
            row.HotkeyBox.HotkeyRejected += delegate(string err)
            {
                ShowError(GroupCredentials, err, row.HotkeyBox);
            };
            row.StatusLabel = new Label
            {
                Dock = DockStyle.Fill,
                Font = UiTheme.SmallFont,
                AutoSize = false,
                AutoEllipsis = true,
                Padding = new Padding(0, 0, 4, 0),
                TextAlign = ContentAlignment.MiddleLeft
            };
            row.ClearButton = UiTheme.SecondaryButton("清除");
            row.ClearButton.Width = 40;
            row.ClearButton.Height = 30;
            row.ClearButton.Anchor = AnchorStyles.None;
            row.ClearButton.AccessibleName = "清除当前凭据内容";
            row.ClearButton.Margin = new Padding(2, 0, 2, 0);
            row.ClearButton.Click += delegate { ClearCredential(row); };
            row.UndoButton = UiTheme.SecondaryButton("撤销");
            row.UndoButton.Width = 40;
            row.UndoButton.Height = 30;
            row.UndoButton.Anchor = AnchorStyles.None;
            row.UndoButton.AccessibleName = "撤销清除凭据内容";
            row.UndoButton.Margin = new Padding(2, 0, 2, 0);
            row.UndoButton.Click += delegate { UndoClearCredential(row); };
            row.DeleteButton = UiTheme.SecondaryButton("删除");
            row.DeleteButton.Width = 40;
            row.DeleteButton.Height = 30;
            row.DeleteButton.ForeColor = UiTheme.ErrorColor;
            row.DeleteButton.Anchor = AnchorStyles.None;
            row.DeleteButton.AccessibleName = "删除当前凭据";
            row.DeleteButton.Margin = new Padding(2, 0, 2, 0);
            row.DeleteButton.Click += delegate { DeleteCredential(row); };
            row.UpButton = UiTheme.SecondaryButton("↑");
            row.UpButton.Width = 26;
            row.UpButton.Height = 30;
            row.UpButton.Anchor = AnchorStyles.None;
            row.UpButton.Margin = new Padding(2, 0, 2, 0);
            row.UpButton.TabStop = true;
            row.UpButton.AccessibleName = "凭据上移";
            row.UpButton.Click += delegate { MoveCredential(row, -1); };
            row.DownButton = UiTheme.SecondaryButton("↓");
            row.DownButton.Width = 26;
            row.DownButton.Height = 30;
            row.DownButton.Anchor = AnchorStyles.None;
            row.DownButton.Margin = new Padding(2, 0, 0, 0);
            row.DownButton.TabStop = true;
            row.DownButton.AccessibleName = "凭据下移";
            row.DownButton.Click += delegate { MoveCredential(row, 1); };

            row.Panel.Controls.Add(row.NameBox, 0, 0);
            row.Panel.Controls.Add(row.SecretBox, 1, 0);
            row.Panel.Controls.Add(row.HotkeyBox, 2, 0);
            row.Panel.Controls.Add(row.StatusLabel, 3, 0);
            row.Panel.Controls.Add(row.ClearButton, 4, 0);
            row.Panel.Controls.Add(row.UndoButton, 5, 0);
            row.Panel.Controls.Add(row.DeleteButton, 6, 0);
            row.Panel.Controls.Add(row.UpButton, 7, 0);
            row.Panel.Controls.Add(row.DownButton, 8, 0);
            if (_feedbackToolTip != null)
                _feedbackToolTip.SetToolTip(row.HotkeyBox, "按下组合键绑定，Backspace 清除");
            if (_layoutScaleApplied)
                UiTheme.ScaleLayout(row.Panel, _uiScaleFactor);
            RefreshRowStatus(row);
            return row;
        }

        private static void PrepareAutoScrollPanel(
            Panel panel,
            int totalHeight,
            int minimumWidth,
            out int rowWidth,
            out int offsetX,
            out int offsetY)
        {
            if (panel == null)
            {
                rowWidth = minimumWidth;
                offsetX = 0;
                offsetY = 0;
                return;
            }
            int desiredScrollY = Math.Max(0, -panel.AutoScrollPosition.Y);
            panel.AutoScrollMinSize = new Size(0, Math.Max(0, totalHeight));
            int maxScrollY = Math.Max(0, totalHeight - panel.ClientSize.Height);
            int clampedScrollY = Math.Max(0, Math.Min(desiredScrollY, maxScrollY));
            if (-panel.AutoScrollPosition.Y != clampedScrollY || panel.AutoScrollPosition.X != 0)
                panel.AutoScrollPosition = new Point(0, clampedScrollY);
            rowWidth = Math.Max(minimumWidth, panel.ClientSize.Width);
            offsetX = panel.AutoScrollPosition.X;
            offsetY = panel.AutoScrollPosition.Y;
        }

        private void LayoutCredentialRows()
        {
            if (_layingOutCredentialRows)
                return;
            _layingOutCredentialRows = true;
            int step = L(56);
            int totalHeight = _credentialRows.Count * step;
            int minimumWidth = L(560);
            int width;
            int offsetX;
            int offsetY;
            try
            {
                PrepareAutoScrollPanel(_credentialRowsPanel, totalHeight, minimumWidth, out width, out offsetX, out offsetY);
                if (_credentialRowsPanel != null) _credentialRowsPanel.SuspendLayout();
                try
                {
                    if (_credentialRowsPanel != null)
                    {
                        int rightGap = L(2);
                        width = Math.Max(minimumWidth, _credentialRowsPanel.ClientSize.Width - rightGap);
                        if (_credentialHeader != null)
                        {
                            int scrollPad = _credentialRowsPanel.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
                            _credentialHeader.Padding = new Padding(L(8), 0, L(8) + rightGap + scrollPad, 0);
                        }
                    }
                    for (int i = 0; i < _credentialRows.Count; i++)
                    {
                        CredentialRow row = _credentialRows[i];
                        row.Panel.Width = width;
                        row.Panel.Location = new Point(offsetX, i * step + offsetY);
                        row.UpButton.Enabled = i > 0;
                        row.DownButton.Enabled = i < _credentialRows.Count - 1;
                        row.ClearButton.Enabled = !row.Draft.IsNew && !row.Draft.Cleared;
                        row.UndoButton.Enabled = row.Draft.Cleared;
                    }
                }
                finally
                {
                    if (_credentialRowsPanel != null) _credentialRowsPanel.ResumeLayout(true);
                }
            }
            finally
            {
                _layingOutCredentialRows = false;
            }
        }

        private void RebuildLinkRows()
        {
            if (_linkRowsPanel == null)
                return;
            foreach (LinkRow row in _linkRows)
            {
                if (row.Panel != null) row.Panel.Dispose();
            }
            _linkRows.Clear();
            _linkRowsPanel.Controls.Clear();
            if (_linkEmptyLabel != null)
                _linkRowsPanel.Controls.Add(_linkEmptyLabel);

            for (int i = 0; i < _draft.QuickLinks.Count; i++)
            {
                LinkRow row = CreateLinkRow(_draft.QuickLinks[i]);
                _linkRows.Add(row);
                _linkRowsPanel.Controls.Add(row.Panel);
            }
            LayoutLinkRows();
            UpdateLinkAddState();
            InvalidatePageLayout(_groupPanels[GroupLinks]);
        }

        private LinkRow CreateLinkRow(QuickLinkEntry entry)
        {
            var row = new LinkRow { Draft = entry };
            row.Panel = new TableLayoutPanel
            {
                Height = 48,
                ColumnCount = 6,
                RowCount = 1,
                Margin = new Padding(0, 0, 0, 6),
                Padding = new Padding(8, 4, 8, 4),
                BackColor = UiTheme.CardBackColor
            };
            row.Panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            row.Panel.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Control)sender;
                if (p.Width <= 1 || p.Height <= 1) return;
                using (var pen = new Pen(UiTheme.BorderSoftColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            int[] widths = { 46, 136, 180, 34, 34, 54 };
            for (int i = 0; i < 6; i++)
            {
                row.Panel.ColumnStyles.Add(i == 2
                    ? new ColumnStyle(SizeType.Percent, 100f)
                    : new ColumnStyle(SizeType.Absolute, widths[i]));
            }

            row.EnabledBox = new CheckBox
            {
                Checked = entry.Enabled,
                Dock = DockStyle.Fill,
                CheckAlign = ContentAlignment.MiddleCenter,
                AccessibleName = "启用快捷链接"
            };
            row.TitleBox = new TextBox
            {
                Text = entry.Title ?? string.Empty,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 0, 6, 0),
                Font = UiTheme.BodyFont,
                ForeColor = entry.Enabled ? UiTheme.PrimaryTextColor : UiTheme.SecondaryTextColor,
                AccessibleName = "快捷链接名称"
            };
            NativeMethods.SetCueBanner(row.TitleBox, "例如：监控大盘");
            row.TitleBox.TextChanged += delegate
            {
                entry.Title = row.TitleBox.Text;
                if (!_loading) MarkDirty();
            };

            row.UrlBox = new TextBox
            {
                Text = entry.Url ?? string.Empty,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 0, 6, 0),
                Font = UiTheme.BodyFont,
                ForeColor = entry.Enabled ? UiTheme.PrimaryTextColor : UiTheme.SecondaryTextColor,
                AccessibleName = "快捷链接网址"
            };
            NativeMethods.SetCueBanner(row.UrlBox, "https://...");
            row.UrlBox.TextChanged += delegate
            {
                entry.Url = row.UrlBox.Text;
                if (_feedbackToolTip != null)
                    _feedbackToolTip.SetToolTip(row.UrlBox, row.UrlBox.Text);
                if (!_loading) MarkDirty();
            };
            row.EnabledBox.CheckedChanged += delegate
            {
                entry.Enabled = row.EnabledBox.Checked;
                Color textColor = entry.Enabled ? UiTheme.PrimaryTextColor : UiTheme.SecondaryTextColor;
                row.TitleBox.ForeColor = textColor;
                row.UrlBox.ForeColor = textColor;
                if (!_loading) MarkDirty();
            };

            row.UpButton = UiTheme.SecondaryButton("↑");
            row.UpButton.Width = 30;
            row.UpButton.Height = 30;
            row.UpButton.Anchor = AnchorStyles.None;
            row.UpButton.Margin = new Padding(2, 0, 2, 0);
            row.UpButton.AccessibleName = "快捷链接上移";
            row.UpButton.Click += delegate { MoveLink(row, -1); };

            row.DownButton = UiTheme.SecondaryButton("↓");
            row.DownButton.Width = 30;
            row.DownButton.Height = 30;
            row.DownButton.Anchor = AnchorStyles.None;
            row.DownButton.Margin = new Padding(2, 0, 2, 0);
            row.DownButton.AccessibleName = "快捷链接下移";
            row.DownButton.Click += delegate { MoveLink(row, 1); };

            row.DeleteButton = UiTheme.SecondaryButton("删除");
            row.DeleteButton.Width = 48;
            row.DeleteButton.Height = 30;
            row.DeleteButton.ForeColor = UiTheme.ErrorColor;
            row.DeleteButton.Anchor = AnchorStyles.None;
            row.DeleteButton.Margin = new Padding(4, 0, 0, 0);
            row.DeleteButton.AccessibleName = "删除快捷链接";
            row.DeleteButton.Click += delegate { DeleteLink(row); };

            if (_feedbackToolTip != null)
            {
                _feedbackToolTip.SetToolTip(row.EnabledBox, "勾选后在主面板顶部显示");
                _feedbackToolTip.SetToolTip(row.UrlBox, row.UrlBox.Text);
                _feedbackToolTip.SetToolTip(row.UpButton, "上移");
                _feedbackToolTip.SetToolTip(row.DownButton, "下移");
                _feedbackToolTip.SetToolTip(row.DeleteButton, "删除该快捷链接");
            }

            row.Panel.Controls.Add(row.EnabledBox, 0, 0);
            row.Panel.Controls.Add(row.TitleBox, 1, 0);
            row.Panel.Controls.Add(row.UrlBox, 2, 0);
            row.Panel.Controls.Add(row.UpButton, 3, 0);
            row.Panel.Controls.Add(row.DownButton, 4, 0);
            row.Panel.Controls.Add(row.DeleteButton, 5, 0);
            if (_layoutScaleApplied)
                UiTheme.ScaleLayout(row.Panel, _uiScaleFactor);
            return row;
        }

        private void LayoutLinkRows()
        {
            if (_linkRowsPanel == null || _layingOutLinkRows)
                return;
            _layingOutLinkRows = true;
            int step = L(56);
            int totalHeight = _linkRows.Count * step;
            int minimumWidth = L(400);
            int width;
            int offsetX;
            int offsetY;
            try
            {
                PrepareAutoScrollPanel(_linkRowsPanel, totalHeight, minimumWidth, out width, out offsetX, out offsetY);
                _linkRowsPanel.SuspendLayout();
                try
                {
                    int rightGap = L(2);
                    width = Math.Max(minimumWidth, _linkRowsPanel.ClientSize.Width - rightGap);
                    if (_linkHeader != null)
                    {
                        int scrollPad = _linkRowsPanel.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
                        _linkHeader.Padding = new Padding(L(8), 0, L(8) + rightGap + scrollPad, 0);
                    }
                    for (int i = 0; i < _linkRows.Count; i++)
                    {
                        LinkRow row = _linkRows[i];
                        row.Panel.Width = width;
                        row.Panel.Location = new Point(offsetX, i * step + offsetY);
                        row.UpButton.Enabled = i > 0;
                        row.DownButton.Enabled = i < _linkRows.Count - 1;
                    }
                    if (_linkEmptyLabel != null)
                    {
                        _linkEmptyLabel.Visible = _linkRows.Count == 0;
                        if (_linkEmptyLabel.Visible)
                            _linkEmptyLabel.Location = new Point(offsetX, L(4) + offsetY);
                    }
                }
                finally
                {
                    _linkRowsPanel.ResumeLayout(true);
                }
            }
            finally
            {
                _layingOutLinkRows = false;
            }
        }

        private void AddLink()
        {
            if (_draft.QuickLinks.Count >= QuickLinkValidator.MaxLinks)
            {
                ShowError(GroupLinks,
                    "快捷链接：最多配置 " + QuickLinkValidator.MaxLinks + " 条。",
                    _addLinkButton);
                return;
            }
            var entry = new QuickLinkEntry
            {
                Id = "lnk-" + Guid.NewGuid().ToString("N").Substring(0, 12),
                Enabled = true
            };
            _draft.QuickLinks.Add(entry);
            LinkRow row = CreateLinkRow(entry);
            _linkRows.Add(row);
            _linkRowsPanel.Controls.Add(row.Panel);
            LayoutLinkRows();
            UpdateLinkAddState();
            MarkDirty();
            _linkRowsPanel.ScrollControlIntoView(row.Panel);
            row.TitleBox.Focus();
            ClearFeedback();
        }

        private void DeleteLink(LinkRow row)
        {
            int index = _linkRows.IndexOf(row);
            if (index < 0) return;
            _draft.QuickLinks.RemoveAt(index);
            _linkRows.RemoveAt(index);
            _linkRowsPanel.Controls.Remove(row.Panel);
            if (row.Panel != null) row.Panel.Dispose();
            LayoutLinkRows();
            UpdateLinkAddState();
            MarkDirty();
        }

        private void MoveLink(LinkRow row, int delta)
        {
            int index = _linkRows.IndexOf(row);
            if (!ListReorder.Move(_draft.QuickLinks, index, delta))
                return;
            ListReorder.Move(_linkRows, index, delta);
            for (int i = 0; i < _linkRows.Count; i++)
                _linkRowsPanel.Controls.SetChildIndex(_linkRows[i].Panel, i);
            LayoutLinkRows();
            MarkDirty();
            row.TitleBox.Focus();
        }

        private void UpdateLinkAddState()
        {
            if (_linkCountLabel != null)
                _linkCountLabel.Text = "共 " + _draft.QuickLinks.Count + " / " + QuickLinkValidator.MaxLinks + " 条";
            if (_addLinkButton != null)
                _addLinkButton.Enabled = _draft.QuickLinks.Count < QuickLinkValidator.MaxLinks;
        }

        private int L(int value)
        {
            return _layoutScaleApplied ? PanelLayout.Scale(value, _uiScaleFactor) : value;
        }

        private void RefreshRowStatus(CredentialRow row)
        {
            if (row.Draft.Cleared)
            {
                row.StatusLabel.Text = "已清除";
                row.StatusLabel.ForeColor = UiTheme.WeakTextColor;
            }
            else if (row.Draft.IsNew)
            {
                row.StatusLabel.Text = "新凭据";
                row.StatusLabel.ForeColor = UiTheme.SecondaryTextColor;
            }
            else if (!string.IsNullOrEmpty(row.SecretBox.Text))
            {
                row.StatusLabel.Text = "已修改";
                row.StatusLabel.ForeColor = UiTheme.SecondaryTextColor;
            }
            else if (row.Draft.OriginalNeedsReset || string.IsNullOrEmpty(row.Draft.OriginalSecret))
            {
                row.StatusLabel.Text = "需重设";
                row.StatusLabel.ForeColor = UiTheme.ErrorColor;
            }
            else
            {
                row.StatusLabel.Text = "已设置";
                row.StatusLabel.ForeColor = UiTheme.SecondaryTextColor;
            }
            if (_feedbackToolTip != null)
                _feedbackToolTip.SetToolTip(row.StatusLabel, row.StatusLabel.Text);
        }

        private void AddCredential()
        {
            if (_draft.Credentials.Count >= CredentialRowCollector.MaxCredentials)
            {
                ShowError(GroupCredentials,
                    "凭据管理：凭据已达上限（" + CredentialRowCollector.MaxCredentials + " 条）。",
                    _addCredentialButton);
                return;
            }
            var draft = new CredentialDraft
            {
                Id = "crd-" + Guid.NewGuid().ToString("N").Substring(0, 12),
                IsNew = true
            };
            _draft.Credentials.Add(draft);
            CredentialRow row = CreateCredentialRow(draft);
            _credentialRows.Add(row);
            _credentialRowsPanel.Controls.Add(row.Panel);
            LayoutCredentialRows();
            UpdateCredentialAddState();
            MarkDirty();
            _credentialRowsPanel.ScrollControlIntoView(row.Panel);
            row.NameBox.Focus();
            ClearFeedback();
        }

        private void ClearCredential(CredentialRow row)
        {
            if (row.Draft.IsNew)
                return;
            row.Draft.Cleared = true;
            _loading = true;
            try
            {
                row.SecretBox.Text = string.Empty;
                row.SecretBox.Enabled = false;
            }
            finally
            {
                _loading = false;
            }
            LayoutCredentialRows();
            RefreshRowStatus(row);
            MarkDirty();
        }

        private void UndoClearCredential(CredentialRow row)
        {
            row.Draft.Cleared = false;
            row.SecretBox.Enabled = true;
            LayoutCredentialRows();
            RefreshRowStatus(row);
            MarkDirty();
        }

        private void DeleteCredential(CredentialRow row)
        {
            int index = _credentialRows.IndexOf(row);
            if (index < 0) return;
            _draft.Credentials.RemoveAt(index);
            _credentialRows.RemoveAt(index);
            _credentialRowsPanel.Controls.Remove(row.Panel);
            DisposeCredentialRow(row);
            LayoutCredentialRows();
            UpdateCredentialAddState();
            MarkDirty();
        }

        private void MoveCredential(CredentialRow row, int delta)
        {
            int index = _credentialRows.IndexOf(row);
            if (!ListReorder.Move(_draft.Credentials, index, delta))
                return;
            ListReorder.Move(_credentialRows, index, delta);
            for (int i = 0; i < _credentialRows.Count; i++)
                _credentialRowsPanel.Controls.SetChildIndex(_credentialRows[i].Panel, i);
            LayoutCredentialRows();
            MarkDirty();
            row.NameBox.Focus();
        }

        private void DisposeCredentialRow(CredentialRow row)
        {
            if (_feedbackToolTip != null)
            {
                if (row.HotkeyBox != null)
                    _feedbackToolTip.SetToolTip(row.HotkeyBox, null);
                if (row.StatusLabel != null)
                    _feedbackToolTip.SetToolTip(row.StatusLabel, null);
            }
            if (row.Panel != null)
            {
                row.Panel.Dispose();
            }
        }

        private void UpdateCredentialAddState()
        {
            _credentialCountLabel.Text = "共 " + _draft.Credentials.Count + " / "
                + CredentialRowCollector.MaxCredentials + " 条";
            _addCredentialButton.Enabled = _draft.Credentials.Count < CredentialRowCollector.MaxCredentials;
        }

        private void MarkDirty()
        {
            if (_loading) return;
            if (!_dirty)
            {
                _dirty = true;
                UpdateTitle();
            }
        }

        private void UpdateTitle()
        {
            Text = "巡检助手设置" + (_dirty ? " *" : string.Empty);
        }

        private List<CredentialRowCollector.RowInput> CollectCredentialInputs()
        {
            var inputs = new List<CredentialRowCollector.RowInput>();
            for (int i = 0; i < _credentialRows.Count; i++)
            {
                CredentialRow row = _credentialRows[i];
                inputs.Add(new CredentialRowCollector.RowInput
                {
                    Id = !string.IsNullOrWhiteSpace(row.Draft.Id)
                        ? row.Draft.Id
                        : (row.Draft.Id = "crd-" + Guid.NewGuid().ToString("N").Substring(0, 12)),
                    Title = row.NameBox.Text,
                    OriginalSecret = row.Draft.OriginalSecret,
                    Hotkey = row.HotkeyBox != null ? row.HotkeyBox.Text : row.Draft.Hotkey,
                    OriginalNeedsReset = row.Draft.OriginalNeedsReset,
                    IsNew = row.Draft.IsNew,
                    Cleared = row.Draft.Cleared,
                    NewPlainText = row.SecretBox.Text
                });
            }
            return inputs;
        }

        /// <summary>P2-01 单一权威构建入口：从冻结快照统一展开参数，消除同步/异步重复调用。</summary>
        private SettingsSaveCoordinator.Outcome BuildFromSnapshot(SettingsSaveSnapshot snapshot)
        {
            return SettingsSaveCoordinator.Build(
                snapshot.DraftConfig,
                snapshot.DeviceNames,
                snapshot.CredentialInputs,
                snapshot.QuickLinks,
                snapshot.DeviceBindings,
                snapshot.RootPath,
                snapshot.UsbSyncRootPath,
                snapshot.FolderPattern,
                snapshot.AutoClearClipboard,
                snapshot.UiScalePercent,
                snapshot.CaptureMode,
                snapshot.PlanModeEnabled,
                snapshot.HideVisitedDevices,
                snapshot.ReduceMotion,
                snapshot.PrivacyMode,
                _protector);
        }

        private bool TryBuildCandidate(out AppConfig candidate, out SettingsSaveCoordinator.Outcome outcome)
        {
            candidate = null;
            outcome = null;
            string deviceError;
            if (!_deviceEditor.CommitEdit(out deviceError)
                || !_deviceEditor.ValidateDraft(false, out deviceError))
            {
                ShowError(GroupDevices, deviceError, _deviceEditor.Grid);
                return false;
            }

            if (_storagePage != null)
                _storagePage.FlushPreview();

            SyncDraftFromControlsForSnapshot();
            SettingsSaveSnapshot snapshot = SettingsPresenter.FreezeSnapshot(_draft, CollectCredentialInputs());
            outcome = BuildFromSnapshot(snapshot);
            if (!outcome.Saved)
            {
                ShowBuildOutcomeError(outcome);
                return false;
            }
            candidate = outcome.Result;
            return true;
        }

        /// <summary>
        /// 异步应用设置（P1-03）：UI 线程通过 SettingsPresenter.FreezeSnapshot 冻结纯数据快照，
        /// 期间锁定输入编辑与关闭窗体；后台线程绝不读取窗体生命周期标志；
        /// 回 UI 线程核对代次、关闭态与修订后解锁并刷新。
        /// </summary>
        public void BeginApplyAsync(bool closeAfterSave)
        {
            BeginApplyAsync(closeAfterSave, null);
        }

        private void BeginApplyAsync(bool closeAfterSave, Action onSucceeded)
        {
            if (_isApplying) return;
            ClearFeedback();
            if (_stale)
            {
                ShowError(GroupTransfer,
                    "配置已被其他程序修改。请关闭设置并重新打开，当前草稿不能覆盖新配置。",
                    _applyButton);
                return;
            }

            string deviceError;
            if (!_deviceEditor.CommitEdit(out deviceError)
                || !_deviceEditor.ValidateDraft(false, out deviceError))
            {
                ShowError(GroupDevices, deviceError, _deviceEditor.Grid);
                return;
            }

            if (_storagePage != null)
                _storagePage.FlushPreview();

            SyncDraftFromControlsForSnapshot();
            SettingsSaveSnapshot snapshot = SettingsPresenter.FreezeSnapshot(_draft, CollectCredentialInputs());
            int generation = ++_applyGeneration;
            _isApplying = true;
            SetEditingEnabled(false);
            ShowFeedbackInternal("正在保存设置…", UiTheme.EffectiveSecondaryText);

            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                SettingsSaveCoordinator.Outcome buildOutcome = BuildFromSnapshot(snapshot);
                SettingsApplyCoordinator.Outcome applied = null;
                if (buildOutcome.Saved)
                {
                    applied = SettingsApplyCoordinator.Execute(
                        buildOutcome.Result,
                        _store,
                        snapshot.SavedRevision,
                        snapshot.ImportPending);
                }

                // P1-03：后台线程绝不读取 WinForms IsDisposed/IsHandleCreated 属性，仅检查 volatile 标记并在 UI 回调内做窗体状态判断
                if (_disposedOrClosing)
                    return;
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        CompleteAsyncApply(generation, closeAfterSave, snapshot, buildOutcome, applied, onSucceeded);
                    }));
                }
                catch
                {
                }
            });
        }

        private void SetEditingEnabled(bool enabled)
        {
            if (_contentHost != null && !_contentHost.IsDisposed)
                _contentHost.Enabled = enabled;
            if (_applyButton != null && !_applyButton.IsDisposed)
                _applyButton.Enabled = enabled && !_stale;
            if (_saveButton != null && !_saveButton.IsDisposed)
                _saveButton.Enabled = enabled && !_stale;
        }

        private void CompleteAsyncApply(
            int generation,
            bool closeAfterSave,
            SettingsSaveSnapshot snapshot,
            SettingsSaveCoordinator.Outcome buildOutcome,
            SettingsApplyCoordinator.Outcome applied,
            Action onSucceeded)
        {
            if (IsDisposed || _closingAfterSave || generation != _applyGeneration)
                return;

            _isApplying = false;
            SetEditingEnabled(true);

            if (!buildOutcome.Saved)
            {
                ShowBuildOutcomeError(buildOutcome);
                if (ApplyCompleted != null) ApplyCompleted(this, EventArgs.Empty);
                return;
            }
            if (applied == null || !applied.Applied)
            {
                if (applied != null && applied.Stale)
                {
                    _stale = true;
                    _applyButton.Enabled = false;
                    _saveButton.Enabled = false;
                }
                ShowError(GroupTransfer, applied != null ? applied.Error : "设置未保存。",
                    _applyButton.Enabled ? (Control)_applyButton : null);
                if (ApplyCompleted != null) ApplyCompleted(this, EventArgs.Empty);
                return;
            }

            FinishSuccessfulApply(snapshot.PendingRenames, snapshot.PendingImportDeviceReplace, applied, closeAfterSave);
            if (ApplyCompleted != null) ApplyCompleted(this, EventArgs.Empty);
            if (onSucceeded != null) onSucceeded();
        }

        private void SyncDraftFromControlsForSnapshot()
        {
            if (_uiScaleComboBox != null && _uiScaleComboBox.SelectedIndex >= 0)
                _draft.UiScalePercent = UiScale.PercentForIndex(_uiScaleComboBox.SelectedIndex);
            if (_modePrintWindowRadio != null && _modePrintWindowRadio.Checked)
                _draft.CaptureMode = CaptureMode.PrintWindowOnly;
            else if (_modeBitBltRadio != null && _modeBitBltRadio.Checked)
                _draft.CaptureMode = CaptureMode.BitBltOnly;
            else if (_modeAutoRadio != null && _modeAutoRadio.Checked)
                _draft.CaptureMode = CaptureMode.Auto;
            if (_planModeCheckBox != null)
                _draft.PlanModeEnabled = _planModeCheckBox.Checked;
            if (_hideVisitedTrueRadio != null)
                _draft.HideVisitedDevices = _hideVisitedTrueRadio.Checked;
            if (_folderPatternTextBox != null)
                _draft.FolderPattern = (_folderPatternTextBox.Text ?? string.Empty).Trim();
            if (_autoClearCheckBox != null)
                _draft.AutoClearClipboard = _autoClearCheckBox.Checked;
            if (_storagePage != null)
            {
                _draft.PrivacyMode = _storagePage.PrivacyModeCheckBox.Checked;
                _draft.ReduceMotion = _storagePage.ReduceMotionCheckBox.Checked;
            }
        }

        private void ShowBuildOutcomeError(SettingsSaveCoordinator.Outcome outcome)
        {
            if (outcome.ErrorGroup == GroupStorage)
                EnsureStoragePageBuilt();
            Control focus = null;
            if (outcome.ErrorGroup == GroupDevices)
                focus = _deviceEditor.Grid;
            else if (outcome.ErrorGroup == GroupLinks
                && outcome.LinkErrorIndex >= 0
                && outcome.LinkErrorIndex < _linkRows.Count)
            {
                LinkRow linkRow = _linkRows[outcome.LinkErrorIndex];
                focus = outcome.LinkErrorOnTitle ? (Control)linkRow.TitleBox : linkRow.UrlBox;
            }
            else if (outcome.ErrorGroup == GroupStorage)
            {
                if (outcome.ErrorOnUsbRoot && _usbRootPathTextBox != null)
                    focus = _usbRootPathTextBox;
                else if (outcome.ErrorOnRootPath && _rootPathTextBox != null)
                    focus = _rootPathTextBox;
                else
                    focus = _folderPatternTextBox;
            }
            else if (outcome.CredentialErrorIndex >= 0
                && outcome.CredentialErrorIndex < _credentialRows.Count)
            {
                CredentialRow row = _credentialRows[outcome.CredentialErrorIndex];
                if (outcome.CredentialErrorOnTitle)
                    focus = row.NameBox;
                else if (outcome.CredentialErrorOnHotkey && row.HotkeyBox != null)
                    focus = row.HotkeyBox;
                else
                    focus = row.SecretBox;
            }
            ShowError(outcome.ErrorGroup, outcome.Error, focus);
        }

        private void FinishSuccessfulApply(
            List<DeviceRenameRecord> appliedRenames,
            bool appliedImportReplace,
            SettingsApplyCoordinator.Outcome applied,
            bool closeAfterSave)
        {
            LastAppliedDeviceRenames = appliedRenames;
            LastAppliedImportDeviceReplace = appliedImportReplace;
            ResultConfig = applied.Result;
            _savedConfig = AppConfigCloner.Clone(applied.Result);
            _draft.AcceptSaved(applied.Result, applied.Save.Revision);
            if (_importDetailLabel != null)
                _importDetailLabel.Visible = false;
            _loading = true;
            try
            {
                RebuildCredentialRows();
                RebuildLinkRows();
                RefreshBindingSelector();
                SyncStorageControls();
                RefreshAboutLabels();
            }
            finally
            {
                _loading = false;
            }
            _dirty = false;
            _stale = false;
            UpdateTitle();
            RefreshRootStatus();
            for (int i = 0; i < _groupPanels.Length; i++)
                InvalidatePageLayout(_groupPanels[i]);
            UpdatePageLayout(_groupPanels[_currentGroup], true);
            ShowSuccess("已应用");

            EventHandler handler = Saved;
            if (handler != null)
                handler(this, EventArgs.Empty);

            if (closeAfterSave)
            {
                _closingAfterSave = true;
                DialogResult = DialogResult.OK;
                Close();
            }
        }

        private void ShowFeedbackInternal(string text, Color color)
        {
            if (_feedbackLabel == null || _feedbackLabel.IsDisposed) return;
            _feedbackLabel.Text = text ?? string.Empty;
            _feedbackLabel.ForeColor = color;
            if (_feedbackToolTip != null)
                _feedbackToolTip.SetToolTip(_feedbackLabel, _feedbackLabel.Text);
        }

        private bool ApplyInternal(bool closeAfterSave)
        {
            ClearFeedback();
            if (_stale)
            {
                ShowError(GroupTransfer,
                    "配置已被其他程序修改。请关闭设置并重新打开，当前草稿不能覆盖新配置。",
                    _applyButton);
                return false;
            }

            AppConfig candidate;
            SettingsSaveCoordinator.Outcome buildOutcome;
            if (!TryBuildCandidate(out candidate, out buildOutcome))
                return false;

            List<DeviceRenameRecord> appliedRenames = new List<DeviceRenameRecord>(_draft.PendingDeviceRenames);
            bool appliedImportReplace = _draft.PendingImportDeviceReplace;

            SettingsApplyCoordinator.Outcome applied = SettingsApplyCoordinator.Execute(
                candidate, _store, _draft.SavedRevision, _draft.ImportPending);
            if (!applied.Applied)
            {
                if (applied.Stale)
                {
                    _stale = true;
                    _applyButton.Enabled = false;
                    _saveButton.Enabled = false;
                }
                ShowError(GroupTransfer, applied.Error,
                    _applyButton.Enabled ? (Control)_applyButton : null);
                return false;
            }

            FinishSuccessfulApply(appliedRenames, appliedImportReplace, applied, closeAfterSave);
            return true;
        }

        private void ImportConfig()
        {
            ClearFeedback();
            if (_stale)
            {
                ShowError(GroupTransfer, "配置已在外部改变，请重新打开设置后再导入。", _applyButton);
                return;
            }
            if (!CommitDeviceOperation())
                return;
            if (!ValidateCredentialInputsForImport())
                return;

            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = "选择要导入的配置";
                dialog.Filter = "JSON 配置 (*.json)|*.json|所有文件 (*.*)|*.*";
                dialog.CheckFileExists = true;
                dialog.Multiselect = false;
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;

                ConfigImportDocument document;
                string error;
                if (!ConfigJsonReader.TryReadFile(dialog.FileName, out document, out error))
                {
                    ShowError(GroupTransfer, "导入未开始：" + error, _applyButton);
                    return;
                }

                AppConfig previewCurrent = _draft.SnapshotForTransferPreview();
                using (var preview = new ConfigTransferForm(
                    document, previewCurrent, _protector, _uiScaleFactor))
                {
                    if (preview.ShowDialog(this) != DialogResult.OK
                        || preview.Plan == null || preview.Result == null)
                    {
                        ShowInfo("已取消导入，当前草稿未改变。");
                        return;
                    }

                    _loading = true;
                    try
                    {
                        _draft.ApplyPlan(preview.Plan, preview.Result.Options.MergeDevicesOnly);
                        if (preview.Plan.CredentialsReplaced)
                            RebuildCredentialRows();
                        RebuildLinkRows();
                        SyncStorageControls();
                        RefreshRootStatus();
                        RefreshAboutLabels();
                    }
                    finally
                    {
                        _loading = false;
                    }
                    MarkDirty();
                    _dirty = true;
                    UpdateTitle();
                    _importDetailLabel.Text = "已导入到草稿：" + Path.GetFileName(document.SourcePath) + "（需应用后生效）";
                    _importDetailLabel.Visible = true;
                    for (int i = 0; i < _groupPanels.Length; i++)
                        InvalidatePageLayout(_groupPanels[i]);
                    UpdatePageLayout(_groupPanels[_currentGroup], true);
                    ShowInfo("已导入到草稿，点击“应用”生效");
                }
            }
        }

        /// <summary>
        /// 导入只改草稿；先确认当前凭据输入可保留。未替换凭据时保留原行与
        /// 尚未提交的明文输入，不重建控件，避免把用户刚输入的内容清掉。
        /// </summary>
        private bool ValidateCredentialInputsForImport()
        {
            for (int i = 0; i < _credentialRows.Count; i++)
            {
                CredentialRow row = _credentialRows[i];
                if (string.IsNullOrWhiteSpace(row.NameBox.Text))
                {
                    ShowError(GroupCredentials,
                        "凭据管理：第 " + (i + 1) + " 条凭据名称不能为空；导入前请先修正当前输入。",
                        row.NameBox);
                    return false;
                }
                if (row.Draft.IsNew && string.IsNullOrEmpty(row.SecretBox.Text))
                {
                    ShowError(GroupCredentials,
                        "凭据管理：第 " + (i + 1) + " 条新凭据内容不能为空；导入前请先修正当前输入。",
                        row.SecretBox);
                    return false;
                }
            }
            return true;
        }

        private void ExportConfig(bool fullBackup)
        {
            ClearFeedback();
            if (_stale)
            {
                ShowError(GroupTransfer, "配置已在外部改变，请重新打开设置后再导出。", _applyButton);
                return;
            }
            if (!CommitDeviceOperation())
                return;

            if (_dirty)
            {
                using (var choice = new ExportChoiceDialog())
                {
                    UiTheme.ScaleLayout(choice, _uiScaleFactor);
                    DialogResult result = choice.ShowDialog(this);
                    if (result == DialogResult.Cancel)
                    {
                        ShowInfo("已取消导出。");
                        return;
                    }
                    if (result == DialogResult.Yes)
                    {
                        // P1-03：导出前应用复用统一异步保存流程（完成后回调执行导出）
                        BeginApplyAsync(false, delegate { RunExportSaveDialog(fullBackup); });
                        return;
                    }
                }
            }

            RunExportSaveDialog(fullBackup);
        }

        private void RunExportSaveDialog(bool fullBackup)
        {

            AppConfig source = AppConfigCloner.Clone(_savedConfig);
            string mode = fullBackup
                ? ConfigJsonReader.CredentialModeDpapi
                : ConfigJsonReader.CredentialModeExcluded;
            using (var dialog = new SaveFileDialog())
            {
                dialog.Title = fullBackup ? "导出本机完整备份" : "导出普通配置";
                dialog.Filter = "JSON 配置 (*.json)|*.json";
                dialog.OverwritePrompt = true;
                dialog.AddExtension = true;
                dialog.DefaultExt = "json";
                dialog.FileName = (fullBackup ? "巡检助手-完整备份-" : "巡检助手-配置-")
                    + DateTime.Now.ToString("yyyyMMdd") + ".json";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    ShowInfo("已取消导出。");
                    return;
                }

                string outPath = dialog.FileName;
                string authPath = _store.AuthoritativePath;
                ShowInfo("正在导出配置…");
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    string error = null;
                    bool ok = false;
                    try
                    {
                        ok = ConfigTransfer.TryExportFile(source, mode, outPath, authPath, out error);
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                    }
                    if (_disposedOrClosing || IsDisposed)
                        return;
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (_disposedOrClosing || IsDisposed)
                                return;
                            if (!ok)
                            {
                                ShowError(GroupTransfer, "导出失败：" + error, _applyButton);
                                return;
                            }
                            _exportSourceLabel.Text = "已导出：" + outPath
                                + (fullBackup ? "（完整备份）" : "（普通配置）");
                            _exportSourceLabel.Visible = true;
                            InvalidatePageLayout(_groupPanels[_currentGroup]);
                            UpdatePageLayout(_groupPanels[_currentGroup], true);
                            ShowSuccess("导出完成：" + Path.GetFileName(outPath));
                        }));
                    }
                    catch
                    {
                    }
                });
            }
        }

        private void RefreshAboutLabels()
        {
            if (_aboutConfigPathLabel == null) return;
            _aboutConfigPathLabel.Text = "配置文件：" + _store.AuthoritativePath;
            _aboutRootPathLabel.Text = "截图根目录："
                + (string.IsNullOrEmpty(_draft.RootPath) ? "尚未设置" : _draft.RootPath);
        }

        private void ShowError(int group, string message, Control focus)
        {
            if (IsDisposed || Disposing)
                return;
            if (group >= 0 && group < _groupPanels.Length)
                SetGroup(group);
            if (_feedbackLabel != null && !_feedbackLabel.IsDisposed)
            {
                _feedbackLabel.ForeColor = UiTheme.ErrorColor;
                _feedbackLabel.Text = message;
                if (_feedbackToolTip != null)
                    _feedbackToolTip.SetToolTip(_feedbackLabel, message);
            }
            if (focus != null && !focus.IsDisposed)
                focus.Focus();
        }

        private void ShowInfo(string message)
        {
            if (IsDisposed || Disposing || _feedbackLabel == null || _feedbackLabel.IsDisposed)
                return;
            _feedbackLabel.ForeColor = UiTheme.SecondaryTextColor;
            _feedbackLabel.Text = message;
            if (_feedbackToolTip != null)
                _feedbackToolTip.SetToolTip(_feedbackLabel, message);
        }

        private void ShowSuccess(string message)
        {
            if (IsDisposed || Disposing || _feedbackLabel == null || _feedbackLabel.IsDisposed)
                return;
            _feedbackLabel.ForeColor = UiTheme.SuccessColor;
            _feedbackLabel.Text = message;
            if (_feedbackToolTip != null)
                _feedbackToolTip.SetToolTip(_feedbackLabel, message);
        }

        private void ClearFeedback()
        {
            if (IsDisposed || Disposing || _feedbackLabel == null || _feedbackLabel.IsDisposed)
                return;
            _feedbackLabel.Text = string.Empty;
            if (_feedbackToolTip != null)
                _feedbackToolTip.SetToolTip(_feedbackLabel, null);
        }

        private sealed class DiscardChangesDialog : Form
        {
            public DiscardChangesDialog()
            {
                Text = "未保存的更改";
                StartPosition = FormStartPosition.CenterParent;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MinimizeBox = false;
                MaximizeBox = false;
                // 父窗口传入的因子已含系统 DPI，这里只做一次手动缩放。
                AutoScaleMode = AutoScaleMode.None;
                ClientSize = new Size(440, 162);
                BackColor = UiTheme.PageBackColor;
                Font = UiTheme.BodyFont;

                var content = DialogCardHelper.CreateBodyHost(
                    UiTheme.WarningColor,
                    "当前有未应用的更改，确定放弃？");
                var buttons = DialogCardHelper.CreateButtonDock();

                var discard = UiTheme.DangerButton("放弃更改");
                discard.Width = 112;
                discard.Margin = new Padding(0);
                discard.DialogResult = DialogResult.Yes;
                var keep = UiTheme.SecondaryButton("继续编辑");
                keep.Width = 104;
                keep.Margin = new Padding(0, 0, 8, 0);
                keep.DialogResult = DialogResult.No;
                buttons.Controls.Add(discard);
                buttons.Controls.Add(keep);
                Controls.Add(content);
                Controls.Add(buttons);
                AcceptButton = keep;
                CancelButton = keep;
            }

            protected override void OnLoad(EventArgs e)
            {
                base.OnLoad(e);
                SettingsForm.FitDialogToOwner(this);
            }
        }

        private sealed class ExportChoiceDialog : Form
        {
            public ExportChoiceDialog()
            {
                Text = "存在未应用的草稿";
                StartPosition = FormStartPosition.CenterParent;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MinimizeBox = false;
                MaximizeBox = false;
                // 父窗口传入的因子已含系统 DPI，这里只做一次手动缩放。
                AutoScaleMode = AutoScaleMode.None;
                ClientSize = new Size(500, 192);
                BackColor = UiTheme.PageBackColor;
                Font = UiTheme.BodyFont;

                var content = DialogCardHelper.CreateBodyHost(
                    UiTheme.AccentColor,
                    "存在未应用的草稿，是否先应用再导出？");
                var buttons = DialogCardHelper.CreateButtonDock();

                var apply = UiTheme.PrimaryButton("应用后导出");
                apply.Width = 112;
                apply.Margin = new Padding(0);
                apply.DialogResult = DialogResult.Yes;
                var saved = UiTheme.SecondaryButton("导出已保存配置");
                saved.Width = 140;
                saved.Margin = new Padding(0, 0, 8, 0);
                saved.DialogResult = DialogResult.No;
                var cancel = UiTheme.SecondaryButton("取消");
                cancel.Width = 80;
                cancel.Margin = new Padding(0, 0, 8, 0);
                cancel.DialogResult = DialogResult.Cancel;
                buttons.Controls.Add(apply);
                buttons.Controls.Add(saved);
                buttons.Controls.Add(cancel);
                Controls.Add(content);
                Controls.Add(buttons);
                AcceptButton = apply;
                CancelButton = cancel;
            }

            protected override void OnLoad(EventArgs e)
            {
                base.OnLoad(e);
                SettingsForm.FitDialogToOwner(this);
            }
        }

        /// <summary>确认弹窗也受 owner 所在屏幕工作区约束，按钮区不被裁掉。</summary>
        private static void FitDialogToOwner(Form dialog)
        {
            Form owner = dialog.Owner;
            Rectangle work = owner != null
                ? Screen.FromControl(owner).WorkingArea
                : Screen.PrimaryScreen.WorkingArea;
            int availableWidth = Math.Max(320, work.Width - 16);
            int availableHeight = Math.Max(240, work.Height - 16);
            int width = Math.Min(dialog.Width, availableWidth);
            int height = Math.Min(dialog.Height, availableHeight);
            dialog.Size = new Size(width, height);
            dialog.Location = PanelLayout.CenterInWorkingArea(work, dialog.Size);
        }
    }
}
