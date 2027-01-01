using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Pynelith.Glass.Effects;
using Pynelith.Island.Configuration;
using Pynelith.Island.Controls;
using Pynelith.Island.Models;
using Pynelith.Island.Services;
using Pynelith.Island.Services.Lyrics;
using Pynelith.Island.Services.Media;
using Pynelith.Island.Services.Motion;
using Pynelith.Island.Services.Plugins;
using Pynelith.Island.Services.Siri;
using Pynelith.Plugins;

namespace Pynelith.Island.Views
{
    /// <summary>
    /// 悬浮动态岛主窗口。
    /// 两种自动形态（无手动展开交互）：
    /// 空闲态 —— 无媒体播放时显示时间胶囊；
    /// 媒体态 —— SMTC 扫描到播放会话后直显专辑封面、曲目与逐行歌词，并提供播放控制。
    /// 窗口尺寸固定为媒体态尺寸（分层窗口逐帧改尺寸会触发 DWM 重组，动画发卡顿）；
    /// 真正的"岛"是 CapsuleHost，用加固的阻尼弹簧逐帧插值它的宽高。
    /// 玻璃能力全部来自 <see cref="LiquidGlassSurface"/>，本文件不包含任何渲染实现。
    /// </summary>
    public partial class IslandWindow : Window
    {
        private const double SpringZeta = 0.92;     // 形态 / 欢迎：接近临界阻尼，收尾干脆
        private const double DetailZeta = 0.70;     // 详情展开：允许轻微回弹，最接近 Apple 面板手感
        private const double MessageZeta = 0.82;    // 消息面板：回弹克制，避免文字跟着晃
        private const double SiriZeta = 0.72;       // Siri 透镜：弹性略强，像果冻一样弹出
        private const double BounceHeadroom = 1.05; // 窗口预留的回弹余量，避免过冲被窗口边界裁掉
        private const double MinResponse = 0.12;    // 弹簧响应下限（秒）
        private const double MaxFrameDelta = 0.05;  // 单帧最大步长（秒），防止时间跳变导致的位置突跳

        private static readonly CultureInfo ZhCulture = CultureInfo.GetCultureInfo("zh-CN");

        private static readonly IntPtr HwndTopmost = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        private const int DWMSBT_NONE = 1;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private readonly ConfigService _service;
        private readonly MediaSessionService _media;
        private readonly LyricsService _lyrics;
        private readonly MockFeed _feed;
        private readonly SystemMetricsService _metrics;
        private readonly SystemStatusService _status = new SystemStatusService();
        private readonly DispatcherTimer _clockTimer;
        private readonly DispatcherTimer _lyricTimer;
        private readonly DispatcherTimer _topmostTimer;
        // 弹簧动画由 CompositionTarget.Rendering 逐帧驱动：
        // 与显示器刷新同步（120Hz 屏即 120fps），比 8ms 定时器（Windows 计时精度约 15.6ms）更稳。
        private readonly FullscreenWatcher _fullscreen = new FullscreenWatcher();
        private bool _hiddenByFullscreen;
        private readonly RectangleGeometry _capsuleClip = new RectangleGeometry();
        private readonly RectangleGeometry _highlightGeometry = new RectangleGeometry();
        private readonly RectangleGeometry _topArcGeometry = new RectangleGeometry();

        // 玻璃层按主题动态安装/卸载：纯黑、磨砂主题下不运行抓屏，省下全部采样开销
        private LiquidGlassSurface? _glass;
        private bool _glassCompat; // 当前玻璃是按「兼容模式（可截屏）」还是「抓屏折射」安装的
        private string _glassTheme = string.Empty; // 当前玻璃层对应的主题
        private string _glassProfileKey = string.Empty; // 当前玻璃层对应的性能档位键（档位 + 动画档位上限）
        private bool _glassLight; // 当前玻璃层是否按系统浅色模式（浅色玻璃）安装
        private bool? _lastInkLightGlass; // 上一次通过背景读数切换的玻璃明暗（避免每帧重复切资源）
        private string _appliedTheme = string.Empty;

        // 空闲态内容在窄胶囊下的降级显隐：放不下时先收起监控，再收起待机文字
        private bool _idleFitHint = true;
        private bool _idleFitMetrics = true;

        // 弹簧通道：形态进度 / 详情展开 / 消息面板 / 欢迎撑开 / Siri 透镜。
        // 每条通道独立积分、互不牵连；只改目标不清速度，因此动画可被随时打断并自然接管。
        private readonly SpringChannel _morphSpring = new SpringChannel { Zeta = SpringZeta };
        private readonly SpringChannel _detailSpring = new SpringChannel { Zeta = DetailZeta };
        private readonly SpringChannel _messageSpring = new SpringChannel { Zeta = MessageZeta };
        private readonly SpringChannel _introSpring = new SpringChannel { Zeta = SpringZeta };
        private readonly SpringChannel _siriSpring = new SpringChannel { Zeta = SiriZeta };
        private readonly SpringChannel _pluginSpring = new SpringChannel { Zeta = 0.94 };
        private readonly SpringChannel _pluginSlideSpring = new SpringChannel { Zeta = 0.86 };
        private bool _springRunning;
        private long _lastFrameTicks;

        private bool _mediaMode;
        private bool _dragging;
        private bool _pressActive;
        private bool _metricsRunning;
        private Point _pressPoint;
        private DispatcherTimer? _hoverExpandTimer;
        private DispatcherTimer? _hoverCollapseTimer;
        private double _lastGlassWidth = -1;
        private double _lastGlassHeight = -1;
        private double _lastGlassRadius = -1;
        private bool _glassDirty; // 配置里的玻璃参数变了，下一帧强制推给渲染模块
        private long _springStartTicks;

        // 详情展开状态
        private bool _detail;

        // 消息展示：_messageSpring 为消息面板展开度，独立的弹簧通道
        private readonly Queue<NotificationItem> _messageQueue = new Queue<NotificationItem>();
        private readonly DispatcherTimer _messageHoldTimer;
        private bool _messageTargetOn;
        private bool _messageShowing;
        private double _notifWidth = 300;
        private double _notifHeight = 96;

        // 插件面板：待机点击展开，滚轮左右切换卡片；_pluginSpring 为展开度
        private const double PluginPanelWidth = 300;
        private const double PluginPanelHeight = 118;
        private const double PluginSlideDistance = 46;
        private readonly List<PluginDescriptor> _pluginCards = new List<PluginDescriptor>();
        private readonly Dictionary<string, IReadOnlyList<PluginMetric>> _pluginMetrics =
            new Dictionary<string, IReadOnlyList<PluginMetric>>(StringComparer.OrdinalIgnoreCase);
        private int _pluginIndex;
        private double _pluginSlideDirection = 1;
        private int _pluginIncomingIndex;
        private bool _pluginSlideActive;
        private bool _pluginTarget;

        // 交互通知（MCP）：带输入框，等待用户回复
        private TaskCompletionSource<string?>? _replyCompletion;
        private CancellationTokenRegistration _replyCancel;
        private DispatcherTimer? _replyTimeoutTimer;
        private bool _replyActive;

        // 欢迎动画期间的胶囊撑开：_introSpring 为展开度，独立的弹簧通道。
        // 用户可能把胶囊收得很小（如 58×22），放不下 hello，因此动画期间临时撑开。
        private bool _introSizeTarget;

        // Siri 透镜面板：_siriSpring 为展开度，独立的弹簧通道（与详情 / 消息互斥）。
        private bool _siriTarget;
        private bool _siriCollapsing;

        // Siri 组件（可插拔、可单独禁用）
        private readonly SiriConfig _siriConfig;
        private readonly SiriService? _siri;
        private LensGlowSurface? _siriGlass;
        private bool _siriGlassCompat; // Siri 透镜当前是否按「兼容模式（可截屏）」安装
        private DispatcherTimer? _siriGlowTimer;
        private DateTime _siriGlowPhase = DateTime.MinValue;
        private double _siriGlowIntensity;
        private double _siriGlowCollapse;

        // 当前展示的通知（用于消息面板收尾时清理）
        private NotificationItem? _currentNotification;

        // 通知历史（按应用分组，持久化到磁盘）
        private readonly NotificationHistoryStore _history = new NotificationHistoryStore();

        // 轻量插件宿主：四类插件（通知源 / 监控源 / AI 后端 / 动画皮肤），加载失败只影响自身
        private readonly PluginManager _plugins;
        private readonly PluginCatalogService _pluginCatalog = new PluginCatalogService();

        // 工具面板：代码计时器 + 剪贴板历史。
        // 剪贴板用系统消息事件驱动（不是轮询），关掉开关后连监听窗口都不创建。
        private readonly ClipboardHistory _clipboard = new ClipboardHistory();
        private readonly CodeTimerService _codeTimer = new CodeTimerService();
        private ClipboardWatcher? _clipboardWatcher;
        private bool _toolsOpen;

