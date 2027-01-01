using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Pynelith.Island.Configuration
{
    /// <summary>
    /// 灵动岛全部可配置项，直接序列化为 <c>%AppData%\Pynelith\config.json</c>。
    /// 属性写入即触发 <see cref="PropertyChanged"/>，UI 侧据此实时把参数推给渲染模块。
    /// </summary>
    public sealed class IslandConfig : INotifyPropertyChanged
    {
        /// <summary>官方插件市场：清单随 GitHub Release 发布，地址固定，第三方也可自建。</summary>
        public const string DefaultPluginCatalogUrl =
            "https://github.com/5y2znfz2df-del/Pynelith/releases/download/plugins/plugin-index.json";

        private double _globalScale = 0.80;
        private double _collapsedWidth = 180;
        private double _collapsedHeight = 21;
        private double _expandedWidth = 144;
        private double _screenOffsetX;
        private double _screenOffsetY;
        private GlassSettings _glass = new GlassSettings();
        private double _cornerRadius = 24;
        private int _animationDurationMs = 280;
        private int _notificationDurationMs = 5000;
        // 保留字段仅为兼容旧配置文件；消息展示不再做任何黑白名单过滤。
        private List<string> _notificationBlacklist = new List<string>();
        private bool _lyricsEnabled = true;
        private bool _reactiveWaveform = true;
        private bool _takeoverNotifications = true;
        private bool _lyricsSourceNetease = true;
        private bool _lyricsSourceQQ = true;
        private bool _lyricsSourceKugou = true;
        private int _lyricOffsetMs;
        private string _theme = ThemeStyles.LiquidGlass;
        private bool _showClock = true;
        private bool _showIdleHint = true;
        private bool _showSystemMetrics = true;
        private bool _screenshotCompatible;
        private string _progressOffsetPresetId = string.Empty;
        private int _monitorIndex = -1;
        private bool _followSystemTheme = true;
        private bool _hideInFullscreen = true;
        // 默认跟随显示器刷新：60Hz 屏跑 60fps，120Hz 屏跑 120fps
        private int _animationFps = 120;
        private string _animationQuality = AnimationQualityModes.Auto;
        private bool _hoverExpand = true;
        private bool _visibilityHotkeyEnabled = true;
        private string _visibilityHotkey = "Ctrl+Alt+H";
        private string _pluginCatalogUrl = DefaultPluginCatalogUrl;
        private bool _showClipboardHistory = true;
        private bool _showCodeTimer = true;
        private int _clipboardHistoryLimit = 20;

        // 融球：只默认开启系统级隐私占用（麦克风 / 摄像头 / 录屏），
        // 其余来源需要用户主动打开 —— 它们在 Windows 上要么有前置条件，要么本身就是重复信息。
        private bool _enableBlobIndicator;
        private bool _blobMicrophone = true;
        private bool _blobCamera = true;
        private bool _blobScreenRecording = true;
        private bool _blobPerformance;
        private bool _blobNotification;
        private bool _blobSiri;
        private bool _blobPlugin;
        private bool _blobProfileTrimmed;
        private int _blobPerformanceThreshold = 85;
        private double _blobDiameterRatio = 1.0;
        private bool _blobHoverPreview = true;
        private string _blobClickAction = BlobClickActions.PrivacySettings;
        private string _blobNotificationApps = string.Empty;
        private string _blobNotificationKeywords = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public IslandConfig()
        {
            _glass.PropertyChanged += OnGlassPropertyChanged;
        }

        /// <summary>嵌套的玻璃参数变化时，对外仍按「Glass 变了」通知，宿主只需监听一个事件。</summary>
        private void OnGlassPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Glass)));
            if (string.Equals(e.PropertyName, nameof(GlassSettings.Tint), StringComparison.Ordinal))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GlassBlurStrength)));
            }
        }

        /// <summary>全局缩放（0.5 ~ 2.0），同时作用于岛尺寸与内部排版。</summary>
        public double GlobalScale
        {
            get => _globalScale;
            set => Set(ref _globalScale, Math.Clamp(value, 0.4, 2.0));
        }

        /// <summary>收起宽度（DIP，缩放前）。不设下限，0 表示完全收起；上限仅防止误输入超大值。</summary>
        public double CollapsedWidth
        {
            get => _collapsedWidth;
            set => Set(ref _collapsedWidth, Math.Clamp(value, 0, 1200));
        }

        /// <summary>收起高度（DIP，缩放前）。不设下限，0 表示完全收起；媒体态高度与它一致。</summary>
        public double CollapsedHeight
        {
            get => _collapsedHeight;
            set => Set(ref _collapsedHeight, Math.Clamp(value, 0, 400));
        }

        /// <summary>媒体态宽度（DIP，缩放前）。不设下限，0 表示完全收起；高度始终与空闲态一致。</summary>
        public double ExpandedWidth
        {
            get => _expandedWidth;
            set => Set(ref _expandedWidth, Math.Clamp(value, 0, 1200));
        }

        /// <summary>相对「顶部居中」停靠点的 X 偏移（DIP，正值向右）。</summary>
        public double ScreenOffsetX
        {
            get => _screenOffsetX;
            set => Set(ref _screenOffsetX, Math.Clamp(value, -3000, 3000));
        }

        /// <summary>相对屏幕工作区顶部的 Y 偏移（DIP，正值向下）。</summary>
        public double ScreenOffsetY
        {
            get => _screenOffsetY;
            set => Set(ref _screenOffsetY, Math.Clamp(value, -200, 2000));
        }

        /// <summary>
        /// 染色程度 0..1：在保持液态玻璃（折射 / 模糊 / 内发光 / 边缘亮线）的前提下把玻璃压向黑色。
        /// 0 = 不染色（视频原版材质），1 = 最大 85% 黑色。抓屏模式与兼容 / 纯黑 / 磨砂静态底图都生效。
        /// 旧字段，等价于 <see cref="GlassSettings.Tint"/>；保留读写以兼容旧 config.json。
        /// </summary>
        public double GlassBlurStrength
        {
            get => _glass.Tint;
            set => _glass.Tint = Math.Clamp(value, 0.0, 1.0);
        }

        /// <summary>
        /// 液态玻璃材质参数（嵌套配置段）：材质种类、性能档位、模糊 / 折射 / 色散 / 边缘厚度 / Fresnel。
        /// 旧的 <see cref="GlassBlurStrength"/> 与 <see cref="GlassSettings.Tint"/> 是同一个值，旧配置读取后自动迁移。
        /// </summary>
        public GlassSettings Glass
        {
            get => _glass;
            set
            {
                var next = value ?? new GlassSettings();
                if (ReferenceEquals(_glass, next))
                {
                    return;
                }

                _glass.PropertyChanged -= OnGlassPropertyChanged;
                _glass = next;
                _glass.PropertyChanged += OnGlassPropertyChanged;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Glass)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GlassBlurStrength)));
            }
        }

        /// <summary>圆角半径（DIP，缩放前）。</summary>
        public double CornerRadius
        {
            get => _cornerRadius;
            set => Set(ref _cornerRadius, Math.Clamp(value, 0, 80));
        }

        /// <summary>展开/收起动画时长（毫秒，0 表示无动画）。</summary>
        public int AnimationDurationMs
        {
            get => _animationDurationMs;
            set => Set(ref _animationDurationMs, Math.Clamp(value, 0, 2000));
        }

        /// <summary>通知停留时间（毫秒），超时自动移除。</summary>
        public int NotificationDurationMs
        {
            get => _notificationDurationMs;
            set => Set(ref _notificationDurationMs, Math.Clamp(value, 500, 60000));
        }

        /// <summary>通知黑名单：命中的应用名其通知直接丢弃。</summary>
        public List<string> NotificationBlacklist
        {
            get => _notificationBlacklist;
            set => Set(ref _notificationBlacklist, value ?? new List<string>());
        }

        /// <summary>是否显示歌词行。</summary>
        public bool LyricsEnabled
        {
            get => _lyricsEnabled;
            set => Set(ref _lyricsEnabled, value);
        }

        /// <summary>接管全部系统通知：岛内展示并撤下原生 Toast。</summary>
        public bool TakeoverNotifications
        {
            get => _takeoverNotifications;
            set => Set(ref _takeoverNotifications, value);
        }

        /// <summary>启用网易云音乐歌词源。</summary>
        public bool LyricsSourceNetease
        {
            get => _lyricsSourceNetease;
            set => Set(ref _lyricsSourceNetease, value);
        }

        /// <summary>启用QQ音乐歌词源。</summary>
        public bool LyricsSourceQQ
        {
            get => _lyricsSourceQQ;
            set => Set(ref _lyricsSourceQQ, value);
        }

        /// <summary>启用酷狗音乐歌词源。</summary>
        public bool LyricsSourceKugou
        {
            get => _lyricsSourceKugou;
            set => Set(ref _lyricsSourceKugou, value);
        }

        /// <summary>
        /// 歌词整体时间偏移（毫秒，正值 = 歌词提前显示）。
        /// 不同歌词源的 LRC 与本地音频可能有固定偏差，用它可以整首对齐。
        /// </summary>
        public int LyricOffsetMs
        {
            get => _lyricOffsetMs;
            set => Set(ref _lyricOffsetMs, Math.Clamp(value, -2000, 2000));
        }

        /// <summary>
        /// 展开面板的律动条是否跟随正在播放的音乐跳动。
        /// 开启后仅在播放期间对系统输出做回环采样（不录音、不落盘），暂停即释放采集设备。
        /// </summary>
        public bool ReactiveWaveform
        {
            get => _reactiveWaveform;
            set => Set(ref _reactiveWaveform, value);
        }

        /// <summary>
        /// 界面主题：<see cref="ThemeStyles.LiquidGlass"/>（真液态玻璃）/
        /// <see cref="ThemeStyles.PureBlack"/>（纯黑）/ <see cref="ThemeStyles.Frosted"/>（磨砂）。
        /// </summary>
        public string Theme
        {
            get => _theme;
            set => Set(ref _theme, ThemeStyles.Normalize(value));
        }

        /// <summary>空闲态是否显示时间。</summary>
        public bool ShowClock
        {
            get => _showClock;
            set => Set(ref _showClock, value);
        }

        /// <summary>空闲态是否显示"待机 / N 条新通知"文字。</summary>
        public bool ShowIdleHint
        {
            get => _showIdleHint;
            set => Set(ref _showIdleHint, value);
        }

        /// <summary>空闲态是否显示 CPU / 内存实时占用。</summary>
        public bool ShowSystemMetrics
        {
            get => _showSystemMetrics;
            set => Set(ref _showSystemMetrics, value);
        }

        /// <summary>
        /// 兼容模式：降低融球、呼吸等装饰动画的刷新率，减轻录屏与低配环境的开销。
        /// 液态玻璃为保证真实折射，始终把窗口排除出抓屏（抓屏里出现岛自身会把内部折射抹平）；
        /// 需要录屏时请改用纯黑 / 磨砂主题，它们不依赖抓屏、动画也更轻。
        /// </summary>
        public bool ScreenshotCompatible
        {
            get => _screenshotCompatible;
            set => Set(ref _screenshotCompatible, value);
        }

        /// <summary>
        /// 进度对齐预设 id（对应 <c>PlayerOffsetPresets</c>）。
        /// 空串 = 不套用预设，使用纯推算进度。
        /// </summary>
        public string ProgressOffsetPresetId
        {
            get => _progressOffsetPresetId;
            set => Set(ref _progressOffsetPresetId, value ?? string.Empty);
        }

        /// <summary>
        /// 停靠的显示器序号（对应 <c>MonitorService.GetMonitors()</c> 的顺序）。
        /// -1 = 自动（跟随当前所在的显示器）。
        /// </summary>
        public int MonitorIndex
        {
            get => _monitorIndex;
            set => Set(ref _monitorIndex, Math.Clamp(value, -1, 15));
        }

        /// <summary>
        /// 是否跟随系统的深浅色模式自动切换配色。
        /// 开启后，系统切到浅色时纯黑 / 磨砂主题会自动换成浅色配色。
        /// </summary>
        public bool FollowSystemTheme
        {
            get => _followSystemTheme;
            set => Set(ref _followSystemTheme, value);
        }

        /// <summary>
        /// 全屏应用（游戏 / 全屏视频）在前台时自动隐藏灵动岛并暂停渲染。
        /// 关闭后保持原样，适合需要在全屏画面里也看到岛的少数场景。
        /// </summary>
        public bool HideInFullscreen
        {
            get => _hideInFullscreen;
            set => Set(ref _hideInFullscreen, value);
        }

        /// <summary>动画帧率上限：120 / 60 / 30 / 0（0 = 关闭动画，形变直接落位）。实际帧率不超过显示器刷新率。</summary>
        public int AnimationFps
        {
            get => _animationFps;
            set => Set(ref _animationFps, value <= 0 ? 0 : Math.Clamp(value, 15, 144));
        }

        /// <summary>
        /// 动画档位：Auto（自动）/ Quality（极致质感）/ Balanced（平衡）/ Eco（省电）。
        /// 「自动」按显存容量与实时帧耗时调整；固定档位完全听用户的。
        /// </summary>
        public string AnimationQuality
        {
            get => _animationQuality;
            set => Set(ref _animationQuality, AnimationQualityModes.Normalize(value));
        }

        /// <summary>鼠标悬停时自动展开详情（无需点击）。</summary>
        public bool HoverExpand
        {
            get => _hoverExpand;
            set => Set(ref _hoverExpand, value);
        }

        /// <summary>显示 / 隐藏灵动岛的全局快捷键开关。</summary>
        public bool VisibilityHotkeyEnabled
        {
            get => _visibilityHotkeyEnabled;
            set => Set(ref _visibilityHotkeyEnabled, value);
        }

        /// <summary>显示 / 隐藏快捷键，格式如 "Ctrl+Alt+H"。</summary>
        public string VisibilityHotkey
        {
            get => _visibilityHotkey;
            set => Set(ref _visibilityHotkey, value ?? string.Empty);
        }

        /// <summary>
        /// 插件市场清单地址（plugin-index.json）。留空或删除后自动回到官方市场；
        /// 第三方可自建索引，实现"插件清单托管"。
        /// </summary>
        public string PluginCatalogUrl
        {
            get => _pluginCatalogUrl;
            set => Set(ref _pluginCatalogUrl, value ?? string.Empty);
        }

        /// <summary>工具面板是否包含剪贴板历史（关闭后不再监听剪贴板）。</summary>
        public bool ShowClipboardHistory
        {
            get => _showClipboardHistory;
            set => Set(ref _showClipboardHistory, value);
        }

        /// <summary>工具面板是否包含代码计时器。</summary>
        public bool ShowCodeTimer
        {
            get => _showCodeTimer;
            set => Set(ref _showCodeTimer, value);
        }

        /// <summary>剪贴板历史保留条数（1 ~ 200）。</summary>
        public int ClipboardHistoryLimit
        {
            get => _clipboardHistoryLimit;
            set => Set(ref _clipboardHistoryLimit, Math.Clamp(value, 1, 200));
        }

        /// <summary>
        /// 是否启用融球（默认关闭）。开启后窗口会在胶囊四周留出悬浮舞台，
        /// 麦克风占用、录屏、性能告警等高优先级状态会从主岛边缘挤出一颗小球。
        /// </summary>
        public bool EnableBlobIndicator
        {
            get => _enableBlobIndicator;
            set => Set(ref _enableBlobIndicator, value);
        }

        /// <summary>
        /// 融球来源是否已经按「只留系统隐私占用」精简过。
        /// 只用于一次性迁移旧配置，迁移完成后置 true，之后不再改动用户的开关。
        /// </summary>
        public bool BlobProfileTrimmed
        {
            get => _blobProfileTrimmed;
            set => Set(ref _blobProfileTrimmed, value);
        }

        /// <summary>麦克风被占用时显示融球。</summary>
        public bool BlobMicrophone
        {
            get => _blobMicrophone;
            set => Set(ref _blobMicrophone, value);
        }

        /// <summary>摄像头被占用时显示融球（读系统隐私用量，属尽力检测）。</summary>
        public bool BlobCamera
        {
            get => _blobCamera;
            set => Set(ref _blobCamera, value);
        }

        /// <summary>屏幕录制时显示融球（部分系统版本读不到用量，属尽力检测）。</summary>
        public bool BlobScreenRecording
        {
            get => _blobScreenRecording;
            set => Set(ref _blobScreenRecording, value);
        }

        /// <summary>CPU / 内存持续高于阈值时显示融球。</summary>
        public bool BlobPerformance
        {
            get => _blobPerformance;
            set => Set(ref _blobPerformance, value);
        }

        /// <summary>高优先级通知触发融球（应用白名单或关键词命中）。</summary>
        public bool BlobNotification
        {
            get => _blobNotification;
            set => Set(ref _blobNotification, value);
        }

        /// <summary>AI 助手 / Siri 状态映射到融球。</summary>
        public bool BlobSiri
        {
            get => _blobSiri;
            set => Set(ref _blobSiri, value);
        }

        /// <summary>插件动作反馈映射到融球。</summary>
        public bool BlobPlugin
        {
            get => _blobPlugin;
            set => Set(ref _blobPlugin, value);
        }

        /// <summary>性能告警阈值（百分比，50 ~ 100），需连续 5 秒超过才触发。</summary>
        public int BlobPerformanceThreshold
        {
            get => _blobPerformanceThreshold;
            set => Set(ref _blobPerformanceThreshold, Math.Clamp(value, 50, 100));
        }

        /// <summary>小球直径相对胶囊高度的比例（0.5 ~ 1.0，1.0 表示与胶囊等高）。</summary>
        public double BlobDiameterRatio
        {
            get => _blobDiameterRatio;
            set => Set(ref _blobDiameterRatio, Math.Clamp(value, 0.5, 1.0));
        }

        /// <summary>悬停小球时是否显示状态预览气泡。</summary>
        public bool BlobHoverPreview
        {
            get => _blobHoverPreview;
            set => Set(ref _blobHoverPreview, value);
        }

        /// <summary>点击小球的行为：打开隐私设置或展开主岛。</summary>
        public string BlobClickAction
        {
            get => _blobClickAction;
            set => Set(ref _blobClickAction, BlobClickActions.Normalize(value));
        }

        /// <summary>通知融球的应用白名单（逗号分隔）。</summary>
        public string BlobNotificationApps
        {
            get => _blobNotificationApps;
            set => Set(ref _blobNotificationApps, value ?? string.Empty);
        }

        /// <summary>通知融球的关键词（逗号分隔）。</summary>
        public string BlobNotificationKeywords
        {
            get => _blobNotificationKeywords;
            set => Set(ref _blobNotificationKeywords, value ?? string.Empty);
        }

        /// <summary>恢复出厂设置（逐项赋值以触发变更通知）。</summary>
        /// <summary>
        /// 把另一份配置的值逐项复制到当前实例（导入配置用）。
        /// 刻意保留当前实例引用：ConfigService 与各窗口都订阅着它，替换引用会让订阅全部失效。
        /// </summary>
        public void CopyFrom(IslandConfig other)
        {
            if (other == null || ReferenceEquals(other, this))
            {
                return;
            }

            // 嵌套玻璃参数先逐项拷贝（保留 GlassSettings 实例，避免引用了 other 的对象）。
            Glass.CopyFrom(other.Glass);

            foreach (var property in typeof(IslandConfig).GetProperties(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                // Glass 已逐项拷贝；GlassBlurStrength 是 Glass.Tint 的别名，由上面的 CopyFrom 覆盖。
                if (property.Name == nameof(Glass) || property.Name == nameof(GlassBlurStrength))
                {
                    continue;
                }

                property.SetValue(this, property.GetValue(other));
            }
        }

        public void ResetToDefaults()
        {
            var defaults = new IslandConfig();

            GlobalScale = defaults.GlobalScale;
            CollapsedWidth = defaults.CollapsedWidth;
            CollapsedHeight = defaults.CollapsedHeight;
            ExpandedWidth = defaults.ExpandedWidth;
            ScreenOffsetX = defaults.ScreenOffsetX;
            ScreenOffsetY = defaults.ScreenOffsetY;
            GlassBlurStrength = defaults.GlassBlurStrength;
            Glass.ResetToDefaults();
            CornerRadius = defaults.CornerRadius;
            AnimationDurationMs = defaults.AnimationDurationMs;
            NotificationDurationMs = defaults.NotificationDurationMs;
            NotificationBlacklist = new List<string>(defaults.NotificationBlacklist);
            LyricsEnabled = defaults.LyricsEnabled;
            ReactiveWaveform = defaults.ReactiveWaveform;
            TakeoverNotifications = defaults.TakeoverNotifications;
            LyricsSourceNetease = defaults.LyricsSourceNetease;
            LyricsSourceQQ = defaults.LyricsSourceQQ;
            LyricsSourceKugou = defaults.LyricsSourceKugou;
            LyricOffsetMs = defaults.LyricOffsetMs;
            Theme = defaults.Theme;
            ShowClock = defaults.ShowClock;
            ShowIdleHint = defaults.ShowIdleHint;
            ShowSystemMetrics = defaults.ShowSystemMetrics;
            ScreenshotCompatible = defaults.ScreenshotCompatible;
            ProgressOffsetPresetId = defaults.ProgressOffsetPresetId;
            MonitorIndex = defaults.MonitorIndex;
            FollowSystemTheme = defaults.FollowSystemTheme;
            HideInFullscreen = defaults.HideInFullscreen;
            AnimationFps = defaults.AnimationFps;
            AnimationQuality = defaults.AnimationQuality;
            HoverExpand = defaults.HoverExpand;
            VisibilityHotkeyEnabled = defaults.VisibilityHotkeyEnabled;
            VisibilityHotkey = defaults.VisibilityHotkey;
            PluginCatalogUrl = defaults.PluginCatalogUrl;
            ShowClipboardHistory = defaults.ShowClipboardHistory;
            ShowCodeTimer = defaults.ShowCodeTimer;
            ClipboardHistoryLimit = defaults.ClipboardHistoryLimit;
            EnableBlobIndicator = defaults.EnableBlobIndicator;
            BlobMicrophone = defaults.BlobMicrophone;
            BlobCamera = defaults.BlobCamera;
            BlobScreenRecording = defaults.BlobScreenRecording;
            BlobPerformance = defaults.BlobPerformance;
            BlobNotification = defaults.BlobNotification;
            BlobSiri = defaults.BlobSiri;
            BlobPlugin = defaults.BlobPlugin;
            BlobPerformanceThreshold = defaults.BlobPerformanceThreshold;
            BlobDiameterRatio = defaults.BlobDiameterRatio;
            BlobHoverPreview = defaults.BlobHoverPreview;
            BlobClickAction = defaults.BlobClickAction;
            BlobNotificationApps = defaults.BlobNotificationApps;
            BlobNotificationKeywords = defaults.BlobNotificationKeywords;
        }

        private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return;
            }

            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>界面主题标识与显示名（配置里存字符串，保证旧配置/手改文件都能安全回退）。</summary>
    public static class ThemeStyles
    {
        /// <summary>真液态玻璃：抓屏折射 + 色散（默认）。</summary>
        public const string LiquidGlass = "LiquidGlass";

        /// <summary>纯黑：不透明黑底 + 细亮边，零抓屏开销。</summary>
        public const string PureBlack = "PureBlack";

        /// <summary>磨砂：半透明深灰底 + 柔和高光，不抓屏。</summary>
        public const string Frosted = "Frosted";

        /// <summary>可选主题（键 → 显示名）。</summary>
        public static readonly (string Key, string Name)[] All =
        {
            (LiquidGlass, "液态玻璃"),
            (PureBlack, "纯黑"),
            (Frosted, "磨砂"),
        };

        /// <summary>把任意输入归一到已知主题，未知值回退到液态玻璃。</summary>
        public static string Normalize(string? value)
        {
            foreach (var item in All)
            {
                if (string.Equals(item.Key, value, StringComparison.OrdinalIgnoreCase))
                {
                    return item.Key;
                }
            }

            return LiquidGlass;
        }

        public static string DisplayName(string value)
        {
            string key = Normalize(value);
            foreach (var item in All)
            {
                if (item.Key == key)
                {
                    return item.Name;
                }
            }

            return All[0].Name;
        }
    }

    /// <summary>点击融球的行为标识与显示名（配置里存字符串，旧配置安全回退）。</summary>
    public static class BlobClickActions
    {
        /// <summary>打开系统隐私 / 麦克风设置。</summary>
        public const string PrivacySettings = "privacy";

        /// <summary>把小球融回主岛并展开详情。</summary>
        public const string ExpandIsland = "expand";

        /// <summary>可选行为（键 → 显示名）。</summary>
        public static readonly (string Key, string Name)[] All =
        {
            (PrivacySettings, "打开隐私设置"),
            (ExpandIsland, "展开主岛"),
        };

        public static string Normalize(string? value)
        {
            foreach (var (key, _) in All)
            {
                if (string.Equals(key, value, StringComparison.OrdinalIgnoreCase))
                {
                    return key;
                }
            }

            return PrivacySettings;
        }

        public static string DisplayName(string? value)
        {
            string key = Normalize(value);
            foreach (var (k, name) in All)
            {
                if (k == key)
                {
                    return name;
                }
            }

            return All[0].Name;
        }
    }
}
