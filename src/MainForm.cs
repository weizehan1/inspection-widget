using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using InspectionWidget.Capture;
using InspectionWidget.Config;
using InspectionWidget.Credentials;
using InspectionWidget.Links;
using InspectionWidget.Native;
using InspectionWidget.Planning;
using InspectionWidget.Presentation.Controls;
using InspectionWidget.Presentation.Layout;
using InspectionWidget.Presentation.Visual;
using InspectionWidget.Storage;
using ConfigSaveResult = InspectionWidget.Config.SaveResult;
using IClock = InspectionWidget.Storage.IClock;
using InspectionFolderNavigator = InspectionWidget.Storage.InspectionFolderNavigator;
using ScreenshotSaver = InspectionWidget.Storage.ScreenshotSaver;
using StorageSaveResult = InspectionWidget.Storage.SaveResult;
using SystemClock = InspectionWidget.Storage.SystemClock;
using InspectionFileTransferService = InspectionWidget.Storage.InspectionFileTransferService;
using UsbSyncResult = InspectionWidget.Storage.UsbSyncResult;
using UsbSyncStatus = InspectionWidget.Storage.UsbSyncStatus;

namespace InspectionWidget
{
    /// <summary>
    /// 主面板（v1.1.0 方案 B）：无边框置顶面板，352px 宽，含标题与完整日期、
    /// 快捷链接、今日巡检计划卡、两列凭据、带已点状态与恢复未点的截图设备区，
    /// 以及固定底部“打开巡检文件夹”主操作、反馈区和路径显示。
    /// </summary>
    public class MainForm : Form
    {
        // 颜色令牌（暖石板 + 深海青终端风，高对比度模式下动态切换系统色）
        private static Color AccentColor { get { return UiTheme.EffectiveAccent; } }
        private static readonly Color AccentHoverColor = UiTheme.AccentHoverColor;
        private static readonly Color AccentSoftColor = UiTheme.AccentSoftColor;
        private static readonly Color AccentBorderColor = UiTheme.AccentBorderColor;
        private static readonly Color SuccessColor = UiTheme.SuccessColor;
        private static readonly Color SuccessSoftColor = UiTheme.SuccessSoftColor;
        private static readonly Color SuccessBorderColor = UiTheme.SuccessBorderColor;
        private static readonly Color ErrorColor = UiTheme.ErrorColor;
        private static readonly Color WarningColor = UiTheme.WarningColor;
        private static readonly Color WarningSoftColor = UiTheme.WarningSoftColor;
        private static Color PrimaryTextColor { get { return UiTheme.EffectivePrimaryText; } }
        private static Color SecondaryTextColor { get { return UiTheme.EffectiveSecondaryText; } }
        private static readonly Color WeakTextColor = UiTheme.WeakTextColor;
        private static Color PanelBackColor { get { return UiTheme.EffectivePageBack; } }
        private static Color CardBackColor { get { return UiTheme.EffectiveCardBack; } }
        private static readonly Color SurfaceColor = UiTheme.SurfaceColor;
        private static Color BorderColor { get { return UiTheme.EffectiveBorder; } }
        private static readonly Color BorderSoftColor = UiTheme.BorderSoftColor;
        private static Color ButtonBackColor { get { return UiTheme.EffectiveCardBack; } }

        private const int SideMargin = 14;

        // 界面缩放（v1.0.1）：度量一律经 M() 按当前配置档位缩放，布局公式在 PanelLayout。
        private double ScaleFactor
        {
            get
            {
                if (_config == null) return 1.0;
                return UiScale.Factor(_config.UiScalePercent) * GetSystemDpiScale();
            }
        }

        protected virtual double GetSystemDpiScale()
        {
            try
            {
                return Math.Max(1.0, DeviceDpi / 96.0);
            }
            catch
            {
                return 1.0;
            }
        }

        private int M(int value) { return PanelLayout.Scale(value, ScaleFactor); }

        private WindowMetrics CurrentMetrics
        {
            get
            {
                int scalePercent = _config != null ? _config.UiScalePercent : UiScale.DefaultPercent;
                return WindowMetrics.FromDpi(GetSystemDpiScale() * WindowMetrics.BaseDpi, scalePercent);
            }
        }

        private int PanelWidthNow { get { return PanelLayout.ScaledSchemeBPanelWidth(ScaleFactor); } }

        private int ContentWidthNow
        {
            get
            {
                return Math.Max(1, PanelWidthNow - M(SideMargin) * 2
                    - SystemInformation.VerticalScrollBarWidth);
            }
        }

        private readonly ConfigStore _store;
        private readonly PanelStateMachine _stateMachine;
        private readonly IWindowPickHooks _hooks;
        private bool _hooksDisposed;
        private readonly QuickLinkLauncher _linkLauncher = new QuickLinkLauncher();
        private readonly InspectionFolderNavigator _folderNavigator;
        private InspectionProgressStore _progressStore;
        private InspectionSessionController _session;
        private InspectionPlanToken _waitingPlanToken;
        private double _appliedScaleFactor = double.NaN;
        private DateTime _uiRenderedPlanDate;
        private bool _pendingDayRolloverRefresh;
        private AppConfig _config;
        private string _configRevision = string.Empty;
        private bool _configWriteProtected;
        private string _configLoadError;

        // ---------- 凭据模块（Task 6） ----------

        private readonly ICredentialProtector _protector = new DpapiProtector();
        private readonly IClipboardGateway _clipboardGateway = new WindowsClipboardGateway();
        private ClipboardGuard _clipboardGuard;
        private CredentialService _credentialService;
        private readonly GlobalHotkeyManager _hotkeyManager = new GlobalHotkeyManager();
        private IPasteSimulator _pasteSimulator = new WindowsPasteSimulator();
        private readonly InspectionFileTransferService _fileTransferService = new InspectionFileTransferService();
        private string _hotkeyWarning;

        // ---------- 保存链路（Task 5） ----------

        /// <summary>
        /// 一次截图请求快照：进入 Capturing 时组装，保存与失败重试全程共用；
        /// 日期在此刻以 IClock 固定，保存/重试都用它，跨午夜不串日。
        /// </summary>
        private sealed class CaptureRequest
        {
            public readonly string DeviceId;
            public readonly string Device;
            public readonly string RootPath;
            public readonly DateTime Date;
            public readonly string RoundId;
            public readonly int RequestId;
            // 日期文件夹名模式快照（v1.0.2）：与 Date 同刻固定，保存/重试共用
            public readonly string FolderPattern;
            public readonly InspectionPlanToken PlanToken;
            public readonly CaptureTxOperationType OperationType;
            public readonly string TargetCaptureId;
            public readonly int ExpectedRevision;
            public readonly CaptureRecord TargetRecordSnapshot;

            public CaptureRequest(
                string deviceId,
                string device,
                string rootPath,
                DateTime date,
                string roundId,
                int requestId,
                string folderPattern,
                InspectionPlanToken planToken,
                CaptureTxOperationType operationType,
                string targetCaptureId,
                int expectedRevision,
                CaptureRecord targetRecordSnapshot)
            {
                DeviceId = deviceId ?? string.Empty;
                Device = device ?? string.Empty;
                RootPath = rootPath;
                Date = date;
                RoundId = roundId ?? string.Empty;
                RequestId = requestId;
                FolderPattern = folderPattern;
                PlanToken = planToken;
                OperationType = operationType;
                TargetCaptureId = targetCaptureId;
                ExpectedRevision = expectedRevision;
                TargetRecordSnapshot = targetRecordSnapshot != null ? targetRecordSnapshot.Clone() : null;
            }
        }

        private readonly IClock _clock;
        private OwnedFileVerifier _ownedVerifier;
        private CaptureTransactionStore _txStore;
        private CaptureCoordinator _coordinator;
        private CaptureRecord _recaptureTarget;
        private CaptureRequest _currentRequest;
        // 保存失败待重试的图与其请求：Saver 不释放传入 Bitmap，所有权在本方；
        // 新一次截图开始时若仍未处理，先 Dispose 旧图（见 OnTargetResolved）；
        // 但保存（重试）在途（_saveInFlight）时该图正被工作线程使用，不得 Dispose。
        private Bitmap _pendingImage;
        private CaptureRequest _pendingRequest;
        // 待保存图登记代次（修复轮二，M-1 变体 B）：_pendingImage 每次被 Dispose、
        // 替换或清除登记时递增。BeginSave 发起时捕获当前代次、随回调带回，
        // OnSaveCompleted 失败分支重登记前比对代次仍一致才登记——代次已变的
        // 迟到结果说明该图登记已被释放/替换，直接丢弃，不登记可能已释放的图。
        private int _pendingGeneration;
        private bool _saveInFlight;
        private ToolTip _rootToolTip;
        private ReviewStrip _reviewStrip;
        private readonly ThumbnailCache _thumbCache = new ThumbnailCache();
        private readonly AnimationScheduler _animations = new AnimationScheduler();
        private double _animatedPlanRatio;
        private string _lastSavedDevice;
        private string _lastSavedPath;
        private DateTime _lastSavedDate;
        private string _lastSavedCaptureId;
        private int _lastSavedRevision;
        private bool _privacyMode;
        private bool _recaptureModeActive;
        private string _focusedDeviceId;
        private bool _focusWarningVisible;
        private readonly Dictionary<string, Size> _textMeasureCache = new Dictionary<string, Size>(StringComparer.Ordinal);
        private double _textMeasureCacheScale = -1.0;
        private const int TextMeasureCacheMaxEntries = 512;

        public bool PrivacyMode
        {
            get { return _privacyMode; }
            set
            {
                _privacyMode = value;
                if (value)
                    _thumbCache.Clear();
                if (_reviewStrip != null && !_reviewStrip.IsDisposed)
                    _reviewStrip.PrivacyMode = value;
            }
        }

        // 设备名单校验错误（手改 config 造成）：非 null 时常驻提示并禁用设备按钮
        private string _deviceListError;
        private bool _rootPromptShown;

        // Waiting 会话代次守卫（Task 3 审查 M-3）：进入 Waiting 时记录 HookManager
        // 返回的钩子会话号，ExternalClick 消费前比对，上一会话的迟到事件直接丢弃。
        private int _waitingSessionId;
        private int _modalDialogDepth;
        private bool IsModalDialogOpen { get { return _modalDialogDepth > 0; } }
        private int _pasteInFlight;
        private bool _hiddenForCapture;
        private Timer _dayRolloverTimer;

        private Panel _titleBarPanel;
        private Label _titleLabel;
        private Label _dateLabel;
        private Button _settingsButton;
        private Button _minimizeButton;
        private Button _closeButton;
        private ToolTip _titleToolTip;
        private ToolTip _deviceToolTip;
        private ToolTip _deviceRowToolTip;
        private ContextMenuStrip _deviceRowMenu;
        private TargetHighlightOverlay _targetOverlay;
        private Timer _targetHoverTimer;
        private Bitmap _gearImage;
        private Bitmap _gearHoverImage;
        private bool _settingsHovered;
        private bool _minimizeHovered;
        private bool _closeHovered;

        // 系统托盘（v1.0.2）：常驻 NotifyIcon，最小化 = 隐藏到托盘，托盘恢复/退出。
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ContextMenuStrip _folderMenu;
        private Icon _ownedAppIcon;
        private volatile bool _formClosing;

        private Panel _scrollHost;
        private Panel _quickLinkHeaderPanel;
        private Label _quickLinkHeaderLabel;
        private Label _quickLinkSubLabel;
        private Panel _quickLinkZonePanel;
        private readonly List<Control> _quickLinkControls = new List<Control>();

        private Panel _planCardPanel;
        private Label _planTitleLabel;
        private CheckBox _planToggleButton;
        private Label _planProgressLabel;
        private Label _planCountLabel;
        private Panel _planTrackPanel;
        private Panel _planFillPanel;
        private Panel _planActionPanel;
        private Button _showVisitedButton;
        private Button _resetRoundButton;
        private Button _planRecoveryButton;
        private Label _planDisabledHintLabel;

        private Panel _deviceHeaderPanel;
        private Label _deviceHeaderLabel;
        private Label _deviceSubLabel;
        private Panel _focusCardPanel;
        private Label _focusTitleLabel;
        private Label _focusBadgeLabel;
        private Label _focusDeviceLabel;
        private Label _focusNextLabel;
        private Label _focusWarningLabel;
        private Button _focusCaptureButton;
        private Button _focusLinkButton;
        private Button _focusCredCopyButton;
        private Button _focusCredPasteButton;
        private Button _focusPrevButton;
        private Button _focusSkipButton;
        private Button _focusNextButton;
        private Panel _credentialHeaderPanel;
        private Label _credentialHeaderLabel;
        private Label _credentialSubLabel;
        private Label _credentialArrowLabel;
        private string _copiedCredentialTitle;
        private int _credentialCountdownSeconds;
        private Timer _credentialCountdownTimer;
        private Label _deviceArrowLabel;
        private Panel _credentialZonePanel;
        private Panel _deviceZonePanel;
        private Panel _bottomPanel;
        private Button _usbSyncButton;
        private Button _exportZipButton;
        private ContextMenuStrip _usbSyncMenu;
        private Button _openFolderButton;
        private Label _feedbackLabel;
        private Label _rootLabel;
        private Timer _feedbackTimer;
        private bool _feedbackPersistent;

        private Control _deviceHint;
        private DeviceDisplaySnapshot _deviceDisplay = new DeviceDisplaySnapshot
        {
            Items = new List<DeviceDisplayItem>(),
            EmptyKind = DeviceListEmptyKind.None
        };
        private readonly List<DeviceRowWidget> _deviceRows = new List<DeviceRowWidget>();
        private readonly List<Control> _credentialControls = new List<Control>();

        private sealed class DeviceRowPanel : Panel
        {
            public Action ActivateAction;
            public Action<int> NavigateAction;

            public DeviceRowPanel()
            {
                SetStyle(ControlStyles.Selectable
                    | ControlStyles.UserPaint
                    | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.ResizeRedraw, true);
                DoubleBuffered = true;
                ResizeRedraw = true;
                TabStop = true;
            }

            protected override bool IsInputKey(Keys keyData)
            {
                if (keyData == Keys.Enter || keyData == Keys.Space
                    || keyData == Keys.Up || keyData == Keys.Down)
                    return true;
                return base.IsInputKey(keyData);
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (!e.Handled && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space))
                {
                    e.Handled = true;
                    if (ActivateAction != null)
                        ActivateAction();
                    return;
                }
                if (!e.Handled && e.KeyCode == Keys.Up && NavigateAction != null)
                {
                    e.Handled = true;
                    NavigateAction(-1);
                    return;
                }
                if (!e.Handled && e.KeyCode == Keys.Down && NavigateAction != null)
                {
                    e.Handled = true;
                    NavigateAction(1);
                }
            }

            protected override void OnEnter(EventArgs e)
            {
                base.OnEnter(e);
                Invalidate();
            }

            protected override void OnLeave(EventArgs e)
            {
                base.OnLeave(e);
                Invalidate();
            }
        }

        private sealed class DeviceRowWidget
        {
            public string Device;
            public bool Visited;
            public bool ShowUnmark;
            public bool Hovered;
            public Color BaseBackColor = ButtonBackColor;
            public Panel Panel;
            public Label NameLabel;
            public Label StatusLabel;
            public Button UnmarkButton;
        }

        private bool _dragging;
        private Point _dragOffset;

        // 缓存字体（18 等宽加粗 / 15 加粗 / 13 常规 / 13 加粗 / 12 常规 / 12 加粗 / 11 常规）：全窗体复用。
        private Font _font18BoldMono;
        private Font _font15Bold;
        private Font _font13;
        private Font _font13Bold;
        private Font _font12;
        private Font _font12Bold;
        private Font _font11;

        /// <summary>
        /// 延迟收集旧 Font：切换缩放时先把新字体分配给所有控件再统一释放旧字体，
        /// 避免任何控件在过渡期间仍持有已释放的 Font。
        /// </summary>
        private static Font SwapScaledFont(ref Font cache, float basePx, FontStyle style, double scale, List<IDisposable> retired)
        {
            float target = basePx * (float)scale;
            if (cache == null || Math.Abs(cache.Size - target) > 0.01f)
            {
                if (cache != null)
                {
                    if (retired != null) retired.Add(cache);
                    else cache.Dispose();
                }
                cache = UiTheme.CreateFont(target, style);
            }
            return cache;
        }

        private void EnsureScaledFonts(List<IDisposable> retired)
        {
            double scale = ScaleFactor;
            float monoTarget = 18f * (float)scale;
            if (_font18BoldMono == null || Math.Abs(_font18BoldMono.Size - monoTarget) > 0.01f)
            {
                if (_font18BoldMono != null)
                {
                    if (retired != null) retired.Add(_font18BoldMono);
                    else _font18BoldMono.Dispose();
                }
                _font18BoldMono = UiTheme.CreateMonoFont(monoTarget, FontStyle.Bold);
            }
            SwapScaledFont(ref _font15Bold, 15f, FontStyle.Bold, scale, retired);
            SwapScaledFont(ref _font13, 13f, FontStyle.Regular, scale, retired);
            SwapScaledFont(ref _font13Bold, 13f, FontStyle.Bold, scale, retired);
            SwapScaledFont(ref _font12, 12f, FontStyle.Regular, scale, retired);
            SwapScaledFont(ref _font12Bold, 12f, FontStyle.Bold, scale, retired);
            SwapScaledFont(ref _font11, 11f, FontStyle.Regular, scale, retired);

            int imageSize = M(16);
            if (_gearImage == null || _gearImage.Width != imageSize)
            {
                if (_gearImage != null)
                {
                    if (retired != null) retired.Add(_gearImage);
                    else _gearImage.Dispose();
                }
                _gearImage = GearArt.DrawGear(imageSize, SecondaryTextColor);
            }
            if (_gearHoverImage == null || _gearHoverImage.Width != imageSize)
            {
                if (_gearHoverImage != null)
                {
                    if (retired != null) retired.Add(_gearHoverImage);
                    else _gearHoverImage.Dispose();
                }
                _gearHoverImage = GearArt.DrawGear(imageSize, PrimaryTextColor);
            }
        }

        private Font Font18BoldMono
        {
            get
            {
                if (_font18BoldMono == null)
                    _font18BoldMono = UiTheme.CreateMonoFont(18f * (float)ScaleFactor, FontStyle.Bold);
                return _font18BoldMono;
            }
        }

        private Font Font15Bold
        {
            get { return _font15Bold ?? SwapScaledFont(ref _font15Bold, 15f, FontStyle.Bold, ScaleFactor, null); }
        }

        private Font Font13
        {
            get { return _font13 ?? SwapScaledFont(ref _font13, 13f, FontStyle.Regular, ScaleFactor, null); }
        }

        private Font Font13Bold
        {
            get { return _font13Bold ?? SwapScaledFont(ref _font13Bold, 13f, FontStyle.Bold, ScaleFactor, null); }
        }

        private Font Font12
        {
            get { return _font12 ?? SwapScaledFont(ref _font12, 12f, FontStyle.Regular, ScaleFactor, null); }
        }

        private Font Font12Bold
        {
            get { return _font12Bold ?? SwapScaledFont(ref _font12Bold, 12f, FontStyle.Bold, ScaleFactor, null); }
        }

        private Font Font11
        {
            get { return _font11 ?? SwapScaledFont(ref _font11, 11f, FontStyle.Regular, ScaleFactor, null); }
        }