        private static readonly Brush ToolsRowHoverBrush =
            new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));

        // 系统深浅色监听（跟随系统自动换配色）
        private SystemThemeService? _systemTheme;
        private bool _followSystemThemeApplied = true;

        // 入场动画是否正在播放（防止解锁与启动重复触发）
        private bool _introRunning;

        // 欢迎动画期间隐藏胶囊内的其它内容
        private bool _introActive;

        // 点击播放后短暂锁定图标，避免 SMTC 状态回报滞后把图标刷回旧值
        private DateTime _playGlyphLockUntil = DateTime.MinValue;

        // 律动条：播放且展开面板可见时回环采样系统输出，用四段频带能量驱动竖条。
        // 两个对象同时为空 / 非空，状态由 ApplyReactiveWaveform 统一收敛。
        private AudioLevelMonitor? _audioLevels;
        private DispatcherTimer? _waveTimer;

        // 展开面板：进度拖拽 / 音量拖拽状态
        private bool _seeking;
        private bool _updatingSeek;
        private bool _volumeDragging;
        private bool _updatingVolume;
        private int _detailTick;
        private int _volumeTick;

        // Apple Music 风格的强调色与次级白色
        private static readonly Brush AccentPink =
            new SolidColorBrush(Color.FromRgb(0xFF, 0x37, 0x5F));
        private static readonly Brush DimWhite =
            new SolidColorBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF));

        private IntPtr _hwnd;
        private HwndSource? _visibilityHotkeySource;
        private bool _hiddenByUser;
        private bool _dockGuardActive;

        // 动画档位：三档策略（极致 / 平衡 / 省电）与自动降级都在这里收敛
        private readonly AnimationQualityGovernor _quality = new AnimationQualityGovernor();
        private AnimationTuning _tuning = AnimationQualityModes.Tuning(AnimationProfile.Quality);
        private string _appliedQualityKey = string.Empty;

        // 形变录制：右键菜单开启，用于导出 Lottie 宣传片素材
        private readonly MotionTrace _motion = new MotionTrace();

        private string _trackFingerprint = string.Empty;
        private LrcDocument? _currentLrc;
        private int _lyricIndex = -2; // -2 表示尚未同步过
        private TimeSpan _lastLyricPosition = TimeSpan.MinValue;
        private CancellationTokenSource? _lyricLookupCts;
        private bool _lyricShowingA;
        private string _currentLyricText = string.Empty;
        private int _lastAppliedLyricOffset;
        private int _lyricSourceMask = -1;
        private string _appliedProgressPresetId = string.Empty;

        // 逐字（卡拉 OK）高亮：每个歌词 TextBlock 一份（A/B 双缓冲各一份）
        private readonly Dictionary<TextBlock, KaraokeLyricText> _karaoke = new Dictionary<TextBlock, KaraokeLyricText>();

        private IslandConfig Config => _service.Config;

        /// <summary>
        /// 生效动画时长：遵循系统「辅助功能 → 显示动画」设置。
        /// 用户关闭系统动画后，形变与消息面板直接落位，不再做逐帧弹簧。
        /// </summary>
        private int EffectiveAnimationMs
            => SystemParameters.ClientAreaAnimation && Config.AnimationFps > 0
                ? Config.AnimationDurationMs
                : 0;

        /// <summary>定时器回调保护：单次歌词/时钟异常不应直接崩溃整个宿主。</summary>
        private static void Guarded(Action action)
        {
            try
            {
                action();
            }
            catch (Exception)
            {
                // 忽略单次取样异常，下一拍继续。
            }
        }

        public IslandWindow(ConfigService service, MediaSessionService media, LyricsService lyrics)
        {
            _service = service;
            _media = media;
            _lyrics = lyrics;

            InitializeComponent();

            CapsuleHost.Clip = _capsuleClip;
            HighlightPath.Data = _highlightGeometry;
            TopArcPath.Data = _topArcGeometry;

            // 逐字（卡拉 OK）高亮：给四个歌词 TextBlock 各建一份 Inline 结构。
            // 已唱部分用强调色，未唱部分用弱化色 —— 与液态玻璃的强调色一致。
            foreach (var block in new[] { CompactLyricA, CompactLyricB, DetailLyricA, DetailLyricB })
            {
                _karaoke[block] = new KaraokeLyricText(
                    block,
                    sungColor: Color.FromRgb(0xFF, 0x37, 0x5F),
                    unsungColor: Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF));
            }

            // ---- 主题：液态玻璃才安装玻璃层；纯黑/磨砂用静态底色，零抓屏开销 ----
            ApplyTheme();

            // ---- 系统深浅色：跟随系统自动换配色 ----
            if (Config.FollowSystemTheme)
            {
                _systemTheme = new SystemThemeService();
                _systemTheme.ThemeChanged += OnSystemThemeChanged;
            }

            // ---- 系统监控：CPU / 内存采样（按配置决定是否启动） ----
            _metrics = new SystemMetricsService();
            _metrics.Updated += OnMetricsUpdated;

            // 模拟通知完全关闭：岛内只展示真实系统通知，避免演示数据混入消息流
            _feed = new MockFeed(Config, notificationsEnabled: false);
            SetupBridge();

            // ---- 插件宿主：扫描 Plugins\ 与用户插件目录，启用项立即加载 ----
            _plugins = new PluginManager(AppContext.BaseDirectory);
            _plugins.NotificationReceived += OnPluginNotification;
            _plugins.MetricsUpdated += OnPluginMetricsUpdated;
            _plugins.Changed += OnPluginsChanged;
            // MCP 等插件的 ask 工具：在岛内弹出带输入框的通知并等待用户回复
            _plugins.AskHandler = AskUserAsync;

            // ---- 动画档位：用户选择 + 显存容量 + 皮肤插件诉求，合成实际使用的弹簧参数 ----
            InitAnimationQuality();

            // ---- 工具面板：剪贴板监听 + 代码计时器 ----
            _clipboard.Limit = Config.ClipboardHistoryLimit;
            _clipboard.Changed += OnClipboardHistoryChanged;
            _codeTimer.Changed += OnCodeTimerChanged;
            ApplyClipboardWatcher();

            // ---- Siri 组件：可插拔、可单独禁用。禁用时不装玻璃、不开麦 ----
            _siriConfig = SiriConfig.Load();
            if (_siriConfig.Enabled)
            {
                _siri = new SiriService(_siriConfig);
            }
            InitSiri();

            _messageHoldTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(5000),
            };
            _messageHoldTimer.Tick += (_, _) => Guarded(OnMessageHoldElapsed);

            // 弹簧驱动使用 CompositionTarget.Rendering：动画期间订阅、结算后解绑。
            // 它随显示器刷新触发，120Hz 屏可直接跑满 120fps；
            // 纯静止时不会触发，因此只在动画期间订阅（见 EnsureSpring / StopSpring）。

            _clockTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _clockTimer.Tick += (_, _) => Guarded(() =>
            {
                // 电量 / 网速与 CPU 采样同一节拍，取数都在服务内部完成，UI 线程只读缓存
                if (_metricsRunning)
                {
                    _status.Sample();
                }

                // 监控类插件按各自声明的间隔在后台轮询，这里只负责节拍
                _plugins.PollMonitors();

                UpdateTexts();
                // 兜底：即使歌词定时器因极端负载被推迟，也保证每秒至少对齐一次
                SyncLyricPosition();

                // 计时器显示复用 1 秒节拍，不额外开定时器
                if (_toolsOpen && _codeTimer.IsRunning)
                {
                    RefreshCodeTimerText();
                }
            });

            _lyricTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                // 20ms 采样：切行延迟 ≤20ms，配合播放位置的 80ms 校正容差，整体误差稳定在 100ms 内。
                // 优先级用 Normal：Render 优先级会被逐帧动画长期抢占，导致歌词长时间不更新。
                Interval = TimeSpan.FromMilliseconds(20),
            };
            _lyricTimer.Tick += (_, _) => Guarded(() =>
            {
                SyncLyricPosition();
                SyncPlaybackGlyph();
                UpdateDetailProgress();
            });

            _topmostTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(1200),
            };
            _topmostTimer.Tick += (_, _) => ReassertTopmost();

            // 进度条：拖拽期间冻结跟随，松手后一次跳转
            SeekSlider.PreviewMouseLeftButtonDown += (_, _) => _seeking = true;
            SeekSlider.PreviewMouseLeftButtonUp += (_, _) =>
            {
                if (_seeking)
                {
                    _seeking = false;
                    CommitSeek();
                }
            };
            SeekSlider.AddHandler(Thumb.DragStartedEvent,
                new DragStartedEventHandler((_, _) => _seeking = true));
            SeekSlider.AddHandler(Thumb.DragCompletedEvent,
                new DragCompletedEventHandler((_, _) =>
                {
                    _seeking = false;
                    CommitSeek();
                }));
            SeekSlider.ValueChanged += OnSeekValueChanged;

            VolumeSlider.ValueChanged += OnVolumeValueChanged;
            VolumeSlider.AddHandler(Thumb.DragStartedEvent,
                new DragStartedEventHandler((_, _) => _volumeDragging = true));
            VolumeSlider.AddHandler(Thumb.DragCompletedEvent,
                new DragCompletedEventHandler((_, _) => _volumeDragging = false));

            // 键盘无障碍：面板展开后可用空格 / 方向键 / Esc 操作，无需精确点击小控件
            PreviewKeyDown += OnIslandKeyDown;

            // 插件面板展开后，滚轮左右切换插件卡片
            CapsuleHost.PreviewMouseWheel += OnIslandWheel;
            CapsuleHost.MouseUp += OnIslandMiddleUp;

            _service.Changed += OnConfigChanged;
            _feed.Notifications.CollectionChanged += (_, _) => UpdateTexts();
            _media.StateChanged += OnMediaStateChanged;
            _lyrics.ManualImported += OnLyricsManualImported;

            // 融球：独立的第二视觉层，命中区与协调器在这里装配
            InitBlob();

            Loaded += OnLoaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // 窗口真正显示后 DWM 才套用系统背景材质，SourceInitialized 里那次会被覆盖，这里再关一次
            DisableSystemBackdrop(_hwnd);

            ApplyWindowSize();
            ApplyMorph(_morphSpring.Value);
            UpdateTexts();
            Reposition();
            _dockGuardActive = true;

            // 静止时玻璃低频采样，形变时再提到 24fps（见 EnsureSpring）
            _glass?.SetFrameRate(8);

            // 融球检测器只在窗口真正显示后启动（全部为注册表轮询，不占 UI 线程）
            ApplyBlobServices();

            _clockTimer.Start();
            // 歌词 / 进度心跳只在有媒体会话时运行：没有音乐时省掉 20ms 定时器
            if (_media.HasSession)
            {
                _lyricTimer.Start();
            }

            _topmostTimer.Start();

            _metricsRunning = Config.ShowSystemMetrics;
            if (_metricsRunning)
            {
                _metrics.Start();
            }

            // 启动即加载插件：每个插件独立 ALC，失败只标记该插件，不影响岛本体
            _plugins.LoadAll();
            UpdateMetricsText();

            // 启动即同步一次媒体状态（会话服务可能已先就绪）
            OnMediaStateChanged(this, EventArgs.Empty);

            // 开机进入桌面：胶囊从顶端滑入
            PlayIntro();

            // Siri 组件：加载离线唤醒模型（首次会下载约 42MB），延后到首屏之后
            StartSiriAsync();

            // 锁屏解锁同样播放一次（Win+L 之后回到桌面）
            SystemEvents.SessionSwitch += OnSessionSwitch;

            // 全屏应用监听：事件驱动，只有前台窗口变化时才判断一次
            _fullscreen.Changed += OnFullscreenChanged;
            _fullscreen.Start();
        }

        /// <summary>锁屏 / 解锁切换：只有解锁回来时才播放入场。</summary>
        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                PlayIntro();
            }
        }

        /// <summary>前台全屏状态变化：按配置隐藏 / 恢复。</summary>
        private void OnFullscreenChanged(object? sender, bool fullscreen) => ApplyFullscreenState(fullscreen);

        /// <summary>
        /// 全屏应用在前台时把岛彻底藏起来：停掉所有刷新定时器、抓屏采样降到 1fps，
        /// 避免游戏时抢 GPU、引发掉帧与发热。
        /// </summary>
        private void ApplyFullscreenState(bool fullscreen)
        {
            if (fullscreen && Config.HideInFullscreen)
            {
                SuspendForFullscreen();
            }
            else
            {
                ResumeFromFullscreen();
            }
        }

        private void SuspendForFullscreen()
        {
            if (_hiddenByFullscreen || !IsLoaded)
            {
                return;
            }

            _hiddenByFullscreen = true;

            StopSpring();
            _clockTimer.Stop();
            _lyricTimer.Stop();
            _topmostTimer.Stop();

            // 窗口已不可见，采样降到 1fps 即可，恢复时再提回 10fps
            _glass?.SetFrameRate(1);

            if (_metricsRunning)
            {
                _metrics.Stop();
            }

            // 通知轮询也是持续的系统调用，全屏游戏时一并暂停
            _bridge?.Stop();

            // 融球同样停表：全屏时不需要任何装饰动画
            SuspendBlobTimer();

            Hide();
        }

        private void ResumeFromFullscreen()
        {
            if (!_hiddenByFullscreen)
            {
                return;
            }

            _hiddenByFullscreen = false;

            Show();
            Reposition();
            ReassertTopmost();
            ApplyMorph(_morphSpring.Value);

            _glass?.SetFrameRate(8);
            _clockTimer.Start();
            _topmostTimer.Start();

            // 小球状态在全屏期间保留，恢复后重新起表
            ResumeBlobTimer();

            _metricsRunning = Config.ShowSystemMetrics;
            if (_metricsRunning)
            {
                _metrics.Start();
            }

            if (_media.HasSession)
            {
                _lyricTimer.Start();
            }

            if (_bridgeAuthorized)
            {
                _bridge?.Start();
            }

            // 用户自己用快捷键藏起来的，退出全屏后也别硬拉回来
            if (_hiddenByUser)
            {
                Hide();
            }
        }

        #region 入场动画

        /// <summary>
        /// 欢迎动画素材：彩虹手写 "hello"。
        ///
        /// 精灵图按纵向排列，每帧占固定行高；播放时用 <see cref="CroppedBitmap"/>
        /// 逐帧裁出并切给 Image，因此不需要任何外部动画库。
        /// </summary>
        private const int IntroHelloFrameHeight = 96;

        /// <summary>每帧显示时长（毫秒）。45 帧 × 50ms ≈ 2.25s 写完，比原片略快一点，更利落。</summary>
        private const int IntroHelloFrameMs = 50;

        /// <summary>hello 画完后的停留时间（毫秒），之后再淡出。</summary>
        private const int IntroHelloHoldMs = 420;

        /// <summary>欢迎动画帧序列（懒加载，构造时不阻塞首屏）。</summary>
        private static readonly Lazy<IReadOnlyList<BitmapSource>> IntroHelloFrames =
            new Lazy<IReadOnlyList<BitmapSource>>(LoadIntroHelloFrames);

        /// <summary>欢迎动画播放定时器。</summary>
        private DispatcherTimer? _introFrameTimer;

        /// <summary>欢迎动画当前帧序号。</summary>
        private int _introFrameIndex;

        /// <summary>把精灵图按固定行高切成独立帧。</summary>
        private static IReadOnlyList<BitmapSource> LoadIntroHelloFrames()
        {
            var frames = new List<BitmapSource>();

            try
            {
                var uri = new Uri("pack://application:,,,/Pynelith.Island;component/Assets/Intro/hello.png");
                var decoder = new PngBitmapDecoder(
                    uri,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);

                BitmapSource sheet = decoder.Frames[0];
                int frameHeight = Math.Min(IntroHelloFrameHeight, sheet.PixelHeight);

                for (int y = 0; y + frameHeight <= sheet.PixelHeight; y += frameHeight)
                {
                    var crop = new CroppedBitmap(
                        sheet,
                        new Int32Rect(0, y, sheet.PixelWidth, frameHeight));

                    frames.Add(crop);
                }
            }
            catch (Exception)
            {
                // 素材缺失时退化为"无动画"，不影响岛的其它功能。
            }

            return frames;
        }

        /// <summary>
        /// 入场：胶囊从屏幕顶端之上滑入，先快后慢。
        ///
        /// 只改视觉位移（<see cref="IntroTranslate"/>），不动窗口位置，
        /// 因此不会与停靠守护（拦截 WM_WINDOWPOSCHANGING）冲突。
        /// 系统关闭「显示动画」时直接落位。
        /// </summary>
        private void PlayIntro()
        {
            if (_introRunning || !IsVisible)
            {
                return;
            }

            double startOffset = -(Height + 24);

            if (!SystemParameters.ClientAreaAnimation)
            {
                IntroTranslate.Y = 0;
                return;
            }

            _introRunning = true;
            _introActive = true;

            // 撑开胶囊：用户可能把胶囊配得很小，不撑开 hello 会被裁掉
            _introSizeTarget = true;
            EnsureSpring();

            ApplyMorph(_morphSpring.Value);

            var drop = new DoubleAnimation
            {
                From = startOffset,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(460),
                // 先快后慢：EaseOut 起步速度最高，收尾最慢
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };

            drop.Completed += (_, _) =>
            {
                IntroTranslate.Y = 0;
                _introRunning = false;
                PlayIntroAnimation();
            };

            IntroTranslate.BeginAnimation(TranslateTransform.YProperty, drop);
        }

        /// <summary>
        /// 欢迎动画：彩虹手写 "hello" 逐帧书写，停留片刻后淡出。
        /// 只有这段动画消失，胶囊照常显示。
        /// </summary>
        private void PlayIntroAnimation()
        {
            IReadOnlyList<BitmapSource> frames = IntroHelloFrames.Value;

            if (!SystemParameters.ClientAreaAnimation || frames.Count == 0)
            {
                RestoreIntroContent();
                return;
            }

            _introFrameIndex = 0;
            IntroHelloImage.Source = frames[0];
            IntroHello.Visibility = Visibility.Visible;
            IntroHello.Opacity = 1;

            _introFrameTimer?.Stop();
            _introFrameTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(IntroHelloFrameMs),
            };
            _introFrameTimer.Tick += OnIntroFrameTick;
            _introFrameTimer.Start();
        }

        /// <summary>逐帧推进；播完后进入停留 / 淡出阶段。</summary>
        private void OnIntroFrameTick(object? sender, EventArgs e)
        {
            IReadOnlyList<BitmapSource> frames = IntroHelloFrames.Value;
            _introFrameIndex++;

            if (_introFrameIndex >= frames.Count)
            {
                _introFrameTimer?.Stop();
                HoldThenFadeHello();
                return;
            }

            IntroHelloImage.Source = frames[_introFrameIndex];
        }

        /// <summary>画完后停留一会儿再淡出，避免还没看清就消失。</summary>
        private void HoldThenFadeHello()
        {
            var timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(IntroHelloHoldMs),
            };

            timer.Tick += (_, _) =>
            {
                timer.Stop();

                var fadeOut = Fade(1, 0, 320, new CubicEase { EasingMode = EasingMode.EaseIn });
                fadeOut.Completed += (_, _) => ResetHello();
                IntroHello.BeginAnimation(OpacityProperty, fadeOut);
            };

            timer.Start();
        }

        /// <summary>收尾：折叠并清掉动画，恢复胶囊内的常规内容。</summary>
        private void ResetHello()
        {
            _introFrameTimer?.Stop();
            _introFrameTimer = null;

            IntroHello.Visibility = Visibility.Collapsed;
            IntroHello.BeginAnimation(OpacityProperty, null);
            IntroHello.Opacity = 0;
            IntroHelloImage.Source = null;

            RestoreIntroContent();
        }

        /// <summary>结束欢迎态，让时间 / 歌词 / 播放控件按当前形态重新淡入。</summary>
        private void RestoreIntroContent()
        {
            // 收回胶囊到原尺寸
            if (_introSizeTarget)
            {
                _introSizeTarget = false;
                EnsureSpring();
            }

            if (!_introActive)
            {
                return;
            }

            _introActive = false;
            ApplyMorph(_morphSpring.Value);
        }

        #endregion

        #region 停靠守护与置顶

        // 实测发现两类外部搬动：
        // 1) 岛压在顶部任务栏上（y=0）时被点击激活，Windows 会由外部线程发起
        //    SetWindowPos 把它推回工作区顶部（work.Top）；
        // 2) 其它窗口激活时，系统可能把岛的 Z 序压下去导致被遮挡。
        // 两者都在 WM_WINDOWPOSCHANGING 阶段拦截：非拖动时，位置一律改写回
        // 配置停靠位，Z 序插入点一律强制 HWND_TOPMOST，保证岛永远钉在最上层。
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (PresentationSource.FromVisual(this) is HwndSource src)
            {
                _hwnd = src.Handle;
                DisableSystemBackdrop(_hwnd);
                src.AddHook(DockGuardWndProc);
                AttachSiriHotkey(src);
                AttachVisibilityHotkey(src);
            }
        }

        /// <summary>
        /// 关掉 DWM 系统背景材质。
        /// 窗口本身完全由 WPF 逐像素 alpha 绘制（圆角外应为真正透明），
        /// 但 Win11 会给顶层窗口套用系统背景材质（Mica）。在这种全透明分层窗口上，
        /// 它会铺满整个窗口矩形，表现为一块不透明的浅色底 + 一圈细边框，
        /// 把本该只有一个胶囊的"岛"撑成一个大方块。显式设为 DWMSBT_NONE 即可。
        /// </summary>
        private static void DisableSystemBackdrop(IntPtr hwnd)
        {
            int none = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));
        }

        #region 显示 / 隐藏快捷键

        /// <summary>把「显示 / 隐藏灵动岛」热键挂到窗口消息循环上。</summary>
        private void AttachVisibilityHotkey(HwndSource source)
        {
            _visibilityHotkeySource = source;
            source.AddHook(VisibilityHotkeyWndProc);
            ApplyVisibilityHotkey();
        }

        /// <summary>按配置注册 / 注销快捷键（设置页改动后立即生效）。</summary>
        private void ApplyVisibilityHotkey()
        {
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            HotkeyNative.Unregister(_hwnd, HotkeyNative.VisibilityHotkeyId);

            if (!Config.VisibilityHotkeyEnabled)
            {
                return;
            }

            HotkeySpec? spec = HotkeyParser.Parse(Config.VisibilityHotkey);
            if (spec.HasValue)
            {
                HotkeyNative.Register(_hwnd, spec.Value, HotkeyNative.VisibilityHotkeyId);
            }
        }

        private IntPtr VisibilityHotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == HotkeyNative.WM_HOTKEY && wParam.ToInt32() == HotkeyNative.VisibilityHotkeyId)
            {
                handled = true;
                ToggleVisibility();
            }

            return IntPtr.Zero;
        }

        /// <summary>快捷键切换显示 / 隐藏：恢复时重新停靠并抢回置顶。</summary>
        private void ToggleVisibility()
        {
            if (_hiddenByFullscreen)
            {
                return;
            }

            if (IsVisible)
            {
                _hiddenByUser = true;
                Hide();
                return;
            }

            _hiddenByUser = false;
            Show();
            Reposition();
            ReassertTopmost();
            ApplyMorph(_morphSpring.Value);
        }

        #endregion

        /// <summary>
        /// 逐屏 DPI 变化：岛被拖到缩放不同的屏上时，WPF 会发 WM_DPICHANGED。
        /// 此时必须按新屏的 DPI 重新计算停靠位置，否则岛会停在错误的像素坐标上。
        /// </summary>
        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);

            if (!_dragging)
            {
                Reposition();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        private IntPtr DockGuardWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_WINDOWPOSCHANGING = 0x0046;

            if (msg == WM_WINDOWPOSCHANGING && _dockGuardActive && !_dragging)
            {
                try
                {
                    var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                    bool changed = false;

                    if ((wp.flags & SWP_NOMOVE) == 0)
                    {
                        // 逐屏 DPI：目标屏可能是缩放不同的那块，
                        // 用它自己的 DPI 把 DIP 坐标换算成物理像素。
                        var monitor = TargetWorkArea();
                        double dpi = monitor.DpiScale;
                        Rect work = monitor.WorkArea;

                        int targetX = (int)Math.Round((work.Left + (work.Width - Width) * 0.5 + Config.ScreenOffsetX) * dpi);
                        int targetY = (int)Math.Round(Config.ScreenOffsetY * dpi);

                        if (wp.x != targetX || wp.y != targetY)
                        {
                            wp.x = targetX;
                            wp.y = targetY;
                            changed = true;
                        }
                    }

                    if ((wp.flags & SWP_NOZORDER) == 0 && wp.hwndInsertAfter != HwndTopmost)
                    {
                        wp.hwndInsertAfter = HwndTopmost;
                        changed = true;
                    }

                    if (changed)
                    {
                        Marshal.StructureToPtr(wp, lParam, false);
                    }
                }
                catch (Exception)
                {
                    // 守护失败时放行，不影响正常消息处理。
                }
            }

            return IntPtr.Zero;
        }

        /// <summary>周期性重申置顶：即使被外部强行压下去，也会在一个心跳内回到最上层。</summary>
        private void ReassertTopmost()
        {
            if (_hwnd == IntPtr.Zero || !IsVisible)
            {
                return;
            }

            SetWindowPos(_hwnd, HwndTopmost, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        #endregion

        #region 配置

        private void OnConfigChanged(object? sender, EventArgs e)
        {
            if (_takeoverActive != Config.TakeoverNotifications)
            {
                SetupBridge();
            }

            // 兼容模式开关会改变玻璃实现（抓屏折射 ↔ 静态可截屏），
            // 主玻璃与 Siri 透镜都必须重建，因此一并纳入主题重推条件。
            bool glassCompatStale = _glass != null && _glassCompat != Config.ScreenshotCompatible;
            bool siriCompatStale = _siriGlass != null && _siriGlassCompat != Config.ScreenshotCompatible;
            // 性能档位落档变化（抓屏 ↔ 静态玻璃片）必须重装玻璃层；其余材质参数走 ApplyGlassMaterial 即时下发。
            bool glassProfileStale = _glass != null
                && !string.Equals(_glassProfileKey, GlassProfileKey(), StringComparison.Ordinal);

            if (!string.Equals(_appliedTheme, Config.Theme, StringComparison.Ordinal)
                || glassCompatStale
                || siriCompatStale
                || glassProfileStale)
            {
                ApplyTheme();
            }
            else if (_glass != null)
            {
                // 染色浓度 / 圆角这类参数不改变胶囊尺寸，必须显式标记一次重推，
                // 否则 ApplyGlassShape 会以"尺寸没变"为由直接返回。
                _glassDirty = true;

                // 材质参数（染色 / 折射 / 色散 / 模糊 / 边缘厚度 / Fresnel）即时下发：
                // 兼容 / 纯黑 / 磨砂的静态底图也走同一着色器。
                ApplyGlassMaterial();

                // 静态玻璃染色较深时文字墨色要反相为浅墨；抓屏模式仍由背景读数决定，不在此覆盖。
                bool captureNow = string.Equals(_appliedTheme, ThemeStyles.LiquidGlass, StringComparison.Ordinal)
                    && !Config.ScreenshotCompatible;
                if (!captureNow)
                {
                    bool light = Config.FollowSystemTheme
                        && _systemTheme?.Current == SystemThemeMode.Light;
                    ApplyForegroundPalette(StaticGlassLightForInk(light));
                }
            }

            ApplyMetricsTimer();
            ApplyReactiveWaveform();

            ApplyWindowSize();
            ApplyMorph(_morphSpring.Value);
            UpdateTexts();
            Reposition();
            // 只有歌词开关/歌词源变化才重新匹配；单纯调偏移不应触发重新查询
            int sourceMask = (Config.LyricsEnabled ? 1 : 0)
                | (Config.LyricsSourceNetease ? 2 : 0)
                | (Config.LyricsSourceQQ ? 4 : 0)
                | (Config.LyricsSourceKugou ? 8 : 0);

            if (sourceMask != _lyricSourceMask)
            {
                _lyricSourceMask = sourceMask;

                if (Config.LyricsEnabled && _mediaMode && !string.IsNullOrWhiteSpace(_media.Title))
                {
                    BeginLyricLookup(_media.Title, _media.Artist);
                }
            }

            // 偏移变化要立即重算当前行（设置页调整后无需重启）
            if (_lastAppliedLyricOffset != Config.LyricOffsetMs)
            {
                _lastAppliedLyricOffset = Config.LyricOffsetMs;
                _lyricIndex = -2;
                SyncLyricPosition();
            }

            // 进度对齐预设变化：立即套用到播放位置推算上
            if (_appliedProgressPresetId != Config.ProgressOffsetPresetId)
            {
                _appliedProgressPresetId = Config.ProgressOffsetPresetId;
                _media.ApplyOffsetPreset(Config.ProgressOffsetPresetId);
            }

            // 跟随系统深浅色开关变化：启停监听并立即重刷配色
            if (_followSystemThemeApplied != Config.FollowSystemTheme)
            {
                _followSystemThemeApplied = Config.FollowSystemTheme;
                ApplyFollowSystemTheme();
            }

            // 全屏隐藏开关变化立即生效（关掉时若正被隐藏会立刻恢复）
            ApplyFullscreenState(_fullscreen.IsFullscreen);

            // 显示 / 隐藏快捷键改动后立即重新注册
            ApplyVisibilityHotkey();

            // 工具面板：条数上限即时生效，剪贴板监听按开关启停
            _clipboard.Limit = Config.ClipboardHistoryLimit;
            ApplyClipboardWatcher();
            if (_toolsOpen)
            {
                RefreshToolsPanel();
            }

            // 动画档位：用户在设置里切换后立即重新合成（硬件档位与插件下限一并带上）
            if (!string.Equals(_appliedQualityKey, Config.AnimationQuality, StringComparison.Ordinal))
            {
                _appliedQualityKey = Config.AnimationQuality;
                _quality.Configure(
                    Config.AnimationQuality,
                    AnimationHardwareProbe.TryGetVideoMemoryBytes(),
                    PluginAnimationFloor());
                ApplyAnimationQuality();
            }

            // 融球：检测器开关、阈值、通知规则都在这里重新装配
            ApplyBlobServices();
        }

        /// <summary>按配置启停系统深浅色监听。</summary>
        private void ApplyFollowSystemTheme()
        {
            if (Config.FollowSystemTheme)
            {
                if (_systemTheme == null)
                {
                    _systemTheme = new SystemThemeService();
                    _systemTheme.ThemeChanged += OnSystemThemeChanged;
                }
            }
            else
            {
                if (_systemTheme != null)
                {
                    _systemTheme.ThemeChanged -= OnSystemThemeChanged;
                    _systemTheme.Dispose();
                    _systemTheme = null;
                }
            }

            ApplyTheme();
        }

        #region 主题与系统监控

        /// <summary>
        /// 应用界面主题：三套主题统一使用视频《我复刻了真正的液态玻璃！》的六层材质。
        /// - 液态玻璃：实时抓屏，着色器做模糊提亮、边缘折射、自动着色、边缘光；投影由材质层绘制；
        /// - 兼容模式 / 纯黑 / 磨砂：不做抓屏，同一着色器渲染在静态底图上（投影、着色、边缘光、
        ///   边缘亮线完全一致，只缺背景折射与动态提亮）。
        /// 三套主题共用同一套排版与动画，切换只改变玻璃底图与开销，不影响胶囊尺寸。
        /// </summary>
        private void ApplyTheme()
        {
            _appliedTheme = Config.Theme;

            bool liquidGlass = string.Equals(_appliedTheme, ThemeStyles.LiquidGlass, StringComparison.Ordinal);
            bool light = Config.FollowSystemTheme
                && _systemTheme?.Current == SystemThemeMode.Light;

            // 旧版高光 / 弧形反光叠层与视频第 5 层「边缘光」重复，统一交给材质着色器绘制。
            CapsuleSheen.Visibility = Visibility.Collapsed;
            CapsuleHighlight.Visibility = Visibility.Collapsed;

            // 主题底色 / 描边由材质层接管（投影、着色、轮廓亮线都在玻璃层里）。
            ThemeBackdrop.Background = Brushes.Transparent;
            ThemeBackdrop.BorderBrush = Brushes.Transparent;
            ThemeBackdrop.BorderThickness = new Thickness(0);

            // 主题、兼容开关或系统深浅变化都需要按对应底图 / 明暗重新安装玻璃层。
            if (_glass == null
                || _glassCompat != Config.ScreenshotCompatible
                || !string.Equals(_glassTheme, _appliedTheme, StringComparison.Ordinal)
                || _glassLight != light
                || !string.Equals(_glassProfileKey, GlassProfileKey(), StringComparison.Ordinal))
            {
                _glass?.Dispose();
                _glass = InstallGlass();
                _glassCompat = Config.ScreenshotCompatible;
                _glassTheme = _appliedTheme;
                _glassLight = light;
                _glassProfileKey = GlassProfileKey();
            }

            // 前景色（文字 / 图标）：抓屏模式由背景读数自动切换墨色，其余主题按玻璃明暗固定；
            // 静态玻璃被染色压黑（染色程度 >= 0.5）时也用浅色墨。
            _lastInkLightGlass = null;
            ApplyForegroundPalette(StaticGlassLightForInk(light));

            // Siri 透镜是独立玻璃层：兼容开关变化时同样要重建，
            // 否则截图/录屏里依然看不到透镜（它自己还在排除捕获）。
            if (_siriGlass != null && _siriGlassCompat != Config.ScreenshotCompatible)
            {
                InstallSiriGlass();
            }

            // 玻璃层重建后强制下一帧把形状参数推过去；实际刷新由下一帧动画 / 已排队的 ApplyMorph 完成
            _lastGlassWidth = -1;
            _lastGlassHeight = -1;
            _lastGlassRadius = -1;
            _glassDirty = true;
        }

        /// <summary>
        /// 跟随系统深浅色：重新安装玻璃层并刷新前景墨色。
        /// 液态玻璃抓屏模式由背景平均亮度自动切换深浅玻璃（视频第 6 层）；
        /// 纯黑 / 磨砂 / 兼容模式按系统深浅选择浅色或深色玻璃参数。
        /// </summary>
        private void ApplySystemLightPalette(bool liquidGlass)
        {
            bool light = Config.FollowSystemTheme
                && _systemTheme?.Current == SystemThemeMode.Light;
            ApplyForegroundPalette(light);
        }

        /// <summary>按玻璃明暗切换文字与图标的墨色（视频第 6 层）：浅色玻璃深墨，深色玻璃浅墨。</summary>
        private void ApplyForegroundPalette(bool lightGlass)
        {
            Color primary = lightGlass ? LiquidGlassMaterial.InkDarkPrimary : LiquidGlassMaterial.InkLightPrimary;
            Color secondary = lightGlass ? LiquidGlassMaterial.InkDarkSecondary : LiquidGlassMaterial.InkLightSecondary;
            Color tertiary = Color.FromArgb(
                (byte)Math.Round(secondary.A * 0.65), secondary.R, secondary.G, secondary.B);

            SetResource("TextPrimary", primary);
            SetResource("TextSecondary", secondary);
            SetResource("TextTertiary", tertiary);
            SetResource("IconPrimary", primary);
            SetResource("IconSecondary", secondary);
        }

        /// <summary>静态玻璃（兼容 / 纯黑 / 磨砂）是否按浅色玻璃配深墨：系统浅色且没被染色压黑。</summary>
        private bool StaticGlassLightForInk(bool light)
        {
            bool capture = string.Equals(_appliedTheme, ThemeStyles.LiquidGlass, StringComparison.Ordinal)
                && !Config.ScreenshotCompatible;
            if (capture)
            {
                // 抓屏模式的墨色由背景读数（OnGlassReadingChanged）决定，这里仅给初始值。
                return light;
            }

            return light && Config.GlassBlurStrength < 0.5;
        }

        /// <summary>抓屏模式下背景读数变化：视频第 6 层，按平均亮度 0.47/0.53 滞回切换深浅墨色。</summary>
        private void OnGlassReadingChanged(GlassReading reading)
        {
            // reading.DarkGlass = true → 深色玻璃（浅色墨）；false → 浅色玻璃（深色墨）
            bool lightGlass = !reading.DarkGlass;
            if (_lastInkLightGlass == lightGlass)
            {
                return;
            }

            _lastInkLightGlass = lightGlass;
            ApplyForegroundPalette(lightGlass);
        }

        /// <summary>更新窗口资源字典里的画刷（颜色变化时重建画刷）。</summary>
        private void SetResource(string key, Color color)
        {
            if (Resources[key] is SolidColorBrush existing && existing.Color == color)
            {
                return;
            }

            Resources[key] = new SolidColorBrush(color);
        }

        /// <summary>
        /// 系统深浅色变化：重刷配色。
        /// 只改背景与前景画刷，不动玻璃层（玻璃是抓屏折射，与系统深浅无关）。
        /// </summary>
        private void OnSystemThemeChanged(object? sender, EventArgs e)
        {
            if (!_hwnd.Equals(IntPtr.Zero) && !IsVisible)
            {
                return;
            }

            ApplyTheme();
        }

        /// <summary>
        /// 玻璃外框的描边：上缘是主反光，腰身完全消失，底缘只留极淡的环境反光。
        /// 用纵向渐变代替均匀白圈，避免一圈等亮的"塑料贴纸边"。
        /// </summary>
        private static Brush RimBrush(byte top, byte waist, byte bottom)
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(top, 0xFF, 0xFF, 0xFF), 0.0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(waist, 0xFF, 0xFF, 0xFF), 0.22));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.44));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.78));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(bottom, 0xFF, 0xFF, 0xFF), 1.0));
            return brush;
        }

        private LiquidGlassSurface InstallGlass()
        {
            // 兼容模式：窗口必须能被截图/录屏拍到，因此不做抓屏。
            // 三套主题共用同一份视频六层材质；只有液态玻璃常规模式抓屏做真实折射。
            bool compat = Config.ScreenshotCompatible;
            bool liquidGlass = string.Equals(_appliedTheme, ThemeStyles.LiquidGlass, StringComparison.Ordinal);
            bool pureBlack = string.Equals(_appliedTheme, ThemeStyles.PureBlack, StringComparison.Ordinal);
            bool darkGlass = !_glassLight;

            // 材质参数：全局配置（Config.Glass）+ 胶囊上的 GlassHost 附加属性 + 性能档位三者合成。
            // 默认值等于视频六层材质标定值，因此不调设置时观感与旧版逐像素一致。
            GlassMaterialSpec spec = GlassHost.Resolve(CapsuleHost, Config.Glass, _quality.Level);
            bool capture = liquidGlass && !compat && spec.Tuning.UseScreenBackdrop;

            Brush? staticBackdrop = null;
            double surfaceOpacity = 1.0;
            if (capture)
            {
                // 抓屏模式：明暗与着色全部由背景读数自动决定，无需静态底图。
            }
            else if (liquidGlass)
            {
                // 液态玻璃兼容模式 / 节能档 / 关闭档：静态底图 + 半透明表面，让桌面透出。
                staticBackdrop = _glassLight ? CreateLightStaticBrush() : CreateDarkStaticBrush();
                surfaceOpacity = spec.StaticSurfaceOpacity;
            }
            else if (pureBlack)
            {
                // 纯黑主题：不透明静态底图，零抓屏开销。
                staticBackdrop = _glassLight ? CreateOpaqueLightBrush() : CreateOpaqueDarkBrush();
                surfaceOpacity = 1.0;
            }
            else
            {
                // 磨砂主题：半透明静态底图，零抓屏开销。
                staticBackdrop = _glassLight ? CreateOpaqueLightBrush() : CreateOpaqueDarkBrush();
                surfaceOpacity = _glassLight ? 0.94 : 0.86;
            }

            var glass = LiquidGlassSurface.Install(CapsuleHost, new LiquidGlassSurface.LiquidGlassStyle
            {
                CornerRadius = GlassHost.ResolveCornerRadius(CapsuleHost) ?? Config.CornerRadius * Config.GlobalScale,
                // 折射 / 色散 / 模糊 / 边缘厚度 / Fresnel 全部来自材质参数（默认 = 视频标定值）。
                RimWidth = spec.EdgeThickness,
                Refraction = spec.Refraction,
                Dispersion = spec.Dispersion,
                BlurRadius = spec.BlurRadius,
                Fresnel = spec.Fresnel,
                AutoTint = capture,
                // 不做抓屏时没有 busyness 读数，取视频区间的下限（浅 6% / 深 16%）。
                FixedTintAmount = darkGlass
                    ? LiquidGlassMaterial.TintDarkMin
                    : LiquidGlassMaterial.TintLightMin,
                // 染色程度（设置页滑杆）：保持液态玻璃的折射/模糊/边缘光，把玻璃向黑色压暗，最大 85% 黑。
                // 抓屏与兼容 / 纯黑 / 磨砂的静态底图都走同一着色器，因此全部生效。
                // Clear（清透）材质按材质系数减弱染色。
                Darken = spec.EffectiveTint,
                AutoInk = capture,
                DarkGlass = darkGlass,
                SurfaceOpacity = surfaceOpacity,
                StaticBackdrop = staticBackdrop,
                // 折射最大位移约 1.1×44≈48px + 模糊采样，余量给足。
                CaptureMargin = 72,
                AddOuterShadow = true,
                // 常规模式：抓屏里绝不允许出现岛自身（自采样会抹掉折射）
                ExcludeFromCapture = !compat,
                UseScreenBackdrop = capture,
                // 性能档位决定采样帧率（高性能 24 / 均衡 16）；不抓屏时帧率无意义，给最小值占位。
                FramesPerSecond = Math.Max(1, spec.Tuning.FramesPerSecond),
            });

            glass.ReadingChanged += OnGlassReadingChanged;
            return glass;
        }

        /// <summary>当前生效的玻璃性能档位键（性能档位 + 动画档位上限）：落档变化时需要重装玻璃层。</summary>
        private string GlassProfileKey()
            => GlassPerformanceModes.Normalize(Config.Glass.PerformanceMode) + "|" + _quality.Level;

        /// <summary>
        /// 把当前材质参数即时下发到已安装的玻璃层（不重建）：
        /// 折射 / 色散 / 模糊 / 边缘厚度 / Fresnel / 染色 都是同一着色器常量，改完下一帧生效。
        /// 注意：是否抓屏（性能档位落档）变化不走这里，由 ApplyTheme 重装玻璃层。
        /// </summary>
        private void ApplyGlassMaterial()
        {
            if (_glass == null)
            {
                return;
            }

            GlassMaterialSpec spec = GlassHost.Resolve(CapsuleHost, Config.Glass, _quality.Level);
            _glassDirty = true;
            _glass.Update(effect =>
            {
                effect.RimWidth = spec.EdgeThickness;
                effect.Refraction = spec.Refraction;
                effect.Dispersion = spec.Dispersion;
                effect.BlurRadius = spec.BlurRadius;
                effect.Fresnel = spec.Fresnel;
            });
            _glass.Darken = spec.EffectiveTint;
        }

        /// <summary>抓屏模式的深色静态底图（视频深色玻璃下的背景近似）。</summary>
        private static Brush CreateDarkStaticBrush()
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(0x2B, 0x30, 0x3D), 0.0),
                    new GradientStop(Color.FromRgb(0x16, 0x18, 0x22), 0.42),
                    new GradientStop(Color.FromRgb(0x09, 0x0A, 0x0F), 0.72),
                    new GradientStop(Color.FromRgb(0x1C, 0x12, 0x16), 1.0),
                },
            };
            brush.Freeze();
            return brush;
        }

        /// <summary>浅色静态底图（视频浅色玻璃下的背景近似）。</summary>
        private static Brush CreateLightStaticBrush()
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(0xE8, 0xEB, 0xF2), 0.0),
                    new GradientStop(Color.FromRgb(0xD5, 0xDA, 0xE5), 0.45),
                    new GradientStop(Color.FromRgb(0xC9, 0xCE, 0xDA), 1.0),
                },
            };
            brush.Freeze();
            return brush;
        }

        /// <summary>纯黑主题的不透明深色底图：维持近黑体积感，外加上视频的着色/边缘光/投影。</summary>
        private static Brush CreateOpaqueDarkBrush()
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(0x15, 0x18, 0x1E), 0.0),
                    new GradientStop(Color.FromRgb(0x0A, 0x0C, 0x10), 0.45),
                    new GradientStop(Color.FromRgb(0x04, 0x05, 0x07), 1.0),
                },
            };
            brush.Freeze();
            return brush;
        }

        /// <summary>纯黑主题的不透明浅色底图（系统浅色模式）。</summary>
        private static Brush CreateOpaqueLightBrush()
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromRgb(0xFA, 0xFA, 0xFC), 0.0),
                    new GradientStop(Color.FromRgb(0xF2, 0xF3, 0xF6), 0.45),
                    new GradientStop(Color.FromRgb(0xE9, 0xEA, 0xEE), 1.0),
                },
            };
            brush.Freeze();
            return brush;
        }

        /// <summary>按配置启停监控采样：关闭后不再有任何定时读取，主线程零负担。</summary>
        private void ApplyMetricsTimer()
        {
            if (Config.ShowSystemMetrics == _metricsRunning)
            {
                return;
            }

            _metricsRunning = Config.ShowSystemMetrics;

            if (_metricsRunning)
            {
                _metrics.Start();
            }
            else
            {
                _metrics.Stop();
                IdleMetrics.Text = string.Empty;
            }

            UpdateTexts();
        }

        private void OnMetricsUpdated(object? sender, EventArgs e) => UpdateMetricsText();

        /// <summary>插件指标更新：回到 UI 线程刷新状态行与插件卡片。</summary>
        private void OnPluginMetricsUpdated(object? sender, PluginMetricsEventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPluginMetricsUpdated(sender, e)));
                return;
            }

            string id = e.Plugin.Manifest.Id;
            _pluginMetrics[id] = e.Metrics;

            // 当前卡片正在展示这个插件：立即刷新数字
            if (_pluginTarget && !_pluginSlideActive && _pluginCards.Count > 0)
            {
                PluginDescriptor current = _pluginCards[Math.Clamp(_pluginIndex, 0, _pluginCards.Count - 1)];
                if (string.Equals(current.Manifest.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    RenderFrontPluginCard();
                }
            }

            UpdateMetricsText();
        }

        /// <summary>插件推送通知：转成岛内消息面板的一条消息。</summary>
        private void OnPluginNotification(object? sender, PluginNotificationEventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPluginNotification(sender, e)));
                return;
            }

            string appName = string.IsNullOrWhiteSpace(e.Notification.AppName)
                ? e.Plugin.Manifest.Name
                : e.Notification.AppName;

            EnqueueMessage(new NotificationItem
            {
                AppName = appName,
                AppKey = "plugin:" + e.Plugin.Manifest.Id,
                Title = e.Notification.Title,
                Body = e.Notification.Body,
                Accent = AccentPink,
            });
        }

        #region 动画档位（三档策略 / 自动降级 / 形变录制）

        private void InitAnimationQuality()
        {
            _quality.LevelChanged += OnAnimationQualityChanged;
            _motion.Completed += OnMotionTraceCompleted;
            _appliedQualityKey = Config.AnimationQuality;
            _quality.Configure(
                Config.AnimationQuality,
                AnimationHardwareProbe.TryGetVideoMemoryBytes(),
                PluginAnimationFloor());
            ApplyAnimationQuality();
        }

        /// <summary>动画皮肤插件声明的质量下限（宿主只会比它更高，不会更低）。</summary>
        private AnimationProfile? PluginAnimationFloor()
        {
            return _plugins.PreferredAnimationQuality is PluginAnimationQuality quality
                ? (AnimationProfile)(int)quality
                : (AnimationProfile?)null;
        }

        /// <summary>档位变化：重写弹簧参数。自动降级时刻意不弹消息，只在岛上亮一颗小点。</summary>
        private void OnAnimationQualityChanged(object? sender, EventArgs e) => ApplyAnimationQuality();

        /// <summary>把当前档位落到每条弹簧通道（子步 / 缓动），并同步帧率与玻璃采样率。</summary>
        private void ApplyAnimationQuality()
        {
            AnimationTuning tuning = AnimationQualityModes.Tuning(_quality.Level);
            _tuning = tuning;

            bool easeAll = tuning.EasedAll;
            bool easeSecondary = easeAll || tuning.EaseSecondary;
            double subStep = tuning.SubStepSeconds;

            // 主形变（胶囊本体 / 详情面板）在平衡档仍保留弹簧，其余通道退化成缓动
            _morphSpring.Eased = easeAll;
            _detailSpring.Eased = easeAll;
            _pluginSpring.Eased = easeSecondary;
            _pluginSlideSpring.Eased = easeSecondary;
            _messageSpring.Eased = easeSecondary;
            _introSpring.Eased = easeSecondary;
            _siriSpring.Eased = easeSecondary;

            _morphSpring.SubStepSeconds = subStep;
            _detailSpring.SubStepSeconds = subStep;
            _messageSpring.SubStepSeconds = subStep;
            _introSpring.SubStepSeconds = subStep;
            _siriSpring.SubStepSeconds = subStep;
            _pluginSpring.SubStepSeconds = subStep;
            _pluginSlideSpring.SubStepSeconds = subStep;

            // 弱 GPU 上停掉 Siri 光晕衰减这类纯装饰动画；回到高画质且透镜开着时再续上
            if (tuning.AllowSiriGlow)
            {
                if (_siriTarget || _siriCollapsing)
                {
                    _siriGlowTimer?.Start();
                }
            }
            else
            {
                _siriGlowTimer?.Stop();
            }

            ApplyBlobTuning();
            UpdateQualityDot();

            // 正在形变就按新档位重新起帧，保证下一次动画立刻用上新参数
            if (IsLoaded && (_springRunning || !_morphSpring.IsSettled))
            {
                EnsureSpring();
            }

            // 动画档位上限决定 Auto 性能档的落档（Eco → 静态玻璃片）：落档变化必须重装玻璃层。
            if (IsLoaded && _glass != null
                && !string.Equals(_glassProfileKey, GlassProfileKey(), StringComparison.Ordinal))
            {
                ApplyTheme();
            }
        }

        /// <summary>自动档降到平衡 / 省电时亮一颗小圆点，其余情况隐藏。</summary>
        private void UpdateQualityDot()
        {
            QualityDot.Visibility = _quality.AutoEnabled && _quality.IsDegraded
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        /// <summary>右键菜单：开始录制形变动画；录制中再次点击则结束并导出 Lottie。</summary>
        private void OnExportMotionTrace(object sender, RoutedEventArgs e)
        {
            if (_motion.IsRecording)
            {
                FinishMotionTrace();
                return;
            }

            _motion.Start();
            EnqueueMessage(new NotificationItem
            {
                AppName = "Pynelith",
                AppKey = "pynelith:motion",
                Title = "开始录制形变动画",
                Body = "拖动或展开胶囊，最多 8 秒；再次点右键菜单即可导出 Lottie。",
                Accent = AccentPink,
            });
        }

        private void OnMotionTraceCompleted(object? sender, EventArgs e) => FinishMotionTrace();

        /// <summary>结束录制并写出 Lottie JSON（%APPDATA%\Pynelith\Motion）。</summary>
        private void FinishMotionTrace()
        {
            IReadOnlyList<MotionFrame> frames = _motion.Stop();
            if (frames.Count == 0)
            {
                return;
            }

            try
            {
                string directory = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Pynelith",
                    "Motion");

                string path = MotionTrace.Export(
                    frames,
                    Math.Max(1, ActualWidth),
                    Math.Max(1, ActualHeight),
                    Math.Clamp(Config.AnimationFps, 30, 144),
                    directory);

                EnqueueMessage(new NotificationItem
                {
                    AppName = "Pynelith",
                    AppKey = "pynelith:motion",
                    Title = "已导出形变动画",
                    Body = path,
                    Accent = AccentPink,
                });
            }
            catch (Exception ex)
            {
                EnqueueMessage(new NotificationItem
                {
                    AppName = "Pynelith",
                    AppKey = "pynelith:motion",
                    Title = "导出形变动画失败",
                    Body = ex.Message,
                    Accent = AccentPink,
                });
            }
        }

        #endregion

        #region 插件面板（点击展开 / 滚轮切换）

        /// <summary>插件列表变化（启用 / 禁用 / 导入 / 卸载）后重建卡片。</summary>
        private void OnPluginsChanged(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPluginsChanged(sender, e)));
                return;
            }

            RefreshPluginCards();

            // 动画皮肤可能刚被启用 / 禁用：质量下限跟着变
            _quality.SetPluginFloor(PluginAnimationFloor());
        }

        /// <summary>滚轮切换：向下滚（Delta&lt;0）看下一个，向上滚看上一个。</summary>
        private void OnIslandWheel(object sender, MouseWheelEventArgs e)
        {
            if (!_pluginTarget || e.Delta == 0)
            {
                return;
            }

            SwitchPlugin(e.Delta > 0 ? -1 : 1);
            e.Handled = true;
        }

        /// <summary>右键菜单：任意状态下开关插件面板（播放详情展开时也能进）。</summary>
        private void OnOpenPluginPanel(object sender, RoutedEventArgs e) => TogglePluginPanel();

        /// <summary>中键单击胶囊：任意状态下开关插件面板（与右键菜单同一条路径）。</summary>
        private void OnIslandMiddleUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle)
            {
                return;
            }

            TogglePluginPanel();
            e.Handled = true;
        }

        /// <summary>打开 / 收起插件面板；播放详情展开时先让位给插件面板。</summary>
        private void TogglePluginPanel()
        {
            if (_replyActive || _siriTarget || _messageShowing)
            {
                return;
            }

            if (_pluginTarget)
            {
                SetPluginPanel(false);
            }
            else
            {
                SetDetail(false);
                SetPluginPanel(true);
            }

            Reposition();
        }

        /// <summary>展开 / 收起插件面板。</summary>
        private void SetPluginPanel(bool open)
        {
            if (open)
            {
                RefreshPluginCards();
                if (_pluginCards.Count == 0)
                {
                    // 没装插件时保持原有「点击展开大时钟」行为
                    open = false;
                }
                else
                {
                    _detail = false;
                    _detailSpring.SetTarget(0);
                    RenderFrontPluginCard();
                }
            }

            if (_pluginTarget == open)
            {
                return;
            }

            _pluginTarget = open;
            if (!open && _pluginSlideActive)
            {
                CommitPluginSlide();
            }

            if (EffectiveAnimationMs <= 0)
            {
                _pluginSpring.SnapTo(open ? 1 : 0);
                ApplyMorph(_morphSpring.Value);
                return;
            }

            EnsureSpring();
        }

        /// <summary>重建插件卡片列表（坏清单也展示，便于在岛上看到失败原因）。</summary>
        private void RefreshPluginCards()
        {
            _pluginCards.Clear();
            foreach (PluginDescriptor descriptor in _plugins.Plugins)
            {
                if (!string.IsNullOrWhiteSpace(descriptor.Manifest.Id))
                {
                    _pluginCards.Add(descriptor);
                }
            }

            if (_pluginCards.Count == 0)
            {
                _pluginIndex = 0;
            }
            else if (_pluginIndex >= _pluginCards.Count)
            {
                _pluginIndex = 0;
            }

            if (_pluginTarget)
            {
                RenderFrontPluginCard();
            }
        }

        /// <summary>滚轮 / 方向键切换：旧卡左出、新卡右入（或反向）。</summary>
        private void SwitchPlugin(int delta)
        {
            if (_pluginCards.Count <= 1 || _pluginSlideActive)
            {
                return;
            }

            int next = (_pluginIndex + delta) % _pluginCards.Count;
            if (next < 0)
            {
                next += _pluginCards.Count;
            }

            _pluginSlideDirection = delta >= 0 ? 1 : -1;
            _pluginIncomingIndex = next;

            RenderPluginCard(
                _pluginCards[next],
                PluginIncomingName,
                PluginIncomingBadge,
                PluginIncomingKind,
                PluginIncomingMetrics,
                PluginIncomingDots,
                next);

            PluginCardIncoming.Visibility = Visibility.Visible;
            PluginCardIncoming.Opacity = 0;
            PluginIncomingShift.X = _pluginSlideDirection * PluginSlideDistance;
            PluginFrontShift.X = 0;
            PluginCardFront.Opacity = 1;

            _pluginSlideSpring.SnapTo(0);
            _pluginSlideActive = true;
            EnsureSpring();
        }

        /// <summary>滑动结束：把新卡内容提交到常驻卡片，复位两张卡的位移。</summary>
        private void CommitPluginSlide()
        {
            if (!_pluginSlideActive)
            {
                PluginFrontShift.X = 0;
                PluginCardFront.Opacity = 1;
                return;
            }

            _pluginIndex = _pluginIncomingIndex;
            _pluginSlideActive = false;

            PluginCardIncoming.Visibility = Visibility.Collapsed;
            PluginCardIncoming.Opacity = 0;
            PluginIncomingShift.X = 0;
            PluginFrontShift.X = 0;
            PluginCardFront.Opacity = 1;

            RenderFrontPluginCard();
        }

        /// <summary>逐帧更新两张卡片的位移与透明度（由 ApplyMorph 每帧调用）。</summary>
        private void ApplyPluginSlideVisual()
        {
            if (!_pluginSlideActive)
            {
                PluginFrontShift.X = 0;
                PluginCardFront.Opacity = 1;
                return;
            }

            double p = Math.Clamp(_pluginSlideSpring.Value, 0, 1);
            double direction = _pluginSlideDirection;

            PluginFrontShift.X = -direction * PluginSlideDistance * p;
            PluginCardFront.Opacity = 1 - p;

            PluginIncomingShift.X = direction * PluginSlideDistance * (1 - p);
            PluginCardIncoming.Opacity = p;
        }

        private void RenderFrontPluginCard()
        {
            if (_pluginCards.Count == 0)
            {
                return;
            }

            _pluginIndex = Math.Clamp(_pluginIndex, 0, _pluginCards.Count - 1);
            RenderPluginCard(
                _pluginCards[_pluginIndex],
                PluginFrontName,
                PluginFrontBadge,
                PluginFrontKind,
                PluginFrontMetrics,
                PluginFrontDots,
                _pluginIndex);
        }

        private void RenderPluginCard(
            PluginDescriptor descriptor,
            TextBlock name,
            Border badge,
            TextBlock kind,
            StackPanel metrics,
            StackPanel dots,
            int index)
        {
            name.Text = string.IsNullOrWhiteSpace(descriptor.Manifest.Name)
                ? descriptor.Manifest.Id
                : descriptor.Manifest.Name;
            kind.Text = PluginKindLabel(descriptor.Manifest.Kind);
            badge.Visibility = Visibility.Visible;

            metrics.Children.Clear();
            if (descriptor.State == PluginState.Failed || descriptor.State == PluginState.Invalid)
            {
                badge.Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0x6B, 0x6B));
                AddPluginMetricLine(metrics, "加载失败：" + descriptor.Error, "#FFFF8A8A");
            }
            else
            {
                badge.Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));

                IReadOnlyList<PluginMetric> list = GetPluginMetrics(descriptor);
                if (list.Count == 0)
                {
                    string hint = string.IsNullOrWhiteSpace(descriptor.Manifest.Description)
                        ? "已就绪"
                        : descriptor.Manifest.Description;
                    AddPluginMetricLine(metrics, hint, "#A6FFFFFF");
                }
                else
                {
                    for (int i = 0; i < list.Count && i < 3; i++)
                    {
                        AddPluginMetricLine(metrics, list[i].ToDisplayText(), "#F5FFFFFF");
                    }
                }
            }

            RenderPluginDots(dots, index);
        }

        private IReadOnlyList<PluginMetric> GetPluginMetrics(PluginDescriptor descriptor)
        {
            string id = descriptor.Manifest.Id;
            if (_pluginMetrics.TryGetValue(id, out IReadOnlyList<PluginMetric>? cached))
            {
                return cached;
            }

            IReadOnlyList<PluginMetric> live = _plugins.GetMetrics(id);
            if (live.Count > 0)
            {
                _pluginMetrics[id] = live;
            }

            return live;
        }

        private static void AddPluginMetricLine(StackPanel host, string text, string color)
        {
            host.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 11,
                Margin = new Thickness(0, 0, 0, 2),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)),
            });
        }

        private void RenderPluginDots(StackPanel host, int active)
        {
            host.Children.Clear();
            for (int i = 0; i < _pluginCards.Count; i++)
            {
                bool on = i == active;
                host.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = on ? 6 : 4,
                    Height = on ? 6 : 4,
                    Margin = new Thickness(0, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = new SolidColorBrush(on
                        ? Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)
                        : Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF)),
                });
            }
        }

        private static string PluginKindLabel(PluginKind kind)
        {
            return kind switch
            {
                PluginKind.NotificationSource => "通知源",
                PluginKind.MonitorSource => "监控源",
                PluginKind.AiBackend => "AI 后端",
                PluginKind.Skin => "皮肤",
                _ => "插件",
            };
        }

        #endregion

        #region 交互通知（MCP ask：带输入框，回车发送）

        /// <summary>
        /// 供插件（如 MCP 桥）向用户提问：弹出原生通知样式，并附带回复输入栏。
        /// 返回用户输入；超时 / Esc / 取消 / 直接收起面板时返回 null。
        /// </summary>
        private Task<string?> AskUserAsync(string title, string body, int timeoutSeconds, CancellationToken cancellationToken)
        {
            if (!Dispatcher.CheckAccess())
            {
                return Dispatcher
                    .InvokeAsync(() => AskUserAsync(title, body, timeoutSeconds, cancellationToken))
                    .Task
                    .Unwrap();
            }

            if (_replyActive)
            {
                // 已有待回复的交互通知：不排队，直接告诉调用方暂不可用
                return Task.FromResult<string?>(null);
            }

            return ShowInteractivePromptAsync(title, body, timeoutSeconds, cancellationToken);
        }

        private Task<string?> ShowInteractivePromptAsync(
            string title,
            string body,
            int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            _messageQueue.Clear();
            _messageHoldTimer.Stop();
            if (_siriTarget)
            {
                CollapseSiri();
            }

            SetPluginPanel(false);

            _replyActive = true;
            _replyCompletion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            _messageShowing = true;
            _messageTargetOn = true;
            _detail = false;
            _currentNotification = null;

            MessageApp.Text = string.IsNullOrWhiteSpace(title) ? "MCP 插件" : title;
            MessageBody.Text = NormalizeMessage(body);
            ReplyInput.Text = string.Empty;
            ReplyBar.Visibility = Visibility.Visible;

            ApplyMessageLayout();
            ApplyWindowSize();
            if (!_dragging)
            {
                Reposition();
            }

            AnimateMessage(true);

            int seconds = timeoutSeconds > 0 ? timeoutSeconds : 300;
            _replyTimeoutTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromSeconds(Math.Clamp(seconds, 5, 3600)),
            };
            _replyTimeoutTimer.Tick += (_, _) => FinishReply(null);
            _replyTimeoutTimer.Start();

            if (cancellationToken.CanBeCanceled)
            {
                _replyCancel = cancellationToken.Register(
                    () => Dispatcher.BeginInvoke(new Action(() => FinishReply(null))));
            }

            // 输入框必须拿到键盘焦点，否则回车不会触发发送
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_replyActive)
                {
                    return;
                }

                ReplyInput.Focus();
                Keyboard.Focus(ReplyInput);
            }), DispatcherPriority.Input);

            return _replyCompletion.Task;
        }

        /// <summary>结束等待中的回复：完成 Task、隐藏输入栏并收起通知面板。</summary>
        private void FinishReply(string? text)
        {
            if (!_replyActive)
            {
                return;
            }

            _replyActive = false;

            _replyTimeoutTimer?.Stop();
            _replyTimeoutTimer = null;
            _replyCancel.Dispose();
            _replyCancel = default;
            ReplyBar.Visibility = Visibility.Collapsed;

            TaskCompletionSource<string?>? completion = _replyCompletion;
            _replyCompletion = null;
            completion?.TrySetResult(text);

            _messageQueue.Clear();
            _messageHoldTimer.Stop();
            if (_messageShowing)
            {
                AnimateMessage(false);
            }
        }

        private void SubmitReply()
        {
            if (!_replyActive)
            {
                return;
            }

            FinishReply((ReplyInput.Text ?? string.Empty).Trim());
        }

        private void OnReplyKeyDown(object sender, KeyEventArgs e)
        {
            if (!_replyActive || e.Key != Key.Enter)
            {
                return;
            }

            // Shift+Enter 换行；单独 Enter 发送
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                return;
            }

            e.Handled = true;
            SubmitReply();
        }

        private void OnReplySend(object sender, RoutedEventArgs e) => SubmitReply();

        /// <summary>点击是否落在回复栏内部（避免点输入框时把交互通知收起）。</summary>
        private bool IsInsideReplyBar(DependencyObject? source)
        {
            DependencyObject? node = source;
            int guard = 0;
            while (node != null && guard++ < 256)
            {
                if (ReferenceEquals(node, ReplyBar))
                {
                    return true;
                }

                node = ParentOf(node);
            }

            return false;
        }

        #endregion

        /**
         * 监控文本固定宽度（等宽字体），数值变化不会改变胶囊宽度；
         * 任一指标超过 85% 时转为警示色，便于一眼看出高负载。
         */
        private void UpdateMetricsText()
        {
            if (!Config.ShowSystemMetrics)
            {
                IdleMetrics.Text = string.Empty;
                IdleDetailMetrics.Text = string.Empty;
                IdleDetailStatus.Text = string.Empty;
                return;
            }

            if (!_metrics.IsAvailable)
            {
                IdleMetrics.Text = "CPU --%  RAM --%";
                IdleDetailMetrics.Text = "CPU --% · RAM --%";
            }
            else
            {
                IdleMetrics.Text = string.Format(
                    "CPU {0,3:0}%  RAM {1,2:0}%",
                    _metrics.CpuPercent,
                    _metrics.MemoryPercent);

                IdleDetailMetrics.Text = string.Format(
                    "CPU {0:0}% · RAM {1:0.0}%",
                    _metrics.CpuPercent,
                    _metrics.MemoryPercent);
            }

            IdleDetailStatus.Text = BuildStatusLine();

            double peak = Math.Max(_metrics.CpuPercent, _metrics.MemoryPercent);
            Brush brush = peak >= 85
                ? new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))
                : (Brush)FindResource("TextSecondary");

            IdleMetrics.Foreground = brush;
            IdleDetailMetrics.Foreground = brush;
        }

        /// <summary>详情态第二行：电量 / 亮度 / 实时网速（取不到的项自动省略）。</summary>
        private string BuildStatusLine()
        {
            var parts = new List<string>(4);

            if (_status.BatteryPercent >= 0)
            {
                parts.Add(string.Format("电量 {0}%", _status.BatteryPercent));
            }

            if (_status.BrightnessPercent >= 0)
            {
                parts.Add(string.Format("亮度 {0}%", _status.BrightnessPercent));
            }

            parts.Add(string.Format("↓{0} ↑{1}",
                FormatRate(_status.DownloadKbps),
                FormatRate(_status.UploadKbps)));

            // 插件指标（天气、倒计时等）追加在最后
            string pluginSummary = _plugins.MetricSummary;
            if (!string.IsNullOrEmpty(pluginSummary))
            {
                parts.Add(pluginSummary);
            }

            return string.Join(" · ", parts);
        }

        /// <summary>把 KB/s 格式化成紧凑的速率文本。</summary>
        private static string FormatRate(double kbps)
        {
            if (kbps < 0)
            {
                return "--";
            }

            return kbps < 1024
                ? string.Format("{0:0}K/s", kbps)
                : string.Format("{0:0.0}M/s", kbps / 1024.0);
        }

        #endregion

        #region 系统通知接管

        private SystemNotificationBridge? _bridge;
        private bool _takeoverActive;
        private bool _bridgeAuthorized;

        /// <summary>按配置创建/重建通知桥；不可用时回退模拟通知。</summary>
        private void SetupBridge()
        {
            _takeoverActive = Config.TakeoverNotifications;

            _bridge?.Dispose();
            _bridge = null;
            _bridgeAuthorized = false;

            // 是否"接管"只决定要不要撤下系统原生 Toast；
            // 消息本身始终监听，用于自动展开岛内展示。
            _bridge = SystemNotificationBridge.TryCreate(_takeoverActive);
            if (_bridge == null)
            {
                return;
            }

            _bridge.Received += OnSystemNotification;
            _ = InitializeBridgeAsync(_bridge);
        }

        private async Task InitializeBridgeAsync(SystemNotificationBridge bridge)
        {
            bool allowed = await bridge.EnsureAccessAsync();

            if (_bridge != bridge)
            {
                return;
            }

            if (allowed)
            {
                _bridgeAuthorized = true;

                // 全屏降载期间不轮询，退出全屏时 Resume 再启动
                if (!_hiddenByFullscreen)
                {
                    bridge.Start();
                }
            }
            // 未授权时保持安静：不再生成模拟消息，设置页里有授权引导链接。
        }

        private void OnSystemNotification(NotificationItem item)
        {
            // 不做黑白名单过滤：所有系统通知一律进入岛内展示队列
            _history.Add(item);
            EnqueueMessage(item);

            // 只有命中应用白名单 / 关键词的通知才升级为融球，避免通知太多太吵
            MaybePublishNotificationBlob(item);
        }

        #region 消息展示

        /// <summary>
        /// 收到一条消息：直接入队（不做任何黑白名单过滤）。
        /// 当前没有消息时立即展开；否则排队，等当前消息停留结束后接着展示。
        /// </summary>
        private void EnqueueMessage(NotificationItem item)
        {
            string text = NormalizeMessage(item.FullText);
            if (text.Length == 0)
            {
                return;
            }

            _messageQueue.Enqueue(item);
            while (_messageQueue.Count > 20)
            {
                _messageQueue.Dequeue();
            }

            if (!_messageShowing || !_messageTargetOn)
            {
                StartNextMessage();
            }
        }

        /// <summary>取出队列中的下一条消息，展开面板并开始停留计时。</summary>
        private void StartNextMessage()
        {
            if (_messageQueue.Count == 0)
            {
                return;
            }

            NotificationItem item = _messageQueue.Dequeue();
            _currentNotification = item;

            _messageShowing = true;
            _detail = false; // 消息结束后回到默认紧凑形态
            SetPluginPanel(false);

            // 面板互斥：消息面板展开时收起 Siri 透镜
            if (_siriTarget)
            {
                CollapseSiri();
            }

            MessageApp.Text = item.AppName;
            MessageBody.Text = item.FullText;

            ApplyMessageLayout();

            ApplyWindowSize();
            if (!_dragging)
            {
                Reposition();
            }

            // 停留时长沿用「消息停留」配置，默认约 5 秒
            _messageHoldTimer.Stop();
            _messageHoldTimer.Interval = TimeSpan.FromMilliseconds(
                Math.Clamp(Config.NotificationDurationMs, 1500, 15000));
            _messageHoldTimer.Start();

            AnimateMessage(true);
        }

        /// <summary>停留结束：队列里还有消息就继续展示，否则平滑收回。</summary>
        private void OnMessageHoldElapsed()
        {
            _messageHoldTimer.Stop();

            // 交互通知（MCP ask）要等用户回复，不自动收起
            if (_replyActive)
            {
                return;
            }

            if (_messageQueue.Count > 0)
            {
                StartNextMessage();
                return;
            }

            AnimateMessage(false);
        }

        /// <summary>点击消息或需要强制收起时：清空排队消息并平滑收回。</summary>
        private void DismissMessages()
        {
            // 等待中的插件调用以 null 结束，避免 MCP 请求永远挂起
            if (_replyActive)
            {
                FinishReply(null);
                return;
            }

            _messageQueue.Clear();
            _messageHoldTimer.Stop();
            AnimateMessage(false);
        }

        /// <summary>展开 / 收回消息面板：按配置动画时长走弹簧，0 时长时立即落位。</summary>
        private void AnimateMessage(bool expanded)
        {
            _messageTargetOn = expanded;

            if (EffectiveAnimationMs <= 0)
            {
                _messageSpring.SnapTo(expanded ? 1 : 0);
                StopSpring();
                ApplyMorph(_morphSpring.Value);

                if (!expanded)
                {
                    FinishMessageCollapse();
                }

                return;
            }

            EnsureSpring();
        }

        /// <summary>消息完全收回后恢复窗口尺寸并清空文本，避免残留内容占内存。</summary>
        private void FinishMessageCollapse()
        {
            _messageShowing = false;
            _detail = false;
            _detailSpring.SnapTo(0);

            MessageApp.Text = string.Empty;
            MessageBody.Text = string.Empty;
            ReplyBar.Visibility = Visibility.Collapsed;
            _currentNotification = null;

            ApplyWindowSize();
            ApplyMorph(_morphSpring.Value);

            if (!_dragging)
            {
                Reposition();
            }
        }

        /// <summary>
        /// 按文本实测消息面板尺寸：宽度取屏宽的合理上限，正文自动换行；
        /// 高度按文字行数增长，超长文本逐级缩小字号直到完整放下（不截断）。
        /// </summary>
        private void ApplyMessageLayout()
        {
            double scale = Math.Max(0.01, Config.GlobalScale);
            Rect work = SystemParameters.WorkArea;

            double padding = 16;
            double maxPreWidth = Math.Max(200, work.Width / scale - 48);
            double preWidth = Math.Min(420, maxPreWidth);
            double bodyWidth = Math.Max(140, preWidth - padding * 2);

            // 允许消息面板占据接近整屏的高度，配合字号收缩，常见长消息都能完整放下
            double maxPreHeight = Math.Max(160, Math.Min(520, work.Height / scale - 60));

            // 固定 chrome：应用名行高 + 间距 + 上下内边距
            double chrome = 18 + 4 + 24;

            // 交互通知额外占一层输入栏（含间距）
            double replyExtra = 0;
            if (_replyActive)
            {
                ReplyBar.Measure(new Size(bodyWidth, double.PositiveInfinity));
                replyExtra = Math.Ceiling(ReplyBar.DesiredSize.Height) + 8;
            }

            double fontSize = 12.5;
            double bodyHeight;

            while (true)
            {
                MessageBody.FontSize = fontSize;
                MessageBody.Width = bodyWidth;
                MessageBody.Measure(new Size(bodyWidth, double.PositiveInfinity));
                bodyHeight = MessageBody.DesiredSize.Height;

                if (chrome + replyExtra + bodyHeight <= maxPreHeight || fontSize <= 8.0)
                {
                    break;
                }

                fontSize -= 0.5;
            }

            // 极端超长消息的兜底：限制可视高度，超出部分通过滚动条查看，绝不让文字溢出胶囊
            double bodyArea = Math.Max(40, maxPreHeight - chrome - replyExtra);
            double visibleHeight = Math.Min(bodyHeight, bodyArea);
            MessageScroll.Height = visibleHeight;

            double preHeight = Math.Clamp(chrome + replyExtra + visibleHeight, 64, maxPreHeight);
            NotificationLayer.Width = preWidth;
            NotificationLayer.Height = preHeight;

            _notifWidth = preWidth * scale;
            _notifHeight = preHeight * scale;
        }

        /// <summary>去掉控制字符（保留换行/制表），避免乱码影响排版。</summary>
        private static string NormalizeMessage(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(body.Length);
            foreach (char c in body)
            {
                if (c == '\r')
                {
                    continue;
                }

                if (c == '\n' || c == '\t' || !char.IsControl(c))
                {
                    builder.Append(c);
                }
            }

            return builder.ToString().Trim();
        }

        #endregion

        #endregion

        /// <summary>窗口固定为最大形态尺寸（详情展开态）；胶囊按当前形态在窗口内顶部居中。</summary>
        private void ApplyWindowSize()
        {
            double scale = Config.GlobalScale;
            var m = Metrics();

            double windowWidth = Math.Max(m.DetailW, m.MediaW);
            double windowHeight = Math.Max(m.DetailH, m.IdleH);

            // Siri 透镜（正圆 + 下方文字）比常规形态更高：窗口必须让出空间，
            // 否则透镜底部与错误提示会被窗口边界裁掉。
            if (_siri != null)
            {
                windowWidth = Math.Max(windowWidth, 260 * scale);
                windowHeight = Math.Max(windowHeight, 256 * scale + 8);
            }

            // 消息面板可能比常规形态更大：窗口需要临时让出足够空间，避免文本被裁切
            if (_messageShowing)
            {
                windowWidth = Math.Max(windowWidth, _notifWidth);
                windowHeight = Math.Max(windowHeight, _notifHeight);
            }

            // 融球舞台：左右对称加宽、只在下方加高，且**始终预留、不随融球开关变化**。
            // 若这里跟着开关条件增减，窗口宽度一变，居中的胶囊在窗口内的坐标基准就整体
            // 平移 Δw/2；而融球小球用的是窗口内绝对坐标，来不及同步，开关瞬间小球会先
            // 出现在旧坐标处（相对新窗口已偏到一侧），再从屏幕左右两侧"飞"回胶囊。
            // 舞台只是透明区域（IslandRoot 无 Background，不吞点击），恒定预留没有副作用，
            // 也符合"窗口固定为最大形态尺寸"的既有约定。
            windowWidth += BlobStageWidth * scale * 2;
            windowHeight += BlobStageHeight * scale;

            // 预留回弹余量：弹簧过冲时胶囊不会撞上窗口边界被裁掉。
            // 窗口本身是透明的，多出的 5% 只扩大一圈不可见区域，不影响观感。
            double previousWidth = Width;
            Width = windowWidth * BounceHeadroom;
            Height = windowHeight * BounceHeadroom;

            // 兜底：任何让窗口宽度变化的场景（消息面板展开、Siri 启停、缩放调整…）都会让
            // 居中胶囊在窗口内的 x 平移 Δw/2。融球小球存的是窗口内绝对坐标，这里把当前
            // 位置与目标一起平移，避免小球从屏幕某一侧"飞"回胶囊。
            if (!double.IsNaN(previousWidth) && !double.IsNaN(Width))
            {
                double shift = (Width - previousWidth) * 0.5;
                if (Math.Abs(shift) > 0.001 && (_blobActive || BlobLayer.Visibility == Visibility.Visible))
                {
                    _blobX.Value += shift;
                    _blobX.Target += shift;
                }
            }

            ContentScale.ScaleX = scale;
            ContentScale.ScaleY = scale;

            // 欢迎动画层在 ContentHost 之外，需自己跟随全局缩放
            IntroHelloScale.ScaleX = scale;
            IntroHelloScale.ScaleY = scale;

            // 紧凑态文字随胶囊高度收放：36 高 ≈ 12px，更矮时自动变小，避免字被上下裁切
            double compactFont = Math.Clamp(Config.CollapsedHeight * 0.34, 7, 12);
            CompactLyricA.FontSize = compactFont;
            CompactLyricB.FontSize = compactFont;

            Visibility lyricVisibility = Config.LyricsEnabled ? Visibility.Visible : Visibility.Collapsed;
            CompactLyricHost.Visibility = lyricVisibility;
            DetailLyricHost.Visibility = lyricVisibility;
        }

        #endregion

        #region 弹簧形变（加固版）

        /// <summary>
        /// 三种形态：空闲（时间胶囊）→ 媒体紧凑（封面+歌词）→ 展开（大封面+曲目信息+歌词）。
        /// 紧凑态高度与空闲态一致；只有展开态更高。
        /// </summary>
        private (double IdleW, double IdleH, double MediaW, double MediaH, double DetailW, double DetailH) Metrics()
        {
            double scale = Config.GlobalScale;
            double idleHeight = Config.CollapsedHeight * scale;
            double mediaWidth = Config.ExpandedWidth * scale;

            // 空闲态宽度完全由「空闲宽度」滑块决定（再乘全局缩放），内容不得把它撑大：
            // 放不下的段落由 RemeasureIdle 按优先级收起，保证滑块调到多小都能生效。
            double idleWidth = Config.CollapsedWidth * scale;

            // 展开面板宽度上限 = 屏幕宽度 × 0.42（1080p ≈ 800px，2K ≈ 1070px），
            // 同时不小于内容需要的 320。
            Rect work = SystemParameters.WorkArea;
            double detailWidth = Math.Min(
                Math.Max(320 * scale, mediaWidth),
                Math.Max(240, work.Width * 0.42));

            return (
                idleWidth,
                idleHeight,
                mediaWidth,
                idleHeight,
                // 展开态是仿 iOS 灵动岛的播放面板：320×140（高度落在规范的 80~140 内）
                detailWidth,
                Math.Max(140 * scale, idleHeight));
        }

        /// <summary>
        /// 把形态进度应用到胶囊尺寸与内容交叉淡入。
        /// 关键：内容层是固定尺寸的，动画帧内只改容器尺寸与 Opacity，
        /// 不做任何布局重算/字号变更，因此展开过程不会卡顿或抖动。
        /// </summary>
        private void ApplyMorph(double p)
        {
            if (double.IsNaN(p) || double.IsInfinity(p))
            {
                p = _morphSpring.Target;
                _morphSpring.Velocity = 0;
            }

            double detailValue = _detailSpring.Value;
            if (double.IsNaN(detailValue) || double.IsInfinity(detailValue))
            {
                detailValue = _detail ? 1 : 0;
                _detailSpring.Velocity = 0;
            }

            // 形态进度不允许过冲（宽度突跳会撞窗口边界）；展开类通道允许轻微过冲，
            // 由窗口预留的 BounceHeadroom 兜住，形成 Apple 式的弹性收尾。
            double pc = Math.Clamp(p, 0, 1);
            double d = Math.Clamp(detailValue, 0, 1.06);
            double d01 = Math.Clamp(detailValue, 0, 1);

            // 展开在两种形态下都有效：待机展开（大时钟）与媒体展开（曲目详情）
            double mediaDetail = d * pc;
            double idleDetail = d * (1 - pc);
            double scale = Math.Max(0.01, Config.GlobalScale);
            var m = Metrics();

            double idleDetailWidth = Math.Max(m.IdleW, 224 * scale);
            double idleDetailHeight = Math.Max(60 * scale, m.IdleH);
            double width = m.IdleW
                + (m.MediaW - m.IdleW) * pc
                + (m.DetailW - m.MediaW) * mediaDetail
                + (idleDetailWidth - m.IdleW) * idleDetail;
            double height = m.IdleH
                + (idleDetailHeight - m.IdleH) * idleDetail
                + (m.DetailH - m.IdleH) * mediaDetail;

            // 消息层：独立弹簧把胶囊从当前形态平滑拉到消息面板尺寸（再平滑收回）
            double n = Math.Clamp(_messageSpring.Value, 0, 1.06);
            if (n > 0.0001)
            {
                width += (_notifWidth - width) * n;
                height += (_notifHeight - height) * n;
            }

            // 欢迎动画：独立弹簧把胶囊撑到能容纳 hello 的尺寸，播完再收回原形。
            // 用户可能把胶囊配置得很小，不撑开就会把 hello 裁掉。
            double intro = Math.Clamp(_introSpring.Value, 0, 1.06);
            if (intro > 0.0001)
            {
                double introWidth = 86 * scale;
                double introHeight = 34 * scale;
                width += (introWidth - width) * intro;
                height += (introHeight - height) * intro;
            }

            // Siri 透镜：独立弹簧把胶囊拉到透镜尺寸（透镜是正圆 + 下方文字）
            double siri = Math.Clamp(_siriSpring.Value, 0, 1.06);
            double siriAlpha = Math.Clamp(siri * 1.2, 0, 1);
            if (siri > 0.0001)
            {
                double siriWidth = 260 * scale;
                double siriHeight = 256 * scale;
                width += (siriWidth - width) * siri;
                height += (siriHeight - height) * siri;
            }

            // 插件面板：点击待机胶囊展开，滚轮左右切换插件卡片
            double plugin = Math.Clamp(_pluginSpring.Value, 0, 1.06);
            if (plugin > 0.0001)
            {
                double pluginWidth = PluginPanelWidth * scale;
                double pluginHeight = PluginPanelHeight * scale;
                width += (pluginWidth - width) * plugin;
                height += (pluginHeight - height) * plugin;
            }

            CapsuleHost.Width = width;
            CapsuleHost.Height = height;

            ContentHost.Width = width / scale;
            ContentHost.Height = height / scale;

            // 小尺寸时按高度一半裁成标准胶囊；展开成播放面板后收敛到配置圆角，
            // 避免 224 高的面板变成两端半圆的"巨型药丸"，更接近 macOS 面板。
            double pillRadius = Math.Min(width, height) * 0.5;
            double radius = Math.Min(Config.CornerRadius * scale, pillRadius);
            _capsuleClip.Rect = new Rect(0, 0, width, height);
            _capsuleClip.RadiusX = radius;
            _capsuleClip.RadiusY = radius;

            // 形变录制：把这一帧的位置 / 尺寸 / 圆角直接记下来（位置按胶囊水平居中换算）；
            // 融球可见时一并记录小球几何，导出 Lottie 会多一个副图层。
            if (_motion.IsRecording)
            {
                bool hasBlob = BlobBall.Radius > 0.5;
                _motion.Capture(
                    Math.Max(0, (ActualWidth - width) * 0.5),
                    0,
                    width,
                    height,
                    radius,
                    hasBlob,
                    BlobBall.Center.X,
                    BlobBall.Center.Y,
                    BlobBall.Radius);
            }

            // 纯黑 / 磨砂用真正的圆角 Border 绘制底色，描边会沿弧线走，
            // 比"矩形填充 + 父级裁剪"边缘更干净、更接近灵动岛的胶囊感。
            ThemeBackdrop.CornerRadius = new CornerRadius(radius);

            // 高光：沿胶囊轮廓画柔和弧线，而不是整圈白描边。
            // 收缩 0.5px 让描边完整落在裁剪区内，避免被裁掉一半。
            var highlightRect = new Rect(0.5, 0.5,
                Math.Max(0, width - 1), Math.Max(0, height - 1));
            _highlightGeometry.Rect = highlightRect;
            _highlightGeometry.RadiusX = Math.Max(0, radius - 0.5);
            _highlightGeometry.RadiusY = Math.Max(0, radius - 0.5);
            _topArcGeometry.Rect = highlightRect;
            _topArcGeometry.RadiusX = Math.Max(0, radius - 0.5);
            _topArcGeometry.RadiusY = Math.Max(0, radius - 0.5);

            // 未展开时更克制，展开后略微增强；
            // 媒体展开面板的下半区要完全透明，这两层覆盖（顶部柔光 / 底部暗角 / 轮廓弧线）
            // 也必须一起淡出，否则透明区会残留一层灰雾和一圈亮边。
            // Siri 透镜接管时还要整块淡出，否则胶囊本体会露出一个方形底框。
            double shellFade = (1.0 - Math.Clamp(mediaDetail, 0, 1)) * (1 - siriAlpha);
            SetLayerOpacity(CapsuleSheen, (0.45 + 0.55 * d01) * shellFade);
            SetLayerOpacity(CapsuleHighlight, (0.5 + 0.5 * d01) * shellFade);
            ThemeBackdrop.Opacity = 1 - siriAlpha;
            if (_glass != null)
            {
                _glass.Opacity = 1 - siriAlpha;
            }

            // 四层交叉淡入：待机 ⇄ 待机展开 ⇄ 媒体紧凑 ⇄ 媒体展开
            double idleAlpha = Math.Clamp(1 - pc * 1.9, 0, 1) * Math.Clamp(1 - d * 1.8, 0, 1);
            double idleDetailAlpha = Math.Clamp(1 - pc * 1.9, 0, 1) * Math.Clamp((d - 0.15) / 0.85, 0, 1);
            double compactAlpha = Math.Clamp(pc * 2.2, 0, 1) * Math.Clamp(1 - mediaDetail * 1.8, 0, 1);
            double detailAlpha = Math.Clamp((mediaDetail - 0.18) / 0.82, 0, 1);

            // 消息层接管时，原有内容整体淡出，避免文字叠在一起
            double notificationAlpha = Math.Clamp(n * 1.35, 0, 1);
            double baseAlpha = 1 - notificationAlpha;

            // 欢迎动画期间：胶囊内只显示 hello，时间/歌词/播放控件等全部隐藏
            if (_introActive)
            {
                baseAlpha = 0;
            }

            // Siri 透镜展开时：胶囊原有内容全部让位给透镜
            if (siriAlpha > 0.001)
            {
                baseAlpha *= 1 - siriAlpha;
            }

            // 插件面板接管：原有内容淡出；消息 / Siri 优先级更高
            double pluginAlpha = Math.Clamp(plugin * 1.25, 0, 1) * (1 - siriAlpha) * (1 - notificationAlpha);
            if (pluginAlpha > 0.001)
            {
                baseAlpha *= 1 - pluginAlpha;
            }

            idleAlpha *= baseAlpha;
            idleDetailAlpha *= baseAlpha;
            compactAlpha *= baseAlpha;
            detailAlpha *= baseAlpha;

            SetLayerOpacity(NotificationLayer, notificationAlpha * (1 - siriAlpha));
            // 消息展示期间接收点击：点一下即收起（不再"点了没反应"）
            NotificationLayer.IsHitTestVisible = notificationAlpha > 0.5 && siriAlpha < 0.5;

            // 插件面板：随展开度淡入，命中测试只在中段以后打开
            PluginLayer.Opacity = pluginAlpha;
            PluginLayer.Visibility = pluginAlpha > 0.001 ? Visibility.Visible : Visibility.Collapsed;
            PluginLayer.IsHitTestVisible = pluginAlpha > 0.6;

            // Siri 透镜：随展开度淡入并从中心"长出来"
            SiriLensHost.Opacity = siriAlpha;
            SiriLensHost.Visibility = siriAlpha > 0.001 ? Visibility.Visible : Visibility.Collapsed;
            SiriLensHost.IsHitTestVisible = siriAlpha > 0.6;
            double lensScale = 0.62 + 0.38 * Math.Clamp(siri * 1.15, 0, 1);
            SiriLensScale.ScaleX = lensScale;
            SiriLensScale.ScaleY = lensScale;

            SetLayerOpacity(IdleView, idleAlpha);
            IdleView.IsHitTestVisible = idleAlpha > 0.5;
            IdleScale.ScaleX = 1 + 0.08 * pc;
            IdleScale.ScaleY = 1 + 0.08 * pc;

            SetLayerOpacity(IdleDetailLayer, idleDetailAlpha);
            IdleDetailLayer.IsHitTestVisible = idleDetailAlpha > 0.5;

            SetLayerOpacity(CompactLayer, compactAlpha);
            CompactLayer.IsHitTestVisible = compactAlpha > 0.5;

            SetLayerOpacity(DetailLayer, detailAlpha);
            DetailLayer.IsHitTestVisible = detailAlpha > 0.5;

            // 播放控件只在媒体紧凑态出现：待机时淡出且不参与命中测试，
            // 这样它不会和时间/CPU/RAM 文字叠在一起，也不会吃掉点击。
            // 展开成完整播放面板后同样必须淡出，否则紧凑态的⏮▶⏭会压在音量滑杆上。
            double controlsAlpha = Math.Clamp(pc * 1.8 - 0.25, 0, 1)
                * Math.Clamp(1 - mediaDetail * 1.6, 0, 1)
                * baseAlpha;
            SetLayerOpacity(PlaybackControls, controlsAlpha);
            PlaybackControls.IsHitTestVisible = controlsAlpha > 0.5;

            ApplyGlassShape(width, height);

            // 插件卡片左右滑动的位移 / 透明随滑动弹簧逐帧刷新
            ApplyPluginSlideVisual();
        }

        /// <summary>
        /// 透明层的"淡出即折叠"：透明度归零时整层退出布局与绘制。
        /// 形变期间 ContentHost 的宽高每帧都在变，若六层内容一直保持可见，
        /// 光是不可见文字与封面的重新测量 / 排版就会吃掉大半个帧预算 —— 展开看起来就一顿一顿。
        /// </summary>
        private static void SetLayerOpacity(FrameworkElement layer, double opacity)
        {
            layer.Opacity = opacity;
            layer.Visibility = opacity > 0.002 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 把圆角、折射带、染色推给渲染模块。
        /// 每帧都推：着色器背景是 1:1 未模糊的桌面像素，形状落后于胶囊就会显现阶梯式跳动。
        /// 2.5 DIP 的变化阈值只用来挡掉静止或极慢移动时的无意义重绘。
        /// </summary>
        private void ApplyGlassShape(double width, double height)
        {
            // 纯黑 / 磨砂主题没有玻璃层，形状只由 _capsuleClip 负责
            if (_glass == null)
            {
                return;
            }

            // 三种主题共用同一份视频六层材质：折射、色散、着色、边缘光全部由材质着色器负责，
            // 这里只跟随胶囊形状推圆角（边宽固定 44px、偏移 1.1 倍等参数由材质默认值给出）。
            bool force = _glassDirty;

            double shortSide = Math.Min(width, height);
            // 圆角优先取胶囊上的 GlassHost 附加属性（就地覆盖），未设置时回落配置值。
            double radius = GlassHost.ResolveCornerRadius(CapsuleHost)
                ?? Config.CornerRadius * Config.GlobalScale;
            radius = Math.Min(radius, shortSide * 0.5);

            if (!force
                && Math.Abs(width - _lastGlassWidth) < 2.5
                && Math.Abs(height - _lastGlassHeight) < 2.5
                && Math.Abs(radius - _lastGlassRadius) < 0.1
                && _lastGlassWidth > 0)
            {
                return;
            }

            _glassDirty = false;
            _lastGlassWidth = width;
            _lastGlassHeight = height;
            _lastGlassRadius = radius;

            _glass.Update(effect =>
            {
                effect.CornerRadius = radius;
            });
        }

        /// <summary>
        /// 启动一次形变动画。加固点（修复"跳变/无动画"）：
        /// 每次启动都重新同步帧时钟，避免陈旧时间戳造成首帧大步长；
        /// 目标未变且已到位时直接落位；动画时长为 0 时立即落位不走弹簧。
        /// </summary>
        private void AnimateMorphTo(double target)
        {
            _morphSpring.SetTarget(Math.Clamp(target, 0, 1));

            if (EffectiveAnimationMs <= 0
                || Math.Abs(_morphSpring.Value - _morphSpring.Target) < 0.0005)
            {
                _morphSpring.SnapTo(_morphSpring.Target);
                _detailSpring.SnapTo(_detail ? 1 : 0);
                StopSpring();
                ApplyMorph(_morphSpring.Value);
                return;
            }

            EnsureSpring();
        }

        /// <summary>切换详情展开/收起（左键点击胶囊触发）。</summary>
        private void SetDetail(bool detail)
        {
            if (_detail == detail)
            {
                return;
            }

            _detail = detail;
            ApplyReactiveWaveform();

            if (detail)
            {
                // 打开面板时立即同步一次进度、音量与播放模式
                SyncPlaybackGlyph();
                SyncVolumeFromSystem();
                RefreshDetailProgress();
            }

            if (EffectiveAnimationMs <= 0)
            {
                _detailSpring.SnapTo(detail ? 1 : 0);
                ApplyMorph(_morphSpring.Value);
                return;
            }

            EnsureSpring();
        }

        private void EnsureSpring()
        {
            _lastFrameTicks = Stopwatch.GetTimestamp();
            _springStartTicks = _lastFrameTicks;

            if (!_springRunning)
            {
                _springRunning = true;

                // CompositionTarget.Rendering 与显示器刷新同步：120Hz 屏即 120fps。
                // 设置里的 AnimationFps 作为上限（30 / 60 / 120），逐帧按累积时间跳帧。
                CompositionTarget.Rendering += OnRenderingFrame;

                // 形变期间玻璃采样必须跟上传帧率：玻璃里的背景是 1:1 未模糊的真实桌面像素，
                // 采样率低于帧率时形状每帧在动、背景却每隔几帧跳一次，肉眼就是"背景在抖/玻璃发卡"。
                // 固定 24fps 只适合静止或慢速移动，形变期间提升到显示刷新率（最高 60）。
                _glass?.SetFrameRate(Math.Clamp(Config.AnimationFps, 30, 60));

                // 形变期间玻璃改走低分辨率缓存：WPF 分层窗口是软件光栅化，
                // 逐帧按全分辨率跑像素着色器是卡顿主因，缓存后逐帧着色面积降到约三分之一。
                _glass?.SetFastMode(true);

                // 形变期间关掉高光弧线的模糊：分层窗口是软件光栅化，
                // 两条弧线的几何每帧都在变，逐帧对整块胶囊区域做高斯模糊是展开动画里最贵的一笔固定开销。
                // 运动中单帧的模糊肉眼几乎看不出差别，落位后再恢复。
                SetHighlightBlur(false);

                // Rendering 只在有画面需要合成时触发；主动失效一次，保证动画第一帧必定到来
                InvalidateVisual();
            }
        }

        /// <summary>切换胶囊轮廓高光的两条弧线是否启用高斯模糊（仅静止态需要）。</summary>
        private void SetHighlightBlur(bool enabled)
        {
            TopArcPath.Effect = enabled
                ? new BlurEffect { Radius = 3.2, KernelType = KernelType.Gaussian }
                : null;
            HighlightPath.Effect = enabled
                ? new BlurEffect { Radius = 0.9, KernelType = KernelType.Gaussian }
                : null;
        }

        private void StopSpring()
        {
            if (!_springRunning)
            {
                return;
            }

            _springRunning = false;
            CompositionTarget.Rendering -= OnRenderingFrame;
            _glass?.SetFrameRate(8);

            // 动画结束后恢复全分辨率玻璃，静止画面重新变得锐利
            _glass?.SetFastMode(false);

            // 静止态恢复轮廓高光的柔化
            SetHighlightBlur(true);

            // 让动画结束后的下一次 ApplyMorph 一定把最终形状推给玻璃层
            _lastGlassWidth = -1;
            _lastGlassHeight = -1;
        }

        private void OnRenderingFrame(object? sender, EventArgs e)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - _lastFrameTicks) / (double)Stopwatch.Frequency;

            // 帧率上限：配置值再叠加档位上限（省电档最高 30fps）
            int cap = Math.Clamp(Math.Min(Config.AnimationFps, _tuning.MaxFps), 15, 144);
            if (dt < 1.0 / cap - 0.0005)
            {
                return;
            }

            _lastFrameTicks = now;

            // 帧步长钳制：休眠恢复/帧率抖动不会产生位置突跳
            dt = Math.Clamp(dt, 0, MaxFrameDelta);
            if (dt <= 0)
            {
                return;
            }

            // 自动档依据真实帧耗时逐级降级 / 回弹
            _quality.ReportFrame(dt, 1.0 / cap);

            // 响应时长由配置动画时长决定；阻尼比按通道区分，保证层级手感一致
            double response = Math.Max(MinResponse, EffectiveAnimationMs / 1000.0 * 0.5);
            _morphSpring.Configure(response, SpringZeta);
            _detailSpring.Configure(response, DetailZeta);
            _messageSpring.Configure(response, MessageZeta);
            _introSpring.Configure(response, SpringZeta);
            _siriSpring.Configure(response, SiriZeta);
            _pluginSpring.Configure(response, 0.94);

            _detailSpring.SetTarget(_detail ? 1 : 0);
            _messageSpring.SetTarget(_messageTargetOn ? 1 : 0);
            _introSpring.SetTarget(_introSizeTarget ? 1 : 0);
            _siriSpring.SetTarget(_siriTarget ? 1 : 0);
            _pluginSpring.SetTarget(_pluginTarget ? 1 : 0);

            // 卡片左右滑动：固定较短响应，滚动切换干脆利落
            _pluginSlideSpring.Configure(0.22, 0.86);
            _pluginSlideSpring.SetTarget(_pluginSlideActive ? 1 : 0);

            // 每条通道内部按档位子步（8ms / 16ms）积分，省电档则走指数缓动：
            // 帧长可能达到 50ms（玻璃抓屏较重），单步欧拉在 ω·dt 接近 2 时会振荡甚至发散，
            // 表现为抖动且永不收敛。
            bool settled = _morphSpring.Advance(dt);
            settled &= _detailSpring.Advance(dt);
            settled &= _messageSpring.Advance(dt);
            settled &= _introSpring.Advance(dt);
            settled &= _siriSpring.Advance(dt);
            settled &= _pluginSpring.Advance(dt);
            bool slideSettled = _pluginSlideSpring.Advance(dt);

            if (slideSettled && _pluginSlideActive)
            {
                CommitPluginSlide();
            }

            // 超时兜底：极端负载下也不允许动画无限挂起，否则 Rendering 会持续占满 UI 线程
            bool timedOut = Stopwatch.GetElapsedTime(_springStartTicks) > TimeSpan.FromSeconds(2);

            if (settled || timedOut)
            {
                _morphSpring.SnapTo(_morphSpring.Target);
                _detailSpring.SnapTo(_detailSpring.Target);
                _messageSpring.SnapTo(_messageSpring.Target);
                _introSpring.SnapTo(_introSpring.Target);
                _siriSpring.SnapTo(_siriSpring.Target);
                _pluginSpring.SnapTo(_pluginSpring.Target);
                CommitPluginSlide();
                StopSpring();
                ApplyMorph(_morphSpring.Value);

                // 只有确实处于消息展示状态时才做收尾；否则每次点击展开动画结算
                // 都会被误判成"消息收起"，把 _detail 重置、胶囊瞬间缩回去。
                if (!_messageTargetOn && _messageShowing)
                {
                    FinishMessageCollapse();
                }

                return;
            }

            ApplyMorph(_morphSpring.Value);
        }

        /// <summary>空闲/媒体形态切换（由媒体会话状态自动驱动）；离开媒体态时收起详情。</summary>
        private void SetMediaMode(bool media)
        {
            if (_mediaMode == media)
            {
                return;
            }

            _mediaMode = media;

            // 进入媒体态时收起插件面板（媒体详情优先）
            if (media)
            {
                SetPluginPanel(false);
            }

            // 不在这里重置 _detail：用户点击展开后必须保持展开，
            // 只有用户再次点击、或消息展示结束时才收起。
            AnimateMorphTo(media ? 1 : 0);
            UpdateTexts();
        }

        private SettingsWindow? _settingsWindow;

        /// <summary>右键菜单打开时把当前偏移量显示在标题上，便于边听边调。</summary>
        private void OnIslandMenuOpened(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu menu || menu.Items.Count < 3)
            {
                return;
            }

            string suffix = string.Format("（当前 {0:+0;-0;0}ms）", Config.LyricOffsetMs);
            if (menu.Items[0] is MenuItem earlier)
            {
                earlier.Header = "歌词提前 200ms" + suffix;
            }

            if (menu.Items[1] is MenuItem later)
            {
                later.Header = "歌词延后 200ms" + suffix;
            }
        }

        private void OnLyricEarlier(object sender, RoutedEventArgs e) => NudgeLyricOffset(200);

        private void OnLyricLater(object sender, RoutedEventArgs e) => NudgeLyricOffset(-200);

        private void OnLyricOffsetReset(object sender, RoutedEventArgs e) => NudgeLyricOffset(-Config.LyricOffsetMs);

        /// <summary>调整歌词整体偏移并立即重算当前行，无需重启。</summary>
        private void NudgeLyricOffset(int deltaMs)
        {
            Config.LyricOffsetMs = Config.LyricOffsetMs + deltaMs;
            _lyricIndex = -2;
            SyncLyricPosition();
        }

        private void OnOpenSettings(object sender, RoutedEventArgs e)
        {
            if (_settingsWindow != null)
            {
                _settingsWindow.Activate();
                return;
            }

            _settingsWindow = new SettingsWindow(
                _service, _lyrics, _media, _history, _siriConfig, _plugins, _pluginCatalog, _siri);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }

        private void OnExit(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        /// <summary>托盘入口：打开设置（复用右键菜单逻辑，已打开时前置）。</summary>
        internal void ShowSettingsFromTray() => OnOpenSettings(this, new RoutedEventArgs());

        /// <summary>托盘入口：退出程序。</summary>
        internal void ExitFromTray() => Application.Current.Shutdown();

        #endregion

        #region 工具面板（代码计时器 + 剪贴板历史）

        /// <summary>右键菜单：打开工具面板（定位在胶囊正下方）。</summary>
        private void OnOpenToolsPanel(object sender, RoutedEventArgs e)
        {
            ToolsPopup.IsOpen = true;
            ToolsPopup.Focus();
        }

        private void OnToolsPopupOpened(object? sender, EventArgs e)
        {
            _toolsOpen = true;
            RefreshToolsPanel();
        }

        private void OnToolsPopupClosed(object? sender, EventArgs e)
        {
            _toolsOpen = false;
        }

        /// <summary>按配置决定两个区块的可见性，并刷新内容。</summary>
        private void RefreshToolsPanel()
        {
            bool showTimer = Config.ShowCodeTimer;
            bool showClipboard = Config.ShowClipboardHistory;

            ToolsTimerSection.Visibility = showTimer ? Visibility.Visible : Visibility.Collapsed;
            ToolsClipboardSection.Visibility = showClipboard ? Visibility.Visible : Visibility.Collapsed;
            ToolsDivider.Visibility = showTimer && showClipboard ? Visibility.Visible : Visibility.Collapsed;
            ToolsDisabledHint.Visibility = showTimer || showClipboard ? Visibility.Collapsed : Visibility.Visible;

            if (showTimer)
            {
                RefreshCodeTimerText();
            }

            if (showClipboard)
            {
                RebuildClipboardList();
            }
        }

        private void RefreshCodeTimerText()
        {
            CodeTimerText.Text = _codeTimer.DisplayText;
            CodeTimerToggle.Content = _codeTimer.IsRunning ? "暂停" : "开始";
        }

        private void OnCodeTimerToggle(object sender, RoutedEventArgs e)
        {
            _codeTimer.Toggle();
            RefreshCodeTimerText();
        }

        private void OnCodeTimerReset(object sender, RoutedEventArgs e)
        {
            _codeTimer.Reset();
            RefreshCodeTimerText();
        }

        private void OnCodeTimerChanged(object? sender, EventArgs e) => RefreshCodeTimerText();

        /// <summary>按配置启停剪贴板监听（关闭后不创建 message-only 窗口，零开销）。</summary>
        private void ApplyClipboardWatcher()
        {
            bool wanted = Config.ShowClipboardHistory;

            if (wanted && _clipboardWatcher == null)
            {
                _clipboardWatcher = new ClipboardWatcher();
                _clipboardWatcher.TextCaptured += OnClipboardTextCaptured;
            }
            else if (!wanted && _clipboardWatcher != null)
            {
                _clipboardWatcher.TextCaptured -= OnClipboardTextCaptured;
                _clipboardWatcher.Dispose();
                _clipboardWatcher = null;
            }
        }

        private void OnClipboardTextCaptured(object? sender, string text) => _clipboard.Add(text);

        private void OnClipboardHistoryChanged(object? sender, EventArgs e)
        {
            if (_toolsOpen && Config.ShowClipboardHistory)
            {
                RebuildClipboardList();
            }
        }

        private void OnClearClipboardHistory(object sender, RoutedEventArgs e) => _clipboard.Clear();

        /// <summary>重建剪贴板列表：只显示最近 8 条，点击写回剪贴板。</summary>
        private void RebuildClipboardList()
        {
            ClipboardList.Children.Clear();

            IReadOnlyList<ClipboardEntry> items = _clipboard.Items;
            int count = Math.Min(items.Count, 8);

            ClipboardEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ClipboardScroll.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
            ClipboardClearButton.IsEnabled = count > 0;

            for (int i = 0; i < count; i++)
            {
                ClipboardList.Children.Add(BuildClipboardRow(items[i]));
            }
        }

        private Border BuildClipboardRow(ClipboardEntry entry)
        {
            var label = new TextBlock
            {
                Text = entry.Preview,
                FontSize = 12,
                Foreground = (Brush)FindResource("TextSecondary"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 268,
            };

            var row = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = label,
            };

            row.MouseEnter += (_, _) => row.Background = ToolsRowHoverBrush;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, _) => CopyClipboardEntry(entry.Text);
            return row;
        }

        /// <summary>把历史条目写回系统剪贴板，并把它移到列表最前。</summary>
        private void CopyClipboardEntry(string text)
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (Exception)
            {
                // 剪贴板被其它进程占用：静默失败，不改动列表
                return;
            }

            _clipboard.Add(text);
            ToolsPopup.IsOpen = false;
        }

        #endregion

        #region 媒体状态与歌词

        private void OnMediaStateChanged(object? sender, EventArgs e)
        {
            string fingerprint = _media.Title + "\u0001" + _media.Artist;
            if (fingerprint != _trackFingerprint)
            {
                _trackFingerprint = fingerprint;
                OnTrackChanged();
            }

            SyncPlaybackGlyph();
            CompactCoverImage.Source = _media.Artwork;
            DetailCoverImage.Source = _media.Artwork;
            Visibility fallbackVisibility = _media.Artwork == null ? Visibility.Visible : Visibility.Collapsed;
            CompactCoverFallback.Visibility = fallbackVisibility;
            DetailCoverFallback.Visibility = fallbackVisibility;

            TrackLabel.Text = _media.Title;
            ArtistLabel.Text = string.IsNullOrWhiteSpace(_media.Artist) ? "未知歌手" : _media.Artist;

            double durationSeconds = Math.Max(0, _media.Duration.TotalSeconds);
            _updatingSeek = true;
            try
            {
                SeekSlider.Maximum = Math.Max(1, durationSeconds);
                SeekSlider.IsEnabled = durationSeconds > 0;
                if (durationSeconds <= 0)
                {
                    SeekSlider.Value = 0;
                }
            }
            finally
            {
                _updatingSeek = false;
            }

            bool media = _media.HasSession && !string.IsNullOrWhiteSpace(_media.Title);

            // 心跳定时器按需启停：无媒体时完全不跑，有会话时恢复
            if (!media)
            {
                _lyricTimer.Stop();
            }
            else if (!_lyricTimer.IsEnabled && !_hiddenByFullscreen)
            {
                _lyricTimer.Start();
            }

            SetMediaMode(media);
        }

        /// <summary>把播放/暂停图标同步为当前状态；点击后的短暂窗口内不覆盖乐观值。</summary>
        private void SyncPlaybackGlyph()
        {
            if (DateTime.UtcNow >= _playGlyphLockUntil)
            {
                SetCompactPlayGlyph(_media.IsPlaying);
                SetDetailPlayGlyph(_media.IsPlaying);
            }

            SyncModeGlyphs();
        }

        /// <summary>紧凑态的播放/暂停：切换矢量图层，避免文字字形在不同 DPI 下被裁切。</summary>
        private void SetCompactPlayGlyph(bool playing)
        {
            CompactPlayGlyph.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
            CompactPauseGlyph.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>展开面板的播放/暂停：切换两个矢量图层的可见性（实心三角 / 双竖条）。</summary>
        private void SetDetailPlayGlyph(bool playing)
        {
            DetailPlayGlyph.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
            DetailPauseGlyph.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>随机 / 循环按钮的高亮状态（Apple Music 用粉色强调）。</summary>
        private void SyncModeGlyphs()
        {
            ShuffleButton.Foreground = _media.IsShuffleActive ? AccentPink : DimWhite;

            bool repeatOn = _media.RepeatMode != MediaRepeatMode.None;
            RepeatButton.Foreground = repeatOn ? AccentPink : DimWhite;

            // 单曲循环在环内显示 1，对应 SF Symbols 的 repeat.1
            RepeatOneBadge.Visibility = _media.RepeatMode == MediaRepeatMode.One
                ? Visibility.Visible
                : Visibility.Collapsed;

            // 律动条只在播放时保持全亮
            DetailWaveform.Opacity = _media.IsPlaying ? 1 : 0.4;

            // 展开面板可见且正在播放时才真正去采系统输出，收起后立刻释放采集设备
            ApplyReactiveWaveform();
        }

        /// <summary>
        /// 按"配置开启 + 正在播放 + 展开面板可见"收敛律动条采样状态。
        /// 每 20ms 会被 SyncModeGlyphs 调一次，因此这里只做两次布尔比较，状态没变直接返回。
        /// </summary>
        private void ApplyReactiveWaveform()
        {
            bool want = Config.ReactiveWaveform && _media.IsPlaying && _detail;
            if (want == (_audioLevels != null))
            {
                return;
            }

            if (want)
            {
                StartReactiveWaveform();
            }
            else
            {
                StopReactiveWaveform();
            }
        }

        /// <summary>开始监听系统输出。采集失败（无声卡 / 设备被独占）时静默退回静态律动条。</summary>
        private void StartReactiveWaveform()
        {
            try
            {
                _audioLevels = new AudioLevelMonitor();
                _audioLevels.Start();
            }
            catch (Exception)
            {
                _audioLevels?.Dispose();
                _audioLevels = null;
                return;
            }

            if (_waveTimer == null)
            {
                // 50fps：竖条幅度变大后 30fps 会看出台阶，50fps 的鼓点更跟手
                _waveTimer = new DispatcherTimer(DispatcherPriority.Normal)
                {
                    Interval = TimeSpan.FromMilliseconds(20),
                };
                _waveTimer.Tick += (_, _) => Guarded(TickWaveform);
            }

            _waveTimer.Start();
        }

        /// <summary>停止监听、释放采集设备，竖条回到静态高度。</summary>
        private void StopReactiveWaveform()
        {
            _waveTimer?.Stop();
            _audioLevels?.Dispose();
            _audioLevels = null;
            ResetWaveformBars();
        }

        private const double WaveformCenterY = 9;
        private const double WaveformMinHeight = 3;
        private const double WaveformMaxHeight = 18;

        private void TickWaveform()
        {
            var monitor = _audioLevels;
            if (monitor == null)
            {
                return;
            }

            float[] levels = monitor.Levels;
            SetWaveBarHeight(WaveBar0, WaveformMinHeight + levels[0] * (WaveformMaxHeight - WaveformMinHeight));
            SetWaveBarHeight(WaveBar1, WaveformMinHeight + levels[1] * (WaveformMaxHeight - WaveformMinHeight));
            SetWaveBarHeight(WaveBar2, WaveformMinHeight + levels[2] * (WaveformMaxHeight - WaveformMinHeight));
            SetWaveBarHeight(WaveBar3, WaveformMinHeight + levels[3] * (WaveformMaxHeight - WaveformMinHeight));
        }

        /// <summary>改变竖条高度并保持以画布中线为轴上下对称伸缩。</summary>
        private static void SetWaveBarHeight(FrameworkElement bar, double height)
        {
            bar.Height = height;
            Canvas.SetTop(bar, WaveformCenterY - height / 2);
        }

        /// <summary>恢复 XAML 里的静态高度（暂停、收起面板、关闭开关时调用）。</summary>
        private void ResetWaveformBars()
        {
            SetWaveBarHeight(WaveBar0, 9);
            SetWaveBarHeight(WaveBar1, 17);
            SetWaveBarHeight(WaveBar2, 6);
            SetWaveBarHeight(WaveBar3, 13);
        }

        private void OnTrackChanged()
        {
            _currentLrc = null;
            _lyricIndex = -2;
            _seeking = false;
            _detailTick = 0;

            _updatingSeek = true;
            try
            {
                SeekSlider.Value = 0;
            }
            finally
            {
                _updatingSeek = false;
            }

            ElapsedText.Text = "0:00";
            RemainingText.Text = "–:–";

            if (string.IsNullOrWhiteSpace(_media.Title))
            {
                SetLyricImmediate(string.Empty);
                return;
            }

            if (!Config.LyricsEnabled)
            {
                SetLyricImmediate(string.Empty);
                return;
            }

            SetLyricImmediate("正在匹配歌词…");
            BeginLyricLookup(_media.Title, _media.Artist);
        }

        private void BeginLyricLookup(string title, string artist)
        {
            _lyricLookupCts?.Cancel();
            var cts = new CancellationTokenSource();
            _lyricLookupCts = cts;

            _ = LookupLyricsAsync(title, artist, cts.Token);
        }

        private async Task LookupLyricsAsync(string title, string artist, CancellationToken ct)
        {
            try
            {
                LrcDocument doc = await _lyrics.GetLyricsAsync(title, artist, _media.Duration, ct);

                // 双重校验：即使取消信号来得稍晚，曲目已经变了也不能把上一首的歌词套上来
                if (ct.IsCancellationRequested
                    || !string.Equals(_media.Title, title, StringComparison.Ordinal)
                    || !string.Equals(_media.Artist, artist, StringComparison.Ordinal))
                {
                    return;
                }

                _currentLrc = doc;
                _lyricIndex = -2;

                if (doc.IsEmpty)
                {
                    SetLyricImmediate("暂无歌词");
                }
                else
                {
                    SyncLyricPosition();
                }
            }
            catch (OperationCanceledException)
            {
                // 曲目已切换，本次结果作废。
            }
            catch (Exception)
            {
                if (!ct.IsCancellationRequested)
                {
                    SetLyricImmediate("歌词获取失败");
                }
            }
        }

        private void OnLyricsManualImported(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_mediaMode && !string.IsNullOrWhiteSpace(_media.Title))
                {
                    BeginLyricLookup(_media.Title, _media.Artist);
                }
            });
        }

        /// <summary>
        /// 按播放位置同步当前歌词行（20ms 采样、严格按时间戳切换，整体误差 &lt;100ms）。
        /// 位置发生跳变（切歌/拖动进度）时强制重算，避免沿用旧行号。
        /// </summary>
        private void SyncLyricPosition()
        {
            if (!_mediaMode || !Config.LyricsEnabled)
            {
                return;
            }

            LrcDocument? doc = _currentLrc;
            if (doc == null || doc.IsEmpty)
            {
                return;
            }

            TimeSpan position = _media.Position;
            TimeSpan lyricTime = position + TimeSpan.FromMilliseconds(Config.LyricOffsetMs);

            // 注意：TimeSpan.MinValue 取 Duration 会溢出，必须先排除首次采样
            if (_lastLyricPosition != TimeSpan.MinValue
                && (position - _lastLyricPosition).Duration() > TimeSpan.FromSeconds(1.5))
            {
                _lyricIndex = -2; // 位置跳变：强制重新定位
            }

            _lastLyricPosition = position;

            // 严格按时间戳切换（不再提前）：提前量会让短间隔的句子"抢跑"到下一句。
            // 用户可用 LyricOffsetMs 微调整首歌词的整体偏移（正值 = 歌词提前显示）。
            int index = doc.LineAt(lyricTime);

            // 逐字高亮：同一行内也要按时间推进，所以行没换时不能提前返回。
            if (index == _lyricIndex)
            {
                UpdateKaraokeHighlight(doc, lyricTime, index);
                return;
            }

            _lyricIndex = index;
            string text = index >= 0 ? doc.Lines[index].Text : string.Empty;

            // 连续多行文本相同（副歌重复）时不重播滚动动画，否则会看起来像卡住/抽搐
            if (!string.Equals(text, _currentLyricText, StringComparison.Ordinal))
            {
                _currentLyricText = text;
                SwapLyric(text);
            }

            UpdateKaraokeHighlight(doc, lyricTime, index);
        }

        /// <summary>
        /// 逐字（卡拉 OK）高亮：把当前行按播放进度切成「已唱 / 未唱」两段并着色。
        /// 没有逐字时间戳时退化为整行统一颜色（不做高亮）。
        /// </summary>
        private void UpdateKaraokeHighlight(LrcDocument doc, TimeSpan lyricTime, int lineIndex)
        {
            if (_karaoke.Count == 0 || lineIndex < 0)
            {
                return;
            }

            var line = doc.KaraokeAt(lyricTime, lineIndex);
            if (line == null || line.Words.Count == 0)
            {
                return;
            }

            // 文本与当前行不一致时说明刚切行，等 SwapLyric 之后再更新
            if (!string.Equals(line.Text, _currentLyricText, StringComparison.Ordinal))
            {
                return;
            }

            var (sung, unsung) = line.SplitAt(lyricTime);

            foreach (var pair in _karaoke)
            {
                // 只更新当前可见的那一层（A/B 双缓冲里隐藏的那个不用管）
                if (pair.Key.Opacity > 0.01)
                {
                    pair.Value.Update(sung, unsung);
                }
            }
        }

        /// <summary>歌词行交叉淡入切换：紧凑层与展开层同步切换（纯合成层动画，稳定 60fps）。</summary>
        private void SwapLyric(string text)
        {
            // _lyricShowingA 表示"当前可见的是 A"：A 可见时把新行写进 B
            bool toB = _lyricShowingA;
            _lyricShowingA = !toB;

            AnimateLyricRow(
                toB ? CompactLyricB : CompactLyricA,
                toB ? CompactLyricA : CompactLyricB,
                toB ? CompactLyricBTrans : CompactLyricATrans,
                toB ? CompactLyricATrans : CompactLyricBTrans,
                text);

            AnimateLyricRow(
                toB ? DetailLyricB : DetailLyricA,
                toB ? DetailLyricA : DetailLyricB,
                toB ? DetailLyricBTrans : DetailLyricATrans,
                toB ? DetailLyricATrans : DetailLyricBTrans,
                text);
        }

        private void AnimateLyricRow(
            TextBlock incoming, TextBlock outgoing,
            TranslateTransform inTrans, TranslateTransform outTrans, string text)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            // 系统关闭「显示动画」时不做歌词滚动，直接切换文本
            double durationMs = SystemParameters.ClientAreaAnimation ? 220 : 0;

            if (string.IsNullOrWhiteSpace(text))
            {
                outgoing.BeginAnimation(OpacityProperty, Fade(outgoing.Opacity, 0, durationMs, ease));
                outTrans.BeginAnimation(TranslateTransform.YProperty, Fade(outTrans.Y, -10, durationMs, ease));
                incoming.BeginAnimation(OpacityProperty, null);
                SetLyricText(incoming, string.Empty);
                incoming.Opacity = 0;
                return;
            }

            SetLyricText(incoming, text);
            inTrans.Y = 10;
            incoming.BeginAnimation(OpacityProperty, Fade(0, 1, durationMs, ease));
            inTrans.BeginAnimation(TranslateTransform.YProperty, Fade(10, 0, durationMs, ease));

            outgoing.BeginAnimation(OpacityProperty, Fade(outgoing.Opacity, 0, durationMs, ease));
            outTrans.BeginAnimation(TranslateTransform.YProperty, Fade(outTrans.Y, -10, durationMs, ease));
        }

        /// <summary>
        /// 写入歌词文本。
        /// 带逐字高亮的 TextBlock 不能直接设 Text（会把 Inline 结构冲掉），
        /// 统一走 KaraokeLyricText 写入。
        /// </summary>
        private void SetLyricText(TextBlock block, string text)
        {
            if (_karaoke.TryGetValue(block, out var karaoke))
            {
                karaoke.SetWholeText(text);
                return;
            }

            block.Text = text;
        }

        /// <summary>无动画直接设置当前可见歌词文本（清空/占位文案用）。</summary>
        private void SetLyricImmediate(string text)
        {
            _currentLyricText = text;

            SetLyricRowImmediate(CompactLyricA, CompactLyricB,
                CompactLyricATrans, CompactLyricBTrans, text);
            SetLyricRowImmediate(DetailLyricA, DetailLyricB,
                DetailLyricATrans, DetailLyricBTrans, text);
        }

        private void SetLyricRowImmediate(
            TextBlock a, TextBlock b, TranslateTransform tA, TranslateTransform tB, string text)
        {
            TextBlock active = _lyricShowingA ? a : b;
            TextBlock idle = _lyricShowingA ? b : a;

            active.BeginAnimation(OpacityProperty, null);
            idle.BeginAnimation(OpacityProperty, null);

            SetLyricText(active, text);
            active.Opacity = string.IsNullOrEmpty(text) ? 0 : 1;
            SetLyricText(idle, string.Empty);
            idle.Opacity = 0;
            (active == a ? tA : tB).Y = 0;
            (idle == a ? tA : tB).Y = 0;
        }

        private static DoubleAnimation Fade(double from, double to, double durationMs, IEasingFunction ease)
        {
            return new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd,
            };
        }

        #endregion

        #region SMTC 播放控制

        /// <summary>播放/暂停：先乐观切换图标，SMTC 回报后用真实状态校正。</summary>
        private async void OnTogglePlay(object sender, RoutedEventArgs e)
        {
            bool willPlay = !_media.IsPlaying;
            SetCompactPlayGlyph(willPlay);
            SetDetailPlayGlyph(willPlay);
            _playGlyphLockUntil = DateTime.UtcNow.AddSeconds(1.5);

            await _media.TogglePlayPauseAsync();

            // 命令返回后立刻按最新状态收敛一次；仍与预期不符则等心跳兜底
            SetCompactPlayGlyph(_media.IsPlaying);
            SetDetailPlayGlyph(_media.IsPlaying);
            _playGlyphLockUntil = DateTime.UtcNow.AddMilliseconds(400);
        }

        private void OnSkipPrevious(object sender, RoutedEventArgs e) => _ = _media.SkipPreviousAsync();

        private void OnSkipNext(object sender, RoutedEventArgs e) => _ = _media.SkipNextAsync();

        private async void OnToggleShuffle(object sender, RoutedEventArgs e)
        {
            await _media.ToggleShuffleAsync();
            SyncModeGlyphs();
        }

        private async void OnCycleRepeat(object sender, RoutedEventArgs e)
        {
            await _media.CycleRepeatAsync();
            SyncModeGlyphs();
        }

        #endregion

        #region 展开播放面板的进度与音量

        /// <summary>进度条数值变化：拖拽中只更新时间文字，用户松手或键盘操作时才跳转。</summary>
        private void OnSeekValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingSeek)
            {
                return;
            }

            UpdateSeekLabels(TimeSpan.FromSeconds(Math.Max(0, e.NewValue)));
            if (!_seeking)
            {
                CommitSeek();
            }
        }

        private void CommitSeek()
        {
            if (_media.Duration <= TimeSpan.Zero)
            {
                return;
            }

            TimeSpan target = TimeSpan.FromSeconds(
                Math.Clamp(SeekSlider.Value, 0, SeekSlider.Maximum));
            _ = _media.SeekAsync(target);
        }

        /// <summary>
        /// 键盘无障碍操作：面板展开后
        /// 空格 = 播放/暂停，←/→ = 快退/快进 5 秒，↑/↓ = 音量 ±5%，Esc = 收起。
        /// </summary>
        private void OnIslandKeyDown(object sender, KeyEventArgs e)
        {
            // 插件面板展开时：Esc 收起，←/→ 切换插件
            if (_pluginTarget)
            {
                if (e.Key == Key.Escape)
                {
                    SetPluginPanel(false);
                    e.Handled = true;
                    return;
                }

                if (e.Key == Key.Left || e.Key == Key.Right)
                {
                    SwitchPlugin(e.Key == Key.Right ? 1 : -1);
                    e.Handled = true;
                    return;
                }
            }

            // Siri 透镜展开时优先响应 Esc / 空格（停止生成）
            if (_siriTarget)
            {
                if (e.Key == Key.Escape)
                {
                    CollapseSiri();
                    e.Handled = true;
                    return;
                }

                if (e.Key == Key.Space && _siri?.Snapshot.IsBusy == true)
                {
                    _siri.StopGeneration();
                    e.Handled = true;
                    return;
                }
            }

            if (!_detail || _messageShowing || !_mediaMode)
            {
                return;
            }

            switch (e.Key)
            {
                case Key.Space:
                    OnTogglePlay(this, new RoutedEventArgs());
                    break;
                case Key.Left:
                    NudgeSeek(-5);
                    break;
                case Key.Right:
                    NudgeSeek(5);
                    break;
                case Key.Up:
                    NudgeVolume(5);
                    break;
                case Key.Down:
                    NudgeVolume(-5);
                    break;
                case Key.Escape:
                    SetDetail(false);
                    break;
                default:
                    return;
            }

            e.Handled = true;
        }

        /// <summary>键盘快进/快退：立即更新滑块与时间文字，再向播放器提交跳转。</summary>
        private void NudgeSeek(double seconds)
        {
            if (_media.Duration <= TimeSpan.Zero)
            {
                return;
            }

            double target = Math.Clamp(
                _media.Position.TotalSeconds + seconds,
                0,
                _media.Duration.TotalSeconds);

            _updatingSeek = true;
            try
            {
                SeekSlider.Value = target;
            }
            finally
            {
                _updatingSeek = false;
            }

            UpdateSeekLabels(TimeSpan.FromSeconds(target));
            _ = _media.SeekAsync(TimeSpan.FromSeconds(target));
        }

        /// <summary>键盘音量增减：写入同一个滑杆，复用系统的音量同步逻辑。</summary>
        private void NudgeVolume(double delta)
        {
            VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0, 100);
        }

        /// <summary>音量滑杆写入系统主音量（0..100 → 0..1）。</summary>
        private void OnVolumeValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingVolume)
            {
                return;
            }

            SystemVolumeService.SetVolume(e.NewValue / 100.0);
            SetVolumeGlyph(e.NewValue <= 0.5);
        }

        /// <summary>从系统读取一次当前音量（展开面板时同步）。</summary>
        private void SyncVolumeFromSystem()
        {
            if (_volumeDragging)
            {
                return;
            }

            _updatingVolume = true;
            try
            {
                double volume = SystemVolumeService.GetVolume() * 100;
                VolumeSlider.IsEnabled = SystemVolumeService.IsAvailable;
                VolumeSlider.Opacity = SystemVolumeService.IsAvailable ? 1 : 0.4;
                VolumeSlider.Value = volume;
                SetVolumeGlyph(volume <= 0.5);
            }
            finally
            {
                _updatingVolume = false;
            }
        }

        /// <summary>静音 / 正常音量：切换喇叭矢量图（对应 SF Symbols 的 speaker.slash / speaker.wave.2）。</summary>
        private void SetVolumeGlyph(bool muted)
        {
            VolumeSpeaker.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
            VolumeMuted.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>展开面板打开期间按 100ms 节流刷新进度与时间文字。</summary>
        private void UpdateDetailProgress()
        {
            if (!_mediaMode || !_detail || _messageShowing)
            {
                return;
            }

            if ((_detailTick++ % 5) != 0)
            {
                return;
            }

            RefreshDetailProgress();
        }

        private void RefreshDetailProgress()
        {
            TimeSpan position = _media.Position;
            double duration = Math.Max(0, _media.Duration.TotalSeconds);
            bool seekable = duration > 0;

            _updatingSeek = true;
            try
            {
                SeekSlider.Maximum = Math.Max(1, duration);
                // 时长未知（直播 / 播放器不回报时长）时进度条不可拖、压暗，避免出现"拖到 100% 却没反应"
                SeekSlider.IsEnabled = seekable;

                if (!_seeking)
                {
                    SeekSlider.Value = seekable
                        ? Math.Clamp(position.TotalSeconds, 0, SeekSlider.Maximum)
                        : 0;
                    UpdateSeekLabels(position, _media.Duration);
                }
            }
            finally
            {
                _updatingSeek = false;
            }

            // 音量每秒同步一次，避免与用户拖拽打架
            if ((_volumeTick++ % 10) == 0)
            {
                SyncVolumeFromSystem();
            }
        }

        private void UpdateSeekLabels(TimeSpan position, TimeSpan? durationOverride = null)
        {
            TimeSpan duration = durationOverride ?? _media.Duration;
            if (duration <= TimeSpan.Zero)
            {
                // 没有总时长：只显示已播放时间，右侧用占位符而不是"−0:00"
                ElapsedText.Text = FormatClock(position);
                RemainingText.Text = "–:–";
                return;
            }

            TimeSpan remaining = duration > position ? duration - position : TimeSpan.Zero;
            ElapsedText.Text = FormatClock(position);
            RemainingText.Text = "-" + FormatClock(remaining);
        }

        private static string FormatClock(TimeSpan time)
        {
            if (time < TimeSpan.Zero)
            {
                time = TimeSpan.Zero;
            }

            return time.TotalHours >= 1
                ? time.ToString(@"h\:mm\:ss")
                : time.ToString(@"m\:ss");
        }

        #endregion

        #region 停靠定位与拖动

        /// <summary>
        /// 停靠：水平居中于工作区，垂直贴屏幕物理顶（参考图贴顶），再叠加配置偏移。
        ///
        /// 多屏 / 混合缩放：不用 <c>SystemParameters.WorkArea</c>（它只返回主屏），
        /// 改为按配置指定（或自动推断）的那一块显示器来算位置，
        /// 并用那块屏自己的 DPI 做换算，避免在 150% + 100% 混合缩放下算错坐标。
        /// </summary>
        private void Reposition()
        {
            Rect work = TargetWorkArea().WorkArea;
            double centeredLeft = work.Left + (work.Width - Width) * 0.5;
            double left = Math.Round(centeredLeft + Config.ScreenOffsetX);

            // 安全边距：左右各留 16 DIP，避免拖到屏幕边缘贴框
            double minLeft = work.Left + 16;
            double maxLeft = work.Right - Width - 16;
            Left = maxLeft >= minLeft ? Math.Clamp(left, minLeft, maxLeft) : left;

            // 贴屏幕物理顶（y=0，压住顶部任务栏，与参考图一致）；不用 work.Top，避免被推下去
            Top = Math.Round(Config.ScreenOffsetY);
        }

        /// <summary>
        /// 岛应该停在哪块屏上。
        /// 配置了 MonitorIndex 就用那一块；没配置就跟随岛当前所在的显示器
        /// （这样在多屏之间拖动时，水平居中会按新屏的工作区重算）。
        /// </summary>
        private MonitorInfo TargetWorkArea()
        {
            var monitors = MonitorService.GetMonitors();
            if (monitors.Count == 0)
            {
                return new MonitorInfo
                {
                    IsPrimary = true,
                    WorkArea = SystemParameters.WorkArea,
                    DpiScale = 1.0,
                };
            }

            // 指定了屏：按序号取；序号越界（拔掉了显示器）时退回主屏
            if (Config.MonitorIndex >= 0)
            {
                if (Config.MonitorIndex < monitors.Count)
                {
                    return monitors[Config.MonitorIndex];
                }

                foreach (var monitor in monitors)
                {
                    if (monitor.IsPrimary)
                    {
                        return monitor;
                    }
                }

                return monitors[0];
            }

            // 自动：跟随岛当前所在位置
            var current = MonitorService.GetMonitorAt(new Point(Left + Width * 0.5, Top + Height * 0.5));
            return current;
        }

        private void PersistScreenOffset()
        {
            Rect work = TargetWorkArea().WorkArea;
            double centeredLeft = work.Left + (work.Width - Width) * 0.5;

            Config.ScreenOffsetX = Math.Round(Left - centeredLeft);
            Config.ScreenOffsetY = Math.Round(Top);
        }

        /// <summary>悬停 260ms 自动展开详情（可在设置里关闭）。</summary>
        private void OnIslandMouseEnter(object sender, MouseEventArgs e)
        {
            _hoverCollapseTimer?.Stop();

            if (!Config.HoverExpand || _detail || _dragging || _messageShowing || _siriTarget || !IsVisible)
            {
                return;
            }

            _hoverExpandTimer ??= CreateHoverTimer(() =>
            {
                if (!_detail && Config.HoverExpand && CapsuleHost.IsMouseOver)
                {
                    SetDetail(true);
                }
            }, 260);

            _hoverExpandTimer.Stop();
            _hoverExpandTimer.Start();
        }

        /// <summary>指针离开后 650ms 自动收起；拖拽 / 右键菜单打开时保持展开。</summary>
        private void OnIslandMouseLeave(object sender, MouseEventArgs e)
        {
            _hoverExpandTimer?.Stop();

            if (!_detail || _dragging || _messageShowing || _siriTarget)
            {
                return;
            }

            _hoverCollapseTimer ??= CreateHoverTimer(() =>
            {
                if (_detail && !CapsuleHost.IsMouseOver && !_dragging
                    && CapsuleHost.ContextMenu?.IsOpen != true)
                {
                    SetDetail(false);
                }
            }, 650);

            _hoverCollapseTimer.Stop();
            _hoverCollapseTimer.Start();
        }

        private static DispatcherTimer CreateHoverTimer(Action action, int delayMs)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(delayMs),
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Guarded(action);
            };
            return timer;
        }

        private void OnIslandMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (IsInteractive(e.OriginalSource as DependencyObject))
            {
                return;
            }

            _pressPoint = e.GetPosition(this);
            _pressActive = true;
            _dragging = false;
        }

        private void OnIslandMouseMove(object sender, MouseEventArgs e)
        {
            if (!_pressActive || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            Point current = e.GetPosition(this);
            // 阈值放宽：手部轻微抖动不应触发拖动，否则点击会把岛拖偏并写回偏移
            bool moved = Math.Abs(current.X - _pressPoint.X) > 20 || Math.Abs(current.Y - _pressPoint.Y) > 20;
            if (!moved)
            {
                return;
            }

            _dragging = true;
            _pressActive = false;

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标在拖动开始前已释放：忽略即可。
            }

            PersistScreenOffset();
            _dragging = false;
        }

        private void OnIslandMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            // 交互通知的输入栏 / 发送键不参与「点一下收起消息」，否则点输入框就会取消提问
            if (_replyActive && IsInsideReplyBar(e.OriginalSource as DependencyObject))
            {
                _pressActive = false;
                _dragging = false;
                return;
            }

            bool isClick = _pressActive && !_dragging;
            _pressActive = false;
            _dragging = false;

            if (isClick)
            {
                if (_messageShowing)
                {
                    // 点击正在展示的消息：立即平滑收起，并清掉排队中的后续消息
                    DismissMessages();
                }
                else if (_siriTarget)
                {
                    // Siri 透镜已展开：点胶囊收起它（光带先收拢变暗再缩回）
                    CollapseSiri();
                    Reposition();
                }
                else if (_siri != null && IsSiriDotHit(e.GetPosition(this)))
                {
                    // 点击胶囊右端的 Siri 光点：展开透镜并开始收音
                    TriggerSiriVoice();
                }
                else if (_pluginTarget)
                {
                    // 插件面板已展开：再点一下收起
                    SetPluginPanel(false);
                    Reposition();
                }
                else if (!_mediaMode && _pluginCards.Count > 0)
                {
                    // 待机态点击：展开插件面板（滚轮左右切换插件）
                    SetDetail(false);
                    SetPluginPanel(true);
                    Reposition();
                }
                else
                {
                    // 左键点击胶囊本体：待机时展开大时钟，播放时展开曲目详情（按钮点击已被过滤）
                    SetDetail(!_detail);
                    Reposition();
                }
            }
        }

        /// <summary>
        /// 判断点击是否落在可交互控件上（按钮 / 输入框）。
        ///
        /// 注意：歌词用 Inline / Run 渲染，鼠标命中的 OriginalSource 可能是 Run 这类
        /// <see cref="ContentElement"/> —— 它不是 Visual，直接调 <see cref="VisualTreeHelper.GetParent"/>
        /// 会抛 InvalidOperationException。这里按节点类型分别走视觉树与内容树。
        /// </summary>
        private static bool IsInteractive(DependencyObject? source)
        {
            DependencyObject? node = source;
            int guard = 0;

            // guard 只防异常数据导致死循环，正常 DOM 深度远小于 256
            while (node != null && guard++ < 256)
            {
                if (node is ButtonBase || node is TextBox)
                {
                    return true;
                }

                node = ParentOf(node);
            }

            return false;
        }

        /// <summary>取父节点：Visual 走视觉树，ContentElement（Run / Inline）走内容树。</summary>
        private static DependencyObject? ParentOf(DependencyObject node)
        {
            if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
            {
                return VisualTreeHelper.GetParent(node);
            }

            if (node is ContentElement content)
            {
                return ContentOperations.GetParent(content)
                    ?? (content as FrameworkContentElement)?.Parent;
            }

            return null;
        }

        #endregion

        #region 文案

        private void UpdateTexts()
        {
            int count = _feed?.Notifications.Count ?? 0;

            DateTime now = DateTime.Now;
            IdleTime.Text = now.ToString("HH:mm");
            IdleHint.Text = count > 0 ? string.Format("{0} 条新通知", count) : "待机";

            IdleDetailTime.Text = IdleTime.Text;
            IdleDetailDate.Text = now.ToString("M月d日 dddd", ZhCulture);

            ApplyIdleVisibility();
            UpdateMetricsText();
            RemeasureIdle();
        }

        /// <summary>按用户开关与当前宽度决定空闲态各段的显隐，分隔线只在两侧都有内容时出现。</summary>
        private void ApplyIdleVisibility()
        {
            bool clock = Config.ShowClock;
            bool hint = Config.ShowIdleHint && _idleFitHint;
            bool metrics = Config.ShowSystemMetrics && _idleFitMetrics;

            IdleTime.Visibility = VisibleIf(clock);
            IdleHint.Visibility = VisibleIf(hint);
            IdleMetrics.Visibility = VisibleIf(metrics);
            IdleDetailMetrics.Visibility = VisibleIf(Config.ShowSystemMetrics);

            IdleClockDivider.Visibility = VisibleIf(clock && hint);
            IdleMetricsDivider.Visibility = VisibleIf(metrics && (clock || hint));
        }

        private static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// 空闲态内容自适应：胶囊宽度已由「空闲宽度」滑块硬性决定，
        /// 这里只在放不下时按优先级收起内容（监控 → 待机文字，时间始终保留），
        /// 避免窄胶囊把文字硬裁在圆角上。测量使用设计坐标，与滑块单位一致。
        /// </summary>
        private void RemeasureIdle()
        {
            double available = Math.Max(0, Config.CollapsedWidth);

            bool fitHint = Config.ShowIdleHint;
            bool fitMetrics = Config.ShowSystemMetrics;

            if (MeasureIdleWidth(fitHint, fitMetrics) > available)
            {
                fitMetrics = false;
            }

            if (MeasureIdleWidth(fitHint, fitMetrics) > available)
            {
                fitHint = false;
            }

            if (fitHint == _idleFitHint && fitMetrics == _idleFitMetrics)
            {
                return;
            }

            _idleFitHint = fitHint;
            _idleFitMetrics = fitMetrics;
            ApplyIdleVisibility();
        }

        /// <summary>
        /// 按给定显隐临时测量一次空闲行宽度（含左右内边距），用于判断是否放得下。
        /// 媒体态下 IdleView 是折叠的，测量期间临时恢复可见，测完还原。
        /// </summary>
        private double MeasureIdleWidth(bool hint, bool metrics)
        {
            Visibility idleVisibility = IdleView.Visibility;
            IdleView.Visibility = Visibility.Visible;

            IdleHint.Visibility = VisibleIf(Config.ShowIdleHint && hint);
            IdleMetrics.Visibility = VisibleIf(Config.ShowSystemMetrics && metrics);
            IdleClockDivider.Visibility = VisibleIf(Config.ShowClock && Config.ShowIdleHint && hint);
            IdleMetricsDivider.Visibility = VisibleIf(
                Config.ShowSystemMetrics && metrics && (Config.ShowClock || (Config.ShowIdleHint && hint)));

            IdleView.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double width = IdleView.DesiredSize.Width + 16;

            IdleView.Visibility = idleVisibility;
            return width;
        }

        #endregion

        protected override void OnClosed(EventArgs e)
        {
            StopSpring();

            // 融球检测器与定时器一并收尾，避免退出后回调已关闭的窗口
            DisposeBlob();

            // 悬停 / 设置窗口都要显式收尾：否则退出后定时器仍可能回调已关闭的窗口，
            // 在后台抛出异常，留下"退出时闪一下错误"的体感。
            _hoverExpandTimer?.Stop();
            _hoverCollapseTimer?.Stop();
            _hoverExpandTimer = null;
            _hoverCollapseTimer = null;
            _settingsWindow?.Close();
            _settingsWindow = null;

            _clockTimer.Stop();
            _lyricTimer.Stop();
            _topmostTimer.Stop();
            _messageHoldTimer.Stop();

            // 律动条采集设备必须显式释放，否则退出后仍占着 WASAPI 回环
            StopReactiveWaveform();
            _waveTimer = null;

            _service.Changed -= OnConfigChanged;
            _media.StateChanged -= OnMediaStateChanged;
            _lyrics.ManualImported -= OnLyricsManualImported;
            _lyricLookupCts?.Cancel();
            SystemEvents.SessionSwitch -= OnSessionSwitch;

            _fullscreen.Changed -= OnFullscreenChanged;
            _fullscreen.Dispose();

            // 释放全局热键与窗口消息钩子，避免句柄泄漏
            HotkeyNative.Unregister(_hwnd, HotkeyNative.VisibilityHotkeyId);
            if (_visibilityHotkeySource != null)
            {
                _visibilityHotkeySource.RemoveHook(VisibilityHotkeyWndProc);
                _visibilityHotkeySource = null;
            }

            _status.Dispose();

            _feed.Dispose();
            _bridge?.Dispose();
            _history.Dispose();

            // 插件：先解绑事件再卸载，避免卸载过程中的回调打到已关闭的窗口
            StopSpring();
            FinishReply(null);
            CapsuleHost.PreviewMouseWheel -= OnIslandWheel;
            CapsuleHost.MouseUp -= OnIslandMiddleUp;
            _plugins.Changed -= OnPluginsChanged;
            _plugins.NotificationReceived -= OnPluginNotification;
            _plugins.MetricsUpdated -= OnPluginMetricsUpdated;
            _plugins.Dispose();

            // 工具面板：剪贴板监听窗口必须显式销毁，否则掉一个消息窗口句柄
            ToolsPopup.IsOpen = false;
            _clipboard.Changed -= OnClipboardHistoryChanged;
            _codeTimer.Changed -= OnCodeTimerChanged;
            if (_clipboardWatcher != null)
            {
                _clipboardWatcher.TextCaptured -= OnClipboardTextCaptured;
                _clipboardWatcher.Dispose();
                _clipboardWatcher = null;
            }

            if (_systemTheme != null)
            {
                _systemTheme.ThemeChanged -= OnSystemThemeChanged;
                _systemTheme.Dispose();
                _systemTheme = null;
            }

            _metrics.Updated -= OnMetricsUpdated;
            _metrics.Dispose();

            DisposeSiri();

            _glass?.Dispose();
            _glass = null;

            base.OnClosed(e);
        }
    }
}