        private void ApplySettingsButtonVisual()
        {
            _settingsButton.Text = string.Empty;
            _settingsButton.Font = Font13;
            int imageSize = M(16);
            if (_gearImage == null || _gearImage.Width != imageSize)
            {
                Bitmap old = _gearImage;
                _gearImage = GearArt.DrawGear(imageSize, SecondaryTextColor);
                if (old != null) old.Dispose();
            }
            if (_gearHoverImage == null || _gearHoverImage.Width != imageSize)
            {
                Bitmap oldHover = _gearHoverImage;
                _gearHoverImage = GearArt.DrawGear(imageSize, PrimaryTextColor);
                if (oldHover != null) oldHover.Dispose();
            }
            _settingsButton.Image = _settingsHovered ? _gearHoverImage : _gearImage;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_clipboardGuard != null)
                {
                    _clipboardGuard.Cleared -= OnClipboardCleared;
                    _clipboardGuard.ClearSkipped -= OnClipboardClearSkipped;
                    _clipboardGuard.Dispose();
                }
                if (_hooks != null && !_hooksDisposed)
                {
                    _hooksDisposed = true;
                    _hooks.Dispose();
                }
                if (_pendingImage != null)
                {
                    if (!_saveInFlight)
                        _pendingImage.Dispose();
                    _pendingImage = null;
                    _pendingRequest = null;
                    _pendingGeneration++;
                }
                if (_rootToolTip != null) _rootToolTip.Dispose();
                if (_reviewStrip != null)
                {
                    _reviewStrip.Dispose();
                    _reviewStrip = null;
                }
                _thumbCache.Dispose();
                _animations.Dispose();
                if (_titleToolTip != null) _titleToolTip.Dispose();
                if (_deviceToolTip != null) _deviceToolTip.Dispose();
                if (_deviceRowToolTip != null) _deviceRowToolTip.Dispose();
                if (_deviceRowMenu != null)
                {
                    _deviceRowMenu.Dispose();
                    _deviceRowMenu = null;
                }
                if (_usbSyncMenu != null)
                {
                    _usbSyncMenu.Dispose();
                    _usbSyncMenu = null;
                }
                if (_hotkeyManager != null)
                    _hotkeyManager.Dispose();
                if (_targetHoverTimer != null)
                {
                    _targetHoverTimer.Stop();
                    _targetHoverTimer.Dispose();
                    _targetHoverTimer = null;
                }
                if (_targetOverlay != null)
                {
                    _targetOverlay.Dispose();
                    _targetOverlay = null;
                }
                if (_folderMenu != null)
                {
                    _folderMenu.Dispose();
                    _folderMenu = null;
                }
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                    _trayIcon = null;
                }
                if (_trayMenu != null)
                {
                    _trayMenu.Dispose();
                    _trayMenu = null;
                }
                if (_ownedAppIcon != null)
                {
                    Icon = null;
                    _ownedAppIcon.Dispose();
                    _ownedAppIcon = null;
                }
                if (_credentialCountdownTimer != null)
                {
                    _credentialCountdownTimer.Stop();
                    _credentialCountdownTimer.Dispose();
                }
                if (_feedbackTimer != null) _feedbackTimer.Dispose();
                if (_dayRolloverTimer != null) _dayRolloverTimer.Dispose();
                if (_font18BoldMono != null) _font18BoldMono.Dispose();
                if (_font15Bold != null) _font15Bold.Dispose();
                if (_font13 != null) _font13.Dispose();
                if (_font13Bold != null) _font13Bold.Dispose();
                if (_font12 != null) _font12.Dispose();
                if (_font12Bold != null) _font12Bold.Dispose();
                if (_font11 != null) _font11.Dispose();
                if (_gearImage != null) _gearImage.Dispose();
                if (_gearHoverImage != null) _gearHoverImage.Dispose();
            }
            base.Dispose(disposing);
        }

        private static string FormatFullDate(DateTime date)
        {
            string[] weekdays = { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };
            return date.ToString("yyyy年M月d日 ") + weekdays[(int)date.DayOfWeek];
        }

        private static string ResolveProgressPath(ConfigStore store)
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
                return Path.Combine(Path.Combine(localAppData, "InspectionWidget"), "progress.json");
            string dir = store != null && !string.IsNullOrEmpty(store.AuthoritativePath)
                ? Path.GetDirectoryName(store.AuthoritativePath)
                : Path.GetTempPath();
            return Path.Combine(dir ?? Path.GetTempPath(), "progress.json");
        }

        public MainForm()
            : this(null, null, null, null, null)
        {
        }

        internal MainForm(
            ConfigStore store,
            InspectionProgressStore progressStore,
            IClock clock,
            IWindowPickHooks hooks,
            InspectionFolderNavigator folderNavigator)
        {
            _store = store ?? new ConfigStore();
            _clock = clock ?? new SystemClock();
            _folderNavigator = folderNavigator ?? new InspectionFolderNavigator();
            _stateMachine = new PanelStateMachine();
            _hooks = hooks ?? new HookManager();
            _hooks.ExternalClick += OnHookExternalClick;
            _hooks.CancelRequested += OnHookCancelRequested;
            _hooks.TimeoutElapsed += OnHookTimeoutElapsed;

            Text = "巡检助手";
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            // v1.0.2 口径改定（2026-11-03 用户实机反馈）：不再进任务栏，常驻系统托盘。
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = PanelBackColor;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;

            // 应用图标（v1.0.2）：与 exe 图标同源（嵌入资源），任务栏/Alt-Tab 不再是默认图标
            _ownedAppIcon = AppIcon.Load();
            if (_ownedAppIcon != null)
                Icon = _ownedAppIcon;

            LoadResult load = _store.Load();
            _config = load.Config != null ? load.Config : AppConfig.CreateDefault();
            _configRevision = load.Revision ?? string.Empty;
            _configWriteProtected = load.Kind == ConfigLoadKind.IoErrorKept;
            _configLoadError = load.Error;
            EnsureConfigLists();
            _progressStore = progressStore ?? new InspectionProgressStore(ResolveProgressPath(_store));
            _session = new InspectionSessionController(
                _clock, _stateMachine, _progressStore, _config, _folderNavigator);

            // 初始化按根目录隔离的受保护归属验证器（生产强制 DPAPI）、事务日志与协调器，并执行启动恢复与隐私同步（P0-01 / P0-04 / P0-05A / P0-06）
            _session.StateInvalidated += InvalidateTransientCaptureState;
            List<string> recoveryWarnings = RebindCaptureServicesForRoot(_config.RootPath, true, false);

            BuildStaticLayout();
            BuildTrayIcon();
            RebuildClipboardGuard();

            ApplyScaleAndRebuild(true, false);
            RestorePosition();
            LayoutSections();

            if (_configWriteProtected)
                ShowConfigLoadErrorFeedback();
            else if (load.Kind == ConfigLoadKind.CorruptBackedUp)
            {
                string msg = "配置损坏已备份并恢复默认：" + (load.BackupPath ?? "备份路径未知");
                if (_deviceListError != null)
                    msg += "；" + _deviceListError;
                else if (_session.HasProgressError)
                    msg += "；进度读取失败：" + _session.ProgressError;
                ShowPersistentFeedback(msg, ErrorColor);
            }
            else if (_deviceListError == null && _session.HasProgressError)
                ShowProgressErrorFeedback();
            else if (recoveryWarnings.Count > 0)
                ShowPersistentFeedback(recoveryWarnings[0], WarningColor);
            else if (!string.IsNullOrEmpty(_session.MigrationWarning))
                ShowFeedback(_session.MigrationWarning, false);

            _dayRolloverTimer = new Timer { Interval = 30000 };
            _dayRolloverTimer.Tick += OnDayRolloverTick;
            _dayRolloverTimer.Start();

            Shown += OnFirstShown;
            FormClosing += OnFormClosing;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_config == null)
                return;
            if (double.IsNaN(_appliedScaleFactor) || Math.Abs(ScaleFactor - _appliedScaleFactor) > 0.001)
            {
                ApplyScaleAndRebuild(true, true);
            }
            else
            {
                LayoutSections();
                RebindCredentialHotkeys();
            }
            if (!string.IsNullOrEmpty(_hotkeyWarning)
                && !_configWriteProtected
                && _deviceListError == null
                && (_session == null || !_session.HasProgressError))
            {
                ShowFeedback(_hotkeyWarning, true);
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (_hotkeyManager != null)
                _hotkeyManager.UnbindAll();
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_HOTKEY && _hotkeyManager != null)
            {
                int credIndex;
                if (_hotkeyManager.TryResolveHotkey(m.WParam.ToInt32(), out credIndex))
                {
                    OnCredentialHotkeyTriggered(credIndex);
                    return;
                }
            }
            base.WndProc(ref m);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            if (_config == null)
                return;
            ApplyScaleAndRebuild(true, true);
            if (_reviewStrip != null && !_reviewStrip.IsDisposed)
                _reviewStrip.UpdateMetrics(CurrentMetrics);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateWaitingHookSelfBounds();
        }

        protected override void OnLocationChanged(EventArgs e)
        {
            base.OnLocationChanged(e);
            UpdateWaitingHookSelfBounds();
        }

        private void ApplyScaleAndRebuild(bool rebuildDynamic, bool adjustPosition)
        {
            var retired = new List<IDisposable>();
            try
            {
                EnsureScaledFonts(retired);
                ApplyScaleToStaticLayout();
                if (rebuildDynamic)
                    RefreshConfigState();
                ClientSize = new Size(PanelWidthNow, ComputeCurrentHeight());
                if (adjustPosition)
                {
                    if (_config != null && (!_config.WindowLeft.HasValue || !_config.WindowTop.HasValue))
                        RestorePosition();
                    ClampToWorkingArea();
                }
                else
                {
                    LayoutSections();
                }
                _appliedScaleFactor = ScaleFactor;
            }
            finally
            {
                for (int i = 0; i < retired.Count; i++)
                    retired[i].Dispose();
            }
        }

        // ---------- 静态骨架 ----------

        private void BuildStaticLayout()
        {
            Font font15Bold = Font15Bold;
            Font font13 = Font13;
            Font font13Bold = Font13Bold;
            Font font12 = Font12;
            Font font12Bold = Font12Bold;
            Font font11 = Font11;

            // 标题栏：第 1 行应用标题 + 右上三图标按钮；第 2 行独立完整日期
            _titleBarPanel = new Panel
            {
                BackColor = PanelBackColor,
                Size = new Size(PanelLayout.SchemeBPanelWidth, PanelLayout.SchemeBHeaderHeight)
            };
            _titleBarPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(BorderSoftColor, 1f))
                {
                    e.Graphics.DrawLine(pen, 1, _titleBarPanel.Height - 1, _titleBarPanel.Width - 2, _titleBarPanel.Height - 1);
                }
            };
            var titleLabel = _titleLabel = new Label
            {
                Text = "巡检助手",
                Font = font15Bold,
                ForeColor = PrimaryTextColor,
                AutoSize = true,
                Location = new Point(SideMargin, 9)
            };
            var dateLabel = _dateLabel = new Label
            {
                Text = FormatFullDate(_clock.Now),
                Font = font12,
                ForeColor = SecondaryTextColor,
                AutoSize = true,
                Location = new Point(SideMargin, 31)
            };
            _titleToolTip = new ToolTip();
            _deviceToolTip = new ToolTip();
            _deviceRowToolTip = new ToolTip();
            _deviceRowMenu = new ContextMenuStrip();
            var settingsButton = _settingsButton = new Button
            {
                Text = string.Empty,
                Font = font13,
                ForeColor = SecondaryTextColor,
                FlatStyle = FlatStyle.Flat,
                BackColor = PanelBackColor,
                Cursor = Cursors.Hand,
                Size = new Size(PanelLayout.TitleBarButtonSize, PanelLayout.TitleBarButtonSize),
                Location = new Point(PanelLayout.TitleBarButtonX(PanelLayout.SchemeBPanelWidth, 2, 1.0), 8)
            };
            settingsButton.FlatAppearance.BorderSize = 0;
            settingsButton.FlatAppearance.MouseOverBackColor = SurfaceColor;
            settingsButton.MouseEnter += delegate
            {
                _settingsHovered = true;
                if (_gearHoverImage != null)
                    _settingsButton.Image = _gearHoverImage;
            };
            settingsButton.MouseLeave += delegate
            {
                _settingsHovered = false;
                if (_gearImage != null)
                    _settingsButton.Image = _gearImage;
            };
            settingsButton.Click += OnSettingsClicked;
            settingsButton.AccessibleName = "打开设置";
            _titleToolTip.SetToolTip(settingsButton, "设置");
            var minimizeButton = _minimizeButton = new Button
            {
                Text = string.Empty,
                Font = font13,
                ForeColor = SecondaryTextColor,
                FlatStyle = FlatStyle.Flat,
                BackColor = PanelBackColor,
                Cursor = Cursors.Hand,
                Size = new Size(PanelLayout.TitleBarButtonSize, PanelLayout.TitleBarButtonSize),
                Location = new Point(PanelLayout.TitleBarButtonX(PanelLayout.SchemeBPanelWidth, 1, 1.0), 8)
            };
            minimizeButton.FlatAppearance.BorderSize = 0;
            minimizeButton.FlatAppearance.MouseOverBackColor = SurfaceColor;
            minimizeButton.MouseEnter += delegate { _minimizeHovered = true; minimizeButton.Invalidate(); };
            minimizeButton.MouseLeave += delegate { _minimizeHovered = false; minimizeButton.Invalidate(); };
            minimizeButton.Paint += delegate(object sender, PaintEventArgs e)
            {
                var btn = (Button)sender;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int half = Math.Max(4, (int)Math.Round(5 * ScaleFactor));
                int cx = btn.Width / 2;
                int cy = btn.Height / 2 + 1;
                Color ink = _minimizeHovered ? PrimaryTextColor : SecondaryTextColor;
                using (var pen = new Pen(ink, Math.Max(1.4f, (float)(1.5 * ScaleFactor))))
                {
                    e.Graphics.DrawLine(pen, cx - half, cy, cx + half, cy);
                }
            };
            minimizeButton.Click += OnMinimizeClicked;
            minimizeButton.AccessibleName = "最小化到托盘";
            _titleToolTip.SetToolTip(minimizeButton, "最小化");
            var closeButton = _closeButton = new Button
            {
                Text = string.Empty,
                Font = font13,
                ForeColor = SecondaryTextColor,
                FlatStyle = FlatStyle.Flat,
                BackColor = PanelBackColor,
                Cursor = Cursors.Hand,
                Size = new Size(PanelLayout.TitleBarButtonSize, PanelLayout.TitleBarButtonSize),
                Location = new Point(PanelLayout.TitleBarButtonX(PanelLayout.SchemeBPanelWidth, 0, 1.0), 8)
            };
            closeButton.FlatAppearance.BorderSize = 0;
            closeButton.FlatAppearance.MouseOverBackColor = UiTheme.ErrorSoftColor;
            closeButton.MouseEnter += delegate { _closeHovered = true; closeButton.Invalidate(); };
            closeButton.MouseLeave += delegate { _closeHovered = false; closeButton.Invalidate(); };
            closeButton.Paint += delegate(object sender, PaintEventArgs e)
            {
                var btn = (Button)sender;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int half = Math.Max(4, (int)Math.Round(4.5 * ScaleFactor));
                int cx = btn.Width / 2;
                int cy = btn.Height / 2;
                Color ink = _closeHovered ? ErrorColor : SecondaryTextColor;
                using (var pen = new Pen(ink, Math.Max(1.4f, (float)(1.5 * ScaleFactor))))
                {
                    e.Graphics.DrawLine(pen, cx - half, cy - half, cx + half, cy + half);
                    e.Graphics.DrawLine(pen, cx + half, cy - half, cx - half, cy + half);
                }
            };
            closeButton.Click += delegate { Close(); };
            closeButton.AccessibleName = "退出巡检助手";
            _titleToolTip.SetToolTip(closeButton, "关闭");

            _titleBarPanel.Controls.Add(titleLabel);
            _titleBarPanel.Controls.Add(dateLabel);
            _titleBarPanel.Controls.Add(settingsButton);
            _titleBarPanel.Controls.Add(minimizeButton);
            _titleBarPanel.Controls.Add(closeButton);
            AttachDragHandlers(_titleBarPanel);
            AttachDragHandlers(titleLabel);
            AttachDragHandlers(dateLabel);
            Controls.Add(_titleBarPanel);

            _scrollHost = new Panel
            {
                BackColor = PanelBackColor,
                AutoScroll = true,
                Name = "ScrollableSections"
            };
            Controls.Add(_scrollHost);

            // 1. 快捷链接区
            _quickLinkHeaderPanel = new Panel { BackColor = PanelBackColor, Size = new Size(PanelLayout.SchemeBPanelWidth, 22) };
            _quickLinkHeaderLabel = new Label
            {
                Text = "快捷链接",
                Font = font12Bold,
                ForeColor = SecondaryTextColor,
                AutoSize = true,
                Location = new Point(SideMargin, 2)
            };
            _quickLinkSubLabel = new Label
            {
                Text = string.Empty,
                Font = font11,
                ForeColor = WeakTextColor,
                AutoSize = true,
                Visible = false,
                Location = new Point(PanelLayout.SchemeBPanelWidth - 82, 3)
            };
            _quickLinkHeaderPanel.Controls.Add(_quickLinkHeaderLabel);
            _quickLinkHeaderPanel.Controls.Add(_quickLinkSubLabel);
            _scrollHost.Controls.Add(_quickLinkHeaderPanel);

            _quickLinkZonePanel = new Panel { BackColor = PanelBackColor, Width = PanelLayout.SchemeBPanelWidth };
            _scrollHost.Controls.Add(_quickLinkZonePanel);

            // 2. 今日巡检计划卡（暖石板白底卡 + 3px 深石青左侧强调条 + 大号等宽计数 + 圆角胶囊进度条）
            _planCardPanel = new Panel
            {
                BackColor = CardBackColor,
                Width = PanelLayout.SchemeBPanelWidth - SideMargin * 2
            };
            _planCardPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                int w = _planCardPanel.Width;
                int h = _planCardPanel.Height;
                using (var pen = new Pen(BorderColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, w - 1, h - 1);
                }
                bool planEnabled = _session != null && _session.PlanModeEnabled;
                bool allDone = planEnabled && _session.Plan.TotalCount > 0 && _session.Plan.VisitedCount >= _session.Plan.TotalCount;
                Color barColor = !planEnabled ? BorderColor : (allDone ? SuccessColor : AccentColor);
                int barW = Math.Max(3, M(3));
                using (var barBrush = new SolidBrush(barColor))
                {
                    e.Graphics.FillRectangle(barBrush, 0, 0, barW, h);
                }
            };
            _planTitleLabel = new Label
            {
                Text = "今日巡检计划",
                Font = font12Bold,
                ForeColor = PrimaryTextColor,
                AutoSize = true
            };
            _planToggleButton = new CheckBox
            {
                Appearance = Appearance.Button,
                FlatStyle = FlatStyle.Flat,
                Text = "已关闭",
                Font = font11,
                AutoSize = false,
                UseCompatibleTextRendering = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand,
                AccessibleName = "开启或关闭今日巡检计划"
            };
            _planToggleButton.FlatAppearance.BorderSize = 1;
            _planToggleButton.Click += OnPlanToggleClicked;
            _planRecoveryButton = new Button
            {
                Text = "恢复进度",
                Font = font11,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = UiTheme.ErrorSoftColor,
                ForeColor = ErrorColor,
                Visible = false,
                Cursor = Cursors.Hand,
                AccessibleName = "恢复或重试巡检进度"
            };
            _planRecoveryButton.FlatAppearance.BorderColor = UiTheme.ErrorBorderColor;
            _planRecoveryButton.FlatAppearance.BorderSize = 1;
            _planRecoveryButton.Click += OnPlanRecoveryClicked;
            _planProgressLabel = new Label
            {
                Text = "已点过",
                Font = font12,
                ForeColor = SecondaryTextColor,
                AutoSize = true
            };
            _planCountLabel = new Label
            {
                Text = "0 / 0",
                Font = Font18BoldMono,
                ForeColor = PrimaryTextColor,
                AutoSize = true
            };
            _planTrackPanel = new Panel
            {
                BackColor = CardBackColor
            };
            _planTrackPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                int tw = _planTrackPanel.Width;
                int th = _planTrackPanel.Height;
                if (tw <= 0 || th <= 0) return;
                UiTheme.FillRoundedPill(e.Graphics, UiTheme.TrackBackColor, new Rectangle(0, 0, tw, th));
                int total = _session.Plan.TotalCount;
                int visited = _session.Plan.VisitedCount;
                if (total > 0 && _animatedPlanRatio > 0.001)
                {
                    int fillW = (int)Math.Round(tw * Math.Min(1.0, _animatedPlanRatio));
                    if (fillW < th) fillW = Math.Min(tw, th);
                    Color fillColor = visited >= total ? SuccessColor : AccentColor;
                    UiTheme.FillRoundedPill(e.Graphics, fillColor, new Rectangle(0, 0, fillW, th));
                }
            };
            _planFillPanel = new Panel
            {
                BackColor = AccentColor,
                Visible = false,
                Location = new Point(0, 0)
            };
            _planTrackPanel.Controls.Add(_planFillPanel);

            _planActionPanel = new Panel { BackColor = CardBackColor };
            _showVisitedButton = new Button
            {
                Text = "查看已点过",
                Font = font11,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = PanelBackColor,
                ForeColor = SecondaryTextColor,
                Cursor = Cursors.Hand,
                AccessibleName = "切换显示已点过设备"
            };
            _showVisitedButton.FlatAppearance.BorderColor = BorderColor;
            _showVisitedButton.FlatAppearance.BorderSize = 1;
            _showVisitedButton.FlatAppearance.MouseOverBackColor = SurfaceColor;
            _showVisitedButton.Click += OnToggleShowVisitedClicked;

            _resetRoundButton = new Button
            {
                Text = "重置本轮",
                Font = font11,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = PanelBackColor,
                ForeColor = ErrorColor,
                Cursor = Cursors.Hand,
                AccessibleName = "重置本轮巡检进度"
            };
            _resetRoundButton.FlatAppearance.BorderColor = UiTheme.ErrorBorderColor;
            _resetRoundButton.FlatAppearance.BorderSize = 1;
            _resetRoundButton.FlatAppearance.MouseOverBackColor = UiTheme.ErrorSoftColor;
            _resetRoundButton.Click += OnResetRoundClicked;

            _planActionPanel.Controls.Add(_showVisitedButton);
            _planActionPanel.Controls.Add(_resetRoundButton);

            _planDisabledHintLabel = new Label
            {
                Text = string.Empty,
                Font = font11,
                ForeColor = SecondaryTextColor,
                AutoSize = false,
                Visible = false
            };

            _planCardPanel.Controls.Add(_planTitleLabel);
            _planCardPanel.Controls.Add(_planRecoveryButton);
            _planCardPanel.Controls.Add(_planToggleButton);
            _planCardPanel.Controls.Add(_planProgressLabel);
            _planCardPanel.Controls.Add(_planCountLabel);
            _planCardPanel.Controls.Add(_planTrackPanel);
            _planCardPanel.Controls.Add(_planActionPanel);
            _planCardPanel.Controls.Add(_planDisabledHintLabel);
            _scrollHost.Controls.Add(_planCardPanel);

            // 当前焦点任务区（连续巡检流，P0-03）：自动聚焦当前未点与下一台预览
            BuildFocusTaskCard(font11, font12, font12Bold, font13Bold);
            _scrollHost.Controls.Add(_focusCardPanel);

            // 3. 凭据区（整行点击折叠，两列快捷复制）
            _credentialHeaderPanel = new Panel { BackColor = PanelBackColor, Size = new Size(PanelLayout.SchemeBPanelWidth, 22) };
            var credentialHeaderLabel = _credentialHeaderLabel = new Label
            {
                Text = "凭据",
                Font = font12Bold,
                ForeColor = SecondaryTextColor,
                AutoSize = true,
                Location = new Point(SideMargin, 2)
            };
            _credentialSubLabel = new Label
            {
                Text = string.Empty,
                Font = font11,
                ForeColor = WeakTextColor,
                AutoSize = true
            };
            _credentialArrowLabel = new Label
            {
                Text = string.Empty,
                AutoSize = false,
                Size = new Size(14, 14),
                Cursor = Cursors.Hand
            };
            _credentialArrowLabel.Paint += delegate(object sender, PaintEventArgs e)
            {
                var lbl = (Label)sender;
                PaintCollapseChevron(e.Graphics, lbl.Width, lbl.Height, WeakTextColor,
                    _config != null && _config.IsCredentialCollapsed);
            };
            _credentialHeaderPanel.Controls.Add(credentialHeaderLabel);
            _credentialHeaderPanel.Controls.Add(_credentialSubLabel);
            _credentialHeaderPanel.Controls.Add(_credentialArrowLabel);
            _credentialHeaderPanel.Click += OnCredentialHeaderClicked;
            credentialHeaderLabel.Click += OnCredentialHeaderClicked;
            _credentialSubLabel.Click += OnCredentialHeaderClicked;
            _credentialArrowLabel.Click += OnCredentialHeaderClicked;
            _scrollHost.Controls.Add(_credentialHeaderPanel);

            _credentialZonePanel = new Panel { BackColor = PanelBackColor, Width = PanelLayout.SchemeBPanelWidth };
            _scrollHost.Controls.Add(_credentialZonePanel);

            // 4. 截图设备区（整行点击折叠）
            var deviceHeaderPanel = _deviceHeaderPanel = new Panel { BackColor = PanelBackColor, Size = new Size(PanelLayout.SchemeBPanelWidth, 22) };
            _deviceHeaderLabel = new Label
            {
                Text = "截图设备",
                Font = font12Bold,
                ForeColor = SecondaryTextColor,
                AutoSize = true,
                Location = new Point(SideMargin, 2)
            };
            _deviceSubLabel = new Label
            {
                Text = string.Empty,
                Font = font11,
                ForeColor = WeakTextColor,
                AutoSize = true
            };
            _deviceArrowLabel = new Label
            {
                Text = string.Empty,
                AutoSize = false,
                Size = new Size(14, 14),
                Cursor = Cursors.Hand
            };
            _deviceArrowLabel.Paint += delegate(object sender, PaintEventArgs e)
            {
                var lbl = (Label)sender;
                PaintCollapseChevron(e.Graphics, lbl.Width, lbl.Height, WeakTextColor,
                    _config != null && _config.IsDeviceCollapsed);
            };
            deviceHeaderPanel.Controls.Add(_deviceHeaderLabel);
            deviceHeaderPanel.Controls.Add(_deviceSubLabel);
            deviceHeaderPanel.Controls.Add(_deviceArrowLabel);
            deviceHeaderPanel.Click += OnDeviceHeaderClicked;
            _deviceHeaderLabel.Click += OnDeviceHeaderClicked;
            _deviceSubLabel.Click += OnDeviceHeaderClicked;
            _deviceArrowLabel.Click += OnDeviceHeaderClicked;
            deviceHeaderPanel.Name = "DeviceHeaderPanel";
            _scrollHost.Controls.Add(deviceHeaderPanel);

            _deviceZonePanel = new Panel { BackColor = PanelBackColor, Width = PanelLayout.SchemeBPanelWidth };
            _scrollHost.Controls.Add(_deviceZonePanel);

            // 底部固定区：反馈行 + 主操作「打开巡检文件夹」按钮 + 路径行
            var bottomPanel = _bottomPanel = new Panel
            {
                BackColor = CardBackColor,
                Size = new Size(PanelLayout.SchemeBPanelWidth, PanelLayout.SchemeBFooterHeight)
            };
            bottomPanel.Name = "BottomPanel";
            bottomPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(BorderColor, 1f))
                {
                    e.Graphics.DrawLine(pen, 1, 0, bottomPanel.Width - 2, 0);
                }
            };
            _feedbackLabel = new Label
            {
                Font = font12,
                ForeColor = SecondaryTextColor,
                BackColor = CardBackColor,
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _feedbackLabel.Click += OnFeedbackLabelClicked;

            _usbSyncButton = new Button
            {
                Text = "从 U盘同步",
                Font = font12,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = SurfaceColor,
                ForeColor = PrimaryTextColor,
                Padding = new Padding(M(16), 0, 0, 0),
                Cursor = Cursors.Hand,
                AccessibleName = "从U盘目录增量同步今日巡检文件"
            };
            _usbSyncButton.FlatAppearance.BorderColor = UiTheme.ControlBorderColor;
            _usbSyncButton.FlatAppearance.BorderSize = 1;
            _usbSyncButton.FlatAppearance.MouseOverBackColor = UiTheme.NavHoverBackColor;
            _usbSyncButton.Paint += delegate(object sender, PaintEventArgs e)
            {
                var btn = (Button)sender;
                int s = Math.Max(12, M(14));
                VectorIcons.Draw(e.Graphics, VectorIconKind.Usb,
                    new Rectangle(M(8), (btn.Height - s) / 2, s, s), SecondaryTextColor, 1.5f);
            };
            _usbSyncButton.Click += OnUsbSyncClicked;
            _usbSyncMenu = new ContextMenuStrip();
            var setUsbItem = new ToolStripMenuItem("设置 U盘目录…");
            setUsbItem.Click += delegate { PromptAndSaveUsbRootPath(false); };
            var clearUsbItem = new ToolStripMenuItem("清除 U盘目录");
            clearUsbItem.Click += delegate { ClearUsbRootPathFromMain(); };
            _usbSyncMenu.Items.Add(setUsbItem);
            _usbSyncMenu.Items.Add(clearUsbItem);
            _usbSyncButton.ContextMenuStrip = _usbSyncMenu;

            _exportZipButton = new Button
            {
                Text = "打包今日截图",
                Font = font12,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = SurfaceColor,
                ForeColor = PrimaryTextColor,
                Padding = new Padding(M(16), 0, 0, 0),
                Cursor = Cursors.Hand,
                AccessibleName = "预览并打包今日已核验截图为 ZIP"
            };
            _exportZipButton.FlatAppearance.BorderColor = UiTheme.ControlBorderColor;
            _exportZipButton.FlatAppearance.BorderSize = 1;
            _exportZipButton.FlatAppearance.MouseOverBackColor = UiTheme.NavHoverBackColor;
            _exportZipButton.Paint += delegate(object sender, PaintEventArgs e)
            {
                var btn = (Button)sender;
                int s = Math.Max(12, M(14));
                VectorIcons.Draw(e.Graphics, VectorIconKind.Zip,
                    new Rectangle(M(8), (btn.Height - s) / 2, s, s), AccentColor, 1.5f);
            };
            _exportZipButton.Click += OnExportZipClicked;

            _openFolderButton = new Button
            {
                Text = "打开巡检文件夹",
                Font = font13Bold,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = AccentColor,
                ForeColor = Color.White,
                Padding = new Padding(M(22), 0, M(26), 0),
                Cursor = Cursors.Hand,
                AccessibleName = "打开巡检文件夹"
            };
            _openFolderButton.FlatAppearance.BorderSize = 0;
            _openFolderButton.FlatAppearance.MouseOverBackColor = UiTheme.AccentHoverColor;
            _openFolderButton.Paint += delegate(object sender, PaintEventArgs e)
            {
                var btn = (Button)sender;
                PaintFolderOrExternalIcon(e.Graphics, btn.Width, btn.Height, Color.White, _configWriteProtected);
            };
            _openFolderButton.Click += OnRootLabelClicked;

            _rootToolTip = new ToolTip();
            _rootLabel = new Label
            {
                Font = font11,
                ForeColor = WeakTextColor,
                BackColor = CardBackColor,
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Cursor = Cursors.Hand
            };
            _rootLabel.Click += OnRootLabelClicked;
            bottomPanel.Controls.Add(_feedbackLabel);
            bottomPanel.Controls.Add(_usbSyncButton);
            bottomPanel.Controls.Add(_exportZipButton);
            bottomPanel.Controls.Add(_openFolderButton);
            bottomPanel.Controls.Add(_rootLabel);
            _reviewStrip = new ReviewStrip(CurrentMetrics);
            _reviewStrip.AttachAnimationScheduler(_animations);
            _reviewStrip.ViewRequested += OpenSavedImageFile;
            _reviewStrip.RecaptureRequested += BeginRecaptureForDevice;
            _reviewStrip.UnmarkRequested += OnUnmarkDeviceClicked;
            _reviewStrip.Dismissed += delegate { LayoutSections(); };
            Controls.Add(_reviewStrip);
            Controls.Add(bottomPanel);

            _feedbackTimer = new Timer { Interval = 2000 };
            _feedbackTimer.Tick += delegate
            {
                _feedbackTimer.Stop();
                if (_feedbackPersistent)
                    return;
                if (!RestorePersistentFeedbackIfNeeded())
                    _feedbackLabel.Text = string.Empty;
            };
            _credentialCountdownTimer = new Timer { Interval = 1000 };
            _credentialCountdownTimer.Tick += OnCredentialCountdownTick;
        }

        // ---------- 布局 ----------

        private void ApplyScaleToStaticLayout()
        {
            int w = PanelWidthNow;
            int margin = M(SideMargin);
            int fullContent = w - margin * 2;

            _titleBarPanel.Size = new Size(w, M(PanelLayout.SchemeBHeaderHeight));
            _titleLabel.Font = Font15Bold;
            _titleLabel.Location = new Point(margin, M(9));
            _dateLabel.Font = Font12;
            _dateLabel.Text = FormatFullDate(_clock.Now);
            _dateLabel.Location = new Point(margin, M(31));
            ApplySettingsButtonVisual();
            int btnSize = M(PanelLayout.TitleBarButtonSize);
            int btnTop = M(8);
            _settingsButton.Size = new Size(btnSize, btnSize);
            _settingsButton.Location = new Point(PanelLayout.TitleBarButtonX(w, 2, ScaleFactor), btnTop);
            _minimizeButton.Font = Font13;
            _minimizeButton.Size = new Size(btnSize, btnSize);
            _minimizeButton.Location = new Point(PanelLayout.TitleBarButtonX(w, 1, ScaleFactor), btnTop);
            _closeButton.Font = Font13;
            _closeButton.Size = new Size(btnSize, btnSize);
            _closeButton.Location = new Point(PanelLayout.TitleBarButtonX(w, 0, ScaleFactor), btnTop);

            _quickLinkHeaderLabel.Font = Font12Bold;
            _quickLinkSubLabel.Font = Font11;
            _planTitleLabel.Font = Font12Bold;
            _planRecoveryButton.Font = Font11;
            _planToggleButton.Font = Font11;
            _planProgressLabel.Font = Font12;
            _planCountLabel.Font = Font18BoldMono;
            _showVisitedButton.Font = Font11;
            _resetRoundButton.Font = Font11;
            _planDisabledHintLabel.Font = Font11;

            _credentialHeaderLabel.Font = Font12Bold;
            _credentialSubLabel.Font = Font11;
            _credentialArrowLabel.Size = new Size(M(14), M(14));
            _deviceHeaderLabel.Font = Font12Bold;
            _deviceSubLabel.Font = Font11;
            _deviceArrowLabel.Size = new Size(M(14), M(14));

            _bottomPanel.Size = new Size(w, M(PanelLayout.SchemeBFooterHeight));
            _feedbackLabel.Font = Font12;
            _feedbackLabel.Size = new Size(fullContent, M(22));
            _feedbackLabel.Location = new Point(margin, M(6));

            WindowMetrics metrics = CurrentMetrics;
            int actionRowY = M(32);
            int gap = M(6);
            int usbMinW = TextMetrics.MeasureButtonSize("从 U盘同步", Font12, metrics, true, 1, M(16), 0).Width;
            int zipMinW = TextMetrics.MeasureButtonSize("打包今日截图", Font12, metrics, true, 1, M(16), 0).Width;
            int actionRowH = Math.Max(metrics.CompactButtonHeight,
                Math.Max(
                    TextMetrics.MeasureButtonSize("从 U盘同步", Font12, metrics, true, 1, M(16), 0).Height,
                    TextMetrics.MeasureButtonSize("打包今日截图", Font12, metrics, true, 1, M(16), 0).Height));
            int halfW = Math.Max(M(80), (fullContent - gap) / 2);
            int rightW = Math.Max(M(80), fullContent - gap - halfW);

            _usbSyncButton.Font = Font12;
            _usbSyncButton.Padding = new Padding(M(16), 0, 0, 0);
            _exportZipButton.Font = Font12;
            _exportZipButton.Padding = new Padding(M(16), 0, 0, 0);

            int openRowY;
            if (halfW >= usbMinW && rightW >= zipMinW)
            {
                _usbSyncButton.Bounds = new Rectangle(margin, actionRowY, halfW, actionRowH);
                _exportZipButton.Bounds = new Rectangle(margin + halfW + gap, actionRowY, rightW, actionRowH);
                openRowY = actionRowY + actionRowH + M(6);
            }
            else
            {
                _usbSyncButton.Bounds = new Rectangle(margin, actionRowY, fullContent, actionRowH);
                _exportZipButton.Bounds = new Rectangle(margin, actionRowY + actionRowH + gap, fullContent, actionRowH);
                openRowY = _exportZipButton.Bottom + M(6);
            }

            int openRowH = Math.Max(metrics.StandardButtonHeight, TextMetrics.MeasureButtonSize("打开巡检文件夹", Font13Bold, metrics, false, 0, M(22), M(26)).Height);
            _openFolderButton.Font = Font13Bold;
            _openFolderButton.Size = new Size(fullContent, openRowH);
            _openFolderButton.Padding = new Padding(M(22), 0, M(26), 0);
            _openFolderButton.Location = new Point(margin, openRowY);
            _rootLabel.Font = Font11;
            _rootLabel.Size = new Size(fullContent, M(18));
            _rootLabel.Location = new Point(margin, openRowY + openRowH + M(4));
            int footerH = Math.Max(M(PanelLayout.SchemeBFooterHeight), _rootLabel.Bottom + M(6));
            _bottomPanel.Size = new Size(w, footerH);
        }

        private PlanCardLayoutResult ComputePlanCardLayout(int cardWidth)
        {
            WindowMetrics metrics = CurrentMetrics;
            bool enabled = _session != null && _session.PlanModeEnabled;
            bool showRecovery = _session != null && _session.HasProgressError;
            bool showVisited = enabled && _session.HideVisitedDevices;

            Size titleSz = TextMetrics.MeasureSingleLine("今日巡检计划", Font12Bold);
            Size toggleSz = TextMetrics.MeasureLongestButtonSize(
                new[] { "已开启", "已关闭" }, Font11, metrics, true);
            Size recoverySz = TextMetrics.MeasureLongestButtonSize(
                new[] { "恢复进度", "重试保存" }, Font11, metrics, true);
            Size progressSz = TextMetrics.MeasureSingleLine("已点过", Font12);
            string countText = _planCountLabel != null ? _planCountLabel.Text : "0 / 0";
            Size countSz = TextMetrics.MeasureSingleLine(countText, Font18BoldMono);
            Size showVisitedSz = TextMetrics.MeasureLongestButtonSize(
                new[] { "查看已点过", "只看未点过" }, Font11, metrics, true);
            Size resetSz = TextMetrics.MeasureButtonSize("重置本轮", Font11, metrics, true);

            return PlanCardLayout.Compute(new PlanCardLayoutInput
            {
                CardWidth = cardWidth,
                PlanModeEnabled = enabled,
                ShowRecoveryButton = showRecovery,
                ShowVisitedButton = showVisited,
                TitleSize = titleSz,
                ToggleSize = toggleSz,
                RecoverySize = recoverySz,
                ProgressLabelSize = progressSz,
                CountLabelSize = countSz,
                ShowVisitedSize = showVisitedSz,
                ResetSize = resetSz
            }, metrics);
        }

        private int ComputePlanCardHeight()
        {
            return ComputePlanCardLayout(ContentWidthNow).CardHeight;
        }

        private int ComputePlanCardHeight(int cardWidth)
        {
            return ComputePlanCardLayout(cardWidth).CardHeight;
        }

        private void InitializeTransactionServices()
        {
            RebindCaptureServicesForRoot(_config != null ? _config.RootPath : null, false, false);
        }

        /// <summary>
        /// P0-05A 单一权威换根重建入口：由启动初始化、OnFirstShown 首次选根、设置换根、配置重读统一调用。
        /// 1) 按新规范根目录重建归属验证器、事务日志与协调器（空根不落盘 roots/default）；
        /// 2) 若存在历史 roots/default 孤立账本/日志，仅安全迁移经核验确属新根的合法项；
        /// 3) 重新绑定协调器并按需重载最新进度；
        /// 4) 立即对目标根执行启动故障恢复（RecoverOnStartup）并叠加持久化冻结清单；
        /// 5) 同步 PrivacyMode 属性（触发缓存清理）。
        /// </summary>
        private List<string> RebindCaptureServicesForRoot(string rootPath, bool syncPrivacy)
        {
            return RebindCaptureServicesForRoot(rootPath, syncPrivacy, true);
        }

        private List<string> RebindCaptureServicesForRoot(string rootPath, bool syncPrivacy, bool reloadProgress)
        {
            var warnings = new List<string>();
            string appDataDir = Path.GetDirectoryName(_progressStore.Path) ?? Path.GetTempPath();
            bool hasRoot = !string.IsNullOrWhiteSpace(rootPath);
            string isolatedDir = hasRoot
                ? CaptureDirectoryLock.BuildIsolatedMetadataDir(appDataDir, rootPath)
                : Path.Combine(appDataDir, "roots", "default");
            if (hasRoot)
                Directory.CreateDirectory(isolatedDir);

            ICredentialProtector txProtector = _protector ?? new DpapiProtector();
            _ownedVerifier = new OwnedFileVerifier(Path.Combine(isolatedDir, "ownership.ledger.dat"), txProtector);
            _txStore = new CaptureTransactionStore(Path.Combine(isolatedDir, "capture-tx.journal.json"), _ownedVerifier, _clock);
            _coordinator = new CaptureCoordinator(_txStore, _clock);
            _coordinator.ActiveRootPath = rootPath;

            if (hasRoot)
            {
                string migWarn = TryMigrateLegacyDefaultArtifacts(appDataDir, isolatedDir, rootPath, txProtector);
                if (!string.IsNullOrEmpty(migWarn))
                    warnings.Add(migWarn);
            }

            if (_session != null)
            {
                _session.AttachCoordinator(_coordinator);
                if (reloadProgress)
                {
                    string reloadErr;
                    if (!_session.RetryLoadProgress(out reloadErr) && !string.IsNullOrEmpty(reloadErr))
                        warnings.Add(reloadErr);
                }
            }

            if (hasRoot)
            {
                List<string> recWarnings = _coordinator.RunRecoveryOnStartup(rootPath);
                if (recWarnings != null && recWarnings.Count > 0)
                    warnings.AddRange(recWarnings);
            }

            if (syncPrivacy && _config != null)
                PrivacyMode = _config.PrivacyMode;

            return warnings;
        }

        private string TryMigrateLegacyDefaultArtifacts(
            string appDataDir,
            string targetIsolatedDir,
            string targetRootPath,
            ICredentialProtector protector)
        {
            string defaultDir = Path.Combine(appDataDir, "roots", "default");
            if (!Directory.Exists(defaultDir))
                return null;
            if (string.Equals(
                CaptureDirectoryLock.NormalizeScopeKey(defaultDir),
                CaptureDirectoryLock.NormalizeScopeKey(targetIsolatedDir),
                StringComparison.Ordinal))
            {
                return null;
            }

            string warn = null;
            string defaultLedger = Path.Combine(defaultDir, "ownership.ledger.dat");
            if (File.Exists(defaultLedger))
            {
                var sourceVerifier = new OwnedFileVerifier(defaultLedger, protector);
                int skipped;
                string migErr;
                _ownedVerifier.MigrateVerifiedEntriesFrom(sourceVerifier, targetRootPath, out skipped, out migErr);
                if (!string.IsNullOrEmpty(migErr))
                    warn = "历史默认账本迁移提示：" + migErr;
            }

            string defaultJournal = Path.Combine(defaultDir, "capture-tx.journal.json");
            if (File.Exists(defaultJournal))
            {
                string jErr;
                _txStore.MigrateScopedItemsFrom(defaultJournal, targetRootPath, out jErr);
                if (!string.IsNullOrEmpty(jErr))
                    warn = string.IsNullOrEmpty(warn) ? ("历史默认事务日志迁移提示：" + jErr) : (warn + "；" + jErr);
            }
            return warn;
        }

        private void InvalidateTransientCaptureState()
        {
            _lastSavedDevice = null;
            _lastSavedPath = null;
            _lastSavedDate = default(DateTime);
            _lastSavedCaptureId = null;
            _lastSavedRevision = 0;
            _recaptureModeActive = false;
            _recaptureTarget = null;
            _thumbCache.Clear();
            if (_reviewStrip != null && !_reviewStrip.IsDisposed && _reviewStrip.Visible)
                _reviewStrip.Dismiss();
        }

        private Size MeasureSingleLineCached(string key, string text, Font font)
        {
            double s = ScaleFactor;
            if (Math.Abs(_textMeasureCacheScale - s) > 0.0005)
            {
                _textMeasureCache.Clear();
                _textMeasureCacheScale = s;
            }
            string fontSig = font != null
                ? (font.FontFamily.Name + ":" + (int)font.Style + ":" + font.Size.ToString("F2"))
                : "null";
            string cacheKey = key + "|" + fontSig + "|" + (text ?? string.Empty);
            Size cached;
            if (_textMeasureCache.TryGetValue(cacheKey, out cached))
                return cached;
            if (_textMeasureCache.Count >= TextMeasureCacheMaxEntries)
                _textMeasureCache.Clear();
            cached = TextMetrics.MeasureSingleLine(text, font);
            _textMeasureCache[cacheKey] = cached;
            return cached;
        }

        private sealed class ButtonGridLayoutPlan
        {
            public bool SingleColumn;
            public int RowHeight;
            public int TotalHeight;
            public int ColWidth;
            public int RightColWidth;
        }

        /// <summary>单双列按钮网格单一布局测量源（P1-01）：测量高度与实际排版共用此结果。</summary>
        private ButtonGridLayoutPlan MeasureButtonGridLayout(List<Control> items, int innerWidth, int baseRowHeight, int gap)
        {
            var plan = new ButtonGridLayoutPlan();
            if (items == null || items.Count == 0)
            {
                plan.RowHeight = baseRowHeight;
                plan.TotalHeight = 0;
                return plan;
            }
            if (items.Count == 1 && !(items[0] is Button))
            {
                plan.RowHeight = baseRowHeight;
                plan.TotalHeight = baseRowHeight;
                plan.ColWidth = innerWidth;
                plan.RightColWidth = innerWidth;
                return plan;
            }

            WindowMetrics metrics = CurrentMetrics;
            int colW = Math.Max(M(60), (innerWidth - gap) / 2);
            int rightColW = Math.Max(M(60), innerWidth - gap - colW);
            bool singleColumn = false;
            int minH = Math.Max(baseRowHeight, metrics.CompactButtonHeight);
            int reserveRight = M(20);
            int extraLeft = M(4);

            for (int i = 0; i < items.Count; i++)
            {
                var btn = items[i] as Button;
                if (btn != null)
                {
                    btn.UseCompatibleTextRendering = false;
                    Size textSz = MeasureSingleLineCached(btn.Font.Size.ToString("F1"), btn.Text ?? string.Empty, btn.Font);
                    int neededW = textSz.Width + metrics.ButtonPaddingX * 2 + 2 + WindowMetrics.ButtonFocusReserve + extraLeft + reserveRight;
                    int neededH = Math.Max(metrics.CompactButtonHeight, textSz.Height + metrics.ButtonPaddingY * 2 + 2);
                    if (neededH > minH) minH = neededH;
                    // P1-01：只要按钮宽度超过单列列宽，即使超过整行可用宽度也必须切换单列，严禁卡死在双列！
                    if (neededW > colW)
                        singleColumn = true;
                }
            }

            plan.SingleColumn = singleColumn;
            plan.RowHeight = minH;
            plan.ColWidth = colW;
            plan.RightColWidth = rightColW;
            int rows = singleColumn ? items.Count : (items.Count + 1) / 2;
            plan.TotalHeight = rows * minH + Math.Max(0, rows - 1) * gap;
            return plan;
        }

        private int ComputeQuickLinksHeight()
        {
            return ComputeQuickLinksHeight(ContentWidthNow);
        }

        private int ComputeQuickLinksHeight(int innerWidth)
        {
            int enabledCount = CountEnabledQuickLinks();
            if (enabledCount <= 0)
                return M(34);
            if (_quickLinkControls.Count > 0)
            {
                return MeasureButtonGridLayout(_quickLinkControls, innerWidth,
                    M(PanelLayout.SchemeBQuickLinkHeight), M(PanelLayout.SchemeBQuickLinkGap)).TotalHeight;
            }
            int rows = (enabledCount + 1) / 2;
            return rows * M(PanelLayout.SchemeBQuickLinkHeight)
                + (rows - 1) * M(PanelLayout.SchemeBQuickLinkGap);
        }

        private int ComputeCredentialsZoneHeight()
        {
            return ComputeCredentialsZoneHeight(ContentWidthNow);
        }

        private int ComputeCredentialsZoneHeight(int innerWidth)
        {
            if (_config != null && _config.IsCredentialCollapsed)
                return 0;
            int count = _config != null && _config.Credentials != null ? _config.Credentials.Count : 0;
            if (count <= 0)
                return M(34);
            if (_credentialControls.Count > 0)
            {
                return MeasureButtonGridLayout(_credentialControls, innerWidth,
                    M(PanelLayout.SchemeBCredentialHeight), M(PanelLayout.SchemeBCredentialGap)).TotalHeight;
            }
            int rows = (count + 1) / 2;
            return rows * M(PanelLayout.SchemeBCredentialHeight)
                + (rows - 1) * M(PanelLayout.SchemeBCredentialGap);
        }

        private int ComputeDevicesZoneHeight()
        {
            return ComputeDevicesZoneHeight(ContentWidthNow);
        }

        private int ComputeDevicesZoneHeight(int innerWidth)
        {
            if (_config != null && _config.IsDeviceCollapsed)
                return 0;
            int count = _deviceDisplay != null ? _deviceDisplay.Items.Count : 0;
            if (count <= 0)
            {
                return _deviceDisplay != null && _deviceDisplay.EmptyKind == DeviceListEmptyKind.NoDevicesConfigured
                    ? M(58)
                    : M(46);
            }
            int gap = M(PanelLayout.SchemeBDeviceRowGap);
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                DeviceRowLayoutResult rowLayout = ComputeDeviceRowLayout(innerWidth, _deviceDisplay.Items[i].Visited);
                total += rowLayout.RowHeight;
                if (i < count - 1) total += gap;
            }
            return total;
        }

        private DeviceRowLayoutResult ComputeDeviceRowLayout(int rowWidth, bool showUnmark)
        {
            WindowMetrics metrics = CurrentMetrics;
            int baseRowH = Math.Max(M(PanelLayout.SchemeBDeviceRowHeight), metrics.CompactButtonHeight + M(8));
            Size unmarkSz = TextMetrics.MeasureButtonSize("恢复未点", Font11, metrics, true);
            Size statusSz = TextMetrics.MeasureLongestButtonSize(
                new[] { "待截图", "已点过", "等待选窗", "截图中" }, Font11, metrics, true, 0);
            int nameH = TextMetrics.MeasureSingleLine("设备名称", Font13Bold).Height;
            return DeviceRowLayout.Compute(rowWidth, baseRowH, metrics, showUnmark, unmarkSz, new Size(statusSz.Width, nameH), nameH);
        }

        private int ComputeScrollContentHeight()
        {
            return ComputeScrollContentHeight(ContentWidthNow);
        }

        private int ComputeScrollContentHeight(int innerWidth)
        {
            int headerH = M(22);
            int quickH = ComputeQuickLinksHeight(innerWidth);
            int planH = ComputePlanCardHeight(innerWidth);
            int focusH = ComputeFocusTaskCardHeight(innerWidth);
            int credH = ComputeCredentialsZoneHeight(innerWidth);
            int devH = ComputeDevicesZoneHeight(innerWidth);

            int y = M(8);
            y += headerH + M(4) + quickH + M(10);
            y += planH + (focusH > 0 ? M(8) + focusH : 0) + M(10);
            y += headerH + (credH > 0 ? M(4) + credH : 0) + M(10);
            y += headerH + (devH > 0 ? M(4) + devH : 0) + M(10);
            return y;
        }

        private int ComputeCurrentHeight()
        {
            int bottomHeight = _bottomPanel != null && _bottomPanel.Height > 0
                ? _bottomPanel.Height
                : M(PanelLayout.SchemeBFooterHeight);
            int stripH = (_reviewStrip != null && _reviewStrip.Visible)
                ? _reviewStrip.ComputeDesiredHeight(PanelWidthNow)
                : 0;
            int natural = M(PanelLayout.SchemeBHeaderHeight)
                + ComputeScrollContentHeight(ContentWidthNow)
                + stripH
                + bottomHeight;
            int workingHeight = Screen.FromControl(this).WorkingArea.Height;
            return PanelLayout.ClampHeight(natural, workingHeight, M(8));
        }

        /// <summary>标题与底栏固定；中间内容放入滚动宿主并随可用宽度自动对齐（无横向滚动条）。</summary>
        private void LayoutSections()
        {
            int w = PanelWidthNow;
            int titleHeight = M(PanelLayout.SchemeBHeaderHeight);
            int bottomHeight = _bottomPanel != null && _bottomPanel.Height > 0
                ? _bottomPanel.Height
                : M(PanelLayout.SchemeBFooterHeight);
            int stripH = (_reviewStrip != null && _reviewStrip.Visible)
                ? _reviewStrip.ComputeDesiredHeight(w)
                : 0;
            int scrollHeight = Math.Max(0, ClientSize.Height - titleHeight - bottomHeight - stripH);
            int margin = M(SideMargin);
            int probeInnerW = Math.Max(M(180), w - margin * 2);
            int totalContentHeight = ComputeScrollContentHeight(probeInnerW);
            bool needsVScroll = totalContentHeight > scrollHeight;
            int hostWidth = w - (needsVScroll ? SystemInformation.VerticalScrollBarWidth : 0);
            int innerWidth = Math.Max(M(180), hostWidth - margin * 2);

            _titleBarPanel.Location = new Point(0, 0);
            int y = M(8);
            int headerH = M(22);

            int quickHeaderY = y;
            _quickLinkHeaderPanel.Size = new Size(hostWidth, headerH);
            _quickLinkHeaderLabel.Location = new Point(margin, M(2));
            _quickLinkSubLabel.Location = new Point(Math.Max(margin, hostWidth - margin - _quickLinkSubLabel.Width), M(3));
            y += headerH + M(4);

            int quickH = ComputeQuickLinksHeight(innerWidth);
            int quickZoneY = y;
            _quickLinkZonePanel.Size = new Size(hostWidth, quickH);
            LayoutTwoColumnControls(_quickLinkControls, _quickLinkZonePanel, innerWidth,
                M(PanelLayout.SchemeBQuickLinkHeight), M(PanelLayout.SchemeBQuickLinkGap));
            y += quickH + M(10);

            PlanCardLayoutResult planLayout = ComputePlanCardLayout(innerWidth);
            int planH = planLayout.CardHeight;
            int planCardY = y;
            _planCardPanel.Size = new Size(innerWidth, planH);
            ApplyPlanCardLayout(planLayout);
            y += planH;

            int focusH = ComputeFocusTaskCardHeight(innerWidth);
            int focusCardY = y;
            if (_focusCardPanel != null)
            {
                bool showFocus = focusH > 0;
                _focusCardPanel.Visible = showFocus;
                if (showFocus)
                {
                    y += M(8);
                    focusCardY = y;
                    _focusCardPanel.Size = new Size(innerWidth, focusH);
                    LayoutFocusTaskCard(innerWidth);
                    y += focusH;
                }
            }
            y += M(10);

            int credHeaderY = y;
            _credentialHeaderPanel.Size = new Size(hostWidth, headerH);
            _credentialHeaderLabel.Location = new Point(margin, M(2));
            _credentialArrowLabel.Location = new Point(hostWidth - margin - _credentialArrowLabel.Width, M(4));
            PositionCredentialSubLabel();
            y += headerH;

            int credH = ComputeCredentialsZoneHeight(innerWidth);
            if (credH > 0) y += M(4);
            int credZoneY = y;
            _credentialZonePanel.Size = new Size(hostWidth, credH);
            LayoutTwoColumnControls(_credentialControls, _credentialZonePanel, innerWidth,
                M(PanelLayout.SchemeBCredentialHeight), M(PanelLayout.SchemeBCredentialGap));
            y += credH + M(10);

            int devHeaderY = y;
            _deviceHeaderPanel.Size = new Size(hostWidth, headerH);
            _deviceHeaderLabel.Location = new Point(margin, M(2));
            _deviceArrowLabel.Location = new Point(hostWidth - margin - _deviceArrowLabel.Width, M(4));
            _deviceSubLabel.Location = new Point(
                Math.Max(_deviceHeaderLabel.Right + M(8), _deviceArrowLabel.Left - _deviceSubLabel.Width - M(6)),
                M(3));
            y += headerH;

            int devH = ComputeDevicesZoneHeight(innerWidth);
            if (devH > 0) y += M(4);
            int devZoneY = y;
            _deviceZonePanel.Size = new Size(hostWidth, devH);
            LayoutDeviceZoneInner(innerWidth);
            y += devH + M(10);

            _scrollHost.SuspendLayout();
            try
            {
                int desiredScrollY = Math.Max(0, -_scrollHost.AutoScrollPosition.Y);
                _scrollHost.Location = new Point(0, titleHeight);
                _scrollHost.Size = new Size(w, scrollHeight);
                _scrollHost.AutoScrollMinSize = new Size(0, y);
                int maxScrollY = Math.Max(0, y - _scrollHost.ClientSize.Height);
                int clampedScrollY = Math.Max(0, Math.Min(desiredScrollY, maxScrollY));
                if (-_scrollHost.AutoScrollPosition.Y != clampedScrollY || _scrollHost.AutoScrollPosition.X != 0)
                    _scrollHost.AutoScrollPosition = new Point(0, clampedScrollY);

                int offsetX = _scrollHost.AutoScrollPosition.X;
                int offsetY = _scrollHost.AutoScrollPosition.Y;

                _quickLinkHeaderPanel.Location = new Point(offsetX, quickHeaderY + offsetY);
                _quickLinkZonePanel.Location = new Point(offsetX, quickZoneY + offsetY);
                _planCardPanel.Location = new Point(margin + offsetX, planCardY + offsetY);
                if (_focusCardPanel != null && _focusCardPanel.Visible)
                    _focusCardPanel.Location = new Point(margin + offsetX, focusCardY + offsetY);
                _credentialHeaderPanel.Location = new Point(offsetX, credHeaderY + offsetY);
                _credentialZonePanel.Location = new Point(offsetX, credZoneY + offsetY);
                _deviceHeaderPanel.Location = new Point(offsetX, devHeaderY + offsetY);
                _deviceZonePanel.Location = new Point(offsetX, devZoneY + offsetY);
            }
            finally
            {
                _scrollHost.ResumeLayout(true);
            }
            if (_reviewStrip != null && _reviewStrip.Visible)
            {
                int stripHeight = _reviewStrip.ComputeDesiredHeight(w);
                _reviewStrip.Bounds = new Rectangle(0, ClientSize.Height - bottomHeight - stripHeight, w, stripHeight);
                _reviewStrip.BringToFront();
            }
            _bottomPanel.Location = new Point(0, ClientSize.Height - bottomHeight);
        }

        /// <summary>
        /// 仅依据业务状态（绝不读取子控件 Visible）定位计划卡内部控件。
        /// </summary>
        private void LayoutPlanCardInner(int cardWidth)
        {
            ApplyPlanCardLayout(ComputePlanCardLayout(cardWidth));
        }

        private void ApplyPlanCardLayout(PlanCardLayoutResult layout)
        {
            bool enabled = _session != null && _session.PlanModeEnabled;
            bool showRecovery = _session != null && _session.HasProgressError;
            bool showVisited = enabled && _session.HideVisitedDevices;

            _planTitleLabel.Bounds = layout.TitleBounds;
            _planToggleButton.Bounds = layout.ToggleBounds;

            if (_planRecoveryButton != null)
            {
                _planRecoveryButton.Visible = showRecovery;
                if (showRecovery && layout.RecoveryBounds != Rectangle.Empty)
                    _planRecoveryButton.Bounds = layout.RecoveryBounds;
            }

            _planProgressLabel.Visible = enabled;
            _planCountLabel.Visible = enabled;
            _planTrackPanel.Visible = enabled;
            _planActionPanel.Visible = enabled;
            _planDisabledHintLabel.Visible = false;

            if (!enabled)
                return;

            _planCountLabel.Bounds = layout.CountLabelBounds;
            _planProgressLabel.Bounds = layout.ProgressLabelBounds;

            _planTrackPanel.Bounds = layout.TrackBounds;
            _planTrackPanel.Invalidate();
            int total = _session.Plan.TotalCount;
            int visited = _session.Plan.VisitedCount;
            int trackH = layout.TrackBounds.Height;
            int innerW = layout.TrackBounds.Width;
            int fillW = total > 0 ? (int)Math.Round(innerW * ((double)visited / total)) : 0;
            if (visited > 0 && fillW < trackH) fillW = Math.Min(innerW, trackH);
            _planFillPanel.Size = new Size(Math.Min(innerW, fillW), trackH);

            _planActionPanel.Bounds = layout.ActionPanelBounds;
            _resetRoundButton.Bounds = layout.ResetBounds;
            _showVisitedButton.Visible = showVisited;
            if (showVisited && layout.ShowVisitedBounds != Rectangle.Empty)
                _showVisitedButton.Bounds = layout.ShowVisitedBounds;
        }

        private void LayoutTwoColumnControls(List<Control> items, Panel host, int innerWidth, int rowHeight, int gap)
        {
            if (items.Count == 0)
                return;
            int margin = M(SideMargin);
            if (items.Count == 1 && !(items[0] is Button))
            {
                items[0].Size = new Size(innerWidth, rowHeight);
                items[0].Location = new Point(margin, 0);
                return;
            }
            ButtonGridLayoutPlan plan = MeasureButtonGridLayout(items, innerWidth, rowHeight, gap);
            if (plan.SingleColumn)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    items[i].Size = new Size(innerWidth, plan.RowHeight);
                    items[i].Location = new Point(margin, i * (plan.RowHeight + gap));
                }
                if (host != null)
                    host.Height = plan.TotalHeight;
                return;
            }
            for (int i = 0; i < items.Count; i++)
            {
                int col = i % 2;
                int row = i / 2;
                int x = col == 0 ? margin : (margin + plan.ColWidth + gap);
                int w = col == 0 ? plan.ColWidth : plan.RightColWidth;
                int y = row * (plan.RowHeight + gap);
                items[i].Size = new Size(w, plan.RowHeight);
                items[i].Location = new Point(x, y);
            }
            if (host != null)
                host.Height = plan.TotalHeight;
        }

        private void LayoutDeviceZoneInner(int innerWidth)
        {
            int margin = M(SideMargin);
            if (_deviceHint != null)
            {
                _deviceHint.Size = new Size(innerWidth, _deviceHint.Height);
                _deviceHint.Location = new Point(margin, 0);
                var innerBtn = _deviceHint.Tag as Button;
                if (innerBtn != null)
                {
                    innerBtn.Location = new Point(Math.Max(M(8), innerWidth - innerBtn.Width - M(10)),
                        (_deviceHint.Height - innerBtn.Height) / 2);
                }
                return;
            }

            int gap = M(PanelLayout.SchemeBDeviceRowGap);
            int y = 0;
            for (int i = 0; i < _deviceRows.Count; i++)
            {
                DeviceRowWidget row = _deviceRows[i];
                DeviceRowLayoutResult rowLayout = ComputeDeviceRowLayout(innerWidth, row.ShowUnmark);
                row.Panel.Bounds = new Rectangle(margin, y, innerWidth, rowLayout.RowHeight);
                ApplyDeviceRowLayout(row, rowLayout);
                y += rowLayout.RowHeight + gap;
            }
        }

        /// <summary>仅依据 row.ShowUnmark 业务状态定位，绝不读取 UnmarkButton.Visible。</summary>
        private void LayoutSingleDeviceRow(DeviceRowWidget row, int width, int height)
        {
            ApplyDeviceRowLayout(row, ComputeDeviceRowLayout(width, row.ShowUnmark));
        }

        private void ApplyDeviceRowLayout(DeviceRowWidget row, DeviceRowLayoutResult layout)
        {
            if (row.UnmarkButton != null)
            {
                row.UnmarkButton.Visible = row.ShowUnmark;
                if (row.ShowUnmark && layout.UnmarkBounds != Rectangle.Empty)
                    row.UnmarkButton.Bounds = layout.UnmarkBounds;
            }
            row.StatusLabel.Bounds = layout.StatusBounds;
            row.NameLabel.Bounds = layout.NameBounds;
        }

        /// <summary>高度变化统一入口：先按 Bottom 锚定算 Top，再改尺寸与分区布局。</summary>
        private void ApplyHeightAnchored()
        {
            int newHeight = ComputeCurrentHeight();
            if (ClientSize.Height != newHeight || ClientSize.Width != PanelWidthNow)
            {
                int bottom = Bottom;
                int workingTop = Screen.FromControl(this).WorkingArea.Top;
                int newTop = PanelLayout.ComputeTop(bottom, newHeight, workingTop);
                ClientSize = new Size(PanelWidthNow, newHeight);
                Location = new Point(Left, newTop);
            }
            LayoutSections();
            UpdateWaitingHookSelfBounds();
        }

        private void UpdateWaitingHookSelfBounds()
        {
            if (_hooks != null && !_hooksDisposed && !IsDisposed
                && _stateMachine != null && _stateMachine.State == PanelState.Waiting)
            {
                _hooks.UpdateSelfBounds(Bounds);
            }
        }

        private void RestorePosition()
        {
            var size = new Size(PanelWidthNow, ClientSize.Height);
            if (_config.WindowLeft.HasValue && _config.WindowTop.HasValue)
            {
                Point location;
                var candidate = new Rectangle(_config.WindowLeft.Value,
                    _config.WindowTop.Value, size.Width, size.Height);
                if (PanelLayout.TryChooseVisibleWindowLocation(
                    WorkingAreas(), candidate, out location))
                {
                    Location = location;
                    return;
                }
            }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - size.Width, wa.Bottom - size.Height);
        }

        private static List<Rectangle> WorkingAreas()
        {
            var areas = new List<Rectangle>();
            foreach (Screen screen in Screen.AllScreens)
                areas.Add(screen.WorkingArea);
            return areas;
        }

        private void ApplyConfiguredWindowPositionIfVisible()
        {
            if (!_config.WindowLeft.HasValue || !_config.WindowTop.HasValue)
                return;
            Point location;
            var candidate = new Rectangle(_config.WindowLeft.Value,
                _config.WindowTop.Value, ClientSize.Width, ClientSize.Height);
            if (PanelLayout.TryChooseVisibleWindowLocation(
                WorkingAreas(), candidate, out location))
            {
                Location = location;
            }
        }

        // ---------- 配置加载/刷新同一入口（含 Minor-5 名单校验接线） ----------

        /// <summary>
        /// 设置保存后可调用的刷新入口：重读配置并走与加载相同的校验/重建流程。
        /// </summary>
        public void ReloadConfig()
        {
            RetryConfigLoad();
        }

        /// <summary>
        /// 读取失败后的显式重试。成功才重建运行态并解除写入保护；
        /// 失败继续保留原文件，绝不让旧默认草稿覆盖。
        /// </summary>
        private bool RetryConfigLoad()
        {
            LoadResult load = _store.Load();
            if (load.Kind == ConfigLoadKind.IoErrorKept)
            {
                _configWriteProtected = true;
                _configLoadError = load.Error;
                ShowConfigLoadErrorFeedback();
                return false;
            }

            string prevRoot = _config != null ? _config.RootPath : null;
            AppConfig next = load.Config ?? AppConfig.CreateDefault();
            bool autoClearChanged = ConfigStore.ShouldRebuildClipboardGuard(_config, next);
            _configWriteProtected = false;
            _configLoadError = null;
            _configRevision = load.Revision ?? string.Empty;
            _config = next;
            EnsureConfigLists();
            string progressErr = null;
            if (_session != null)
                _session.ReloadConfig(_config, out progressErr);
            bool rootChanged = !string.Equals(
                CaptureDirectoryLock.NormalizeScopeKey(prevRoot),
                CaptureDirectoryLock.NormalizeScopeKey(_config.RootPath),
                StringComparison.Ordinal);
            if (rootChanged)
                InvalidateTransientCaptureState();
            List<string> recoveryWarnings = RebindCaptureServicesForRoot(_config.RootPath, true, true);
            if (autoClearChanged)
                RebuildClipboardGuard();
            ApplyScaleAndRebuild(true, true);
            if (load.Kind == ConfigLoadKind.CorruptBackedUp)
            {
                string msg = "配置损坏已备份并恢复默认：" + (load.BackupPath ?? "备份路径未知");
                if (!string.IsNullOrEmpty(progressErr))
                    msg += "；进度保存失败：" + progressErr;
                ShowPersistentFeedback(msg, ErrorColor);
            }
            else if (!string.IsNullOrEmpty(progressErr) || (_session != null && _session.HasProgressError))
            {
                string err = !string.IsNullOrEmpty(progressErr) ? progressErr : _session.ProgressError;
                ShowPersistentFeedback("配置已重新读取，但进度保存失败：" + err, ErrorColor);
            }
            else if (recoveryWarnings.Count > 0)
            {
                ShowPersistentFeedback("配置已重新读取，但检测到待核对事项：" + recoveryWarnings[0], WarningColor);
            }
            else if (!string.IsNullOrEmpty(_hotkeyWarning))
            {
                ShowFeedback("配置已重新读取，但" + _hotkeyWarning, true);
            }
            else
            {
                ShowSuccessFeedback("配置已重新读取");
            }
            return true;
        }

        private void EnsureConfigLists()
        {
            if (_config.Devices == null) _config.Devices = new List<string>();
            if (_config.Credentials == null) _config.Credentials = new List<CredentialEntry>();
            if (_config.QuickLinks == null) _config.QuickLinks = new List<QuickLinkEntry>();
            // 密文为空的条目视同需重设（与设置层口径一致，仅运行时标记不落盘）
            foreach (CredentialEntry entry in _config.Credentials)
            {
                if (string.IsNullOrEmpty(entry.EncryptedSecret))
                    entry.NeedsReset = true;
            }
        }

        /// <summary>
        /// 按当前配置的 AutoClearClipboard 重建剪贴板守卫与凭据服务：
        /// 初始化时调用；设置变更后的重建由 Task 7 的保存事件接入本方法。
        /// 旧 Guard 先 Dispose（停掉其未到期定时器）。
        /// </summary>
        private void RebuildClipboardGuard()
        {
            if (_clipboardGuard != null)
            {
                _clipboardGuard.Cleared -= OnClipboardCleared;
                _clipboardGuard.ClearSkipped -= OnClipboardClearSkipped;
                _clipboardGuard.Dispose();
            }
            _copiedCredentialTitle = null;
            _credentialCountdownSeconds = 0;
            if (_credentialCountdownTimer != null)
                _credentialCountdownTimer.Stop();
            _clipboardGuard = new ClipboardGuard(_clipboardGateway, _config.AutoClearClipboard);
            _clipboardGuard.Cleared += OnClipboardCleared;
            _clipboardGuard.ClearSkipped += OnClipboardClearSkipped;
            _credentialService = new CredentialService(_protector, _clipboardGuard);
            if (_credentialHeaderPanel != null)
            {
                RefreshCredentialButtonVisuals();
                UpdateCredentialHeader();
            }
        }

        /// <summary>
        /// 加载/刷新配置的同一入口：跑 ValidateAll，名单有错时常驻错误提示并禁用
        /// 设备按钮（截图不可用），修正后自动恢复；随后重建动态按钮与根目录行。
        /// </summary>
        private void RefreshConfigState()
        {
            _deviceListError = DeviceNameValidator.ValidateAll(_config.Devices);
            if (_session != null)
            {
                bool rolled;
                _session.EnsureCurrentDayResetIfRolled(out rolled);
                string todayText = FormatFullDate(_clock.Now);
                if (_dateLabel != null && !string.Equals(_dateLabel.Text, todayText, StringComparison.Ordinal))
                    _dateLabel.Text = todayText;
            }

            RebuildQuickLinks();
            RebuildPlanCard();
            RebuildDeviceButtons();
            RebuildCredentialControls();
            UpdateCredentialHeader();
            UpdateDeviceHeader();
            UpdateRootLabel();
            RefreshStateVisuals();
            if (_session != null && _stateMachine.State == PanelState.Idle)
            {
                _uiRenderedPlanDate = _session.Plan.Date;
                _session.ConsumePendingRolloverRefresh();
                _pendingDayRolloverRefresh = false;
            }
            RebindCredentialHotkeys();

            if (_configWriteProtected)
            {
                ShowConfigLoadErrorFeedback();
            }
            else if (_deviceListError != null)
            {
                ShowDeviceListErrorFeedback();
            }
            else if (_session != null && _session.HasProgressError)
            {
                ShowProgressErrorFeedback();
            }
            else if (!string.IsNullOrEmpty(_hotkeyWarning))
            {
                ShowFeedback(_hotkeyWarning, true);
            }
            else if (_feedbackPersistent)
            {
                // 之前的常驻错误已消除，清掉提示恢复普通反馈
                _feedbackPersistent = false;
                _feedbackTimer.Stop();
                _feedbackLabel.Text = string.Empty;
            }
        }

        /// <summary>截图是否可用：名单无误且已设置根目录。</summary>
        private bool ScreenshotAvailable
        {
            get
            {
                return !_configWriteProtected
                    && _deviceListError == null
                    && !string.IsNullOrEmpty(_config.RootPath);
            }
        }

        private int CountEnabledQuickLinks()
        {
            if (_config == null || _config.QuickLinks == null)
                return 0;
            int count = 0;
            for (int i = 0; i < _config.QuickLinks.Count; i++)
            {
                QuickLinkEntry entry = _config.QuickLinks[i];
                if (entry != null && entry.Enabled && !string.IsNullOrWhiteSpace(entry.Title))
                    count++;
            }
            return count;
        }

        private void RebuildQuickLinks()
        {
            foreach (Control old in _quickLinkControls)
            {
                if (_deviceToolTip != null)
                    _deviceToolTip.SetToolTip(old, null);
                _quickLinkZonePanel.Controls.Remove(old);
                old.Dispose();
            }
            _quickLinkControls.Clear();

            int enabled = CountEnabledQuickLinks();
            _quickLinkSubLabel.Visible = enabled > 0;
            if (enabled <= 0)
            {
                Control hint = CreateHintLabel("尚未启用快捷链接，点击去设置添加", WeakTextColor, M(PanelLayout.SchemeBQuickLinkHeight));
                hint.Cursor = Cursors.Hand;
                hint.Click += OnSettingsClicked;
                _quickLinkControls.Add(hint);
                _quickLinkZonePanel.Controls.Add(hint);
                return;
            }

            for (int i = 0; i < _config.QuickLinks.Count; i++)
            {
                QuickLinkEntry entry = _config.QuickLinks[i];
                if (entry == null || !entry.Enabled || string.IsNullOrWhiteSpace(entry.Title))
                    continue;

                var button = new Button
                {
                    Text = entry.Title,
                    Tag = entry,
                    Font = Font12,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = ButtonBackColor,
                    ForeColor = PrimaryTextColor,
                    TextAlign = ContentAlignment.MiddleLeft,
                    AutoEllipsis = true,
                    Padding = new Padding(M(8), 0, M(18), 0),
                    Cursor = Cursors.Hand,
                    AccessibleName = "快捷链接：" + entry.Title
                };
                button.FlatAppearance.BorderColor = BorderColor;
                button.FlatAppearance.BorderSize = 1;
                button.FlatAppearance.MouseOverBackColor = AccentSoftColor;
                button.Paint += delegate(object sender, PaintEventArgs e)
                {
                    var btn = (Button)sender;
                    PaintExternalLinkIcon(e.Graphics, btn.Width, btn.Height, WeakTextColor);
                };
                button.Click += OnQuickLinkButtonClicked;
                _quickLinkControls.Add(button);
                _quickLinkZonePanel.Controls.Add(button);
                if (!string.IsNullOrEmpty(entry.Url))
                    _deviceToolTip.SetToolTip(button, entry.Url);
            }
        }

        private void PaintCollapseChevron(Graphics g, int width, int height, Color color, bool collapsed)
        {
            int size = Math.Max(12, M(14));
            var rect = new Rectangle((width - size) / 2, (height - size) / 2, size, size);
            VectorIcons.Draw(g, collapsed ? VectorIconKind.ChevronRight : VectorIconKind.ChevronDown, rect, color, 1.5f);
        }

        private void PaintExternalLinkIcon(Graphics g, int width, int height, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float box = Math.Max(8f, M(9));
            float right = width - M(8);
            float left = right - box;
            float top = (height - box) / 2f;
            float bottom = top + box;
            float stroke = Math.Max(1.15f, (float)(1.25 * ScaleFactor));
            using (var pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                float midX = left + box * 0.5f;
                float midY = top + box * 0.5f;
                // 简洁外链方框缺口 + 右上箭头
                g.DrawLines(pen, new[]
                {
                    new PointF(midX - 0.5f, top + 1f),
                    new PointF(left, top + 1f),
                    new PointF(left, bottom),
                    new PointF(right - 1f, bottom),
                    new PointF(right - 1f, midY + 0.5f)
                });
                g.DrawLine(pen, midX - 0.5f, midY + 0.5f, right, top);
                g.DrawLines(pen, new[]
                {
                    new PointF(midX + 1f, top),
                    new PointF(right, top),
                    new PointF(right, midY - 1f)
                });
            }
        }

        private void PaintFolderOrExternalIcon(Graphics g, int width, int height, Color color, bool isWarning)
        {
            int size = Math.Max(12, M(15));
            var leftRect = new Rectangle(M(10), (height - size) / 2, size, size);
            VectorIcons.Draw(g, isWarning ? VectorIconKind.Warning : VectorIconKind.Folder, leftRect, color, 1.5f);
            if (!isWarning)
            {
                int rSize = Math.Max(10, M(12));
                var rightRect = new Rectangle(width - M(10) - rSize, (height - rSize) / 2, rSize, rSize);
                VectorIcons.Draw(g, VectorIconKind.ChevronRight, rightRect, color, 1.5f);
            }
        }

        private void RebuildPlanCard()
        {
            if (_session == null || _planToggleButton == null)
                return;

            bool enabled = _session.PlanModeEnabled;
            _planToggleButton.Checked = enabled;
            _planToggleButton.Text = enabled ? "已开启" : "已关闭";
            _planToggleButton.BackColor = enabled ? AccentSoftColor : SurfaceColor;
            _planToggleButton.ForeColor = enabled ? AccentColor : SecondaryTextColor;
            _planToggleButton.FlatAppearance.BorderColor = enabled ? UiTheme.AccentBorderColor : BorderColor;

            int visited = _session.Plan.VisitedCount;
            int total = _session.Plan.TotalCount;
            bool complete = enabled && total > 0 && visited >= total;

            _planProgressLabel.Text = "已点过";
            _planCountLabel.Text = visited + " / " + total;
            _planCountLabel.ForeColor = complete ? SuccessColor : AccentColor;
            _planFillPanel.BackColor = complete ? SuccessColor : AccentColor;
            double targetRatio = total > 0 ? Math.Min(1.0, Math.Max(0.0, visited / (double)total)) : 0.0;
            _animations.ReduceMotion = VectorIcons.ShouldReduceMotion(_config != null && _config.ReduceMotion);
            _animations.Animate(
                "plan-progress",
                _animatedPlanRatio,
                targetRatio,
                AnimationScheduler.ProgressMs,
                delegate(double value)
                {
                    _animatedPlanRatio = value;
                    if (_planTrackPanel != null && !_planTrackPanel.IsDisposed)
                        _planTrackPanel.Invalidate();
                });
            _planTrackPanel.Invalidate();
            _planCardPanel.Invalidate();

            _showVisitedButton.Text = _session.ShowVisitedOverride ? "只看未点过" : "查看已点过";
            _showVisitedButton.Visible = enabled && _session.HideVisitedDevices;
            _resetRoundButton.Enabled = enabled && (visited > 0 || HasSavedPaths());
            if (_planRecoveryButton != null)
            {
                _planRecoveryButton.Visible = _session.HasProgressError;
                _planRecoveryButton.Text = _session.IsProgressProtected ? "恢复进度" : "重试保存";
                _rootToolTip.SetToolTip(_planRecoveryButton, _session.ProgressError ?? string.Empty);
            }
            RefreshFocusTaskCard();
        }

        private void BuildFocusTaskCard(Font font11, Font font12, Font font12Bold, Font font13Bold)
        {
            _focusCardPanel = new Panel
            {
                BackColor = CardBackColor,
                AccessibleName = "当前焦点任务区（连续巡检流）",
                Visible = false
            };
            _focusCardPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                var p = (Panel)sender;
                if (p.Width <= 1 || p.Height <= 1) return;
                using (var pen = new Pen(AccentBorderColor, 1f))
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                using (var bar = new SolidBrush(AccentColor))
                    e.Graphics.FillRectangle(bar, 0, 0, Math.Max(3, M(3)), p.Height);
            };

            _focusTitleLabel = new Label
            {
                Text = "当前焦点",
                Font = font11,
                ForeColor = AccentColor,
                BackColor = CardBackColor,
                AutoSize = true
            };
            _focusBadgeLabel = new Label
            {
                Text = string.Empty,
                Font = font11,
                ForeColor = SecondaryTextColor,
                BackColor = CardBackColor,
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleRight
            };
            _focusDeviceLabel = new Label
            {
                Text = string.Empty,
                Font = font13Bold,
                ForeColor = PrimaryTextColor,
                BackColor = CardBackColor,
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _focusNextLabel = new Label
            {
                Text = string.Empty,
                Font = font11,
                ForeColor = WeakTextColor,
                BackColor = CardBackColor,
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _focusWarningLabel = new Label
            {
                Text = string.Empty,
                Font = font11,
                ForeColor = ErrorColor,
                BackColor = CardBackColor,
                AutoSize = false,
                AutoEllipsis = true,
                Visible = false
            };

            _focusLinkButton = MakeFocusButton("打开网址", font11, "打开当前设备关联网址", VectorIconKind.Link, AccentColor);
            _focusLinkButton.Click += OnFocusOpenLinkClicked;

            _focusCredCopyButton = MakeFocusButton("复制凭据", font11, "显式复制当前设备关联凭据", VectorIconKind.Key, SecondaryTextColor);
            _focusCredCopyButton.Click += delegate { OnFocusCredentialAction(false); };

            _focusCredPasteButton = MakeFocusButton("粘贴凭据", font11, "显式粘贴当前设备关联凭据到前台窗口", VectorIconKind.Key, AccentColor);
            _focusCredPasteButton.Click += delegate { OnFocusCredentialAction(true); };

            _focusCaptureButton = new Button
            {
                Text = "开始截屏",
                Font = font12Bold,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = AccentColor,
                ForeColor = Color.White,
                Padding = new Padding(M(16), 0, 0, 0),
                Cursor = Cursors.Hand,
                AccessibleName = "截取当前焦点设备屏幕"
            };
            _focusCaptureButton.FlatAppearance.BorderSize = 0;
            _focusCaptureButton.FlatAppearance.MouseOverBackColor = AccentHoverColor;
            _focusCaptureButton.Paint += delegate(object sender, PaintEventArgs e)
            {
                var btn = (Button)sender;
                int s = Math.Max(12, M(14));
                VectorIcons.Draw(e.Graphics, VectorIconKind.Camera,
                    new Rectangle(M(10), (btn.Height - s) / 2, s, s), Color.White, 1.5f);
            };
            // P1-05：接入 100ms 悬停与 60ms 按下缓出动效（支持中途反向与空闲停表）
            _focusCaptureButton.MouseEnter += delegate
            {
                _animations.Animate("focus-cta-hover", 0.0, 1.0, AnimationScheduler.HoverMs, delegate(double t)
                {
                    if (_focusCaptureButton != null && !_focusCaptureButton.IsDisposed)
                        _focusCaptureButton.BackColor = BlendColor(UiTheme.EffectiveAccent, UiTheme.AccentHoverColor, t);
                });
            };
            _focusCaptureButton.MouseLeave += delegate
            {
                _animations.Animate("focus-cta-hover", 1.0, 0.0, AnimationScheduler.HoverMs, delegate(double t)
                {
                    if (_focusCaptureButton != null && !_focusCaptureButton.IsDisposed)
                        _focusCaptureButton.BackColor = BlendColor(UiTheme.EffectiveAccent, UiTheme.AccentHoverColor, t);
                });
            };
            _focusCaptureButton.MouseDown += delegate
            {
                _animations.Animate("focus-cta-press", 0.0, 1.0, AnimationScheduler.PressMs, delegate(double t)
                {
                    if (_focusCaptureButton != null && !_focusCaptureButton.IsDisposed)
                        _focusCaptureButton.BackColor = BlendColor(UiTheme.AccentHoverColor, UiTheme.EffectivePrimaryText, t * 0.15);
                });
            };
            _focusCaptureButton.MouseUp += delegate
            {
                _animations.Animate("focus-cta-press", 1.0, 0.0, AnimationScheduler.PressMs, delegate(double t)
                {
                    if (_focusCaptureButton != null && !_focusCaptureButton.IsDisposed)
                        _focusCaptureButton.BackColor = BlendColor(UiTheme.EffectiveAccent, UiTheme.AccentHoverColor, t);
                });
            };
            _focusCaptureButton.Click += delegate
            {
                string dev = ResolveFocusedDeviceName();
                if (!string.IsNullOrEmpty(dev))
                {
                    if (_session != null && _session.Plan.IsVisited(dev))
                        BeginRecaptureForDevice(dev);
                    else
                        OnDeviceRowActivated(dev);
                }
            };

            _focusPrevButton = MakeFocusButton("上一台", font11, "切换到上一台设备", null, SecondaryTextColor);
            _focusPrevButton.Click += delegate { MoveFocusTask(-1); };
            _focusSkipButton = MakeFocusButton("跳过", font11, "跳过当前设备到下一台未点设备", null, SecondaryTextColor);
            _focusSkipButton.Click += delegate { SkipFocusTask(); };
            _focusNextButton = MakeFocusButton("下一台", font11, "切换到下一台设备", null, SecondaryTextColor);
            _focusNextButton.Click += delegate { MoveFocusTask(1); };

            _focusCardPanel.Controls.Add(_focusTitleLabel);
            _focusCardPanel.Controls.Add(_focusBadgeLabel);
            _focusCardPanel.Controls.Add(_focusDeviceLabel);
            _focusCardPanel.Controls.Add(_focusNextLabel);
            _focusCardPanel.Controls.Add(_focusWarningLabel);
            _focusCardPanel.Controls.Add(_focusLinkButton);
            _focusCardPanel.Controls.Add(_focusCredCopyButton);
            _focusCardPanel.Controls.Add(_focusCredPasteButton);
            _focusCardPanel.Controls.Add(_focusCaptureButton);
            _focusCardPanel.Controls.Add(_focusPrevButton);
            _focusCardPanel.Controls.Add(_focusSkipButton);
            _focusCardPanel.Controls.Add(_focusNextButton);
        }

        private Button MakeFocusButton(string text, Font font, string accessibleName, VectorIconKind? icon, Color iconColor)
        {
            var btn = new Button
            {
                Text = text,
                Font = font,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = PanelBackColor,
                ForeColor = PrimaryTextColor,
                Padding = icon.HasValue ? new Padding(M(14), 0, 0, 0) : new Padding(0),
                Cursor = Cursors.Hand,
                AccessibleName = accessibleName
            };
            btn.FlatAppearance.BorderColor = UiTheme.ControlBorderColor;
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.MouseOverBackColor = SurfaceColor;
            if (icon.HasValue)
            {
                VectorIconKind kind = icon.Value;
                btn.Paint += delegate(object sender, PaintEventArgs e)
                {
                    var b = (Button)sender;
                    int s = Math.Max(11, M(12));
                    VectorIcons.Draw(e.Graphics, kind,
                        new Rectangle(M(6), (b.Height - s) / 2, s, s),
                        b.Enabled ? iconColor : WeakTextColor, 1.5f);
                };
            }
            return btn;
        }

        private static Color BlendColor(Color from, Color to, double t)
        {
            if (t <= 0.0) return from;
            if (t >= 1.0) return to;
            return Color.FromArgb(
                (int)Math.Round(from.A + (to.A - from.A) * t),
                (int)Math.Round(from.R + (to.R - from.R) * t),
                (int)Math.Round(from.G + (to.G - from.G) * t),
                (int)Math.Round(from.B + (to.B - from.B) * t));
        }

        private bool ShouldShowFocusTaskCard()
        {
            return _session != null
                && _session.PlanModeEnabled
                && _session.Plan.TotalCount > 0;
        }

        private string ResolveFocusedDeviceName()
        {
            if (_session == null || _session.Plan.TotalCount == 0)
                return null;

            IReadOnlyList<string> devices = _session.Plan.Devices;
            if (!string.IsNullOrEmpty(_focusedDeviceId))
            {
                string byId = _session.Plan.FindDeviceNameById(_focusedDeviceId);
                if (!string.IsNullOrEmpty(byId))
                {
                    for (int i = 0; i < devices.Count; i++)
                    {
                        if (string.Equals(devices[i], byId, StringComparison.OrdinalIgnoreCase))
                            return devices[i];
                    }
                }
            }
            for (int i = 0; i < devices.Count; i++)
            {
                if (!_session.Plan.IsVisited(devices[i]))
                {
                    _focusedDeviceId = _session.Plan.GetOrCreateDeviceId(devices[i]);
                    return devices[i];
                }
            }
            _focusedDeviceId = _session.Plan.GetOrCreateDeviceId(devices[0]);
            return devices[0];
        }

        private void AutoAdvanceFocusToNextUnvisited()
        {
            if (_session == null || _session.Plan.TotalCount == 0)
            {
                _focusedDeviceId = null;
                return;
            }
            IReadOnlyList<string> devices = _session.Plan.Devices;
            string current = ResolveFocusedDeviceName();
            int curIdx = -1;
            for (int i = 0; i < devices.Count; i++)
            {
                if (string.Equals(devices[i], current, StringComparison.OrdinalIgnoreCase))
                {
                    curIdx = i;
                    break;
                }
            }
            // P0-03：与焦点区「下一台预告」严格共用同一顺序游标算法
            int nextIdx = InspectionPlan.ResolveNextUnvisitedIndex(devices, curIdx, _session.Plan.IsVisited);
            if (nextIdx >= 0)
                _focusedDeviceId = _session.Plan.GetOrCreateDeviceId(devices[nextIdx]);
        }

        private void MoveFocusTask(int delta)
        {
            if (_session == null || _session.Plan.TotalCount == 0) return;
            IReadOnlyList<string> devices = _session.Plan.Devices;
            string current = ResolveFocusedDeviceName();
            int idx = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                if (string.Equals(devices[i], current, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            int nextIdx = (idx + delta + devices.Count) % devices.Count;
            _focusedDeviceId = _session.Plan.GetOrCreateDeviceId(devices[nextIdx]);
            RefreshFocusTaskCard();
            LayoutSections();
        }

        private void SkipFocusTask()
        {
            if (_session == null || _session.Plan.TotalCount == 0) return;
            IReadOnlyList<string> devices = _session.Plan.Devices;
            string current = ResolveFocusedDeviceName();
            int idx = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                if (string.Equals(devices[i], current, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            for (int offset = 1; offset <= devices.Count; offset++)
            {
                string cand = devices[(idx + offset) % devices.Count];
                if (!_session.Plan.IsVisited(cand))
                {
                    _focusedDeviceId = _session.Plan.GetOrCreateDeviceId(cand);
                    RefreshFocusTaskCard();
                    LayoutSections();
                    return;
                }
            }
            MoveFocusTask(1);
        }

        private void ResolveDeviceBindings(
            string deviceName,
            out QuickLinkEntry link,
            out CredentialEntry cred,
            out string warning)
        {
            link = null;
            cred = null;
            warning = null;
            if (_config == null || _config.DeviceBindings == null || string.IsNullOrWhiteSpace(deviceName))
                return;

            DeviceBindingEntry binding = null;
            for (int i = 0; i < _config.DeviceBindings.Count; i++)
            {
                DeviceBindingEntry b = _config.DeviceBindings[i];
                if (b != null && string.Equals(b.DeviceName, deviceName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    binding = b;
                    break;
                }
            }
            if (binding == null) return;

            var warns = new List<string>();
            if (!string.IsNullOrEmpty(binding.LinkedQuickLinkId) && _config.QuickLinks != null)
            {
                for (int i = 0; i < _config.QuickLinks.Count; i++)
                {
                    QuickLinkEntry q = _config.QuickLinks[i];
                    if (q != null && string.Equals(q.Id, binding.LinkedQuickLinkId, StringComparison.Ordinal))
                    {
                        if (q.Enabled) link = q;
                        else warns.Add("绑定网址已禁用");
                        break;
                    }
                }
                if (link == null && warns.Count == 0)
                    warns.Add("绑定网址已失效");
            }
            if (!string.IsNullOrEmpty(binding.LinkedCredentialId) && _config.Credentials != null)
            {
                for (int i = 0; i < _config.Credentials.Count; i++)
                {
                    CredentialEntry c = _config.Credentials[i];
                    if (c != null && string.Equals(c.Id, binding.LinkedCredentialId, StringComparison.Ordinal))
                    {
                        if (!c.NeedsReset && !string.IsNullOrEmpty(c.EncryptedSecret))
                            cred = c;
                        else
                            warns.Add("绑定凭据需重设");
                        break;
                    }
                }
                if (cred == null && !warns.Contains("绑定凭据需重设"))
                    warns.Add("绑定凭据已失效");
            }
            if (warns.Count > 0)
                warning = string.Join(" · ", warns.ToArray());
        }

        private void OnFocusOpenLinkClicked(object sender, EventArgs e)
        {
            QuickLinkEntry link;
            CredentialEntry cred;
            string warning;
            ResolveDeviceBindings(ResolveFocusedDeviceName(), out link, out cred, out warning);
            if (link == null)
            {
                ShowFeedback(warning ?? "当前设备未关联快捷网址", true);
                return;
            }
            string error;
            if (!_linkLauncher.TryOpen(link.Url, out error))
                ShowFeedback("打开关联网址失败：" + error, true);
        }

        private void OnFocusCredentialAction(bool alsoPaste)
        {
            QuickLinkEntry link;
            CredentialEntry cred;
            string warning;
            ResolveDeviceBindings(ResolveFocusedDeviceName(), out link, out cred, out warning);
            if (cred == null)
            {
                ShowFeedback(warning ?? "当前设备未关联可用凭据", true);
                return;
            }
            CopyCredentialEntry(cred, alsoPaste);
        }

        private void RefreshFocusTaskCard()
        {
            if (_focusCardPanel == null || _session == null)
                return;
            if (!ShouldShowFocusTaskCard())
            {
                _focusCardPanel.Visible = false;
                return;
            }

            string current = ResolveFocusedDeviceName();
            IReadOnlyList<string> devices = _session.Plan.Devices;
            int idx = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                if (string.Equals(devices[i], current, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            bool visited = _session.Plan.IsVisited(current);
            string nextPreview = "已无后续设备";
            if (devices.Count > 1)
            {
                // P0-03：与保存后自动推进共用同一顺序游标算法
                int nextIdx = InspectionPlan.ResolveNextUnvisitedIndex(devices, idx, _session.Plan.IsVisited);
                if (nextIdx >= 0 && nextIdx != idx)
                    nextPreview = "下一台：" + devices[nextIdx];
            }

            _focusBadgeLabel.Text = _session.Plan.IsComplete
                ? "本轮全部完成"
                : ("第 " + (idx + 1) + " / " + devices.Count + " 台" + (visited ? " · 已点" : string.Empty));
            _focusDeviceLabel.Text = current ?? string.Empty;
            _focusNextLabel.Text = nextPreview;

            QuickLinkEntry link;
            CredentialEntry cred;
            string warning;
            ResolveDeviceBindings(current, out link, out cred, out warning);
            _focusLinkButton.Enabled = link != null;
            _focusCredCopyButton.Enabled = cred != null;
            _focusCredPasteButton.Enabled = cred != null;
            _focusCaptureButton.Enabled = ScreenshotAvailable && !string.IsNullOrEmpty(current);
            _focusCaptureButton.Text = visited ? "重新截屏" : "开始截屏";

            if (_rootToolTip != null)
            {
                _rootToolTip.SetToolTip(_focusLinkButton, link != null ? link.Url : "在设置-设备中关联快捷网址");
                _rootToolTip.SetToolTip(_focusCredCopyButton, cred != null ? "复制凭据：" + cred.Title : "在设置-设备中关联凭据");
                _rootToolTip.SetToolTip(_focusCredPasteButton, cred != null ? "显式粘贴凭据到前台窗口：" + cred.Title : "在设置-设备中关联凭据");
            }

            if (!string.IsNullOrEmpty(warning))
            {
                _focusWarningVisible = true;
                _focusWarningLabel.Text = warning;
                _focusWarningLabel.Visible = true;
            }
            else
            {
                _focusWarningVisible = false;
                _focusWarningLabel.Text = string.Empty;
                _focusWarningLabel.Visible = false;
            }
        }

        private int ComputeFocusTaskCardHeight(int cardWidth)
        {
            if (!ShouldShowFocusTaskCard() || _focusCardPanel == null)
                return 0;
            WindowMetrics metrics = CurrentMetrics;
            int y = M(6);
            y += M(16) + M(2);
            int deviceLineH = M(24);
            y += deviceLineH + M(2);
            y += M(15) + M(4);
            if (_focusWarningVisible)
                y += M(15) + M(3);
            int bindingBtnH = Math.Max(metrics.CompactButtonHeight, M(28));
            int innerW = Math.Max(M(120), cardWidth - M(14) - M(12));
            int gap = M(6);
            int extraL = M(14);
            int wLink = MeasureFocusButtonWidth("打开网址", Font11, metrics, extraL);
            int wCopy = MeasureFocusButtonWidth("复制凭据", Font11, metrics, extraL);
            int wPaste = MeasureFocusButtonWidth("粘贴凭据", Font11, metrics, extraL);
            bool wrapBindings = (wLink + wCopy + wPaste + gap * 2) > innerW;
            y += wrapBindings ? (bindingBtnH * 2 + M(4)) : bindingBtnH;
            y += M(4);
            int ctaH = Math.Max(metrics.StandardButtonHeight, M(32));
            y += ctaH + M(4);
            int navH = Math.Max(metrics.CompactButtonHeight, M(28));
            y += navH + M(6);
            return y;
        }

        private int MeasureFocusButtonWidth(string text, Font font, WindowMetrics metrics, int extraLeftPx)
        {
            Size textSz = MeasureSingleLineCached("focus-btn", text, font);
            return Math.Max(metrics.CompactButtonHeight,
                textSz.Width + metrics.ButtonPaddingX * 2 + 2 + WindowMetrics.ButtonFocusReserve + extraLeftPx);
        }

        private void LayoutFocusTaskCard(int cardWidth)
        {
            if (_focusCardPanel == null || !ShouldShowFocusTaskCard())
                return;
            WindowMetrics metrics = CurrentMetrics;
            int padL = M(14);
            int padR = M(12);
            int innerW = Math.Max(M(120), cardWidth - padL - padR);
            int gap = M(6);
            int y = M(6);

            _focusTitleLabel.Font = Font11;
            _focusBadgeLabel.Font = Font11;
            _focusDeviceLabel.Font = Font13Bold;
            _focusNextLabel.Font = Font11;
            _focusWarningLabel.Font = Font11;
            _focusLinkButton.Font = Font11;
            _focusCredCopyButton.Font = Font11;
            _focusCredPasteButton.Font = Font11;
            _focusCaptureButton.Font = Font12Bold;
            _focusPrevButton.Font = Font11;
            _focusSkipButton.Font = Font11;
            _focusNextButton.Font = Font11;

            _focusTitleLabel.Location = new Point(padL, y);
            _focusBadgeLabel.Location = new Point(Math.Max(padL + M(54), cardWidth - padR - _focusBadgeLabel.PreferredWidth), y);
            y += M(16) + M(2);

            int deviceLineH = M(24);
            _focusDeviceLabel.Bounds = new Rectangle(padL, y, innerW, deviceLineH);
            y += deviceLineH + M(2);
            _focusNextLabel.Bounds = new Rectangle(padL, y, innerW, M(15));
            y += M(15) + M(4);

            if (_focusWarningVisible)
            {
                _focusWarningLabel.Bounds = new Rectangle(padL, y, innerW, M(15));
                y += M(15) + M(3);
            }

            int bindingBtnH = Math.Max(metrics.CompactButtonHeight, M(28));
            int extraL = M(14);
            int wLink = MeasureFocusButtonWidth("打开网址", Font11, metrics, extraL);
            int wCopy = MeasureFocusButtonWidth("复制凭据", Font11, metrics, extraL);
            int wPaste = MeasureFocusButtonWidth("粘贴凭据", Font11, metrics, extraL);
            if ((wLink + wCopy + wPaste + gap * 2) <= innerW)
            {
                _focusLinkButton.Bounds = new Rectangle(padL, y, wLink, bindingBtnH);
                _focusCredCopyButton.Bounds = new Rectangle(_focusLinkButton.Right + gap, y, wCopy, bindingBtnH);
                _focusCredPasteButton.Bounds = new Rectangle(_focusCredCopyButton.Right + gap, y, Math.Max(wPaste, cardWidth - padR - (_focusCredCopyButton.Right + gap)), bindingBtnH);
                y += bindingBtnH + M(4);
            }
            else
            {
                int half = Math.Max(M(60), (innerW - gap) / 2);
                _focusLinkButton.Bounds = new Rectangle(padL, y, innerW, bindingBtnH);
                y += bindingBtnH + M(4);
                _focusCredCopyButton.Bounds = new Rectangle(padL, y, half, bindingBtnH);
                _focusCredPasteButton.Bounds = new Rectangle(padL + half + gap, y, innerW - half - gap, bindingBtnH);
                y += bindingBtnH + M(4);
            }

            int ctaH = Math.Max(metrics.StandardButtonHeight, M(32));
            _focusCaptureButton.Bounds = new Rectangle(padL, y, innerW, ctaH);
            y += ctaH + M(4);

            int navH = Math.Max(metrics.CompactButtonHeight, M(28));
            int navW = Math.Max(M(48), (innerW - gap * 2) / 3);
            _focusPrevButton.Bounds = new Rectangle(padL, y, navW, navH);
            _focusSkipButton.Bounds = new Rectangle(_focusPrevButton.Right + gap, y, navW, navH);
            _focusNextButton.Bounds = new Rectangle(_focusSkipButton.Right + gap, y, innerW - navW * 2 - gap * 2, navH);
        }

        private bool HasSavedPaths()
        {
            if (_session == null) return false;
            foreach (string path in _session.Plan.SavedPaths)
            {
                if (!string.IsNullOrEmpty(path))
                    return true;
            }
            return false;
        }

        private void RebuildDeviceButtons()
        {
            _deviceDisplay = _session != null
                ? _session.BuildDeviceDisplay()
                : new DeviceDisplaySnapshot
                {
                    Items = new List<DeviceDisplayItem>(),
                    EmptyKind = DeviceListEmptyKind.None
                };

            if (!_config.IsDeviceCollapsed && _deviceHint == null && CanReuseDeviceRows(_deviceDisplay))
            {
                for (int i = 0; i < _deviceRows.Count; i++)
                    _deviceRows[i].Visited = _deviceDisplay.Items[i].Visited;
                RefreshStateVisuals();
                return;
            }

            if (_deviceRowToolTip != null)
                _deviceRowToolTip.RemoveAll();
            foreach (DeviceRowWidget old in _deviceRows)
            {
                _deviceZonePanel.Controls.Remove(old.Panel);
                old.Panel.Dispose();
            }
            _deviceRows.Clear();
            if (_deviceHint != null)
            {
                _deviceZonePanel.Controls.Remove(_deviceHint);
                _deviceHint.Dispose();
                _deviceHint = null;
            }

            // 截图区折叠（v1.0.3）：区高为 0，不建行控件；展开时照常重建。
            if (_config.IsDeviceCollapsed)
                return;

            if (_deviceDisplay.Items.Count == 0)
            {
                if (_deviceDisplay.EmptyKind == DeviceListEmptyKind.AllVisitedHidden)
                {
                    _deviceHint = CreateAllVisitedEmptyCard();
                }
                else
                {
                    _deviceHint = CreateNoDevicesEmptyCard();
                }
                _deviceZonePanel.Controls.Add(_deviceHint);
                return;
            }

            for (int i = 0; i < _deviceDisplay.Items.Count; i++)
            {
                DeviceDisplayItem item = _deviceDisplay.Items[i];
                DeviceRowWidget widget = CreateDeviceRowWidget(item);
                _deviceRows.Add(widget);
                _deviceZonePanel.Controls.Add(widget.Panel);
            }
        }

        private bool CanReuseDeviceRows(DeviceDisplaySnapshot display)
        {
            if (display == null || display.Items == null || display.Items.Count == 0)
                return false;
            if (_deviceRows.Count != display.Items.Count)
                return false;
            for (int i = 0; i < _deviceRows.Count; i++)
            {
                DeviceRowWidget row = _deviceRows[i];
                if (row == null || row.Panel == null || row.Panel.IsDisposed)
                    return false;
                int expectedHeight = ComputeDeviceRowLayout(ContentWidthNow, row.ShowUnmark).RowHeight;
                if (row.Panel.Height != expectedHeight)
                    return false;
                if (!object.ReferenceEquals(row.StatusLabel.Font, Font11)
                    || !object.ReferenceEquals(row.UnmarkButton.Font, Font11))
                    return false;
                if (!string.Equals(row.Device, display.Items[i].Name, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private Control CreateNoDevicesEmptyCard()
        {
            var card = new Panel
            {
                BackColor = SurfaceColor,
                Size = new Size(ContentWidthNow, M(58))
            };
            card.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(BorderColor))
                {
                    pen.DashStyle = DashStyle.Dash;
                    e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
                }
            };
            var text = new Label
            {
                Text = "尚未配置截图设备",
                Font = Font12,
                ForeColor = SecondaryTextColor,
                AutoSize = true,
                Location = new Point(M(12), M(19))
            };
            var addBtn = new Button
            {
                Text = "去设置添加",
                Font = Font11,
                FlatStyle = FlatStyle.Flat,
                BackColor = ButtonBackColor,
                ForeColor = AccentColor,
                Size = new Size(M(84), M(28)),
                Cursor = Cursors.Hand,
                AccessibleName = "打开设置添加截图设备"
            };
            addBtn.FlatAppearance.BorderColor = AccentBorderColor;
            addBtn.FlatAppearance.BorderSize = 1;
            addBtn.Click += OnSettingsClicked;
            card.Controls.Add(text);
            card.Controls.Add(addBtn);
            card.Tag = addBtn;
            return card;
        }

        private Control CreateAllVisitedEmptyCard()
        {
            var card = new Panel
            {
                BackColor = SuccessSoftColor,
                Size = new Size(ContentWidthNow, M(46))
            };
            card.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(UiTheme.SuccessBorderColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
                }
                using (var bar = new SolidBrush(SuccessColor))
                {
                    e.Graphics.FillRectangle(bar, 0, 0, Math.Max(3, M(3)), card.Height);
                }
            };
            var label = new Label
            {
                Text = "本轮已全部点过",
                Font = Font13Bold,
                ForeColor = SuccessColor,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter
            };
            card.Controls.Add(label);
            return card;
        }

        private void UpdateDeviceRowBackColor(DeviceRowWidget widget)
        {
            if (widget == null || widget.Panel == null)
                return;
            bool waitingTarget = _stateMachine.State == PanelState.Waiting
                && string.Equals(widget.Device, _stateMachine.CurrentDevice, StringComparison.OrdinalIgnoreCase);
            bool capturingTarget = _stateMachine.State == PanelState.Capturing
                && string.Equals(widget.Device, _stateMachine.CurrentDevice, StringComparison.OrdinalIgnoreCase);
            if (waitingTarget || capturingTarget)
            {
                widget.Panel.BackColor = widget.BaseBackColor;
                return;
            }
            widget.Panel.BackColor = widget.Hovered && widget.Panel.Enabled
                ? UiTheme.PageBackColor
                : widget.BaseBackColor;
        }

        private DeviceRowWidget CreateDeviceRowWidget(DeviceDisplayItem item)
        {
            string device = item.Name;
            var rowPanel = new DeviceRowPanel
            {
                BackColor = ButtonBackColor,
                Size = new Size(ContentWidthNow, M(PanelLayout.SchemeBDeviceRowHeight)),
                Cursor = Cursors.Hand,
                AccessibleName = "设备：" + device,
                ActivateAction = delegate { OnDeviceRowActivated(device); },
                NavigateAction = delegate(int delta) { FocusAdjacentDeviceRow(device, delta); }
            };
            var nameLabel = new Label
            {
                Text = device,
                Font = Font13,
                ForeColor = PrimaryTextColor,
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Cursor = Cursors.Hand
            };
            var statusLabel = new Label
            {
                Text = item.Visited ? "已点过" : "待截图",
                Font = Font11,
                ForeColor = item.Visited ? SuccessColor : WeakTextColor,
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleRight,
                Cursor = Cursors.Hand
            };
            var unmarkBtn = new Button
            {
                Text = "恢复未点",
                Font = Font11,
                FlatStyle = FlatStyle.Flat,
                UseCompatibleTextRendering = false,
                BackColor = PanelBackColor,
                ForeColor = SecondaryTextColor,
                Visible = item.Visited,
                Cursor = Cursors.Hand,
                AccessibleName = "恢复未点：" + device
            };
            unmarkBtn.FlatAppearance.BorderColor = BorderSoftColor;
            unmarkBtn.FlatAppearance.BorderSize = 1;
            unmarkBtn.FlatAppearance.MouseOverBackColor = SurfaceColor;

            var widget = new DeviceRowWidget
            {
                Device = device,
                Visited = item.Visited,
                ShowUnmark = item.Visited,
                Panel = rowPanel,
                NameLabel = nameLabel,
                StatusLabel = statusLabel,
                UnmarkButton = unmarkBtn
            };

            EventHandler onEnter = delegate
            {
                if (!widget.Hovered)
                {
                    widget.Hovered = true;
                    UpdateDeviceRowBackColor(widget);
                }
            };
            EventHandler onLeave = delegate
            {
                if (!rowPanel.ClientRectangle.Contains(rowPanel.PointToClient(Cursor.Position)))
                {
                    if (widget.Hovered)
                    {
                        widget.Hovered = false;
                        UpdateDeviceRowBackColor(widget);
                    }
                }
            };

            rowPanel.Tag = widget;
            rowPanel.Paint += OnDeviceRowPaint;
            rowPanel.MouseEnter += onEnter;
            rowPanel.MouseLeave += onLeave;
            nameLabel.MouseEnter += onEnter;
            nameLabel.MouseLeave += onLeave;
            statusLabel.MouseEnter += onEnter;
            statusLabel.MouseLeave += onLeave;
            MouseEventHandler onRowMouseClick = delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    rowPanel.Focus();
                    OnDeviceRowActivated(device);
                }
                else if (e.Button == MouseButtons.Right && _stateMachine.State == PanelState.Idle)
                {
                    rowPanel.Focus();
                    ShowDeviceRowContextMenu(widget, sender as Control, e.Location);
                }
            };
            rowPanel.MouseClick += onRowMouseClick;
            nameLabel.MouseClick += onRowMouseClick;
            statusLabel.MouseClick += onRowMouseClick;
            unmarkBtn.MouseEnter += onEnter;
            unmarkBtn.MouseLeave += onLeave;
            unmarkBtn.Click += delegate { OnUnmarkDeviceClicked(device); };

            rowPanel.Controls.Add(nameLabel);
            rowPanel.Controls.Add(statusLabel);
            rowPanel.Controls.Add(unmarkBtn);
            if (_deviceRowToolTip != null)
            {
                _deviceRowToolTip.SetToolTip(rowPanel, device);
                _deviceRowToolTip.SetToolTip(nameLabel, device);
            }
            return widget;
        }

        private void FocusAdjacentDeviceRow(string currentDevice, int delta)
        {
            if (_deviceRows.Count <= 1)
                return;
            int index = -1;
            for (int i = 0; i < _deviceRows.Count; i++)
            {
                if (string.Equals(_deviceRows[i].Device, currentDevice, StringComparison.Ordinal))
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                return;
            int next = (index + delta + _deviceRows.Count) % _deviceRows.Count;
            Panel target = _deviceRows[next].Panel;
            if (target != null && !target.IsDisposed && target.CanSelect)
            {
                target.Select();
                if (target.CanFocus)
                    target.Focus();
            }
        }

        private void ShowDeviceRowContextMenu(DeviceRowWidget widget, Control sourceControl, Point location)
        {
            if (widget == null || _deviceRowMenu == null || IsDisposed)
                return;
            string device = widget.Device;
            DisposeToolStripItems(_deviceRowMenu.Items);
            _deviceRowMenu.Items.Clear();

            var captureItem = new ToolStripMenuItem("截取「" + device + "」");
            captureItem.Enabled = ScreenshotAvailable;
            captureItem.Click += delegate { OnDeviceRowActivated(device); };
            _deviceRowMenu.Items.Add(captureItem);

            CaptureRecord activeRec = _coordinator != null ? _coordinator.FindLatestActiveForDevice(device) : null;
            CaptureRecord withdrawnRec = _coordinator != null ? _coordinator.FindLatestWithdrawnForDevice(device) : null;

            if (activeRec != null && !string.IsNullOrWhiteSpace(_config.RootPath) && !string.IsNullOrWhiteSpace(activeRec.RelativePath))
            {
                string fullPath;
                string pErr;
                if (OwnedFileVerifier.TryResolveSafePath(_config.RootPath, activeRec.RelativePath, out fullPath, out pErr) && File.Exists(fullPath))
                {
                    var viewItem = new ToolStripMenuItem("查看原图");
                    viewItem.Click += delegate { OpenSavedImageFile(fullPath); };
                    _deviceRowMenu.Items.Add(viewItem);
                }
            }

            if (widget.Visited)
            {
                var recapItem = new ToolStripMenuItem("原位重截「" + device + "」（更新原文件不增编号）");
                recapItem.Enabled = ScreenshotAvailable;
                recapItem.Click += delegate { BeginRecaptureForDevice(device); };
                _deviceRowMenu.Items.Add(recapItem);

                var unmarkItem = new ToolStripMenuItem("撤销已点（仅取消勾选）");
                unmarkItem.Click += delegate { OnUnmarkDeviceClicked(device); };
                _deviceRowMenu.Items.Add(unmarkItem);

                if (activeRec != null && activeRec.Ownership == CaptureOwnershipKind.Owned)
                {
                    var withdrawItem = new ToolStripMenuItem("撤回并移入备份区…");
                    withdrawItem.Click += delegate { OnWithdrawDeviceClicked(device, activeRec); };
                    _deviceRowMenu.Items.Add(withdrawItem);
                }
            }

            if (withdrawnRec != null)
            {
                var restoreItem = new ToolStripMenuItem("从撤回备份恢复「" + device + "」");
                restoreItem.Click += delegate { OnRestoreWithdrawnDeviceClicked(device, withdrawnRec); };
                _deviceRowMenu.Items.Add(restoreItem);
            }

            _deviceRowMenu.Items.Add(new ToolStripSeparator());
            var openFolderItem = new ToolStripMenuItem("打开今日巡检目录");
            openFolderItem.Click += delegate { OpenInspectionFolders(); };
            _deviceRowMenu.Items.Add(openFolderItem);

            Control anchor = sourceControl ?? widget.Panel;
            if (anchor != null && !anchor.IsDisposed)
                _deviceRowMenu.Show(anchor, location);
        }

        private void OnDeviceRowPaint(object sender, PaintEventArgs e)
        {
            var panel = (Panel)sender;
            var widget = panel.Tag as DeviceRowWidget;
            if (widget == null)
                return;

            bool waitingTarget = _stateMachine.State == PanelState.Waiting
                && string.Equals(widget.Device, _stateMachine.CurrentDevice, StringComparison.OrdinalIgnoreCase);
            bool capturingTarget = _stateMachine.State == PanelState.Capturing
                && string.Equals(widget.Device, _stateMachine.CurrentDevice, StringComparison.OrdinalIgnoreCase);

            if (waitingTarget || capturingTarget)
            {
                Color activeColor = waitingTarget ? WarningColor : AccentColor;
                using (var pen = new Pen(activeColor, 2f))
                {
                    e.Graphics.DrawRectangle(pen, 1, 1, panel.Width - 3, panel.Height - 3);
                }
                using (var bar = new SolidBrush(activeColor))
                {
                    e.Graphics.FillRectangle(bar, 0, 0, Math.Max(3, M(3)), panel.Height);
                }
            }
            else
            {
                using (var pen = new Pen(BorderColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
                }
                if (panel.Focused)
                {
                    using (var focusPen = new Pen(UiTheme.AccentBorderColor, 1f))
                    {
                        e.Graphics.DrawRectangle(focusPen, 2, 2, panel.Width - 5, panel.Height - 5);
                    }
                }
            }

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int circleSize = M(16);
            int cx = M(10);
            int cy = (panel.Height - circleSize) / 2;

            if (waitingTarget)
            {
                using (var brush = new SolidBrush(WarningColor))
                    e.Graphics.FillEllipse(brush, cx, cy, circleSize, circleSize);
                int inner = Math.Max(4, M(6));
                using (var brush = new SolidBrush(Color.White))
                    e.Graphics.FillEllipse(brush, cx + (circleSize - inner) / 2, cy + (circleSize - inner) / 2, inner, inner);
            }
            else if (capturingTarget)
            {
                using (var brush = new SolidBrush(AccentColor))
                    e.Graphics.FillEllipse(brush, cx, cy, circleSize, circleSize);
                int inner = Math.Max(4, M(6));
                using (var brush = new SolidBrush(Color.White))
                    e.Graphics.FillEllipse(brush, cx + (circleSize - inner) / 2, cy + (circleSize - inner) / 2, inner, inner);
            }
            else if (widget.Visited)
            {
                using (var brush = new SolidBrush(SuccessColor))
                    e.Graphics.FillEllipse(brush, cx, cy, circleSize, circleSize);
                using (var pen = new Pen(Color.White, Math.Max(1.5f, (float)(1.8 * ScaleFactor))))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    Point[] pts = new[]
                    {
                        new Point(cx + M(4), cy + M(8)),
                        new Point(cx + M(7), cy + M(11)),
                        new Point(cx + M(12), cy + M(5))
                    };
                    e.Graphics.DrawLines(pen, pts);
                }
            }
            else
            {
                using (var pen = new Pen(BorderColor, Math.Max(1f, (float)ScaleFactor)))
                    e.Graphics.DrawEllipse(pen, cx, cy, circleSize, circleSize);
            }
        }

        private static void DisposeToolStripItems(ToolStripItemCollection items)
        {
            if (items == null)
                return;
            for (int i = 0; i < items.Count; i++)
            {
                ToolStripItem item = items[i];
                if (item != null)
                    item.Dispose();
            }
        }

        private void RebuildCredentialControls()
        {
            foreach (Control old in _credentialControls)
            {
                if (_deviceToolTip != null)
                    _deviceToolTip.SetToolTip(old, null);
                _credentialZonePanel.Controls.Remove(old);
                old.Dispose();
            }
            _credentialControls.Clear();

            if (_config.IsCredentialCollapsed)
                return;

            if (_config.Credentials.Count == 0)
            {
                Control hint = CreateHintLabel("尚未配置凭据，点击去设置添加", AccentColor, M(PanelLayout.SchemeBCredentialHeight));
                hint.Cursor = Cursors.Hand;
                hint.Click += OnSettingsClicked;
                _credentialControls.Add(hint);
                _credentialZonePanel.Controls.Add(hint);
                return;
            }

            for (int i = 0; i < _config.Credentials.Count; i++)
            {
                CredentialEntry entry = _config.Credentials[i];
                var button = new Button
                {
                    Text = entry.NeedsReset ? entry.Title + "（需重设）" : entry.Title,
                    Tag = entry,
                    Font = Font12,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = ButtonBackColor,
                    ForeColor = entry.NeedsReset ? ErrorColor : PrimaryTextColor,
                    TextAlign = ContentAlignment.MiddleLeft,
                    AutoEllipsis = true,
                    Padding = new Padding(M(22), 0, M(6), 0),
                    Cursor = Cursors.Hand,
                    AccessibleName = "凭据：" + entry.Title
                };
                button.FlatAppearance.BorderColor = BorderColor;
                button.FlatAppearance.BorderSize = 1;
                button.FlatAppearance.MouseOverBackColor = SurfaceColor;
                button.Paint += PaintCredentialCopyIcon;
                button.Click += OnCredentialButtonClicked;
                _credentialControls.Add(button);
                _credentialZonePanel.Controls.Add(button);
            }
            RefreshCredentialButtonVisuals();
        }

        private bool IsActiveCopiedCredential(CredentialEntry entry)
        {
            return entry != null
                && !entry.NeedsReset
                && !string.IsNullOrEmpty(_copiedCredentialTitle)
                && string.Equals(entry.Title, _copiedCredentialTitle, StringComparison.OrdinalIgnoreCase);
        }

        private void RefreshCredentialButtonVisuals()
        {
            for (int i = 0; i < _credentialControls.Count; i++)
            {
                var btn = _credentialControls[i] as Button;
                if (btn == null) continue;
                var entry = btn.Tag as CredentialEntry;
                if (entry == null) continue;

                bool active = IsActiveCopiedCredential(entry);
                if (entry.NeedsReset)
                {
                    btn.BackColor = ButtonBackColor;
                    btn.ForeColor = ErrorColor;
                    btn.Font = Font12;
                    btn.FlatAppearance.BorderColor = BorderColor;
                    btn.FlatAppearance.MouseOverBackColor = SurfaceColor;
                }
                else if (active)
                {
                    btn.BackColor = AccentSoftColor;
                    btn.ForeColor = AccentColor;
                    btn.Font = Font12Bold;
                    btn.FlatAppearance.BorderColor = AccentColor;
                    btn.FlatAppearance.MouseOverBackColor = AccentSoftColor;
                }
                else
                {
                    btn.BackColor = ButtonBackColor;
                    btn.ForeColor = PrimaryTextColor;
                    btn.Font = Font12;
                    btn.FlatAppearance.BorderColor = BorderColor;
                    btn.FlatAppearance.MouseOverBackColor = SurfaceColor;
                }
                if (_deviceToolTip != null)
                {
                    string hkSuffix = !string.IsNullOrEmpty(entry.Hotkey) ? " [" + entry.Hotkey + "]" : string.Empty;
                    string tip = active && _config.AutoClearClipboard && _credentialCountdownSeconds > 0
                        ? "已复制「" + entry.Title + "」，" + _credentialCountdownSeconds + " 秒后自动清空" + hkSuffix
                        : (active ? "已复制「" + entry.Title + "」" + hkSuffix : "复制凭据：" + entry.Title + hkSuffix);
                    _deviceToolTip.SetToolTip(btn, tip);
                }
                btn.Invalidate();
            }
        }

        private void PaintCredentialCopyIcon(object sender, PaintEventArgs e)
        {
            var btn = (Button)sender;
            var entry = btn.Tag as CredentialEntry;
            Color ink = entry != null && entry.NeedsReset
                ? ErrorColor
                : (IsActiveCopiedCredential(entry) ? AccentColor : WeakTextColor);
            int iconX = M(8);
            int iconY = (btn.Height - M(12)) / 2;
            int backW = M(7);
            int backH = M(9);
            float stroke = Math.Max(1f, (float)ScaleFactor);
            e.Graphics.SmoothingMode = SmoothingMode.None;
            using (var pen = new Pen(ink, stroke))
            {
                e.Graphics.DrawRectangle(pen, iconX, iconY, backW, backH);
                using (var bg = new SolidBrush(btn.BackColor))
                    e.Graphics.FillRectangle(bg, iconX + M(3), iconY + M(3), backW, backH);
                e.Graphics.DrawRectangle(pen, iconX + M(3), iconY + M(3), backW, backH);
            }
        }

        /// <summary>空态提示行：虚线边（Paint 自绘）、指定文字色。</summary>
        private Label CreateHintLabel(string text, Color foreColor, int height)
        {
            var hint = new Label
            {
                Text = text,
                Font = Font12,
                ForeColor = foreColor,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(M(10), 0, M(8), 0),
                Size = new Size(ContentWidthNow, height),
                Location = new Point(M(SideMargin), 0)
            };
            hint.Paint += delegate(object sender, PaintEventArgs e)
            {
                var label = (Label)sender;
                using (var pen = new Pen(BorderColor))
                {
                    pen.DashStyle = DashStyle.Dash;
                    e.Graphics.DrawRectangle(pen, 0, 0, label.Width - 1, label.Height - 1);
                }
            };
            return hint;
        }

        private void UpdateCredentialHeader()
        {
            if (_credentialArrowLabel != null)
                _credentialArrowLabel.Invalidate();
            if (_credentialSubLabel == null)
                return;
            if (!string.IsNullOrEmpty(_copiedCredentialTitle))
            {
                if (_config.AutoClearClipboard)
                {
                    _credentialSubLabel.Text = _credentialCountdownSeconds > 0
                        ? "已复制，" + _credentialCountdownSeconds + " 秒后清空"
                        : "正在清空剪贴板…";
                }
                else
                {
                    _credentialSubLabel.Text = "已复制（自动清空已关闭）";
                }
                _credentialSubLabel.ForeColor = AccentColor;
            }
            else
            {
                _credentialSubLabel.Text = string.Empty;
                _credentialSubLabel.ForeColor = WeakTextColor;
            }
            PositionCredentialSubLabel();
        }

        private void PositionCredentialSubLabel()
        {
            if (_credentialSubLabel == null || _credentialHeaderLabel == null || _credentialArrowLabel == null)
                return;
            _credentialSubLabel.Location = new Point(
                Math.Max(_credentialHeaderLabel.Right + M(8), _credentialArrowLabel.Left - _credentialSubLabel.Width - M(6)),
                M(3));
        }

        private void UpdateDeviceHeader()
        {
            if (_deviceArrowLabel != null)
                _deviceArrowLabel.Invalidate();
            PositionDeviceSubLabel();
        }

        private void PositionDeviceSubLabel()
        {
            if (_deviceSubLabel == null || _deviceHeaderLabel == null || _deviceArrowLabel == null)
                return;
            _deviceSubLabel.Location = new Point(
                Math.Max(_deviceHeaderLabel.Right + M(8), _deviceArrowLabel.Left - _deviceSubLabel.Width - M(6)),
                M(3));
        }

        /// <summary>
        /// 截图区折叠切换（v1.0.3，与凭据区同一套）：翻转状态 → BestEffort 保存 →
        /// 重建设备区 → 更新箭头 → Bottom 锚定重算高度。折叠不触碰选窗进行中状态。
        /// </summary>
        private void OnDeviceHeaderClicked(object sender, EventArgs e)
        {
            _config.IsDeviceCollapsed = !_config.IsDeviceCollapsed;
            SaveBestEffort(); // 失败不阻塞 UI（SaveBestEffort 内部处理）
            RebuildDeviceButtons();
            UpdateDeviceHeader();
            ApplyHeightAnchored();
            SyncRolloverUiIfIdle();
        }

        private void UpdateRootLabel()
        {
            if (_configWriteProtected)
            {
                _rootLabel.Text = "配置读取失败，点击此处重试（保存已暂停）";
                _rootLabel.ForeColor = ErrorColor;
                _openFolderButton.Text = "重试读取配置";
                if (_rootToolTip != null)
                    _rootToolTip.SetToolTip(_rootLabel, _configLoadError ?? string.Empty);
                _openFolderButton.Invalidate();
                return;
            }
            _openFolderButton.Text = "打开巡检文件夹";
            _rootLabel.Text = string.IsNullOrEmpty(_config.RootPath)
                ? "尚未设置保存目录"
                : _config.RootPath;
            _rootLabel.ForeColor = WeakTextColor;
            if (_rootToolTip != null)
            {
                _rootToolTip.SetToolTip(_rootLabel, string.IsNullOrEmpty(_config.RootPath) ? string.Empty : _config.RootPath);
                UpdateUsbSyncToolTip();
            }
            _openFolderButton.Invalidate();
        }

        private void UpdateUsbSyncToolTip()
        {
            if (_rootToolTip == null || _usbSyncButton == null || _config == null)
                return;
            string tip = string.IsNullOrEmpty(_config.UsbSyncRootPath)
                ? "设置 U盘目录并同步今日巡检文件"
                : "从U盘同步今日文件（" + _config.UsbSyncRootPath + "），右键可重设";
            _rootToolTip.SetToolTip(_usbSyncButton, tip);
        }

        // ---------- 交互 ----------

        private void OnQuickLinkButtonClicked(object sender, EventArgs e)
        {
            var btn = sender as Button;
            if (btn == null) return;
            var entry = btn.Tag as QuickLinkEntry;
            if (entry == null) return;
            string error;
            if (!_linkLauncher.TryOpen(entry.Url, out error))
                ShowFeedback("打开链接失败：" + error, true);
        }

        private void OnPlanToggleClicked(object sender, EventArgs e)
        {
            if (_session == null) return;
            bool next = !_session.PlanModeEnabled;
            _session.SetPlanModeEnabled(next);
            SaveBestEffort();
            RebuildPlanCard();
            RebuildDeviceButtons();
            RefreshStateVisuals();
            ApplyHeightAnchored();
        }

        private void OnToggleShowVisitedClicked(object sender, EventArgs e)
        {
            if (_session == null) return;
            _session.ToggleShowVisited();
            RebuildPlanCard();
            RebuildDeviceButtons();
            RefreshStateVisuals();
            ApplyHeightAnchored();
        }

        private void OnResetRoundClicked(object sender, EventArgs e)
        {
            if (_session == null) return;
            CancelWaitingIfActive();
            if (ShowScaledDialog(delegate { return new ResetRoundConfirmDialog(); }) != DialogResult.Yes)
                return;
            string progressErr;
            _session.ResetRound(out progressErr);
            RebuildPlanCard();
            RebuildDeviceButtons();
            RefreshStateVisuals();
            ApplyHeightAnchored();
            SyncRolloverUiIfIdle();
            if (!string.IsNullOrEmpty(progressErr))
                ShowPersistentFeedback("进度保存失败：" + progressErr, ErrorColor);
            else if (!_configWriteProtected && _deviceListError == null)
                ShowSuccessFeedback("已重置本轮巡检进度");
        }

        private void OnPlanRecoveryClicked(object sender, EventArgs e)
        {
            HandleProgressRecoveryAction();
        }

        private void HandleProgressRecoveryAction()
        {
            if (_session == null || !_session.HasProgressError)
                return;

            CancelWaitingIfActive();
            string err;
            if (!_session.IsProgressProtected)
            {
                if (_session.RetrySaveProgress(out err))
                {
                    RebuildPlanCard();
                    ApplyHeightAnchored();
                    RestoreOrClearAfterProgressRecovery();
                    ShowSuccessFeedback("巡检进度已重新保存");
                }
                else
                {
                    RebuildPlanCard();
                    ApplyHeightAnchored();
                    ShowProgressErrorFeedback();
                }
                return;
            }

            _modalDialogDepth++;
            try
            {
                string path = _progressStore != null ? _progressStore.Path : null;
                string progressErr = _session.ProgressError;
                DialogResult choice = ShowScaledDialog(delegate { return new ProgressRecoveryDialog(path, progressErr); });
                if (choice == DialogResult.Retry)
                {
                    if (_session.RetryLoadProgress(out err))
                    {
                        RefreshConfigState();
                        ApplyHeightAnchored();
                        ShowSuccessFeedback("已恢复读取巡检进度");
                    }
                    else
                    {
                        RebuildPlanCard();
                        ApplyHeightAnchored();
                        ShowProgressErrorFeedback();
                    }
                }
                else if (choice == DialogResult.Yes)
                {
                    string backupPath;
                    if (_session.BackupAndResetProgress(out backupPath, out err))
                    {
                        RefreshConfigState();
                        ApplyHeightAnchored();
                        ShowPersistentFeedback(
                            string.IsNullOrEmpty(backupPath)
                                ? "已重置本轮巡检进度"
                                : "坏进度已备份至：" + backupPath + "（已重置新轮）",
                            WarningColor);
                    }
                    else
                    {
                        RebuildPlanCard();
                        ApplyHeightAnchored();
                        ShowProgressErrorFeedback();
                    }
                }
            }
            finally
            {
                _modalDialogDepth--;
            }
        }

        private void RestoreOrClearAfterProgressRecovery()
        {
            if (!RestorePersistentFeedbackIfNeeded())
            {
                _feedbackPersistent = false;
                _feedbackTimer.Stop();
                _feedbackLabel.Text = string.Empty;
            }
        }

        private void OnWithdrawDeviceClicked(string device, CaptureRecord activeRec)
        {
            if (_coordinator == null || activeRec == null || string.IsNullOrEmpty(_config.RootPath))
                return;
            string expectedName = Path.GetFileName(activeRec.RelativePath ?? string.Empty);
            if (string.IsNullOrEmpty(expectedName))
                return;
            _modalDialogDepth++;
            try
            {
                using (var dlg = new WithdrawConfirmDialog(device, expectedName))
                {
                    if (dlg.ShowDialog(this) != DialogResult.Yes)
                        return;
                    if (!string.Equals(dlg.ConfirmedFileName, expectedName, StringComparison.OrdinalIgnoreCase))
                    {
                        ShowFeedback("文件名确认不匹配，已取消撤回。", true);
                        return;
                    }
                }
            }
            finally
            {
                _modalDialogDepth--;
            }

            InspectionProgressSnapshot withdrawSavedSnap = null;
            CorrectionResult res = _coordinator.WithdrawCapture(
                activeRec,
                _config.RootPath,
                _session != null ? _session.Plan.Date : _clock.Now.Date,
                delegate(CaptureRecord updated)
                {
                    if (_session == null) return true;
                    string pErr;
                    return _session.TryCommitWithdrawOrRestoreLocked(
                        device, false, updated, _coordinator.ExportRecords(),
                        out withdrawSavedSnap, out pErr);
                });
            if (!res.Success)
            {
                ShowPersistentFeedback("撤回失败：" + res.Error, ErrorColor);
                return;
            }
            if (_session != null && withdrawSavedSnap != null)
            {
                _session.Plan.ApplyAuthoritativeSnapshot(withdrawSavedSnap);
                _session.SyncPreflightBaseSnapshotFromPlan();
            }
            _thumbCache.RemoveByPrefix(activeRec.CaptureId ?? string.Empty);
            // P1-04：撤回后立即失效同日 Ctrl+Z 快捷目标
            if (string.Equals(_lastSavedCaptureId, activeRec.CaptureId, StringComparison.Ordinal))
            {
                _lastSavedDevice = null;
                _lastSavedPath = null;
                _lastSavedCaptureId = null;
                _lastSavedRevision = 0;
            }
            if (_reviewStrip != null && _reviewStrip.Visible
                && string.Equals(_reviewStrip.CurrentCaptureId, activeRec.CaptureId, StringComparison.Ordinal))
                _reviewStrip.Dismiss();
            RebuildPlanCard();
            RebuildDeviceButtons();
            RefreshStateVisuals();
            ApplyHeightAnchored();
            ShowSuccessFeedback("已移入撤回备份区（可右键原位恢复）：" + expectedName);
        }

        private void OnRestoreWithdrawnDeviceClicked(string device, CaptureRecord withdrawnRec)
        {
            if (_coordinator == null || withdrawnRec == null || string.IsNullOrEmpty(_config.RootPath))
                return;
            DateTime date = _session != null ? _session.Plan.Date : _clock.Now.Date;
            InspectionProgressSnapshot restoreSavedSnap = null;
            CorrectionResult res = _coordinator.RestoreWithdrawn(
                withdrawnRec,
                _config.RootPath,
                date,
                delegate(CaptureRecord updated)
                {
                    if (_session == null) return true;
                    string pErr;
                    return _session.TryCommitWithdrawOrRestoreLocked(
                        device, true, updated, _coordinator.ExportRecords(),
                        out restoreSavedSnap, out pErr);
                });
            if (!res.Success)
            {
                ShowPersistentFeedback("恢复失败：" + res.Error, ErrorColor);
                return;
            }
            if (_session != null && restoreSavedSnap != null)
            {
                _session.Plan.ApplyAuthoritativeSnapshot(restoreSavedSnap);
                _session.SyncPreflightBaseSnapshotFromPlan();
            }
            RebuildPlanCard();
            RebuildDeviceButtons();
            RefreshStateVisuals();
            ApplyHeightAnchored();
            ShowSuccessFeedback("已从撤回备份原位恢复：" + Path.GetFileName(withdrawnRec.RelativePath ?? string.Empty));
        }

        private void OnExportZipClicked(object sender, EventArgs e)
        {
            if (_saveInFlight || IsModalDialogOpen)
            {
                ShowFeedback("当前操作忙碌中，请稍候再打包", true);
                return;
            }
            if (_config == null || string.IsNullOrWhiteSpace(_config.RootPath))
            {
                ShowFeedback("请先设置截图根目录后再打包今日截图", true);
                return;
            }
            CancelWaitingIfActive();
            DateTime date = _session != null ? _session.Plan.Date : _clock.Now.Date;
            string parentDir = Path.GetDirectoryName(Path.GetFullPath(_config.RootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(parentDir))
                parentDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string defaultZip = Path.Combine(parentDir, "巡检截图-" + date.ToString("yyyy-MM-dd") + ".zip");
            List<CaptureRecord> snapshotRecords = _coordinator != null ? _coordinator.ExportRecords() : new List<CaptureRecord>();

            string chosenOutput = null;
            List<DailyZipManifestEntry> chosenManifest = null;
            _modalDialogDepth++;
            try
            {
                double dlgScale = ScaleFactor;
                UiTheme.UseFontScale(dlgScale);
                using (var dlg = new DailyZipPreviewDialog(_config.RootPath, snapshotRecords, _ownedVerifier, _txStore, date, defaultZip, dlgScale))
                {
                    UiTheme.ScaleLayout(dlg, dlgScale);
                    if (dlg.ShowDialog(this) != DialogResult.OK)
                        return;
                    chosenOutput = dlg.SelectedOutputPath;
                    chosenManifest = dlg.SelectedManifest;
                }
            }
            finally
            {
                _modalDialogDepth--;
            }

            if (string.IsNullOrWhiteSpace(chosenOutput) || chosenManifest == null || chosenManifest.Count == 0)
                return;

            ShowFeedback("正在校验并打包今日截图…", false);
            _exportZipButton.Enabled = false;
            string rootCopy = _config.RootPath;
            OwnedFileVerifier verifierCopy = _ownedVerifier;
            CaptureTransactionStore txCopy = _txStore;
            InspectionSessionController sessionCopy = _session;
            CaptureCoordinator coordCopy = _coordinator;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                DailyZipExportResult zipRes;
                try
                {
                    zipRes = DailyZipExporter.ExportVerifiedManifest(
                        rootCopy,
                        chosenManifest,
                        delegate
                        {
                            if (sessionCopy != null)
                            {
                                List<CaptureRecord> reloaded;
                                string rErr;
                                if (sessionCopy.TryReloadLatestRecords(out reloaded, out rErr))
                                    return reloaded;
                                return null;
                            }
                            return coordCopy != null ? coordCopy.ExportRecords() : new List<CaptureRecord>();
                        },
                        verifierCopy,
                        txCopy,
                        date,
                        chosenOutput,
                        System.Threading.CancellationToken.None);
                }
                catch (Exception ex)
                {
                    zipRes = new DailyZipExportResult { Success = false, OutputZipPath = chosenOutput, Error = "打包异常：" + ex.Message };
                }
                if (IsDisposed || _formClosing) return;
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (IsDisposed || _formClosing) return;
                        _exportZipButton.Enabled = true;
                        if (zipRes.Success)
                            ShowSuccessFeedback("已打包 " + zipRes.IncludedFileCount + " 张（" + (zipRes.ZipSizeBytes / 1024) + " KB）：" + Path.GetFileName(zipRes.OutputZipPath));
                        else
                            ShowPersistentFeedback("打包失败：" + zipRes.Error, ErrorColor);
                    }));
                }
                catch { }
            });
        }

        private void OnUnmarkDeviceClicked(string device)
        {
            if (_session == null || string.IsNullOrEmpty(device))
                return;
            string progressErr;
            if (_session.UnmarkDevice(device, out progressErr))
            {
                RebuildPlanCard();
                RebuildDeviceButtons();
                RefreshStateVisuals();
                ApplyHeightAnchored();
                SyncRolloverUiIfIdle();
                if (!string.IsNullOrEmpty(progressErr))
                    ShowPersistentFeedback("进度保存失败：" + progressErr, ErrorColor);
                else if (!RestorePersistentFeedbackIfNeeded())
                    ShowFeedback("已恢复未点：" + device, false);
            }
            else if (_session.HasPendingRolloverRefresh)
            {
                SyncRolloverUiIfIdle();
            }
        }

        private void OnDeviceRowActivated(string device)
        {
            if (string.IsNullOrEmpty(device) || !ScreenshotAvailable)
                return;

            string progressErr = null;
            InspectionPlanToken token = default(InspectionPlanToken);
            if (_session == null
                ? !_stateMachine.SelectDevice(device)
                : !_session.TrySelectDevice(device, out token, out progressErr))
            {
                return;
            }

            if (_stateMachine.State == PanelState.Waiting)
            {
                // P1-04：进入 Waiting 即刻收起旧回看条
                if (_reviewStrip != null && _reviewStrip.Visible)
                    _reviewStrip.Dismiss();
                // P0-01：若正在重截 A 却改点 B，立即清除 A 的重截目标，绝不串台写入 A！
                if (_recaptureModeActive && _recaptureTarget != null
                    && !string.Equals(_recaptureTarget.DeviceName, device, StringComparison.OrdinalIgnoreCase))
                {
                    _recaptureModeActive = false;
                    _recaptureTarget = null;
                }
                if (_session != null)
                {
                    // 仅绑定当前等待轮次令牌；不在点下设备时提前计入已点过，
                    // 只有真正截图并保存成功后才计入，确保右键/Esc/超时取消均不改变今日未点条数。
                    _waitingPlanToken = token;
                }
                OnStateChanged();
                if (!string.IsNullOrEmpty(progressErr))
                {
                    ShowPersistentFeedback("请点目标窗口（进度落盘失败：" + progressErr + "）", ErrorColor);
                }
                else
                {
                    ShowFeedback(
                        "请点目标窗口截取「" + _stateMachine.CurrentDevice + "」（右键、Esc 或再点取消）",
                        false);
                }
                return;
            }

            // 再次点击当前设备取消回 Idle（与 Esc/右键取消路径保持一致，不主动抢焦点）
            _waitingPlanToken = default(InspectionPlanToken);
            _recaptureModeActive = false;
            _recaptureTarget = null;
            OnStateChanged();
            SyncRolloverUiIfIdle();
            ShowFeedback("已取消选窗", false);
            TryMaybeShowCompletionPrompt();
        }

        private void OnCredentialHeaderClicked(object sender, EventArgs e)
        {
            _config.IsCredentialCollapsed = !_config.IsCredentialCollapsed;
            SaveBestEffort(); // 失败不阻塞 UI
            RebuildCredentialControls();
            UpdateCredentialHeader();
            ApplyHeightAnchored();
        }

        private void OnCredentialButtonClicked(object sender, EventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;
            var entry = button.Tag as CredentialEntry;
            CopyCredentialEntry(entry, false);
        }

        private void RebindCredentialHotkeys()
        {
            if (!IsHandleCreated || IsDisposed || _config == null || _hotkeyManager == null || IsModalDialogOpen)
                return;
            List<HotkeyBindingFailure> failures = _hotkeyManager.Bind(Handle, _config.Credentials);
            _hotkeyWarning = failures.Count > 0 ? failures[0].Error : null;
        }

        private void OnCredentialHotkeyTriggered(int credentialIndex)
        {
            if (_formClosing || IsDisposed || IsModalDialogOpen || _config == null || _config.Credentials == null)
                return;
            if (credentialIndex < 0 || credentialIndex >= _config.Credentials.Count)
                return;
            CopyCredentialEntry(_config.Credentials[credentialIndex], true);
        }

        private void CopyCredentialEntry(CredentialEntry entry, bool alsoPaste)
        {
            if (entry == null || _credentialService == null)
                return;

            // P0-03：先检查自动粘贴并发忙状态，忙碌时绝不提前改写剪贴板！
            bool pasteSlotAcquired = false;
            IntPtr targetHwnd = IntPtr.Zero;
            if (alsoPaste)
            {
                if (System.Threading.Interlocked.CompareExchange(ref _pasteInFlight, 1, 0) != 0)
                {
                    ShowFeedback("自动粘贴忙碌中，请稍后再试", true);
                    return;
                }
                pasteSlotAcquired = true;
                try
                {
                    targetHwnd = Environment.OSVersion.Platform == PlatformID.Win32NT
                        ? NativeMethods.GetForegroundWindow()
                        : IntPtr.Zero;
                }
                catch
                {
                    targetHwnd = IntPtr.Zero;
                }
            }

            CopyResult result = _credentialService.Copy(entry);
            switch (result)
            {
                case CopyResult.Copied:
                    uint expectedClipSeq = 0;
                    if (alsoPaste && Environment.OSVersion.Platform == PlatformID.Win32NT)
                    {
                        try { expectedClipSeq = NativeMethods.GetClipboardSequenceNumber(); }
                        catch { expectedClipSeq = 0; }
                    }
                    _copiedCredentialTitle = entry.Title;
                    if (_config.AutoClearClipboard)
                    {
                        _credentialCountdownSeconds = _clipboardGuard != null ? _clipboardGuard.ClearAfterSeconds : 30;
                        if (_credentialCountdownTimer != null)
                        {
                            _credentialCountdownTimer.Stop();
                            _credentialCountdownTimer.Start();
                        }
                        if (!alsoPaste)
                            ShowSuccessFeedback("已复制「" + entry.Title + "」（" + _credentialCountdownSeconds + " 秒后清空）");
                    }
                    else
                    {
                        _credentialCountdownSeconds = 0;
                        if (_credentialCountdownTimer != null)
                            _credentialCountdownTimer.Stop();
                        if (!alsoPaste)
                            ShowSuccessFeedback("已复制「" + entry.Title + "」");
                    }
                    RefreshCredentialButtonVisuals();
                    UpdateCredentialHeader();

                    if (alsoPaste)
                    {
                        string title = entry.Title;
                        int clearSec = _config.AutoClearClipboard ? _credentialCountdownSeconds : 0;
                        IPasteSimulator simulator = _pasteSimulator;
                        IntPtr capturedHwnd = targetHwnd;
                        uint capturedSeq = expectedClipSeq;
                        var worker = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
                        {
                            string pasteErr = null;
                            bool pasted = false;
                            try
                            {
                                var winSim = simulator as WindowsPasteSimulator;
                                if (winSim != null)
                                    pasted = winSim.TryPasteWithGuard(capturedHwnd, capturedSeq, true, out pasteErr);
                                else
                                    pasted = simulator != null && simulator.TryPaste(out pasteErr);
                            }
                            catch (Exception ex)
                            {
                                pasteErr = ex.Message;
                            }
                            finally
                            {
                                System.Threading.Interlocked.Exchange(ref _pasteInFlight, 0);
                            }
                            if (IsDisposed || _formClosing)
                                return;
                            try
                            {
                                BeginInvoke(new Action(delegate
                                {
                                    if (IsDisposed || _formClosing)
                                        return;
                                    if (pasted)
                                    {
                                        string msg = clearSec > 0
                                            ? "已复制并粘贴「" + title + "」（" + clearSec + " 秒后清空）"
                                            : "已复制并粘贴「" + title + "」";
                                        ShowSuccessFeedback(msg);
                                    }
                                    else
                                    {
                                        ShowFeedback("已复制「" + title + "」，已中止粘贴：" + (pasteErr ?? "未知错误"), true);
                                    }
                                }));
                            }
                            catch
                            {
                            }
                        }));
                        worker.IsBackground = true;
                        worker.Start();
                        pasteSlotAcquired = false;
                    }
                    break;
                case CopyResult.NeedsReset:
                    if (pasteSlotAcquired) System.Threading.Interlocked.Exchange(ref _pasteInFlight, 0);
                    if (string.Equals(_copiedCredentialTitle, entry.Title, StringComparison.OrdinalIgnoreCase))
                    {
                        _copiedCredentialTitle = null;
                        _credentialCountdownSeconds = 0;
                        if (_credentialCountdownTimer != null)
                            _credentialCountdownTimer.Stop();
                    }
                    entry.NeedsReset = true;
                    RebuildCredentialControls();
                    UpdateCredentialHeader();
                    ApplyHeightAnchored();
                    ShowFeedback("该凭据需重新设置，请到设置中重新填写", true);
                    break;
                default:
                    if (pasteSlotAcquired) System.Threading.Interlocked.Exchange(ref _pasteInFlight, 0);
                    ShowFeedback("复制失败，请重试", true);
                    break;
            }
        }

        private void OnCredentialCountdownTick(object sender, EventArgs e)
        {
            if (_formClosing || IsDisposed || string.IsNullOrEmpty(_copiedCredentialTitle) || !_config.AutoClearClipboard)
            {
                if (_credentialCountdownTimer != null)
                    _credentialCountdownTimer.Stop();
                return;
            }
            if (_credentialCountdownSeconds > 1)
            {
                _credentialCountdownSeconds--;
            }
            else
            {
                _credentialCountdownSeconds = 0;
                if (_credentialCountdownTimer != null)
                    _credentialCountdownTimer.Stop();
            }
            UpdateCredentialHeader();
            RefreshCredentialButtonVisuals();
        }

        private void OnClipboardCleared()
        {
            if (_formClosing || IsDisposed)
                return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(OnClipboardCleared)); }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                return;
            }
            if (_formClosing || IsDisposed)
                return;
            _copiedCredentialTitle = null;
            _credentialCountdownSeconds = 0;
            if (_credentialCountdownTimer != null)
                _credentialCountdownTimer.Stop();
            RefreshCredentialButtonVisuals();
            UpdateCredentialHeader();
            if (_stateMachine.State == PanelState.Idle && !_feedbackPersistent)
                ShowFeedback("剪贴板凭据已自动清空", false);
        }

        private void OnClipboardClearSkipped()
        {
            if (_formClosing || IsDisposed)
                return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(OnClipboardClearSkipped)); }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                return;
            }
            if (_formClosing || IsDisposed)
                return;
            _copiedCredentialTitle = null;
            _credentialCountdownSeconds = 0;
            if (_credentialCountdownTimer != null)
                _credentialCountdownTimer.Stop();
            RefreshCredentialButtonVisuals();
            UpdateCredentialHeader();
            if (_stateMachine.State == PanelState.Idle && !_feedbackPersistent)
                ShowFeedback("剪贴板内容已变更，已跳过自动清空", false);
        }

        private void OnSettingsClicked(object sender, EventArgs e)
        {
            if (_configWriteProtected && !RetryConfigLoad())
                return;
            if (_stateMachine.State == PanelState.Capturing || _saveInFlight)
            {
                ShowFeedback("正在截图或保存中，请稍后再打开设置", true);
                return;
            }
            CancelWaitingIfActive();

            double systemDpiScale = GetSystemDpiScale();
            bool anySaved = false;
            _modalDialogDepth++;
            if (_hotkeyManager != null)
                _hotkeyManager.UnbindAll();
            try
            {
                using (var form = new SettingsForm(_config, _store, _protector, systemDpiScale))
                {
                    if (_session != null)
                        form.SeedKnownDeviceIds(_session.Plan.ExportDeviceIds());
                    form.Saved += delegate
                    {
                        anySaved = true;
                        // 成功落盘即刷新运行态，不等 ShowDialog 返回；一次提交只走一次。
                        string prevRoot = _config != null ? _config.RootPath : null;
                        bool autoClearChanged =
                            ConfigStore.ShouldRebuildClipboardGuard(_config, form.ResultConfig);
                        _config = AppConfigCloner.Clone(form.ResultConfig);
                        _configRevision = _store.CurrentRevision;
                        _configWriteProtected = false;
                        _configLoadError = null;
                        EnsureConfigLists();
                        List<string> switchRecoveryWarnings = null;
                        if (!string.Equals(
                            CaptureDirectoryLock.NormalizeScopeKey(prevRoot),
                            CaptureDirectoryLock.NormalizeScopeKey(_config.RootPath),
                            StringComparison.Ordinal))
                        {
                            InvalidateTransientCaptureState();
                            switchRecoveryWarnings = RebindCaptureServicesForRoot(_config.RootPath, true, true);
                        }
                        else
                        {
                            PrivacyMode = _config.PrivacyMode;
                        }
                        _animations.ReduceMotion = VectorIcons.ShouldReduceMotion(_config.ReduceMotion);
                        ReconcilePendingRequestAfterSettings(form.LastAppliedDeviceRenames);
                        if (_coordinator != null && form.LastAppliedDeviceRenames != null)
                        {
                            for (int ri = 0; ri < form.LastAppliedDeviceRenames.Count; ri++)
                            {
                                var ren = form.LastAppliedDeviceRenames[ri];
                                if (ren != null)
                                    _coordinator.RenameDeviceRecords(ren.OldName, ren.NewName);
                            }
                        }
                        string progressErr = null;
                        if (_session != null)
                        {
                            _session.ApplySavedConfig(
                                _config,
                                form.LastAppliedDeviceRenames,
                                form.LastAppliedImportDeviceReplace,
                                out progressErr);
                        }
                        if (autoClearChanged)
                            RebuildClipboardGuard();
                        ApplyScaleAndRebuild(true, true);
                        ApplyConfiguredWindowPositionIfVisible();
                        if (!string.IsNullOrEmpty(progressErr)
                            || (_session != null && _session.HasProgressError))
                        {
                            string err = !string.IsNullOrEmpty(progressErr) ? progressErr : _session.ProgressError;
                            ShowPersistentFeedback("设置已应用，但进度保存失败：" + err, ErrorColor);
                        }
                        else if (switchRecoveryWarnings != null && switchRecoveryWarnings.Count > 0)
                        {
                            ShowPersistentFeedback("已切换根目录，检测到待核对事项：" + switchRecoveryWarnings[0], WarningColor);
                        }
                        else if (_deviceListError == null)
                        {
                            ShowSuccessFeedback("设置已应用");
                        }
                    };
                    form.ShowDialog(this);
                }
            }
            finally
            {
                _modalDialogDepth--;
                if (!IsModalDialogOpen)
                {
                    RebindCredentialHotkeys();
                    if (!string.IsNullOrEmpty(_hotkeyWarning)
                        && !_configWriteProtected
                        && _deviceListError == null
                        && (_session == null || !_session.HasProgressError)
                        && _pendingImage == null)
                    {
                        ShowFeedback((anySaved ? "设置已应用，但" : string.Empty) + _hotkeyWarning, true);
                    }
                }
            }
            SyncRolloverUiIfIdle();
            TryMaybeShowCompletionPrompt();
        }

        private void ReconcilePendingRequestAfterSettings(IReadOnlyList<DeviceRenameRecord> renames)
        {
            if (_pendingRequest == null || _saveInFlight)
                return;
            string nextRoot = !string.IsNullOrEmpty(_config.RootPath) ? _config.RootPath : _pendingRequest.RootPath;
            string nextPattern = _config.FolderNamePattern;
            string nextDevice = _pendingRequest.Device;
            if (renames != null && !string.IsNullOrEmpty(nextDevice))
            {
                for (int i = 0; i < renames.Count; i++)
                {
                    DeviceRenameRecord rename = renames[i];
                    if (rename == null || string.IsNullOrWhiteSpace(rename.OldName) || string.IsNullOrWhiteSpace(rename.NewName))
                        continue;
                    if (string.Equals(nextDevice, rename.OldName.Trim(), StringComparison.OrdinalIgnoreCase))
                        nextDevice = rename.NewName.Trim();
                }
            }
            _pendingRequest = new CaptureRequest(
                _pendingRequest.DeviceId,
                nextDevice,
                nextRoot,
                _pendingRequest.Date,
                _pendingRequest.RoundId,
                _pendingRequest.RequestId,
                nextPattern,
                _pendingRequest.PlanToken,
                _pendingRequest.OperationType,
                _pendingRequest.TargetCaptureId,
                _pendingRequest.ExpectedRevision,
                _pendingRequest.TargetRecordSnapshot);
        }

        private void OnRootLabelClicked(object sender, EventArgs e)
        {
            OpenInspectionFolders();
        }

        private void OnUsbSyncClicked(object sender, EventArgs e)
        {
            if (_configWriteProtected)
            {
                RetryConfigLoad();
                return;
            }
            if (string.IsNullOrEmpty(_config.RootPath))
            {
                ShowFeedback("尚未设置保存目录，请先在设置中选择", true);
                return;
            }
            if (string.IsNullOrEmpty(_config.UsbSyncRootPath))
            {
                PromptAndSaveUsbRootPath(true);
                return;
            }
            RunUsbSync();
        }

        private void PromptAndSaveUsbRootPath(bool syncAfterSelect)
        {
            if (_configWriteProtected)
            {
                RetryConfigLoad();
                return;
            }
            CancelWaitingIfActive();
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择 U盘巡检根目录（例如 D:\\巡检）";
                dialog.ShowNewFolderButton = false;
                if (!string.IsNullOrEmpty(_config.UsbSyncRootPath))
                    dialog.SelectedPath = _config.UsbSyncRootPath;
                DialogResult dr;
                _modalDialogDepth++;
                try
                {
                    dr = dialog.ShowDialog(this);
                }
                finally
                {
                    _modalDialogDepth--;
                }
                if (dr != DialogResult.OK || string.IsNullOrEmpty(dialog.SelectedPath))
                    return;

                string chosen = dialog.SelectedPath.Trim();
                string usbError = ConfigValidator.ValidateRootPath(chosen, "U盘目录");
                if (usbError != null)
                {
                    ShowFeedback("U盘目录无效：" + usbError, true);
                    return;
                }
                if (!string.IsNullOrEmpty(_config.RootPath)
                    && InspectionFileTransferService.PathsOverlap(_config.RootPath, chosen))
                {
                    ShowFeedback("U盘目录与当前截图目录不能重叠", true);
                    return;
                }

                string prev = _config.UsbSyncRootPath;
                _config.UsbSyncRootPath = chosen;
                ConfigSaveResult saved = SaveBestEffortResult();
                if (saved == null || !saved.Saved)
                {
                    _config.UsbSyncRootPath = prev;
                    ShowFeedback("U盘目录保存失败：" + (saved != null ? saved.Error : "未知错误"), true);
                    return;
                }
                UpdateUsbSyncToolTip();
                if (syncAfterSelect)
                    RunUsbSync();
                else
                    ShowSuccessFeedback("已设置 U盘目录：" + chosen);
            }
        }

        private void ClearUsbRootPathFromMain()
        {
            if (_configWriteProtected)
            {
                RetryConfigLoad();
                return;
            }
            if (string.IsNullOrEmpty(_config.UsbSyncRootPath))
                return;
            string prev = _config.UsbSyncRootPath;
            _config.UsbSyncRootPath = null;
            ConfigSaveResult saved = SaveBestEffortResult();
            if (saved == null || !saved.Saved)
            {
                _config.UsbSyncRootPath = prev;
                ShowFeedback("清除 U盘目录失败：" + (saved != null ? saved.Error : "未知错误"), true);
                return;
            }
            UpdateUsbSyncToolTip();
            ShowSuccessFeedback("已清除 U盘目录");
        }

        private void RunUsbSync()
        {
            string usbRoot = _config.UsbSyncRootPath;
            string targetRoot = _config.RootPath;
            string pattern = _config.FolderNamePattern;
            bool rolled;
            if (_session != null)
                _session.EnsureCurrentDayResetIfRolled(out rolled);
            DateTime now = _clock.Now;
            InspectionPlanToken token = _session != null ? _session.Plan.CurrentToken : default(InspectionPlanToken);
            if (_usbSyncButton != null)
                _usbSyncButton.Enabled = false;
            ShowFeedback("正在从U盘同步今日文件…", false);

            var worker = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
            {
                UsbSyncResult syncResult;
                try
                {
                    syncResult = _fileTransferService.SyncFromUsb(
                        usbRoot, targetRoot, pattern, now);
                }
                catch (Exception ex)
                {
                    syncResult = new UsbSyncResult
                    {
                        Status = UsbSyncStatus.Error,
                        Error = "U盘同步失败：" + ex.Message
                    };
                }
                if (IsDisposed || _formClosing)
                    return;
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (_usbSyncButton != null && !_usbSyncButton.IsDisposed)
                            _usbSyncButton.Enabled = true;
                        if (IsDisposed || _formClosing)
                            return;
                        if (syncResult.Status == UsbSyncStatus.Success)
                        {
                            if (_session != null && !string.IsNullOrEmpty(syncResult.SampleSavedFilePath))
                            {
                                string progressErr;
                                _session.RecordSaveSucceeded(syncResult.SampleSavedFilePath, token, out progressErr);
                                RebuildPlanCard();
                            }
                            if (syncResult.CopiedFileCount == 0 && syncResult.SkippedFileCount == 0)
                            {
                                ShowFeedback("U盘今日巡检目录为空", false);
                            }
                            else if (syncResult.CopiedFileCount == 0)
                            {
                                ShowSuccessFeedback("U盘文件已全部存在（跳过 " + syncResult.SkippedFileCount + " 个）");
                            }
                            else
                            {
                                string msg = "已从U盘同步 " + syncResult.CopiedFileCount + " 个文件";
                                if (syncResult.SkippedFileCount > 0)
                                    msg += "（跳过 " + syncResult.SkippedFileCount + " 个）";
                                ShowSuccessFeedback(msg);
                            }
                        }
                        else
                        {
                            ShowFeedback(syncResult.Error ?? "U盘同步失败", true);
                        }
                    }));
                }
                catch
                {
                }
            }));
            worker.IsBackground = true;
            worker.Start();
        }

        private void OpenInspectionFolders()
        {
            if (_configWriteProtected)
            {
                RetryConfigLoad();
                return;
            }
            if (string.IsNullOrEmpty(_config.RootPath))
            {
                ShowFeedback("尚未设置保存目录，请先在设置中选择", true);
                return;
            }
            CancelWaitingIfActive();
            if (_stateMachine.State == PanelState.Idle)
                SyncRolloverUiIfIdle();

            List<string> folders = _session != null
                ? _session.ResolveOpenFolders()
                : _folderNavigator.ResolveFolders(
                    _config.RootPath, _config.FolderNamePattern, _clock.Now, null);
            if (folders.Count == 0)
            {
                ShowFeedback(HasSavedPaths() ? "已保存的目录已不存在" : "今天尚无截图", true);
                return;
            }
            if (folders.Count == 1)
            {
                OpenSingleInspectionFolder(folders[0]);
                return;
            }

            string todayConfigured = null;
            try
            {
                todayConfigured = InspectionFileTransferService.ResolveTodayDirectory(
                    _config.RootPath, _config.FolderNamePattern, _clock.Now);
            }
            catch
            {
            }

            // 本轮有主目录和暂存目录等多处文件：让用户清晰选择打开哪一处，避免漏看暂存图
            if (_folderMenu != null)
            {
                DisposeToolStripItems(_folderMenu.Items);
                _folderMenu.Dispose();
                _folderMenu = null;
            }
            var menu = _folderMenu = new ContextMenuStrip();
            for (int i = 0; i < folders.Count; i++)
            {
                string folder = folders[i];
                bool isTodayConfigured = !string.IsNullOrEmpty(todayConfigured)
                    && string.Equals(
                        folder.TrimEnd('\\', '/'),
                        todayConfigured.TrimEnd('\\', '/'),
                        StringComparison.OrdinalIgnoreCase);
                var item = new ToolStripMenuItem((isTodayConfigured ? "今日目录：" : "暂存目录：") + folder);
                item.Click += delegate { OpenSingleInspectionFolder(folder); };
                menu.Items.Add(item);
            }
            menu.Items.Add(new ToolStripSeparator());
            var openAll = new ToolStripMenuItem("全部打开（" + folders.Count + " 个目录）");
            openAll.Click += delegate
            {
                for (int i = 0; i < folders.Count; i++)
                    OpenSingleInspectionFolder(folders[i]);
            };
            menu.Items.Add(openAll);
            menu.Show(_openFolderButton, new Point(0, 0));
        }

        private void OpenSingleInspectionFolder(string dir)
        {
            var worker = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
            {
                string latest = FindLatestPngInDirectory(dir);
                try
                {
                    if (latest != null)
                    {
                        using (Process proc = Process.Start("explorer.exe", "/select,\"" + latest + "\""))
                        {
                        }
                    }
                    else
                    {
                        string err;
                        if (!_folderNavigator.TryOpenFolder(dir, out err))
                            ReportFolderOpenError("打开文件夹失败：" + err);
                    }
                }
                catch (Exception ex)
                {
                    ReportFolderOpenError("打开文件夹失败：" + ex.Message);
                }
            }));
            worker.IsBackground = true;
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                try { worker.SetApartmentState(System.Threading.ApartmentState.STA); }
                catch { }
            }
            worker.Name = "InspectionWidget.OpenFolderWorker";
            worker.Start();
        }

        private static string FindLatestPngInDirectory(string dir)
        {
            string latest = null;
            DateTime latestTime = DateTime.MinValue;
            try
            {
                foreach (string file in Directory.GetFiles(dir, "*.png"))
                {
                    DateTime written = File.GetLastWriteTime(file);
                    if (latest == null || written > latestTime)
                    {
                        latest = file;
                        latestTime = written;
                    }
                }
            }
            catch
            {
                return null;
            }
            return latest;
        }

        private void ReportFolderOpenError(string message)
        {
            if (_formClosing || IsDisposed)
                return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (!_formClosing && !IsDisposed)
                        ShowFeedback(message, true);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        /// <summary>等待态视觉：设备标题行文案/颜色、按钮高亮与可用性、窗体边框。</summary>
        private void RefreshStateVisuals()
        {
            bool waiting = _stateMachine.State == PanelState.Waiting;
            bool capturing = _stateMachine.State == PanelState.Capturing;

            _deviceHeaderLabel.Text = waiting
                ? "请点击要截图的窗口"
                : (capturing ? "正在截图…" : "截图设备");
            _deviceHeaderLabel.Font = waiting ? Font13Bold : Font12Bold;
            _deviceHeaderLabel.ForeColor = waiting ? WarningColor : (capturing ? AccentColor : SecondaryTextColor);
            if (waiting)
            {
                _deviceSubLabel.Text = _stateMachine.CurrentDevice ?? "等待选窗";
                _deviceSubLabel.ForeColor = WarningColor;
            }
            else if (capturing)
            {
                _deviceSubLabel.Text = _stateMachine.CurrentDevice ?? "截图中";
                _deviceSubLabel.ForeColor = AccentColor;
            }
            else if (_session != null && _session.PlanModeEnabled && _session.Plan.TotalCount > 0)
            {
                int remaining = Math.Max(0, _session.Plan.TotalCount - _session.Plan.VisitedCount);
                _deviceSubLabel.Text = remaining == 0 ? "今日已全点" : ("待点 " + remaining + " 台");
                _deviceSubLabel.ForeColor = remaining == 0 ? SuccessColor : WeakTextColor;
            }
            else
            {
                _deviceSubLabel.Text = string.Empty;
                _deviceSubLabel.ForeColor = WeakTextColor;
            }
            PositionDeviceSubLabel();

            for (int i = 0; i < _deviceRows.Count; i++)
            {
                DeviceRowWidget row = _deviceRows[i];
                bool isWaitingTarget = waiting && string.Equals(row.Device, _stateMachine.CurrentDevice, StringComparison.OrdinalIgnoreCase);
                bool isCapturingTarget = capturing && string.Equals(row.Device, _stateMachine.CurrentDevice, StringComparison.OrdinalIgnoreCase);

                if (isWaitingTarget)
                {
                    row.BaseBackColor = WarningSoftColor;
                    row.NameLabel.ForeColor = WarningColor;
                    row.NameLabel.Font = Font13Bold;
                    row.StatusLabel.Text = "等待选窗";
                    row.StatusLabel.ForeColor = WarningColor;
                }
                else if (isCapturingTarget)
                {
                    row.BaseBackColor = AccentSoftColor;
                    row.NameLabel.ForeColor = AccentColor;
                    row.NameLabel.Font = Font13Bold;
                    row.StatusLabel.Text = "截图中";
                    row.StatusLabel.ForeColor = AccentColor;
                }
                else if (row.Visited)
                {
                    row.BaseBackColor = UiTheme.VisitedBackColor;
                    row.NameLabel.ForeColor = ScreenshotAvailable ? PrimaryTextColor : WeakTextColor;
                    row.NameLabel.Font = Font13;
                    row.StatusLabel.Text = "已点过";
                    row.StatusLabel.ForeColor = SuccessColor;
                }
                else if (!waiting && !capturing
                    && string.Equals(row.Device, _config.LastDevice, StringComparison.OrdinalIgnoreCase))
                {
                    row.BaseBackColor = UiTheme.LastDeviceBackColor;
                    row.NameLabel.ForeColor = ScreenshotAvailable ? PrimaryTextColor : WeakTextColor;
                    row.NameLabel.Font = Font13;
                    row.StatusLabel.Text = "待截图";
                    row.StatusLabel.ForeColor = WeakTextColor;
                }
                else
                {
                    row.BaseBackColor = ButtonBackColor;
                    row.NameLabel.ForeColor = ScreenshotAvailable ? PrimaryTextColor : WeakTextColor;
                    row.NameLabel.Font = Font13;
                    row.StatusLabel.Text = "待截图";
                    row.StatusLabel.ForeColor = WeakTextColor;
                }

                row.ShowUnmark = row.Visited && !isWaitingTarget && !isCapturingTarget;
                row.UnmarkButton.Visible = row.ShowUnmark;
                row.StatusLabel.Font = Font11;
                row.UnmarkButton.Font = Font11;
                row.Panel.Enabled = ScreenshotAvailable;
                UpdateDeviceRowBackColor(row);
                LayoutSingleDeviceRow(row, row.Panel.Width, row.Panel.Height);
                row.Panel.Invalidate();
            }

            Invalidate();
        }

        // ---------- 选窗钩子接线（Task 3） ----------

        private void CancelWaitingIfActive()
        {
            if (_stateMachine == null || _stateMachine.State != PanelState.Waiting)
                return;
            _waitingSessionId = 0;
            _waitingPlanToken = default(InspectionPlanToken);
            _recaptureModeActive = false;
            _recaptureTarget = null;
            if (_stateMachine.Cancel())
                OnStateChanged();
        }

        private static bool IsTextInputFocused(Control root)
        {
            Control current = root;
            while (current != null)
            {
                if (current is TextBoxBase || current is ComboBox)
                    return true;
                var grid = current as DataGridView;
                if (grid != null && grid.IsCurrentCellInEditMode)
                    return true;
                var container = current as ContainerControl;
                if (container == null || container.ActiveControl == null || object.ReferenceEquals(container.ActiveControl, current))
                    break;
                current = container.ActiveControl;
            }
            return false;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // P1-04：仅在面板焦点内响应 Ctrl+Z，严格传已存 (CaptureId, Revision)，绝不无 ID 回退路径键
            if (keyData == (Keys.Control | Keys.Z)
                && !IsTextInputFocused(this)
                && _stateMachine != null && _stateMachine.State == PanelState.Idle
                && !string.IsNullOrEmpty(_lastSavedDevice)
                && !string.IsNullOrEmpty(_lastSavedCaptureId)
                && _lastSavedDate.Date == _clock.Now.Date
                && ScreenshotAvailable)
            {
                BeginRecaptureForDevice(_lastSavedDevice, _lastSavedCaptureId, _lastSavedRevision);
                return true;
            }
            if (keyData == Keys.Escape)
            {
                // P1-04：Esc 优先取消 Waiting 选窗，绝不被旧回看条吞掉！
                if (_stateMachine != null && _stateMachine.State == PanelState.Waiting)
                {
                    CancelWaitingIfActive();
                    ShowFeedback("已取消选窗", false);
                    return true;
                }
                if (_reviewStrip != null && _reviewStrip.Visible)
                {
                    _reviewStrip.Dismiss();
                    return true;
                }
            }
            if (!IsTextInputFocused(this) && _stateMachine != null && _stateMachine.State == PanelState.Idle && ShouldShowFocusTaskCard())
            {
                if (keyData == Keys.Up)
                {
                    MoveFocusTask(-1);
                    return true;
                }
                if (keyData == Keys.Down)
                {
                    MoveFocusTask(1);
                    return true;
                }
                if ((keyData == Keys.Enter || keyData == Keys.Space) && !(ActiveControl is Button))
                {
                    string dev = ResolveFocusedDeviceName();
                    if (!string.IsNullOrEmpty(dev) && ScreenshotAvailable)
                    {
                        if (_session != null && _session.Plan.IsVisited(dev))
                            BeginRecaptureForDevice(dev);
                        else
                            OnDeviceRowActivated(dev);
                        return true;
                    }
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void ShowReviewStripAsync(string deviceName, string fullPath, string captureId, int revision, bool isStaged)
        {
            if (_reviewStrip == null || IsDisposed || _formClosing || !Visible)
                return;
            _reviewStrip.UpdateMetrics(CurrentMetrics);
            _reviewStrip.PrivacyMode = _privacyMode;
            int generation = _reviewStrip.ShowCapture(deviceName, fullPath, captureId, revision, isStaged, null);
            LayoutSections();

            // 8px 滑入动效（140ms，减少动效模式直达终态）
            int bottomHeight = _bottomPanel != null ? _bottomPanel.Height : M(PanelLayout.SchemeBFooterHeight);
            int stripHeight = _reviewStrip.Height;
            int targetTop = ClientSize.Height - bottomHeight - stripHeight;
            _reviewStrip.SetRestingTop(targetTop);
            _animations.ReduceMotion = VectorIcons.ShouldReduceMotion(_config != null && _config.ReduceMotion);
            _animations.Animate(
                "review-strip-in",
                targetTop + M(8),
                targetTop,
                AnimationScheduler.StripInMs,
                delegate(double y)
                {
                    if (_reviewStrip != null && !_reviewStrip.IsDisposed && _reviewStrip.Visible)
                        _reviewStrip.Top = (int)Math.Round(y);
                });

            if (_privacyMode || string.IsNullOrWhiteSpace(fullPath))
                return;
            string capturedPath = fullPath;
            string cacheKey = !string.IsNullOrEmpty(captureId)
                ? ThumbnailCache.BuildCacheKey(captureId, revision)
                : capturedPath;
            _thumbCache.RequestAsync(capturedPath, cacheKey, M(64), M(64), delegate(string key, Bitmap thumb)
            {
                if (IsDisposed || _formClosing || _reviewStrip == null || _reviewStrip.IsDisposed)
                {
                    if (thumb != null) thumb.Dispose();
                    return;
                }
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (!IsDisposed && _reviewStrip != null && _reviewStrip.MatchesToken(captureId, revision, generation))
                        {
                            _reviewStrip.SetThumbnail(thumb);
                        }
                        else if (thumb != null)
                        {
                            thumb.Dispose();
                        }
                    }));
                }
                catch
                {
                    if (thumb != null) thumb.Dispose();
                }
            });
        }

        private void BeginRecaptureForDevice(string device)
        {
            BeginRecaptureForDevice(device, null, 0);
        }

        private void BeginRecaptureForDevice(string device, string expectedCaptureId, int expectedRevision)
        {
            if (string.IsNullOrWhiteSpace(device) || !ScreenshotAvailable)
                return;
            if (_reviewStrip != null && _reviewStrip.Visible)
                _reviewStrip.Dismiss();

            CaptureRecord active = null;
            if (_coordinator != null)
            {
                if (!string.IsNullOrEmpty(expectedCaptureId))
                {
                    CaptureRecord exact = _coordinator.FindByCaptureId(expectedCaptureId);
                    if (exact != null
                        && (exact.Status == CaptureRecordStatus.Active || exact.Status == CaptureRecordStatus.Staged)
                        && (expectedRevision <= 0 || exact.Revision == expectedRevision))
                    {
                        active = exact.Clone();
                    }
                    else
                    {
                        ShowFeedback("原截图记录已失效或已变更，已取消快捷重截。", true);
                        _lastSavedCaptureId = null;
                        _lastSavedRevision = 0;
                        return;
                    }
                }
                else
                {
                    active = _coordinator.FindLatestActiveForDevice(device);
                }
            }

            if (active != null && active.Ownership == CaptureOwnershipKind.Owned)
            {
                _recaptureModeActive = true;
                _recaptureTarget = active.Clone();
            }
            else if (active != null && active.Ownership != CaptureOwnershipKind.Owned)
            {
                _recaptureModeActive = false;
                _recaptureTarget = null;
                ShowFeedback("旧图或外来图不可原位覆盖，已切换为「另存新图」模式", false);
            }
            else
            {
                _recaptureModeActive = false;
                _recaptureTarget = null;
            }

            OnDeviceRowActivated(device);
            if (_stateMachine != null && _stateMachine.State == PanelState.Waiting)
            {
                ShowFeedback(
                    _recaptureModeActive
                        ? "原位重截「" + device + "」，原图保留至新图保存成功"
                        : "请点目标窗口截取「" + device + "」",
                    false);
            }
            else
            {
                _recaptureModeActive = false;
                _recaptureTarget = null;
            }
        }

        private void OpenSavedImageFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                ShowFeedback("截图文件不存在或已移动", true);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = filePath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ShowFeedback("无法打开截图：" + ex.Message, true);
            }
        }

        private void OnStateChanged()
        {
            RefreshStateVisuals();
            if (_stateMachine.State == PanelState.Waiting)
            {
                try
                {
                    // Bounds 随拖动变化，Start 时取当前值；等待态期间禁用拖动（见
                    // OnDragMouseDown），保证 selfBounds 在整个等待期有效。
                    // Start 返回钩子会话号：已在运行（Waiting 内切换设备）返回现行
                    // 会话号、守卫不变；新会话则更新守卫（M-3 代次守卫）。
                    _waitingSessionId = _hooks.Start(this.Bounds);
                    StartTargetHoverHighlight();
                }
                catch (Exception ex)
                {
                    StopTargetHoverHighlight();
                    _waitingSessionId = 0;
                    _waitingPlanToken = default(InspectionPlanToken);
                    _stateMachine.Cancel();
                    RefreshStateVisuals();
                    _hooks.Stop();
                    ShowFeedback("选窗启动失败：" + ex.Message, true);
                }
            }
            else
            {
                StopTargetHoverHighlight();
                _hooks.Stop();
            }
        }

        private IntPtr GetTargetOverlayHandle()
        {
            return _targetOverlay != null && !_targetOverlay.IsDisposed && _targetOverlay.IsHandleCreated
                ? _targetOverlay.Handle
                : IntPtr.Zero;
        }

        private void StartTargetHoverHighlight()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT
                || !(_hooks is HookManager)
                || IsDisposed
                || _formClosing
                || !Visible)
            {
                return;
            }
            if (_targetOverlay == null || _targetOverlay.IsDisposed)
                _targetOverlay = new TargetHighlightOverlay();
            if (_targetHoverTimer == null)
            {
                _targetHoverTimer = new Timer { Interval = 50 };
                _targetHoverTimer.Tick += OnTargetHoverTick;
            }
            _targetHoverTimer.Start();
            UpdateTargetHoverHighlight();
        }

        private void StopTargetHoverHighlight()
        {
            if (_targetHoverTimer != null)
                _targetHoverTimer.Stop();
            if (_targetOverlay != null && !_targetOverlay.IsDisposed)
                _targetOverlay.HideOverlay();
        }

        private void OnTargetHoverTick(object sender, EventArgs e)
        {
            UpdateTargetHoverHighlight();
        }

        private void UpdateTargetHoverHighlight()
        {
            if (_targetOverlay == null || _targetOverlay.IsDisposed)
                return;
            if (_stateMachine.State != PanelState.Waiting || IsDisposed || _formClosing || !Visible)
            {
                StopTargetHoverHighlight();
                return;
            }
            try
            {
                ResolveResult hovered = WindowResolver.ResolveTopLevel(
                    Cursor.Position, this.Handle, GetTargetOverlayHandle());
                Rectangle bounds;
                if (hovered.Reason == ResolveReason.Ok
                    && WindowResolver.TryGetTargetBounds(hovered.Hwnd, out bounds))
                {
                    _targetOverlay.ShowTarget(bounds, Math.Max(2, M(3)));
                }
                else
                {
                    _targetOverlay.HideOverlay();
                }
            }
            catch
            {
                _targetOverlay.HideOverlay();
            }
        }

        /// <summary>
        /// 外部点击选窗：先解析目标再决定状态转移——只有命中有效窗口才
        /// BeginCapture（状态机无 Capturing→Waiting 转移，排除分支必须留在 Waiting）。
        /// </summary>
        private void OnHookExternalClick(Point pt, int sessionId)
        {
            if (_formClosing || IsDisposed)
                return;
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action<Point, int>(OnHookExternalClick), pt, sessionId);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
                return;
            }
            if (_formClosing || IsDisposed)
                return;
            // 代次守卫（M-3）：事件所属会话号与当前 Waiting 会话不一致 →
            // 上一会话的迟到事件，直接丢弃，不解析不转移状态。
            if (sessionId != _waitingSessionId)
                return;
            if (_stateMachine.State != PanelState.Waiting)
                return;

            if (_targetOverlay != null && !_targetOverlay.IsDisposed)
                _targetOverlay.HideOverlay();
            ResolveResult result = WindowResolver.ResolveTopLevel(pt, this.Handle, GetTargetOverlayHandle());
            switch (result.Reason)
            {
                case ResolveReason.Excluded:
                    ShowFeedback("点到桌面/任务栏，已忽略，请点目标窗口", true);
                    // 保持 Waiting 并重启钩子（新一轮 30 秒超时）
                    RestartHooksWhileWaiting();
                    break;
                case ResolveReason.Minimized:
                    ShowFeedback("该窗口已最小化，请先打开", true);
                    _waitingPlanToken = default(InspectionPlanToken);
                    _stateMachine.Cancel();
                    OnStateChanged();
                    SyncRolloverUiIfIdle();
                    TryMaybeShowCompletionPrompt();
                    break;
                case ResolveReason.Ok:
                    if (!_stateMachine.BeginCapture())
                        return;
                    OnStateChanged(); // Capturing → 停钩
                    // 进 Capturing 即组请求快照（Task 5）：先同步跨日状态再与 Date 同刻采样 PlanToken，
                    // 避免跨午夜选窗时截图落入次日文件夹却被旧轮 Token 拒收。
                    if (_session != null)
                    {
                        bool rolled;
                        _session.EnsureCurrentDayResetIfRolled(out rolled);
                    }
                    DateTime captureDate = _clock.Now;
                    InspectionPlanToken captureToken = _session != null
                        ? _session.Plan.CurrentToken
                        : _waitingPlanToken;
                    _waitingPlanToken = captureToken;
                    // P0-01：进入 Capturing 即固化完全不可变请求（若目标与当前设备不符绝不串台）
                    CaptureRecord snapRecap = (_recaptureModeActive
                        && _recaptureTarget != null
                        && string.Equals(_recaptureTarget.DeviceName, _stateMachine.CurrentDevice, StringComparison.OrdinalIgnoreCase))
                        ? _recaptureTarget.Clone()
                        : null;
                    _currentRequest = new CaptureRequest(
                        _session != null ? _session.Plan.GetOrCreateDeviceId(_stateMachine.CurrentDevice) : string.Empty,
                        _stateMachine.CurrentDevice,
                        _config.RootPath,
                        captureDate,
                        _session != null ? _session.Plan.RoundId : string.Empty,
                        _stateMachine.CurrentRequestId,
                        _config.FolderNamePattern,
                        captureToken,
                        snapRecap != null ? CaptureTxOperationType.Recapture : CaptureTxOperationType.NewCapture,
                        snapRecap != null ? snapRecap.CaptureId : null,
                        snapRecap != null ? snapRecap.Revision : 0,
                        snapRecap);
                    // 一旦固化到不可变请求即刻清空易变槽位
                    _recaptureModeActive = false;
                    _recaptureTarget = null;
                    if (_reviewStrip != null && _reviewStrip.Visible)
                        _reviewStrip.Dismiss(true);
                    OnTargetResolved(result, _stateMachine.CurrentRequestId);
                    break;
                default: // Gone
                    ShowFeedback("该窗口已关闭，请重新点选", true);
                    RestartHooksWhileWaiting();
                    break;
            }
        }

        /// <summary>
        /// 保持 Waiting 并重启钩子（新一轮 30 秒超时）：Excluded 与 Gone 两分支共用。
        /// 先 Stop 再 Start；Start 失败时 Cancel 状态机回 Idle、经既有集中入口
        /// OnStateChanged 停钩并刷新视觉，再给出失败反馈，与原两分支内联逻辑
        /// 的语义完全一致（OnStateChanged 在非 Waiting 时亦会 Stop，幂等无副作用）。
        /// </summary>
        private void RestartHooksWhileWaiting()
        {
            _hooks.Stop();
            try
            {
                // 重启产生新会话：更新守卫，旧会话迟到的点击事件将被丢弃（M-3）
                _waitingSessionId = _hooks.Start(this.Bounds);
            }
            catch (Exception ex)
            {
                _waitingSessionId = 0;
                _waitingPlanToken = default(InspectionPlanToken);
                _stateMachine.Cancel();
                OnStateChanged();
                ShowFeedback("选窗启动失败：" + ex.Message, true);
            }
        }

        private void OnHookCancelRequested()
        {
            if (_formClosing || IsDisposed)
                return;
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(OnHookCancelRequested));
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
                return;
            }
            if (_formClosing || IsDisposed)
                return;
            bool cancelled = _stateMachine.Cancel();
            if (!cancelled)
                return;
            _waitingPlanToken = default(InspectionPlanToken);
            _recaptureModeActive = false;
            _recaptureTarget = null;
            OnStateChanged();
            SyncRolloverUiIfIdle();
            ShowFeedback("已取消选窗", false);
            TryMaybeShowCompletionPrompt();
        }

        private void OnHookTimeoutElapsed()
        {
            if (_formClosing || IsDisposed)
                return;
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(OnHookTimeoutElapsed));
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
                return;
            }
            if (_formClosing || IsDisposed)
                return;
            bool cancelled = _stateMachine.Cancel();
            if (!cancelled)
                return;
            _waitingPlanToken = default(InspectionPlanToken);
            _recaptureModeActive = false;
            _recaptureTarget = null;
            OnStateChanged(); // 钩子已自停，Stop 幂等
            SyncRolloverUiIfIdle();
            ShowFeedback("等待超时，已取消", true);
            TryMaybeShowCompletionPrompt();
        }

        /// <summary>
        /// Task 4 接入点：状态机已 BeginCapture（Capturing）。截图引擎放工作线程
        /// 执行（PrintWindow 同步阻塞不能压 UI/钩子线程），结果 BeginInvoke 回 UI
        /// 线程处理；hideSelf/showSelf 由此处注入、用 Invoke 切 UI 线程改 Opacity
        /// 并等待完成（BitBlt 防自遮挡）。成功图由 OnCaptureCompleted 交 Task 5
        /// 保存链路（BeginSave）；失败路径 FailCapture 回 Idle 且经
        /// OnStateChanged 集中点停钩。
        /// </summary>
        private void OnTargetResolved(ResolveResult result, int requestId)
        {
            // M-1 守卫：保存（重试）在途时 _pendingImage 正在被工作线程编码，
            // 此时不得 Dispose 它、也不得发起新截图——直接忽略本次并提示，
            // 本次已 BeginCapture 的状态经 FailCapture 回 Idle，等保存完成后再截。
            if (_saveInFlight)
            {
                ShowFeedback("正在保存上一张，请稍候", true);
                _currentRequest = null;
                if (_stateMachine.FailCapture())
                    OnStateChanged();
                return;
            }

            // 新一次截图开始：上次保存失败待重试的旧图若仍未处理，先释放（Task 5 口径）
            if (_pendingImage != null)
            {
                _pendingImage.Dispose();
                _pendingGeneration++;
                _pendingImage = null;
                _pendingRequest = null;
            }

            IntPtr hwnd = result.Hwnd;
            string title = string.IsNullOrEmpty(result.Title) ? "（无标题）" : result.Title;
            CaptureMode mode = _config.CaptureMode;
            Rectangle selfBounds = this.Bounds;

            Action hideSelf = delegate
            {
                if (IsDisposed) return;
                Invoke(new Action(delegate
                {
                    _hiddenForCapture = true;
                    Opacity = 0;
                }));
            };
            Action showSelf = delegate
            {
                if (IsDisposed) return;
                Invoke(new Action(delegate
                {
                    Opacity = 1;
                    _hiddenForCapture = false;
                }));
            };

            var worker = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
            {
                CaptureOutcome outcome;
                try
                {
                    outcome = new WindowCapture().Capture(hwnd, mode, selfBounds, hideSelf, showSelf);
                }
                catch (Exception ex)
                {
                    outcome = new CaptureOutcome
                    {
                        Status = CaptureStatus.Failed,
                        Image = null,
                        Message = "截图异常：" + ex.Message
                    };
                }

                if (IsDisposed || _formClosing)
                {
                    if (outcome.Image != null) outcome.Image.Dispose();
                    return;
                }
                try
                {
                    BeginInvoke(new Action(delegate { OnCaptureCompleted(outcome, requestId, title); }));
                }
                catch (ObjectDisposedException)
                {
                    // 窗体正在关闭：迟到结果直接释放丢弃
                    if (outcome.Image != null) outcome.Image.Dispose();
                }
                catch (InvalidOperationException)
                {
                    if (outcome.Image != null) outcome.Image.Dispose();
                }
            }));
            worker.IsBackground = true;
            worker.Name = "InspectionWidget.CaptureWorker";
            worker.Start();
        }

        /// <summary>
        /// 截图结果回 UI 线程处理：先做迟到校验（requestId 与状态机 CurrentRequestId
        /// 比对，不一致直接 Dispose 图并丢弃），再按状态反馈并回 Idle。
        /// </summary>
        private void OnCaptureCompleted(CaptureOutcome outcome, int requestId, string title)
        {
            if (_formClosing || IsDisposed)
            {
                if (outcome != null && outcome.Image != null)
                    outcome.Image.Dispose();
                return;
            }
            if (requestId != _stateMachine.CurrentRequestId
                || _stateMachine.State != PanelState.Capturing)
            {
                if (outcome.Image != null) outcome.Image.Dispose();
                return;
            }

            bool completed = false;
            switch (outcome.Status)
            {
                case CaptureStatus.Ok:
                    // Task 5 保存链路：图交 BeginSave 在工作线程落盘，结果回 UI 后
                    // 才 CompleteCapture 回 Idle（见 OnSaveCompleted），此处不释放图。
                    if (outcome.Image == null)
                    {
                        ShowFeedback("截图失败，请重试", true);
                        completed = _stateMachine.FailCapture();
                        break;
                    }
                    // M-2 防御分支：请求快照缺失或代次不符时不再现组请求——现组
                    // 会用完成时刻的 _clock.Now 引入第二套日期口径，与「日期在采集
                    // 开始固定」相悖；该分支主路径不可达，直接释放图并 FailCapture。
                    if (_currentRequest == null || _currentRequest.RequestId != requestId)
                    {
                        outcome.Image.Dispose();
                        ShowFeedback("截图失败，请重试", true);
                        completed = _stateMachine.FailCapture();
                        break;
                    }
                    BeginSave(outcome.Image, _currentRequest, true);
                    break;
                case CaptureStatus.SuspectProtected:
                    ShowFeedback("该窗口可能受系统保护，截不到画面", true);
                    RestoreRecaptureTargetOnFailure(_currentRequest);
                    completed = _stateMachine.FailCapture();
                    break;
                case CaptureStatus.WindowGone:
                    ShowFeedback(string.IsNullOrEmpty(outcome.Message) ? "该窗口已关闭，请重新点选" : outcome.Message, true);
                    RestoreRecaptureTargetOnFailure(_currentRequest);
                    completed = _stateMachine.FailCapture();
                    break;
                default: // Failed
                    ShowFeedback(string.IsNullOrEmpty(outcome.Message) ? "截图失败，请重试" : outcome.Message, true);
                    RestoreRecaptureTargetOnFailure(_currentRequest);
                    completed = _stateMachine.FailCapture();
                    break;
            }

            if (completed)
            {
                OnStateChanged(); // 回 Idle → 集中点停钩（Capturing 时钩已停，幂等）
                SyncRolloverUiIfIdle();
                TryMaybeShowCompletionPrompt();
            }
        }

        private void RestoreRecaptureTargetOnFailure(CaptureRequest request)
        {
            // P0-01：抓图失败时保留原不可变重截请求供用户重试；仅在显式取消、切换其他设备或重置时清除
            if (request != null
                && request.OperationType == CaptureTxOperationType.Recapture
                && request.TargetRecordSnapshot != null)
            {
                _recaptureModeActive = true;
                _recaptureTarget = request.TargetRecordSnapshot.Clone();
            }
        }

        // ---------- 保存接线（Task 5） ----------

        /// <summary>
        /// 保存走工作线程（磁盘 IO 不压 UI 线程），结果 BeginInvoke 回 UI 线程。
        /// completesCapture=true 表示这是截图链路的保存：结果回来才结束 Capturing。
        /// </summary>
        private string AllocateRelativePngPath(string rootPath, string folderPattern, DateTime date, string deviceName)
        {
            string pattern = FolderNamePattern.Validate(folderPattern) == null ? folderPattern : FolderNamePattern.Default;
            string dateFolder = FolderNamePattern.Format(pattern, date);
            string dir = Path.Combine(rootPath, dateFolder);
            for (int n = 0; n <= 10000; n++)
            {
                string fileName = n == 0 ? (deviceName + ".png") : (deviceName + "-" + n + ".png");
                string full = Path.Combine(dir, fileName);
                if (!File.Exists(full))
                    return dateFolder.Replace('\\', '/') + "/" + fileName;
            }
            return dateFolder.Replace('\\', '/') + "/" + deviceName + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".png";
        }

        private void BeginSave(Bitmap image, CaptureRequest request, bool completesCapture)
        {
            _saveInFlight = true;
            int saveGeneration = _pendingGeneration;
            // P0-01：严格从不可变请求读取目标快照，绝不读取易变 _recaptureTarget 字段！
            CaptureRecord targetRec = request != null && request.OperationType == CaptureTxOperationType.Recapture
                ? request.TargetRecordSnapshot
                : null;
            CaptureCoordinator coordCopy = _coordinator;
            InspectionSessionController sessionCopy = _session;
            bool planModeCopy = sessionCopy != null && sessionCopy.PlanModeEnabled;
            // P0-05：在 UI 线程预先冻结基线快照，后台线程严禁读取共享 _session.Plan！
            InspectionProgressSnapshot uiBaseSnapshot = sessionCopy != null ? sessionCopy.Plan.CreateSnapshot() : null;
            var worker = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
            {
                StorageSaveResult result;
                CaptureRecord committedRec = null;
                InspectionProgressSnapshot committedSnapshot = null;
                try
                {
                    if (coordCopy != null && request != null && !string.IsNullOrEmpty(request.RootPath))
                    {
                        byte[] pngBytes;
                        using (var ms = new MemoryStream())
                        {
                            image.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                            pngBytes = ms.ToArray();
                        }

                        if (request.OperationType == CaptureTxOperationType.Recapture)
                        {
                            if (targetRec == null || !string.Equals(targetRec.CaptureId, request.TargetCaptureId, StringComparison.Ordinal))
                            {
                                result = new StorageSaveResult { Saved = false, Error = "尚未保存：重截目标快照丢失，已拒绝降级另存。" };
                            }
                            else
                            {
                                CorrectionResult recapRes = coordCopy.RecaptureInPlace(
                                    targetRec,
                                    request.Date,
                                    request.RootPath,
                                    pngBytes,
                                    delegate(CaptureRecord updated)
                                    {
                                        if (sessionCopy == null) return true;
                                        // P0-04 / P0-05：锁内重载权威磁盘合并保存并返回权威快照，后台零接触 UI 共享 Plan！
                                        string pErr;
                                        List<CaptureRecord> exp = coordCopy.ExportRecords();
                                        return sessionCopy.TryCommitPreparedCaptureLocked(
                                            uiBaseSnapshot, updated, exp,
                                            request.Date, request.RoundId, request.Device,
                                            null, false, true,
                                            out committedSnapshot, out pErr);
                                    });
                                if (recapRes.Success)
                                {
                                    committedRec = recapRes.UpdatedRecord;
                                    result = new StorageSaveResult { Saved = true, FullPath = recapRes.AffectedPath, UsedFallback = false };
                                }
                                else
                                {
                                    result = new StorageSaveResult { Saved = false, Error = "尚未保存：" + recapRes.Error };
                                }
                            }
                        }
                        else
                        {
                            string relPath = AllocateRelativePngPath(request.RootPath, request.FolderPattern, request.Date, request.Device);
                            CaptureCommitResult commitRes = coordCopy.CommitNewCapture(
                                request.DeviceId,
                                request.Device,
                                request.Date,
                                request.RoundId,
                                request.RootPath,
                                relPath,
                                pngBytes,
                                false,
                                delegate(CaptureRecord newRec)
                                {
                                    if (sessionCopy == null) return true;
                                    // P0-04 / P0-05：锁内重载权威磁盘合并保存并返回权威快照，后台零接触 UI 共享 Plan！
                                    string fullCommitted = Path.Combine(request.RootPath, newRec.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                                    List<CaptureRecord> exp = coordCopy.ExportRecords();
                                    string pErr;
                                    return sessionCopy.TryCommitPreparedCaptureLocked(
                                        uiBaseSnapshot, newRec, exp,
                                        request.Date, request.RoundId, request.Device,
                                        fullCommitted, planModeCopy, false,
                                        out committedSnapshot, out pErr);
                                });
                            if (commitRes.Success)
                            {
                                committedRec = coordCopy.LastCorrectable;
                                result = new StorageSaveResult { Saved = true, FullPath = commitRes.FullPath, UsedFallback = false };
                            }
                            else
                            {
                                // P0-05：彻底禁止绕回普通 ScreenshotSaver！事务失败必须如实拒写报错！
                                result = new StorageSaveResult
                                {
                                    Saved = false,
                                    Error = "尚未保存：" + (string.IsNullOrEmpty(commitRes.Error) ? "事务提交失败。" : commitRes.Error)
                                };
                            }
                        }
                    }
                    else
                    {
                        result = new StorageSaveResult { Saved = false, Error = "尚未保存：事务协调器或根目录未初始化。" };
                    }
                }
                catch (Exception ex)
                {
                    result = new StorageSaveResult { Saved = false, Error = "尚未保存：" + ex.Message };
                }

                if (IsDisposed || _formClosing)
                {
                    image.Dispose();
                    return;
                }
                try
                {
                    BeginInvoke(new Action(delegate { OnSaveCompletedCore(result, image, request, completesCapture, saveGeneration, committedRec, committedSnapshot); }));
                }
                catch (Exception)
                {
                    image.Dispose();
                }
            }));
            worker.IsBackground = true;
            worker.Name = "InspectionWidget.SaveWorker";
            worker.Start();
        }

        private void OnSaveCompleted(StorageSaveResult result, Bitmap image, CaptureRequest request, bool completesCapture, int saveGeneration)
        {
            OnSaveCompletedCore(result, image, request, completesCapture, saveGeneration, null, null);
        }

        private void OnSaveCompletedCore(StorageSaveResult result, Bitmap image, CaptureRequest request, bool completesCapture, int saveGeneration, CaptureRecord committedRec)
        {
            OnSaveCompletedCore(result, image, request, completesCapture, saveGeneration, committedRec, null);
        }

        private void OnSaveCompletedCore(StorageSaveResult result, Bitmap image, CaptureRequest request, bool completesCapture, int saveGeneration, CaptureRecord committedRec, InspectionProgressSnapshot committedSnapshot)
        {
            if (_formClosing || IsDisposed)
            {
                if (image != null)
                    image.Dispose();
                _saveInFlight = false;
                return;
            }
            if (result != null && result.Saved)
            {
                if (object.ReferenceEquals(_pendingImage, image))
                {
                    _pendingImage = null;
                    _pendingRequest = null;
                    _pendingGeneration++;
                }
                image.Dispose();
                _rootToolTip.SetToolTip(_rootLabel, result.FullPath);

                // P0-04 / P0-05：直接应用后台已落盘的权威磁盘快照，绝对不再二次自增 Revision！
                string progressErr = null;
                if (_session != null && committedSnapshot != null)
                {
                    _session.Plan.ApplyAuthoritativeSnapshot(committedSnapshot);
                    _session.SyncPreflightBaseSnapshotFromPlan();
                }
                else if (_session != null && committedRec == null)
                {
                    InspectionPlanToken token = request != null ? request.PlanToken : default(InspectionPlanToken);
                    string savedDevice = request != null ? request.Device : null;
                    _session.RecordSaveSucceeded(savedDevice, result.FullPath, token, out progressErr);
                }
                if (request != null && !string.IsNullOrEmpty(request.Device))
                {
                    _config.LastDevice = request.Device;
                    SaveBestEffort();
                }

                _saveInFlight = false;
                bool wasRecapture = request != null && request.OperationType == CaptureTxOperationType.Recapture;
                _recaptureModeActive = false;
                _recaptureTarget = null;
                if (completesCapture && _stateMachine.CompleteCapture())
                    OnStateChanged();

                AutoAdvanceFocusToNextUnvisited();
                SyncRolloverUiIfIdle();
                RebuildPlanCard();
                RebuildDeviceButtons();
                RefreshStateVisuals();
                ApplyHeightAnchored();

                string fileName = Path.GetFileName(result.FullPath);
                if (request != null && !string.IsNullOrEmpty(request.Device))
                {
                    _lastSavedDevice = request.Device;
                    _lastSavedPath = result.FullPath;
                    _lastSavedDate = request.Date.Date;
                    _lastSavedCaptureId = committedRec != null ? committedRec.CaptureId : null;
                    _lastSavedRevision = committedRec != null ? committedRec.Revision : 0;
                    ShowReviewStripAsync(request.Device, result.FullPath, _lastSavedCaptureId, _lastSavedRevision, result.UsedFallback);
                }
                string unresolvedProgressErr = !string.IsNullOrEmpty(progressErr)
                    ? progressErr
                    : (_session != null && _session.HasProgressError ? _session.ProgressError : null);
                if (!string.IsNullOrEmpty(unresolvedProgressErr))
                {
                    string prefix = result.UsedFallback
                        ? fileName + "（已暂存：" + result.FullPath + "），但进度落盘失败："
                        : fileName + " 已保存，但进度落盘失败：";
                    ShowPersistentFeedback(prefix + unresolvedProgressErr, ErrorColor);
                }
                else if (result.UsedFallback)
                {
                    ShowFeedbackInternal(fileName + "（已暂存）：" + result.FullPath,
                        ErrorColor, false, 5000);
                }
                else
                {
                    ShowSuccessFeedback((wasRecapture ? "已原位重截：" : "已保存：") + fileName);
                }
                TryMaybeShowCompletionPrompt();
                return;
            }

            // P0-01：保存失败时保留 _pendingRequest 中的不可变 TargetRecordSnapshot，并保持重截目标供用户重新选窗/重试！
            if (request != null && request.OperationType == CaptureTxOperationType.Recapture)
                RestoreRecaptureTargetOnFailure(request);
            else
            {
                _recaptureModeActive = false;
                _recaptureTarget = null;
            }
            string failFeedback;
            if (saveGeneration != _pendingGeneration || !IsImageUsable(image))
            {
                if (object.ReferenceEquals(_pendingImage, image))
                {
                    _pendingImage = null;
                    _pendingRequest = null;
                    _pendingGeneration++;
                }
                failFeedback = "尚未保存：原图已失效，请重新截图";
                _saveInFlight = false;
                if (completesCapture && _stateMachine.CompleteCapture())
                    OnStateChanged();
                SyncRolloverUiIfIdle();
                ShowFeedback(failFeedback, true);
                TryMaybeShowCompletionPrompt();
                return;
            }

            if (_pendingImage != null && !object.ReferenceEquals(_pendingImage, image))
            {
                _pendingImage.Dispose();
                _pendingGeneration++;
            }
            _pendingImage = image;
            _pendingRequest = request;
            _pendingGeneration++;
            string detail = result != null ? result.Error : null;
            if (!string.IsNullOrEmpty(detail) && detail.StartsWith("尚未保存：", StringComparison.Ordinal))
                detail = detail.Substring("尚未保存：".Length);
            failFeedback = string.IsNullOrEmpty(detail)
                ? "尚未保存，点击此处重试"
                : "尚未保存，点击此处重试：" + detail;

            _saveInFlight = false;
            if (completesCapture && _stateMachine.CompleteCapture())
                OnStateChanged();
            SyncRolloverUiIfIdle();
            ShowPersistentFeedback(failFeedback, ErrorColor);
            TryMaybeShowCompletionPrompt();
        }

        /// <summary>
        /// 图可用性探针（M-1）：已释放的 Bitmap 读尺寸会抛异常（GDI+ 已释放
        /// 句柄），借此在把图登记为待重试前校验它未被 Dispose；有效图只读尺寸无副作用。
        /// </summary>
        private static bool IsImageUsable(Bitmap image)
        {
            if (image == null)
                return false;
            try
            {
                return image.Width > 0 && image.Height > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>反馈行点击：有待重试图优先重试存图；否则若存在进度读取/落盘失败则打开恢复或重试保存。</summary>
        private void OnFeedbackLabelClicked(object sender, EventArgs e)
        {
            if (_saveInFlight)
                return;
            if (_pendingImage != null && _pendingRequest != null)
            {
                // 字段保留登记：成功后由 OnSaveCompleted 按引用清掉，再失败会重新登记同一图
                BeginSave(_pendingImage, _pendingRequest, false);
                return;
            }
            if (_session != null && _session.HasProgressError)
                HandleProgressRecoveryAction();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            bool waiting = _stateMachine.State == PanelState.Waiting;
            bool capturing = _stateMachine.State == PanelState.Capturing;
            if (waiting || capturing)
            {
                using (var pen = new Pen(waiting ? WarningColor : AccentColor, 2f))
                {
                    e.Graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
                }
            }
            else
            {
                using (var pen = new Pen(BorderColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        // ---------- 反馈行 ----------

        /// <summary>普通反馈：显示后 2 秒自动清空。isError 用错误色，否则次文本色。</summary>
        public void ShowFeedback(string text, bool isError)
        {
            ShowFeedbackInternal(text, isError ? ErrorColor : SecondaryTextColor, false);
        }

        /// <summary>成功反馈（成功色，2 秒自动清空）。</summary>
        public void ShowSuccessFeedback(string text)
        {
            ShowFeedbackInternal(text, SuccessColor, false);
        }

        private void ShowPersistentFeedback(string text, Color color)
        {
            ShowFeedbackInternal(text, color, true);
        }

        /// <summary>设备名单错误的常驻提示（RefreshConfigState 与反馈计时恢复共用）。</summary>
        private void ShowDeviceListErrorFeedback()
        {
            ShowPersistentFeedback("设备名单有问题：" + _deviceListError + "，请到设置中修正", ErrorColor);
        }

        private void ShowConfigLoadErrorFeedback()
        {
            string detail = string.IsNullOrEmpty(_configLoadError)
                ? "配置读取失败，原文件已保留。"
                : _configLoadError;
            ShowPersistentFeedback("保存已暂停：" + detail + " 点根目录行重试读取。", ErrorColor);
        }

        private void ShowProgressErrorFeedback()
        {
            if (_session == null || !_session.HasProgressError)
                return;
            string prefix = _session.IsProgressProtected
                ? "进度读取失败（已保护原文件，点「恢复进度」处理）："
                : "进度落盘失败（点「重试保存」重试）：";
            ShowPersistentFeedback(prefix + _session.ProgressError, ErrorColor);
        }

        private bool RestorePersistentFeedbackIfNeeded()
        {
            if (_configWriteProtected)
            {
                ShowConfigLoadErrorFeedback();
                return true;
            }
            if (_deviceListError != null)
            {
                ShowDeviceListErrorFeedback();
                return true;
            }
            if (_pendingImage != null && _pendingRequest != null)
            {
                ShowPersistentFeedback("尚未保存，点击此处重试", ErrorColor);
                return true;
            }
            if (_session != null && _session.HasProgressError)
            {
                ShowProgressErrorFeedback();
                return true;
            }
            return false;
        }

        private void ShowFeedbackInternal(string text, Color color, bool persistent)
        {
            ShowFeedbackInternal(text, color, persistent, 2000);
        }

        /// <summary>带显示时长的反馈：暂存成功提示用 5 秒（简报 D 口径），其余 2 秒。</summary>
        private void ShowFeedbackInternal(string text, Color color, bool persistent, int milliseconds)
        {
            _feedbackPersistent = persistent;
            _feedbackLabel.Text = text;
            _feedbackLabel.ForeColor = color;
            if (_rootToolTip != null)
                _rootToolTip.SetToolTip(_feedbackLabel, text);
            _feedbackTimer.Stop();
            _feedbackTimer.Interval = milliseconds;
            if (!persistent)
                _feedbackTimer.Start();
        }

        // ---------- 首次根目录 ----------

        private void OnFirstShown(object sender, EventArgs e)
        {
            if (_rootPromptShown) return;
            _rootPromptShown = true;
            if (_configWriteProtected)
            {
                ShowConfigLoadErrorFeedback();
                return;
            }
            if (!string.IsNullOrEmpty(_config.RootPath)) return;

            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择截图保存根目录，只需选这一次";
                dialog.ShowNewFolderButton = true;
                DialogResult dr;
                _modalDialogDepth++;
                try
                {
                    dr = dialog.ShowDialog(this);
                }
                finally
                {
                    _modalDialogDepth--;
                }
                if (dr == DialogResult.OK && !string.IsNullOrEmpty(dialog.SelectedPath))
                {
                    string feedback;
                    bool isWarning;
                    ApplyFirstRunSelectedRoot(dialog.SelectedPath, out feedback, out isWarning);
                    if (isWarning)
                        ShowPersistentFeedback(feedback, WarningColor);
                    else if (string.Equals(feedback, "保存目录已设置", StringComparison.Ordinal))
                        ShowSuccessFeedback(feedback);
                    else
                        ShowFeedback(feedback, true);
                }
                else
                {
                    RefreshStateVisuals(); // RootPath 为空 → 设备按钮保持禁用
                    ShowFeedback("未选目录，截图暂不可用", true);
                }
            }
        }

        internal bool ApplyFirstRunSelectedRoot(string chosen, out string feedback, out bool isWarning)
        {
            feedback = null;
            isWarning = false;
            if (string.IsNullOrWhiteSpace(chosen))
            {
                RefreshStateVisuals();
                feedback = "未选目录，截图暂不可用";
                return false;
            }
            string prevRoot = _config.RootPath;
            _config.RootPath = chosen;
            ConfigSaveResult saved = SaveBestEffortResult();
            if (saved != null && saved.Saved)
            {
                InvalidateTransientCaptureState();
                List<string> warnings = RebindCaptureServicesForRoot(_config.RootPath, true, true);
                UpdateRootLabel();
                RefreshStateVisuals();
                if (warnings.Count > 0)
                {
                    feedback = warnings[0];
                    isWarning = true;
                }
                else
                {
                    feedback = "保存目录已设置";
                }
                return true;
            }
            _config.RootPath = prevRoot;
            UpdateRootLabel();
            RefreshStateVisuals();
            feedback = "保存目录设置失败：" + (saved != null ? saved.Error : "未知错误");
            return false;
        }

        // ---------- 拖动与位置保存 ----------

        private void AttachDragHandlers(Control control)
        {
            control.MouseDown += OnDragMouseDown;
            control.MouseMove += OnDragMouseMove;
            control.MouseUp += OnDragMouseUp;
        }

        private void OnDragMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            // 等待态禁用拖动：钩子以 Start 时的 Bounds 判自身矩形，拖动会使其失效。
            if (_stateMachine.State == PanelState.Waiting) return;
            var control = sender as Control;
            if (control == null) return;
            _dragging = true;
            // _dragOffset 必须换算为相对窗体的坐标：发送者可能是标题栏内的标签
            // （titleLabel 在 (10,9)、dateLabel 在 (82,11)），e.X/e.Y 是相对发送者
            // 控件的坐标，直接存会在 MouseMove 按窗体坐标使用时让窗体跳移一个
            // 标签偏移量（审查 I-1）。经 PointToScreen 再 PointToClient 统一到窗体坐标。
            Point screenPoint = control.PointToScreen(e.Location);
            _dragOffset = PointToClient(screenPoint);
        }

        private void OnDragMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            Point screen = ((Control)sender).PointToScreen(e.Location);
            Location = new Point(screen.X - _dragOffset.X, screen.Y - _dragOffset.Y);
        }

        private void OnDragMouseUp(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            // 跨屏拖动后工作区可能变小；先钳制位置和尺寸，再保存最终坐标。
            ClampToWorkingArea();
            SaveWindowPosition();
        }

        /// <summary>
        /// 按窗体当前所在屏幕的工作区重新限制尺寸与位置；尺寸变化后保留底边。
        /// 选窗等待中不重建钩子，只调整 Bounds 并让钩子使用当前矩形。
        /// </summary>
        private void ClampToWorkingArea()
        {
            if (_config == null) return;
            Rectangle work = Screen.FromControl(this).WorkingArea;
            Size clamped = PanelLayout.ClampPanelSize(
                work, PanelWidthNow, ClientSize.Height, M(8));
            int width = clamped.Width;
            int height = clamped.Height;
            if (width != ClientSize.Width || height != ClientSize.Height)
            {
                int bottom = Bottom;
                ClientSize = new Size(width, height);
                Location = new Point(Left,
                    PanelLayout.ComputeTop(bottom, height, work.Top));
            }
            Location = PanelLayout.ClampLocationToWorkingArea(work, Size, Location);
            LayoutSections();
            if (_stateMachine.State == PanelState.Waiting)
                _hooks.UpdateSelfBounds(Bounds);
        }

        private void SaveWindowPosition()
        {
            if (WindowState != FormWindowState.Normal) return;
            _config.WindowLeft = Left;
            _config.WindowTop = Top;
            SaveBestEffort();
        }

        // ---------- 系统托盘（v1.0.2） ----------

        private void BuildTrayIcon()
        {
            var menu = _trayMenu = new ContextMenuStrip();
            var showItem = new ToolStripMenuItem("显示面板");
            showItem.Click += delegate { ShowPanelFromTray(); };
            var exitItem = new ToolStripMenuItem("退出");
            // 退出与标题栏关闭按钮同一路径：Close() → FormClosing（先清剪贴板再退）
            exitItem.Click += delegate { Close(); };
            menu.Items.Add(showItem);
            menu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Icon = Icon,
                Text = "巡检助手",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.MouseClick += OnTrayMouseClick;
            _trayIcon.DoubleClick += delegate { ShowPanelFromTray(); };
        }

        private void OnTrayMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
                ShowPanelFromTray();
        }

        /// <summary>从托盘恢复：显示面板（位置不变、TopMost 照旧）并激活，随后补检跨日与完成提示。</summary>
        private void ShowPanelFromTray()
        {
            if (!Visible)
                Show();
            if (WindowState != FormWindowState.Normal)
                WindowState = FormWindowState.Normal;
            Activate();
            if (_reviewStrip != null && !_reviewStrip.IsDisposed)
                _reviewStrip.SetHostPaused(false);
            SyncRolloverUiIfIdle();
            TryMaybeShowCompletionPrompt();
        }

        private void OnMinimizeClicked(object sender, EventArgs e)
        {
            CancelWaitingIfActive();
            if (_reviewStrip != null && !_reviewStrip.IsDisposed)
                _reviewStrip.SetHostPaused(true);
            Hide();
            if (_config != null && !_config.TrayHintShown)
            {
                _config.TrayHintShown = true;
                SaveBestEffort();
                if (_trayIcon != null)
                    _trayIcon.ShowBalloonTip(3000, "巡检助手", "已最小化到托盘，点图标恢复", ToolTipIcon.Info);
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.Cancel)
                return;
            _formClosing = true;
            StopTargetHoverHighlight();
            if (_credentialCountdownTimer != null)
                _credentialCountdownTimer.Stop();
            if (_feedbackTimer != null)
                _feedbackTimer.Stop();
            if (_dayRolloverTimer != null)
                _dayRolloverTimer.Stop();
            // 托盘图标先隐藏并释放，避免进程退出后托盘区残影。
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            if (_trayMenu != null)
            {
                _trayMenu.Dispose();
                _trayMenu = null;
            }
            // 退出兜底（Task 6）：先按回执核对清剪贴板（有回执且序列号+令牌
            // 匹配才清，Guard 内部处理），再 Dispose Guard，最后走原有逻辑。
            if (_clipboardGuard != null)
            {
                _clipboardGuard.TryClearNow();
                _clipboardGuard.Cleared -= OnClipboardCleared;
                _clipboardGuard.ClearSkipped -= OnClipboardClearSkipped;
                _clipboardGuard.Dispose();
            }
            if (_usbSyncMenu != null)
            {
                _usbSyncMenu.Dispose();
                _usbSyncMenu = null;
            }
            if (_hotkeyManager != null)
                _hotkeyManager.Dispose();
            _hooks.Stop();
            if (!_hooksDisposed)
            {
                _hooksDisposed = true;
                _hooks.Dispose();
            }
            SaveWindowPosition();
        }

        // ---------- 全局异常恢复（Task 8） ----------

        /// <summary>
        /// Program 的 Application.ThreadException 兜底调用：UI 线程出现未预料
        /// 异常后，把面板恢复到待命——Waiting/Capturing 经状态机回 Idle 并走
        /// OnStateChanged 集中点停钩；保存失败的待重试图（_pendingImage）刻意
        /// 保留不释放，反馈行恢复「尚未保存，点击此处重试」常驻提示，用户仍可
        /// 点反馈行重试或开始新截图（新截图时旧图按既有口径释放）。
        /// 本方法在非 UI 线程被调用时先 BeginInvoke 切回 UI 线程。
        /// </summary>
        public void RecoverToIdle()
        {
            if (_formClosing || IsDisposed)
                return;
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(RecoverToIdle));
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
                return;
            }
            if (_formClosing || IsDisposed)
                return;

            if (_hiddenForCapture || Opacity < 0.99)
            {
                Opacity = 1;
                _hiddenForCapture = false;
            }
            _waitingPlanToken = default(InspectionPlanToken);
            if (_stateMachine.State == PanelState.Waiting)
                _stateMachine.Cancel();
            else if (_stateMachine.State == PanelState.Capturing)
                _stateMachine.FailCapture();
            OnStateChanged(); // 回 Idle 集中点：刷新视觉 + 停钩（幂等）
            SyncRolloverUiIfIdle();

            if (_pendingImage != null && _pendingRequest != null)
                ShowPersistentFeedback("尚未保存，点击此处重试", ErrorColor);
            else if (_session != null && _session.HasProgressError)
                ShowProgressErrorFeedback();
            else
                ShowFeedback("发生未预期异常，已恢复待命", true);
        }

        // ---------- 保存（BestEffort） ----------

        private void SaveBestEffort()
        {
            SaveBestEffortResult();
        }

        private ConfigSaveResult SaveBestEffortResult()
        {
            if (_configWriteProtected || _store.WriteProtection.IsProtected)
                return new ConfigSaveResult
                {
                    Saved = false,
                    Error = "配置处于读取失败保护状态，保存已暂停。"
                };
            try
            {
                ConfigSaveResult result = _store.Save(_config, new ConfigSaveOptions
                {
                    ExpectedRevision = _configRevision
                });
                if (result != null && result.Saved)
                    _configRevision = result.Revision ?? _configRevision;
                return result;
            }
            catch
            {
                return null;
            }
        }

        // ---------- 跨日自动重置与全部点过提示 ----------

        private void OnDayRolloverTick(object sender, EventArgs e)
        {
            if (_session == null || IsDisposed)
                return;
            SyncRolloverUiIfIdle();
        }

        private void SyncRolloverUiIfIdle()
        {
            if (_session == null || IsDisposed)
                return;
            bool rolled;
            _session.EnsureCurrentDayResetIfRolled(out rolled);
            if (rolled || _session.HasPendingRolloverRefresh || _uiRenderedPlanDate != _session.Plan.Date)
                _pendingDayRolloverRefresh = true;

            string todayText = FormatFullDate(_clock.Now);
            if (_dateLabel != null && !string.Equals(_dateLabel.Text, todayText, StringComparison.Ordinal))
                _dateLabel.Text = todayText;

            if (_pendingDayRolloverRefresh && _stateMachine.State == PanelState.Idle && !_saveInFlight)
            {
                _pendingDayRolloverRefresh = false;
                _session.ConsumePendingRolloverRefresh();
                RebuildPlanCard();
                RebuildDeviceButtons();
                RefreshStateVisuals();
                ApplyHeightAnchored();
                _uiRenderedPlanDate = _session.Plan.Date;
            }
        }

        private void TryMaybeShowCompletionPrompt()
        {
            if (_session == null || IsDisposed || !Visible || WindowState == FormWindowState.Minimized)
                return;
            bool hiddenOrTransparent = _hiddenForCapture || Opacity < 0.5;
            bool panelVisible = Visible && WindowState != FormWindowState.Minimized;
            string progressErr;
            if (!_session.TryClaimCompletionPrompt(
                _saveInFlight,
                IsModalDialogOpen,
                hiddenOrTransparent,
                panelVisible,
                out progressErr))
            {
                return;
            }

            if (!string.IsNullOrEmpty(progressErr))
            {
                RebuildPlanCard();
                ApplyHeightAnchored();
                ShowPersistentFeedback("已完成全部设备，但“不再重复提醒”未能落盘（重启后可能再次提示）：" + progressErr, ErrorColor);
            }

            bool hasPendingFailure = _pendingImage != null && _pendingRequest != null;
            bool hasSavedFiles = HasSavedPaths();
            DialogResult answer = ShowScaledDialog(
                delegate { return new CompletionPromptDialog(hasPendingFailure, hasSavedFiles, progressErr); });
            if (answer == DialogResult.Yes)
                OpenInspectionFolders();
        }

        private DialogResult ShowScaledDialog(Func<Form> factory)
        {
            double scale = ScaleFactor;
            UiTheme.UseFontScale(scale);
            _modalDialogDepth++;
            try
            {
                using (Form dialog = factory())
                {
                    UiTheme.ScaleLayout(dialog, scale);
                    return dialog.ShowDialog(this);
                }
            }
            finally
            {
                _modalDialogDepth--;
            }
        }
    }
}
